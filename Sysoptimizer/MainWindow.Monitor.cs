using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Sysoptimizer.Models;
using Sysoptimizer.Services;

namespace Sysoptimizer;

/// <summary>Processes, History, Privacy, background recording and the Claude connector.</summary>
public partial class MainWindow
{
    private readonly ObservableCollection<object> _processRows = new(); // group headers and the processes under them
    private readonly ProcessGroupRow _appsGroup = new() { Title = "Apps" }, _backgroundGroup = new() { Title = "Background processes" };
    private readonly Dictionary<string, ProcessRow> _processRowMap = new(StringComparer.OrdinalIgnoreCase);
    private List<ProcessUsage> _lastProcesses = new();
    private List<ProcessUsage> _remoteProcesses = new(); // the watched PC's, while one is shown
    private string _processSort = "cpu";
    private readonly ObservableCollection<OptionItem> _blockedItems = new();
    private long _tick;
    private bool _historyWriteFailed, _pawnIoHintShown;

    // Ending these takes Windows down with them (or simply fails); Task Manager warns, we just refuse.
    private static readonly HashSet<string> CriticalProcesses = new(StringComparer.OrdinalIgnoreCase)
        { "csrss", "wininit", "winlogon", "smss", "lsass", "services", "svchost", "dwm", "fontdrvhost", "Registry", "Memory Compression", "Sysoptimizer" };

    private void InitMonitoring()
    {
        ProcessesList.ItemsSource = _processRows;
        BlockedList.ItemsSource = _blockedItems;
        RefreshBlocked();

        Tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source != Tabs) return; // SelectionChanged bubbles up from every ComboBox inside the tabs too
            if (Tabs.SelectedItem is System.Windows.Controls.TabItem { Header: "History" }) { _animateChart = true; _ = LoadHistory(); }
        };
        PrivacyList.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) RefreshPrivacy(); }; // a pill under History
        ConnectionsList.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) _ = LoadConnections(); };
        InitHistory();
        InitAppHistory();
        InitEvents();
        InitRemote();
        InitAutomation();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        // Recording is always on: Sysoptimizer starts with Windows into the tray, and closing the window only
        // hides it there. Exit in the tray menu stops it; an update's Application.Shutdown closes it too.
        SetupTray();
        // Point the logon task at this exe on every start: an install or update may have moved it since.
        // Never from a Debug build: a test run would capture the task, and logon (and the updater's
        // restart) would then keep launching that stale dev exe instead of the installed one.
#if !DEBUG
        Task.Run(() => { if (BackgroundMode.Register() is { } error) Dispatcher.Invoke(() => Log($"Couldn't set up starting with Windows — {error}")); });
