using System.Runtime.InteropServices;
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
        InitFans();
        InitColumns();
        InitStress();
        InitMiniPanel();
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
        Closed += (_, _) => { _tray?.Dispose(); SaveTraffic(); };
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

    private readonly TrafficLog _traffic = TrafficLog.Load();
    private long _trafficAt;

    /// <summary>Each adapter's rate times the time since the last reading, added to today's; written once a minute and on closing.</summary>
    private void CountTraffic(ResourceSnapshot snap)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double seconds = _trafficAt == 0 ? 0 : Math.Min(10, (now - _trafficAt) / (double)System.Diagnostics.Stopwatch.Frequency);
        _trafficAt = now;
        foreach (var n in snap.Nets)
            _traffic.Add(DateTime.Now, n.Name, n.DownMbps * seconds / 8000, n.UpMbps * seconds / 8000);
        if (_tick % 60 == 0) SaveTraffic();
    }

    private void SaveTraffic()
    {
        try { _traffic.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the next minute tries again
    }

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

        ShowMiniPanel(snap);
        CountTraffic(snap);
        CheckAlerts(snap, processes);
        if (processes != null) ApplyAppRules(processes);
        if (_tick % 5 == 0 && PriorityRules.Count > 0) ApplyPriorityRules();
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

    private (int Port, long At, HashSet<int> Pids)? _portSearch;

    /// <summary>
    /// ":3000" or "port:443" in the search field: the processes with a connection or a listener on that port,
    /// local or remote (as NeoHtop does). Read again once a second while the search stays; null for any other search.
    /// </summary>
    private HashSet<int>? PortPids(string filter)
    {
        string digits = filter.StartsWith(':') ? filter[1..] : filter.StartsWith("port:", StringComparison.OrdinalIgnoreCase) ? filter[5..] : "";
        if (_source != null || !int.TryParse(digits.Trim(), out int port) || port is < 1 or > 65535) return null;
        if (_portSearch is { } last && last.Port == port && Environment.TickCount64 - last.At < 1000) return last.Pids;
        var pids = Connections.Read().Where(c => c.LocalPort == port || c.RemotePort == port).Select(c => c.Pid).ToHashSet();
        _portSearch = (port, Environment.TickCount64, pids);
        return pids;
    }

    private void UpdateProcessRows()
    {
        string filter = ProcessFilterBox.Text.Trim();
        var shown = _source == null ? _lastProcesses : _remoteProcesses;
        // Sorted by half-percent steps: the long tail of apps near 0% CPU swapped places on every tick over
        // a tenth of a percent, and moving ~170 rows a second stuttered the list. Ties go by name, so it holds still.
        Func<ProcessUsage, double> key = _processSort switch
        {
            "ram" => p => p.RamMB, "gpu" => p => Math.Round(p.Gpu * 2), "read" => p => Math.Round(p.ReadMBs * 20), "write" => p => Math.Round(p.WriteMBs * 20),
            "io" => p => Math.Round(p.IoMBs * 20), "net" => p => Math.Round(p.NetMBs * 20),
            "pid" => p => -p.Pid, "name" => _ => 0, _ => p => Math.Round(p.Cpu * 2),
        };
        if (HideSystemBox.IsChecked == true) shown = shown.Where(p => !IsWindowsOwn(p)).ToList();
        var portPids = PortPids(filter);
        var sorted = shown
            .Where(p => portPids != null ? portPids.Contains(p.Pid) || (p.Children?.Any(c => portPids.Contains(c.Pid)) ?? false)
                        : filter.Length == 0 || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || (p.Description?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderByDescending(key).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var totals = (Cpu: shown.Sum(p => p.Cpu), Ram: shown.Sum(p => p.RamMB), Read: shown.Sum(p => p.ReadMBs), Write: shown.Sum(p => p.WriteMBs),
            Io: shown.Sum(p => p.IoMBs), Gpu: shown.Sum(p => p.Gpu), Net: shown.Sum(p => p.NetMBs));

        foreach (var gone in _processRowMap.Keys.Except(shown.Select(p => p.Name), StringComparer.OrdinalIgnoreCase).ToList())
            _processRowMap.Remove(gone);

        var rows = _processView == "apps" ? new List<object>() : ProcessRowsFlat(sorted, key);
        // Two groups: what has a window on the desktop, then everything else. A watched PC (an older
        // Sysoptimizer) doesn't say which is which, so its list stays one.
        bool grouped = shown.Any(p => p.HasWindow);
        if (_processView == "apps")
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
                row.SetHeat(totals.Cpu, totals.Ram, totals.Read, totals.Write, totals.Io, totals.Gpu, totals.Net);
                rows.Add(row);
                if (row.IsExpanded && p.Children?.Count > 1)
                    foreach (var child in p.Children)
                    {
                        if (!_processChildMap.TryGetValue(child.Pid, out var childRow)) _processChildMap[child.Pid] = childRow = new ProcessChildRow { Pid = child.Pid };
                        childRow.Indent = 64;
                        childRow.Update(child);
                        rows.Add(childRow);
                    }
            }
        }

        var wanted = rows.ToHashSet();
        foreach (var gone in _processChildMap.Where(kv => !wanted.Contains(kv.Value)).Select(kv => kv.Key).ToList()) _processChildMap.Remove(gone);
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
        ProcessTotalIo.Text = ProcessRow.Rate(totals.Io);
        ProcessTotalGpu.Text = $"{totals.Gpu:0}%";
        ProcessTotalNet.Text = ProcessRow.Rate(totals.Net);
        ProcessCountText.Text = $"{shown.Sum(p => Math.Max(1, p.Instances))} processes" + (_source != null ? $" on {_source.Name}" : "");
        ShowProcessDetails();
    }

    private void ProcessGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProcessGroupRow group }) { group.IsExpanded = !group.IsExpanded; UpdateProcessRows(); }
    }
    private readonly Dictionary<int, ProcessChildRow> _processChildMap = new();

    /// <summary>The arrow before an app that runs several processes: lists them under it, or folds them away.</summary>
    private void ProcessExpand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProcessRow row }) return;
        row.IsExpanded = !row.IsExpanded;
        UpdateProcessRows();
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

    /// <summary>
    /// This PC's parts give way to the table in a narrow window: the table's seven number columns take about 600 px and
    /// the names need the rest. A picked process's details still show, whatever the width.
    /// </summary>
    private void FitThisPcPane() =>
        ThisPcPane.Visibility = RunningPage.ActualWidth >= 1150 || ProcessDetails.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

    private void RunningPage_SizeChanged(object sender, SizeChangedEventArgs e) => FitThisPcPane();

    // --- The picked process, in place of This PC ---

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
        FitThisPcPane();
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
        FitThisPcPane();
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

    // --- Right-click on a process (this PC only: a watched PC takes only "end"). On an app's row it acts on
    //     every instance of it; on a process's own row (Tree, List, or unfolded under its app) on that one. ---

    private static object? MenuTarget(object sender) => (sender as FrameworkElement)?.DataContext;

    private static (string Name, string? Path) Describe(object? target) => target switch
    {
        ProcessRow r => (r.Name, r.Usage.Path),
        ProcessChildRow c => (c.Usage.Name, c.Usage.Path),
        _ => ("", null),
    };

    private static List<Process> Running(object? target)
    {
        if (target is ProcessRow r) return Process.GetProcessesByName(r.Name).ToList();
        if (target is ProcessChildRow c)
            try { return new() { Process.GetProcessById(c.Pid) }; } catch (ArgumentException) { } // gone meanwhile
        return new();
    }

    private void ProcessMenu_Opening(object sender, System.Windows.Controls.ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: var target, ContextMenu: { } menu } || target is not (ProcessRow or ProcessChildRow)) return;
        var (name, path) = Describe(target);
        foreach (var item in menu.Items.OfType<System.Windows.Controls.MenuItem>())
        {
            string header = (string)item.Header;
            item.IsEnabled = header == "End task" ? target is ProcessRow || _source == null
                : _source == null && (header != "Open file location" || path != null);
            if (header == "Always use this priority") item.IsChecked = PriorityRules.ContainsKey(name);
        }
    }

    private async void ProcessMenuEnd_Click(object sender, RoutedEventArgs e)
    {
        switch (MenuTarget(sender))
        {
            case ProcessRow row: await EndProcess(row); break;
            case ProcessChildRow child: EndOne(child, tree: false); break;
        }
    }

    private void ProcessMenuEndTree_Click(object sender, RoutedEventArgs e)
    {
        var target = MenuTarget(sender);
        if (target is ProcessChildRow child) { EndOne(child, tree: true); return; }
        var (name, _) = Describe(target);
        if (CriticalProcesses.Contains(name)) { Log($"{name}: not ended — Windows needs it running."); return; }
        int done = ForEach(target, p => p.Kill(entireProcessTree: true), out int refused);
        Log($"{name}: {done} ended with everything they started" + (refused > 0 ? $", {refused} refused (protected)." : "."));
    }

    private void EndOne(ProcessChildRow child, bool tree)
    {
        string name = child.Usage.Name;
        if (CriticalProcesses.Contains(name)) { Log($"{name}: not ended — Windows needs it running."); return; }
        int done = ForEach(child, p => p.Kill(entireProcessTree: tree), out _);
        Log(done > 0 ? $"{name} ({child.Pid}) ended" + (tree ? " with everything it started." : ".") : $"{name} ({child.Pid}): refused (protected).");
    }

    private void ProcessMenuPriority_Click(object sender, RoutedEventArgs e)
    {
        var target = MenuTarget(sender);
        if (sender is not FrameworkElement { Tag: string tag }) return;
        var priority = Enum.Parse<ProcessPriorityClass>(tag);
        var (name, _) = Describe(target);
        int done = ForEach(target, p => p.PriorityClass = priority, out int refused);
        if (PriorityRules.ContainsKey(name)) SetPriorityRule(name, priority); // a rule follows the priority last chosen
        Log($"{name}: priority {((System.Windows.Controls.MenuItem)sender).Header} on {done}" + (refused > 0 ? $", {refused} refused." : "."));
    }

    private void ProcessMenuEfficiency_Click(object sender, RoutedEventArgs e)
    {
        var target = MenuTarget(sender);
        var (name, _) = Describe(target);
        int done = ForEach(target, p =>
        {
            p.PriorityClass = ProcessPriorityClass.Idle;
            var state = new PowerThrottling { Version = 1, ControlMask = 1, StateMask = 1 }; // execution speed: throttled
            if (!SetProcessInformation(p.Handle, 4 /* ProcessPowerThrottling */, ref state, Marshal.SizeOf<PowerThrottling>()))
                throw new System.ComponentModel.Win32Exception();
        }, out int refused);
        Log($"{name}: efficiency mode on {done}" + (refused > 0 ? $", {refused} refused." : ". Back to normal: Set priority → Normal, or restart it."));
    }

    private void ProcessMenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (Describe(MenuTarget(sender)).Path is { } path) Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    private void ProcessMenuCopy_Click(object sender, RoutedEventArgs e)
    {
        var (name, _) = Describe(MenuTarget(sender));
        if (name.Length > 0) System.Windows.Clipboard.SetText(name + ".exe");
    }

    /// <summary>Runs on each running process of the target; counts the ones Windows refused (protected, or gone).</summary>
    private static int ForEach(object? target, Action<Process> act, out int refused)
    {
        int done = 0; refused = 0;
        foreach (var p in Running(target))
            using (p)
            {
                try { act(p); done++; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { refused++; }
            }
        return done;
    }

    // --- Priority rules: an app's priority, set again each time it starts ---

    private const string RulesKey = @"Software\Sysoptimizer\PriorityRules";
    private Dictionary<string, ProcessPriorityClass>? _priorityRules;

    private Dictionary<string, ProcessPriorityClass> PriorityRules
    {
        get
        {
            if (_priorityRules != null) return _priorityRules;
            _priorityRules = new(StringComparer.OrdinalIgnoreCase);
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RulesKey);
            foreach (var name in key?.GetValueNames() ?? Array.Empty<string>())
                if (Enum.TryParse<ProcessPriorityClass>(key!.GetValue(name) as string, out var priority)) _priorityRules[name] = priority;
            return _priorityRules;
        }
    }

    private void SetPriorityRule(string name, ProcessPriorityClass? priority)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RulesKey);
        if (priority is { } value) { key.SetValue(name, value.ToString()); PriorityRules[name] = value; }
        else { key.DeleteValue(name, false); PriorityRules.Remove(name); }
    }

    /// <summary>Turns the rule on with the app's priority now (or off): Set priority first, then this.</summary>
    private void ProcessMenuRule_Click(object sender, RoutedEventArgs e)
    {
        var target = MenuTarget(sender);
        var (name, _) = Describe(target);
        if (name.Length == 0) return;
        if (PriorityRules.ContainsKey(name)) { SetPriorityRule(name, null); Log($"{name}: its priority is left alone again."); return; }
        var running = Running(target);
        ProcessPriorityClass now = ProcessPriorityClass.Normal;
        try { if (running.Count > 0) now = running[0].PriorityClass; } catch (System.ComponentModel.Win32Exception) { }
        running.ForEach(p => p.Dispose());
        SetPriorityRule(name, now);
        Log($"{name}: priority {now} each time it starts.");
    }

    /// <summary>Every few seconds: puts back the rule's priority on any process of a ruled app that doesn't have it (a new start).</summary>
    private void ApplyPriorityRules()
    {
        foreach (var (name, priority) in PriorityRules)
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                    try { if (p.PriorityClass != priority) p.PriorityClass = priority; }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { } // protected, or gone
    }

    // --- Find a window's process: press the crosshair, drag onto a window, let go ---

    private void FindWindow_Down(object sender, MouseButtonEventArgs e)
    {
        var button = (UIElement)sender;
        button.CaptureMouse();
        Mouse.OverrideCursor = Cursors.Cross;
        e.Handled = true;
    }

    private void FindWindow_Up(object sender, MouseButtonEventArgs e)
    {
        var button = (UIElement)sender;
        if (!button.IsMouseCaptured) return;
        button.ReleaseMouseCapture();
        Mouse.OverrideCursor = null;
        e.Handled = true;
        if (!GetCursorPos(out var point)) return;
        var window = GetAncestor(WindowFromPoint(point), 2 /* GA_ROOT */);
        GetWindowThreadProcessId(window, out int pid);
        var app = _lastProcesses.FirstOrDefault(p => p.Pid == pid || (p.Children?.Any(c => c.Pid == pid) ?? false));
        if (app == null || pid == Environment.ProcessId) { Log("No window of another app there."); return; }
        if (_source != null) { Log("Finding a window's process works on this PC only."); return; }
        ProcessFilterBox.Clear();
        UpdateProcessRows();
        if (_processRowMap.TryGetValue(app.Name, out var row)) ProcessRow_Select(new FrameworkElement { DataContext = row }, e);
        Log($"That window is {app.Name}.exe (PID {pid}).");
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    // --- Views: Apps, Tree, List; and Windows' own processes hidden or not ---

    private string _processView = "apps";

    private void ProcessView_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton { Tag: string view }) _processView = view;
        if (IsLoaded) UpdateProcessRows();
    }

    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";

    private static bool IsWindowsOwn(ProcessUsage p) => p.Path == null || p.Path.StartsWith(WindowsFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary>The Tree and List views: one row per process, in Tree under the process that started it.</summary>
    private List<object> ProcessRowsFlat(List<ProcessUsage> apps, Func<ProcessUsage, double> key)
    {
        var all = apps.SelectMany(a => a.Children ?? new[] { a }).ToList();
        var order = all.OrderByDescending(key).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var rows = new List<object>();
        ProcessChildRow Row(ProcessUsage p, double indent)
        {
            if (!_processChildMap.TryGetValue(p.Pid, out var row)) _processChildMap[p.Pid] = row = new ProcessChildRow { Pid = p.Pid };
            row.Indent = indent;
            row.Update(p);
            return row;
        }
        if (_processView == "list")
        {
            foreach (var p in order) rows.Add(Row(p, 10));
            return rows;
        }
        // A parent that isn't listed (exited, filtered out, hidden) makes its children roots. A pid is reused once
        // its process is gone, so a "parent" started after its child isn't the one that started it.
        var byPid = all.ToDictionary(p => p.Pid);
        var children = order.Where(p => byPid.TryGetValue(p.ParentPid, out var parent) && parent.Pid != p.Pid
                                        && (parent.Started == null || p.Started == null || parent.Started <= p.Started))
                            .ToLookup(p => p.ParentPid);
        var placed = new HashSet<int>();
        void Add(ProcessUsage p, int depth)
        {
            if (!placed.Add(p.Pid)) return; // a loop in reused pids
            rows.Add(Row(p, 10 + depth * 18));
            foreach (var child in children[p.Pid]) Add(child, depth + 1);
        }
        var hasParent = children.SelectMany(g => g).Select(p => p.Pid).ToHashSet();
        foreach (var p in order.Where(p => !hasParent.Contains(p.Pid))) Add(p, 0);
        return rows;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottling { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottling info, int size);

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
    private void ConnectionClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Connections.Connection c }) return;
        if (_source != null) { Log("Closing a connection works on this PC only."); return; }
        var refused = Connections.Close(c);
        Log(refused == null ? $"{c.Process}: connection to {c.RemoteAddress}:{c.RemotePort} closed." : $"{c.Process}: not closed — {refused}.");
        _ = LoadConnections();
    }

    private void ConnectionEnd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Connections.Connection c }) return;
        if (_source != null) { Log("Ending a process from here works on this PC only."); return; }
        if (CriticalProcesses.Contains(c.Process) || c.Pid <= 4) { Log($"{c.Process}: not ended — Windows needs it running."); return; }
        try { using var p = Process.GetProcessById(c.Pid); p.Kill(); Log($"{c.Process} ({c.Pid}) ended."); }
        catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException) { Log($"{c.Process}: not ended — {ex.Message}"); }
        _ = LoadConnections();
    }

    private void ConnectionCopy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Connections.Connection c })
            System.Windows.Clipboard.SetText(c.RemotePort > 0 ? $"{c.RemoteAddress}:{c.RemotePort}" : $"{c.LocalAddress}:{c.LocalPort}");
    }

    // --- A file or folder dropped on the window: who has it open ---

    private void FileLock_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && _source == null) { e.Effects = DragDropEffects.Link; e.Handled = true; }
    }

    private async void FileLock_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || _source != null) return;
        e.Handled = true;
        string what = paths.Length == 1 ? Path.GetFileName(paths[0].TrimEnd('\\')) : $"{paths.Length} items";
        List<FileLocks.Holder> holders;
        try { holders = await Task.Run(() => FileLocks.Find(paths)); }
        catch (IOException ex) { Log($"{what}: couldn't tell who has it open — {ex.Message}."); return; }
        if (holders.Count == 0) { Log($"{what}: no process has it open."); return; }
        string list = string.Join("\n", holders.Select(h => $"  {h.Name} (PID {h.Pid})"));
        if (!Ask($"{what} is open in:\n\n{list}\n\nEnd them? Anything unsaved in them is lost.", "End them", destroys: true))
        { Log($"{what} is open in {string.Join(", ", holders.Select(h => h.Name))}."); return; }
        foreach (var h in holders)
            try { using var p = Process.GetProcessById(h.Pid); if (!CriticalProcesses.Contains(p.ProcessName)) { p.Kill(); Log($"{h.Name} ({h.Pid}) ended."); } else Log($"{h.Name}: not ended — Windows needs it running."); }
            catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException) { Log($"{h.Name}: not ended — {ex.Message}"); }
    }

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
    private System.Drawing.Icon? _appIcon;
    private string? _trayTemp; // the chosen temperature's line, while the icon shows it
    private string[] _trayBatteries = Array.Empty<string>();
    private bool _exiting;

    private void SetupTray()
    {
        if (_tray != null) return;
        using var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        var plans = new System.Windows.Forms.ToolStripMenuItem("Power plan");
        var fans = new System.Windows.Forms.ToolStripMenuItem("Fan profile");
        var mini = new System.Windows.Forms.ToolStripMenuItem("Mini panel", null, (_, _) => SetMiniPanel(_mini == null));
        var install = new System.Windows.Forms.ToolStripMenuItem("Install update", null, (_, _) => InstallWaitingUpdate()) { Available = false };
        var installLine = new System.Windows.Forms.ToolStripSeparator { Available = false };
        var menu = TrayMenu.Create(() =>
        {
            FillPowerPlans(plans); FillFanProfiles(fans); mini.Checked = _mini != null;
            install.Available = installLine.Available = Updater.Waiting != null;
            if (Updater.Waiting is { } w) install.Text = $"Install version {w.Version}";
        });
        menu.Items.Add("Open Sysoptimizer", null, (_, _) => ShowFromTray());
        menu.Items.Add("Processes", null, (_, _) => { ShowFromTray(); Tabs.SelectedItem = Tabs.Items.OfType<System.Windows.Controls.TabItem>().First(t => (string)t.Header == "Processes"); });
        menu.Items.Add("What's new", null, (_, _) => WhatsNewWindow.Open());
        menu.Items.Add(mini);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(plans);
        menu.Items.Add(fans);
        menu.Items.Add("Free standby memory", null, (_, _) => _ = FreeStandby());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(install);
        menu.Items.Add(installLine);
        menu.Items.Add("Exit (stops recording)", null, (_, _) => ExitApp());
        _appIcon = new System.Drawing.Icon(stream, System.Windows.Forms.SystemInformation.SmallIconSize);
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "Sysoptimizer — recording",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    // Read each time the menu opens: a plan or profile may have been added, or changed elsewhere (Windows' settings, the Fans page).
    private static void FillPowerPlans(System.Windows.Forms.ToolStripMenuItem parent)
    {
        parent.DropDownItems.Clear();
        var active = ActivePowerPlan();
        foreach (var (guid, text) in PowerPlans())
        {
            var item = new System.Windows.Forms.ToolStripMenuItem(text) { Checked = guid == active };
            item.Click += (_, _) => SetPowerPlan(guid, text);
            parent.DropDownItems.Add(item);
        }
    }

    private static List<(Guid Guid, string Name)> PowerPlans()
    {
        var plans = new List<(Guid, string)>();
        var name = new byte[1024];
        for (uint i = 0; ; i++)
        {
            var guid = Guid.Empty;
            uint size = 16;
            if (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 16 /* ACCESS_SCHEME */, i, ref guid, ref size) != 0) break;
            uint length = (uint)name.Length;
            plans.Add((guid, PowerReadFriendlyName(IntPtr.Zero, ref guid, IntPtr.Zero, IntPtr.Zero, name, ref length) == 0
                ? System.Text.Encoding.Unicode.GetString(name, 0, (int)length).TrimEnd('\0')
                : guid.ToString()));
        }
        return plans;
    }

    private static Guid ActivePowerPlan()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var pointer) != 0) return Guid.Empty;
        var active = Marshal.PtrToStructure<Guid>(pointer);
        LocalFree(pointer);
        return active;
    }

    private static bool SetPowerPlan(Guid plan, string name)
    {
        uint error = PowerSetActiveScheme(IntPtr.Zero, ref plan);
        if (error != 0) AppLog.Write($"Couldn't switch to the power plan {name}: error {error}");
        return error == 0;
    }

    private static Guid _processorSubgroup = new("54533251-82be-4824-96c1-47b60b740d00"), _processorMaxState = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

    /// <summary>The active plan's "Maximum processor state", in %: a plan may hold the CPU back on purpose.</summary>
    private static uint PlanMaxProcessorState(bool onBattery)
    {
        var plan = ActivePowerPlan();
        uint value = 100;
        uint error = onBattery ? PowerReadDCValueIndex(IntPtr.Zero, ref plan, ref _processorSubgroup, ref _processorMaxState, out value)
                               : PowerReadACValueIndex(IntPtr.Zero, ref plan, ref _processorSubgroup, ref _processorMaxState, out value);
        return error == 0 ? value : 100;
    }

    private void FillFanProfiles(System.Windows.Forms.ToolStripMenuItem parent)
    {
        parent.DropDownItems.Clear();
        if (!_fanSettings.Enabled)
            parent.DropDownItems.Add(new System.Windows.Forms.ToolStripMenuItem("Fan control is off — turn it on under Fan Controls") { Enabled = false });
        foreach (var profile in _fanSettings.Profiles)
        {
            string name = profile.Name;
            var item = new System.Windows.Forms.ToolStripMenuItem(name) { Checked = name == _fanSettings.Active };
            item.Click += (_, _) => FanProfileCombo.SelectedItem = name; // the page's own list switches it, saves and tells the fan thread
            parent.DropDownItems.Add(item);
        }
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr rootPowerKey, out IntPtr activeScheme);
    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr rootPowerKey, ref Guid scheme);
    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(IntPtr rootPowerKey, IntPtr schemeGuid, IntPtr subGroup, uint accessFlags, uint index, ref Guid buffer, ref uint bufferSize);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid scheme, IntPtr subGroup, IntPtr setting, byte[] buffer, ref uint bufferSize);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid scheme, ref Guid subGroup, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid scheme, ref Guid subGroup, ref Guid setting, out uint value);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>The tray icon's tooltip names each wireless device and its battery (Windows cuts a tooltip at 127 characters).</summary>
    private void ShowTrayBatteries(List<PeripheralBattery> devices)
    {
        _trayBatteries = devices.Select(d => $"{d.Name}: {d.Shown}").ToArray();
        ShowTrayText();
    }

    private void ShowTrayText()
    {
        if (_tray == null) return;
        var lines = new List<string> { "Sysoptimizer — recording" };
        if (_trayTemp != null) lines.Add(_trayTemp);
        string text = string.Join("\n", lines.Concat(_trayBatteries));
        if (text.Length > 127) text = text[..127];
        if (_tray.Text != text) _tray.Text = text;
    }

    /// <summary>Empties Windows' standby list (the file cache): the memory it held is free at once, and files are read from disk again.</summary>
    private async Task FreeStandby()
    {
        double before = _localSnap?.MemStandbyGB ?? double.NaN;
        string? error = await Task.Run(MemoryService.PurgeStandby);
        if (error != null) { Log($"Couldn't free the standby memory — {error}"); Notice.Post("Standby memory not freed", error, warning: true, "Open Sysoptimizer", ShowFromTray); return; }
        await Task.Delay(1500); // a fresh reading
        double after = _localSnap?.MemStandbyGB ?? double.NaN;
        string text = double.IsNaN(before) || double.IsNaN(after) ? "The standby list is empty." : $"{Math.Max(0, before - after):0.0} GB of standby memory freed.";
        Log(text);
        Notice.Post("Memory freed", text, warning: false, "Open Sysoptimizer", ShowFromTray);
    }

    public void ShowFromTray()
    {
        bool wasHidden = !IsVisible;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (wasHidden) { _ = CheckForUpdate(manual: false); WhatsNewWindow.OpenOnceAfterUpdate(); }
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
