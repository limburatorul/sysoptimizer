using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Sysoptimizer;

/// <summary>
/// A live curve drawn the way Argus draws its charts: the curve is built once per sample, cached as a bitmap,
/// and between samples the compositor only slides that bitmap left — no per-frame geometry, no render loop.
/// Each point is shown <see cref="DisplayDelay"/> late, so the newest sample enters from just past the right
/// edge and the curve scrolls without a gap until the next one arrives. With no new sample for a few seconds
/// (the PC being watched went quiet) the curve stops instead of drifting off. The grid stays put; only the
/// curve moves.
/// </summary>
public sealed class LiveChart : FrameworkElement
{
    /// <summary>How much time the charts span — the "Show last" pills.</summary>
    public static int WindowSeconds
    {
        get => _windowSeconds;
        set { _windowSeconds = value; RefreshAll(); }
    }
    private static int _windowSeconds = 60;
    private const double DisplayDelay = 1.0; // one sampling interval
    private const double CoastSeconds = 3;   // how long a curve keeps sliding with no new sample

    private static readonly HashSet<LiveChart> Shown = new();
    private static bool _paused;

    /// <summary>Stops every chart's motion (window minimized, live updates paused); WPF would otherwise keep composing frames for nothing.</summary>
    public static void SetPaused(bool paused)
    {
        if (paused == _paused) return;
        _paused = paused;
        RefreshAll();
    }

