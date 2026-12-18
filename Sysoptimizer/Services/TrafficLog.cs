using System.IO;
using System.Text.Json;

namespace Sysoptimizer.Services;

/// <summary>
/// How much each network adapter received and sent, per day, as TrafficMonitor counts it: added up from the
/// readings every second, kept 400 days in traffic.json beside the history.
/// </summary>
public sealed class TrafficLog
{
    public static string File => Path.Combine(Path.GetDirectoryName(HistoryStore.Folder)!, "traffic.json");

    /// <summary>"2026-12-18" → adapter → [received GB, sent GB].</summary>
    public SortedDictionary<string, Dictionary<string, double[]>> Days { get; set; } = new();

    public static TrafficLog Load()
    {
        try { return JsonSerializer.Deserialize<TrafficLog>(System.IO.File.ReadAllText(File)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); } // none yet, or unreadable: start again
    }

    public void Save()
    {
        while (Days.Count > 400) Days.Remove(Days.Keys.First());
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this));
    }

    public void Add(DateTime day, string adapter, double receivedGB, double sentGB)
    {
        string key = day.ToString("yyyy-MM-dd");
        if (!Days.TryGetValue(key, out var adapters)) Days[key] = adapters = new();
        if (!adapters.TryGetValue(adapter, out var pair)) adapters[adapter] = pair = new double[2];
        pair[0] += receivedGB;
        pair[1] += sentGB;
    }

    /// <summary>Received and sent, in GB, from the first day to the last (inclusive); one adapter, or all of them.</summary>
    public (double Received, double Sent) Total(DateTime from, DateTime to, string? adapter = null)
    {
        string a = from.ToString("yyyy-MM-dd"), b = to.ToString("yyyy-MM-dd");
        double received = 0, sent = 0;
        foreach (var (day, adapters) in Days)
        {
            if (string.CompareOrdinal(day, a) < 0 || string.CompareOrdinal(day, b) > 0) continue;
            foreach (var (name, pair) in adapters)
                if (adapter == null || name == adapter) (received, sent) = (received + pair[0], sent + pair[1]);
        }
        return (received, sent);
    }
}
