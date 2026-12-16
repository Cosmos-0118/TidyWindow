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

    private static readonly Dictionary<ulong, LinearGradientBrush> gradients = [];

    /// <summary>A diagonal gradient from the upper left to the lower right, cached by its two colours so restyling or hovering a tile allocates nothing.</summary>
    public static LinearGradientBrush Gradient(ThemeColor topLeft, ThemeColor bottomRight)
    {
        var key = ((ulong)(((uint)topLeft.A << 24) | (uint)topLeft.Rgb) << 32) | (((uint)bottomRight.A << 24) | (uint)bottomRight.Rgb);
        if (!gradients.TryGetValue(key, out var brush))
        {
            brush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
            brush.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(topLeft.A, topLeft.R, topLeft.G, topLeft.B), Offset = 0 });
            brush.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(bottomRight.A, bottomRight.R, bottomRight.G, bottomRight.B), Offset = 1 });
            gradients[key] = brush;
        }
        return brush;
    }

    public static SolidColorBrush Transparent { get; } = new(Colors.Transparent);
}
