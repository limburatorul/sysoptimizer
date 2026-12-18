using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace Sysoptimizer.Services;

/// <summary>
/// Recording in the background: start hidden in the tray at every logon so the history has no gaps. The app
/// needs admin, and Windows silently skips elevated apps in the Run key — a scheduled task with
/// "highest privileges" is the supported way to start one at logon without a UAC prompt.
/// </summary>
public static class BackgroundMode
{
    private const string TaskName = "Sysoptimizer";
    public const string TrayArgument = "--tray";

    public const string ShowTaskName = "Sysoptimizer Show";

    /// <summary>
    /// A second task, with no trigger, that opens the window: what Ctrl+Shift+Esc runs once Sysoptimizer stands in for
    /// Task Manager. Windows starts the stand-in unelevated, and an app that needs admin can't start from there
    /// without a UAC prompt; a task with highest privileges can. Parallel, so it runs while the logon task's copy does
    /// (that copy then comes to the front, as for any second start).
    /// </summary>
    /// <returns>Null on success, otherwise schtasks' error.</returns>
    public static string? RegisterShow() => Create(ShowTaskName, trigger: "", policy: "Parallel", arguments: "");

    public static void RemoveShow() => Schtasks($"/Delete /TN \"{ShowTaskName}\" /F");

    public const string FansTaskName = "Sysoptimizer fans";
    public const string FansArgument = "--fans";

    /// <summary>
    /// A task that starts with Windows, as SYSTEM, before anyone signs in: Sysoptimizer with no window, keeping the fans
    /// on their curves (FanControl runs as a service for the same reason) until the signed-in app takes them over.
    /// </summary>
    /// <param name="fansFile">The signed-in user's fans.json: SYSTEM's own AppData is somewhere else.</param>
    public static string? RegisterFans(string fansFile) => Create(FansTaskName, trigger: "<Triggers><BootTrigger><Enabled>true</Enabled></BootTrigger></Triggers>",
        policy: "IgnoreNew", arguments: $"{FansArgument} \"{SecurityElement.Escape(fansFile)}\"", asSystem: true);

    public static void RemoveFans() => Schtasks($"/Delete /TN \"{FansTaskName}\" /F");

    /// <summary>
    /// Whether the boot task is there; when it is, it's started too (a no-op while it runs), as an update or a
    /// crash ends it and it would otherwise wait for the next boot to keep the fans after a sign-out.
    /// </summary>
    public static bool FansRegistered()
    {
        if (!Schtasks($"/Query /TN \"{FansTaskName}\"").Item1) return false;
        Schtasks($"/Run /TN \"{FansTaskName}\"");
        return true;
    }

    /// <returns>Null on success, otherwise schtasks' error.</returns>
    public static string? Register()
        => Create(TaskName, trigger: "<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>", policy: "IgnoreNew", arguments: TrayArgument);

    private static string? Create(string taskName, string trigger, string policy, string arguments, bool asSystem = false)
    {
        // Built as XML rather than schtasks flags: the flag form leaves the defaults that would kill a
        // tray app — stop after 3 days, don't start on battery, stop when unplugged.
        string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              {trigger.Replace("{user}", user)}
              <Principals><Principal id="Author">{(asSystem ? "<UserId>S-1-5-18</UserId>" : $"<UserId>{user}</UserId><LogonType>InteractiveToken</LogonType>")}<RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>{policy}</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(Environment.ProcessPath)}</Command><Arguments>{arguments}</Arguments></Exec></Actions>
            </Task>
            """;
        string file = Path.Combine(Path.GetTempPath(), "sysoptimizer-task.xml");
        File.WriteAllText(file, xml, Encoding.Unicode);
        try
        {
            var (ok, output) = Schtasks($"/Create /TN \"{taskName}\" /XML \"{file}\" /F");
            if (!ok) return output;
        }
        finally { File.Delete(file); }
        return null;
    }

    private static (bool, string) Schtasks(string args)
    {
        using var proc = Process.Start(new ProcessStartInfo("schtasks.exe", args)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        string output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode == 0, output.Trim());
    }
}
