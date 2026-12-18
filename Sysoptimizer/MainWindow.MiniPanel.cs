using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Sysoptimizer.Models;

namespace Sysoptimizer;

/// <summary>
/// The mini panel: a small window over every other, with the CPU, the graphics card, memory and the network,
/// as TrafficMonitor's. Dragged where you like (it remembers), and it can let clicks pass through to what's under it.
/// </summary>
public partial class MainWindow
{
    private const string MiniKey = @"Software\Sysoptimizer\MiniPanel";
    private Window? _mini;
    private TextBlock? _miniCpu, _miniGpu, _miniMem, _miniNet;

    private void InitMiniPanel()
    {
        using var key = Registry.CurrentUser.OpenSubKey(MiniKey);
        MiniPanelClickThroughBox.IsChecked = key?.GetValue("ClickThrough") is 1;
        if (key?.GetValue("On") is 1) SetMiniPanel(true);
    }

    private void MiniPanel_Click(object sender, RoutedEventArgs e) => SetMiniPanel(MiniPanelBox.IsChecked == true);

    private void MiniPanelClickThrough_Click(object sender, RoutedEventArgs e)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(MiniKey)) key.SetValue("ClickThrough", MiniPanelClickThroughBox.IsChecked == true ? 1 : 0, RegistryValueKind.DWord);
        if (_mini != null) ClickThrough(_mini, MiniPanelClickThroughBox.IsChecked == true);
    }

    private void SetMiniPanel(bool on)
    {
        MiniPanelBox.IsChecked = on;
        using (var key = Registry.CurrentUser.CreateSubKey(MiniKey)) key.SetValue("On", on ? 1 : 0, RegistryValueKind.DWord);
        if (!on) { _mini?.Close(); return; }
        if (_mini != null) return;

        TextBlock Line() { var t = new TextBlock { Margin = new Thickness(0, 1, 0, 1) }; t.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary"); return t; }
        (_miniCpu, _miniGpu, _miniMem, _miniNet) = (Line(), Line(), Line(), Line());
        var card = new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 12, 8), BorderThickness = new Thickness(1), Opacity = 0.94,
            Child = new StackPanel { Children = { _miniCpu, _miniGpu, _miniMem, _miniNet } },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        using var key2 = Registry.CurrentUser.OpenSubKey(MiniKey);
        var area = SystemParameters.WorkArea;
        _mini = new Window
        {
            Title = "Sysoptimizer mini panel", WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            Topmost = true, ShowInTaskbar = false, ShowActivated = false, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight,
            FontSize = 12, Content = card, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = key2?.GetValue("Left") is int l ? l : area.Right - 200, Top = key2?.GetValue("Top") is int t ? t : area.Bottom - 110,
        };
        _mini.SetResourceReference(Window.FontFamilyProperty, "UiFont");
        _mini.MouseLeftButtonDown += (_, _) => _mini.DragMove();
        _mini.LocationChanged += (_, _) =>
        {
            using var key = Registry.CurrentUser.CreateSubKey(MiniKey);
            key.SetValue("Left", (int)_mini.Left, RegistryValueKind.DWord);
            key.SetValue("Top", (int)_mini.Top, RegistryValueKind.DWord);
        };
        _mini.MouseRightButtonUp += (_, _) => SetMiniPanel(false);
        _mini.ToolTip = "Drag it where you like. Right-click hides it.";
        _mini.SourceInitialized += (_, _) =>
        {
            // Out of Alt+Tab, never takes the focus; and back on screen if the monitor it was on is gone.
            var hwnd = new WindowInteropHelper(_mini).Handle;
            SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | WsExToolWindow | WsExNoActivate);
            ClickThrough(_mini, MiniPanelClickThroughBox.IsChecked == true);
            if (_mini.Left < SystemParameters.VirtualScreenLeft || _mini.Left > SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 40
                || _mini.Top < SystemParameters.VirtualScreenTop || _mini.Top > SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40)
                (_mini.Left, _mini.Top) = (area.Right - 200, area.Bottom - 110);
        };
        _mini.Closed += (_, _) => _mini = null;
        if (_localSnap != null) ShowMiniPanel(_localSnap);
        _mini.Show();
    }

    private void ShowMiniPanel(ResourceSnapshot s)
    {
        if (_mini == null) return;
        static string T(double c) => double.IsNaN(c) ? "" : $" · {c:0} °C";
        _miniCpu!.Text = $"CPU  {s.CpuPercent:0}%{T(s.CpuTempC)}";
        _miniGpu!.Text = s.GpuAvailable ? $"GPU  {s.GpuPercent:0}%{T(s.GpuTempC)}" : "GPU  —";
        _miniMem!.Text = $"RAM  {s.MemPercent:0}% · {s.MemUsedGB:0.0} GB";
        _miniNet!.Text = $"NET  ↓ {Rate(s.Nets.Sum(n => n.DownMbps))}  ↑ {Rate(s.Nets.Sum(n => n.UpMbps))}";
    }

    private static string Rate(double mbps) => mbps >= 100 ? $"{mbps:0} Mb/s" : mbps >= 1 ? $"{mbps:0.0} Mb/s" : $"{mbps * 1000:0} kb/s";

    private static void ClickThrough(Window window, bool on)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        int style = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, on ? style | WsExTransparent : style & ~WsExTransparent);
    }

    private const int GwlExStyle = -20, WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint hwnd, int index, int value);
}
