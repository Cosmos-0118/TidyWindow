using System.Runtime.InteropServices;
using Windows.UI.ViewManagement;

namespace TidyWindow.Next.Desktop;

internal sealed partial class AppearanceSettings
{
    /// <summary>
    /// Whether Windows is using its light mode. When Windows will not say, dark is assumed, which is also what a window that follows it
    /// would most often be showing.
    /// </summary>
    public static bool SystemIsLight(UISettings? systemColors)
    {
        if (systemColors is null) return false;
        try
        {
            var background = systemColors.GetColorValue(UIColorType.Background);
            return background.R * 0.299 + background.G * 0.587 + background.B * 0.114 > 128;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { return false; }
    }

    /// <summary>The theme a window should wear: the one picked here, or the one matching what Windows is using when "follow Windows" is on.</summary>
    public static AppTheme Resolve(ThemePreference preference, UISettings? systemColors) => preference.Resolve(SystemIsLight(systemColors));
}
