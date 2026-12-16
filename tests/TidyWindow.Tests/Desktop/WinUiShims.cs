// Just enough of WinUI for the shell files linked into this project to compile. Nothing here draws: the tests only read the values the
// view models hand to the window, such as which rows are visible and which toasts are closing.
namespace Windows.UI
{
    public readonly record struct Color(byte A, byte R, byte G, byte B);
}

namespace Microsoft.UI
{
    public static class ColorHelper { public static Windows.UI.Color FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b); }
    public static class Colors { public static Windows.UI.Color Transparent => default; }
}

namespace Microsoft.UI.Xaml
{
    public enum Visibility { Visible, Collapsed }
    public enum VerticalAlignment { Top, Center, Bottom, Stretch }
    public readonly record struct Thickness(double Left, double Top, double Right, double Bottom)
    {
        public Thickness(double uniform) : this(uniform, uniform, uniform, uniform) { }
        public Thickness(double horizontal, double vertical) : this(horizontal, vertical, horizontal, vertical) { }
    }
}

namespace Microsoft.UI.Xaml.Media
{
    public abstract class Brush { }
    public sealed class SolidColorBrush(Windows.UI.Color color) : Brush { public Windows.UI.Color Color { get; } = color; }
    public sealed class GradientStop { public Windows.UI.Color Color { get; set; } public double Offset { get; set; } }
    public sealed class LinearGradientBrush : Brush
    {
        public Windows.Foundation.Point StartPoint { get; set; }
        public Windows.Foundation.Point EndPoint { get; set; }
        public List<GradientStop> GradientStops { get; } = [];
    }
}

namespace Windows.Foundation
{
    public readonly record struct Point(double X, double Y);
}
