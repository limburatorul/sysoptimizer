using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Sysoptimizer.Services;

namespace Sysoptimizer;

/// <summary>
/// A fan curve to shape by hand: temperature across (20–100 °C), speed up (0–100%). Drag a point to move it,
/// double-click empty space to add one, right-click a point to remove it (two stay at least). Shift keeps a
/// dragged point at its temperature, Ctrl at its speed. Right-click opens a menu: add a point there, or remove the one
/// under the mouse (two stay at least). The dot shows where the fans are now.
/// </summary>
public sealed class CurveEditor : FrameworkElement
{
    private const double MinTemp = 20, MaxTemp = 100, PadLeft = 34, PadBottom = 20, PadTop = 8, PadRight = 10;

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<FanPoint>), typeof(CurveEditor),
        new FrameworkPropertyMetadata(Array.Empty<FanPoint>(), FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty LiveTempProperty = DependencyProperty.Register(nameof(LiveTemp), typeof(double), typeof(CurveEditor),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LiveOutputProperty = DependencyProperty.Register(nameof(LiveOutput), typeof(double), typeof(CurveEditor),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<FanPoint> Points { get => (IReadOnlyList<FanPoint>)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public double LiveTemp { get => (double)GetValue(LiveTempProperty); set => SetValue(LiveTempProperty, value); }
    public double LiveOutput { get => (double)GetValue(LiveOutputProperty); set => SetValue(LiveOutputProperty, value); }

    private int _dragging = -1;
    private FanPoint? _dragStart;

    public CurveEditor()
    {
        Focusable = false;
        Cursor = Cursors.Cross;
        ToolTip = "Drag a point · double-click to add one · right-click to add or remove one · Shift: keep its temperature · Ctrl: keep its speed";
    }

    private Rect Plot => new(PadLeft, PadTop, Math.Max(1, ActualWidth - PadLeft - PadRight), Math.Max(1, ActualHeight - PadTop - PadBottom));
    private Point ToScreen(FanPoint p) => new(Plot.Left + (p.TempC - MinTemp) / (MaxTemp - MinTemp) * Plot.Width, Plot.Bottom - p.Percent / 100 * Plot.Height);
    private FanPoint FromScreen(Point s) => new(
        Math.Round(Math.Clamp(MinTemp + (s.X - Plot.Left) / Plot.Width * (MaxTemp - MinTemp), MinTemp, MaxTemp)),
        Math.Round(Math.Clamp((Plot.Bottom - s.Y) / Plot.Height * 100, 0, 100)));

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    protected override void OnRender(DrawingContext dc)
    {
        var plot = Plot;
        var grid = new Pen(Res("Border", Brushes.Gray), 1);
        var text = Res("TextSecondary", Brushes.Gray);
        var accent = Res("Accent", Brushes.DodgerBlue);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // the whole area takes the mouse
        FormattedText Label(string s) => new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, text, dpi);
        for (int t = 20; t <= 100; t += 10)
        {
            double x = plot.Left + (t - MinTemp) / (MaxTemp - MinTemp) * plot.Width;
            dc.DrawLine(grid, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var label = Label($"{t}°");
            dc.DrawText(label, new Point(x - label.Width / 2, plot.Bottom + 4));
        }
        for (int p = 0; p <= 100; p += 25)
        {
            double y = plot.Bottom - p / 100.0 * plot.Height;
            dc.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Label($"{p}%");
            dc.DrawText(label, new Point(plot.Left - label.Width - 6, y - label.Height / 2));
        }

        var points = Points.OrderBy(p => p.TempC).ToList();
        if (points.Count == 0) return;
        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(new Point(plot.Left, ToScreen(points[0]).Y), false, false);
            foreach (var p in points) g.LineTo(ToScreen(p), true, true);
            g.LineTo(new Point(plot.Right, ToScreen(points[^1]).Y), true, true);
        }
        line.Freeze();
        dc.DrawGeometry(null, new Pen(accent, 2), line);
        var surface = Res("Surface", Brushes.White);
        foreach (var p in points) dc.DrawEllipse(surface, new Pen(accent, 2), ToScreen(p), 5, 5);

        if (!double.IsNaN(LiveTemp) && !double.IsNaN(LiveOutput))
        {
            var now = ToScreen(new FanPoint(Math.Clamp(LiveTemp, MinTemp, MaxTemp), LiveOutput));
            dc.DrawLine(new Pen(accent, 1) { DashStyle = DashStyles.Dash }, new Point(now.X, plot.Top), new Point(now.X, plot.Bottom));
            dc.DrawEllipse(accent, null, now, 4, 4);
        }
    }

    private int Hit(Point at)
    {
        var points = Points.OrderBy(p => p.TempC).ToList();
        for (int i = 0; i < points.Count; i++)
            if ((ToScreen(points[i]) - at).Length <= 8) return i;
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var at = e.GetPosition(this);
        if (e.ClickCount == 2 && Hit(at) < 0)
        {
            Points = Points.Append(FromScreen(at)).OrderBy(p => p.TempC).ToList();
            e.Handled = true;
            return;
        }
        _dragging = Hit(at);
        if (_dragging < 0) return;
        _dragStart = Points.OrderBy(p => p.TempC).ElementAt(_dragging);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragging < 0 || _dragStart is not { } start)
        {
            Cursor = Hit(e.GetPosition(this)) >= 0 ? Cursors.Hand : Cursors.Cross; // a point says it can be taken
            return;
        }
        var moved = FromScreen(e.GetPosition(this));
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) moved = moved with { TempC = start.TempC };
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) moved = moved with { Percent = start.Percent };
        var points = Points.OrderBy(p => p.TempC).ToList();
        // A point stays between its neighbours: the curve never folds back on itself.
        double low = _dragging > 0 ? points[_dragging - 1].TempC + 1 : MinTemp, high = _dragging < points.Count - 1 ? points[_dragging + 1].TempC - 1 : MaxTemp;
        points[_dragging] = moved with { TempC = Math.Clamp(moved.TempC, low, Math.Max(low, high)) };
        Points = points;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _dragging = -1;
        _dragStart = null;
        ReleaseMouseCapture();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var at = e.GetPosition(this);
        int hit = Hit(at);
        var add = new System.Windows.Controls.MenuItem { Header = "Add a point here", IsEnabled = hit < 0 };
        add.Click += (_, _) => Points = Points.Append(FromScreen(at)).OrderBy(p => p.TempC).ToList();
        var remove = new System.Windows.Controls.MenuItem { Header = "Remove this point", IsEnabled = hit >= 0 && Points.Count > 2,
            ToolTip = Points.Count <= 2 ? "A curve keeps two points at least" : null };
        remove.Click += (_, _) =>
        {
            var points = Points.OrderBy(p => p.TempC).ToList();
            points.RemoveAt(hit);
            Points = points;
        };
        new System.Windows.Controls.ContextMenu { Items = { add, remove }, PlacementTarget = this, IsOpen = true };
        e.Handled = true;
    }
}