    /// <summary>After each sample: every chart on screen rebuilds its curve; the hidden ones wait until they show.</summary>
    public static void RefreshAll()
    {
        foreach (var chart in Shown) chart.Refresh();
    }

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(LiveChart),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, (d, _) => ((LiveChart)d).StyleChanged()));
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(LiveChart),
        new FrameworkPropertyMetadata(null, (d, _) => ((LiveChart)d).StyleChanged()));
    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(LiveChart),
        new FrameworkPropertyMetadata(1.5, (d, _) => ((LiveChart)d).StyleChanged()));
    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(nameof(GridBrush), typeof(Brush), typeof(LiveChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty GlowProperty = DependencyProperty.Register(nameof(Glow), typeof(Effect), typeof(LiveChart),
        new FrameworkPropertyMetadata(null, (d, e) => ((LiveChart)d)._strip.Effect = (Effect?)e.NewValue));

    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public Effect? Glow { get => (Effect?)GetValue(GlowProperty); set => SetValue(GlowProperty, value); }

    /// <summary>The readings, oldest first; several charts may share one (a device's preview and its big chart).</summary>
    public required Queue<(DateTime Time, double Value)> Series { get; init; }
    /// <summary>A second reading on the same scale, drawn dashed — the CPU's kernel time.</summary>
    public Queue<(DateTime Time, double Value)>? Overlay { get; init; }
    /// <summary>Scaled to the visible peak (MB/s, Mbps, ms) instead of 0–100%.</summary>
    public bool AutoScale { get; init; }
    /// <summary>A faint grid: quarters across, sixths along.</summary>
    public bool ShowGrid { get; init; }
    /// <summary>Where the scale's top is written ("100%", "12.5"), outside the plot like Argus' charts.</summary>
    public TextBlock? ScaleText { get; init; }
    public string Unit { get; init; } = "%";

    private readonly Strip _strip;
    private readonly TranslateTransform _shift = new();

    public LiveChart()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
        _strip = new Strip { RenderTransform = _shift, CacheMode = new BitmapCache() };
        AddVisualChild(_strip);
        StyleChanged();
        IsVisibleChanged += (_, _) => Refresh(); // a hidden chart isn't rebuilt each sample: catch up when it shows
        Loaded += (_, _) => { Shown.Add(this); Refresh(); };
        Unloaded += (_, _) => { Shown.Remove(this); StopMotion(); };
        SizeChanged += (_, _) => Refresh();
    }

    /// <summary>Draws themselves from a theme's resources, so a theme swap repaints existing charts.</summary>
    public LiveChart Themed(string strokeKey, string? fillKey, string? glowKey = null, bool themedStroke = true)
    {
        if (themedStroke) SetResourceReference(StrokeThicknessProperty, "GraphStroke");
        SetResourceReference(StrokeProperty, strokeKey);
        if (fillKey != null) SetResourceReference(FillProperty, fillKey);
        if (glowKey != null) SetResourceReference(GlowProperty, glowKey);
        SetResourceReference(GridBrushProperty, "TextSecondary");
        return this;
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _strip;
    protected override Size MeasureOverride(Size availableSize)
    {
        _strip.Measure(availableSize);
        return default; // takes whatever its cell gives it
    }
    protected override Size ArrangeOverride(Size finalSize)
    {
        _strip.Arrange(new Rect(finalSize));
        return finalSize;
    }

    private void StyleChanged()
    {
        _strip.Pen = new Pen(Stroke, StrokeThickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        _strip.Pen.Freeze();
        _strip.Dashed = new Pen(Stroke, Math.Max(1, StrokeThickness * 0.75)) { DashStyle = new DashStyle(new double[] { 2, 2 }, 0), LineJoin = PenLineJoin.Round };
        _strip.Dashed.Freeze();
        _strip.Fill = Fill;
        _strip.InvalidateVisual();
    }

    /// <summary>A new sample (or a new size, window or pause state): rebuild the curve once and set it sliding.</summary>
    public void Refresh()
    {
        if (!IsLoaded) return;
        if (!IsVisible) { StopMotion(); return; }
        double width = ActualWidth, height = ActualHeight;
        double pps = width / WindowSeconds;
        var shownAt = DateTime.UtcNow.AddSeconds(-DisplayDelay);
        var points = Visible(Series, shownAt, width, pps);

        double max = AutoScale ? Math.Max(1, points.Where(p => p.X >= 0).Select(p => p.Value).DefaultIfEmpty().Max()) : 100;
        if (ScaleText != null) ScaleText.Text = AutoScale ? max.ToString(max < 10 ? "0.#" : "0", CultureInfo.CurrentCulture) + Unit : $"100{Unit}";

        StopMotion();
        if (points.Count < 2 || width <= 0 || height <= 0) { _strip.Set(null, null, null, double.NaN); return; }
        var (line, area) = Curve(points, height, max, withArea: true);
        var overlay = Overlay != null && Visible(Overlay, shownAt, width, pps) is { Count: >= 2 } o ? Curve(o, height, max, withArea: false).Line : null;
        // Where the recording begins mid-chart (just after launch, or on a longer window) the curve rises out of
        // nothing over a few dozen pixels instead of starting at a hard vertical wall.
        _strip.Set(line, area, overlay, points[0].X > 1 ? points[0].X : double.NaN);

        if (_paused) return;
        // Argus' power-saving pacing: a frame only when the curve has moved a whole physical pixel. A minute across
        // ~750 px is ~13 frames a second instead of the display's 60–144, and the small previews barely need 2.
        var motion = new DoubleAnimation(0, -pps * CoastSeconds, TimeSpan.FromSeconds(CoastSeconds)) { FillBehavior = FillBehavior.HoldEnd };
        Timeline.SetDesiredFrameRate(motion, Math.Clamp((int)Math.Ceiling(pps * VisualTreeHelper.GetDpi(this).DpiScaleX), 2, 60));
        _shift.BeginAnimation(TranslateTransform.XProperty, motion);
    }

    /// <summary>The readings inside the window as x positions, plus the one just past its left edge so the oldest segment slides out under the clip.</summary>
    private static List<(double X, double Value)> Visible(Queue<(DateTime Time, double Value)> series, DateTime shownAt, double width, double pps)
    {
        var windowStart = shownAt.AddSeconds(-WindowSeconds);
        var points = new List<(double X, double Value)>(series.Count);
        foreach (var (time, value) in series)
        {
            if (time < windowStart && points.Count > 0) points.Clear();
            points.Add((width - (shownAt - time).TotalSeconds * pps, value));
        }
        return points;
    }

    /// <summary>
    /// Each segment a cubic Bezier with its control points at the segment's horizontal middle, at its own end's
    /// height: flat at every sample and never outside the two points it joins (a Catmull-Rom spline dips past lows).
    /// </summary>
    private static (Geometry Line, Geometry? Area) Curve(List<(double X, double Value)> points, double height, double max, bool withArea)
    {
        double YOf(double v) => height - Math.Clamp(v, 0, max) / max * height;
        var line = new StreamGeometry();
        var area = withArea ? new StreamGeometry() : null;
        using (var l = line.Open())
        using (var a = area?.Open())
        {
            var p0 = new Point(points[0].X, YOf(points[0].Value));
            l.BeginFigure(p0, false, false);
            a?.BeginFigure(new Point(p0.X, height), true, true);
            a?.LineTo(p0, false, false);
            for (int i = 1; i < points.Count; i++)
            {
                var p1 = new Point(points[i].X, YOf(points[i].Value));
                double midX = (p0.X + p1.X) / 2;
                l.BezierTo(new Point(midX, p0.Y), new Point(midX, p1.Y), p1, true, true);
                a?.BezierTo(new Point(midX, p0.Y), new Point(midX, p1.Y), p1, false, true);
                p0 = p1;
            }
            a?.LineTo(new Point(p0.X, height), false, false);
        }
        line.Freeze();
        area?.Freeze();
        return (line, area);
    }

    private void StopMotion()
    {
        _shift.BeginAnimation(TranslateTransform.XProperty, null);
        _shift.X = 0;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!ShowGrid || ActualHeight <= 0) return;
        double width = ActualWidth, height = ActualHeight;
        var pen = new Pen(GridBrush, 1);
        dc.PushOpacity(0.12);
        for (int i = 1; i < 4; i++) Line(dc, pen, new Point(0, height * i / 4), new Point(width, height * i / 4));
        for (int i = 1; i < 6; i++) Line(dc, pen, new Point(width * i / 6, 0), new Point(width * i / 6, height));
        dc.Pop();
    }

    // Crisp 1 px grid lines: snapped to the middle of a device pixel.
    private void Line(DrawingContext dc, Pen pen, Point a, Point b)
    {
        double half = 0.5 / VisualTreeHelper.GetDpi(this).DpiScaleX;
        var snap = new GuidelineSet(new[] { a.X + half }, new[] { a.Y + half });
        dc.PushGuidelineSet(snap);
        dc.DrawLine(pen, a, b);
        dc.Pop();
    }

    /// <summary>The curve itself: what the compositor caches and slides.</summary>
    private sealed class Strip : FrameworkElement
    {
        public Pen? Pen, Dashed;
        public Brush? Fill;
        private Geometry? _line, _area, _overlay;
        private readonly LinearGradientBrush _fadeIn = new() { MappingMode = BrushMappingMode.Absolute, GradientStops = { new(Colors.Transparent, 0), new(Colors.Black, 1) } };

        public void Set(Geometry? line, Geometry? area, Geometry? overlay, double fadeFrom)
        {
            (_line, _area, _overlay) = (line, area, overlay);
            if (double.IsNaN(fadeFrom)) OpacityMask = null;
            else
            {
                _fadeIn.StartPoint = new Point(fadeFrom, 0);
                _fadeIn.EndPoint = new Point(fadeFrom + 36, 0);
                OpacityMask = _fadeIn;
            }
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_area != null && Fill != null) dc.DrawGeometry(Fill, null, _area);
            if (_overlay != null && Dashed != null) dc.DrawGeometry(null, Dashed, _overlay);
            if (_line != null && Pen != null) dc.DrawGeometry(null, Pen, _line);
        }
    }
}
