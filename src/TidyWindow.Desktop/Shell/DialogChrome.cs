using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The themed look shared by the app's own detail popups: WinUI's ContentDialog chrome painted with the active theme, its default
/// button bar hidden (each popup draws its own footer), and the surface sized to the window it opens over.
/// </summary>
internal static class DialogChrome
{
    /// <summary>Applies the active theme; <paramref name="flip"/> forces a re-evaluation of ThemeResources when the theme changes while open.</summary>
    public static void ApplyTheme(ContentDialog dialog, AppTheme theme, bool flip)
    {
        var target = theme.IsLight ? ElementTheme.Light : ElementTheme.Dark;
        if (flip && dialog.RequestedTheme == target)
            dialog.RequestedTheme = target == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        dialog.RequestedTheme = target;
        ApplyDirection(dialog);
        Paint(dialog);
    }

    /// <summary>Lays a popup out right to left when the language reads that way.</summary>
    public static void ApplyDirection(ContentDialog dialog) => dialog.FlowDirection = Direction;

    /// <summary>The direction the chosen language is read in, for the window's content and its dialogs.</summary>
    public static FlowDirection Direction => L.Current.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    /// <summary>Paints the dialog surface with the active theme and hides the unused default button bar.</summary>
    public static void Paint(ContentDialog dialog)
    {
        if (FindTemplatePart(dialog, "BackgroundElement") is Border surface)
        {
            if (SystemUi.HighContrast)
            {
                surface.ClearValue(Border.BackgroundProperty);
                surface.ClearValue(Border.BorderBrushProperty);
            }
            else
            {
                var theme = ThemeEngine.Effective;
                surface.Background = BrushCache.Of(theme.Elevated);
                surface.BorderBrush = BrushCache.Of(theme.Border);
            }
            surface.CornerRadius = new CornerRadius(12);
        }
        if (FindTemplatePart(dialog, "CommandSpace") is FrameworkElement commandSpace)
            commandSpace.Visibility = Visibility.Collapsed;
    }

    /// <summary>Caps the dialog surface. Never set MaxWidth/MaxHeight on the ContentDialog itself — it is the full-window overlay that centers BackgroundElement.</summary>
    public static void Fit(ContentDialog dialog, double maxWidth, double maxHeight)
    {
        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
        dialog.Resources["ContentDialogMaxHeight"] = maxHeight;
        if (FindTemplatePart(dialog, "BackgroundElement") is FrameworkElement surface)
        {
            surface.MaxWidth = maxWidth;
            surface.MaxHeight = maxHeight;
        }
    }

    public static DependencyObject? FindTemplatePart(DependencyObject root, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (FindTemplatePart(child, name) is { } found) return found;
        }
        return null;
    }
}
