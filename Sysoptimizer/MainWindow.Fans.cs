using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Sysoptimizer.Models;
using Sysoptimizer.Services;

namespace Sysoptimizer;

/// <summary>The Fan Controls page: fans, curves and profiles, over FanService.</summary>
public partial class MainWindow
{
    private FanSettings _fanSettings = FanSettings.Load();
    private FanService? _fanService;
    private readonly ObservableCollection<FanControlRow> _fanRows = new();
    private readonly ObservableCollection<FanCurveRow> _curveRows = new();
    private readonly ObservableCollection<FanSensorChoice> _fanSensors = new();
    private readonly ObservableCollection<FanControlRow> _fanChoices = new(); // for "sync" curves, hidden ones too
    private bool _fanLoading;

    private void InitFans()
    {
        FanControlsList.ItemsSource = _fanRows;
        System.Windows.Data.CollectionViewSource.GetDefaultView(_fanRows).Filter = r => FanShowHiddenBox.IsChecked == true || !((FanControlRow)r).Hidden;
        FanCurvesList.ItemsSource = _curveRows;
        ShowFanProfile();
        InitTrayTemp();
        ShowFanBoot();
        // The fan thread opens the hardware a second time beside the sensors' (LibreHardwareMonitor locks the chip
        // between them): only when the control is on, or the page is looked at.
        if (_fanSettings.Enabled) StartFans();
        FanControlsList.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) StartFans(); };
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => RefreshFans();
        timer.Start();
        // Closing the window only hides it; this runs on Exit and on an update's shutdown. The fans go back to the board.
        Closed += (_, _) => { timer.Stop(); _fanService?.Dispose(); };
        System.Windows.Application.Current.Exit += (_, _) => _fanService?.Dispose();
    }

    private void StartFans() => _fanService ??= new FanService(_fanSettings);

    private async void ShowFanBoot() => FanBootBox.IsChecked = await Task.Run(BackgroundMode.FansRegistered);

    private string CalibrationSummary(string id)
    {
        if (!_fanSettings.Calibrations.TryGetValue(id, out var points) || points.Count == 0) return "";
        double top = points.Max(p => p[1]);
        return FanMath.SpinsFrom(points) is { } from
            ? $"Turns from {from:0}% · {points.First(p => p[0] == from)[1]:N0} to {top:N0} RPM"
            : "Never turned when calibrated: no speed reading, or not a fan";
    }

    /// <summary>
    /// Runs one fan through 0, 10 … 100%, 4 seconds each, and keeps its speed at each (FanControl's calibration):
    /// where it starts turning, so "Never under" can be set just above it.
    /// </summary>
    private async void FanCalibrate_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FanControlRow row) return;
        if (_fanService == null) { Ask("Tick Sysoptimizer controls the fans first.", no: null); return; }
        if (!Ask($"Run {row.Name} from 0% to 100% in steps? It takes about 45 seconds and it may get loud; it stops for a few seconds at the start. Its own setting comes back afterwards.", "Calibrate")) return;
        var points = new List<double[]>();
        try
        {
            for (int percent = 0; percent <= 100; percent += 10)
            {
                row.CalibrationText = $"Calibrating: {percent}%…";
                _fanService.Override(row.Id, percent);
                await Task.Delay(percent == 0 ? 6000 : 4000); // from wherever it was down to a stop takes longer
                double rpm = _fanService.Latest?.Controls.FirstOrDefault(c => c.Id == row.Id)?.Rpm ?? double.NaN;
                points.Add(new[] { (double)percent, double.IsNaN(rpm) ? 0 : rpm });
            }
        }
        finally { _fanService.Override(row.Id, null); }
        _fanSettings.Calibrations[row.Id] = points;
        FansChanged();
        row.CalibrationText = CalibrationSummary(row.Id);
        if (FanMath.SpinsFrom(points) is { } from && from > row.MinPercent
            && Ask($"{row.Name} starts turning at {from:0}%. Set its \"Never under\" to {from:0}%, so it never stalls below that?", "Set it", "Leave it"))
            row.MinPercent = from;
    }

    /// <summary>Saves after an edit and hands the settings to the fan thread.</summary>
    private void FansChanged()
    {
        if (_fanLoading) return;
        _fanSettings.Save();
        _fanService?.Use(_fanSettings);
        ShowFanStatus();
    }

    private void ShowFanProfile()
    {
        _fanLoading = true;
        FanEnabledBox.IsChecked = _fanSettings.Enabled;
        FanProfileCombo.ItemsSource = _fanSettings.Profiles.Select(p => p.Name).ToList();
        FanProfileCombo.SelectedItem = _fanSettings.Profile.Name;
        // The fans first, then their lists: a list losing its item under a live card would clear the card's choice.
        _fanRows.Clear();
        // Emptied before the curves are rebuilt: a "sync" list losing its fan under a live curve would clear its choice.
        _fanChoices.Clear(); // the next reading lists the fans again, with this profile's settings
        _curveRows.Clear();
        foreach (var curve in _fanSettings.Profile.Curves) _curveRows.Add(CurveRow(curve));
        foreach (var row in _curveRows) row.RefreshMixChoices(_curveRows);
        _fanLoading = false;
        ShowFanStatus();
        ShowAppRules(); // the profiles' names, in the rules and their list
    }

    private FanCurveRow CurveRow(FanCurve curve) => new() { Curve = curve, Sensors = _fanSensors, Fans = _fanChoices, Changed = CurveChanged };

    private void CurveChanged()
    {
        foreach (var row in _curveRows) row.RefreshMixChoices(_curveRows); // a renamed curve, in the mixes' lists
        FansChanged();
    }

    private void RefreshFans()
    {
        ShowTrayTemp();
        bool shown = FanControlsList.IsVisible;
        if (shown || _fanSettings.Enabled) FanControlWarning.Visibility = Process.GetProcessesByName("FanControl").Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!shown || _fanService?.Latest is not { } reading) return;

        if (reading.Error != null && reading.Controls.Count == 0)
        {
            FanEmptyText.Text = $"Couldn't read the fans — {reading.Error}";
            FanEmptyText.Visibility = Visibility.Visible;
            return;
        }
        // Temperatures, for the curves' lists: added as they appear, never removed (a list shouldn't jump under the mouse).
        foreach (var t in reading.Temperatures.Where(t => _fanSensors.All(s => s.Id != t.Id)))
            _fanSensors.Add(new FanSensorChoice(t.Id, $"{t.Group} · {t.Name}"));

        var profile = _fanSettings.Profile;
        foreach (var state in reading.Controls)
        {
            var row = _fanRows.FirstOrDefault(r => r.Id == state.Id);
            if (row == null)
            {
                if (!profile.Controls.TryGetValue(state.Id, out var assignment)) profile.Controls[state.Id] = assignment = new FanAssignment();
                _fanRows.Add(row = new FanControlRow { Id = state.Id, Group = state.Group, DefaultName = state.Name, Assignment = assignment, Curves = _curveRows, Changed = FansChanged });
                row.CalibrationText = CalibrationSummary(state.Id);
            }
            row.Show(state);
            if (!_fanChoices.Contains(row)) _fanChoices.Add(row);
        }
        FanEmptyText.Text = "No fan this PC lets software control. Fans on the motherboard need the PawnIO driver (Settings shows whether it's installed); some boards and laptops keep their fans to themselves.";
        FanEmptyText.Visibility = _fanRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowHiddenCount();

        var temps = reading.Temperatures.ToDictionary(t => t.Id, t => t.Value);
        foreach (var row in _curveRows)
            row.Show(row.Kind is "graph" or "linear" or "trigger" or "target" && row.Sensor != null && temps.TryGetValue(row.Sensor, out var t) ? t : double.NaN,
                     reading.Curves.TryGetValue(row.Id, out var output) ? output : double.NaN);
    }

    private void ShowFanStatus()
    {
        int driven = _fanSettings.Profile.Controls.Values.Count(a => a.Mode != "bios");
        FanStatusText.Text = !_fanSettings.Enabled
            ? "Off: the motherboard and the graphics card run their fans themselves."
            : driven == 0 ? "On, but every fan below is still on its motherboard's own control: pick a fixed speed or a curve for it."
            : $"On: {driven} fan{(driven == 1 ? "" : "s")} follow{(driven == 1 ? "s" : "")} profile \"{_fanSettings.Profile.Name}\". They go back to the motherboard when Sysoptimizer closes.";
    }

    private async void FanBoot_Click(object sender, RoutedEventArgs e)
    {
        bool on = FanBootBox.IsChecked == true;
        string? error = await Task.Run(() => { if (!on) { BackgroundMode.RemoveFans(); return null; } return BackgroundMode.RegisterFans(FanSettings.File); });
        if (error != null) { FanBootBox.IsChecked = false; Log($"Couldn't set the fans to start with Windows — {error}"); }
        else Log(on ? "The fans now follow their curves from Windows' start." : "The fans are the motherboard's again until you sign in.");
    }

    private void FanEnabled_Click(object sender, RoutedEventArgs e)
    {
        _fanSettings.Enabled = FanEnabledBox.IsChecked == true;
        StartFans();
        FansChanged();
        ShowFanStatus();
    }

    private void FanProfile_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_fanLoading || FanProfileCombo.SelectedItem is not string name || name == _fanSettings.Active) return;
        _fanSettings.Active = name;
        ShowFanProfile();
        FansChanged();
    }

    /// <param name="extra">Shown under the name with its label (the new profile's starting point), read by the caller after.</param>
    private string? AskName(string title, string current, (string Label, ComboBox Box)? extra = null)
    {
        var box = new TextBox { Text = current, Margin = new Thickness(0, 8, 0, 0) };
        var panel = new StackPanel { Children = { box } };
        if (extra is { } e)
        {
            panel.Children.Add(new TextBlock { Text = e.Label, Margin = new Thickness(0, 14, 0, 0) });
            e.Box.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(e.Box);
        }
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);
        if (!Ask(title, "OK", title: title, extra: panel)) return null;
        string name = box.Text.Trim();
        if (name.Length == 0) return null;
        if (_fanSettings.Profiles.Any(p => p.Name == name)) { Ask($"There's already a profile called \"{name}\".", no: null); return null; }
        return name;
    }

    private void FanProfileNew_Click(object sender, RoutedEventArgs e)
    {
        const string Empty = "Nothing: start with no curves";
        var from = new ComboBox { ItemsSource = _fanSettings.Profiles.Select(p => p.Name).Append(Empty).ToList(), SelectedItem = _fanSettings.Profile.Name, MinWidth = 260 };
        System.Windows.Automation.AutomationProperties.SetName(from, "Copy the curves and fan settings from");
        if (AskName("Name of the new profile", _fanSettings.Profile.Name + " copy", ("Copy the curves and fan settings from", from)) is not { } name) return;
        var source = _fanSettings.Profiles.FirstOrDefault(p => p.Name == from.SelectedItem as string) ?? _fanSettings.Profile;
        var copy = new FanSettings { Profiles = { source } }.Clone().Profiles[^1]; // [^1]: the list starts with an empty "Default" of its own
        copy.Name = name;
        if (from.SelectedItem as string == Empty)
        {
            // The fans keep their names and whether they're hidden; what they follow starts over.
            copy.Curves.Clear();
            foreach (var a in copy.Controls.Values) (a.Mode, a.Curve) = ("bios", null);
        }
        _fanSettings.Profiles.Add(copy);
        _fanSettings.Active = name;
        ShowFanProfile();
        FansChanged();
    }

    private void FanProfileRename_Click(object sender, RoutedEventArgs e)
    {
        if (AskName("Rename the profile", _fanSettings.Profile.Name) is not { } name) return;
        foreach (var rule in _fanSettings.AppRules.Where(r => r.FanProfile == _fanSettings.Profile.Name)) rule.FanProfile = name;
        if (_ruleBeforeProfile == _fanSettings.Profile.Name) _ruleBeforeProfile = name;
        _fanSettings.Profile.Name = name;
        _fanSettings.Active = name;
        ShowFanProfile();
        FansChanged();
    }

    private void FanProfileDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_fanSettings.Profiles.Count == 1) { Ask("The last profile stays: make another one first.", no: null); return; }
        if (!Ask($"Delete the profile \"{_fanSettings.Profile.Name}\"?", "Delete")) return;
        _fanSettings.Profiles.Remove(_fanSettings.Profile);
        _fanSettings.Active = _fanSettings.Profiles[0].Name;
        ShowFanProfile();
        FansChanged();
    }

    private void FanCurveAdd_Click(object sender, RoutedEventArgs e)
    {
        // The CPU's temperature is the usual start; whatever comes first otherwise.
        var sensor = _fanSensors.FirstOrDefault(s => s.Label.Contains("Tctl") || s.Label.Contains("CPU Package")) ?? _fanSensors.FirstOrDefault();
        var curve = new FanCurve { Name = $"Curve {_fanSettings.Profile.Curves.Count + 1}", Sensor = sensor?.Id };
        _fanSettings.Profile.Curves.Add(curve);
        _curveRows.Add(CurveRow(curve));
        CurveChanged();
    }

    private void FanCurveDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FanCurveRow row) return;
        int users = _fanSettings.Profile.Controls.Values.Count(a => a.Mode == "curve" && a.Curve == row.Id);
        if (!Ask($"Delete \"{row.Name}\"?" + (users > 0 ? $" {users} fan{(users == 1 ? " follows" : "s follow")} it: {(users == 1 ? "it goes" : "they go")} back to the motherboard's own control." : ""), "Delete")) return;
        foreach (var a in _fanSettings.Profile.Controls.Values.Where(a => a.Mode == "curve" && a.Curve == row.Id)) { a.Mode = "bios"; a.Curve = null; }
        foreach (var c in _fanSettings.Profile.Curves) c.MixOf.Remove(row.Id);
        _fanSettings.Profile.Curves.Remove(row.Curve);
        ShowFanProfile();
        FansChanged();
    }

    private void ShowHiddenCount()
    {
        int hidden = _fanRows.Count(r => r.Hidden);
        FanShowHiddenBox.Content = $"Show hidden ({hidden})";
        FanShowHiddenBox.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (hidden == 0) FanShowHiddenBox.IsChecked = false;
    }

    private void FanHide_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FanControlRow row) return;
        row.Hidden = !row.Hidden;
        ShowHiddenCount();
        System.Windows.Data.CollectionViewSource.GetDefaultView(_fanRows).Refresh();
    }

    private void FanShowHidden_Click(object sender, RoutedEventArgs e) => System.Windows.Data.CollectionViewSource.GetDefaultView(_fanRows).Refresh();

    private void FanRename_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Parent is not DockPanel header) return;
        var box = header.Children.OfType<TextBox>().First();
        box.Focus();
        box.SelectAll();
    }

    /// <summary>Enter keeps the new name, Esc puts the old one back; both leave the field.</summary>
    private void FanName_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not TextBox box || e.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Escape)) return;
        var binding = box.GetBindingExpression(TextBox.TextProperty);
        if (e.Key == System.Windows.Input.Key.Enter) binding?.UpdateSource(); else binding?.UpdateTarget();
        System.Windows.Input.Keyboard.ClearFocus();
        e.Handled = true;
    }

    // --- A temperature in the tray: the tray icon becomes its number, drawn in the chosen color ---

    private static readonly string[] TraySwatches = { "#FFFFFF", "#000000", "#FF453A", "#FF9F0A", "#FFD60A", "#30D158", "#0A84FF", "#BF5AF2" };
    private nint _tempIcon;
    private string? _tempShown;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    // Usages read from the second's snapshot, ahead of the temperatures the fan thread finds.
    private static readonly FanSensorChoice[] TrayUsages =
        { new("usage:cpu", "CPU usage, %"), new("usage:gpu", "GPU usage, %"), new("usage:mem", "Memory in use, %") };

    private static bool IsUsage(string? id) => id?.StartsWith("usage:") == true;

    private void InitTrayTemp()
    {
        TraySensorCombo.ItemsSource = new System.Windows.Data.CompositeCollection
        {
            new System.Windows.Data.CollectionContainer { Collection = TrayUsages },
            new System.Windows.Data.CollectionContainer { Collection = _fanSensors },
        };
        TraySensorCombo.SelectedValue = _fanSettings.TraySensor;
        TrayTempBox.IsChecked = _fanSettings.TraySensor != null;
        foreach (var hex in TraySwatches)
        {
            var swatch = new Button
            {
                Width = 20, Height = 20, Padding = new Thickness(0), Margin = new Thickness(0, 0, 6, 0), Tag = hex, ToolTip = hex,
                Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFrom(hex)!,
                BorderBrush = (System.Windows.Media.Brush)FindResource("Border"), BorderThickness = new Thickness(1),
            };
            System.Windows.Automation.AutomationProperties.SetName(swatch, $"Text color {hex}");
            swatch.Click += (_, _) => SetTrayColor(hex);
            TrayColors.Children.Add(swatch);
        }
        var custom = new Button { Content = "Custom…", Padding = new Thickness(8, 2, 8, 2), ToolTip = "Any color" };
        custom.Click += (_, _) =>
        {
            using var dialog = new System.Windows.Forms.ColorDialog { FullOpen = true };
            if (_fanSettings.TrayColor != null) dialog.Color = System.Drawing.ColorTranslator.FromHtml(_fanSettings.TrayColor);
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) SetTrayColor($"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}");
        };
        TrayColors.Children.Add(custom);
        if (_fanSettings.TraySensor != null && !IsUsage(_fanSettings.TraySensor)) StartFans();
    }

    private void SetTrayColor(string hex)
    {
        _fanSettings.TrayColor = hex;
        _tempShown = null; // draw it again
        FansChanged();
        ShowTrayTemp();
    }

    private void TrayTemp_Click(object sender, RoutedEventArgs e)
    {
        if (TrayTempBox.IsChecked == true)
        {
            // The CPU's, unless one is picked already.
            TraySensorCombo.SelectedValue ??= (_fanSensors.FirstOrDefault(s => s.Label.Contains("Tctl") || s.Label.Contains("CPU Package")) ?? _fanSensors.FirstOrDefault())?.Id;
            _fanSettings.TraySensor = TraySensorCombo.SelectedValue as string;
            if (!IsUsage(_fanSettings.TraySensor)) StartFans();
        }
        else _fanSettings.TraySensor = null;
        FansChanged();
        ShowTrayTemp();
    }

    private void TraySensor_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (TrayTempBox.IsChecked != true || TraySensorCombo.SelectedValue is not string id || id == _fanSettings.TraySensor) return;
        _fanSettings.TraySensor = id;
        _tempShown = null;
        if (!IsUsage(id)) StartFans();
        FansChanged();
    }

    private void ShowTrayTemp()
    {
        if (_tray == null) return;
        if (_fanSettings.TraySensor is not { } id)
        {
            if (_tempShown == null) return;
            _tray.Icon = _appIcon;
            _tempShown = null;
            _trayTemp = null;
            ShowTrayText();
            if (_tempIcon != 0) DestroyIcon(_tempIcon);
            _tempIcon = 0;
            return;
        }
        (double Value, string Line)? reading = id switch
        {
            "usage:cpu" when _localSnap is { } s => (s.CpuPercent, $"CPU: {s.CpuPercent:0}%"),
            "usage:gpu" when _localSnap is { GpuAvailable: true } s => (s.GpuPercent, $"GPU: {s.GpuPercent:0}%"),
            "usage:mem" when _localSnap is { } s => (s.MemPercent, $"Memory: {s.MemPercent:0}% in use"),
            _ => _fanService?.Latest?.Temperatures.FirstOrDefault(t => t.Id == id) is { } sensor ? (sensor.Value, $"{sensor.Group} · {sensor.Name}: {sensor.Value:0} °C") : null,
        };
        if (reading is not { } shown) return;
        string text = $"{shown.Value:0}";
        if (text == _tempShown) return;
        _tempShown = text;

        var color = _fanSettings.TrayColor != null ? System.Drawing.ColorTranslator.FromHtml(_fanSettings.TrayColor)
            : Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1
                ? System.Drawing.Color.Black : System.Drawing.Color.White;
        int size = System.Windows.Forms.SystemInformation.SmallIconSize.Width;
        using var bitmap = new System.Drawing.Bitmap(size, size);
        using (var g = System.Drawing.Graphics.FromImage(bitmap))
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; // no ClearType on a see-through icon
            // As big as fits: two digits fill the square, three get smaller.
            float em = size * 1.05f;
            System.Drawing.Font font;
            while (true)
            {
                font = new System.Drawing.Font("Segoe UI", em, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
                var measured = g.MeasureString(text, font, int.MaxValue, System.Drawing.StringFormat.GenericTypographic);
                if (measured.Width <= size + 1 || em < 6) break;
                font.Dispose();
                em -= 0.5f;
            }
            using (font)
            using (var brush = new System.Drawing.SolidBrush(color))
                g.DrawString(text, font, brush, new System.Drawing.RectangleF(-2, 0, size + 4, size),
                    new System.Drawing.StringFormat(System.Drawing.StringFormat.GenericTypographic) { Alignment = System.Drawing.StringAlignment.Center, LineAlignment = System.Drawing.StringAlignment.Center });
        }
        nint handle = bitmap.GetHicon();
        _tray.Icon = System.Drawing.Icon.FromHandle(handle);
        _trayTemp = shown.Line;
        ShowTrayText();
        if (_tempIcon != 0) DestroyIcon(_tempIcon);
        _tempIcon = handle;
    }

    // --- While an app runs: its fan profile and power plan ---

    private const string Leave = "Leave as it is";
    private string? _ruleApp;          // the app whose rule is on now
    private string? _ruleBeforeProfile; // what to put back when it closes
    private Guid? _ruleBeforePlan;

    private void ShowAppRules()
    {
        var plans = PowerPlans();
        AppRulesList.ItemsSource = _fanSettings.AppRules.Select(r => new OptionItem
        {
            Name = r.App + ".exe", Tag = r,
            Description = string.Join(" · ", new[]
            {
                r.FanProfile != null ? $"fan profile {r.FanProfile}" + (_fanSettings.Profiles.Any(p => p.Name == r.FanProfile) ? "" : " (not on this PC)") : null,
                r.PowerPlan is { } g ? $"power plan {plans.FirstOrDefault(p => p.Guid == g).Name ?? r.PowerPlanName + " (not on this PC)"}" : null,
            }.Where(x => x != null)),
        }).ToList();
        AppRuleFanCombo.ItemsSource = new[] { Leave }.Concat(_fanSettings.Profiles.Select(p => p.Name)).ToList();
        AppRuleFanCombo.SelectedIndex = 0;
        AppRulePlanCombo.ItemsSource = new[] { new FanSensorChoice("", Leave) }.Concat(plans.Select(p => new FanSensorChoice(p.Guid.ToString(), p.Name))).ToList();
        AppRulePlanCombo.SelectedIndex = 0;
    }

    private void AppRuleApp_DropDownOpened(object? sender, EventArgs e) =>
        AppRuleAppCombo.ItemsSource = _lastProcesses.Where(p => !IsWindowsOwn(p)).Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();

    private void AppRuleAdd_Click(object sender, RoutedEventArgs e)
    {
        string app = AppRuleAppCombo.Text.Trim();
        if (app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) app = app[..^4];
        string? profile = AppRuleFanCombo.SelectedItem as string is { } p && p != Leave ? p : null;
        var plan = AppRulePlanCombo.SelectedItem as FanSensorChoice;
        Guid? planGuid = Guid.TryParse(plan?.Id, out var g) ? g : null;
        if (app.Length == 0 || app.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) { AppRuleStatus.Text = "Pick an app, or type its exe's name."; return; }
        if (profile == null && planGuid == null) { AppRuleStatus.Text = "Pick a fan profile, a power plan, or both."; return; }
        _fanSettings.AppRules.RemoveAll(r => string.Equals(r.App, app, StringComparison.OrdinalIgnoreCase));
        _fanSettings.AppRules.Add(new AppRule { App = app, FanProfile = profile, PowerPlan = planGuid, PowerPlanName = planGuid != null ? plan!.Label : null });
        AppRuleStatus.Text = profile != null && !_fanSettings.Enabled ? "Added. The fan profile takes effect once Sysoptimizer controls the fans." : "Added.";
        AppRuleAppCombo.Text = "";
        FansChanged();
        ShowAppRules();
    }

    private void AppRuleRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AppRule rule }) return;
        _fanSettings.AppRules.Remove(rule);
        FansChanged();
        ShowAppRules();
    }

    /// <summary>On each app sample: the first rule whose app runs is on; none running puts back what was on before.</summary>
    private void ApplyAppRules(List<ProcessUsage> processes)
    {
        var rule = _fanSettings.AppRules.FirstOrDefault(r => processes.Any(p => string.Equals(p.Name, r.App, StringComparison.OrdinalIgnoreCase)));
        if (string.Equals(rule?.App, _ruleApp, StringComparison.OrdinalIgnoreCase)) return;
        if (_ruleApp != null)
        {
            if (_ruleBeforeProfile != null) FanProfileCombo.SelectedItem = _ruleBeforeProfile;
            if (_ruleBeforePlan is { } before) SetPowerPlan(before, before.ToString());
            Log($"{_ruleApp} closed: the fan profile and power plan from before are back.");
            (_ruleApp, _ruleBeforeProfile, _ruleBeforePlan) = (null, null, null);
        }
        if (rule == null) return;
        _ruleApp = rule.App;
        if (rule.FanProfile != null && _fanSettings.Profiles.Any(p => p.Name == rule.FanProfile))
        {
            _ruleBeforeProfile = _fanSettings.Active;
            FanProfileCombo.SelectedItem = rule.FanProfile; // the page's own list switches it, saves and tells the fan thread
        }
        if (rule.PowerPlan is { } plan)
        {
            var active = ActivePowerPlan();
            if (SetPowerPlan(plan, rule.PowerPlanName ?? plan.ToString())) _ruleBeforePlan = active;
        }
        Log($"{rule.App} started: " + string.Join(", ", new[]
        {
            _ruleBeforeProfile != null ? $"fan profile {rule.FanProfile}" : null,
            _ruleBeforePlan != null ? $"power plan {rule.PowerPlanName}" : null,
        }.Where(x => x != null).DefaultIfEmpty("nothing to switch (its profile or plan isn't on this PC)")) + ".");
    }

    // --- Export and import: everything on this page, in one file ---

    private void FanExport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "Sysoptimizer fans.json", Filter = "Sysoptimizer fan settings|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            System.IO.File.WriteAllText(dialog.FileName, System.Text.Json.JsonSerializer.Serialize(_fanSettings, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Log($"Fan settings exported: {dialog.FileName}");
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { Log($"Couldn't export the fan settings — {ex.Message}"); }
    }

    private void FanImport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Sysoptimizer fan settings|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        FanSettings? imported;
        try { imported = System.Text.Json.JsonSerializer.Deserialize<FanSettings>(System.IO.File.ReadAllText(dialog.FileName)); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { Ask($"Couldn't read it — {ex.Message}", no: null); return; }
        if (imported is not { Profiles.Count: > 0 } || imported.Profiles.Any(p => p == null || string.IsNullOrWhiteSpace(p.Name)))
        { Ask("That file isn't Sysoptimizer's fan settings.", no: null); return; }
        if (!Ask($"Replace every profile, curve, fan name and app rule here with the {imported.Profiles.Count} profile{(imported.Profiles.Count == 1 ? "" : "s")} and {imported.AppRules.Count} app rule{(imported.AppRules.Count == 1 ? "" : "s")} in that file?", "Replace")) return;
        imported.Enabled = _fanSettings.Enabled; // turning the control on stays a choice made here
        imported.AppRules.RemoveAll(r => r == null || string.IsNullOrWhiteSpace(r.App));
        _fanSettings = imported;
        (_ruleApp, _ruleBeforeProfile, _ruleBeforePlan) = (null, null, null);
        ShowFanProfile();
        FansChanged();
        _fanLoading = true;
        TraySensorCombo.SelectedValue = _fanSettings.TraySensor;
        TrayTempBox.IsChecked = _fanSettings.TraySensor != null;
        _fanLoading = false;
        _tempShown = null;
        if (_fanSettings.TraySensor != null && !IsUsage(_fanSettings.TraySensor)) StartFans();
        ShowTrayTemp();
        Log($"Fan settings imported from {dialog.FileName}.");
    }

    private void FanCloseOther_Click(object sender, RoutedEventArgs e)
    {
        foreach (var p in Process.GetProcessesByName("FanControl"))
            using (p)
                try { p.Kill(); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Log($"Couldn't close FanControl — {ex.Message}"); }
        RefreshFans();
    }
}
