using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Sysoptimizer;

/// <summary>
/// Sysoptimizer's own notifications, drawn in the chosen theme instead of Windows' balloons (the user's choice, 07.11,
/// like Launchpad's): a card in the corner above the taskbar with the icon, the text and a button. It never takes the
/// focus, waits while a full-screen game or a presentation runs (or Focus assist says not now), stays while the pointer
/// is over it and leaves on its own after a while; a warning stays until it is closed, so an alert raised overnight is
/// still there in the morning. Clicking the card does what its button does; dragging it moves it.
/// </summary>
public sealed class Notice : Window
{
    private static readonly List<Notice> Open = new();
    private static readonly List<(string Key, string Title, string Body, bool Warning, string Action, Action OnAction)> Waiting = new();
    private static DispatcherTimer? _retry;
    private readonly DispatcherTimer _life;
    private readonly string _key;
    private readonly bool _stays;
    private bool _moved; // dragged by the user: it stays where it was put, out of the pile
    private bool _leaving;
    private readonly TextBlock _heading;

    /// <summary>Shows the notice now, or as soon as the user can be interrupted; the same text twice shows once.</summary>
    /// <param name="subject">A newer notice about the same subject takes the older one's place, so one alert doesn't fill the screen.</param>
    public static void Post(string title, string body, bool warning, string action, Action onAction, string? subject = null)
    {
        string key = subject ?? title + "\n" + body;
        if (subject != null)
        {
            Waiting.RemoveAll(w => w.Key == key);
            foreach (var old in Open.Where(n => n._key == key).ToList()) old.Leave();
        }
        else if (Waiting.Any(w => w.Key == key) || Open.Any(n => n._key == key)) return;
        Waiting.Add((key, title, body, warning, action, onAction));
        Pump();
    }

