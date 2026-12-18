using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using Sysoptimizer.Models;

namespace Sysoptimizer.Services;

public static class TweakService
{
    public static List<Tweak> GetTweaks() => new()
    {
        new Tweak
        {
            Name = "Windows telemetry",
            Risk = "Safe", Minimal = true,
            Description = "Sets diagnostic data to the lowest level Windows allows: off on Enterprise and Education, Required only on Home and Pro",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry") == 0,
            Apply = () => WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
            Revert = () => DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry"),
        },
        new Tweak
        {
            Name = "Cortana and web search in Start",
            Risk = "Safe", Minimal = true,
            Description = "Turns off Cortana and web results in the Start menu",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana") == 0,
            Apply = () =>
            {
                WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana", 0);
                WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb", 0);
            },
            Revert = () =>
            {
                DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana");
                DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb");
            },
        },
        new Tweak
        {
            Name = "Xbox Game Bar / Game DVR",
            Risk = "Safe",
            Description = "Stops Game Bar's background recording, which uses CPU/GPU",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled") == 0,
            Apply = () => WriteDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 0),
            Revert = () => WriteDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", 1),
        },
        new Tweak
        {
            Name = "Animations and transparency",
            Risk = "Safe",
            Description = "Disables window animations and transparency for a snappier desktop",
            IsApplied = () => ReadString(Registry.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate") == "0",
            Apply = () =>
            {
                WriteString(Registry.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0");
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAnimations", 0);
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 0);
            },
            Revert = () =>
            {
                WriteString(Registry.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "1");
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAnimations", 1);
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1);
            },
        },
        new Tweak
        {
            Name = "Ads and suggestions in Start / lock screen",
            Risk = "Safe", Minimal = true,
            Description = "Turns off suggested apps and promoted content from Windows",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled") == 0,
            Apply = () =>
            {
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0);
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SilentInstalledAppsEnabled", 0);
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 0);
            },
            Revert = () =>
            {
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 1);
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SilentInstalledAppsEnabled", 1);
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 1);
            },
        },
        new Tweak
        {
            Name = "Hibernation",
            Risk = "Caution",
            Description = "Disables hibernation and removes hiberfil.sys, freeing disk space; Fast Startup and hybrid sleep go with it",
            IsApplied = () => !File.Exists(Path.Combine(Environment.GetEnvironmentVariable("SystemDrive") ?? "C:", "hiberfil.sys")),
            Apply = () => RunPowercfg("/hibernate off"),
            Revert = () => RunPowercfg("/hibernate on"),
        },
        new Tweak
        {
            Name = "Activity history",
            Risk = "Safe", Minimal = true,
            Description = "Stops Windows from recording and syncing your activity timeline",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed") == 0,
            Apply = () =>
            {
                WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 0);
                WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0);
                WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0);
            },
            Revert = () =>
            {
                DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed");
                DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities");
                DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities");
            },
        },
        new Tweak
        {
            Name = "Location tracking",
            Risk = "Caution",
            Description = "Denies apps and Windows access to your location",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation") == 1,
            Apply = () => WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation", 1),
            Revert = () => DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation"),
        },
        new Tweak
        {
            Name = "Storage Sense",
            Risk = "Safe",
            Description = "Stops Windows from automatically deleting files it thinks are junk",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01") == 0,
            Apply = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01", 0),
            Revert = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01", 1),
        },
        new Tweak
        {
            Name = "Background apps",
            Risk = "Caution",
            Description = "Blocks apps from running or sending notifications in the background",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsRunInBackground") == 2,
            Apply = () => WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsRunInBackground", 2),
            Revert = () => DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsRunInBackground"),
        },
        new Tweak
        {
            Name = "Notification toasts",
            Risk = "Caution",
            Description = "Turns off popup notifications from apps and Windows",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled") == 0,
            Apply = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 0),
            Revert = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 1),
        },
        new Tweak
        {
            Name = "Power throttling",
            Risk = "Caution",
            Description = "Stops Windows from deliberately slowing down background processes to save power",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff") == 1,
            Apply = () => WriteDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 1),
            Revert = () => DeleteValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff"),
        },
        new Tweak
        {
            Name = "Show hidden files and extensions",
            Risk = "Safe",
            Description = "Explorer shows hidden files and real file extensions instead of guessing for you",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Hidden") == 1,
            Apply = () =>
            {
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Hidden", 1);
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", 0);
            },
            Revert = () =>
            {
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Hidden", 2);
                WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", 1);
            },
        },
        new Tweak
        {
            Name = "\"End task\" on taskbar right-click",
            Risk = "Safe",
            Description = "Adds End Task to a taskbar app's right-click menu, without opening Task Manager",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask") == 1,
            Apply = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", 1),
            Revert = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", 0),
        },
        new Tweak
        {
            Name = "Classic right-click menu (Windows 11)",
            Risk = "Safe",
            Description = "Brings back the full context menu instead of the shortened Windows 11 one",
            IsApplied = () => Registry.CurrentUser.OpenSubKey(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32") != null,
            Apply = () => WriteString(Registry.CurrentUser, @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", "", ""),
            Revert = () => Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}", throwOnMissingSubKey: false),
        },
        new Tweak
        {
            Name = "Startup app delay",
            Risk = "Safe",
            Description = "Removes Explorer's built-in delay before launching startup apps — a leftover from spreading out disk I/O on old HDDs",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec") == 0,
            Apply = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", 0),
            Revert = () => DeleteValue(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec"),
        },
        new Tweak
        {
            Name = "Windows Recall",
            Risk = "Safe", Minimal = true,
            Description = "Disables Recall's continuous screen snapshotting (Copilot+ PCs)",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis") == 1,
            Apply = () => WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
            Revert = () => DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis"),
        },
        // --- Gaming ---
        new Tweak
        {
            Name = "Game Mode",
            Risk = "Safe",
            Description = "Lets Windows put the game in front first: background updates and driver installs wait. On by default; this keeps it on",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled") != 0,
            Apply = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1),
            Revert = () => WriteDword(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 0),
        },
        new Tweak
        {
            Name = "Hardware-accelerated GPU scheduling",
            Risk = "Caution",
            Description = "The graphics card schedules its own work, which can lower latency in games; some older drivers stutter with it. Takes effect after a restart",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode") == 2,
            Apply = () => WriteDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2),
            Revert = () => WriteDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 1),
        },
        new Tweak
        {
            Name = "Mouse acceleration",
            Risk = "Caution",
            Description = "Turns off \"Enhance pointer precision\": the pointer moves as far as the mouse does, however fast, as most games expect. It will feel different",
            IsApplied = () => ReadString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed") == "0",
            Apply = () =>
            {
                WriteString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed", "0");
                WriteString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1", "0");
                WriteString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold2", "0");
            },
            Revert = () =>
            {
                WriteString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseSpeed", "1");
                WriteString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1", "6");
                WriteString(Registry.CurrentUser, @"Control Panel\Mouse", "MouseThreshold2", "10");
            },
        },
        new Tweak
        {
            Name = "Fullscreen optimizations",
            Risk = "Expert",
            Description = "Games in full screen get true exclusive full screen instead of Windows' optimized borderless; can help old games, can break Alt+Tab, HDR and overlays",
            IsApplied = () => ReadDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehaviorMode") == 2,
            Apply = () =>
            {
                WriteDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehaviorMode", 2);
                WriteDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehavior", 2);
                WriteDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_HonorUserFSEBehaviorMode", 1);
            },
            Revert = () =>
            {
                DeleteValue(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehaviorMode");
                DeleteValue(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_FSEBehavior");
                DeleteValue(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_HonorUserFSEBehaviorMode");
            },
        },
        // --- AI ---
        new Tweak
        {
            Name = "Copilot",
            Risk = "Safe", Minimal = true,
            Description = "Turns off Windows Copilot by policy, for every account on this PC",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot") == 1,
            Apply = () =>
            {
                WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
                WriteDword(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
            },
            Revert = () =>
            {
                DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot");
                DeleteValue(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot");
            },
        },
        new Tweak
        {
            Name = "Click to Do",
            Risk = "Safe", Minimal = true,
            Description = "Turns off Click to Do, which reads what's on screen to offer actions on it (Copilot+ PCs)",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo") == 1,
            Apply = () => WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo", 1),
            Revert = () => DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo"),
        },
        new Tweak
        {
            Name = "AI in Edge, Paint and Notepad",
            Risk = "Safe",
            Description = "Edge's sidebar with Copilot, Paint's Cocreator, Image Creator and generative fill, and Notepad's rewrite and summary, off by policy",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\WindowsNotepad", "DisableAIFeatures") == 1,
            Apply = () =>
            {
                WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "HubsSidebarEnabled", 0);
                foreach (var name in PaintAi) WriteDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint", name, 1);
                WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\WindowsNotepad", "DisableAIFeatures", 1);
            },
            Revert = () =>
            {
                DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "HubsSidebarEnabled");
                foreach (var name in PaintAi) DeleteValue(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint", name);
                DeleteValue(Registry.LocalMachine, @"SOFTWARE\Policies\WindowsNotepad", "DisableAIFeatures");
            },
        },
        // --- Power ---
        new Tweak
        {
            Name = "Fast Startup",
            Risk = "Caution",
            Description = "Windows really shuts down instead of half-hibernating: drivers start clean and dual-boot disks unlock; starting from off takes a few seconds longer",
            IsApplied = () => ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled") == 0,
            Apply = () => WriteDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0),
            Revert = () => WriteDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 1),
        },
        new Tweak
        {
            Name = "USB selective suspend",
            Risk = "Caution",
            Description = "Windows stops putting idle USB devices to sleep, the cause of mice, audio interfaces and controllers that drop out; a laptop's battery lasts a little less",
            IsApplied = () => PowercfgIndex(UsbSubgroup, UsbSuspend) == 0,
            Apply = () => SetPowercfgIndex(UsbSubgroup, UsbSuspend, 0),
            Revert = () => SetPowercfgIndex(UsbSubgroup, UsbSuspend, 1),
        },
    };

    private static readonly string[] PaintAi = { "DisableCocreator", "DisableGenerativeFill", "DisableImageCreator" };
    private const string UsbSubgroup = "2a737441-1930-4402-8d77-b2bebba308a3", UsbSuspend = "48e6b7a6-50f5-4782-a5d4-53bb8f07e226";

    /// <summary>The active plan's setting while plugged in, from powercfg's "Current AC Power Setting Index: 0x…"; null when it isn't there.</summary>
    private static int? PowercfgIndex(string subgroup, string setting)
    {
        using var proc = Process.Start(new ProcessStartInfo("powercfg.exe", $"/QUERY SCHEME_CURRENT {subgroup} {setting}")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        string output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        var line = output.Split('\n').FirstOrDefault(l => l.Contains("AC Power Setting Index", StringComparison.OrdinalIgnoreCase));
        return line != null && line.LastIndexOf("0x", StringComparison.Ordinal) is int at and >= 0
            ? Convert.ToInt32(line[(at + 2)..].Trim(), 16) : null;
    }

    /// <summary>Both plugged in and on battery, in the active plan, and made current.</summary>
    private static void SetPowercfgIndex(string subgroup, string setting, int value)
    {
        RunPowercfg($"/SETACVALUEINDEX SCHEME_CURRENT {subgroup} {setting} {value}");
        RunPowercfg($"/SETDCVALUEINDEX SCHEME_CURRENT {subgroup} {setting} {value}");
        RunPowercfg("/SETACTIVE SCHEME_CURRENT");
    }

    public static void ExportProfile(string path, List<Tweak> tweaks)
    {
        var state = tweaks.ToDictionary(t => t.Name, t => t.IsApplied());
        File.WriteAllText(path, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <returns>Log lines describing what changed.</returns>
    public static List<string> ImportProfile(string path, List<Tweak> tweaks)
    {
        var log = new List<string>();
        Dictionary<string, bool>? state;
        try { state = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(path)); }
        catch (Exception ex) { log.Add($"Could not read profile — {ex.Message}"); return log; }
        if (state == null) return log;

        foreach (var tweak in tweaks)
        {
            if (!state.TryGetValue(tweak.Name, out bool wantApplied)) continue;
            bool isApplied = tweak.IsApplied();
            if (wantApplied == isApplied) continue;
            try
            {
                if (wantApplied) tweak.Apply(); else tweak.Revert();
                log.Add($"{tweak.Name}: {(wantApplied ? "applied" : "reverted")}.");
            }
            catch (Exception ex)
            {
                log.Add($"{tweak.Name}: error — {ex.Message}");
            }
        }
        return log;
    }

    /// <summary>Restart Explorer for the tweaks that only take effect on its next launch (hidden files, classic menu, taskbar).</summary>
    public static void RestartExplorer()
    {
        foreach (var proc in Process.GetProcessesByName("explorer")) { try { proc.Kill(); } catch { } }
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetEnvironmentVariable("WinDir") ?? @"C:\Windows", "explorer.exe")) { UseShellExecute = true }); }
        catch { }
    }

    public static (bool ok, string message) CreateRestorePoint()
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -Command \"Checkpoint-Computer -Description 'Sysoptimizer' -RestorePointType MODIFY_SETTINGS\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            proc.WaitForExit(60000);
            return proc.ExitCode == 0 ? (true, "Restore point created.") : (false, output.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "failed");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static int? ReadDword(RegistryKey root, string path, string name)
    {
        using var key = root.OpenSubKey(path);
        var value = key?.GetValue(name);
        return value is int i ? i : null;
    }

    private static string? ReadString(RegistryKey root, string path, string name)
    {
        using var key = root.OpenSubKey(path);
        return key?.GetValue(name) as string;
    }

    private static void WriteDword(RegistryKey root, string path, string name, int value)
    {
        using var key = root.CreateSubKey(path);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void WriteString(RegistryKey root, string path, string name, string value)
    {
        using var key = root.CreateSubKey(path);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private static void DeleteValue(RegistryKey root, string path, string name)
    {
        using var key = root.OpenSubKey(path, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }

    private static void RunPowercfg(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("powercfg.exe", arguments) { UseShellExecute = false, CreateNoWindow = true };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
        }
        catch { }
    }
}
