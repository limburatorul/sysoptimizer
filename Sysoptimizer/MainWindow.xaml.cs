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
    private Updater.Release? _update; // the one offered at the foot of the sidebar
    public MainWindow()
    {
        InitializeComponent();
        AboutVersionText.Text = $"Version {Updater.Current}";
        SourceInitialized += (_, _) => { WindowGlass.EnableMica(this); RegisterShowHotKey(); };
        Closed += (_, _) =>
        {
            // The fans go back to the board before any sensors close: LibreHardwareMonitor's lock on the fan chip is shared,
            // closing one session closes it for all, and a hand-back without it does nothing and says nothing.
            _resourceMonitor?.Stop();
            _fanService?.Dispose();
            _resourceMonitor?.Dispose();
            ThemeManager.ThemeChanged -= OnThemeChanged;
            _updateTimer.Stop();
        };
        ThemeManager.ThemeChanged += OnThemeChanged;
        foreach (var choice in AppearancePanel.Children.OfType<System.Windows.Controls.RadioButton>())
            choice.IsChecked = (string)choice.Tag == ThemeManager.Appearance;
        ShowClassicParts();
        ReplaceTaskManagerBox.IsChecked = ReplacesTaskManager();

        PreviewTextInput += TypeToSearch;
        PreviewKeyDown += ShortcutKeys;
        AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler(SearchClear_Click));
        Tabs.SelectionChanged += (_, e) => { if (e.Source == Tabs && Tabs.SelectedItem == AboutTab) RefreshWorksWith(); };
        Tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source != Tabs || e.AddedItems.Count == 0 || e.RemovedItems.Count == 0) return;
            AnimatePageIn(Tabs.Items.IndexOf(e.AddedItems[0]) > Tabs.Items.IndexOf(e.RemovedItems[0]));
        };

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
        TasksPage.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) _ = LoadTasks(); };
        HostsPage.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue && HostsBox.Text.Length == 0) LoadHosts(); };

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
    }

    private void Pizza_Click(object sender, RoutedEventArgs e) => OpenUrl("https://buymeacoffee.com/protagonistlabs");

    /// <summary>The pizza button pulses 3 s after the window first shows, then every 10 s — only while the window
    /// is on screen (the timer stops in the tray), never under the pointer, never with Windows' animations off.</summary>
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
        if (_updateDialog != null) { if (manual) _updateDialog.Activate(); return null; }
        Updater.Release? release;
        try { release = await Updater.Check(manual); }
        catch (Exception ex) when (Updater.Failed(ex))
        {
            return manual ? Updater.CheckFailed : null; // the automatic check stays quiet and tries again next hour
        }
        if (release == null) return manual ? $"Sysoptimizer {Updater.Current} is the latest version." : null;
        // Found by itself: downloaded in silence, and the first thing said is that it's ready. A release without a
        // published checksum, or a build run from source, is only announced.
        if (!manual && release.Sha256 != null && !Updater.FromSource)
        {
            try { if (await Updater.Fetch(release)) Log($"Sysoptimizer {release.Version} is downloaded and ready to install."); }
            catch (Exception ex) when (Updater.Failed(ex) || ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"Sysoptimizer {release.Version} not downloaded, trying again at the next check: {ex.Message}");
            }
            if (Updater.Waiting is { } ready) ShowUpdate(ready);
            return null;
        }
        Log($"Update available: Sysoptimizer {release.Version}.");
        if (manual) OpenUpdateDialog(release); else ShowUpdate(release);
        return null;
    }

    private void OpenUpdateDialog(Updater.Release release)
    {
        if (_updateDialog != null) { _updateDialog.Activate(); return; }
        _updateDialog = new UpdateDialog(this, release);
        _updateDialog.Closed += (_, _) => { Updater.Dismiss(release); _updateDialog = null; ShowUpdate(release); };
        _updateDialog.Show();
    }

    /// <summary>The bar at the foot of the sidebar, the only place an update is announced (the user's choice, 26.12: nothing pops up
    /// over what they're doing): whole for a new version, one small button after "Later". It stays until the
    /// version is installed (and in the tray menu, once downloaded).</summary>
    private void ShowUpdate(Updater.Release release, string? problem = null)
    {
        _update = release;
        bool ready = Updater.Waiting?.Tag == release.Tag, folded = problem == null && Updater.Dismissed(release);
        UpdateBar.Visibility = Visibility.Visible;
        UpdateWords.Visibility = UpdateLater.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
        UpdateText.Text = problem != null ? "Update not installed" : $"Version {release.Version} is {(ready ? "ready" : "available")}";
        UpdateNotes.Text = problem ?? Updater.Summary(release.Notes);
        UpdateNotes.ToolTip = UpdateNotes.Text;
        UpdateInstall.Content = folded ? $"Install version {release.Version}" : ready ? "Install and restart" : "See the update";
        UpdateInstall.ToolTip = ready ? "Downloaded and checked. Sysoptimizer closes, updates and opens again." : null;
        UpdateInstall.SetResourceReference(StyleProperty, folded ? typeof(System.Windows.Controls.Button) : "PrimaryButton");
        UpdateBar.Padding = new Thickness(folded ? 0 : 8);
        if (folded) UpdateBar.Background = null; else UpdateBar.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "AccentDim");
    }

    private void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (Updater.Waiting?.Tag == _update!.Tag) InstallWaitingUpdate(); else OpenUpdateDialog(_update);
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        Updater.Dismiss(_update!);
        ShowUpdate(_update!);
    }

    private async void InstallWaitingUpdate()
    {
        if (Updater.Waiting is not { } release) return;
        try
        {
            Updater.InstallAndRestart(release, Updater.FileFor(release), IsVisible);
            System.Windows.Application.Current.Shutdown(); // the installer replaces our files; nothing of ours may stay
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log($"Sysoptimizer {release.Version} not installed: {ex.Message}");
            await CheckForUpdate(manual: false); // downloads it again
            ShowUpdate(release, ex.Message);
            ShowFromTray(); // asked for from the tray menu, the window may be hidden
        }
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
        _ = RefreshHealth(); // its "temporary files" line is what was just cleaned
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

    /// <summary>Startup type menu for the ticked services.</summary>
    private void ServiceStartType_Click(object sender, RoutedEventArgs e)
    {
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (label, start) in new[] { ("Automatic", "auto"), ("Automatic (delayed start)", "delayed-auto"), ("Manual", "demand"), ("Disabled", "disabled") })
        {
            var item = new System.Windows.Controls.MenuItem { Header = label };
            item.Click += async (_, _) =>
            {
                var rows = _serviceRows.Where(r => r.IsChecked).ToList();
                if (rows.Count == 0) { Log("Tick the services first."); return; }
                if (_source != null) { Log("Changing a startup type works on this PC only."); return; }
                foreach (var row in rows)
                {
                    var refused = await Task.Run(() => ServiceManager.SetStartType(row.Key, start));
                    Log(refused == null ? $"{row.Name}: starts {label.ToLowerInvariant()}." : $"{row.Name}: not changed — {refused}");
                    row.IsChecked = false;
                }
                await LoadServices();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async void ServiceDelete_Click(object sender, RoutedEventArgs e)
    {
        var rows = _serviceRows.Where(r => r.IsChecked).ToList();
        if (rows.Count == 0) { Log("Tick the services first."); return; }
        if (_source != null) { Log("Deleting a service works on this PC only."); return; }
        if (!Ask($"Delete {string.Join(", ", rows.Select(r => r.Name))} from Windows?\n\nThis can't be undone: the program that installed it has to install it again. "
                + "Deleting one Windows needs can stop parts of it from working.", "Delete", destroys: true)) return;
        foreach (var row in rows)
        {
            var refused = await Task.Run(() => ServiceManager.Delete(row.Key));
            Log(refused == null ? $"{row.Name}: deleted." : $"{row.Name}: not deleted — {refused}");
        }
        await LoadServices();
    }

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

    /// <summary>Ticks a preset's tweaks and nothing else; applying stays the Apply button's.</summary>
    private void TweakPreset_Click(object sender, RoutedEventArgs e)
    {
        string preset = (string)((FrameworkElement)sender).Tag;
        foreach (var item in _tweakItems)
        {
            var tweak = (Tweak)item.Tag!;
            item.IsChecked = preset switch
            {
                "Minimal" => tweak.Minimal,
                "Standard" => tweak.Risk == "Safe",
                "Advanced" => tweak.Risk != "Expert",
                _ => false,
            };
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

    // --- Scheduled tasks ---

    private List<StartupService.TaskEntry> _tasks = new();

    private async Task LoadTasks()
    {
        bool windows = TasksWindowsBox.IsChecked == true;
        TasksCountText.Text = "Reading Task Scheduler…";
        try { _tasks = await Task.Run(() => StartupService.AllTasks(windows)); }
        catch (System.Runtime.InteropServices.COMException ex) { TasksCountText.Text = $"Task Scheduler didn't answer — {ex.Message}"; return; }
        ShowTasks();
    }

    private void ShowTasks()
    {
        string q = TasksSearchBox.Text.Trim();
        var shown = _tasks.Where(t => q.Length == 0 || t.Path.Contains(q, StringComparison.OrdinalIgnoreCase) || t.Action.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToList();
        TasksList.ItemsSource = shown;
        TasksCountText.Text = $"{shown.Count} of {_tasks.Count} tasks, {_tasks.Count(t => !t.Enabled)} off. Right-click one to run or delete it.";
    }

    private async void TasksRefresh_Click(object sender, RoutedEventArgs e) => await LoadTasks();

    private void TasksSearch_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => ShowTasks();

    /// <summary>Runs one Task Scheduler call on a task, logs what it did or why not, and reads the list again.</summary>
    private async Task OnTask(object sender, Func<StartupService.TaskEntry, bool> confirm, Action<string> act, string done)
    {
        if ((sender as FrameworkElement)?.DataContext is not StartupService.TaskEntry task || !confirm(task)) return;
        try { await Task.Run(() => act(task.Path)); Log($"{task.Name}: {done}."); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or FileNotFoundException)
        {
            Log($"{task.Name}: not {done} — {ex.Message}");
        }
        await LoadTasks();
    }

    private async void TaskRun_Click(object sender, RoutedEventArgs e) => await OnTask(sender, _ => true, StartupService.RunTask, "started");

    private async void TaskSwitch_Click(object sender, RoutedEventArgs e)
    {
        bool on = ((System.Windows.Controls.CheckBox)sender).IsChecked == true;
        await OnTask(sender, _ => true, path => StartupService.SetTaskEnabled(path, on), on ? "turned on" : "turned off");
    }

    private async void TaskDelete_Click(object sender, RoutedEventArgs e) => await OnTask(sender,
        t => Ask($"Delete the task {t.Name}?\n\n{t.Path}\n\nTurning it off does the same and can be undone; this can't.", "Delete", destroys: true),
        StartupService.DeleteTask, "deleted");

    // --- HOSTS ---

    private void LoadHosts()
    {
        try { HostsBox.Text = File.ReadAllText(DnsService.HostsFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"HOSTS file not read — {ex.Message}"); }
    }

    private void HostsReload_Click(object sender, RoutedEventArgs e) => LoadHosts();

    private void HostsSave_Click(object sender, RoutedEventArgs e)
    {
        try { DnsService.SaveHosts(HostsBox.Text); Log("HOSTS file saved, DNS cache flushed."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"HOSTS file not saved — {ex.Message} (an antivirus may guard it)");
        }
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

    private const string AllLocations = "All locations";

    private void ShowStartupRows()
    {
        string q = StartupSearchBox.Text.Trim();
        var locations = new[] { AllLocations }.Concat(_startupRows.Select(r => r.Location).Distinct().OrderBy(l => l)).ToList();
        if (!locations.SequenceEqual(StartupLocationCombo.Items.Cast<string>()))
        {
            var kept = StartupLocationCombo.SelectedItem as string;
            StartupLocationCombo.ItemsSource = locations;
            StartupLocationCombo.SelectedItem = kept != null && locations.Contains(kept) ? kept : AllLocations;
        }
        string where = StartupLocationCombo.SelectedItem as string ?? AllLocations;
        StartupList.ItemsSource = _startupRows.Where(r => where == AllLocations || r.Location == where).Where(r => q.Length == 0 || r.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
            || r.Publisher.Contains(q, StringComparison.CurrentCultureIgnoreCase) || r.Command.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        StartupCountText.Text = $"{_startupRows.Count(r => r.Item.IsOn)} of {_startupRows.Count} on";
    }

    private void StartupSearch_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => ShowStartupRows();

    private void StartupLocation_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IsLoaded && e.AddedItems.Count > 0) ShowStartupRows();
    }

    private void StartupOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: StartupRow { Item.Path: { } path } } && File.Exists(path)) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
        else Log("Its program isn't on this PC.");
    }

    private async void StartupDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: StartupRow row }) return;
        if (_source != null) { Log("Deleting a startup entry works on this PC only; turn it off instead."); return; }
        if (!Ask($"Take {row.Name} out of Windows' startup for good?\n\nTurning it off does the same and can be undone; this can't. The program itself stays installed.", "Remove", destroys: true)) return;
        try
        {
            StartupService.Delete(row.Item);
            Log($"{row.Name}: deleted from startup.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log($"{row.Name}: not deleted — {ex.Message}");
        }
        await LoadStartup();
    }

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

    private async void SpeedTest_Click(object sender, RoutedEventArgs e)
    {
        SpeedTestButton.IsEnabled = false;
        try
        {
            NetTestResult.Text = "Measuring the round trip…";
            double ping = await NetTest.PingMs();
            NetTestResult.Text = "Downloading…";
            double down = await NetTest.DownloadMbps(TimeSpan.FromSeconds(8));
            NetTestResult.Text = "Uploading…";
            double up = await NetTest.UploadMbps(TimeSpan.FromSeconds(8));
            NetTestResult.Text = $"↓ {down:0} Mbps   ↑ {up:0} Mbps   {ping:0} ms";
            Log($"Internet speed: {down:0} Mbps down, {up:0} Mbps up, {ping:0} ms (Cloudflare).");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException) { NetTestResult.Text = $"Couldn't reach Cloudflare — {ex.Message}"; }
        finally { SpeedTestButton.IsEnabled = true; }
    }

    private async void PublicIp_Click(object sender, RoutedEventArgs e)
    {
        try { NetTestResult.Text = await NetTest.PublicIp() is { } ip ? $"Public IP: {ip}" : "Cloudflare didn't say."; }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException) { NetTestResult.Text = $"Couldn't reach Cloudflare — {ex.Message}"; }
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
        _health = report;
        ShowStatusBand();
    }

    // --- The Classic look: a banner on top and, over every page, a status band from the health score ---

    private HealthReport? _health;

    private void ShowClassicParts()
    {
        bool classic = ThemeManager.IsClassic;
        ClassicBanner.Visibility = classic ? Visibility.Visible : Visibility.Collapsed;
        FontSize = classic ? 12 : 13;
        BottomBar.BorderThickness = new Thickness(0, classic ? 0 : 1, 0, 0);
        BottomBarPanel.Margin = classic ? new Thickness(10, 0, 10, 6) : new Thickness(16, 6, 16, 6);
        BottomBar.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, classic ? "WindowClient" : "Surface");
        ShowStatusBand();
    }

    private void ShowStatusBand()
    {
        Tabs.ApplyTemplate();
        // only Classic's template has the band; it fills once the first health check is in
        if (_health is not { } report || Tabs.Template.FindName("OcStatus", Tabs) is not System.Windows.Controls.TextBlock statusText) return;
        T Part<T>(string name) => (T)Tabs.Template.FindName(name, Tabs);
        int n = report.Issues.Count;
        var (status, bar, light, mid, dark) = report.Score >= 75
            ? ("Good", "#FFD6FECA", "#FF8FD887", "#FF2E9A28", "#FF13660F")
            : report.Score >= 35
                ? ("Fair", "#FFFFF5C2", "#FFFFE58A", "#FFE8B000", "#FF8F6600")
                : ("At risk", "#FFFFD7D2", "#FFF29A8C", "#FFD0301C", "#FF85130A");
        // the actions themselves, so the count above them has something to point at
        string message = n == 0 ? "Sysoptimizer is up-to-date and your status is good" : string.Join("  ·  ", report.Issues);
        Color C(string c) => (Color)ColorConverter.ConvertFromString(c);

        Part<System.Windows.Controls.TextBlock>("OcActions").Text = n == 0 ? "No actions to take :" : $"{n} {(n == 1 ? "action" : "actions")} to take :";
        statusText.Text = $"Status: {status}";
        Part<System.Windows.Controls.TextBlock>("OcMessage").Text = message;
        Part<System.Windows.Controls.Border>("OcBar").Background = new SolidColorBrush(C(bar));
        var shield = Part<System.Windows.Shapes.Path>("OcShield");
        shield.Fill = new LinearGradientBrush(new GradientStopCollection { new(C(light), 0), new(C(mid), 0.5), new(C(dark), 1) }, 45);
        shield.Stroke = new SolidColorBrush(C(dark));
        // a check when all is well, an exclamation mark when something needs doing
        Part<System.Windows.Shapes.Path>("OcMark").Data = Geometry.Parse(status == "Good" ? "M0,4 L3,7 L9,0" : "M0,0 V6 M0,8 V10");
    }

    private void BannerHelp_Click(object sender, RoutedEventArgs e)
    {
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var whatsNew = new System.Windows.Controls.MenuItem { Header = "What's new" };
        whatsNew.Click += (_, _) => WhatsNewWindow.Open();
        var about = new System.Windows.Controls.MenuItem { Header = "About Sysoptimizer" };
        about.Click += (_, _) => Tabs.SelectedItem = AboutTab;
        menu.Items.Add(whatsNew);
        menu.Items.Add(about);
        menu.IsOpen = true;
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

    // File.Delete skips the Recycle Bin, so both "Delete selected" buttons ask first.
    private bool ConfirmDelete(int count) =>
        count > 0 && Ask($"Delete {count} file{(count == 1 ? "" : "s")} permanently? Nothing goes to the Recycle Bin.", "Delete", destroys: true);

    private void DeleteDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDelete(_duplicateGroups.Sum(g => g.Files.Count(f => f.IsChecked)))) return;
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
        if (!ConfirmDelete(_largeFileItems.Count(i => i.IsChecked))) return;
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

    /// <summary>The x in a search field (Styles: SearchBox) empties it.</summary>
    private void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { Name: "PART_Clear", TemplatedParent: System.Windows.Controls.TextBox box }) { box.Clear(); box.Focus(); }
    }

    /// <summary>
    /// Start typing anywhere and it goes to the search field of the page on screen, as in Shelf: no need to click it first.
    /// Never takes keys from a field that takes text, or from a combo, where a letter jumps through its list.
    /// </summary>
    private void TypeToSearch(object sender, System.Windows.Input.TextCompositionEventArgs e)
    {
        if (e.Text.Length == 0 || char.IsControl(e.Text[0]) || e.Text == " ") return;
        var focused = System.Windows.Input.Keyboard.FocusedElement as DependencyObject;
        if (focused is System.Windows.Controls.TextBox or System.Windows.Controls.PasswordBox or System.Windows.Controls.ComboBox
            || focused != null && System.Windows.Controls.ItemsControl.ItemsControlFromItemContainer(focused) is System.Windows.Controls.ComboBox) return;
        if (VisibleSearchBox() is not { } box) return;
        box.Focus();
        box.Text += e.Text;
        box.CaretIndex = box.Text.Length;
        e.Handled = true;
    }

    private System.Windows.Controls.TextBox? VisibleSearchBox() =>
        new[] { ProcessFilterBox, ServiceSearchBox, StartupSearchBox, ConnectionSearchBox, HistoryAppSearch, EventsFilterBox, AppSearchBox, InstallSearchBox }
            .FirstOrDefault(b => b.IsVisible && b.IsEnabled);

    /// <summary>
    /// Task Manager's keys: Ctrl+1…9 a page, Ctrl+F the search field, Esc empties it, Delete ends the picked process.
    /// (Ctrl+Tab and Ctrl+Shift+Tab come with the tab control.)
    /// </summary>
    private void ShortcutKeys(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var ctrl = System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control;
        var focused = System.Windows.Input.Keyboard.FocusedElement;
        if (ctrl && e.Key is >= System.Windows.Input.Key.D1 and <= System.Windows.Input.Key.D9)
        {
            var pages = Tabs.Items.OfType<System.Windows.Controls.TabItem>().Where(t => t.IsEnabled && t.Style != FindResource("SidebarSection")).ToList();
            int i = e.Key - System.Windows.Input.Key.D1;
            if (i < pages.Count) { Tabs.SelectedItem = pages[i]; e.Handled = true; }
        }
        else if (ctrl && e.Key == System.Windows.Input.Key.F && VisibleSearchBox() is { } box) { box.Focus(); box.SelectAll(); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.Escape && focused is System.Windows.Controls.TextBox { Style: var st } field && st == FindResource("SearchBox") && field.Text.Length > 0)
        { field.Clear(); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.Delete && (System.Windows.Input.Keyboard.Modifiers & ~System.Windows.Input.ModifierKeys.Shift) == 0 && focused is not System.Windows.Controls.TextBox
                 && ProcessDetails.IsVisible && _detailRow is { } row)
        {
            e.Handled = true; // Shift+Delete skips the question
            bool sure = System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Shift
                || Ask($"End {row.Name}? Anything unsaved in it is lost.", "End", destroys: true);
            if (sure) _ = EndProcess(row);
        }
    }

    // --- Ctrl+Alt+Esc anywhere, standing in for Task Manager, Run new task ---

    private const int ShowHotKeyId = 0x5359;

    /// <summary>Ctrl+Alt+Esc from anywhere shows Sysoptimizer, or hides it when it's already in front. Silent if another app holds the keys.</summary>
    private void RegisterShowHotKey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!RegisterHotKey(hwnd, ShowHotKeyId, 0x0001 | 0x0002 | 0x4000 /* Alt, Ctrl, no repeat */, 0x1B /* Esc */))
        { AppLog.Write("Ctrl+Alt+Esc is taken by another app"); return; }
        HwndSource.FromHwnd(hwnd).AddHook((IntPtr _, int msg, IntPtr wParam, IntPtr _, ref bool handled) =>
        {
            if (msg != 0x0312 /* WM_HOTKEY */ || wParam != ShowHotKeyId) return IntPtr.Zero;
            handled = true;
            if (IsVisible && IsActive && WindowState != WindowState.Minimized) Hide();
            else ShowFromTray();
            return IntPtr.Zero;
        });
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    private const string TaskManagerIfeo = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\taskmgr.exe";

    /// <summary>Whether Windows opens Sysoptimizer for taskmgr.exe (our marker, so a Process Explorer that did the same is left alone).</summary>
    private static bool ReplacesTaskManager()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(TaskManagerIfeo);
        return key?.GetValue("SysoptimizerReplaces") != null;
    }

    /// <summary>
    /// Windows' own way to stand in for Task Manager, the one Process Explorer uses: an Image File Execution Options
    /// "debugger" for taskmgr.exe. Here it runs the "Sysoptimizer Show" task (see BackgroundMode.RegisterShow), which
    /// opens Sysoptimizer elevated without a UAC prompt. The uninstaller takes both out again.
    /// </summary>
    private void ReplaceTaskManager_Click(object sender, RoutedEventArgs e)
    {
        bool on = ReplaceTaskManagerBox.IsChecked == true;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(TaskManagerIfeo);
            if (on)
            {
                if (key.GetValue("Debugger") is string other && key.GetValue("SysoptimizerReplaces") == null)
                {
                    Log($"Another program already stands in for Task Manager ({other}); turn it off there first.");
                    ReplaceTaskManagerBox.IsChecked = false;
                    return;
                }
                if (BackgroundMode.RegisterShow() is { } refused) { Log($"Couldn't set it up — {refused}"); ReplaceTaskManagerBox.IsChecked = false; return; }
                // Windows appends taskmgr's own path to this command; "& rem" turns that into a comment. conhost
                // --headless runs cmd with no console window flashing up.
                key.SetValue("Debugger", $"conhost.exe --headless cmd.exe /c schtasks.exe /Run /TN \"{BackgroundMode.ShowTaskName}\" >nul & rem");
                key.SetValue("SysoptimizerReplaces", 1, Microsoft.Win32.RegistryValueKind.DWord);
                Log("Ctrl+Shift+Esc now opens Sysoptimizer.");
            }
            else if (key.GetValue("SysoptimizerReplaces") != null)
            {
                key.DeleteValue("Debugger", false);
                key.DeleteValue("SysoptimizerReplaces", false);
                BackgroundMode.RemoveShow();
                Log("Ctrl+Shift+Esc opens Task Manager again.");
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log($"Couldn't change it — {ex.Message} (it needs administrator rights).");
            ReplaceTaskManagerBox.IsChecked = ReplacesTaskManager();
        }
    }

    /// <summary>Task Manager's Run new task: a program, command, folder or document, optionally as administrator.</summary>
    private void RunTask_Click(object sender, RoutedEventArgs e)
    {
        var box = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 8, 0, 0), MinWidth = 380 };
        var admin = new System.Windows.Controls.CheckBox { Content = "Run it as administrator", Margin = new Thickness(0, 10, 0, 0) };
        var browse = new System.Windows.Controls.Button { Content = "Browse…", Margin = new Thickness(0, 0, 8, 0) };
        var ok = new System.Windows.Controls.Button { Content = "Run", IsDefault = true, MinWidth = 80 };
        ok.SetResourceReference(StyleProperty, "PrimaryButton");
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { browse, ok, cancel } };
        var dialog = new Window
        {
            Title = "Run task", Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Background = System.Windows.Media.Brushes.Transparent,
            FontFamily = FontFamily, FontSize = FontSize,
            Content = new System.Windows.Controls.StackPanel
            {
                Margin = new Thickness(20),
                Children = { new System.Windows.Controls.TextBlock { Text = "Type the name of a program, folder, document or website, and Windows opens it." }, box, admin, buttons },
            },
        };
        dialog.SetResourceReference(ForegroundProperty, "TextPrimary");
        dialog.SourceInitialized += (_, _) => WindowGlass.EnableMica(dialog);
        browse.Click += (_, _) =>
        {
            var pick = new Microsoft.Win32.OpenFileDialog { Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*" };
            if (pick.ShowDialog(dialog) == true) box.Text = $"\"{pick.FileName}\"";
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => box.Focus();
        if (dialog.ShowDialog() != true || box.Text.Trim() is not { Length: > 0 } command) return;

        // Split "program arguments": a quoted first part, or up to the first space when that names something runnable.
        string file = command, args = "";
        if (File.Exists(command) || Directory.Exists(command)) { }
        else if (command.StartsWith('"') && command.IndexOf('"', 1) is int end and > 0) (file, args) = (command[1..end], command[(end + 1)..].Trim());
        else if (command.IndexOf(' ') is int space and > 0) (file, args) = (command[..space], command[(space + 1)..]);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, args) { UseShellExecute = true, Verb = admin.IsChecked == true ? "runas" : "" })?.Dispose();
            Log($"Started {command}.");
        }
        catch (System.ComponentModel.Win32Exception ex) { Log($"Couldn't run {command} — {ex.Message}"); }
    }

    private readonly Dictionary<string, int> _shownPill = new(); // each pill row's chosen pill, by its place in the row

    /// <summary>The pills at the top of a grouped tab: shows the page the pill names, hides its siblings.</summary>
    private void SubPage_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.RadioButton pill || pill.Parent is not System.Windows.Controls.Panel row) return;
        // Which pill of its row this is: the page comes in from that side (pills in their row's order; the pages
        // behind them aren't always laid out in the same one). The sidebar's motion, turned sideways.
        int to = row.Children.IndexOf(pill);
        bool moved = _shownPill.TryGetValue(pill.GroupName, out int from) && from != to;
        _shownPill[pill.GroupName] = to;
        // Tag binds by ElementName, which isn't resolved yet when the first pill is checked from XAML —
        // that page is the visible one already.
        if (pill.Tag is not FrameworkElement page || page.Parent is not System.Windows.Controls.Panel pages) return;
        foreach (UIElement child in pages.Children) child.Visibility = child == page ? Visibility.Visible : Visibility.Collapsed;
        if (moved) AnimateIn(page, to > from ? 16 : -16, 0);
    }

    /// <summary>
    /// The page that opens moves a few pixels into place as it fades in, from below for a row lower in the sidebar and from above for a higher one, like a Mac app's: eased to a stop
    /// with no overshoot, starting from wherever the last one was, so clicking quickly through the sidebar never
    /// waits on it. Off when Windows' animation effects are.
    /// </summary>
    private void AnimatePageIn(bool down)
    {
        if (Tabs.Template.FindName("PART_SelectedContentHost", Tabs) is FrameworkElement page) AnimateIn(page, 0, down ? 10 : -10);
    }

    /// <summary>Fades a page in while it moves (x, y) pixels into place; nothing when Windows' animation effects are off.</summary>
    private static void AnimateIn(FrameworkElement page, double x, double y)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        if (page.RenderTransform is not TranslateTransform shift) page.RenderTransform = shift = new TranslateTransform();
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var time = TimeSpan.FromMilliseconds(220);
        page.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, time) { EasingFunction = ease });
        shift.BeginAnimation(TranslateTransform.XProperty, new System.Windows.Media.Animation.DoubleAnimation(x, 0, time) { EasingFunction = ease });
        shift.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(y, 0, time) { EasingFunction = ease });
    }

    /// <summary>Settings → Appearance: Automatic, Light, Dark or Classic.</summary>
    private void Appearance_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && sender is System.Windows.Controls.RadioButton { Tag: string appearance } && appearance != ThemeManager.Appearance) ThemeManager.Apply(appearance);
    }

    private void OnThemeChanged()
    {
        WindowGlass.ApplyChrome(this);
        // the new TabControl template comes in with the resources: fill the band once it has
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ShowClassicParts);
        if (_updateDialog != null) WindowGlass.ApplyChrome(_updateDialog); // modeless: it can be open across a switch
        foreach (Window owned in OwnedWindows) WindowGlass.ApplyChrome(owned); // Transfers, Files on…, a PC's log
        // The corner radius is a resource reference; wait for it to settle before re-cutting the clips.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _clipUpdaters.ForEach(update => update()));
    }
}
