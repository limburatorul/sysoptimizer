using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Sysoptimizer;

/// <summary>
/// Mica backdrop and a title bar in the light or dark appearance, shared by every window. In the Classic look a
/// window instead wears a Vista frame drawn by WPF (the VistaWindow style in Styles/Classic.xaml).
/// </summary>
public static class WindowGlass
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_MAINWINDOW = 2; // Mica

    public static void EnableMica(Window window)
    {
        var hwndSource = (HwndSource)PresentationSource.FromVisual(window)!;

        // The compositor's own background is opaque black by default: without this, every partial-alpha
        // pixel composes over black before it ever reaches DWM.
        hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;

        // The Vista frame's own caption buttons
        window.CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => SystemCommands.CloseWindow(window)));
        window.CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, (_, _) => SystemCommands.MinimizeWindow(window)));
        window.CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (_, _) =>
        {
            if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
            else SystemCommands.MaximizeWindow(window);
        }));
        // Classic's frame, when that look is in use; with any other the key is missing and the window keeps its own
        window.SetResourceReference(FrameworkElement.StyleProperty, "VistaWindow");

        ApplyChrome(window);
    }

    /// <summary>The title bar and backdrop in the appearance in use; re-run when it changes.</summary>
    public static void ApplyChrome(Window window)
    {
        if (PresentationSource.FromVisual(window) is not HwndSource source) return;
        IntPtr hwnd = source.Handle;
        bool classic = ThemeManager.IsClassic;

        // Mica: the quiet, desktop-tinted material Windows 11 uses for app backgrounds, the nearest thing to a Mac
        // sidebar's vibrancy. The sidebar is transparent over it; the content sits on an opaque surface.
        // Classic paints every pixel itself, so it takes neither.
        // Leaving Classic takes its WindowChrome away, and WPF then paints the compositor's background white
        // (SystemColors.WindowColor): set it clear again, or the sidebar shows white instead of Mica.
        if (!classic) source.CompositionTarget.BackgroundColor = Colors.Transparent;
        int extend = classic ? 0 : -1;
        var margins = new Margins { Left = extend, Right = extend, Top = extend, Bottom = extend };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
        int backdrop = classic ? DWMSBT_NONE : DWMSBT_MAINWINDOW;
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
        int dark = ThemeManager.IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        // Text drawn on whole pixels, as Vista drew it
        if (classic) TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
        else window.ClearValue(TextOptions.TextFormattingModeProperty);
    }
}