#endif
        Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true; // keep recording; the tray icon brings it back
            Hide();
        };
        Closed += (_, _) => _tray?.Dispose();
    }

    private int _insightsTicket;

    /// <summary>
    /// The "From the last 7 days" card for the PC being shown: its week at one row per minute and its Windows
    /// starts, read and weighed off the UI thread (a watched PC's over the network).
    /// </summary>
    private void RefreshInsights()
    {
        int ticket = ++_insightsTicket;
        var source = _source;
        var now = DateTime.Now;
        Task.Run(() =>
        {
            var week = source != null ? source.ReadMinutes(now.AddDays(-7), now) : HistoryStore.ReadMinutes(now.AddDays(-7), now);
            List<Boot> boots;
            try { boots = source != null ? JsonSerializer.Deserialize<List<Boot>>(source.List("boots")) ?? new() : BootService.Read(); }
            catch (RemoteHistoryException) { boots = new(); } // an older version there: the rest still holds
            return InsightService.From(week, boots, DateTime.UtcNow);
        }).ContinueWith(t =>
        {
            if (ticket != _insightsTicket) return; // the PC shown changed meanwhile: a newer one follows
            var said = t.IsCompletedSuccessfully ? t.Result : new List<string>();
            InsightsTitle.Text = source == null ? "FROM THE LAST 7 DAYS" : $"FROM {source.Name.ToUpperInvariant()}'S LAST 7 DAYS";
            InsightsList.ItemsSource = said;
            InsightsCard.Visibility = said.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private bool _scanningChanges;

    /// <summary>
    /// Apps installed, removed or updated since the last look, and Windows updates and drivers from Windows'
    /// logs since then — written into the history, where the History chart marks them. The first look only
    /// takes note of what's there.
    /// </summary>
    private void ScanChanges()
    {
        if (_scanningChanges) return;
        _scanningChanges = true;
        const string ScannedValue = "ChangesScanned";
        DateTime? last;
        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Sysoptimizer"))
            last = key?.GetValue(ScannedValue) is string text && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        var started = DateTime.UtcNow;
        Task.Run(() =>
        {
            var found = new List<(DateTime Utc, string Kind, string Detail)>();
            var apps = UninstallService.GetInstalledApps().GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Version ?? "", StringComparer.OrdinalIgnoreCase);
            if (ChangeService.Load("installed-apps.txt") is { } before) found.AddRange(ChangeService.Diff(before, apps).Select(c => (started, c.Kind, c.Detail)));
            ChangeService.Save("installed-apps.txt", apps);
            // The first time, the logs' past only fills in which driver each device has: none of it is news.
            var drivers = ChangeService.Load("drivers.txt");
            var windows = BootService.WindowsChanges(drivers == null || last == null ? started.AddDays(-90) : last.Value, drivers ??= new(StringComparer.OrdinalIgnoreCase));
            if (last != null) found.AddRange(windows);
            ChangeService.Save("drivers.txt", drivers);
            return found;
        }).ContinueWith(t =>
        {
            _scanningChanges = false;
            if (!t.IsCompletedSuccessfully) { Log($"Couldn't check what changed on this PC — {t.Exception?.InnerException?.Message}"); return; }
            foreach (var (at, kind, detail) in t.Result.OrderBy(c => c.Utc)) HistoryStore.WriteEvent(kind, detail, at);
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Sysoptimizer");
            key.SetValue(ScannedValue, started.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Runs on every 1-second resource tick: records the history and feeds the live tabs.</summary>
    private HashSet<string>? _runningApps;

    private void OnResourceTick(ResourceSnapshot snap)
    {
        _tick++;
        var processes = snap.Processes;
        if (processes != null) _lastProcesses = processes;
        bool processesShown = ProcessesList.IsVisible;

        var now = DateTime.UtcNow;
        var sample = new SysSample(now, (float)snap.CpuPercent, (float)snap.MemPercent,
            snap.GpuAvailable ? (float)snap.GpuPercent : float.NaN, (float)snap.CpuTempC, (float)snap.GpuTempC,
            (float)snap.Disks.Sum(d => d.ReadMBs + d.WriteMBs), (float)snap.Nets.Sum(n => n.DownMbps + n.UpMbps),
            (float)snap.CpuWatts, (float)snap.GpuWatts, snap.Fans.Count > 0 ? (float)snap.Fans.Max(f => f.Rpm) : float.NaN,
            snap.Battery is { } battery ? (float)battery.Percent : float.NaN, (float)snap.Fps);
        var top = snap.RecordApps && processes != null
            ? ProcessMonitor.ForHistory(processes).Select(p => new ProcSample(now, p.Name, (float)p.Cpu, (float)p.RamMB, (float)p.Gpu, p.Fps >= 1 ? (float)p.Fps : float.NaN, p.Instances)).ToList()
            : null;
        try
        {
            if (_tick == 1) HistoryStore.WriteEvent("start", (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Environment.TickCount64 / 1000).ToString());
            HistoryStore.Write(sample, top);
            if (processes != null) RecordLaunches(processes);
        }
        catch (Exception ex)
        {
            if (!_historyWriteFailed) Log($"History recording failed — {ex.Message}");
            _historyWriteFailed = true;
        }

        CheckAlerts(snap, processes);
        if (processesShown && processes != null && _source == null) UpdateProcessRows();
        if (PrivacyList.IsVisible && _tick % 5 == 0) RefreshPrivacy();
        if (ConnectionsList.IsVisible && _tick % 2 == 0) _ = LoadConnections();
        if (HistoryChart.IsVisible && _historyEnd == null && !_navDragging && !_chartSelecting && _pan == null && _tick % 10 == 0) _ = LoadHistory();
        ReleaseHistoryIfHidden();
        if (_tick % 300 == 60) ScanChanges(); // a minute after the start, then every five
        if (_tick % 3600 == 90) RefreshInsights(); // hourly: a week's summary barely moves in an hour

        if (_tick == 15 && !_pawnIoHintShown)
        {
            _pawnIoHintShown = true;
            if (_resourceMonitor?.SensorError is { } error) Log($"Temperatures unavailable — {error}");
            if (_resourceMonitor?.FpsError is { } fpsError) Log($"FPS unavailable — {fpsError}");
            else if (double.IsNaN(snap.CpuTempC)) Log("CPU temperature needs the PawnIO driver — install it with: winget install namazso.PawnIO");
        }
    }

    private Dictionary<string, DateTime> _newApps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Logs each app that appeared since the last process sample. Only apps outside the Windows folder
    /// (svchost, conhost, RuntimeBroker and friends start and stop all day), and only once an app is still
    /// there at the next sample — a command-line tool that lives for a second isn't a launch anyone means.
    /// </summary>
    private void RecordLaunches(List<ProcessUsage> processes)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        var apps = processes.Where(p => p.Path != null && !p.Path.StartsWith(windows, StringComparison.OrdinalIgnoreCase))
                            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, firstSeen) in _newApps)
            if (apps.Contains(name))
            {
                HistoryStore.WriteEvent("launch", name, firstSeen);
                CheckLaunchSignature(name, processes.First(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Path);
            }
        _newApps = _runningApps == null
            ? new(StringComparer.OrdinalIgnoreCase)
            : apps.Where(a => !_runningApps.Contains(a)).ToDictionary(a => a, _ => DateTime.UtcNow, StringComparer.OrdinalIgnoreCase);
        _runningApps = apps;
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        try
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Suspend) HistoryStore.WriteEvent("sleep");
            else if (e.Mode == Microsoft.Win32.PowerModes.Resume) HistoryStore.WriteEvent("wake");
        }
        catch { } // a missed sleep marker only makes that gap draw as "not recording"
    }

    // --- Processes ---

    private void UpdateProcessRows()
    {
        string filter = ProcessFilterBox.Text.Trim();
        var shown = _source == null ? _lastProcesses : _remoteProcesses;
        // Sorted by half-percent steps: the long tail of apps near 0% CPU swapped places on every tick over
        // a tenth of a percent, and moving ~170 rows a second stuttered the list. Ties go by name, so it holds still.
        Func<ProcessUsage, double> key = _processSort switch
        {
            "ram" => p => p.RamMB, "gpu" => p => Math.Round(p.Gpu * 2), "read" => p => Math.Round(p.ReadMBs * 20), "write" => p => Math.Round(p.WriteMBs * 20),
            "pid" => p => -p.Pid, "name" => _ => 0, _ => p => Math.Round(p.Cpu * 2),
        };
        var sorted = shown
            .Where(p => filter.Length == 0 || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || (p.Description?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderByDescending(key).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var totals = (Cpu: shown.Sum(p => p.Cpu), Ram: shown.Sum(p => p.RamMB), Read: shown.Sum(p => p.ReadMBs), Write: shown.Sum(p => p.WriteMBs), Gpu: shown.Sum(p => p.Gpu));

        foreach (var gone in _processRowMap.Keys.Except(shown.Select(p => p.Name), StringComparer.OrdinalIgnoreCase).ToList())
            _processRowMap.Remove(gone);

        var rows = new List<object>();
        // Argus' two groups: what has a window on the desktop, then everything else. A watched PC (an older
        // Sysoptimizer) doesn't say which is which, so its list stays one.
        bool grouped = shown.Any(p => p.HasWindow);
        foreach (var (group, members) in new[] { (_appsGroup, sorted.Where(p => p.HasWindow || !grouped).ToList()), (_backgroundGroup, sorted.Where(p => grouped && !p.HasWindow).ToList()) })
        {
            if (members.Count == 0) continue;
            if (grouped)
            {
                group.Update(members);
                rows.Add(group);
                if (!group.IsExpanded) continue;
            }
            foreach (var p in members)
            {
                if (!_processRowMap.TryGetValue(p.Name, out var row)) _processRowMap[p.Name] = row = new ProcessRow { Name = p.Name };
                row.Update(p);
                row.SetHeat(totals.Cpu, totals.Ram, totals.Read, totals.Write, totals.Gpu);
                rows.Add(row);
            }
        }

        var wanted = rows.ToHashSet();
        for (int i = _processRows.Count - 1; i >= 0; i--)
            if (!wanted.Contains(_processRows[i])) _processRows.RemoveAt(i);
        // Move rather than rebuild: containers (and their checkbox state) are reused, nothing flickers.
        for (int i = 0; i < rows.Count; i++)
        {
            int current = _processRows.IndexOf(rows[i]);
            if (current < 0) _processRows.Insert(i, rows[i]);
            else if (current != i) _processRows.Move(current, i);
        }

        ProcessTotalCpu.Text = $"{totals.Cpu:0}%";
        ProcessTotalRam.Text = totals.Ram >= 1024 ? $"{totals.Ram / 1024:0.0} GB" : $"{totals.Ram:0} MB";
        ProcessTotalRead.Text = ProcessRow.Rate(totals.Read);
        ProcessTotalWrite.Text = ProcessRow.Rate(totals.Write);
        ProcessTotalGpu.Text = $"{totals.Gpu:0}%";
        ProcessCountText.Text = $"{shown.Count} processes" + (_source != null ? $" on {_source.Name}" : "");
        ShowProcessDetails();
    }

    private void ProcessGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProcessGroupRow group }) { group.IsExpanded = !group.IsExpanded; UpdateProcessRows(); }
    }
    private void ProcessSort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string sort }) _processSort = sort;
        UpdateProcessRows();
    }

    private void ProcessFilter_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (IsLoaded) UpdateProcessRows();
    }

    private async void EndTask_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _processRows.OfType<ProcessRow>().Where(r => r.IsChecked).ToList()) await EndProcess(row);
    }

    /// <summary>Ends every instance of the row's app.</summary>
    private async Task EndProcess(ProcessRow row)
    {
        if (_source is { } target) // the watched PC ends it (and refuses the ones Windows needs)
        {
            row.IsChecked = false;
            await RunOn(target, $"Ending {row.Name}", t => t.Run("kill", row.Name));
            return;
        }
        if (CriticalProcesses.Contains(row.Name)) { Log($"{row.Name}: not ended — Windows needs it running."); return; }
        int ended = 0, failed = 0;
        foreach (var p in Process.GetProcessesByName(row.Name))
        {
            using (p)
            {
                try { p.Kill(); ended++; }
                catch { failed++; }
            }
        }
        row.IsChecked = false;
        Log($"{row.Name}: {ended} ended" + (failed > 0 ? $", {failed} refused (protected)." : "."));
    }

    // --- The picked process, in place of This PC (Argus' details pane) ---

    private ProcessRow? _detailRow;
    private ProcessUsage? _detailUsage; // the reading last charted
    private (string? CommandLine, string? Parent) _detailInspect;
    private readonly Queue<(DateTime Time, double Value)> _detailCpu = new(), _detailRam = new();

    private void ProcessRow_Select(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProcessRow row } || row == _detailRow) return;
        if (_detailRow != null) _detailRow.IsSelected = false;
        _detailRow = row;
        row.IsSelected = true;
        _detailUsage = null;
        _detailInspect = default;
        _detailCpu.Clear();
        _detailRam.Clear();
        if (DetailCpuPlot.Children.Count == 0)
        {
            DetailCpuPlot.Children.Add(new LiveChart { Series = _detailCpu, AutoScale = true, StrokeThickness = 1.5 }.Themed("AccentCpu", "AreaFillCpu", themedStroke: false));
            DetailRamPlot.Children.Add(new LiveChart { Series = _detailRam, AutoScale = true, Unit = " MB", StrokeThickness = 1.5 }.Themed("AccentMem", "AreaFillMem", themedStroke: false));
        }
        ThisPcContent.Visibility = Visibility.Collapsed;
        ProcessDetails.Visibility = Visibility.Visible;
        DetailOpenButton.Visibility = _source == null && row.Usage.Path != null ? Visibility.Visible : Visibility.Collapsed;
        ShowProcessDetails();
        if (_source == null && row.Usage.Pid > 0) _ = InspectAsync(row, row.Usage.Pid);
    }

    private async Task InspectAsync(ProcessRow row, int pid)
    {
        try
        {
            var found = await Task.Run(() => ProcessMonitor.Inspect(pid));
            if (row != _detailRow) return;
            _detailInspect = found;
            ShowProcessDetails();
        }
        catch (System.Management.ManagementException ex) { AppLog.Write($"Process details: WMI failed — {ex.Message}"); }
    }

    /// <summary>Fills the pane from the row's latest reading; a new reading also goes on the two charts.</summary>
    private void ShowProcessDetails()
    {
        if (_detailRow is not { } row) return;
        var u = row.Usage;
        bool running = _processRowMap.TryGetValue(row.Name, out var current) && current == row;
        if (running && u != _detailUsage)
        {
            _detailUsage = u;
            var now = DateTime.UtcNow;
            foreach (var (series, value) in new[] { (_detailCpu, u.Cpu), (_detailRam, u.RamMB) })
            {
                series.Enqueue((now, value));
                while (series.Count > 150) series.Dequeue(); // 5 minutes at one reading every 2 s
            }
            LiveChart.RefreshAll();
        }
        DetailIcon.Source = row.Icon;
        DetailTitle.Text = u.Description ?? row.Name;
        DetailExe.Text = running ? row.ExeText : $"{row.ExeText} · not running anymore";
        DetailCpuText.Text = row.CpuText;
        DetailRamText.Text = row.RamText;

        DetailFacts.Children.Clear();
        if (u.Company != null) DetailFacts.Children.Add(PaneEntry("Publisher", u.Company, row.Badge));
        DetailFacts.Children.Add(PaneEntry("Process ID", u.Instances > 1 ? $"{u.Instances} processes" : u.Pid.ToString(), u.Instances > 1 ? $"First: {u.Pid}" : null));
        if (u.Started is { } started)
        {
            var up = DateTime.Now - started;
            DetailFacts.Children.Add(PaneEntry("Running since", started.Date == DateTime.Today ? started.ToString("t") : started.ToString("g"),
                up.TotalDays >= 1 ? $"{(int)up.TotalDays} d {up.Hours} h" : up.TotalHours >= 1 ? $"{(int)up.TotalHours} h {up.Minutes} min" : $"{Math.Max(1, (int)up.TotalMinutes)} min"));
        }
        if (u.Threads > 0) DetailFacts.Children.Add(PaneEntry("Threads · Handles", $"{u.Threads:N0} · {u.Handles:N0}", null));
        if (_detailInspect.Parent is { } parent) DetailFacts.Children.Add(PaneEntry("Started by", parent, null));
        if (_detailInspect.CommandLine is { } command) DetailFacts.Children.Add(PaneEntry("Command line", command, null, code: true));
        if (u.Path != null) DetailFacts.Children.Add(PaneEntry("Location", u.Path, null, code: true));
    }

    private void ProcessDetailsClose_Click(object sender, RoutedEventArgs e) => CloseProcessDetails();

    private void CloseProcessDetails()
    {
        if (_detailRow != null) _detailRow.IsSelected = false;
        _detailRow = null;
        ProcessDetails.Visibility = Visibility.Collapsed;
        ThisPcContent.Visibility = Visibility.Visible;
    }

    private void DetailOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_detailRow?.Usage.Path is { } path) Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    private async void DetailEnd_Click(object sender, RoutedEventArgs e)
    {
        if (_detailRow is { } row) await EndProcess(row);
    }

    private void BlockApps_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _processRows.OfType<ProcessRow>().Where(r => r.IsChecked).ToList())
        {
            row.IsChecked = false;
            if (row.Usage.Path is not { } path) { Log($"{row.Name}: can't block — Windows won't say where its exe is."); continue; }
            string? refused = AppBlocker.Block(path);
            Log(refused == null
                ? $"{Path.GetFileName(path)}: blocked — it won't start again until you unblock it. End task to stop the copy running now."
                : $"{row.Name}: not blocked — {refused}.");
        }
        RefreshBlocked();
        ProcessesList.Items.Refresh();
    }

    private void UnblockApps_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _blockedItems.Where(i => i.IsChecked).ToList())
        {
            AppBlocker.Unblock(item.Name);
            Log($"{item.Name}: unblocked.");
        }
        RefreshBlocked();
    }

    private void RefreshBlocked()
    {
        _blockedItems.Clear();
        foreach (var exe in AppBlocker.GetBlocked()) _blockedItems.Add(new OptionItem { Name = exe });
        BlockedPanel.Visibility = UnblockButton.Visibility = _blockedItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // --- Connections ---

    private List<Connections.Connection> _connections = new();
    private bool _connectionsLoading;

    /// <summary>The TCP and UDP endpoints, on this PC or the one being shown.</summary>
    private async Task LoadConnections()
    {
        if (_connectionsLoading) return;
        _connectionsLoading = true;
        var source = _source;
        try
        {
            var list = await Task.Run(() => source == null ? Connections.Read()
                : JsonSerializer.Deserialize<List<Connections.Connection>>(source.List("connections"), LiveJson) ?? new());
            if (source != _source) return;
            _connections = list.OrderBy(c => c.Process, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Protocol).ThenBy(c => c.LocalPort).ToList();
            ShowConnections();
        }
        catch (Exception ex) when (ex is RemoteHistoryException or JsonException)
        {
            if (source != _source) return;
            _connections = new();
            ShowConnections();
            ConnectionCountText.Text = $"{source!.Name}: {ex.Message} (it may need a newer Sysoptimizer).";
        }
        finally { _connectionsLoading = false; }
    }

    private void ShowConnections()
    {
        string q = ConnectionSearchBox.Text.Trim();
        bool hideIdle = ConnectionsHideIdle.IsChecked == true;
        var shown = _connections.Where(c => (!hideIdle || c.State is "Listening" or "Established")
            && (q.Length == 0 || c.Process.Contains(q, StringComparison.CurrentCultureIgnoreCase) || c.LocalPort.ToString() == q || c.RemotePortText == q
                || c.Pid.ToString() == q || c.LocalAddress.StartsWith(q) || c.RemoteAddress.StartsWith(q))).ToList();
        // Keep the scroll position: only swap the list when what it shows has changed.
        if (ConnectionsList.ItemsSource is not List<Connections.Connection> old || !old.SequenceEqual(shown)) ConnectionsList.ItemsSource = shown;
        ConnectionCountText.Text = $"Listening {_connections.Count(c => c.State == "Listening")} · Established {_connections.Count(c => c.State == "Established")} · UDP {_connections.Count(c => c.Protocol == "UDP")}"
            + (shown.Count < _connections.Count ? $" · {shown.Count} shown" : "");
    }

    private void ConnectionSearch_Changed(object sender, RoutedEventArgs e) => ShowConnections();

    // --- Privacy ---

    private void RefreshPrivacy()
    {
        var items = PrivacyService.GetAccessLog().Select(a => new OptionItem
        {
            Name = a.App,
            Description = $"{a.Capability} · {a.Id}",
            Note = a.InUse ? $"{a.Capability.ToUpperInvariant()} IN USE NOW" : Ago(a.LastStop ?? a.LastStart!.Value),
        }).ToList();
        PrivacyList.ItemsSource = items.Count > 0 ? items : new List<OptionItem> { new() { Name = "Nothing yet", Description = "No app has used the camera, microphone or location." } };
    }

    private static string Ago(DateTime when)
    {
        var span = DateTime.Now - when;
        return span.TotalMinutes < 1 ? "just now"
             : span.TotalHours < 1 ? $"{span.TotalMinutes:0} min ago"
             : span.TotalDays < 1 ? $"{span.TotalHours:0} h ago"
             : when.ToString("d MMM yyyy, HH:mm");
    }

    // --- Background / tray ---

    private System.Windows.Forms.NotifyIcon? _tray;
    private bool _exiting;

    private void SetupTray()
    {
        if (_tray != null) return;
        using var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        var menu = TrayMenu.Create();
        menu.Items.Add("Open Sysoptimizer", null, (_, _) => ShowFromTray());
        menu.Items.Add("What's new", null, (_, _) => WhatsNewWindow.Open());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit (stops recording)", null, (_, _) => ExitApp());
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(stream, System.Windows.Forms.SystemInformation.SmallIconSize),
            Text = "Sysoptimizer — recording",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    /// <summary>The tray icon's tooltip names each wireless device and its battery (Windows cuts a tooltip at 127 characters).</summary>
    private void ShowTrayBatteries(List<PeripheralBattery> devices)
    {
        if (_tray == null) return;
        string text = string.Join("\n", devices.Select(d => $"{d.Name}: {d.Shown}").Prepend("Sysoptimizer — recording"));
        if (text.Length > 127) text = text[..127];
        if (_tray.Text != text) _tray.Text = text;
    }

    public void ShowFromTray()
    {
        bool wasHidden = !IsVisible;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (wasHidden) _ = CheckForUpdate(manual: false); // an update announced in the tray opens its dialog now
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
        System.Windows.Application.Current.Shutdown();
    }

    // --- Claude connector (MCP) ---

    private void ConnectClaude_Click(object sender, RoutedEventArgs e)
    {
        string server = Path.Combine(AppContext.BaseDirectory, "sysoptimizer-mcp.exe");
        if (!File.Exists(server)) { Log("sysoptimizer-mcp.exe isn't next to Sysoptimizer — install with the setup to use the Claude connector."); return; }

        foreach (string configDir in ClaudeDesktopConfigDirs())
        {
            string config = Path.Combine(configDir, "claude_desktop_config.json");
            try
            {
                var root = File.Exists(config) ? JsonNode.Parse(File.ReadAllText(config)) as JsonObject : new JsonObject();
                if (root == null) throw new JsonException("not a JSON object");
                if (root["mcpServers"] is not JsonObject servers) root["mcpServers"] = servers = new JsonObject();
                servers["sysoptimizer"] = new JsonObject { ["command"] = server };
                if (File.Exists(config)) File.Copy(config, config + ".bak", overwrite: true);
                File.WriteAllText(config, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                Log($"Claude Desktop: Sysoptimizer connector added ({config}). Restart Claude Desktop to load it.");
            }
            catch (Exception ex) { Log($"Claude Desktop: left {config} untouched — {ex.Message}"); }
        }

        System.Windows.Clipboard.SetText($"claude mcp add --scope user sysoptimizer -- \"{server}\"");
        Log("Claude Code: the setup command is on your clipboard — paste it into a terminal.");
    }

    /// <summary>
    /// 1.20 moved the app from Program Files\Sysoptimizer to Program Files\ProtagonistLabs\Sysoptimizer, so a connector set up
    /// before points at an exe that is gone: Claude Desktop's config (written by Connect to Claude) and Claude Code's
    /// ~/.claude.json (from the command it put on the clipboard). Only that exact old path is replaced, nothing else touched.
    /// </summary>
    internal static void RepointClaude()
    {
        string server = Path.Combine(AppContext.BaseDirectory, "sysoptimizer-mcp.exe");
        string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sysoptimizer", "sysoptimizer-mcp.exe");
        if (!File.Exists(server) || server.Equals(old, StringComparison.OrdinalIgnoreCase)) return;
        string from = JsonEncodedText.Encode(old).ToString(), to = JsonEncodedText.Encode(server).ToString();
        var configs = ClaudeDesktopConfigDirs().Select(d => Path.Combine(d, "claude_desktop_config.json"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json"));
        foreach (string config in configs)
        {
            try
            {
                if (!File.Exists(config)) continue;
                string text = File.ReadAllText(config);
                if (!text.Contains(from, StringComparison.OrdinalIgnoreCase)) continue;
                File.WriteAllText(config + ".tmp", text.Replace(from, to, StringComparison.OrdinalIgnoreCase));
                File.Move(config + ".tmp", config, overwrite: true);
                AppLog.Write($"Claude connector now starts {server} ({config})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Write($"Couldn't repoint the Claude connector in {config}: {ex.Message}"); }
        }
    }

    /// <summary>Classic install keeps its config in %APPDATA%\Claude; the Store (MSIX) build virtualizes it under its package.</summary>
    private static IEnumerable<string> ClaudeDesktopConfigDirs()
    {
        string classic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude");
        if (Directory.Exists(classic)) yield return classic;
        string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        if (!Directory.Exists(packages)) yield break;
        foreach (var package in Directory.GetDirectories(packages, "Claude_*"))
        {
            string virtualized = Path.Combine(package, "LocalCache", "Roaming", "Claude");
            if (Directory.Exists(virtualized)) yield return virtualized;
        }
    }
}
