using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using Sysoptimizer.Models;
using Sysoptimizer.Services;

namespace Sysoptimizer;

/// <summary>
/// The live readings, laid out as a performance page: a list of devices down the left (CPU, memory,
/// each disk, each network adapter, the GPU, the battery), each with its reading and a small curve, and the
/// chosen one's page on the right: a big curve on a fixed grid, the live figures, and the part's specifications.
/// Every chart redraws once per sample; between samples they only slide (see LiveChart).
/// </summary>
public partial class MainWindow
{
    private sealed class Device
    {
        public required string Key;
        public required RadioButton Item;
        public required TextBlock ItemValue;
        public required FrameworkElement Detail;
        public required TextBlock Subtitle;
        public required Border ChartCard;
        public required LiveChart Chart;
        public required WrapPanel StatsPanel;
        public required Grid SpecsGrid;
        public required DockPanel Header;
        public required Queue<(DateTime Time, double Value)> History; // the same queue the device's charts draw
        public Queue<(DateTime Time, double Value)>? History2;
        public Queue<(DateTime Time, double Value)>? Overlay2; // drawn dashed on the second chart: a disk's writes
        private readonly Dictionary<string, (Run Value, Run Unit)> _stats = new();
        private readonly Dictionary<string, TextBlock> _specs = new();

        /// <summary>One live figure, its unit set smaller (41 %, 3.94 GHz); a null value hides it (no temperature without the sensor driver).</summary>
        public void Stat(string label, string? value, string unit = "")
        {
            if (!_stats.TryGetValue(label, out var runs))
            {
                if (value == null) return;
                runs = (new Run(), new Run { FontSize = 13 });
                var text = new TextBlock { FontSize = 22, Inlines = { runs.Value, runs.Unit } };
                Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
                runs.Unit.SetResourceReference(TextElement.ForegroundProperty, "TextSecondary");
                var caption = new TextBlock { Text = label, FontSize = 12 };
                caption.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                var cell = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Width = 150 };
                cell.Children.Add(caption);
                cell.Children.Add(text);
                StatsPanel.Children.Add(cell);
                _stats[label] = runs;
            }
            var parent = (FrameworkElement)((TextBlock)runs.Value.Parent).Parent;
            parent.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
            if (value == null) return;
            if (runs.Value.Text != value) runs.Value.Text = value;
            string shownUnit = unit.Length > 0 ? " " + unit : "";
            if (runs.Unit.Text != shownUnit) runs.Unit.Text = shownUnit;
        }

        /// <summary>A line of the specifications table on the right: what the part is (a later value replaces the first).</summary>
        public void Spec(string label, string? value)
        {
            if (value == null) return;
            if (_specs.TryGetValue(label, out var shown)) { if (shown.Text != value) shown.Text = value; return; }
            int row = SpecsGrid.RowDefinitions.Count;
            SpecsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new TextBlock { Text = label, FontSize = 13, Margin = new Thickness(0, 0, 24, 8) };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            var text = _specs[label] = new TextBlock { Text = value, FontSize = 13, Margin = new Thickness(0, 0, 0, 8), TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetRow(name, row);
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            SpecsGrid.Children.Add(name);
            SpecsGrid.Children.Add(text);
        }
    }

    private const int MaxHistorySeconds = 300;
    private Device _cpu = null!, _mem = null!, _gpu = null!;
    private Device? _battery;
    private readonly Dictionary<string, Device> _disks = new(), _nets = new();
    private readonly Queue<(DateTime Time, double Value)> _cpuKernelHistory = new(), _diskTotalHistory = new(), _netTotalHistory = new();
    private readonly Dictionary<string, (Run Value, Run Unit, TextBlock Detail, FrameworkElement Card)> _summary = new();
    private string _thisPcShown = "";
    private readonly List<TextBlock> _windowLabels = new();
    private string _selectedDevice = "cpu";
    private HardwareSpecs? _specs;

    private MenuItem CpuOverallItem = null!, CpuPerThreadItem = null!;
    private readonly ColumnDefinition[] _memParts = new ColumnDefinition[4];
    private readonly TextBlock[] _memPartTexts = new TextBlock[4];
    private Border _memBar = null!;
    private WrapPanel _memKey = null!;
    private static readonly string[] GpuEngineKinds = { "Copy", "Compute", "Video" }; // 3D is the big chart
    private readonly Dictionary<string, Queue<(DateTime Time, double Value)>> _gpuEngineHistory = new();
    private readonly Dictionary<string, TextBlock> _gpuEngineTexts = new();
    private readonly Queue<(DateTime Time, double Value)> _gpuDedicatedHistory = new(), _gpuSharedHistory = new();
    private TextBlock _gpuDedicatedText = null!, _gpuSharedText = null!;

    /// <summary>A small chart for a page's second row (a GPU engine, a memory), its reading beside its name.</summary>
    private StackPanel SmallChart(string label, Queue<(DateTime Time, double Value)> history, bool autoScale, string unit, out TextBlock name)
    {
        var (caption, card, _, bottom) = ChartBlock(history, null, "AccentGpu", "AreaFillGpu", label, autoScale, 90, unit);
        name = (TextBlock)caption.Children[1];
        var block = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        block.Children.Add(caption);
        block.Children.Add(card);
        block.Children.Add(bottom);
        return block;
    }
    private UniformGrid CpuThreadsGrid = null!;
    private Button FreeMemoryButton = null!;
    private readonly List<Queue<(DateTime Time, double Value)>> _cpuThreadHistory = new();
    private readonly List<TextBlock> _cpuThreadTexts = new();

