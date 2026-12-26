using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Sysoptimizer.Services;

// Self-update, the way File Labs and Shelf do it (vault: File Labs/Release si update.md):
//   • check 3 s after launch and every 60 minutes — the app stays open for a while, and a release
//     published in the morning would otherwise be invisible until a restart;
//   • a check that fails (offline, timeout, GitHub rate limit or 5xx, an unreadable answer) throws,
//     so it is never mistaken for "nothing newer": the manual check says it couldn't check, the
//     automatic one stays quiet and tries again next hour;
//   • "Later" silences that one version for this session only, and a manual check ignores it, because
//     asking explicitly deserves an answer;
//   • the automatic check downloads a newer installer by itself, into %TEMP%\ProtagonistLabs, checks its
//     size and SHA-256 against what GitHub published for the asset, and only then says it is ready;
//   • installing checks the file again, keeps it open against changes and hands off to a detached one-shot .cmd and quits: nothing in this
//     process can outlive the installer that is about to overwrite it. The script waits for this PID,
//     runs the installer silently, and starts the app again.
public static class Updater
{
    public const string Repo = "limburatorul/sysoptimizer";

    public record Release(Version Version, string Tag, string Notes, string AssetUrl, long AssetSize, string? Sha256);

    /// <summary>
    /// A copy with no uninstaller beside it is the portable exe from the release. Updating it with the installer
    /// put a new copy in Program Files and restarted the old portable one, which then offered the same update
    /// again for ever; a portable copy is replaced by the release's portable exe instead.
    /// </summary>
    public static bool Portable => !File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    public static Version Current => typeof(Updater).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);
    private static string? _dismissed; // tag the user said "Later" to; deliberately not persisted

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    // the self-test points this at an unreachable host or a local server that answers 403
    internal static string Feed = $"https://api.github.com/repos/{Repo}/releases/latest";

    public const string CheckFailed = "Couldn't check for updates — no connection or GitHub is busy. Try again later.";

    /// <summary>True for the exceptions a failed check throws (as opposed to a bug).</summary>
    public static bool Failed(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException;

    /// <summary>The latest release when it is newer than what's running, else null. Throws when the check
    /// itself failed (see Failed).</summary>
    public static async Task<Release?> Check(bool manual)
    {
        var release = await Latest();
        if (release == null) return null;
        if (release.Version <= Current) { Clean(); return null; }
        if (!manual && release.Tag == _dismissed) return null; // "Later" must not become a nag
        return release;
    }

    /// <summary>The latest release as published, whatever its version; null when it has nothing for this copy
    /// to install. Throws when GitHub couldn't be asked or its answer couldn't be read.</summary>
    public static async Task<Release?> Latest()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Feed);
        request.Headers.UserAgent.ParseAdd("Sysoptimizer");
        using var response = await Http.SendAsync(request);
        response.EnsureSuccessStatusCode(); // 403 (rate limit) and 5xx are failures, not "nothing new"
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) throw new JsonException($"tag {tag} is not a version");
        var asset = root.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => Portable
                ? (a.GetProperty("name").GetString() ?? "").Equals("Sysoptimizer.exe", StringComparison.OrdinalIgnoreCase)
                : (a.GetProperty("name").GetString() ?? "").EndsWith("setup.exe", StringComparison.OrdinalIgnoreCase));
        if (asset.ValueKind != JsonValueKind.Object) return null; // a release without our asset: nothing to install
        // GitHub publishes each asset's SHA-256 as "sha256:<hex>"; older assets have none.
        var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        return new Release(version, tag, root.GetProperty("body").GetString() ?? "",
            asset.GetProperty("browser_download_url").GetString()!, asset.GetProperty("size").GetInt64(),
            digest?.StartsWith("sha256:") == true ? digest[7..] : null);
    }

    public static void Dismiss(Release release) => _dismissed = release.Tag;
    public static bool Dismissed(Release release) => _dismissed == release.Tag;

    /// <summary>One line of the release notes for the notice: the first that isn't a heading.</summary>
    public static string Summary(string notes)
    {
        var line = notes.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l != "" && !l.StartsWith('#'))?
            .TrimStart('-', '*', ' ').Replace("**", "").Replace("`", "") ?? "See what's new in the app after it restarts.";
        return line.Length > 140 ? line[..137].TrimEnd() + "..." : line;
    }

    // --- the downloaded file: it can wait for days in a folder other programs of this user can write to ---

    /// <summary>Not under %APPDATA%\ProtagonistLabs: Backup Labs backs that folder up.</summary>
    internal static string Folder = Path.Combine(Path.GetTempPath(), "ProtagonistLabs", "Sysoptimizer");

    /// <summary>A build run from source (dotnet build leaves the .dll beside the .exe; a release is one file)
    /// downloads nothing by itself.</summary>
    public static bool FromSource => File.Exists(Path.Combine(AppContext.BaseDirectory, "Sysoptimizer.dll"));

    /// <summary>The version downloaded, checked and offered for installing; null when there is none.</summary>
    public static Release? Waiting { get; internal set; }

    private static readonly SemaphoreSlim Gate = new(1, 1); // never two downloads at once

    public static string FileFor(Release r) => Path.Combine(Folder, $"Sysoptimizer-{r.Version}{(Portable ? "" : "-setup")}.exe");

    /// <summary>The automatic check's step: downloads in silence (or finds the file already there). True the first
    /// time this run that the version is ready, which is when to say so.</summary>
    public static async Task<bool> Fetch(Release r)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        await Download(r, null, limit.Token);
        bool first = Waiting?.Version != r.Version;
        Waiting = r;
        return first;
    }

    private static bool Matches(FileStream file, Release r) =>
        file.Length == r.AssetSize && (r.Sha256 == null || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase));

    /// <summary>Removes downloads of other versions. Only our own file names: this process may be elevated and the
    /// folder is the user's to redirect.</summary>
    public static void Clean(string? keep = null)
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var file in Directory.GetFiles(Folder, "Sysoptimizer-*").Concat(Directory.GetFiles(Folder, "update-*.cmd")))
            if (!file.Equals(keep, StringComparison.OrdinalIgnoreCase))
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // still held: next time
    }

    /// <summary>Opens the file so that nobody can write, delete or rename it, and checks it through that same handle.
    /// The handle is inheritable: the script that runs the setup gets it and keeps it after this process ends.
    /// A file that no longer matches is deleted, never run.</summary>
    internal static FileStream Hold(string path, Release r)
    {
        FileStream? file = null;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Inheritable);
            if (Matches(file, r)) return file;
            file.Dispose();
            File.Delete(path);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        Waiting = null;
        _dismissed = null; // so the next check downloads it again, "Later" or not
        throw new IOException("The downloaded update was changed or removed, so it wasn't run. It will be downloaded again.");
    }

    /// <summary>Where the open file really is: a junction above it, swapped after the check, would otherwise lead the
    /// same path elsewhere.</summary>
    private static string Real(FileStream file)
    {
        var name = new System.Text.StringBuilder(1024);
        if (GetFinalPathNameByHandle(file.SafeFileHandle, name, name.Capacity, 0) is 0 or >= 1024) throw new IOException("Couldn't resolve the update's path");
        string path = name.ToString();
        return path.StartsWith(@"\\?\UNC\") ? @"\\" + path[8..] : path.StartsWith(@"\\?\") ? path[4..] : path;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, System.Text.StringBuilder path, int length, uint flags);

    /// <summary>Downloads the installer, reporting 0..1 progress, unless it is already here and matches. Returns its path.</summary>
    public static async Task<string> Download(Release release, IProgress<double>? progress, CancellationToken token)
    {
        await Gate.WaitAsync(token);
        try
        {
            var path = FileFor(release);
            Directory.CreateDirectory(Folder);
            if (File.Exists(path))
            {
                using var have = File.OpenRead(path);
                if (Matches(have, release)) { Clean(keep: path); return path; }
            }
            var part = path + ".part"; // renamed only when its size and checksum are right
            using (var response = await Http.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead, token))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? release.AssetSize;
                using var source = await response.Content.ReadAsStreamAsync(token);
                using var file = File.Create(part);
                var buffer = new byte[128 * 1024];
                long done = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, token)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, n), token);
                    done += n;
                    progress?.Report(total > 0 ? (double)done / total : 0);
                }
            }
            // Size check: a truncated download would otherwise be run as an installer.
            var length = new FileInfo(part).Length;
            if (length != release.AssetSize)
            {
                File.Delete(part);
                throw new IOException($"Download is {CleanupService.FormatSize(length)}, expected {CleanupService.FormatSize(release.AssetSize)}");
            }
            // The size catches a cut-off download; the checksum catches everything else. This file is about
            // to be run as an installer, so one that differs from what was published never is.
            bool good;
            using (var file = File.OpenRead(part)) good = Matches(file, release);
            if (!good)
            {
                File.Delete(part);
                throw new IOException("The download doesn't match the checksum GitHub published for it");
            }
            File.Move(part, path, overwrite: true);
            Clean(keep: path); // only now: a download that failed leaves the one already offered where it is
            return path;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Hands off to a detached script and returns; the caller then quits so the installer can replace us.
    /// The installer starts the app again itself (its silent [Run] entry), from wherever it installed it: since 1.20 that
    /// is no longer necessarily where this copy runs from.
    /// The setup is checked again here, and it and the script stay open, read-only to everyone, for as long as the
    /// script runs (it inherits the handles): neither can be swapped between the check and the start.</summary>
    /// <param name="open">Whether the main window is open (minimized too): the app comes back that way, or in the tray.</param>
    public static void InstallAndRestart(Release release, string downloaded, bool open)
    {
        using var setup = Hold(downloaded, release);
        var exe = Environment.ProcessPath!;
        var script = Path.Combine(Folder, $"update-{Environment.ProcessId}.cmd");
        var text = Script(Portable, open, Environment.ProcessId);
        File.WriteAllText(script, text);
        using var held = new FileStream(script, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Inheritable);
        if (new StreamReader(held).ReadToEnd() != text) throw new IOException("The update script was changed before it could run");
        // /d: no AutoRun commands from the user's registry; System32 as the folder, so tasklist and find are Windows' own
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c \"{Real(held)}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory,
            Environment = { ["SETUP"] = Real(setup), ["APP"] = exe, ["APPDIR"] = Path.GetDirectoryName(exe) },
        });
    }

    /// <summary>Waits for this copy to end, then updates. The app is gone by the time the setup starts, so the setup is told how it was (/CAMEFROM).</summary>
    internal static string Script(bool portable, bool open, int pid)
    {
        string tray = open ? "" : " --tray"; // BackgroundMode.TrayArgument
        // The paths go in as variables: cmd reads the file in the PC's own code page, so a user name with diacritics written here would break it
        // A setup that fails has already stopped the app: it is started again as it was
        // no "del" of itself at the end: it is held open; the next download or check removes it
        return $"""
            @echo off
            :wait
            tasklist /FI "PID eq {pid}" | find "{pid}" >nul && (timeout /t 1 /nobreak >nul & goto wait)
            {(portable ? $"copy /y \"%SETUP%\" \"%APP%\" >nul\nstart \"\" /d \"%APPDIR%\" \"%APP%\"{tray}"
                : $"\"%SETUP%\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CAMEFROM={(open ? "open" : "tray")} || start \"\" \"%APP%\"{tray}")}
            """.ReplaceLineEndings("\r\n");
    }
}