    private static void Pump()
    {
        while (Waiting.Count > 0 && CanInterrupt() && Open.Where(n => !n._moved).Sum(n => n.ActualHeight) + 200 < SystemParameters.WorkArea.Height) // 200: about one notice
        {
            var w = Waiting[0];
            Waiting.RemoveAt(0);
            new Notice(w.Key, w.Title, w.Body, w.Warning, w.Action, w.OnAction).Appear();
        }
        if (Waiting.Count > 0 && _retry is null)
        {
            _retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            _retry.Tick += (_, _) => { _retry!.Stop(); _retry = null; Pump(); };
            _retry.Start();
        }
    }

    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, [Out] int[] rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint nearest);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, [In, Out] int[] info);

    /// <summary>Not during a full-screen app, a presentation or quiet hours. Windows also says "busy" (2) with nothing full
    /// screen (26.12.2026: with only the desktop covering it), and then a notice would never come: that one
    /// counts only while the window in front covers its screen.</summary>
    private static bool CanInterrupt()
    {
        if (SHQueryUserNotificationState(out int state) != 0 || state == 5) return true;
        if (state is not (2 or 7)) return false;
        var front = GetForegroundWindow();
        GetWindowThreadProcessId(front, out uint owner);
        GetWindowThreadProcessId(GetShellWindow(), out uint shell);
        int[] window = new int[4], screen = new int[10];
        screen[0] = 40; // MONITORINFO: its size, the screen, the work area, flags
        return owner == shell || IsZoomed(front) || !GetWindowRect(front, window) || !GetMonitorInfo(MonitorFromWindow(front, 2), screen)
            || window[0] > screen[1] || window[1] > screen[2] || window[2] < screen[3] || window[3] < screen[4];
    }

    private Notice(string key, string title, string body, bool warning, string action, Action onAction)
    {
        _key = key;
        Title = title; // never drawn (no title bar): the name a screen reader finds the window by
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 380;
        FontSize = 13;
        SetResourceReference(FontFamilyProperty, "UiFont");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        var card = new Border
        {
            BorderThickness = new Thickness(1), Margin = new Thickness(10), ClipToBounds = false,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.45 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        card.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = new Image
        {
            Source = BitmapFrame.Create(new Uri("pack://application:,,,/app.ico")), Width = 36, Height = 36,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(14, 14, 12, 0),
        };
        grid.Children.Add(icon);

        var text = new StackPanel { Margin = new Thickness(0, 12, 10, 12) };
        Grid.SetColumn(text, 1);
        var top = new DockPanel();
        var close = new Button
        {
            Content = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, ToolTip = "Close",
            Padding = new Thickness(6), Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Top,
            Template = BareButton(),
        };
        close.SetResourceReference(ForegroundProperty, "TextSecondary");
        System.Windows.Automation.AutomationProperties.SetName(close, "Close");
        close.Click += (_, _) => Leave();
        DockPanel.SetDock(close, Dock.Right);
        top.Children.Add(close);
        var heading = new TextBlock { Text = title, FontSize = 14.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 6, 0) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, warning ? "StatusWarn" : "TextPrimary");
        top.Children.Add(heading);
        text.Children.Add(top);
        var said = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        said.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        text.Children.Add(said);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var primary = new Button { Content = action, Padding = new Thickness(16, 7, 16, 7) };
        primary.SetResourceReference(StyleProperty, "PrimaryButton");
        primary.Click += (_, _) => { onAction(); Leave(); };
        var later = new Button { Content = "Dismiss", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0) };
        later.Click += (_, _) => Leave();
        buttons.Children.Add(primary);
        buttons.Children.Add(later);
        text.Children.Add(buttons);
        grid.Children.Add(text);
        card.Child = grid;
        Content = card;

        // Dragged by any empty part (the buttons keep their own clicks); a press that didn't move is a click on the card.
        card.Cursor = Cursors.Hand;
        var from = new Point();
        bool dragged = false;
        card.MouseLeftButtonDown += (_, e) => { from = e.GetPosition(this); dragged = false; card.CaptureMouse(); };
        card.MouseMove += (_, e) =>
        {
            if (!card.IsMouseCaptured) return;
            var by = e.GetPosition(this) - from;
            if (!dragged && Math.Abs(by.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(by.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragged = _moved = true;
            Left += by.X;
            Top += by.Y;
            KeepOnScreen();
        };
        card.MouseLeftButtonUp += (_, _) =>
        {
            if (!card.IsMouseCaptured) return;
            card.ReleaseMouseCapture();
            if (dragged) { Place(); return; } // the others close the gap
            onAction();
            Leave();
        };
        _heading = heading;

        _life = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _stays = warning;
        _life.Tick += (_, _) => { if (!IsMouseOver) Leave(); };
        MouseLeave += (_, _) => { _life.Stop(); if (!_stays) _life.Start(); };
        SourceInitialized += (_, _) =>
        {
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW: never steals the focus from a game or a text being typed, and stays out of Alt+Tab
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x08000000 | 0x80);
        };
    }

    /// <summary>Just the content, so the close glyph doesn't get the boxed look of the app's buttons.</summary>
    private static ControlTemplate BareButton()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        return new ControlTemplate(typeof(Button)) { VisualTree = border };
    }

    private void Appear()
    {
        Open.Add(this);
        Left = -10000; Top = -10000;
        Show();
        Place();
        var slide = new DoubleAnimation(40, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        var shift = new TranslateTransform();
        ((FrameworkElement)Content).RenderTransform = shift;
        shift.BeginAnimation(TranslateTransform.XProperty, slide);
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        // a notice never takes the focus, so a screen reader would otherwise never know it came
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_heading, System.Windows.Automation.AutomationLiveSetting.Polite);
        System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(_heading)?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        if (!_stays) _life.Start();
    }

    /// <summary>Bottom right of the screen the taskbar is on, the newest at the bottom, the others above it.</summary>
    private static void Place()
    {
        var area = SystemParameters.WorkArea;
        double bottom = area.Bottom - 6;
        for (int i = Open.Count - 1; i >= 0; i--)
        {
            var n = Open[i];
            if (n._moved) continue;
            n.Left = area.Right - n.ActualWidth - 6;
            n.Top = bottom - n.ActualHeight;
            bottom = n.Top;
        }
    }

    /// <summary>A dragged notice stays inside the work area of the screen it is on.</summary>
    private void KeepOnScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int[] window = new int[4], screen = new int[10];
        screen[0] = 40;
        if (!GetWindowRect(hwnd, window) || !GetMonitorInfo(MonitorFromWindow(hwnd, 2), screen)) return;
        var dip = PresentationSource.FromVisual(this)!.CompositionTarget.TransformFromDevice;
        Left += Math.Max(screen[5] - window[0], Math.Min(0, screen[7] - window[2])) * dip.M11;
        Top += Math.Max(screen[6] - window[1], Math.Min(0, screen[8] - window[3])) * dip.M22;
    }

    private void Leave()
    {
        if (_leaving) return;
        _leaving = true;
        _life.Stop();
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) => { Close(); Open.Remove(this); Place(); Pump(); };
        BeginAnimation(OpacityProperty, fade);
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
