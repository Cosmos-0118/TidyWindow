using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Attached helper that binds a 24-unit Lucide vector path from <see cref="FixIconPaths"/> onto a <see cref="Path"/>,
/// giving each element its own crisp geometry snapped to layout pixels.
/// </summary>
public static class FixIcon
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached(
        "Kind", typeof(string), typeof(FixIcon), new PropertyMetadata("", KindChanged));

    public static string GetKind(DependencyObject element) => (string)element.GetValue(KindProperty);
    public static void SetKind(DependencyObject element, string value) => element.SetValue(KindProperty, value);

    private static void KindChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Path path) return;
        path.UseLayoutRounding = true;
        // Shapes mirror with a right-to-left window; a check mark or a warning sign must not.
        path.FlowDirection = FlowDirection.LeftToRight;
        path.Data = e.NewValue is string kind && FixIconPaths.All.TryGetValue(kind, out var data)
            ? (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data)
            : null;
    }
}
