using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Puts a theme on the whole app while it runs. App.xaml holds one brush per key in its Light and Default theme dictionaries; applying a
/// theme changes the colour inside each brush, so every control already showing one repaints at once, and the next window, dialog or flyout
/// that opens reads the same values. The High Contrast dictionary is never touched: Windows owns those colours.
/// </summary>
internal static class ThemeEngine
{
    /// <summary>The theme in use. The default dark theme until the first <see cref="Apply"/>.</summary>
    public static AppTheme Current { get; private set; } = ThemeCatalog.DefaultDark;

    /// <summary>True while <see cref="Apply"/> is running, so listeners to ActualThemeChanged can ignore the polarity flip it makes.</summary>
    public static bool Applying { get; private set; }

    /// <summary>
    /// What colours that are chosen in code (log cards, status dots) should use: the theme in use, or, while Windows High Contrast is on, one
    /// built from the person's own system colours so those code-chosen colours follow them too.
    /// </summary>
    public static AppTheme Effective => SystemUi.HighContrast ? HighContrastTheme() : Current;

    private static AppTheme HighContrastTheme()
    {
        static ThemeColor System(Windows.UI.ViewManagement.UIColorType type, Windows.UI.Color fallback)
        {
            var colour = SystemUi.Color(type, fallback);
            return new ThemeColor(255, colour.R, colour.G, colour.B);
        }
        var background = System(Windows.UI.ViewManagement.UIColorType.Background, Colors.Black);
        var foreground = System(Windows.UI.ViewManagement.UIColorType.Foreground, Colors.White);
        var accent = System(Windows.UI.ViewManagement.UIColorType.Accent, Colors.Yellow);
        var raised = background.Mix(foreground, 0.15).Hex;
        var pressed = background.Mix(foreground, 0.3).Hex;
        string bg = background.Hex, fg = foreground.Hex;
        return AppTheme.Build("high-contrast", "High contrast", "", background.Luminance > 0.5, ThemeGroup.Dark,
            bg, bg, bg, bg, raised, raised, pressed, bg, fg,
            fg, fg, fg, accent.Hex, accent.Hex, bg,
            fg, fg, fg, fg, fg, fg, fg);
    }

    /// <summary>Raised on the UI thread once the new colours are in place.</summary>
    public static event Action<AppTheme>? Changed;

    /// <summary>
    /// Makes <paramref name="theme"/> the app's theme. With a <paramref name="root"/>, its RequestedTheme follows the theme's kind too, which
    /// is what makes stock controls pick their light or dark parts. Without one (at startup, before any window exists) only the resources change.
    /// </summary>
    public static void Apply(AppTheme theme, FrameworkElement? root)
    {
        Applying = true;
        try
        {
            Current = theme;
            Recolour(theme);
            if (root is not null)
            {
                var target = theme.IsLight ? ElementTheme.Light : ElementTheme.Dark;
                if (root.RequestedTheme == target)
                {
                    // Same kind as before, e.g. one dark theme to another. Nothing would re-read colours that are held as Color values, glass
                    // tints or visual-state setters, so the root flips to the other kind and straight back within this one tick: no frame is drawn between.
                    root.RequestedTheme = target == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
                }
                root.RequestedTheme = target;
            }
            OutputPalette.Refresh();
        }
        finally { Applying = false; }
        Changed?.Invoke(theme);
    }

    /// <summary>The colour of a window-wide resource, as a WinUI colour.</summary>
    public static Windows.UI.Color ToColor(ThemeColor color) => ColorHelper.FromArgb(color.A, color.R, color.G, color.B);

    private static void Recolour(AppTheme theme)
    {
        var dictionaries = Application.Current.Resources.ThemeDictionaries;
        var values = ThemeResourceMap.For(theme);
        foreach (var name in new[] { "Default", "Light" })
        {
            if (!(dictionaries.TryGetValue(name, out var found) && found is ResourceDictionary dictionary))
            {
                dictionary = new ResourceDictionary();
                dictionaries[name] = dictionary;
            }
            foreach (var (key, color, kind) in values)
            {
                var value = ToColor(color);
                if (dictionary.TryGetValue(key, out var existing))
                {
                    if (existing is SolidColorBrush brush) { brush.Color = value; continue; }
                    if (existing is Windows.UI.Color) { dictionary[key] = value; continue; }
                }
                dictionary[key] = kind == ResourceKind.Brush ? new SolidColorBrush(value) : value;
            }
        }
    }
}
