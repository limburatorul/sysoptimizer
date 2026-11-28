using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sysoptimizer.Models;

namespace Sysoptimizer.Services;

/// <summary>
/// The folder the Protagonist Labs apps share on this PC (%APPDATA%\ProtagonistLabs): each app writes its
/// card in apps\, and what it offers the others in data\. Sysoptimizer writes its card, and for Shelf the
/// games' sessions from the recorded history (data\sysoptimizer.games.json) and the controllers' batteries
/// (data\sysoptimizer.controllers.json); it reads the other apps' cards
/// for Settings → About → Works with. Anything read from here may be missing or broken — that's just "not there".
/// Kept free of WPF, so the self-test can run it.
/// </summary>
public static class Ecosystem
{
    /// <summary>Settable for the self-test. The app runs elevated as the signed-in user, so this is that user's Roaming folder.</summary>
    public static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProtagonistLabs");
    public const string Page = "https://protagonistlabs.app/sysoptimizer/";
    private const int Days = 30;

    public static void WriteCard(string exe, Version version) => WriteJson(Path.Combine(Folder, "apps", "sysoptimizer.json"), new JsonObject
    {
        ["id"] = "sysoptimizer", ["name"] = "Sysoptimizer", ["version"] = version.ToString(3), ["exe"] = exe,
        ["edition"] = "free", ["paid"] = false, ["page"] = Page, ["commands"] = new JsonObject(), ["data"] = ChangeService.Folder,
    });

    /// <summary>Another app's card, or null when it's missing, unreadable or its exe is gone (uninstalled).</summary>
    public static JsonObject? Card(string id) =>
        Read(Path.Combine(Folder, "apps", id + ".json")) is { } card && card["exe"] is JsonValue v && v.TryGetValue(out string? exe) && File.Exists(exe) ? card : null;

