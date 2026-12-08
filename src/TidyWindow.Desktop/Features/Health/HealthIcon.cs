using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Line icons for the Health page, drawn on a 24-unit grid with 2-unit round strokes (the Lucide look) so they stay crisp at any size,
/// instead of font glyphs whose code points differ between Windows versions. Set <c>HealthIcon.Kind</c> on a <see cref="Path"/>;
/// each use gets its own geometry, because a XAML geometry cannot be shared between two paths.
/// </summary>
public static class HealthIcon
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached("Kind", typeof(string), typeof(HealthIcon), new PropertyMetadata("", KindChanged));
    public static string GetKind(DependencyObject element) => (string)element.GetValue(KindProperty);
    public static void SetKind(DependencyObject element, string value) => element.SetValue(KindProperty, value);

    private static void KindChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Path path) return;
        path.UseLayoutRounding = true;
        path.Data = e.NewValue is string kind && HealthIconPaths.All.TryGetValue(kind, out var data) ? (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data) : null;
    }
}
