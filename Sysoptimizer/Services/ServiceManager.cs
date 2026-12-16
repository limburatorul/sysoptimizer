using System.Diagnostics;
using System.Management;

namespace Sysoptimizer.Services;

public static class ServiceManager
{
    // DefaultStart is Windows' own startup type, what "Re-enable" puts back.
    public static readonly (string Key, string Name, string Description, string DefaultStart)[] KnownServices =
    {
        ("DiagTrack", "Connected User Experiences and Telemetry", "Sends diagnostic and usage data to Microsoft", "auto"),
        ("dmwappushservice", "WAP Push Message Routing", "Device-management push service, rarely needed at home", "demand"),
        ("SysMain", "SysMain (Superfetch)", "Preloads often-used apps into RAM; helps most on hard drives, less on SSDs", "auto"),
        ("WSearch", "Windows Search", "Indexes files so search is fast; without it, Start and Explorer search are slower", "delayed-auto"),
        ("Fax", "Fax", "Fax service, almost never used", "demand"),
        ("RemoteRegistry", "Remote Registry", "Allows the registry to be edited remotely", "demand"),
        ("MapsBroker", "Downloaded Maps Manager", "Updates downloaded offline maps", "delayed-auto"),
        ("PrintNotify", "Printer Extensions and Notifications", "Printer notifications; not needed without a printer", "demand"),
        ("RetailDemo", "Retail Demo Service", "Store-display demo mode", "demand"),
        ("WerSvc", "Windows Error Reporting Service", "Sends error reports to Microsoft", "demand"),
    };

    /// <param name="Key">The service's own name (wuauserv); <paramref name="Name"/> is what Windows shows (Windows Update).</param>
    public sealed record ServiceInfo(string Key, string Name, int Pid, string Status, string StartType, string? Description);

    /// <summary>Every service Windows has, as services.msc lists them: one WMI query, about a tenth of a second.</summary>
    public static List<ServiceInfo> ListAll()
    {
        using var searcher = new ManagementObjectSearcher("SELECT Name, DisplayName, ProcessId, State, StartMode, DelayedAutoStart, Description FROM Win32_Service");
        var list = new List<ServiceInfo>();
        foreach (ManagementObject s in searcher.Get())
        {
            using (s)
            {
                string start = s["StartMode"]?.ToString() switch
                {
                    "Auto" => s["DelayedAutoStart"] is true ? "Automatic (Delayed Start)" : "Automatic",
                    "Manual" => "Manual", "Disabled" => "Disabled", "Boot" or "System" => "Boot", var other => other ?? "",
                };
                string state = s["State"]?.ToString() switch { "Start Pending" => "Starting", "Stop Pending" => "Stopping", var other => other ?? "" };
                list.Add(new ServiceInfo(s["Name"]?.ToString() ?? "", s["DisplayName"]?.ToString() ?? "", Convert.ToInt32(s["ProcessId"] ?? 0), state, start,
                    s["Description"]?.ToString() is { Length: > 0 } d ? d : null));
            }
        }
        return list.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static void Start(string serviceName) => RunSc($"start \"{serviceName}\"");
    public static void Stop(string serviceName) => RunSc($"stop \"{serviceName}\"");

    /// <summary>Stops it, waits up to 10 s for it to be stopped, then starts it.</summary>
    public static void Restart(string serviceName)
    {
        Stop(serviceName);
        for (int i = 0; i < 20 && GetStatus(serviceName) != "Stopped"; i++) Thread.Sleep(500);
        Start(serviceName);
    }

    public static string GetStatus(string serviceName)
    {
        var output = RunSc($"query \"{serviceName}\"");
        if (output.Contains("does not exist") || output.Length == 0) return "Absent";
        if (output.Contains("RUNNING")) return "Running";
        if (output.Contains("STOPPED")) return "Stopped";
        return "Unknown";
    }

    public static void StopAndDisable(string serviceName)
    {
        RunSc($"stop \"{serviceName}\"");
        RunSc($"config \"{serviceName}\" start= disabled");
    }

    /// <summary>"auto", "delayed-auto", "demand" (Manual) or "disabled"; sc's words. Returns sc's complaint, or null.</summary>
    public static string? SetStartType(string serviceName, string start)
    {
        var output = RunSc($"config \"{serviceName}\" start= {start}");
        return output.Contains("SUCCESS") ? null : output.Trim().Split('\n').LastOrDefault()?.Trim() ?? "sc failed";
    }

    /// <summary>Removes the service from Windows (sc delete): it goes once it has stopped. Returns sc's complaint, or null.</summary>
    public static string? Delete(string serviceName)
    {
        RunSc($"stop \"{serviceName}\"");
        var output = RunSc($"delete \"{serviceName}\"");
        return output.Contains("SUCCESS") ? null : output.Trim().Split('\n').LastOrDefault()?.Trim() ?? "sc failed";
    }

    public static void EnableAndStart(string serviceName)
    {
        var start = KnownServices.FirstOrDefault(s => s.Key == serviceName).DefaultStart ?? "demand";
        RunSc($"config \"{serviceName}\" start= {start}");
        RunSc($"start \"{serviceName}\"");
    }

    private static string RunSc(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            return output;
        }
        catch
        {
            return "";
        }
    }
}
