using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Sysoptimizer.Models;

namespace Sysoptimizer.Services;

/// <summary>
/// The one place readings are taken: its own sampling thread, once a second,
/// produces one complete snapshot — the machine and, when due, its apps — and hands it over. Anything slow
/// (gateway pings, drive space, drive health, wireless batteries, the sensor library's start) runs on its own
/// worker, and the sample only takes that worker's latest result, so a sample never waits on a device.
/// </summary>
public sealed class ResourceMonitor : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile;
        public ulong ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION info, uint size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern bool SetThreadPriority(IntPtr thread, int priority);
    private const int THREAD_PRIORITY_TIME_CRITICAL = 15; // .NET's ThreadPriority stops at Highest

    private readonly Pdh.Query _query = new();
    // Wildcard counters: PDH expands them on every collect, so cores past 64, drives plugged in later and the
    // GPU engines that come and go with each app are all read without re-enumerating or leaking counters.
    private readonly int _cpuCounter, _cpuKernelCounter, _cpuFreqCounter, _cpuLimitCounter, _cpuThreads;
    private readonly int _diskActive, _diskRead, _diskWrite, _diskLatency;
    private readonly int _gpuEngines, _gpuMemory, _gpuShared;
    private readonly int _memModified, _memStandbyCore, _memStandbyNormal, _memStandbyReserve, _memFree;
    private bool _gpuSeen;
    private readonly double _cpuBaseMHz;
    private readonly string? _cpuName = ReadCpuName();

    // Opening LibreHardwareMonitor takes a second or two (it probes every chip); never let it delay the first frame.
    private readonly Task<SensorService?> _sensors;
    public string? SensorError { get; private set; }
    private readonly Task<DiskHealthService?> _diskHealth = Task.Run(() =>
    {
        try { return new DiskHealthService(); }
        catch (Exception) { return null; } // ponytail: no drive health then; the Disks tab says nothing is known
    });
    private readonly PeripheralBatteryService _peripherals = new();
    private readonly FpsMonitor _fps = new();
    public string? FpsError => _fps.Error;
    private readonly ProcessMonitor _processes = new();

    private long _netAt = Stopwatch.GetTimestamp();
    private readonly Dictionary<string, (long sent, long recv)> _lastNetBytes = new();
    private volatile NetworkInterface[] _nics = ReadNics();
    private DateTime _nicsReadAt = DateTime.UtcNow;
    private volatile bool _nicsChanged;
    private volatile Dictionary<string, double> _gatewayMs = new(); // per adapter id; absent = no answer

    private volatile List<DriveSpace> _drives = new();
    private DateTime _drivesReadAt = DateTime.MinValue;
    private bool _drivesReading;

    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;

    /// <summary>Set by the window while its app list is open: apps are then read every 2 s instead of 10.</summary>
    public volatile bool WantProcesses;

    public ResourceMonitor()
    {
        _sensors = Task.Run(() =>
        {
            try { return new SensorService(); }
            catch (Exception ex) { SensorError = ex.Message; return null; } // temperatures stay blank; the UI says why
        });
        _cpuCounter = _query.AddCounter(@"\Processor(_Total)\% Processor Time");
        _cpuKernelCounter = _query.AddCounter(@"\Processor(_Total)\% Privileged Time");
        _cpuFreqCounter = _query.AddCounter(@"\Processor Information(_Total)\% Processor Performance");
        _cpuLimitCounter = _query.AddCounter(@"\Processor Information(_Total)\% Performance Limit");
        _cpuThreads = _query.AddCounter(@"\Processor(*)\% Processor Time");
        _cpuBaseMHz = ReadBaseClockMHz();
        _diskActive = _query.AddCounter(@"\PhysicalDisk(*)\% Disk Time");
        _diskRead = _query.AddCounter(@"\PhysicalDisk(*)\Disk Read Bytes/sec");
        _diskWrite = _query.AddCounter(@"\PhysicalDisk(*)\Disk Write Bytes/sec");
        _diskLatency = _query.AddCounter(@"\PhysicalDisk(*)\Avg. Disk sec/Transfer");
        _gpuEngines = _query.AddCounter(@"\GPU Engine(*)\Utilization Percentage");
        _gpuMemory = _query.AddCounter(@"\GPU Adapter Memory(*)\Dedicated Usage");
        _gpuShared = _query.AddCounter(@"\GPU Adapter Memory(*)\Shared Usage");
        // What the memory is made of, as Task Manager's bar shows it: the standby list is the cache Windows hands out on demand.
        _memModified = _query.AddCounter(@"\Memory\Modified Page List Bytes");
        _memStandbyCore = _query.AddCounter(@"\Memory\Standby Cache Core Bytes");
        _memStandbyNormal = _query.AddCounter(@"\Memory\Standby Cache Normal Priority Bytes");
        _memStandbyReserve = _query.AddCounter(@"\Memory\Standby Cache Reserve Bytes");
        _memFree = _query.AddCounter(@"\Memory\Free & Zero Page List Bytes");

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        _ = PingGateways(_stop.Token);
    }

    /// <summary>
    /// Starts the sampling thread: one snapshot a second to <paramref name="onSample"/>, on that thread. Apps are
    /// read every 10 s, every 2 s while the CPU or GPU is pegged (a 15-second burst then gets 7 looks instead of 1)
    /// or while <see cref="WantProcesses"/>. The first reading only primes the rates (CPU, network and app CPU
    /// are differences between two readings), so it isn't passed on.
    /// </summary>
    public void Start(Action<ResourceSnapshot> onSample)
    {
        _thread = new Thread(() => Run(onSample)) { IsBackground = true, Name = "Sampling" };
        _thread.Start();
    }

    private void Run(Action<ResourceSnapshot> onSample)
    {
        // The top non-realtime priority: with every core busy (a stress test, a game) the sensor library — which
        // hops onto each core in turn to read it — otherwise queued behind the load on all of them, a sample took
        // 5-10 s, and nothing was recorded until the load stopped. It's a few milliseconds a second.
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
        try { Sample(withProcesses: true); }
        catch (Exception ex) { AppLog.Write($"First sample failed — {ex.Message}"); }
        var clock = Stopwatch.StartNew();
        long tick = 0;
        while (!_stop.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Max(0, (tick + 1) * 1000 - clock.ElapsedMilliseconds))))
        {
            // Late (the PC was asleep, or the load was crushing)? Carry on from now rather than catch up.
            tick = Math.Max(tick + 1, clock.ElapsedMilliseconds / 1000);
            ResourceSnapshot snap;
            try { snap = Sample(withProcesses: false); }
            catch (Exception ex) { AppLog.Write($"Sample failed — {ex.Message}"); continue; }
            bool spike = snap.CpuPercent >= 80 || (snap.GpuAvailable && snap.GpuPercent >= 80);
            snap.RecordApps = tick % 10 == 1 || (spike && tick % 2 == 0);
            if (snap.RecordApps || (WantProcesses && tick % 2 == 0))
                try { snap.Processes = _processes.Sample(snap.GpuByPid, snap.FpsByPid); }
                catch (Exception ex) { snap.RecordApps = false; AppLog.Write($"Reading the apps failed — {ex.Message}"); }
            onSample(snap);
        }
    }

    private ResourceSnapshot Sample(bool withProcesses)
    {
        _query.Collect();
        double perfPercent = _cpuFreqCounter >= 0 ? _query.Read(_cpuFreqCounter) : 100;
        var snap = new ResourceSnapshot
        {
            CpuPercent = _query.Read(_cpuCounter),
            CpuKernelPercent = Math.Min(100, _query.Read(_cpuKernelCounter)),
            CpuThreads = PerCore(_query.ReadArray(_cpuThreads)),
            CpuFrequencyGHz = _cpuBaseMHz * perfPercent / 100.0 / 1000.0,
            CpuBaseGHz = _cpuBaseMHz / 1000.0,
            CpuPerfLimit = _cpuLimitCounter >= 0 ? _query.Read(_cpuLimitCounter) : 100,
            CpuName = _cpuName,
            UptimeSeconds = Environment.TickCount64 / 1000.0,
        };

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            snap.MemTotalGB = mem.ullTotalPhys / 1073741824.0;
            snap.MemUsedGB = snap.MemTotalGB - mem.ullAvailPhys / 1073741824.0;
            snap.MemPercent = mem.dwMemoryLoad;
        }
        if (GetPerformanceInfo(out var perf, (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>()))
        {
            double page = (ulong)perf.PageSize / 1073741824.0;
            snap.MemCommittedGB = (ulong)perf.CommitTotal * page;
            snap.MemCommitLimitGB = (ulong)perf.CommitLimit * page;
            snap.MemCachedGB = (ulong)perf.SystemCache * page;
            snap.MemPagedPoolGB = (ulong)perf.KernelPaged * page;
            snap.MemNonPagedPoolGB = (ulong)perf.KernelNonpaged * page;
            (snap.ProcessCount, snap.ThreadCount, snap.HandleCount) = ((int)perf.ProcessCount, (int)perf.ThreadCount, (int)perf.HandleCount);
        }

        snap.MemModifiedGB = _query.Read(_memModified) / 1073741824.0;
        snap.MemStandbyGB = (_query.Read(_memStandbyCore) + _query.Read(_memStandbyNormal) + _query.Read(_memStandbyReserve)) / 1073741824.0;
        snap.MemFreeGB = _query.Read(_memFree) / 1073741824.0;

        ReadDisks(snap);
        ReadGpu(snap);
        ReadBattery(snap);

        if (_sensors is { IsCompletedSuccessfully: true, Result: { } sensors })
        {
            try
            {
                var r = sensors.Read();
                (snap.CpuTempC, snap.GpuTempC, snap.CpuWatts, snap.GpuWatts, snap.GpuName) = (r.CpuC, r.GpuC, r.CpuWatts, r.GpuWatts, r.GpuName);
                (snap.CpuLimitC, snap.CpuHeatFlag) = (r.CpuLimitC, r.CpuHeatFlag);
                snap.Fans = r.Fans.Select(f => new FanReading { Name = f.Name, Rpm = f.Rpm }).ToList();
                if (snap.Battery != null) snap.Battery.Watts = r.BatteryWatts;
            }
            catch (Exception ex) { SensorError = ex.Message; } // blanks this sample's sensor readings only
        }

        ReadNetwork(snap);

        if (!_drivesReading && DateTime.UtcNow - _drivesReadAt > TimeSpan.FromSeconds(30))
        {
            _drivesReading = true;
            Task.Run(() => { try { _drives = ReadDrives(); } finally { (_drivesReadAt, _drivesReading) = (DateTime.UtcNow, false); } });
        }
        snap.Drives = _drives;
        if (_diskHealth.IsCompletedSuccessfully && _diskHealth.Result is { } health) snap.DriveHealth = health.Latest();
        snap.Peripherals = _peripherals.Latest();

        // Frames per second: the games', and the one in front's — a game being played.
        var frontWindow = GetForegroundWindow();
        GetWindowThreadProcessId(frontWindow, out int front);
        snap.FpsByPid = _fps.Read(front, frontWindow);
        if (snap.FpsByPid.TryGetValue(front, out double fps) && fps >= 1)
        {
            snap.Fps = fps;
            try { using var p = Process.GetProcessById(front); snap.FpsApp = p.ProcessName; }
            catch (ArgumentException) { } // closed this very moment
        }

        if (withProcesses) snap.Processes = _processes.Sample(snap.GpuByPid, snap.FpsByPid);
        return snap;
    }

    private void ReadDisks(ResourceSnapshot snap)
    {
        // Instances read "0 C: D:"; each counter lists them in the same order, but match by name to be safe.
        var read = _query.ReadArray(_diskRead).ToDictionary(i => i.Instance, i => i.Value);
        var write = _query.ReadArray(_diskWrite).ToDictionary(i => i.Instance, i => i.Value);
        var latency = _query.ReadArray(_diskLatency).ToDictionary(i => i.Instance, i => i.Value);
        foreach (var (instance, active) in _query.ReadArray(_diskActive))
        {
            if (instance == "_Total") continue;
            int space = instance.IndexOf(' ');
            snap.Disks.Add(new DiskSnapshot
            {
                Name = "Disk " + (space < 0 ? instance : instance[..space]),
                Letters = space < 0 ? "" : instance[(space + 1)..].Trim(),
                ActivePercent = Math.Min(100, active),
                ReadMBs = read.GetValueOrDefault(instance) / 1048576.0,
                WriteMBs = write.GetValueOrDefault(instance) / 1048576.0,
                LatencyMs = latency.GetValueOrDefault(instance) * 1000.0,
            });
        }
    }

    private void ReadGpu(ResourceSnapshot snap)
    {
        // "pid_1234_luid_0x…_phys_0_eng_0_engtype_3D": each engine's load, per process. An engine's load is the sum
        // of its processes'; a kind's (Copy, Video…) is its busiest engine's, as Task Manager draws them.
        var engines = new Dictionary<string, double>();
        foreach (var (instance, value) in _query.ReadArray(_gpuEngines))
        {
            int luid = instance.IndexOf("luid_", StringComparison.Ordinal), type = instance.LastIndexOf("engtype_", StringComparison.Ordinal);
            if (luid >= 0 && type >= 0)
            {
                string engine = instance[luid..];
                engines[engine] = engines.GetValueOrDefault(engine) + value;
            }
            if (!instance.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase)) continue;
            _gpuSeen = true;
            if (value <= 0) continue;
            var digits = instance.AsSpan(instance.StartsWith("pid_") ? 4 : 0);
            int pid = int.TryParse(digits[..Math.Max(0, digits.IndexOf('_'))], out int n) ? n : 0;
            snap.GpuByPid[pid] = snap.GpuByPid.GetValueOrDefault(pid) + value;
        }
        snap.GpuAvailable = _gpuSeen;
        if (!_gpuSeen) return;
        snap.GpuPercent = Math.Min(100, snap.GpuByPid.Values.Sum());
        snap.GpuMemUsedGB = _query.ReadArray(_gpuMemory).Sum(i => i.Value) / 1073741824.0;
        snap.GpuSharedGB = _query.ReadArray(_gpuShared).Sum(i => i.Value) / 1073741824.0;
        foreach (var (engine, value) in engines)
        {
            string type = engine[(engine.LastIndexOf("engtype_", StringComparison.Ordinal) + "engtype_".Length)..];
            string kind = type.StartsWith("Compute", StringComparison.OrdinalIgnoreCase) ? "Compute"
                : type.StartsWith("Video", StringComparison.OrdinalIgnoreCase) ? "Video" : type;
            if (kind is "3D" or "Copy" or "Compute" or "Video")
                snap.GpuEngines[kind] = Math.Min(100, Math.Max(snap.GpuEngines.GetValueOrDefault(kind), value));
        }
    }

    /// <summary>Windows' own battery report: always there on a laptop, no driver needed (the sensor library adds the rate).</summary>
    private static void ReadBattery(ResourceSnapshot snap)
    {
        var power = System.Windows.Forms.SystemInformation.PowerStatus;
        if (power.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) || power.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.Unknown)) return;
        snap.Battery = new BatteryReading
        {
            Percent = power.BatteryLifePercent * 100,
            PluggedIn = power.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online,
            Charging = power.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.Charging),
            MinutesLeft = power.BatteryLifeRemaining > 0 ? power.BatteryLifeRemaining / 60.0 : double.NaN,
        };
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => _nicsChanged = true;

    /// <summary>The adapters that are up, minus loopback — listed again only when Windows says the network changed, or every 30 s.</summary>
    private static NetworkInterface[] ReadNics() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray();

    private void ReadNetwork(ResourceSnapshot snap)
    {
        if (_nicsChanged || DateTime.UtcNow - _nicsReadAt > TimeSpan.FromSeconds(30))
            (_nicsChanged, _nics, _nicsReadAt) = (false, ReadNics(), DateTime.UtcNow);
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Max(0.001, (now - _netAt) / (double)Stopwatch.Frequency);
        _netAt = now;
        var gateways = _gatewayMs;
        foreach (var nic in _nics)
        {
            IPInterfaceStatistics stats;
            try { stats = nic.GetIPStatistics(); }
            catch (NetworkInformationException) { _nicsChanged = true; continue; } // gone since it was listed
            var (prevSent, prevRecv) = _lastNetBytes.TryGetValue(nic.Id, out var v) ? v : (stats.BytesSent, stats.BytesReceived);
            _lastNetBytes[nic.Id] = (stats.BytesSent, stats.BytesReceived);

            double upMbps = Math.Max(0, (stats.BytesSent - prevSent) * 8 / seconds / 1_000_000);
            double downMbps = Math.Max(0, (stats.BytesReceived - prevRecv) * 8 / seconds / 1_000_000);
            if (upMbps < 0.01 && downMbps < 0.01 && nic.Speed <= 0) continue;

            bool pinged = gateways.TryGetValue(nic.Id, out double ms);
            snap.Nets.Add(new NetSnapshot
            {
                Name = nic.Name,
                Model = nic.Description,
                UpMbps = upMbps,
                DownMbps = downMbps,
                LinkSpeedMbps = nic.Speed / 1_000_000.0,
                LatencyMs = pinged ? ms : 0,
                LatencyAvailable = pinged,
            });
        }
    }

    /// <summary>
    /// Round-trip time to each adapter's default gateway — the closest thing to a per-adapter "latency" a NIC
    /// exposes — every 2 seconds, off the sampling thread: a gateway that doesn't answer costs its 300 ms here.
    /// </summary>
    private async Task PingGateways(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var pings = _nics.Select(async nic =>
                {
                    IPAddress? gateway = null;
                    try { gateway = nic.GetIPProperties().GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address; }
                    catch (NetworkInformationException) { }
                    if (gateway == null) return (nic.Id, Ms: double.NaN);
                    try
                    {
                        using var ping = new Ping();
                        var reply = await ping.SendPingAsync(gateway, 300);
                        return (nic.Id, Ms: reply.Status == IPStatus.Success ? reply.RoundtripTime : double.NaN);
                    }
                    catch (PingException) { return (nic.Id, Ms: double.NaN); }
                });
                _gatewayMs = (await Task.WhenAll(pings)).Where(p => !double.IsNaN(p.Ms)).ToDictionary(p => p.Id, p => p.Ms);
                await Task.Delay(2000, stop);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Base clock speed in MHz, from the same registry value Task Manager reads (~MHz under the first logical processor's key).</summary>
    private static double ReadBaseClockMHz()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return key?.GetValue("~MHz") is int mhz ? mhz : 0;
    }

    private static string? ReadCpuName()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return (key?.GetValue("ProcessorNameString") as string)?.Trim();
    }

    private static List<DriveSpace> ReadDrives()
    {
        var drives = new List<DriveSpace>();
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
            try
            {
                if (d.IsReady) drives.Add(new DriveSpace { Name = d.Name.TrimEnd('\\'), FreeGB = d.AvailableFreeSpace / 1073741824.0, TotalGB = d.TotalSize / 1073741824.0 });
            }
            catch (IOException) { } // went away between listing and reading
        return drives;
    }

    /// <summary>
    /// Each logical processor in order. A core whose reading comes back invalid this once reads 0 instead of
    /// being left out, which would shift every core after it onto its neighbour's chart.
    /// </summary>
    private static List<double> PerCore(List<(string Instance, double Value)> items)
    {
        var cores = new double[Environment.ProcessorCount];
        foreach (var (instance, value) in items)
            if (int.TryParse(instance, out int n) && n >= 0 && n < cores.Length) cores[n] = Math.Min(100, value);
        return cores.ToList();
    }

    /// <summary>Ends the sampling, with the sensors still open: see MainWindow's Closed.</summary>
    public void Stop()
    {
        _stop.Cancel();
        _thread?.Join(TimeSpan.FromSeconds(3)); // it may be inside the sensor library; it's a background thread either way
    }

    public void Dispose()
    {
        Stop();
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        if (_thread is { IsAlive: true }) return; // still reading: leave the handles to the process' exit rather than pull them from under it
        _query.Dispose();
        _fps.Dispose();
        _processes.Dispose();
        if (_diskHealth.IsCompletedSuccessfully) _diskHealth.Result?.Dispose();
        if (_sensors.IsCompletedSuccessfully) _sensors.Result?.Dispose();
    }
}
