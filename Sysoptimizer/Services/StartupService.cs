using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Sysoptimizer.Services;

/// <summary>
/// What starts with Windows, from the places Task Manager reads: the Run keys (this user, all users,
/// 32-bit), both Startup folders, the scheduled tasks that run at sign-in or at boot (Windows' own, under
/// \Microsoft, left out) and the Store apps' startup tasks. On and off is Windows' own switch, the StartupApproved entries, so an item
/// turned off here shows as off in Task Manager too and the other way round. Entries turned off by Sysoptimizer
/// before 1.24 sit in its own backup key; they're listed (as "Off") and turned on the old way.
/// </summary>
public static class StartupService
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32Path = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    private const string BackupPath = @"Software\Sysoptimizer\DisabledStartup";
    public const string LegacyDisabled = "Disabled"; // the Location of an entry in the old backup key

    /// <param name="Location">Where it's registered, as shown: "Registry (current user)", "Startup folder (all users)"…</param>
    /// <param name="Enabled">Windows' switch for it; the old backup entries are always off.</param>
    /// <param name="Path">The program it starts, when the command names one.</param>
    /// <param name="Key">What identifies it to Windows when that isn't its name: a task's path, a package's "family|task id".</param>
    public record StartupItem(string Name, string Command, string Location, bool Enabled = true, string? Publisher = null, bool FileMissing = false, string? Path = null, string? Key = null)
    {
        /// <summary>A PC on an older Sysoptimizer sends no Enabled: its off entries are the backup-key ones.</summary>
        public bool IsOn => Enabled && Location != LegacyDisabled;
    }

    private sealed record Source(RegistryKey Root, string? RunKey, string? Folder, string ApprovedKey, string Location);

    private static IEnumerable<Source> Sources() => new[]
    {
        new Source(Registry.CurrentUser, RunPath, null, "Run", "Registry (current user)"),
        new Source(Registry.LocalMachine, RunPath, null, "Run", "Registry (all users)"),
        new Source(Registry.LocalMachine, Run32Path, null, "Run32", "Registry (all users, 32-bit)"),
        new Source(Registry.CurrentUser, null, Environment.GetFolderPath(Environment.SpecialFolder.Startup), "StartupFolder", "Startup folder (current user)"),
        new Source(Registry.LocalMachine, null, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "StartupFolder", "Startup folder (all users)"),
    };

    public static List<StartupItem> GetItems()
    {
        var items = new List<StartupItem>();
        foreach (var source in Sources())
        {
            using var approved = source.Root.OpenSubKey(ApprovedPath + source.ApprovedKey);
            bool On(string name) => approved?.GetValue(name) is not byte[] { Length: > 0 } state || (state[0] & 1) == 0; // 02/06 on, 03/07 off
            if (source.RunKey != null)
            {
                using var key = source.Root.OpenSubKey(source.RunKey);
                foreach (var name in key?.GetValueNames() ?? Array.Empty<string>())
                    if (key!.GetValue(name) is string command && command.Length > 0)
                        items.Add(Describe(name, command, source.Location, On(name)));
            }
            else if (Directory.Exists(source.Folder))
            {
                foreach (var file in Directory.EnumerateFiles(source.Folder!).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                    items.Add(Describe(System.IO.Path.GetFileNameWithoutExtension(file), file, source.Location, On(System.IO.Path.GetFileName(file)), file));
            }
        }

        items.AddRange(ScheduledTasks());
        items.AddRange(Packages());

        using var backup = Registry.CurrentUser.OpenSubKey(BackupPath);
        foreach (var name in backup?.GetValueNames() ?? Array.Empty<string>())
        {
            string stored = backup!.GetValue(name) as string ?? "";
            string command = stored.Split('|', 2) is { Length: 2 } parts ? parts[1] : stored;
            items.Add(Describe(name, command, LegacyDisabled, false));
        }
        return items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <param name="named">Use the program's own description as the name when it has one (a task's name is often
    /// a code like "StartCN").</param>
    private static StartupItem Describe(string name, string command, string location, bool on, string? file = null, string? key = null, bool named = false)
    {
        string? path = file ?? ProgramOf(command);
        // Store apps' folder can't be read without being their owner: there, not seeing the file proves nothing.
        bool missing = path != null && !File.Exists(path) && !path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
        string? publisher = null;
        if (path != null && !missing)
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                publisher = info.CompanyName?.Trim() is { Length: > 0 } c ? c : null;
                if (named && info.FileDescription?.Trim() is { Length: > 0 } d) name = d;
            }
            catch (FileNotFoundException) { }
        }
        return new StartupItem(name, command, location, on, publisher, missing, path, key);
    }

    /// <summary>The program a command starts: the quoted path, or everything up to the first ".exe".</summary>
    public static string? ProgramOf(string command)
    {
        string c = Environment.ExpandEnvironmentVariables(command.Trim());
        string path;
        if (c.StartsWith('"')) path = c[1..].Split('"')[0];
        else if (c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is int i and >= 0) path = c[..(i + 4)];
        else path = c.Split(' ')[0];
        return System.IO.Path.IsPathRooted(path) ? path : null; // "rundll32 …" and friends: Windows finds those itself
    }

    /// <summary>Flips Windows' own switch for it (the old backup entries go back to their Run key instead).</summary>
    public static void SetEnabled(StartupItem item, bool on)
    {
        if (item.Location == LegacyDisabled)
        {
            if (on) RestoreLegacy(item.Name);
            return;
        }
        if (item.Location.StartsWith(TaskPrefix))
        {
            // The task's own Enabled flag: what Task Scheduler and Task Manager show.
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            service.Connect();
            dynamic task = service.GetFolder(@"\").GetTask(item.Key);
            task.Enabled = on;
            return;
        }
        if (item.Location == PackageLocation)
        {
            // Windows' own switch for a Store app's startup task, as Task Manager and Settings › Startup write it.
            var parts = item.Key!.Split('|', 2);
            using var taskKey = Registry.CurrentUser.CreateSubKey($@"{SystemAppData}\{parts[0]}\{parts[1]}");
            taskKey.SetValue("State", on ? 2 : 1, RegistryValueKind.DWord);
            return;
        }
        var source = Sources().First(s => s.Location == item.Location);
        string valueName = source.Folder != null ? System.IO.Path.GetFileName(item.Command) : item.Name;
        using var approved = source.Root.CreateSubKey(ApprovedPath + source.ApprovedKey);
        // Task Manager's layout: the state byte, three zero bytes, and when it was turned off (zero when on).
        var state = new byte[12];
        state[0] = (byte)(on ? 2 : 3);
        if (!on) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(state, 4);
        approved.SetValue(valueName, state, RegistryValueKind.Binary);
    }

    /// <summary>
    /// Takes it out of Windows' startup for good: the Run value, the Startup folder shortcut, or the scheduled task.
    /// A Store app's startup task belongs to its package and can only be turned off.
    /// </summary>
    public static void Delete(StartupItem item)
    {
        if (item.Location == PackageLocation) throw new InvalidOperationException("a Store app's startup task can only be turned off");
        if (item.Location == LegacyDisabled)
        {
            using var backup = Registry.CurrentUser.OpenSubKey(BackupPath, writable: true);
            backup?.DeleteValue(item.Name, false);
            return;
        }
        if (item.Location.StartsWith(TaskPrefix))
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            service.Connect();
            int cut = item.Key!.LastIndexOf('\\');
            service.GetFolder(cut <= 0 ? @"\" : item.Key[..cut]).DeleteTask(item.Key[(cut + 1)..], 0);
            return;
        }
        var source = Sources().First(s => s.Location == item.Location);
        string valueName = source.Folder != null ? System.IO.Path.GetFileName(item.Command) : item.Name;
        if (source.Folder != null) File.Delete(System.IO.Path.Combine(source.Folder, valueName));
        else
        {
            using var run = source.Root.OpenSubKey(source.RunKey!, writable: true);
            run?.DeleteValue(item.Name, false);
        }
        using var approved = source.Root.OpenSubKey(ApprovedPath + source.ApprovedKey, writable: true);
        approved?.DeleteValue(valueName, false);
    }

    // --- Scheduled tasks ---

    private const string TaskPrefix = "Scheduled task";

    /// <summary>
    /// The tasks set to run at sign-in (trigger 9) or at boot (8) that start a program, read through Task
    /// Scheduler's own COM service. Windows' own (under \Microsoft) are left out, as Task Manager does.
    /// </summary>
    private static List<StartupItem> ScheduledTasks()
    {
        var items = new List<StartupItem>();
        dynamic service;
        try
        {
            service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            service.Connect();
        }
        catch (COMException ex) { AppLog.Write($"Startup: Task Scheduler unavailable — {ex.Message}"); return items; }

        void Walk(dynamic folder)
        {
            if (((string)folder.Path).StartsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                foreach (dynamic task in folder.GetTasks(1)) // 1: hidden ones too
                {
                    dynamic definition = task.Definition;
                    string? logonUser = null;
                    bool starts = false;
                    foreach (dynamic trigger in definition.Triggers)
                    {
                        int type = trigger.Type;
                        if (type == 8) starts = true;
                        else if (type == 9) { starts = true; logonUser ??= (string?)trigger.UserId ?? ""; }
                    }
                    if (!starts) continue;
                    foreach (dynamic action in definition.Actions)
                    {
                        if ((int)action.Type != 0) continue; // 0: start a program
                        string path = ((string?)action.Path ?? "").Trim(), args = ((string?)action.Arguments ?? "").Trim();
                        if (path.Length == 0) continue;
                        string command = (path.Contains(' ') && !path.StartsWith('"') ? $"\"{path}\"" : path) + (args.Length > 0 ? " " + args : "");
                        string runAs = (string?)definition.Principal.UserId ?? "";
                        string who = runAs is "S-1-5-18" || runAs.EndsWith("SYSTEM", StringComparison.OrdinalIgnoreCase) ? "SYSTEM"
                            : string.IsNullOrEmpty(logonUser) ? "all users" : "current user";
                        items.Add(Describe((string)task.Name, command, $"{TaskPrefix} ({who})", (bool)task.Enabled, key: (string)task.Path, named: true));
                        break; // one row per task, for its first program
                    }
                }
                foreach (dynamic sub in folder.GetFolders(0)) Walk(sub);
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
            {
                // A folder this account may not read: the rest are still listed.
            }
        }
        Walk(service.GetFolder(@"\"));
        return items;
    }

    // --- Every scheduled task (the Tasks page in Tools) ---

    /// <summary>One task as the Tasks page lists it; Path is Task Scheduler's own, "\\Folder\\Name".</summary>
    public sealed record TaskEntry(string Path, string Name, string Folder, bool Enabled, string State, string NextRun, string LastRun, string Action);

    private static dynamic TaskService()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        service.Connect();
        return service;
    }

    /// <summary>Every task this account can read; Windows' own (under \\Microsoft) only when asked.</summary>
    public static List<TaskEntry> AllTasks(bool windowsOwn)
    {
        var items = new List<TaskEntry>();
        static string When(DateTime time) => time.Year < 2000 ? "" : time.ToString("g");
        void Walk(dynamic folder)
        {
            string path = folder.Path;
            if (!windowsOwn && path.StartsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                foreach (dynamic task in folder.GetTasks(1)) // 1: hidden ones too
                {
                    string action = "";
                    foreach (dynamic a in task.Definition.Actions)
                    {
                        action = (int)a.Type == 0 ? $"{(string?)a.Path} {(string?)a.Arguments}".Trim() : "(a COM handler or a message)";
                        break;
                    }
                    int state = task.State, result = task.LastTaskResult;
                    DateTime last = task.LastRunTime;
                    string lastText = When(last);
                    if (lastText.Length > 0) lastText += result == 0 ? " · OK" : $" · 0x{result:X}";
                    items.Add(new TaskEntry((string)task.Path, (string)task.Name, path, (bool)task.Enabled,
                        state switch { 1 => "Off", 2 => "Queued", 4 => "Running", _ => "Ready" }, When(task.NextRunTime), lastText, action));
                }
                foreach (dynamic sub in folder.GetFolders(0)) Walk(sub);
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException) { } // a folder this account may not read
        }
        Walk(TaskService().GetFolder(@"\"));
        return items;
    }

    public static void RunTask(string path) => TaskService().GetFolder(@"\").GetTask(path).Run(null);

    public static void SetTaskEnabled(string path, bool on) => TaskService().GetFolder(@"\").GetTask(path).Enabled = on;

    public static void DeleteTask(string path)
    {
        int cut = path.LastIndexOf('\\');
        TaskService().GetFolder(cut <= 0 ? @"\" : path[..cut]).DeleteTask(path[(cut + 1)..], 0);
    }

    // --- Store apps ---

    private const string PackageLocation = "App package (current user)";
    private const string AppModel = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel";
    private const string SystemAppData = AppModel + @"\SystemAppData";

    /// <summary>
    /// The installed Store apps that declare a startup task (windows.startupTask in their manifest), with Windows'
    /// switch for each: 2 or 4 on, 0, 1 or 3 off; never set yet, the manifest's own default.
    /// </summary>
    private static List<StartupItem> Packages()
    {
        var items = new List<StartupItem>();
        using var packages = Registry.CurrentUser.OpenSubKey(AppModel + @"\Repository\Packages");
        if (packages == null) return items;
        foreach (string fullName in packages.GetSubKeyNames())
        {
            using var package = packages.OpenSubKey(fullName);
            if (package?.GetValue("PackageRootFolder") is not string root) continue;
            string manifestPath = System.IO.Path.Combine(root, "AppxManifest.xml");
            if (!File.Exists(manifestPath)) continue;
            XDocument manifest;
            try { manifest = XDocument.Load(manifestPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { continue; }

            var parts = fullName.Split('_');
            string family = $"{parts[0]}_{parts[^1]}"; // name_publisherId
            string? publisher = manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value;
            foreach (var extension in manifest.Descendants().Where(e => e.Name.LocalName == "Extension" && (string?)e.Attribute("Category") == "windows.startupTask"))
            {
                var task = extension.Descendants().FirstOrDefault(e => e.Name.LocalName == "StartupTask");
                // The program is on the extension, or else on the app it belongs to.
                string? taskId = (string?)task?.Attribute("TaskId"),
                    exe = (string?)extension.Attribute("Executable") ?? (string?)extension.Ancestors().FirstOrDefault(e => e.Name.LocalName == "Application")?.Attribute("Executable");
                if (taskId == null || exe == null) continue;
                string name = Resolve(fullName, parts[0], (string?)task!.Attribute("DisplayName"))
                    ?? Resolve(fullName, parts[0], package.GetValue("DisplayName") as string) ?? parts[0];
                using var stateKey = Registry.CurrentUser.OpenSubKey($@"{SystemAppData}\{family}\{taskId}");
                bool on = stateKey?.GetValue("State") is int state ? state is 2 or 4 : (string?)task.Attribute("Enabled") == "true";
                string program = System.IO.Path.Combine(root, exe);
                items.Add(new StartupItem(name, $"\"{program}\"", PackageLocation, on,
                    Resolve(fullName, parts[0], publisher), !File.Exists(program), program, $"{family}|{taskId}"));
            }
        }
        // An app updated in place can have two versions registered for a moment: one row per task.
        return items.GroupBy(i => i.Key).Select(g => g.First()).ToList();
    }

    /// <summary>A manifest string, with "ms-resource:" ones looked up in the package's resources.</summary>
    private static string? Resolve(string fullName, string packageName, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!text.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return text;
        string id = text["ms-resource:".Length..];
        string uri = id.StartsWith("//") ? $"ms-resource:{id}"
            : id.Contains('/') ? $"ms-resource://{packageName}/{id.TrimStart('/')}"
            : $"ms-resource://{packageName}/Resources/{id}";
        var buffer = new StringBuilder(512);
        return SHLoadIndirectString($"@{{{fullName}? {uri}}}", buffer, buffer.Capacity, IntPtr.Zero) == 0 && buffer.Length > 0 ? buffer.ToString() : null;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string source, StringBuilder output, int size, IntPtr reserved);

    private static void RestoreLegacy(string name)
    {
        using var backupKey = Registry.CurrentUser.OpenSubKey(BackupPath, writable: true);
        if (backupKey?.GetValue(name) is not string stored) return;
        var parts = stored.Split('|', 2);
        var (location, command) = parts.Length == 2 ? (parts[0], parts[1]) : ("Current user", parts[0]);
        using var runKey = (location == "All users" ? Registry.LocalMachine : Registry.CurrentUser).CreateSubKey(RunPath);
        runKey.SetValue(name, command, RegistryValueKind.String);
        backupKey.DeleteValue(name, throwOnMissingValue: false);
    }
}
