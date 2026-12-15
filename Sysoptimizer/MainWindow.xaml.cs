using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Sysoptimizer.Models;
using Sysoptimizer.Services;

namespace Sysoptimizer;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<OptionItem> _cleanupItems = new();
    private List<ServiceRow> _serviceRows = new();
    private readonly ObservableCollection<OptionItem> _tweakItems = new();
    private readonly ObservableCollection<OptionItem> _appItems = new();
    private List<StartupRow> _startupRows = new();
    private readonly ObservableCollection<OptionItem> _bloatwareItems = new();
    private readonly ObservableCollection<DuplicateGroupView> _duplicateGroups = new();
    private readonly ObservableCollection<OptionItem> _largeFileItems = new();
    private readonly List<Tweak> _tweaks = TweakService.GetTweaks();

    // Public, with properties: the list's template binds to these, and WPF binds nothing else.
    public sealed class DuplicateGroupView
    {
        public required string Header { get; init; }
        public required ObservableCollection<OptionItem> Files { get; init; }
    }

    private ResourceMonitor? _resourceMonitor;
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromMinutes(60) }; // first check 3 s after start, then hourly
    private UpdateDialog? _updateDialog;
    private string? _updateNotified;
    public MainWindow()
    {
        InitializeComponent();
        AboutVersionText.Text = $"Version {Updater.Current}";
        SourceInitialized += (_, _) => WindowGlass.EnableAcrylic(this);
        Closed += (_, _) => { _resourceMonitor?.Dispose(); ThemeManager.ThemeChanged -= OnThemeChanged; _updateTimer.Stop(); };
        ThemeManager.ThemeChanged += OnThemeChanged;
        InitThemePicker();

        Tabs.SelectionChanged += (_, e) => { if (e.Source == Tabs && Tabs.SelectedItem == AboutTab) RefreshWorksWith(); };

        ApplyRoundedClip(HistoryChartBorder);
        ApplyRoundedClip(HistoryNavigatorBorder);
        InitPerformance();
        InitMonitoring();
        StartResourceMonitor();

        CleanupList.ItemsSource = _cleanupItems;
        TweaksList.ItemsSource = _tweakItems;
        AppsList.ItemsSource = _appItems;
        // Both pages follow the PC being shown, and are read afresh each time they open.
        StartupList.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) _ = LoadStartup(); };
        ServicesList.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) _ = LoadServices(); };
        BloatwareList.ItemsSource = _bloatwareItems;

        foreach (var t in CleanupService.Targets)
            _cleanupItems.Add(new OptionItem { Name = t.Name, Description = t.Description, Tag = t.Path });

        foreach (var t in _tweaks)
            _tweakItems.Add(new OptionItem { Name = t.Name, Description = t.Description, Note = t.IsApplied() ? "Applied" : "", Tag = t });

        foreach (var a in WingetService.PopularApps)
            _appItems.Add(new OptionItem { Name = a.Name, Tag = a.Id });

        foreach (var (name, package) in BloatwareService.KnownBloat)
            _bloatwareItems.Add(new OptionItem { Name = name, Note = "Checking...", Tag = package });

        DuplicatesList.ItemsSource = _duplicateGroups;
        LargeFilesList.ItemsSource = _largeFileItems;

        DnsAdapterCombo.ItemsSource = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                     && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
            .Select(n => n.Name).ToList();
        if (DnsAdapterCombo.Items.Count > 0) DnsAdapterCombo.SelectedIndex = 0;

        Loaded += async (_, _) => await LoadStatusesAsync();
        StartUpdateChecks();
        StartPizzaNudge();
    }

    private void Pizza_Click(object sender, RoutedEventArgs e) => OpenUrl("https://buymeacoffee.com/protagonistlabs");

    /// <summary>The pizza button pulses 3 s after the window first shows, then every 10 s — only while the window
    /// is on screen (the timer stops in the tray), never under the pointer, never with Windows' animations off.</summary>
    private void StartPizzaNudge()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        var pulse = (System.Windows.Media.Animation.Storyboard)PizzaButton.Resources["Pulse"];
        timer.Tick += (_, _) =>
        {
            timer.Interval = TimeSpan.FromSeconds(10);
            if (!PizzaButton.IsMouseOver && SystemParameters.ClientAreaAnimation) pulse.Begin(PizzaButton);
        };
        void Update() => timer.IsEnabled = IsVisible && WindowState != WindowState.Minimized;
        IsVisibleChanged += (_, _) => Update();
        StateChanged += (_, _) => Update();
        Closed += (_, _) => timer.Stop();
    }

    // Everything here launches external processes (sc, powershell, winget) — run after the window
    // is on screen, in parallel, so a slow machine sees the app at once and the notes fill in.
    private async Task LoadStatusesAsync()
    {
        var bloat = Task.Run(BloatwareService.GetInstalledPackages);
        var winget = Task.Run(WingetService.IsWingetAvailable);
        var health = RefreshHealth();

        var installed = await bloat;
        foreach (var item in _bloatwareItems) item.Note = installed.Contains((string)item.Tag!) ? "" : "Not installed";
        BloatwareList.Items.Refresh();

        Log("Ready. " + (await winget ? "winget detected." : "winget is missing — install App Installer from the Microsoft Store."));
        await health;
    }

    private void Link_Navigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    // --- Works with: the other Protagonist Labs apps on this PC (see Ecosystem) ---

    private static readonly (string Id, string Name)[] PaidApps = { ("shelf", "Shelf"), ("stash", "Stash"), ("frostpane", "Frostpane"), ("reel", "Reel"), ("planner", "Planner"), ("reminder", "Reminder") };

    /// <summary>Re-read each time Settings opens: an app installed meanwhile shows up, one removed goes. Quiet on purpose — hint text, the names the only links.</summary>
    private void RefreshWorksWith()
    {
        const string utm = "utm_source=sysoptimizer&utm_medium=app&utm_campaign=works-with";
        WorksWithList.Children.Clear();
        if (Ecosystem.SisterExe("shelf", "Shelf") is { } shelf) // a local path that exists
            AddWorksWith(Link("Shelf", () => OpenUnelevated(shelf)), " · shows how each of your games ran here (minutes played, average FPS) on its page, and your controller's battery in Big Picture");
        else
            AddWorksWith(Link("Shelf", () => OpenUrl($"https://protagonistlabs.app/shelf/?{utm}")), " · would show how each of your games ran here (minutes played, average FPS) on its page, and your controller's battery in Big Picture");
        // Uninstalling moved to Uproot in 1.21; both run as administrator, so it is started straight from here.
        if (Ecosystem.SisterExe("uproot", "Uproot") is { } uproot)
            AddWorksWith(Link("Uproot", () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uproot) { UseShellExecute = true })), " · uninstalls apps, with the folders and registry keys they leave behind");
        else
            AddWorksWith(Link("Uproot", () => OpenUrl("https://github.com/limburatorul/uproot/releases/latest")), " · would uninstall apps, with the folders and registry keys they leave behind");

        if (!Ecosystem.BoughtSomething()) return;
        var missing = PaidApps.Where(a => Ecosystem.SisterExe(a.Id, a.Name) == null).Take(4).ToList();
        if (missing.Count == 0) return;
        var line = AddWorksWith(new Run("Owners of one of our apps get 30% off the others: "), "");
        line.Margin = new Thickness(0, 6, 0, 0);
        foreach (var (id, name) in missing)
        {
            if (id != missing[0].Id) line.Inlines.Add(new Run(" · "));
            line.Inlines.Add(Link(name, () => OpenUrl($"https://protagonistlabs.app/{id}/?code={(id == "shelf" ? "SECOND30SHELF" : "SECOND30")}&{utm}")));
        }
    }

    private System.Windows.Controls.TextBlock AddWorksWith(Inline first, string rest)
    {
        var line = new System.Windows.Controls.TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 2, 0, 2) };
        line.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondary"); // follows a theme change
        line.Inlines.Add(first);
        if (rest != "") line.Inlines.Add(new Run(rest));
        WorksWithList.Children.Add(line);
        return line;
    }

    /// <summary>A name in the line's own colour, underlined only under the pointer.</summary>
    private static Hyperlink Link(string text, Action open)
    {
        var link = new Hyperlink(new Run(text)) { TextDecorations = null, Cursor = System.Windows.Input.Cursors.Hand };
        link.SetResourceReference(TextElement.ForegroundProperty, "TextSecondary");
        link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
        link.MouseLeave += (_, _) => link.TextDecorations = null;
        link.Click += (_, _) => open();
        return link;
    }

    private static void OpenUrl(string url) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });

    /// <summary>Sysoptimizer runs elevated; started through Explorer, the sister app runs as the user, like from Start.</summary>
    private static void OpenUnelevated(string exe)
    {
        try { System.Diagnostics.Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{exe}\""); }
        catch (System.ComponentModel.Win32Exception) { } // gone since the card was read
    }

    // --- Updates ---

    private void StartUpdateChecks()
    {
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        first.Tick += async (_, _) => { first.Stop(); await CheckForUpdate(manual: false); };
        first.Start();
        _updateTimer.Tick += async (_, _) => await CheckForUpdate(manual: false);
        _updateTimer.Start();
    }

    /// <returns>What to tell the user (only used by the manual "Check for updates" link).</returns>
    private async Task<string?> CheckForUpdate(bool manual)
    {
        if (_updateDialog != null) { _updateDialog.Activate(); return null; }
        Updater.Release? release;
        try { release = await Updater.Check(manual); }
        catch (Exception ex) when (Updater.Failed(ex))
        {
            return manual ? Updater.CheckFailed : null; // the automatic check stays quiet and tries again next hour
        }
        if (release == null) return manual ? $"Sysoptimizer {Updater.Current} is the latest version." : null;
        if (!IsVisible)
        {
            // Recording in the tray for days: the dialog needs the window, so say it with a notice instead —
            // once per version — and its button opens the window with the dialog.
            if (_updateNotified != release.Tag)
            {
                _updateNotified = release.Tag;
                Notice.Post($"Sysoptimizer {release.Version} is available", "See what's new and install it.", warning: false, "See the update", ShowFromTray);
            }
            return null;
        }

        _updateDialog = new UpdateDialog(this, release);
        _updateDialog.Closed += (_, _) => { Updater.Dismiss(release); _updateDialog = null; };
        _updateDialog.Show();
        Log($"Update available: Sysoptimizer {release.Version}.");
        return null;
    }

    // The same check the timer runs, on demand. A new version opens the update dialog; otherwise the
    // answer ("… is the latest version") replaces the link's own text, so nothing pops up for nothing.
    private async void CheckUpdatesLink_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesLink.IsEnabled = false;
        SetLinkText(CheckUpdatesLink, "Checking...");
        var answer = await CheckForUpdate(manual: true);
        CheckUpdatesLink.IsEnabled = true;
        SetLinkText(CheckUpdatesLink, answer ?? "Check for updates");
    }

    private void WhatsNew_Click(object sender, RoutedEventArgs e) => WhatsNewWindow.Open();

    private static void SetLinkText(System.Windows.Documents.Hyperlink link, string text)
    {
        link.Inlines.Clear();
        link.Inlines.Add(new System.Windows.Documents.Run(text));
    }

    private void Log(string message)
    {
        AppLog.Write(message);
        string text = LogText.Text + $"[{DateTime.Now:HH:mm:ss}] {message}\n";
        // Days of messages in one TextBlock made each new line slower to add and lay out: the panel keeps the
        // last few hundred lines; the log file keeps them all.
        LogText.Text = text.Length > 40_000 ? text[(text.IndexOf('\n', text.Length - 30_000) + 1)..] : text;
    }

    private static string FormatUptime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalDays}:{ts.Hours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    // --- Resources ---

    private async void StartResourceMonitor()
    {
        // Setting up the counters takes a moment: off the UI thread, so the window is on screen at once and the
        // graphs start a moment later. From then on the monitor samples on its own thread and posts each reading here.
        try { _resourceMonitor = await Task.Run(() => new ResourceMonitor()); }
        catch (Exception ex) { Log($"Resource monitor unavailable — {ex.Message}"); return; }
        ProcessesList.IsVisibleChanged += (_, _) => _resourceMonitor.WantProcesses = ProcessesList.IsVisible;
        _resourceMonitor.WantProcesses = ProcessesList.IsVisible;
        _resourceMonitor.Start(snap =>
        {
            if (_server != null) _liveJson = JsonSerializer.SerializeToUtf8Bytes(snap, LiveJson); // for /live, off the UI thread
            Dispatcher.BeginInvoke(() => OnSample(snap));
        });
    }

    private static string Temp(double c) => double.IsNaN(c) ? "" : $" · {c:0}°C";

    private void OnSample(ResourceSnapshot snap)
    {
        _localSnap = snap;
        if (_source == null) { if (!_livePaused) ShowSnapshot(snap); }
        else
        {
            if (!_livePolling) _ = PollRemote(_source);
            if (!_procsPolling && ProcessesList.IsVisible) _ = PollRemoteProcesses(_source);
        }
        OnResourceTick(snap); // this PC's own reading is always the one recorded and checked for alerts
    }

    private static readonly JsonSerializerOptions LiveJson = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals }; // NaN = unknown temperature
    private volatile byte[]? _liveJson; // what this PC's /live answers with
    private bool _livePolling;

    /// <summary>Another PC's reading, fetched alongside (never instead of) this one's, so a slow or gone PC can't stall recording.</summary>
    private async Task PollRemote(RemoteHistory source)
    {
        _livePolling = true;
        try
        {
            var json = await Task.Run(source.Live);
            if (source == _source && !_livePaused && JsonSerializer.Deserialize<ResourceSnapshot>(json, LiveJson) is { } remote) ShowSnapshot(remote);
        }
        catch (Exception ex) when (ex is RemoteHistoryException or JsonException)
        {
            if (source == _source) _cpu.ItemValue.Text = $"{source.Name}: {ex.Message}";
        }
        finally { _livePolling = false; }
    }

    private bool _procsPolling;

    /// <summary>The watched PC's app list, for the Processes tab (it samples every 10 s, or every 2 s while its own list is open).</summary>
    private async Task PollRemoteProcesses(RemoteHistory source)
    {
        _procsPolling = true;
        try
        {
            var json = await Task.Run(source.Processes);
            if (source != _source || JsonSerializer.Deserialize<List<ProcessUsage>>(json, LiveJson) is not { } list) return;
            _remoteProcesses = list;
            UpdateProcessRows();
        }
        catch (Exception ex) when (ex is RemoteHistoryException or JsonException)
        {
            if (source == _source) ProcessCountText.Text = $"{source.Name}: {ex.Message}";
        }
        finally { _procsPolling = false; }
    }

    private string _driveHealthShown = "";

    /// <summary>The drives' health on the Disks tab — rebuilt only when something in it changed.</summary>
    private void ShowDriveHealth(List<DriveHealth> drives)
    {
        var rows = drives.Select(d => new OptionItem { Name = d.Name, Description = DriveDetails(d), Note = DriveStatus(d).Text, Tag = DriveStatus(d).Level }).ToList();
        string shown = string.Join("|", rows.Select(r => r.Name + r.Description + r.Note));
        if (shown == _driveHealthShown) return;
        _driveHealthShown = shown;
        DriveHealthList.ItemsSource = rows;
        DriveHealthPanel.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private string _peripheralsShown = "\0";

    /// <summary>Wireless devices' batteries on the Hardware tab, amber at or under the alert limit.</summary>
    private void ShowPeripherals(List<PeripheralBattery> devices)
    {
        var rows = devices.Select(d => new OptionItem { Name = d.Name, Description = d.Details, Note = d.Shown, Tag = d.IsLow(_alertDeviceBattery) ? "warn" : "ok" }).ToList();
        if (rows.Count == 0)
            rows.Add(new OptionItem
            {
                Name = "None found yet",
                Description = "Bluetooth devices, Xbox and PlayStation controllers and Logitech receivers are checked every 5 minutes.",
                Tag = "none",
            });
        string shown = string.Join("|", rows.Select(r => r.Name + r.Description + r.Note + r.Tag));
        if (shown == _peripheralsShown) return;
        _peripheralsShown = shown;
        PeripheralsList.ItemsSource = rows;
    }

    private static string DriveDetails(DriveHealth d) => string.Join(" · ", new[]
    {
        double.IsNaN(d.TempC) ? null : $"{d.TempC:0}°C" + (double.IsNaN(d.WarnTempC) ? "" : $" (warns at {d.WarnTempC:0}°C)"),
        double.IsNaN(d.LifePercent) ? null : $"{d.LifePercent:0}% life left",
        double.IsNaN(d.PowerOnHours) ? null : $"{d.PowerOnHours:N0} h powered on",
        double.IsNaN(d.WrittenTB) ? null : $"{d.WrittenTB:0.#} TB written",
        d.WindowsHealth is { } w ? $"Windows: {w}" : null,
    }.Where(x => x != null));

    /// <summary>The drive's state in a word, and how worried to be: ok, warn or bad.</summary>
    internal static (string Text, string Level) DriveStatus(DriveHealth d) =>
        d.WindowsHealth == "Unhealthy" || d.SpareBelowThreshold || d.LifePercent <= 5 ? ("Failing — back it up", "bad")
        : d.WindowsHealth == "Warning" || d.LifePercent <= 10 ? ("Wearing out", "warn")
        : d.TempC >= d.WarnTempC ? ("Running hot", "warn")
        : ("Healthy", "ok");

    // --- Curățare ---

    private void AnalyzeCleanup_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _cleanupItems)
        {
            string? path = ((Func<string?>)item.Tag!)();
            item.Note = CleanupService.FormatSize(CleanupService.GetSize(path));
        }
        CleanupList.Items.Refresh();
        Log("Analysis complete.");
    }

    private void Clean_Click(object sender, RoutedEventArgs e)
    {
        long totalFreed = 0;
        foreach (var item in _cleanupItems.Where(i => i.IsChecked))
        {
            string? path = ((Func<string?>)item.Tag!)();
            var (deleted, skipped, freed) = CleanupService.Clean(path);
            totalFreed += freed;
            Log($"{item.Name}: {deleted} files deleted, {skipped} skipped (in use), {CleanupService.FormatSize(freed)} freed.");
            item.Note = CleanupService.FormatSize(CleanupService.GetSize(path));
        }
        CleanupList.Items.Refresh();
        Log($"Total freed: {CleanupService.FormatSize(totalFreed)}.");
    }

    // --- Memorie ---

    private void TrimMemory_Click(object sender, RoutedEventArgs e)
    {
        var (trimmed, freed) = MemoryService.TrimAll();
        Log($"Memory freed from {trimmed} processes: {CleanupService.FormatSize(freed)}.");
    }

    // --- Servicii ---

    /// <summary>Every service, on this PC or the one being shown. A PC on an older Sysoptimizer sends only
    /// the states of the ones it manages; those come back as rows with just a name and a state.</summary>
    private async Task LoadServices()
    {
        var source = _source;
        List<ServiceManager.ServiceInfo> services;
        try
        {
            services = await Task.Run(() =>
            {
                if (source == null) return ServiceManager.ListAll();
                var json = source.List("services");
                try { return JsonSerializer.Deserialize<List<ServiceManager.ServiceInfo>>(json, LiveJson) ?? new(); }
                catch (JsonException)
                {
                    var old = JsonSerializer.Deserialize<Dictionary<string, string>>(json, LiveJson) ?? new();
                    return ServiceManager.KnownServices.Where(k => old.ContainsKey(k.Key))
                        .Select(k => new ServiceManager.ServiceInfo(k.Key, k.Name, 0, old[k.Key], "", k.Description)).ToList();
                }
            });
        }
        catch (Exception ex) when (ex is RemoteHistoryException or JsonException or System.Management.ManagementException)
        {
            if (source == _source) Log($"Services{(source == null ? "" : " on " + source.Name)}: {ex.Message}.");
            services = new();
        }
        if (source != _source) return;
        var ticked = _serviceRows.Where(r => r.IsChecked).Select(r => r.Key).ToHashSet();
        var advice = ServiceManager.KnownServices.ToDictionary(k => k.Key, k => k.Description, StringComparer.OrdinalIgnoreCase);
        _serviceRows = services.Select(s => new ServiceRow
        {
            Info = s, IsChecked = ticked.Contains(s.Key),
            Advice = advice.TryGetValue(s.Key, out var why) ? why : null,
        }).ToList();
        ShowServiceRows();
    }

    private void ShowServiceRows()
    {
        string q = ServiceSearchBox.Text.Trim();
        bool adviceOnly = ServiceAdviceOnly.IsChecked == true;
        StringComparison c = StringComparison.CurrentCultureIgnoreCase;
        ServicesList.ItemsSource = _serviceRows.Where(r => (!adviceOnly || r.Advice != null)
            && (q.Length == 0 || r.Name.Contains(q, c) || r.Key.Contains(q, c) || r.Description.Contains(q, c) || r.PidText == q)).ToList();
        ServiceCountText.Text = $"{_serviceRows.Count(r => r.IsRunning)} of {_serviceRows.Count} running";
    }

    private void ServiceSearch_Changed(object sender, RoutedEventArgs e) => ShowServiceRows();

    /// <summary>Runs <paramref name="local"/> for each ticked service here, or the matching command on the PC being shown, then reads the table again.</summary>
    private async Task ActOnServices(string verb, string remoteAction, Action<string> local)
    {
        var rows = _serviceRows.Where(r => r.IsChecked).ToList();
        if (rows.Count == 0) { Log("Tick the services first."); return; }
        if (_source is { } target)
            foreach (var row in rows)
                await RunOn(target, $"{verb} {row.Name}", t => t.Run(remoteAction, row.Key));
        else
            foreach (var row in rows)
            {
                await Task.Run(() => local(row.Key));
                Log($"{row.Name}: {ServiceManager.GetStatus(row.Key).ToLowerInvariant()}.");
            }
        foreach (var row in rows) row.IsChecked = false;
        await LoadServices();
    }

    private async void ServiceStart_Click(object sender, RoutedEventArgs e) => await ActOnServices("Starting", "service-start", ServiceManager.Start);
    private async void ServiceStop_Click(object sender, RoutedEventArgs e) => await ActOnServices("Stopping", "service-stop", ServiceManager.Stop);
    private async void ServiceRestart_Click(object sender, RoutedEventArgs e) => await ActOnServices("Restarting", "service-restart", ServiceManager.Restart);
    private async void DisableServices_Click(object sender, RoutedEventArgs e) => await ActOnServices("Stopping and disabling", "service-disable", ServiceManager.StopAndDisable);
    private async void EnableServices_Click(object sender, RoutedEventArgs e) => await ActOnServices("Re-enabling", "service-enable", ServiceManager.EnableAndStart);

    // --- Tweaks ---

    private void ApplyTweaks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _tweakItems.Where(i => i.IsChecked))
        {
            var tweak = (Tweak)item.Tag!;
            try { tweak.Apply(); item.Note = "Applied"; Log($"{tweak.Name}: applied."); }
            catch (Exception ex) { Log($"{tweak.Name}: error — {ex.Message}"); }
        }
        TweaksList.Items.Refresh();
    }

    private void RevertTweaks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _tweakItems.Where(i => i.IsChecked))
        {
            var tweak = (Tweak)item.Tag!;
            try { tweak.Revert(); item.Note = ""; Log($"{tweak.Name}: reverted."); }
            catch (Exception ex) { Log($"{tweak.Name}: error — {ex.Message}"); }
        }
        TweaksList.Items.Refresh();
    }

    private async void CreateRestorePoint_Click(object sender, RoutedEventArgs e)
    {
        Log("Creating restore point...");
        var (ok, message) = await Task.Run(TweakService.CreateRestorePoint);
        Log(ok ? message : $"Restore point failed — {message}");
    }

    private void RestartExplorer_Click(object sender, RoutedEventArgs e)
    {
        TweakService.RestartExplorer();
        Log("Explorer restarted.");
    }

    private void ExportTweaks_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "sysoptimizer-tweaks.json" };
        if (dialog.ShowDialog() != true) return;
        TweakService.ExportProfile(dialog.FileName, _tweaks);
        Log($"Tweaks exported to {dialog.FileName}.");
    }

    private void ImportTweaks_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON (*.json)|*.json" };
        if (dialog.ShowDialog() != true) return;
        foreach (var line in TweakService.ImportProfile(dialog.FileName, _tweaks)) Log(line);
        foreach (var item in _tweakItems) item.Note = ((Tweak)item.Tag!).IsApplied() ? "Applied" : "";
        TweaksList.Items.Refresh();
    }

    // --- Startup ---

    /// <summary>The startup entries and the last Windows starts, on this PC or the one being shown.</summary>
    private async Task LoadStartup()
    {
        var source = _source;
        List<StartupService.StartupItem> items;
        List<Boot> boots;
        try
        {
            (items, boots) = await Task.Run(() =>
            {
                if (source == null) return (StartupService.GetItems(), BootService.Read());
                var startup = JsonSerializer.Deserialize<List<StartupService.StartupItem>>(source.List("startup"), LiveJson) ?? new();
                try { return (startup, JsonSerializer.Deserialize<List<Boot>>(source.List("boots"), LiveJson) ?? new()); }
                catch (Exception ex) when (ex is RemoteHistoryException or JsonException) { return (startup, new List<Boot>()); }
            });
        }
        catch (Exception ex) when (ex is RemoteHistoryException or JsonException)
        {
            if (source != _source) return;
            _startupRows = new();
            ShowStartupRows();
            BootsList.ItemsSource = null;
            BootsSummary.Text = $"{source!.Name}: {ex.Message}.";
            return;
        }
        if (source != _source) return;
        _startupRows = items.Select(i => new StartupRow { Item = i }).ToList();
        ShowStartupRows();
        ShowBoots(boots, source?.Name ?? "this PC");
    }

    private void ShowBoots(List<Boot> boots, string pc)
    {
        BootsList.ItemsSource = boots.Take(10).Select(b => new OptionItem
        {
            Name = $"{b.StartUtc.ToLocalTime():ddd d MMM, HH:mm} — {b.Seconds:0} s",
            Description = b.SlowedBy.Count > 0
                ? "Held up by " + string.Join(", ", b.SlowedBy.Take(3).Select(s => $"{s.Name} (+{s.ExtraSeconds:0.#} s)"))
                : $"Desktop after {b.DesktopSeconds:0} s · {b.StartupApps} apps starting with it",
        }).ToList();
        if (boots.Count == 0) { BootsSummary.Text = $"Windows hasn't recorded a start on {pc} (its boot diagnostics may be off)."; return; }
        // The newest five against the ones before: a startup app added since shows as a jump.
        var recent = boots.Take(5).ToList();
        var earlier = boots.Skip(5).ToList();
        double trend = earlier.Count >= 3 ? recent.Average(b => b.Seconds) - earlier.Average(b => b.Seconds) : 0;
        BootsSummary.Text = $"Windows starts on {pc}: {recent.Average(b => b.Seconds):0} s on average lately"
            + (Math.Abs(trend) >= 3 ? $" — {Math.Abs(trend):0} s {(trend > 0 ? "slower" : "faster")} than the {earlier.Count} before" : "")
            + ". From power-on to a settled desktop, as Windows measures it.";
    }

    private void ShowStartupRows()
    {
        string q = StartupSearchBox.Text.Trim();
        StartupList.ItemsSource = _startupRows.Where(r => q.Length == 0 || r.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
            || r.Publisher.Contains(q, StringComparison.CurrentCultureIgnoreCase) || r.Command.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        StartupCountText.Text = $"{_startupRows.Count(r => r.Item.IsOn)} of {_startupRows.Count} on";
    }

    private void StartupSearch_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => ShowStartupRows();

    /// <summary>A switch flipped: Windows' own on/off for that entry (on the PC being shown), then the table is read again.</summary>
    private async void StartupSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: StartupRow row }) return;
        bool on = !row.Item.IsOn;
        if (_source is { } target)
            await RunOn(target, $"{(on ? "Enabling" : "Disabling")} {row.Name} at startup", t => t.Run(on ? "startup-enable" : "startup-disable", row.Name));
        else
        {
            try
            {
                StartupService.SetEnabled(row.Item, on);
                Log($"{row.Name}: {(on ? "starts with Windows again" : "no longer starts with Windows")}.");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                Log($"{row.Name}: couldn't change it — {ex.Message}");
            }
        }
        await LoadStartup();
    }

    // --- Network / DNS ---

    private void SetDns_Click(object sender, RoutedEventArgs e)
    {
        if (DnsAdapterCombo.SelectedItem is not string adapter) { Log("Pick a network adapter first."); return; }
        int presetIndex = int.Parse((string)((System.Windows.Controls.Button)sender).Tag);
        var (name, primary, secondary) = DnsService.Presets[presetIndex];
        bool ok = DnsService.SetDns(adapter, primary, secondary);
        Log(ok ? $"{adapter}: DNS set to {name}." : $"{adapter}: failed to set DNS to {name}.");
    }

    // --- Debloat ---

    private async void RemoveBloatware_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _bloatwareItems.Where(i => i.IsChecked).ToList())
        {
            string package = (string)item.Tag!;
            Log($"{item.Name}: removing...");
            var (ok, message) = await Task.Run(() =>
            {
                bool result = BloatwareService.Remove(package, out string msg);
                return (result, msg);
            });
            item.Note = ok ? "Not installed" : "";
            Log($"{item.Name}: {(ok ? "removed." : "failed — " + message)}");
        }
        BloatwareList.Items.Refresh();
    }

    // --- Aplicații ---

    private async void InstallApps_Click(object sender, RoutedEventArgs e)
    {
        var target = _source; // the PC being shown when the button was clicked
        foreach (var item in _appItems.Where(i => i.IsChecked).ToList())
        {
            string id = (string)item.Tag!;
            if (target != null) { await RunOn(target, $"Installing {item.Name}", t => t.Run("install-winget", id)); continue; }
            Log($"{item.Name}: installing...");
            var (ok, output) = await Task.Run(() =>
            {
                bool result = WingetService.Install(id, out string outp);
                return (result, outp);
            });
            Log($"{item.Name}: {(ok ? "installed." : "failed — " + FirstLine(output))}");
        }
    }

    private void InstallSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) SearchApps_Click(sender, e);
    }

    /// <summary>The whole winget catalog: the matches replace the popular list until the search is cleared.</summary>
    private async void SearchApps_Click(object sender, RoutedEventArgs e)
    {
        string query = InstallSearchBox.Text.Trim();
        if (query.Length == 0) { ShowPopularApps(); return; }
        int search = ++_appSearch;
        InstallSearchButton.IsEnabled = false;
        InstallSearchStatus.Text = $"Searching for “{query}”…";
        try
        {
            var found = await Task.Run(() => WingetService.Search(query));
            if (search != _appSearch) return; // cleared, or searched again, meanwhile
            _appItems.Clear();
            foreach (var r in found.Where(r => RemoteCommand.IsWingetId(r.Id)))
                _appItems.Add(new OptionItem { Name = r.Name, Description = $"{r.Id} · {r.Version}", Tag = r.Id });
            InstallSearchStatus.Text = found.Count == 0 ? $"Nothing found for “{query}”." : $"{found.Count} found for “{query}”.";
            InstallClearButton.Visibility = Visibility.Visible;
        }
        catch (System.ComponentModel.Win32Exception) { InstallSearchStatus.Text = "winget isn't installed — get “App Installer” from the Microsoft Store."; }
        finally { InstallSearchButton.IsEnabled = true; }
    }

    private int _appSearch; // the latest search; an older one finishing late is dropped

    private void ShowPopularApps()
    {
        _appSearch++;
        _appItems.Clear();
        foreach (var a in WingetService.PopularApps) _appItems.Add(new OptionItem { Name = a.Name, Tag = a.Id });
        InstallSearchStatus.Text = "Popular apps";
        InstallClearButton.Visibility = Visibility.Collapsed;
    }

    private void ClearAppSearch_Click(object sender, RoutedEventArgs e)
    {
        InstallSearchBox.Clear(); // its TextChanged brings the popular list back
        InstallSearchBox.Focus();
    }

    private void InstallSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (IsLoaded && InstallSearchBox.Text.Trim().Length == 0 && InstallSearchStatus.Text != "Popular apps") ShowPopularApps(); // also drops a search still running
    }

    private async void UpgradeAll_Click(object sender, RoutedEventArgs e)
    {
        Log("Updating installed apps via winget...");
        var (ok, output) = await Task.Run(() =>
        {
            bool result = WingetService.UpgradeAll(out string outp);
            return (result, outp);
        });
        Log(ok ? "Update complete." : "Update failed — " + FirstLine(output));
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "unknown error";

    // --- Health ---

    private async Task RefreshHealth()
    {
        var report = await Task.Run(HealthService.Check);
        HealthScoreText.Text = $"{report.Score}";
        // Theme keys, not fixed colors: each palette has its own good / warn / bad, and a theme switch repaints them.
        string key = report.Score >= 75 ? "StatusGood" : report.Score >= 35 ? "StatusWarn" : "StatusBad";
        HealthScoreText.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, key);
        HealthCardBorder.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, key);
        HealthIssuesList.ItemsSource = report.Issues;
    }

    private async void OptimizeNow_Click(object sender, RoutedEventArgs e)
    {
        OptimizeNowButton.IsEnabled = false;
        Log("Optimizing...");
        var lines = await Task.Run(HealthService.Optimize);
        foreach (var line in lines) Log(line);

        foreach (var item in _cleanupItems) item.Note = CleanupService.FormatSize(CleanupService.GetSize(((Func<string?>)item.Tag!)()));
        CleanupList.Items.Refresh();
        await RefreshHealth();
        OptimizeNowButton.IsEnabled = true;
        Log("Optimize complete.");
    }

    // --- Duplicate files ---

    private void BrowseDuplicatesFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog();
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) DuplicatesFolderBox.Text = dialog.SelectedPath;
    }

    private async void ScanDuplicates_Click(object sender, RoutedEventArgs e)
    {
        string folder = DuplicatesFolderBox.Text.Trim();
        if (!Directory.Exists(folder)) { Log("Pick a folder that exists first."); return; }

        Log($"Scanning {folder} for duplicates...");
        var groups = await Task.Run(() => FileScanService.FindDuplicates(folder));
        _duplicateGroups.Clear();
        foreach (var group in groups)
        {
            var files = new ObservableCollection<OptionItem>();
            for (int i = 0; i < group.Paths.Count; i++)
                files.Add(new OptionItem { Name = group.Paths[i], Description = group.Paths[i], IsChecked = i > 0, Tag = group.Paths[i] }); // first copy kept by default
            _duplicateGroups.Add(new DuplicateGroupView { Header = $"{CleanupService.FormatSize(group.Size)} × {group.Paths.Count} copies", Files = files });
        }
        Log($"Found {groups.Count} duplicate group{(groups.Count == 1 ? "" : "s")}.");
    }

    private void DeleteDuplicates_Click(object sender, RoutedEventArgs e)
    {
        long freed = 0;
        int deleted = 0;
        foreach (var group in _duplicateGroups.ToList())
        {
            foreach (var file in group.Files.Where(f => f.IsChecked).ToList())
            {
                try { freed += new FileInfo((string)file.Tag!).Length; File.Delete((string)file.Tag!); deleted++; group.Files.Remove(file); }
                catch (Exception ex) { Log($"{file.Description}: failed — {ex.Message}"); }
            }
            if (group.Files.Count < 2) _duplicateGroups.Remove(group);
        }
        Log($"Deleted {deleted} files, {CleanupService.FormatSize(freed)} freed.");
    }

    // --- Large files ---

    private void BrowseLargeFilesFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog();
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) LargeFilesFolderBox.Text = dialog.SelectedPath;
    }

    private async void ScanLargeFiles_Click(object sender, RoutedEventArgs e)
    {
        string folder = LargeFilesFolderBox.Text.Trim();
        if (!Directory.Exists(folder)) { Log("Pick a folder that exists first."); return; }

        Log($"Scanning {folder} for large files...");
        var files = await Task.Run(() => FileScanService.FindLargest(folder));
        _largeFileItems.Clear();
        foreach (var file in files)
            _largeFileItems.Add(new OptionItem { Name = Path.GetFileName(file.Path), Description = file.Path, Note = CleanupService.FormatSize(file.Size), Tag = file.Path });
        Log($"Found {files.Count} files.");
    }

    private void DeleteLargeFiles_Click(object sender, RoutedEventArgs e)
    {
        long freed = 0;
        int deleted = 0;
        foreach (var item in _largeFileItems.Where(i => i.IsChecked).ToList())
        {
            try { freed += new FileInfo((string)item.Tag!).Length; File.Delete((string)item.Tag!); deleted++; _largeFileItems.Remove(item); }
            catch (Exception ex) { Log($"{item.Name}: failed — {ex.Message}"); }
        }
        Log($"Deleted {deleted} files, {CleanupService.FormatSize(freed)} freed.");
    }

    /// <summary>
    /// Border.ClipToBounds clips children to the rectangular layout box, not the rounded silhouette its
    /// CornerRadius actually paints — a full-bleed graph behind the card's text otherwise pokes square
    /// corners out past the rounded card underneath it.
    /// </summary>
    private void ApplyRoundedClip(System.Windows.Controls.Border border)
    {
        void Update()
        {
            if (border.ActualWidth <= 0 || border.ActualHeight <= 0) return;
            double radius = border.CornerRadius.TopLeft;
            border.Clip = new RectangleGeometry(new Rect(0, 0, border.ActualWidth, border.ActualHeight), radius, radius);
        }
        border.SizeChanged += (_, _) => Update();
        _clipUpdaters.Add(Update);
        Update();
    }

    private readonly List<Action> _clipUpdaters = new();

    /// <summary>The pills at the top of a grouped tab: shows the page the pill names, hides its siblings.</summary>
    private void SubPage_Checked(object sender, RoutedEventArgs e)
    {
        // Tag binds by ElementName, which isn't resolved yet when the first pill is checked from XAML —
        // that page is the visible one already.
        if (sender is not System.Windows.Controls.RadioButton { Tag: FrameworkElement page } || page.Parent is not System.Windows.Controls.Panel pages) return;
        foreach (UIElement child in pages.Children) child.Visibility = child == page ? Visibility.Visible : Visibility.Collapsed;
    }

    private string _savedTheme = ThemeManager.Current.Key;

    /// <summary>
    /// The theme list: each entry with a small plate in that theme's own colours (its surface, the three graph
    /// colours and its accent) and its name in its own font. Hovering an entry puts the whole window in that
    /// theme; closing the list keeps the one clicked, or goes back.
    /// </summary>
    private void InitThemePicker()
    {
        foreach (var theme in ThemeManager.Themes)
        {
            var colours = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{theme.Key}.xaml", UriKind.Absolute) };
            var dots = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            foreach (var key in new[] { "AccentCpu", "AccentMem", "AccentGpu", "Accent" })
                dots.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Margin = new Thickness(2, 0, 2, 0), Fill = (Brush)colours[key] });
            var plate = new System.Windows.Controls.Border
            {
                Width = 52, Height = 18, Margin = new Thickness(0, 0, 10, 0), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), Background = (Brush)colours["Surface"], BorderBrush = (Brush)colours["Border"], Child = dots,
            };
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            row.Children.Add(plate);
            row.Children.Add(new System.Windows.Controls.TextBlock { Text = theme.Label, FontFamily = (FontFamily)colours["UiFont"], VerticalAlignment = VerticalAlignment.Center });
            var item = new System.Windows.Controls.ComboBoxItem { Content = row, Tag = theme.Key };
            System.Windows.Automation.AutomationProperties.SetName(item, theme.Label);
            item.MouseEnter += (_, _) => { if (ThemeCombo.IsDropDownOpen && ThemeManager.Current.Key != theme.Key) ThemeManager.Apply(theme.Key, save: false); };
            ThemeCombo.Items.Add(item);
        }
        ThemeCombo.SelectedItem = ThemeCombo.Items.Cast<System.Windows.Controls.ComboBoxItem>().First(i => (string)i.Tag == ThemeManager.Current.Key);
        ThemeCombo.DropDownClosed += (_, _) => KeepTheme();
        ThemeCombo.SelectionChanged += (_, _) => { if (!ThemeCombo.IsDropDownOpen) KeepTheme(); }; // the keyboard, with the list shut
    }

    /// <summary>The theme picked in the list stays (and is saved); a hovered one that wasn't picked is undone.</summary>
    private void KeepTheme()
    {
        if (ThemeCombo.SelectedItem is not System.Windows.Controls.ComboBoxItem { Tag: string key }) return;
        if (key != _savedTheme) { ThemeManager.Apply(key); _savedTheme = key; }
        else if (ThemeManager.Current.Key != key) ThemeManager.Apply(key, save: false);
    }

    private void OnThemeChanged()
    {
        WindowGlass.ApplyChrome(this);
        if (_updateDialog != null) WindowGlass.ApplyChrome(_updateDialog); // modeless: it can be open across a switch
        foreach (Window owned in OwnedWindows) WindowGlass.ApplyChrome(owned); // Transfers, Files on…, a PC's log
        // The corner radius is a resource reference; wait for it to settle before re-cutting the clips.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _clipUpdaters.ForEach(update => update()));
    }
}
