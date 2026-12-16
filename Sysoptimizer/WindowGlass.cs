using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Sysoptimizer;

/// <summary>Mica backdrop and a title bar in the light or dark appearance, shared by every window.</summary>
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
    private const int DWMSBT_MAINWINDOW = 2; // Mica

    public static void EnableMica(Window window)
    {
        var hwndSource = (HwndSource)PresentationSource.FromVisual(window)!;
        IntPtr hwnd = hwndSource.Handle;

        // The compositor's own background is opaque black by default: without this, every partial-alpha
        // pixel composes over black before it ever reaches DWM.
        hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;

        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);

        // Mica: the quiet, desktop-tinted material Windows 11 uses for app backgrounds, the nearest thing to a Mac
        // sidebar's vibrancy. The sidebar is transparent over it; the content sits on an opaque surface.
        int backdrop = DWMSBT_MAINWINDOW;
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

        ApplyChrome(window);
    }

    /// <summary>The title bar and Mica in the appearance in use (Windows 11); re-run when it changes.</summary>
    public static void ApplyChrome(Window window)
    {
        if (PresentationSource.FromVisual(window) is not HwndSource source) return;
        int dark = ThemeManager.IsDark ? 1 : 0;
        DwmSetWindowAttribute(source.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }
}
