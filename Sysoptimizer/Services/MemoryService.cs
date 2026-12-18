using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sysoptimizer.Services;

public static class MemoryService
{
    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    public static (int trimmed, long freed) TrimAll()
    {
        int trimmed = 0;
        long freedTotal = 0;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                long before1 = proc.WorkingSet64;
                if (EmptyWorkingSet(proc.Handle))
                {
                    proc.Refresh();
                    freedTotal += Math.Max(0, before1 - proc.WorkingSet64);
                    trimmed++;
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }

        return (trimmed, freedTotal);
    }

    // --- The standby list: emptied as RAMMap's "Empty Standby List" does ---

    [DllImport("ntdll.dll")] private static extern int NtSetSystemInformation(int infoClass, ref int info, int length);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivilege state, int length, IntPtr previous, IntPtr returnLength);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct TokenPrivilege { public int Count; public long Luid; public int Attributes; }

    /// <summary>Null when done; otherwise why not (it needs Sysoptimizer running as administrator).</summary>
    public static string? PurgeStandby()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0020 | 0x0008 /* ADJUST_PRIVILEGES | QUERY */, out var token))
            return $"error {Marshal.GetLastWin32Error()}";
        try
        {
            if (!LookupPrivilegeValue(null, "SeProfileSingleProcessPrivilege", out long luid)) return $"error {Marshal.GetLastWin32Error()}";
            var state = new TokenPrivilege { Count = 1, Luid = luid, Attributes = 2 /* SE_PRIVILEGE_ENABLED */ };
            AdjustTokenPrivileges(token, false, ref state, Marshal.SizeOf<TokenPrivilege>(), IntPtr.Zero, IntPtr.Zero);
            if (Marshal.GetLastWin32Error() != 0) return "it needs Sysoptimizer running as administrator";
            int command = 4; // MemoryPurgeStandbyList
            int status = NtSetSystemInformation(80 /* SystemMemoryListInformation */, ref command, sizeof(int));
            return status == 0 ? null : $"Windows refused it (0x{status:X8})";
        }
        finally { CloseHandle(token); }
    }
}