    private void InitPerformance()
    {
        _cpu = AddDevice("cpu", "CPU", "AccentCpu", "AreaFillCpu", "% Utilization", autoScale: false, overlay: _cpuKernelHistory);
        _mem = AddDevice("mem", "Memory", "AccentMem", "AreaFillMem", "Memory usage", autoScale: false);
        _gpu = AddDevice("gpu", "GPU", "AccentGpu", "AreaFillGpu", "% 3D", autoScale: false);
        _gpu.Item.Visibility = Visibility.Collapsed; // until a GPU engine is seen

        // Total and kernel time, as on a CPU chart: how much of the load is Windows itself (drivers, the kernel).
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        legend.Children.Add(LegendItem("Total", dashed: false));
        legend.Children.Add(LegendItem("Kernel time", dashed: true));
        var page = (StackPanel)_cpu.Detail;
        page.Children.Insert(page.Children.IndexOf(_cpu.ChartCard) + 2, legend);

        // Task Manager's "Change graph to": a right-click on the chart (or Shift+F10 on it), not a button over it.
        CpuOverallItem = new MenuItem { Header = "Overall utilization", IsChecked = true };
        CpuPerThreadItem = new MenuItem { Header = "Logical processors", ToolTip = "A curve for each logical processor" };
        CpuOverallItem.Click += (_, _) => ShowCpuThreads(false);
        CpuPerThreadItem.Click += (_, _) => ShowCpuThreads(true);
        _cpu.ChartCard.ContextMenu = new ContextMenu { Items = { CpuOverallItem, CpuPerThreadItem } };
        _cpu.ChartCard.Focusable = true;
        _cpu.ChartCard.ToolTip = "Right-click to show each logical processor";
        System.Windows.Automation.AutomationProperties.SetName(_cpu.ChartCard, "CPU chart");
        CpuThreadsGrid = new UniformGrid { Visibility = Visibility.Collapsed, Margin = new Thickness(6) };
        CpuThreadsGrid.SizeChanged += (_, e) => { if (e.WidthChanged) LayoutCpuThreads(); };
        ((Grid)_cpu.ChartCard.Child).Children.Add(CpuThreadsGrid);

        // Task Manager's memory composition: what's in use, written-to pages waiting for the disk, the standby cache
        // Windows gives back on demand, and what's truly free.
        var bar = new Grid();
        var key = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        double[] opacity = { 1, 0.6, 0.3, 0 };
        for (int i = 0; i < 4; i++)
        {
            bar.ColumnDefinitions.Add(_memParts[i] = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) });
            var part = new Border { Opacity = opacity[i] };
            part.SetResourceReference(Border.BackgroundProperty, "AccentMem");
            Grid.SetColumn(part, i);
            bar.Children.Add(part);

