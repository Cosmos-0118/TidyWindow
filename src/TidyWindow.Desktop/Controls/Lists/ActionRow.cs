using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The buttons at the bottom of an opened row, from the left, on as many lines as they need. A child with <see cref="HorizontalAlignment.Right"/> (the one that deletes
/// something) stands at the far right of its line, away from the others.
/// </summary>
public sealed class ActionRow : Panel
{
    private const double Gap = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return Place(availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize) { Place(finalSize.Width, arrange: true); return finalSize; }

    private Size Place(double width, bool arrange)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (size.Width <= 0) { if (arrange) child.Arrange(new Rect(0, 0, 0, 0)); continue; }
            if (x > 0 && x + size.Width > width) { x = 0; y += line + Gap; line = 0; }
            if (arrange) child.Arrange(new Rect(child is FrameworkElement { HorizontalAlignment: HorizontalAlignment.Right } ? Math.Max(x, width - size.Width) : x, y, size.Width, size.Height));
            x += size.Width + Gap;
            line = Math.Max(line, size.Height);
            widest = Math.Max(widest, x - Gap);
        }
        return new Size(double.IsInfinity(width) ? widest : Math.Min(widest, width), y + line);
    }
}
