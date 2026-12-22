using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Line icons for the Storage page, drawn on a 24-unit grid with 2-unit round strokes so they stay crisp at any size. Set <c>StorageIcon.Kind</c> on a <see cref="Path"/>;
/// each use gets its own geometry, because a XAML geometry cannot be shared between two paths.
/// </summary>
public static class StorageIcon
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached("Kind", typeof(string), typeof(StorageIcon), new PropertyMetadata("", KindChanged));
    public static string GetKind(DependencyObject element) => (string)element.GetValue(KindProperty);
    public static void SetKind(DependencyObject element, string value) => element.SetValue(KindProperty, value);

    /// <summary>The geometry of an icon, or null for a name that is not one.</summary>
    public static Geometry? Geometry(string kind) => StorageIconPaths.TryGet(kind, out var data) ? (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data) : null;

    private static void KindChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Path path) return;
        path.UseLayoutRounding = true;
        // Shapes mirror with a right-to-left window; a check mark or a warning sign must not.
        path.FlowDirection = FlowDirection.LeftToRight;
        path.Data = e.NewValue is string kind ? Geometry(kind) : null;
    }
}
