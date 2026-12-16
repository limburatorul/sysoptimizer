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
        // The fan thread opens the hardware a second time beside the sensors' (LibreHardwareMonitor locks the chip
        // between them): only when the control is on, or the page is looked at.
        if (_fanSettings.Enabled) StartFans();
        FanControlsList.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) StartFans(); };
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => RefreshFans();
        timer.Start();
        // Closing the window only hides it; this runs on Exit and on an update's shutdown. The fans go back to the board.
        Closed += (_, _) => { timer.Stop(); _fanService?.Dispose(); _tempTray?.Dispose(); };
        System.Windows.Application.Current.Exit += (_, _) => _fanService?.Dispose();
    }

    private void StartFans() => _fanService ??= new FanService(_fanSettings);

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

    private string? AskName(string title, string current)
    {
        var box = new TextBox { Text = current, Margin = new Thickness(0, 8, 0, 14), MinWidth = 260 };
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 80 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0) };
        var dialog = new Window
        {
            Title = title, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Background = (System.Windows.Media.Brush)FindResource("Surface"),
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Children = { new TextBlock { Text = title }, box, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } } },
            },
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        if (dialog.ShowDialog() != true) return null;
        string name = box.Text.Trim();
        if (name.Length == 0) return null;
        if (_fanSettings.Profiles.Any(p => p.Name == name)) { MessageBox.Show(this, $"There's already a profile called \"{name}\".", "Sysoptimizer"); return null; }
        return name;
    }

    private void FanProfileNew_Click(object sender, RoutedEventArgs e)
    {
        if (AskName("Name of the new profile", _fanSettings.Profile.Name + " copy") is not { } name) return;
        var copy = new FanSettings { Profiles = { _fanSettings.Profile } }.Clone().Profiles[0];
        copy.Name = name;
        _fanSettings.Profiles.Add(copy);
        _fanSettings.Active = name;
        ShowFanProfile();
        FansChanged();
    }

    private void FanProfileRename_Click(object sender, RoutedEventArgs e)
    {
        if (AskName("Rename the profile", _fanSettings.Profile.Name) is not { } name) return;
        _fanSettings.Profile.Name = name;
        _fanSettings.Active = name;
        ShowFanProfile();
        FansChanged();
    }

    private void FanProfileDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_fanSettings.Profiles.Count == 1) { MessageBox.Show(this, "The last profile stays: make another one first.", "Sysoptimizer"); return; }
        if (MessageBox.Show(this, $"Delete the profile \"{_fanSettings.Profile.Name}\"?", "Sysoptimizer", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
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
        if (MessageBox.Show(this, $"Delete \"{row.Name}\"?" + (users > 0 ? $" {users} fan{(users == 1 ? " follows" : "s follow")} it: {(users == 1 ? "it goes" : "they go")} back to the motherboard's own control." : ""),
                "Sysoptimizer", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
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

    // --- A temperature in the tray: a second icon, its number drawn in the chosen color ---

    private static readonly string[] TraySwatches = { "#FFFFFF", "#000000", "#FF453A", "#FF9F0A", "#FFD60A", "#30D158", "#0A84FF", "#BF5AF2" };
    private System.Windows.Forms.NotifyIcon? _tempTray;
    private nint _tempIcon;
    private string? _tempShown;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    private void InitTrayTemp()
    {
        TraySensorCombo.ItemsSource = _fanSensors;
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
        if (_fanSettings.TraySensor != null) StartFans();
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
            StartFans();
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
        FansChanged();
    }

    private void ShowTrayTemp()
    {
        if (_fanSettings.TraySensor is not { } id)
        {
            _tempTray?.Dispose();
            _tempTray = null;
            _tempShown = null;
            return;
        }
        if (_fanService?.Latest?.Temperatures.FirstOrDefault(t => t.Id == id) is not { } sensor) return;
        string text = $"{sensor.Value:0}";
        if (text == _tempShown && _tempTray != null) return;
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
        if (_tempTray == null)
        {
            _tempTray = new System.Windows.Forms.NotifyIcon { Visible = true };
            _tempTray.DoubleClick += (_, _) => ShowFromTray();
        }
        _tempTray.Icon = System.Drawing.Icon.FromHandle(handle);
        string tip = $"{sensor.Group} · {sensor.Name}: {sensor.Value:0} °C";
        _tempTray.Text = tip.Length > 127 ? tip[..127] : tip;
        if (_tempIcon != 0) DestroyIcon(_tempIcon);
        _tempIcon = handle;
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
