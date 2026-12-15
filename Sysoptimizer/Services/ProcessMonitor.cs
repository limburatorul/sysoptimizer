using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace Sysoptimizer.Services;

/// <param name="Cpu">Share of the whole machine, like Task Manager (0–100 across all cores).</param>
/// <param name="Pid">The first instance's; the table shows it when there's only one.</param>
/// <param name="HasWindow">Shows a window on the desktop: Argus' "Apps" group, the rest is "Background processes".</param>
/// <param name="Started">When its oldest instance started (local time).</param>
public sealed record ProcessUsage(string Name, int Instances, double Cpu, double RamMB, double Gpu, string? Path, string? Description, string? Company, double Fps = 0,
    int Pid = 0, double ReadMBs = 0, double WriteMBs = 0, bool HasWindow = false, int Threads = 0, int Handles = 0, DateTime? Started = null);

/// <summary>
/// Per-app usage, every instance of an executable rolled into one row (chrome × 30 → one "chrome").
/// All processes come from one NtQuerySystemInformation call, like Argus and Task Manager: no handle per
/// process, no Process objects, and protected processes (csrss, anti-cheat…) count too. Not thread-safe:
/// the sampling thread calls it.
/// </summary>
public sealed class ProcessMonitor : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
    private delegate bool EnumWindowsProc(IntPtr window, IntPtr param);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x80;
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    private const uint GW_OWNER = 4;
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    private const int DWMWA_CLOAKED = 14; // a "visible" window Windows keeps off screen: suspended Store apps, the touch keyboard

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int SystemProcessInformation = 5;
    private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;

    /// <summary>The head of SYSTEM_PROCESS_INFORMATION (winternl.h / phnt); natural alignment gives the x64 offsets.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;   // 100 ns
        public long KernelTime; // 100 ns
        public ushort NameLength; // bytes
        public ushort NameMaximumLength;
        public IntPtr NameBuffer;
        public int BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
        public uint HandleCount;
        public uint SessionId;
        public UIntPtr UniqueProcessKey;
        public UIntPtr PeakVirtualSize;
        public UIntPtr VirtualSize;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage, PeakPagefileUsage, PrivatePageCount;
        public long ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public long ReadTransferCount, WriteTransferCount, OtherTransferCount; // bytes, since the process started
    }

    // Kept between samples and grown when the process list outgrows it (Argus' AlignedBuf).
    private IntPtr _buffer;
    private int _bufferSize;

    // CPU time and image path per process instance: (pid, start time), so a reused PID is a new process.
    private Dictionary<(int Pid, long Created), (long Cpu, long Read, long Write)> _last = new();
    private long _lastAt = System.Diagnostics.Stopwatch.GetTimestamp();
    private readonly Dictionary<(int Pid, long Created), string?> _paths = new();
    private readonly Dictionary<string, (string? Description, string? Company)> _info = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _names = new(); // "chrome.exe" → "chrome", made once

    public List<ProcessUsage> Sample(IReadOnlyDictionary<int, double> gpuByPid, IReadOnlyDictionary<int, double> fpsByPid)
    {
        long at = System.Diagnostics.Stopwatch.GetTimestamp();
        double seconds = Math.Max(1e-3, (double)(at - _lastAt) / System.Diagnostics.Stopwatch.Frequency);
        double elapsed100ns = seconds * 1e7 * Environment.ProcessorCount;
        var now = new Dictionary<(int, long), (long, long, long)>(_last.Count + 16);
        var groups = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        var windowed = WindowedPids();

        Query();
        for (IntPtr entry = _buffer; ;)
        {
            var p = Marshal.PtrToStructure<ProcessEntry>(entry);
            int pid = (int)p.UniqueProcessId;
            if (pid != 0) // Idle is the absence of work, not a consumer
            {
                var key = (pid, p.CreateTime);
                long cpuTime = p.UserTime + p.KernelTime;
                now[key] = (cpuTime, p.ReadTransferCount, p.WriteTransferCount);
                bool seen = _last.TryGetValue(key, out var prev);
                string name = NameOf(p);
                if (!groups.TryGetValue(name, out var g)) groups[name] = g = new Group { Pid = pid, Path = PathOf(key) };
                g.Count++;
                g.Threads += (int)p.NumberOfThreads;
                g.Handles += (int)p.HandleCount;
                if (p.CreateTime > 0 && (g.Created == 0 || p.CreateTime < g.Created)) g.Created = p.CreateTime;
                if (seen)
                {
                    g.Cpu += Math.Max(0, (cpuTime - prev.Cpu) / elapsed100ns * 100);
                    g.Read += Math.Max(0, p.ReadTransferCount - prev.Read) / seconds / 1048576.0;
                    g.Write += Math.Max(0, p.WriteTransferCount - prev.Write) / seconds / 1048576.0;
                }
                g.Ram += (ulong)p.WorkingSetSize / 1048576.0;
                g.Gpu += gpuByPid.GetValueOrDefault(pid);
                g.Fps = Math.Max(g.Fps, fpsByPid.GetValueOrDefault(pid)); // frames don't add up across an app's processes: its rate is its busiest window's
                g.HasWindow |= windowed.Contains(pid);
            }
            if (p.NextEntryOffset == 0) break;
            entry += (int)p.NextEntryOffset;
        }

        foreach (var key in _paths.Keys.Where(k => !now.ContainsKey(k)).ToList()) _paths.Remove(key);
        _last = now;
        _lastAt = at;

        return groups.Select(kv =>
        {
            var g = kv.Value;
            var (description, company) = g.Path is { } path ? InfoOf(path) : (null, null);
            return new ProcessUsage(kv.Key, g.Count, Math.Min(100, g.Cpu), g.Ram, Math.Min(100, g.Gpu), g.Path, description, company, g.Fps, g.Pid, g.Read, g.Write, g.HasWindow,
                g.Threads, g.Handles, g.Created > 0 ? DateTime.FromFileTime(g.Created) : null);
        }).ToList();
    }

    private sealed class Group
    {
        public int Count, Pid, Threads, Handles;
        public long Created; // FILETIME
        public double Cpu, Ram, Gpu, Fps, Read, Write;
        public string? Path;
        public bool HasWindow;
    }

    /// <summary>
    /// The processes with a visible top-level window that would get a taskbar button — what Task Manager and Argus
    /// call apps. Style bits only: asking for a title would send our own windows a message from this thread.
    /// </summary>
    private static HashSet<int> WindowedPids()
    {
        var pids = new HashSet<int>();
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && GetWindow(window, GW_OWNER) == IntPtr.Zero && ((long)GetWindowLongPtr(window, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) == 0
                && (DwmGetWindowAttribute(window, DWMWA_CLOAKED, out int cloaked, sizeof(int)) != 0 || cloaked == 0))
            {
                GetWindowThreadProcessId(window, out int pid);
                pids.Add(pid);
            }
            return true;
        }, IntPtr.Zero);
        return pids;
    }

    private void Query()
    {
        while (true)
        {
            uint status = _buffer == IntPtr.Zero ? STATUS_INFO_LENGTH_MISMATCH : NtQuerySystemInformation(SystemProcessInformation, _buffer, _bufferSize, out int needed);
            if (status == 0) return;
            if (status != STATUS_INFO_LENGTH_MISMATCH) throw new System.ComponentModel.Win32Exception($"NtQuerySystemInformation failed: 0x{status:X8}");
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            // Room for the processes started between asking and reading.
            _bufferSize = Math.Max(_bufferSize * 2, 256 * 1024);
            _buffer = Marshal.AllocHGlobal(_bufferSize);
        }
    }

    /// <summary>The name Process.ProcessName gives: the image name without ".exe" — the history is keyed by it.</summary>
    private string NameOf(in ProcessEntry p)
    {
        if (p.NameBuffer == IntPtr.Zero) return (int)p.UniqueProcessId == 4 ? "System" : "";
        string image = Marshal.PtrToStringUni(p.NameBuffer, p.NameLength / 2);
        if (_names.TryGetValue(image, out var name)) return name;
        return _names[image] = image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? image[..^4] : image;
    }

    public void Dispose()
    {
        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
        _buffer = IntPtr.Zero;
    }

    private string? PathOf((int Pid, long Created) key)
    {
        if (_paths.TryGetValue(key, out var cached)) return cached;
        int pid = key.Pid;
        string? path = null;
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle != IntPtr.Zero)
        {
            var buffer = new StringBuilder(1024);
            int size = buffer.Capacity;
            if (QueryFullProcessImageName(handle, 0, buffer, ref size)) path = buffer.ToString();
            CloseHandle(handle);
        }
        return _paths[key] = path;
    }

    /// <summary>The "what is this?" answer: the exe's own description and publisher from its version info.</summary>
    private (string?, string?) InfoOf(string path)
    {
        if (_info.TryGetValue(path, out var cached)) return cached;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(path);
            return _info[path] = (Blank(version.FileDescription), Blank(version.CompanyName));
        }
        catch { return _info[path] = (null, null); }
    }

    /// <summary>
    /// What the process table doesn't carry, for the details pane: its command line and who started it.
    /// The command line is null for a process this account may not open (an elevated one, seen unelevated).
    /// </summary>
    public static (string? CommandLine, string? Parent) Inspect(int pid)
    {
        using var searcher = new ManagementObjectSearcher($"SELECT CommandLine, ParentProcessId FROM Win32_Process WHERE ProcessId = {pid}");
        foreach (ManagementObject o in searcher.Get())
            using (o)
            {
                int parent = (int)(uint)o["ParentProcessId"];
                string? parentName = null;
                try { using var p = Process.GetProcessById(parent); parentName = $"{p.ProcessName} ({parent})"; }
                catch (ArgumentException) { } // parents often end before their children
                return (o["CommandLine"] as string, parentName);
            }
        return (null, null);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>
    /// What goes into the history every 10 seconds: every app over a small threshold, plus the 15 heaviest by
    /// each measure — enough for each app's own history (measured: ~53 of ~180 apps here), not all of them.
    /// Before 1.17 it was only the 8 busiest by CPU and 5 by memory and GPU.
    /// </summary>
    public const double HistoryMinCpu = 0.5, HistoryMinGpu = 0.5, HistoryMinRamMB = 100;

    public static List<ProcessUsage> ForHistory(List<ProcessUsage> all) =>
        all.Where(p => p.Cpu >= HistoryMinCpu || p.Gpu >= HistoryMinGpu || p.RamMB >= HistoryMinRamMB)
           .Concat(all.OrderByDescending(p => p.Cpu).Take(15).Where(p => p.Cpu > 0))
           .Concat(all.OrderByDescending(p => p.RamMB).Take(15))
           .Concat(all.OrderByDescending(p => p.Gpu).Take(15).Where(p => p.Gpu > 0))
           .Concat(all.OrderByDescending(p => p.Fps).Take(3).Where(p => p.Fps >= 1))
           .DistinctBy(p => p.Name).ToList();
}
