using System.Windows;
using Microsoft.Win32;

namespace Sysoptimizer;

/// <summary>
/// Light or dark, like a Mac app: Automatic follows Windows' app mode (and changes with it), or one is chosen in
/// Settings. Both dictionaries define the same keys, so swapping the one in use repaints every window live.
/// </summary>
public static class ThemeManager
{
    private const string RegistryPath = @"Software\Sysoptimizer";
    public static readonly string[] Appearances = { "Automatic", "Light", "Dark" };

    public static string Appearance { get; private set; } = "Automatic";
    public static bool IsDark { get; private set; }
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
        bool dark = Appearance switch { "Light" => false, "Dark" => true, _ => WindowsIsDark() };
        if (save)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            key.SetValue("Appearance", Appearance, RegistryValueKind.String);
        }
        if (dark == IsDark && _loaded) return;
        _loaded = true;
        IsDark = dark;

        var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
        var dictionary = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Absolute) };
        int existing = merged.ToList().FindIndex(d => d.Source?.OriginalString.Contains("Themes/") == true);
        if (existing >= 0) merged[existing] = dictionary; else merged.Insert(0, dictionary);
        ThemeChanged?.Invoke();
    }

    private static bool _loaded;

    /// <summary>Windows' own setting for apps (Settings → Personalization → Colors → "Choose your app mode").</summary>
    private static bool WindowsIsDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
}
