using System.Windows;
using Microsoft.Win32;

namespace Sysoptimizer;

/// <summary>
/// Light or dark, like a Mac app: Automatic follows Windows' app mode (and changes with it), or one is chosen in
/// Settings. Every palette defines the same keys, so swapping the one in use repaints every window live.
/// Classic adds its own controls (Styles/Classic.xaml) over the shared ones, and a Vista frame (WindowGlass).
/// </summary>
public static class ThemeManager
{
    private const string RegistryPath = @"Software\Sysoptimizer";
    public static readonly string[] Appearances = { "Automatic", "Light", "Dark", "Classic" };

    public static string Appearance { get; private set; } = "Automatic";
    public static bool IsDark { get; private set; }
    public static bool IsClassic => Appearance == "Classic";
    public static event Action? ThemeChanged;

    public static void LoadSaved()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
        Apply(key?.GetValue("Appearance") as string ?? "Automatic", save: false);
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General && Appearance == "Automatic")
                System.Windows.Application.Current.Dispatcher.BeginInvoke(() => Apply("Automatic", save: false));
        };
    }

    public static void Apply(string appearance, bool save = true)
    {
        Appearance = Appearances.Contains(appearance) ? appearance : "Automatic";
        bool dark = Appearance switch { "Light" or "Classic" => false, "Dark" => true, _ => WindowsIsDark() };
        if (save)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue("Appearance", Appearance, RegistryValueKind.String);
        }
        string palette = IsClassic ? "Classic" : dark ? "Dark" : "Light";
        if (palette == _palette) return;
        _palette = palette;
        IsDark = dark;

        var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
        var dictionary = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{palette}.xaml", UriKind.Absolute) };
        int existing = merged.ToList().FindIndex(d => d.Source?.OriginalString.Contains("Themes/") == true);
        if (existing >= 0) merged[existing] = dictionary; else merged.Insert(0, dictionary);
        // Classic's controls go on top of the shared ones, so its keys win; the other looks take them off again
        var classic = merged.FirstOrDefault(d => d.Source?.OriginalString.Contains("Styles/Classic") == true);
        if (IsClassic && classic == null) merged.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Styles/Classic.xaml", UriKind.Absolute) });
        else if (!IsClassic && classic != null) merged.Remove(classic);
        ThemeChanged?.Invoke();
    }

    private static string? _palette;

    /// <summary>Windows' own setting for apps (Settings → Personalization → Colors → "Choose your app mode").</summary>
    private static bool WindowsIsDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
}
