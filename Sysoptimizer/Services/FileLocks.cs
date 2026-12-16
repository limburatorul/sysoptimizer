using System.IO;
using System.Runtime.InteropServices;

namespace Sysoptimizer.Services;

/// <summary>Which processes have a file open, from Windows' Restart Manager — what installers ask before replacing a file.</summary>
public static class FileLocks
{
    public sealed record Holder(int Pid, string Name);

    /// <summary>The holders of the files, or of every file in the folders (the first 1000).</summary>
    public static List<Holder> Find(IEnumerable<string> paths)
    {
        var files = paths.SelectMany(p => Directory.Exists(p)
                ? Directory.EnumerateFiles(p, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                : new[] { p })
            .Take(1000).ToArray();
        if (files.Length == 0) return new();
        int error = RmStartSession(out uint session, 0, Guid.NewGuid().ToString("N"));
        if (error != 0) throw new IOException($"Restart Manager refused (error {error})");
        try
        {
            error = RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null);
            if (error != 0) throw new IOException($"Restart Manager refused the files (error {error})");
            uint needed = 0, count = 0;
            error = RmGetList(session, out needed, ref count, null, out _);
            if (error == 0) return new();
            if (error != 234 /* ERROR_MORE_DATA */) throw new IOException($"Restart Manager couldn't list them (error {error})");
            var infos = new ProcessInfo[needed];
            count = needed;
            error = RmGetList(session, out needed, ref count, infos, out _);
            if (error != 0) throw new IOException($"Restart Manager couldn't list them (error {error})");
            return infos.Take((int)count).Select(i => new Holder(i.Process.Pid, i.AppName)).DistinctBy(h => h.Pid).ToList();
        }
        finally { RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess { public int Pid; public System.Runtime.InteropServices.ComTypes.FILETIME Started; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public UniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceShortName;
        public int ApplicationType;
        public uint AppStatus, SessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmStartSession(out uint session, int flags, string key);
    [DllImport("rstrtmgr.dll")] private static extern int RmEndSession(uint session);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] fileNames, uint apps, UniqueProcess[]? applications, uint services, string[]? serviceNames);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? infos, out uint rebootReasons);
}