    /// <summary>A sister's exe: from its card first, else from its Uninstall entry (per-machine in either registry view, or
    /// per-user) for one that hasn't run since it was installed. Null when it isn't installed.</summary>
    public static string? SisterExe(string id, string name)
    {
        if (Card(id)?["exe"]?.ToString() is { } exe) return exe;
        var displayName = new Regex($"^{Regex.Escape(name)}( \\d[\\d.]*)?$", RegexOptions.IgnoreCase); // Electron's NSIS adds the version
        foreach (var (hive, view) in new[] { (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64),
                     (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32), (Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default) })
        {
            try
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                foreach (var sub in uninstall?.GetSubKeyNames() ?? [])
                {
                    using var app = uninstall!.OpenSubKey(sub);
                    if (app?.GetValue("DisplayName") is not string dn || !displayName.IsMatch(dn) || app.GetValue("DisplayIcon") is not string icon) continue;
                    string path = icon.Split(',')[0].Trim('"');
                    if (path.Length > 3 && path[1] == ':' && path[2] == '\\' && File.Exists(path)) return path; // local paths only, never \\host
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>Someone bought a Protagonist Labs app: the "30% off for you" line may be shown.</summary>
    public static bool BoughtSomething()
    {
        try
        {
            return Directory.GetFiles(Path.Combine(Folder, "apps"), "*.json").Any(f =>
                Card(Path.GetFileNameWithoutExtension(f)) is { } c && c["paid"] is JsonValue p && p.TryGetValue(out bool paid) && paid
                && c["edition"] is JsonValue e && e.TryGetValue(out string? edition) && edition == "full");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A shared file as JSON, or null if it isn't a schema-1 object.</summary>
    public static JsonObject? Read(string path)
    {
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject o
                   && o["schema"] is JsonValue v && v.TryGetValue(out int schema) && schema == 1 ? o : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    private static void WriteJson(string path, JsonObject body)
    {
        var file = new JsonObject { ["schema"] = 1, ["updated"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) };
        foreach (var (key, value) in body.ToList()) { body.Remove(key); file[key] = value; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", file.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); // UTF-8, no BOM
        File.Move(path + ".tmp", path, overwrite: true);
    }

    // --- Controllers' batteries, for Shelf's Big Picture ---

    // ponytail: a Bluetooth device counts as a controller by its name only, so a pad named otherwise is missed and an
    // "Xbox Wireless Headset" gets in; ask Windows for the device's class (gamepad) if that ever matters.
    private static readonly Regex ControllerName = new("controller|gamepad|dualsense|dualshock|xbox|8bitdo", RegexOptions.IgnoreCase);

    /// <summary>The controllers among a battery reading: XInput and PlayStation pads, and Bluetooth devices named like one.</summary>
    public static IEnumerable<PeripheralBattery> Controllers(IEnumerable<PeripheralBattery> devices) =>
        devices.Where(d => d.Via == "XInput" || d.Via.StartsWith("PlayStation") || (d.Via == "Bluetooth" && ControllerName.IsMatch(d.Name)));

    /// <summary>Writes data\sysoptimizer.controllers.json after each battery reading; nothing while Shelf isn't installed.</summary>
    public static void WriteControllers(IEnumerable<PeripheralBattery> devices)
    {
        if (SisterExe("shelf", "Shelf") == null) return;
        WriteJson(Path.Combine(Folder, "data", "sysoptimizer.controllers.json"), new JsonObject
        {
            ["controllers"] = new JsonArray(Controllers(devices).Select(c => (JsonNode)new JsonObject
            {
                ["name"] = c.Name, ["via"] = c.Via, ["percent"] = double.IsNaN(c.Percent) ? null : (int)Math.Round(c.Percent),
                ["level"] = c.Level, ["charging"] = c.Charging,
                ["readAt"] = c.ReadAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            }).ToArray()),
        });
    }

    // --- Shelf's games, as the history saw them ---

    /// <summary>One game on one local day: the minutes it was among the recorded apps, and its frame rate then.</summary>
    public sealed record Session(string Exe, string Name, DateTime Date, int Minutes, double? AvgFps, double? MaxFps);

    private sealed class DayStats { public HashSet<long> Minutes = new(); public double FpsSum; public int FpsCount; public double FpsMax; }

    private static readonly object Gate = new();
    // Finished days never change: read once per run (a raw day is ~7 MB of text), today again each time.
    private static readonly Dictionary<DateTime, Dictionary<string, DayStats>> FinishedDays = new();
    private static string _cachedFor = "";

    /// <summary>Writes data\sysoptimizer.games.json for the games in Shelf's shelf.games.json; nothing without it.</summary>
    public static void WriteGames()
    {
        var games = ShelfGames();
        if (games.Count == 0) return; // no Shelf, or no games: nothing to share
        lock (Gate) // the hourly write and the one on exit can meet
        {
            WriteJson(Path.Combine(Folder, "data", "sysoptimizer.games.json"), new JsonObject
            {
                ["sessions"] = new JsonArray(Sessions(games, DateTime.Today).Select(s => (JsonNode)new JsonObject
                {
                    ["exe"] = s.Exe, ["name"] = s.Name, ["date"] = s.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["minutes"] = s.Minutes, ["avgFps"] = s.AvgFps, ["maxFps"] = s.MaxFps,
                }).ToArray()),
            });
        }
    }

    /// <summary>(exe, name) of each game in shelf.games.json that has an exe.</summary>
    public static List<(string Exe, string Name)> ShelfGames()
    {
        var list = new List<(string, string)>();
        if (Read(Path.Combine(Folder, "data", "shelf.games.json"))?["games"] is not JsonArray games) return list;
        foreach (var g in games.OfType<JsonObject>())
            if (g["exe"] is JsonValue e && e.TryGetValue(out string? exe) && !string.IsNullOrWhiteSpace(exe))
                list.Add((exe, g["name"] is JsonValue n && n.TryGetValue(out string? name) ? name : Path.GetFileNameWithoutExtension(exe)));
        return list;
    }

    /// <summary>
    /// A path without its drive or share: elevated, as Sysoptimizer runs, Windows names an exe on a mapped network drive
    /// by its share (\\server\share\…), the mapping being the signed-in user's, while Shelf keeps it as W:\…; what
    /// follows the root is the same.
    /// </summary>
    public static string NoRoot(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\")) path = path[4..];
        if (path.StartsWith(@"\\"))
        {
            int share = path.IndexOf('\\', 2);
            int rest = share < 0 ? -1 : path.IndexOf('\\', share + 1);
            return rest < 0 ? path : path[rest..];
        }
        return path.Length >= 2 && path[1] == ':' ? path[2..] : path;
    }

    /// <summary>(exe, install folder or null) of each game in shelf.games.json that has an exe: the frame rate is kept for these.</summary>
    public static List<(string Exe, string? Dir)> ShelfGameFolders()
    {
        var list = new List<(string, string?)>();
        if (Read(Path.Combine(Folder, "data", "shelf.games.json"))?["games"] is not JsonArray games) return list;
        foreach (var g in games.OfType<JsonObject>())
            if (g["exe"] is JsonValue e && e.TryGetValue(out string? exe) && !string.IsNullOrWhiteSpace(exe))
                list.Add((exe, g["installDir"] is JsonValue d && d.TryGetValue(out string? dir) && !string.IsNullOrWhiteSpace(dir) ? dir : null));
        return list;
    }

    /// <summary>
    /// The games' sessions over the last 30 days, from the apps recorded every 10 s (P rows carry the process
    /// name without .exe, so a game matches on its exe's file name). Only the top apps are recorded, which a
    /// running game nearly always is (memory, GPU or frame rate).
    /// </summary>
    public static List<Session> Sessions(List<(string Exe, string Name)> games, DateTime today)
    {
        var names = games.Select(g => Path.GetFileNameWithoutExtension(g.Exe)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sessions = new List<Session>();
        lock (Gate)
        {
            string key = string.Join('|', names.Order(StringComparer.OrdinalIgnoreCase));
            if (key != _cachedFor) { FinishedDays.Clear(); _cachedFor = key; } // another set of games: count again
            for (var day = today.AddDays(1 - Days); day <= today; day = day.AddDays(1))
            {
                if (!FinishedDays.TryGetValue(day, out var stats))
                {
                    stats = ReadDay(day, names, out bool whole);
                    if (day < today && whole) FinishedDays[day] = stats;
                }
                foreach (var (exe, name) in games)
                    if (stats.TryGetValue(Path.GetFileNameWithoutExtension(exe), out var s))
                        sessions.Add(new Session(exe, name, day, s.Minutes.Count,
                            s.FpsCount > 0 ? Math.Round(s.FpsSum / s.FpsCount, 1) : null, s.FpsCount > 0 ? Math.Round(s.FpsMax, 1) : null));
            }
            foreach (var old in FinishedDays.Keys.Where(d => d <= today.AddDays(-Days)).ToList()) FinishedDays.Remove(old);
        }
        return sessions;
    }

    private static Dictionary<string, DayStats> ReadDay(DateTime day, HashSet<string> names, out bool whole)
    {
        whole = false;
        var stats = new Dictionary<string, DayStats>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var reader = HistoryStore.OpenDay(day, minutes: false);
            if (reader == null) { whole = true; return stats; }
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (!line.StartsWith("P,")) continue; // most lines are the per-second S rows
                var f = line.Split(',');
                if (f.Length < 6 || !names.Contains(f[2]) || !long.TryParse(f[1], CultureInfo.InvariantCulture, out long t)) continue;
                if (!stats.TryGetValue(f[2], out var s)) stats[f[2]] = s = new DayStats();
                s.Minutes.Add(t / 60);
                if (f.Length > 6 && double.TryParse(f[6], NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) && fps >= 1)
                {
                    s.FpsSum += fps; s.FpsCount++; s.FpsMax = Math.Max(s.FpsMax, fps);
                }
            }
            whole = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { } // a day being packed right now: read again next time
        return stats;
    }
}