            var fill = new Border { Opacity = opacity[i] };
            fill.SetResourceReference(Border.BackgroundProperty, "AccentMem");
            var swatch = new Border { Width = 10, Height = 10, BorderThickness = new Thickness(1), Child = fill, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            swatch.SetResourceReference(Border.BorderBrushProperty, "AccentMem");
            _memPartTexts[i] = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 18, 0) };
            _memPartTexts[i].SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            key.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { swatch, _memPartTexts[i] } });
        }
        _memBar = new Border { Height = 14, Margin = new Thickness(0, 12, 0, 0), BorderThickness = new Thickness(1), Child = bar, ClipToBounds = true, Visibility = Visibility.Collapsed,
            ToolTip = "Standby is cache: Windows hands it to any app that asks, so it counts as available" };
        _memBar.SetResourceReference(Border.BorderBrushProperty, "AccentMem");
        _memKey = key;
        _memKey.Visibility = Visibility.Collapsed;
        var memPage = (StackPanel)_mem.Detail;
        int below = memPage.Children.IndexOf(_mem.ChartCard) + 2;
        memPage.Children.Insert(below, _memKey);
        memPage.Children.Insert(below, _memBar);

        // GPU page: each kind of engine and both memories, under the 3D chart.
        var gpuPage = (StackPanel)_gpu.Detail;
        var engines = new UniformGrid { Rows = 1, Margin = new Thickness(0, 14, 0, 0) };
        foreach (var kind in GpuEngineKinds)
        {
            engines.Children.Add(SmallChart(kind, _gpuEngineHistory[kind] = new(), autoScale: false, "%", out var text));
            _gpuEngineTexts[kind] = text;
        }
        var memories = new UniformGrid { Rows = 1, Margin = new Thickness(0, 14, 0, 0) };
        memories.Children.Add(SmallChart("Dedicated memory", _gpuDedicatedHistory, autoScale: true, " GB", out _gpuDedicatedText));
        memories.Children.Add(SmallChart("Shared memory", _gpuSharedHistory, autoScale: true, " GB", out _gpuSharedText));
        int under = gpuPage.Children.IndexOf(_gpu.ChartCard) + 2;
        gpuPage.Children.Insert(under, memories);
        gpuPage.Children.Insert(under, engines);

        FreeMemoryButton = new Button
        {
            Content = "Free memory", Padding = new Thickness(10, 3, 10, 3), FontSize = 11, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Trims every process's working set: its pages move to standby or the pagefile, and free RAM rises right away. Apps read back what they use next, so they can feel slower for a moment. It doesn't make Windows faster in general.",
        };
        FreeMemoryButton.Click += TrimMemory_Click;
        HeaderTools(_mem).Children.Add(FreeMemoryButton);

        AddSummaryCard("cpu", "CPU", "AccentCpu", "AreaFillCpu", _cpu.History, autoScale: false, unit: "%");
        AddSummaryCard("mem", "Memory", "AccentMem", "AreaFillMem", _mem.History, autoScale: false, unit: "%");
        AddSummaryCard("disk", "Disk", "StatusWarn", "AreaFill", _diskTotalHistory, autoScale: true, unit: " MB/s");
        AddSummaryCard("net", "Network", "StatusGood", "AreaFill", _netTotalHistory, autoScale: true, unit: " Mbps");
        AddSummaryCard("gpu", "GPU", "AccentGpu", "AreaFillGpu", _gpu.History, autoScale: false, unit: "%");

        _cpu.Item.IsChecked = true;
        // Charts only move while the window can be seen: hidden in the tray (most of the day) nothing is on screen,
        // and minimized WPF would otherwise keep composing frames for nothing.
        StateChanged += (_, _) => LiveChart.SetPaused(_livePaused || WindowState == WindowState.Minimized);

        Task.Run(HardwareSpecs.Read).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) { _specs = t.Result; if (_source == null) ShowSpecs(); }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>One of the five cards over the process table: the reading large, a detail under it, its curve to the right.</summary>
    private void AddSummaryCard(string key, string title, string accentKey, string fillKey, Queue<(DateTime Time, double Value)> history, bool autoScale, string unit)
    {
        var scale = new TextBlock { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        scale.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var chart = new LiveChart { Series = history, AutoScale = autoScale, ScaleText = scale, Unit = unit, StrokeThickness = 1.5, Margin = new Thickness(0, 18, 0, 0) }
            .Themed(accentKey, fillKey, themedStroke: false);
        var dot = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, accentKey);
        var name = new TextBlock { Text = title, FontSize = 13 };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var heading = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        heading.Children.Add(dot);
        heading.Children.Add(name);
        var value = new Run { FontSize = 30 };
        var valueUnit = new Run { FontSize = 14 };
        valueUnit.SetResourceReference(TextElement.ForegroundProperty, "TextSecondary");
        var big = new TextBlock { Inlines = { value, valueUnit }, Margin = new Thickness(0, 26, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        Typography.SetNumeralAlignment(big, FontNumeralAlignment.Tabular);
        var detail = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

        var plot = new Grid { Width = double.NaN };
        plot.Children.Add(chart);
        var content = new Grid { ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = new GridLength(1, GridUnitType.Star) } } };
        content.Children.Add(plot);
        content.Children.Add(heading);
        content.Children.Add(big);
        content.Children.Add(detail);
        Grid.SetColumn(plot, 1);
        // The figures run under the curve, on the cards: "7.1 / 15.9 GB" needs more than half the card.
        foreach (var wide in new UIElement[] { heading, big, detail, scale }) Grid.SetColumnSpan(wide, 2);
        content.Children.Add(scale);
        var card = new Border { Child = content, Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 8, 0), BorderThickness = new Thickness(1), ClipToBounds = true };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackground");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        card.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");
        SummaryStrip.Children.Add(card);
        _summary[key] = (value, valueUnit, detail, card);
    }

    private void Summary(string key, string value, string unit, string detail)
    {
        var (v, u, d, _) = _summary[key];
        if (v.Text != value) v.Text = value;
        if (u.Text != unit) u.Text = unit;
        if (d.Text != detail) d.Text = detail;
    }

    /// <summary>
    /// The pane beside the process table: what this PC is made of, a part per entry.
    /// Rebuilt only when something in it changes (a disk plugged in, the GPU's name read late).
    /// </summary>
    private void ShowThisPc(ResourceSnapshot snap)
    {
        var parts = new List<(string Kind, string Name, string? Detail)>();
        if (snap.CpuName is { } cpu)
            parts.Add(("Processor", cpu, string.Join(" · ", new[]
            {
                _source == null && _specs is { Cores: > 0 } c ? (c.PerformanceCores > 0 ? $"{c.Cores} cores ({c.PerformanceCores}P + {c.Cores - c.PerformanceCores}E)" : $"{c.Cores} cores") : null,
                $"{snap.CpuThreads.Count} threads",
                snap.CpuBaseGHz > 0 ? $"Base {snap.CpuBaseGHz:0.00} GHz" : null,
            }.Where(x => x != null))));
        parts.Add(("Memory", $"{(_specs?.MemoryGB > 0 && _source == null ? _specs.MemoryGB : snap.MemTotalGB):0} GB" + (_source == null && _specs?.MemoryType is { } type ? " " + type : ""),
            _source == null && _specs is { } m ? string.Join(" · ", new[]
            {
                m.MemorySpeedMTs > 0 ? $"{m.MemorySpeedMTs} MT/s" : null,
                m.MemorySticks > 0 ? (m.MemorySlots > 0 ? $"{m.MemorySticks} of {m.MemorySlots} slots used" : $"{m.MemorySticks} modules") : null,
                m.MemoryFormFactor,
            }.Where(x => x != null)) : null));
        foreach (var d in snap.Disks)
        {
            var spec = _source == null && int.TryParse(d.Name.AsSpan("Disk ".Length), out int n) ? _specs?.Disks.FirstOrDefault(x => x.Number == n) : null;
            parts.Add(("Storage", spec?.Model ?? d.Name, string.Join(" · ", new[]
            {
                spec == null ? null : spec.SizeTB >= 1 ? $"{spec.SizeTB:0.0} TB" : $"{spec.SizeTB * 1000:0} GB",
                spec?.Kind, d.Letters.Length > 0 ? d.Letters : null,
            }.Where(x => x != null))));
        }
        if (snap.GpuName is { } gpu)
            parts.Add(("Graphics", gpu, _source == null && _specs is { } g
                ? string.Join(" · ", new[] { g.GpuMemoryGB > 0 ? $"{g.GpuMemoryGB:0.#} GB" : null, g.GpuDriver is { } v ? $"Driver {v}" : null }.Where(x => x != null)) : null));
        foreach (var net in snap.Nets) parts.Add(("Network", net.Model ?? net.Name, net.Model != null ? net.Name : null));

        string signature = string.Join("|", parts);
        ThisPcTitle.Text = _source?.Name ?? "This PC";
        if (signature == _thisPcShown) return;
        _thisPcShown = signature;
        ThisPcPanel.Children.Clear();
        foreach (var (kind, name, detail) in parts) ThisPcPanel.Children.Add(PaneEntry(kind, name, detail));
    }

    /// <summary>One entry of the right-hand pane: a small caption, the value, and a line of detail under it.</summary>
    private static StackPanel PaneEntry(string kind, string name, string? detail, bool code = false)
    {
        var entry = new StackPanel { Margin = new Thickness(0, 10, 0, 4) };
        var caption = new TextBlock { Text = kind, FontSize = 11 };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        entry.Children.Add(caption);
        entry.Children.Add(code
            ? new TextBlock { Text = name, FontSize = 12, FontFamily = new FontFamily("Cascadia Mono, Consolas"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) }
            : new TextBlock { Text = name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
        if (!string.IsNullOrEmpty(detail))
        {
            var more = new TextBlock { Text = detail, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            more.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            entry.Children.Add(more);
        }
        return entry;
    }

    private static UIElement LegendItem(string text, bool dashed, string colorKey = "AccentCpu")
    {
        var line = new System.Windows.Shapes.Line { X1 = 0, X2 = 16, Y1 = 0, Y2 = 0, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        if (dashed) line.StrokeDashArray = new DoubleCollection { 2, 2 };
        line.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, colorKey);
        var label = new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(0, 0, 18, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var item = new StackPanel { Orientation = Orientation.Horizontal };
        item.Children.Add(line);
        item.Children.Add(label);
        return item;
    }

    /// <summary>The buttons beside a device's name (Per thread, Free memory).</summary>
    private static StackPanel HeaderTools(Device device) => (StackPanel)device.Header.Children[^1];

    /// <summary>A device: its row in the list on the left and its page on the right.</summary>
    private Device AddDevice(string key, string title, string accentKey, string fillKey, string chartLabel, bool autoScale,
        string? secondLabel = null, Queue<(DateTime Time, double Value)>? overlay = null, string unit = "%", (string Solid, string Dashed)? secondLegend = null)
    {
        var history = new Queue<(DateTime Time, double Value)>();

        // The row: name and reading on the left, a small curve on the right.
        var preview = new LiveChart { Series = history, AutoScale = autoScale, StrokeThickness = 1.2 }.Themed(accentKey, fillKey, themedStroke: false);
        var previewBox = new Border { Width = 96, Height = 50, BorderThickness = new Thickness(1), Child = preview, ClipToBounds = true, Margin = new Thickness(10, 0, 0, 0) };
        previewBox.SetResourceReference(Border.BorderBrushProperty, accentKey);
        DockPanel.SetDock(previewBox, Dock.Right);
        var itemTitle = new TextBlock { Text = title, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis };
        itemTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var itemValue = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        itemValue.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Typography.SetNumeralAlignment(itemValue, FontNumeralAlignment.Tabular);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(itemTitle);
        texts.Children.Add(itemValue);
        var row = new DockPanel();
        row.Children.Add(previewBox);
        row.Children.Add(texts);
        var item = new RadioButton { Content = row, GroupName = "Device", Style = (Style)FindResource("DeviceItem"), Tag = key };
        System.Windows.Automation.AutomationProperties.SetName(item, title);

        // The page: the name with its buttons, the model on the right; the chart; the figures and the specifications.
        var subtitle = new TextBlock { FontSize = 16, VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(16, 0, 0, 4) };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        DockPanel.SetDock(subtitle, Dock.Right);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        tools.Children.Add(new TextBlock { Text = title, FontSize = 28, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(subtitle);
        header.Children.Add(tools);

        var page = new StackPanel { Visibility = Visibility.Collapsed };
        page.Children.Add(header);
        var (caption, card, chart, bottom) = ChartBlock(history, overlay, accentKey, fillKey, chartLabel, autoScale, 250, unit);
        page.Children.Add(caption);
        page.Children.Add(card);
        page.Children.Add(bottom);

        var stats = new WrapPanel { Margin = new Thickness(0, 4, 24, 0) };
        var specs = new Grid { Margin = new Thickness(0, 16, 0, 0), ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) } } };
        var figures = new Grid { ColumnDefinitions = { new() { Width = new GridLength(3, GridUnitType.Star) }, new() { Width = new GridLength(2, GridUnitType.Star) } } };
        figures.Children.Add(stats);
        Grid.SetColumn(specs, 1);
        figures.Children.Add(specs);

        var device = new Device
        {
            Key = key, History = history, Item = item, ItemValue = itemValue, Detail = page, Subtitle = subtitle, ChartCard = card, Chart = chart,
            StatsPanel = stats, SpecsGrid = specs, Header = header,
        };
        if (secondLabel != null)
        {
            device.History2 = new();
            if (secondLegend != null) device.Overlay2 = new();
            var (caption2, card2, _, bottom2) = ChartBlock(device.History2, device.Overlay2, "AccentMem", "AreaFillMem", secondLabel, true, 110, "");
            caption2.Margin = new Thickness(0, 12, 0, 6);
            page.Children.Add(caption2);
            page.Children.Add(card2);
            page.Children.Add(bottom2);
            if (secondLegend is var (solid, dashed))
                page.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0),
                    Children = { LegendItem(solid, dashed: false, "AccentMem"), LegendItem(dashed, dashed: true, "AccentMem") } });
        }
        page.Children.Add(figures);
        item.Checked += (_, _) => ShowDevice(device);

        // Disks and adapters go before the GPU, in the order they're found: CPU, memory, disks, network, GPU, battery.
        int at = _gpu == null ? DeviceList.Children.Count : DeviceList.Children.IndexOf(_gpu.Item);
        DeviceList.Children.Insert(at, item);
        DeviceDetailHost.Children.Add(page);
        return device;
    }

    /// <summary>One chart: its name and scale above, the plot on a fixed grid, its time span and zero below.</summary>
    private (DockPanel Caption, Border Card, LiveChart Chart, DockPanel Bottom) ChartBlock(Queue<(DateTime Time, double Value)> history, Queue<(DateTime Time, double Value)>? overlay,
        string accentKey, string fillKey, string label, bool autoScale, double height, string unit)
    {
        var scale = new TextBlock { FontSize = 12 };
        scale.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        DockPanel.SetDock(scale, Dock.Right);
        var name = new TextBlock { Text = label, FontSize = 12 };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var caption = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        caption.Children.Add(scale);
        caption.Children.Add(name);

        var chart = new LiveChart { Series = history, Overlay = overlay, AutoScale = autoScale, ShowGrid = true, ScaleText = scale, Unit = unit }.Themed(accentKey, fillKey);
        var grid = new Grid();
        grid.Children.Add(chart);
        var card = new Border { Height = height, BorderThickness = new Thickness(1), Child = grid, ClipToBounds = true };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackground");
        card.SetResourceReference(Border.BorderBrushProperty, accentKey);

        var span = new TextBlock { Text = WindowLabel(), FontSize = 12 };
        span.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _windowLabels.Add(span);
        var zero = new TextBlock { Text = "0", FontSize = 12 };
        zero.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        DockPanel.SetDock(zero, Dock.Right);
        var bottom = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        bottom.Children.Add(zero);
        bottom.Children.Add(span);
        return (caption, card, chart, bottom);
    }

    private static string WindowLabel() => LiveChart.WindowSeconds < 120 ? $"{LiveChart.WindowSeconds} seconds" : $"{LiveChart.WindowSeconds / 60} minutes";

    private void ShowDevice(Device device)
    {
        _selectedDevice = device.Key;
        foreach (UIElement page in DeviceDetailHost.Children) page.Visibility = page == device.Detail ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RemoveDevice(Device device)
    {
        DeviceList.Children.Remove(device.Item);
        DeviceDetailHost.Children.Remove(device.Detail);
        if (_selectedDevice == device.Key) _cpu.Item.IsChecked = true;
    }

    private void DurationPill_Checked(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse((string)((RadioButton)sender).Tag, out int seconds)) return;
        LiveChart.WindowSeconds = seconds;
        foreach (var label in _windowLabels) label.Text = WindowLabel();
    }

    private static void PushHistory(Queue<(DateTime Time, double Value)> history, double value)
    {
        var now = DateTime.UtcNow;
        history.Enqueue((now, value));
        while (history.Count > 0 && (now - history.Peek().Time).TotalSeconds > MaxHistorySeconds + 5) history.Dequeue(); // +5: the 5m view still needs its off-screen sample
    }

    private static string? Unless(bool missing, Func<string> text) => missing ? null : text();

    /// <summary>This PC's parts, from <see cref="HardwareSpecs"/>; a watched PC's aren't known, so its pages show only figures.</summary>
    private void ShowSpecs()
    {
        if (_specs is not { } s) return;
        _cpu.Spec("Base speed", null); // filled from the snapshot, which also has it
        _cpu.Spec("Sockets", Unless(s.Sockets <= 0, () => $"{s.Sockets}"));
        _cpu.Spec("Cores", Unless(s.Cores <= 0, () => s.PerformanceCores > 0 ? $"{s.Cores} ({s.PerformanceCores}P + {s.Cores - s.PerformanceCores}E)" : $"{s.Cores}"));
        _cpu.Spec("Logical processors", $"{s.LogicalProcessors}");
        _cpu.Spec("Virtualization", s.Virtualization is { } v ? (v ? "Enabled" : "Disabled") : null);
        _cpu.Spec("L1 cache", Unless(s.L1Bytes <= 0, () => HardwareSpecs.Bytes(s.L1Bytes)));
        _cpu.Spec("L2 cache", Unless(s.L2Bytes <= 0, () => HardwareSpecs.Bytes(s.L2Bytes)));
        _cpu.Spec("L3 cache", Unless(s.L3Bytes <= 0, () => HardwareSpecs.Bytes(s.L3Bytes)));

        _mem.Spec("Type", s.MemoryType);
        _mem.Spec("Speed", Unless(s.MemorySpeedMTs <= 0, () => $"{s.MemorySpeedMTs} MT/s"));
        _mem.Spec("Slots used", Unless(s.MemorySticks <= 0, () => s.MemorySlots > 0 ? $"{s.MemorySticks} of {s.MemorySlots}" : $"{s.MemorySticks}"));
        _mem.Spec("Form factor", s.MemoryFormFactor);

        _gpu.Spec("Driver version", s.GpuDriver);
        _gpu.Spec("Dedicated memory", Unless(s.GpuMemoryGB <= 0, () => $"{s.GpuMemoryGB:0.#} GB"));

        foreach (var disk in _disks.Values) ShowDiskSpecs(disk);
    }

    private DiskSpec? DiskSpecOf(Device disk) =>
        _source == null && int.TryParse(disk.Key.AsSpan("disk:Disk ".Length), out int number) ? _specs?.Disks.FirstOrDefault(d => d.Number == number) : null;

    private void ShowDiskSpecs(Device disk)
    {
        if (DiskSpecOf(disk) is not { } spec) return;
        disk.Spec("Model", spec.Model);
        disk.Spec("Type", spec.Kind);
        disk.Spec("Capacity", spec.SizeTB >= 1 ? $"{spec.SizeTB:0.0} TB" : $"{spec.SizeTB * 1000:0} GB");
    }

    /// <summary>A reading onto the performance page and the Hardware tab — this PC's, or the one being watched.</summary>
    private void ShowSnapshot(ResourceSnapshot snap)
    {
        ShowDriveHealth(snap.DriveHealth);
        ShowPeripherals(snap.Peripherals);

        PushHistory(_cpu.History, snap.CpuPercent);
        PushHistory(_cpuKernelHistory, snap.CpuKernelPercent);
        _cpu.Subtitle.Text = snap.CpuName ?? "";
        _cpu.ItemValue.Text = $"{snap.CpuPercent:0}%" + (snap.CpuFrequencyGHz > 0 ? $"  {snap.CpuFrequencyGHz:0.00} GHz" : "") + Temp(snap.CpuTempC);
        _cpu.Stat("Utilization", $"{snap.CpuPercent:0}", "%");
        _cpu.Stat("Speed", Unless(snap.CpuFrequencyGHz <= 0, () => $"{snap.CpuFrequencyGHz:0.00}"), "GHz");
        _cpu.Stat("Temperature", Unless(double.IsNaN(snap.CpuTempC), () => $"{snap.CpuTempC:0}"), "°C");
        _cpu.Stat("Power", Unless(double.IsNaN(snap.CpuWatts), () => $"{snap.CpuWatts:0}"), "W");
        _cpu.Stat("Fan", Fan(snap, gpu: false), "RPM");
        _cpu.Stat("Processes", Unless(snap.ProcessCount <= 0, () => $"{snap.ProcessCount:N0}"));
        _cpu.Stat("Threads", Unless(snap.ThreadCount <= 0, () => $"{snap.ThreadCount:N0}"));
        _cpu.Stat("Handles", Unless(snap.HandleCount <= 0, () => $"{snap.HandleCount:N0}"));
        _cpu.Stat("Up time", FormatUptime(snap.UptimeSeconds));
        if (snap.CpuBaseGHz > 0) _cpu.Spec("Base speed", $"{snap.CpuBaseGHz:0.00} GHz");
        for (int i = 0; i < snap.CpuThreads.Count; i++)
        {
            if (i == _cpuThreadHistory.Count) AddCpuThreadGraph();
            PushHistory(_cpuThreadHistory[i], snap.CpuThreads[i]);
            _cpuThreadTexts[i].Text = $"{snap.CpuThreads[i]:0}%";
        }

        PushHistory(_mem.History, snap.MemPercent);
        _memTotalMB = snap.MemTotalGB * 1024;
        _mem.Subtitle.Text = $"{snap.MemTotalGB:0.#} GB";
        _mem.ItemValue.Text = $"{snap.MemUsedGB:0.#} / {snap.MemTotalGB:0.#} GB ({snap.MemPercent:0}%)";
        _mem.Stat("In use", $"{snap.MemUsedGB:0.0}", "GB");
        _mem.Stat("Available", $"{snap.MemTotalGB - snap.MemUsedGB:0.0}", "GB");
        _mem.Stat("Committed", Unless(snap.MemCommitLimitGB <= 0, () => $"{snap.MemCommittedGB:0.0} / {snap.MemCommitLimitGB:0.0}"), "GB");
        _mem.Stat("Cached", Unless(snap.MemCachedGB <= 0, () => $"{snap.MemCachedGB:0.0}"), "GB");
        _mem.Stat("Paged pool", Unless(snap.MemPagedPoolGB <= 0, () => $"{snap.MemPagedPoolGB * 1024:0}"), "MB");
        _mem.Stat("Non-paged pool", Unless(snap.MemNonPagedPoolGB <= 0, () => $"{snap.MemNonPagedPoolGB * 1024:0}"), "MB");
        bool parts = snap.MemStandbyGB + snap.MemFreeGB > 0; // a PC on an older version doesn't send them
        _memBar.Visibility = _memKey.Visibility = parts ? Visibility.Visible : Visibility.Collapsed;
        if (parts)
        {
            double[] gb = { Math.Max(0, snap.MemTotalGB - snap.MemModifiedGB - snap.MemStandbyGB - snap.MemFreeGB), snap.MemModifiedGB, snap.MemStandbyGB, snap.MemFreeGB };
            string[] names = { "In use", "Modified", "Standby", "Free" };
            for (int i = 0; i < 4; i++)
            {
                _memParts[i].Width = new GridLength(gb[i], GridUnitType.Star);
                _memPartTexts[i].Text = $"{names[i]} " + (gb[i] >= 1 ? $"{gb[i]:0.0} GB" : $"{gb[i] * 1024:0} MB");
            }
        }

        _gpu.Item.Visibility = snap.GpuAvailable ? Visibility.Visible : Visibility.Collapsed;
        if (snap.GpuAvailable)
        {
            PushHistory(_gpu.History, snap.GpuPercent);
            _gpu.Subtitle.Text = snap.GpuName ?? "";
            _gpu.ItemValue.Text = $"{snap.GpuPercent:0}%" + Temp(snap.GpuTempC) + (double.IsNaN(snap.GpuWatts) ? "" : $"  {snap.GpuWatts:0} W");
            _gpu.Stat("Utilization", $"{snap.GpuPercent:0}", "%");
            _gpu.Stat("Dedicated memory", $"{snap.GpuMemUsedGB:0.0}", "GB");
            _gpu.Stat("Shared memory", $"{snap.GpuSharedGB:0.0}", "GB");
            foreach (var kind in GpuEngineKinds)
            {
                double load = snap.GpuEngines.GetValueOrDefault(kind);
                PushHistory(_gpuEngineHistory[kind], load);
                _gpuEngineTexts[kind].Text = $"{kind}  {load:0}%";
            }
            PushHistory(_gpuDedicatedHistory, snap.GpuMemUsedGB);
            PushHistory(_gpuSharedHistory, snap.GpuSharedGB);
            _gpuDedicatedText.Text = $"Dedicated memory  {snap.GpuMemUsedGB:0.0} GB";
            _gpuSharedText.Text = $"Shared memory  {snap.GpuSharedGB:0.0} GB";
            _gpu.Stat("Temperature", Unless(double.IsNaN(snap.GpuTempC), () => $"{snap.GpuTempC:0}"), "°C");
            _gpu.Stat("Power", Unless(double.IsNaN(snap.GpuWatts), () => $"{snap.GpuWatts:0}"), "W");
            _gpu.Stat("Fan", Fan(snap, gpu: true), "RPM");
            _gpu.Stat("Frame rate", Unless(double.IsNaN(snap.Fps), () => $"{snap.Fps:0}"), "FPS");
        }

        foreach (var d in snap.Disks)
        {
            if (!_disks.TryGetValue(d.Name, out var disk))
            {
                _disks[d.Name] = disk = AddDevice("disk:" + d.Name, d.Name + (d.Letters.Length > 0 ? $" ({d.Letters})" : ""), "AccentCpu", "AreaFillCpu",
                    "Active time", false, secondLabel: "Transfer rate (MB/s)", secondLegend: ("Read", "Write"));
                ShowDiskSpecs(disk);
            }
            PushHistory(disk.History, d.ActivePercent);
            PushHistory(disk.History2!, d.ReadMBs);
            PushHistory(disk.Overlay2!, d.WriteMBs);
            var spec = DiskSpecOf(disk);
            var health = spec == null ? null : snap.DriveHealth.FirstOrDefault(h => h.Name == spec.Model);
            disk.Subtitle.Text = spec?.Model ?? "";
            disk.ItemValue.Text = string.Join("  ", new[] { spec?.Kind, $"{d.ActivePercent:0}%", health is { TempC: var t } && !double.IsNaN(t) ? $"{t:0} °C" : null }.Where(x => x != null));
            disk.Stat("Active time", $"{d.ActivePercent:0}", "%");
            disk.Stat("Read", $"{d.ReadMBs:0.0}", "MB/s");
            disk.Stat("Write", $"{d.WriteMBs:0.0}", "MB/s");
            disk.Stat("Response time", $"{d.LatencyMs:0.0}", "ms");
            disk.Stat("Temperature", health is { TempC: var c } && !double.IsNaN(c) ? $"{c:0}" : null, "°C");
            foreach (var volume in snap.Drives.Where(v => d.Letters.Split(' ').Contains(v.Name)))
                disk.Stat($"Free on {volume.Name}", $"{volume.FreeGB:0} / {volume.TotalGB:0}", "GB");
        }

        foreach (var n in snap.Nets)
        {
            if (!_nets.TryGetValue(n.Name, out var net))
                _nets[n.Name] = net = AddDevice("net:" + n.Name, n.Name, "AccentGpu", "AreaFillGpu", "Throughput", true, secondLabel: "Gateway latency (ms)", unit: " Mbps");
            PushHistory(net.History, n.DownMbps + n.UpMbps);
            if (n.LatencyAvailable) PushHistory(net.History2!, n.LatencyMs);
            net.Subtitle.Text = n.Model ?? "";
            net.ItemValue.Text = $"R {n.DownMbps:0.#}  S {n.UpMbps:0.#} Mbps";
            net.Stat("Receive", $"{n.DownMbps:0.0}", "Mbps");
            net.Stat("Send", $"{n.UpMbps:0.0}", "Mbps");
            net.Stat("Gateway latency", n.LatencyAvailable ? $"{n.LatencyMs:0}" : "n/a", n.LatencyAvailable ? "ms" : "");
            var month = DateTime.Today.AddDays(1 - DateTime.Today.Day);
            var (todayIn, todayOut) = _traffic.Total(DateTime.Today, DateTime.Today, n.Name);
            var (monthIn, monthOut) = _traffic.Total(month, DateTime.Today, n.Name);
            net.Spec("Adapter", n.Model);
            net.Spec("Link speed", Unless(n.LinkSpeedMbps <= 0, () => n.LinkSpeedMbps >= 1000 ? $"{n.LinkSpeedMbps / 1000:0.#} Gbps" : $"{n.LinkSpeedMbps:0} Mbps"));
            net.Spec("Today", $"{Gb(todayIn)} ↓  {Gb(todayOut)} ↑");
            net.Spec("This month", $"{Gb(monthIn)} ↓  {Gb(monthOut)} ↑");
        }

        ShowBattery(snap);
        static string Gb(double gb) => gb >= 100 ? $"{gb:0} GB" : gb >= 1 ? $"{gb:0.0} GB" : $"{gb * 1024:0} MB";

        // The cards over the process table.
        double diskMBs = snap.Disks.Sum(d => d.ReadMBs + d.WriteMBs), netMbps = snap.Nets.Sum(n => n.DownMbps + n.UpMbps);
        PushHistory(_diskTotalHistory, diskMBs);
        PushHistory(_netTotalHistory, netMbps);
        Summary("cpu", $"{snap.CpuPercent:0}", " %", string.Join("   ", new[] { snap.CpuFrequencyGHz > 0 ? $"{snap.CpuFrequencyGHz:0.00} GHz" : null,
            double.IsNaN(snap.CpuTempC) ? null : $"{snap.CpuTempC:0} °C", double.IsNaN(snap.CpuWatts) ? null : $"{snap.CpuWatts:0} W" }.Where(x => x != null)));
        Summary("mem", $"{snap.MemUsedGB:0.0}", $" / {snap.MemTotalGB:0.0} GB", $"{snap.MemPercent:0}%");
        Summary("disk", diskMBs >= 10 ? $"{diskMBs:0}" : $"{diskMBs:0.0}", " MB/s", string.Join("   ", new[] { snap.Disks.Count > 0 ? $"Active {snap.Disks.Max(d => d.ActivePercent):0}%" : null,
            snap.DriveHealth.Where(h => !double.IsNaN(h.TempC)).Select(h => h.TempC).DefaultIfEmpty(double.NaN).Max() is var hottest && !double.IsNaN(hottest) ? $"{hottest:0} °C" : null }.Where(x => x != null)));
        Summary("net", netMbps >= 10 ? $"{netMbps:0}" : $"{netMbps:0.0}", " Mbps", $"R {snap.Nets.Sum(n => n.DownMbps):0.#}  S {snap.Nets.Sum(n => n.UpMbps):0.#}");
        Summary("gpu", $"{snap.GpuPercent:0}", " %", string.Join("   ", new[] { double.IsNaN(snap.GpuTempC) ? null : $"{snap.GpuTempC:0} °C",
            double.IsNaN(snap.GpuWatts) ? null : $"{snap.GpuWatts:0} W" }.Where(x => x != null)));
        _summary["gpu"].Card.Visibility = snap.GpuAvailable ? Visibility.Visible : Visibility.Collapsed;
        SummaryStrip.Columns = snap.GpuAvailable ? 5 : 4;
        ShowThisPc(snap);

        StatusTotalsText.Text = string.Join("     ", new[]
        {
            $"v{Updater.Current}",
            Unless(snap.ThreadCount <= 0, () => $"Threads {snap.ThreadCount:N0}"),
            Unless(snap.HandleCount <= 0, () => $"Handles {snap.HandleCount:N0}"),
            Unless(snap.MemCachedGB <= 0, () => $"Cached {snap.MemCachedGB:0.0} GB"),
            Unless(snap.MemPagedPoolGB <= 0, () => $"Paged pool {snap.MemPagedPoolGB * 1024:0} MB"),
            $"Up time {(int)(snap.UptimeSeconds / 86400)}d {(int)(snap.UptimeSeconds % 86400 / 3600)}h",
        }.Where(t => t != null));

        LiveChart.RefreshAll();
    }

    private bool _livePaused;

    /// <summary>Pausing only freezes what's on screen: sampling, recording and alerts carry on underneath.</summary>
    private void PauseLive_Changed(object sender, RoutedEventArgs e)
    {
        _livePaused = PauseLiveToggle.IsChecked == true;
        LiveStateText.Text = _livePaused ? "Paused" : "● Updates every 1 s";
        LiveChart.SetPaused(_livePaused || WindowState == WindowState.Minimized);
    }

    /// <summary>The fastest fan of the graphics card, or of the rest of the PC, as "1,200"; null when none spins.</summary>
    private static string? Fan(ResourceSnapshot snap, bool gpu) =>
        snap.Fans.Where(f => f.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase) == gpu && f.Rpm > 0).Select(f => f.Rpm).DefaultIfEmpty().Max() is > 0 and var rpm
            ? $"{rpm:N0}" : null;

    private bool _hasBattery;

    /// <summary>A laptop's battery, as one more device at the end of the list.</summary>
    private void ShowBattery(ResourceSnapshot snap)
    {
        _hasBattery = snap.Battery != null;
        if (_historyApp == null) HistoryMetricBattery.IsEnabled = _hasBattery;
        if (snap.Battery is not { } b)
        {
            if (_battery != null) { RemoveDevice(_battery); _battery = null; }
            return;
        }
        _battery ??= AddDevice("battery", "Battery", "AccentMem", "AreaFillMem", "% Charge", autoScale: false);
        if (DeviceList.Children.IndexOf(_battery.Item) != DeviceList.Children.Count - 1) // after the GPU, which AddDevice puts it before
        {
            DeviceList.Children.Remove(_battery.Item);
            DeviceList.Children.Add(_battery.Item);
        }
        PushHistory(_battery.History, b.Percent);
        string state = b.Charging ? "charging" : b.PluggedIn ? "plugged in" : "on battery";
        string? left = !b.PluggedIn && !double.IsNaN(b.MinutesLeft) ? $"{(int)(b.MinutesLeft / 60)} h {(int)(b.MinutesLeft % 60)} min" : null;
        _battery.ItemValue.Text = $"{b.Percent:0}%  " + (left != null ? left + " left" : state);
        _battery.Subtitle.Text = state;
        _battery.Stat("Charge", $"{b.Percent:0}", "%");
        _battery.Stat("Rate", Unless(double.IsNaN(b.Watts), () => $"{b.Watts:0.0}"), "W");
        _battery.Stat("Time left", left);
        if (_source == null && _specs is { BatteryDesignWh: > 0 } s)
        {
            _battery.Spec("Capacity when new", $"{s.BatteryDesignWh:0.0} Wh");
            _battery.Spec("Capacity now", Unless(s.BatteryFullWh <= 0, () => $"{s.BatteryFullWh:0.0} Wh ({s.BatteryFullWh / s.BatteryDesignWh * 100:0}% of new)"));
            _battery.Spec("Charge cycles", Unless(s.BatteryCycles <= 0, () => s.BatteryCycles.ToString()));
        }
    }

    /// <summary>Switching PCs: the curves, disks, adapters and battery start over for the new one, and only this PC shows its parts.</summary>
    private void ResetLiveGraphs()
    {
        foreach (var d in new[] { _cpu, _mem, _gpu }) d.History.Clear();
        _cpuKernelHistory.Clear();
        foreach (var engine in _gpuEngineHistory.Values) engine.Clear();
        _gpuDedicatedHistory.Clear();
        _gpuSharedHistory.Clear();
        _diskTotalHistory.Clear();
        _netTotalHistory.Clear();
        _thisPcShown = "";
        foreach (var d in _disks.Values.Concat(_nets.Values)) RemoveDevice(d);
        if (_battery != null) RemoveDevice(_battery);
        _battery = null;
        _disks.Clear();
        _nets.Clear();
        _cpuThreadHistory.Clear();
        _cpuThreadTexts.Clear();
        CpuThreadsGrid.Children.Clear();
        foreach (var d in new[] { _cpu, _mem, _gpu }) d.SpecsGrid.Visibility = _source == null ? Visibility.Visible : Visibility.Collapsed;
        LiveChart.RefreshAll();
    }

    // Always sampled, so ticking "Per thread" shows the full history straight away. No glow on these:
    // an effect per mini chart costs far more than the curves themselves.
    private void AddCpuThreadGraph()
    {
        var history = new Queue<(DateTime Time, double Value)>();
        _cpuThreadHistory.Add(history);
        var chart = new LiveChart { Series = history, Margin = new Thickness(0, 20, 0, 0) }.Themed("AccentCpu", "AreaFillCpu"); // below the header, so the curve never runs through the text

        var name = new TextBlock { Text = $"CPU {_cpuThreadHistory.Count - 1}", FontSize = 10 };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var value = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold };
        _cpuThreadTexts.Add(value);
        var header = new DockPanel { Margin = new Thickness(6, 3, 6, 0), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(value, Dock.Right);
        header.Children.Add(value);
        header.Children.Add(name);

        var content = new Grid();
        content.Children.Add(chart);
        content.Children.Add(header);
        var cell = new Border { Child = content, Height = 76, Margin = new Thickness(3), BorderThickness = new Thickness(1), ClipToBounds = true };
        cell.SetResourceReference(Border.BorderBrushProperty, "Border");
        CpuThreadsGrid.Children.Add(cell);
        LayoutCpuThreads();
    }

    private void LayoutCpuThreads() =>
        CpuThreadsGrid.Columns = ThreadColumns(CpuThreadsGrid.Children.Count, (int)(CpuThreadsGrid.ActualWidth / 150));

    /// <summary>
    /// As many ~150px cells per row as fit, but only a count that divides the threads evenly, so every row
    /// is full (8 → 4×2, not 6+2). When nothing divides well (a prime count), balance the rows instead.
    /// </summary>
    internal static int ThreadColumns(int threads, int fit)
    {
        if (threads <= 0) return 1;
        int maxCols = Math.Clamp(fit, 1, threads);
        int cols = Enumerable.Range(1, maxCols).Last(c => threads % c == 0);
        if (cols * 2 > maxCols) return cols;
        int rows = (threads + maxCols - 1) / maxCols;
        return (threads + rows - 1) / rows;
    }

    private void ShowCpuThreads(bool perThread)
    {
        CpuOverallItem.IsChecked = !perThread;
        CpuPerThreadItem.IsChecked = perThread;
        CpuThreadsGrid.Visibility = perThread ? Visibility.Visible : Visibility.Collapsed;
        _cpu.Chart.Visibility = perThread ? Visibility.Collapsed : Visibility.Visible;
        _cpu.ChartCard.Height = perThread ? double.NaN : 250;
    }
}
