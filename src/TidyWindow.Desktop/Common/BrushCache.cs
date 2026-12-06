using Microsoft.UI;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>Shared solid brushes. Creating a new brush for every binding read adds allocation and layout work on every theme or page change.</summary>
internal static class BrushCache
{
    private static readonly Dictionary<int, SolidColorBrush> brushes = [];
    private static readonly Dictionary<uint, SolidColorBrush> translucent = [];
    public static SolidColorBrush Rgb(int rgb)
    {
        if (!brushes.TryGetValue(rgb, out var brush))
            brushes[rgb] = brush = new SolidColorBrush(ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        return brush;
    }

    /// <summary>The brush for a theme colour, keeping its transparency.</summary>
    public static SolidColorBrush Of(ThemeColor color)
    {
        if (color.A == 255) return Rgb(color.Rgb);
        var key = ((uint)color.A << 24) | (uint)color.Rgb;
        if (!translucent.TryGetValue(key, out var brush))
            translucent[key] = brush = new SolidColorBrush(ColorHelper.FromArgb(color.A, color.R, color.G, color.B));
        return brush;
    }

    public static SolidColorBrush Transparent { get; } = new(Colors.Transparent);
}
