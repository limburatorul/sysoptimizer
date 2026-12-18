using System.Diagnostics;
using System.Net.Http;

namespace Sysoptimizer.Services;

/// <summary>
/// The internet's speed and this connection's public address, from Cloudflare's speed test (speed.cloudflare.com),
/// only when asked for: nothing is sent but the requests themselves.
/// </summary>
public static class NetTest
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private const string Server = "https://speed.cloudflare.com";

    /// <summary>The address the internet sees, from Cloudflare's trace ("ip=…").</summary>
    public static async Task<string?> PublicIp()
    {
        string trace = await Http.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace");
        return trace.Split('\n').FirstOrDefault(l => l.StartsWith("ip="))?[3..].Trim();
    }

    /// <summary>The round trip of an empty request, the best of five (the first opens the connection).</summary>
    public static async Task<double> PingMs()
    {
        double best = double.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            var clock = Stopwatch.StartNew();
            using var response = await Http.GetAsync($"{Server}/__down?bytes=0", HttpCompletionOption.ResponseHeadersRead);
            best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
        }
        return best;
    }

    /// <summary>Megabits a second received over four connections at once for the given time, as speed tests measure it.</summary>
    public static Task<double> DownloadMbps(TimeSpan time) => Measure(time, async (counted, stop) =>
    {
        var buffer = new byte[81920];
        while (!stop.IsCancellationRequested)
        {
            using var response = await Http.GetAsync($"{Server}/__down?bytes=25000000", HttpCompletionOption.ResponseHeadersRead, stop);
            using var stream = await response.Content.ReadAsStreamAsync(stop);
            int read;
            while ((read = await stream.ReadAsync(buffer, stop)) > 0) counted(read);
        }
    });

    /// <summary>Megabits a second sent, the same way: 5 MB at a time, each counted once it's through.</summary>
    public static Task<double> UploadMbps(TimeSpan time) => Measure(time, async (counted, stop) =>
    {
        var payload = new byte[5_000_000];
        while (!stop.IsCancellationRequested)
        {
            using var response = await Http.PostAsync($"{Server}/__up", new ByteArrayContent(payload), stop);
            counted(payload.Length);
        }
    });

    private static async Task<double> Measure(TimeSpan time, Func<Action<int>, CancellationToken, Task> stream)
    {
        long bytes = 0;
        using var stop = new CancellationTokenSource(time);
        var clock = Stopwatch.StartNew();
        var streams = Enumerable.Range(0, 4).Select(async _ =>
        {
            try { await stream(n => Interlocked.Add(ref bytes, n), stop.Token); }
            catch (OperationCanceledException) { } // the time is up
        }).ToList();
        await Task.WhenAll(streams);
        return Interlocked.Read(ref bytes) * 8 / clock.Elapsed.TotalSeconds / 1_000_000;
    }
}
