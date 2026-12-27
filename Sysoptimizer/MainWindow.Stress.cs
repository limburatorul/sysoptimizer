using System.Windows;
using System.Windows.Controls;
using Sysoptimizer.Models;
using Sysoptimizer.Services;

namespace Sysoptimizer;

/// <summary>The Stress test page: CPU, FPU, cache and graphics card loaded on demand, watched second by second.</summary>
public partial class MainWindow
{
    private StressTest? _stress;
    private DateTime _stressStart;
    private int _stressThrottled, _stressHeld; // seconds slowed by heat; seconds under its base speed for another (or an unknown) reason
    private double _stressTopGHz, _stressHotGHz; // the best speed while cool; the sum of the speeds while slowed by heat
    private double _stressCpuMax = double.NaN, _stressGpuMax = double.NaN;
    private readonly Queue<(DateTime Time, double Value)> _stressCpuTemp = new(), _stressGpuTemp = new(), _stressCpuLoad = new(), _stressGpuLoad = new();
    private readonly Dictionary<string, TextBlock> _stressValues = new();

    private void InitStress()
    {
        foreach (var name in new[] { "CPU load", "CPU temperature", "CPU power", "CPU speed", "GPU load", "GPU temperature", "GPU power", "Fans" })
        {
            var label = new TextBlock { Text = name, FontSize = 11 };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            var value = new TextBlock { Text = "—", FontSize = 18, Margin = new Thickness(0, 2, 0, 0) };
            System.Windows.Documents.Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
            _stressValues[name] = value;
            var card = new Border { Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8), BorderThickness = new Thickness(1), Child = new StackPanel { Children = { label, value } } };
            card.SetResourceReference(Border.BackgroundProperty, "CardBackground");
            card.SetResourceReference(Border.BorderBrushProperty, "Border");
            card.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");
            StressStats.Children.Add(card);
        }
        foreach (var (history, overlay, accent, fill, label, unit) in new[]
        {
            (_stressCpuTemp, _stressGpuTemp, "AccentCpu", "AreaFillCpu", "Temperature — CPU, GPU dashed", "°C"),
            (_stressCpuLoad, _stressGpuLoad, "AccentGpu", "AreaFillGpu", "Load — CPU, GPU dashed", "%"),
        })
        {
            var (caption, card, _, bottom) = ChartBlock(history, overlay, accent, fill, label, autoScale: false, 180, unit);
            var block = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            block.Children.Add(caption);
            block.Children.Add(card);
            block.Children.Add(bottom);
            StressCharts.Children.Add(block);
        }
        // Closing to the tray stops it: a test nobody sees shouldn't keep the PC at full heat. Exit and updates too.
        IsVisibleChanged += (_, e) => { if (!(bool)e.NewValue) StopStress("the window was closed"); };
        Closed += (_, _) => _stress?.Dispose();
    }

    private void Stress_Click(object sender, RoutedEventArgs e)
    {
        if (_stress != null) { StopStress(null); return; }
        bool cpu = StressCpuBox.IsChecked == true, fpu = StressFpuBox.IsChecked == true, cache = StressCacheBox.IsChecked == true, gpu = StressGpuBox.IsChecked == true;
        if (!(cpu || fpu || cache || gpu)) { StressStatus.Text = "Pick at least one part to load."; return; }
        if (!int.TryParse(StressLimitBox.Text.Trim(), out int limit) || limit < 50 || limit > 110) { StressStatus.Text = "The temperature limit is a whole number from 50 to 110 °C."; return; }
        if (double.IsNaN(_localSnap?.CpuTempC ?? double.NaN))
            StressStatus.Text = "Running without the CPU's temperature (it needs the PawnIO driver): the limit can't stop it — watch it yourself.";
        else StressStatus.Text = _localSnap!.CpuLimitC is not double.NaN and var slows
            ? $"Running. This processor slows itself at {slows:0}°C" + (limit < slows ? $"; the test stops at {limit}°C, before that." : ".")
            : "Running. This processor doesn't report the temperature it slows itself at, so heat can't be told from other reasons.";
        _stress = new StressTest(cpu, fpu, cache, gpu);
        _stress.Start();
        (_stressStart, _stressThrottled, _stressHeld, _stressCpuMax, _stressGpuMax) = (DateTime.UtcNow, 0, 0, double.NaN, double.NaN);
        (_stressTopGHz, _stressHotGHz) = (0, 0);
        StressButton.Content = "Stop";
        foreach (var box in new[] { StressCpuBox, StressFpuBox, StressCacheBox, StressGpuBox }) box.IsEnabled = false;
        StressLimitBox.IsEnabled = false;
        Log($"Stress test started: {string.Join(", ", new[] { cpu ? "CPU" : null, fpu ? "FPU" : null, cache ? "cache" : null, gpu ? "GPU" : null }.Where(x => x != null))}.");
    }

    /// <summary>Each second's reading: the tiles and charts always, and while a test runs, its watch: the limit, a wrong sum, the time.</summary>
    private void StressTick(ResourceSnapshot snap, bool throttled)
    {
        PushHistory(_stressCpuTemp, double.IsNaN(snap.CpuTempC) ? 0 : snap.CpuTempC);
        PushHistory(_stressGpuTemp, double.IsNaN(snap.GpuTempC) ? 0 : snap.GpuTempC);
        PushHistory(_stressCpuLoad, snap.CpuPercent);
        double gpuLoad = GpuLoad(snap);
        PushHistory(_stressGpuLoad, gpuLoad);

        if (_stress != null)
        {
            _stressCpuMax = MaxOf(_stressCpuMax, snap.CpuTempC);
            _stressGpuMax = MaxOf(_stressGpuMax, snap.GpuTempC);
            if (snap.CpuAtLimit)
            {
                _stressThrottled++;
                _stressHotGHz += snap.CpuFrequencyGHz;
                if (_stress.GpuError == null) StressStatus.Text = $"Thermal throttling for {HeatSeconds()}: the CPU is slowing itself to stay at its limit{HeatLimit(snap)}.";
            }
            else
            {
                if (throttled) _stressHeld++;
                _stressTopGHz = Math.Max(_stressTopGHz, snap.CpuFrequencyGHz);
            }
            StressElapsed.Text = (DateTime.UtcNow - _stressStart).ToString(@"h\:mm\:ss");
            if (_stress.GpuError is { } gpuError && !StressStatus.Text.StartsWith("The graphics card")) StressStatus.Text = $"The graphics card's part couldn't run — {gpuError}. The rest carries on.";
            int limit = int.Parse(StressLimitBox.Text.Trim());
            if (snap.CpuTempC >= limit) StopStress($"the CPU reached {snap.CpuTempC:0}°C");
            else if (snap.GpuTempC >= limit) StopStress($"the GPU reached {snap.GpuTempC:0}°C");
            else if (_stress.Failure is { } failure) StopStress(failure);
        }
        if (!StressStats.IsVisible) return;
        string Max(double max) => _stress != null || !double.IsNaN(max) ? (double.IsNaN(max) ? "" : $"  (max {max:0})") : "";
        _stressValues["CPU load"].Text = $"{snap.CpuPercent:0}%";
        _stressValues["CPU temperature"].Text = double.IsNaN(snap.CpuTempC) ? "—" : $"{snap.CpuTempC:0} °C{Max(_stressCpuMax)}";
        _stressValues["CPU power"].Text = double.IsNaN(snap.CpuWatts) ? "—" : $"{snap.CpuWatts:0} W";
        _stressValues["CPU speed"].Text = $"{snap.CpuFrequencyGHz:0.00} GHz" + (_stress != null && snap.CpuAtLimit ? " · too hot" : throttled ? " · held back" : "");
        _stressValues["GPU load"].Text = snap.GpuAvailable ? $"{gpuLoad:0}%" : "—";
        _stressValues["GPU temperature"].Text = double.IsNaN(snap.GpuTempC) ? "—" : $"{snap.GpuTempC:0} °C{Max(_stressGpuMax)}";
        _stressValues["GPU power"].Text = double.IsNaN(snap.GpuWatts) ? "—" : $"{snap.GpuWatts:0} W";
        _stressValues["Fans"].Text = snap.Fans.Count > 0 ? $"{snap.Fans.Max(f => f.Rpm):0} RPM" : "—";
    }

    private static string HeatLimit(ResourceSnapshot snap) => double.IsNaN(snap.CpuLimitC) ? "" : $" ({snap.CpuLimitC:0}°C)";

    /// <summary>"42 s, from 4.10 to 3.20 GHz": how long heat slowed the CPU, and how much when it was seen cool first.</summary>
    private string HeatSeconds()
    {
        double hot = _stressHotGHz / _stressThrottled;
        return $"{_stressThrottled} s" + (_stressTopGHz - hot >= 0.05 ? $", from {_stressTopGHz:0.00} to {hot:0.00} GHz" : "");
    }

    /// <summary>The 3D load, or the compute engines' when they're busier: the GPU test runs on those.</summary>
    private static double GpuLoad(ResourceSnapshot snap) => snap.GpuAvailable ? Math.Max(snap.GpuPercent, snap.GpuEngines.GetValueOrDefault("Compute")) : 0;

    private static double MaxOf(double held, double now) => double.IsNaN(now) ? held : double.IsNaN(held) ? now : Math.Max(held, now);

    /// <summary>Ends the test; <paramref name="why"/> is null when stopped by hand.</summary>
    private void StopStress(string? why)
    {
        if (_stress is not { } test) return;
        _stress = null;
        string? gpu = test.GpuName;
        test.Dispose();
        StressButton.Content = "Start";
        foreach (var box in new[] { StressCpuBox, StressFpuBox, StressCacheBox, StressGpuBox }) box.IsEnabled = true;
        StressLimitBox.IsEnabled = true;
        var span = DateTime.UtcNow - _stressStart;
        string summary = string.Join(" · ", new[]
        {
            $"{span:h\\:mm\\:ss}",
            double.IsNaN(_stressCpuMax) ? null : $"CPU up to {_stressCpuMax:0}°C",
            double.IsNaN(_stressGpuMax) ? null : $"GPU up to {_stressGpuMax:0}°C",
            _stressThrottled > 0 ? $"thermal throttling for {HeatSeconds()}" : !double.IsNaN(_localSnap?.CpuLimitC ?? double.NaN) ? "no thermal throttling" : _stressHeld == 0 ? "the CPU never went under its base speed" : null,
            _stressHeld > 0 ? $"the CPU was held under its base speed for {_stressHeld} s" + (double.IsNaN(_localSnap?.CpuLimitC ?? double.NaN) ? "" : " by power or the board, not heat") : null,
        }.Where(x => x != null));
        string text = why == null ? $"Stress test stopped after {summary}." : $"Stress test stopped: {why}. {summary}.";
        StressStatus.Text = text + (gpu != null ? $" Graphics card: {gpu}." : "");
        Log(text);
        try { HistoryStore.WriteEvent("stress", text); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { } // the log line above still has it
        if (why != null && why != "the window was closed") Notice.Post("Stress test stopped", text, warning: true, "Open Sysoptimizer", ShowFromTray);
    }
}
