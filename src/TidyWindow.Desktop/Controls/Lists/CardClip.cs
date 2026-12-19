using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Clips a card's contents to its rounded corners. A <see cref="Border"/> does not do this itself, so a full-width row inside a card (a hover wash,
/// the recessed drawer of an <see cref="ExpandableRow"/>) would poke its square corners out past the card's curve. The clip is inset by the
/// border so the card's own line is left alone.
/// </summary>
public static class CardClip
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached("Enabled", typeof(bool), typeof(CardClip), new PropertyMetadata(false, EnabledChanged));
    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    private static void EnabledChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Border card) return;
        card.SizeChanged -= Resized;
        card.Loaded -= Resized;
        if (e.NewValue is true)
        {
            card.SizeChanged += Resized;
            card.Loaded += Resized;
            Apply(card);
        }
        else
        {
            try { ElementCompositionPreview.GetElementVisual(card).Clip = null; }
            catch (Exception) { }
        }
    }

    private static void Resized(object sender, RoutedEventArgs e) => Apply((Border)sender);

    private static void Apply(Border card)
    {
        if (card.ActualWidth <= 0 || card.ActualHeight <= 0) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(card);
            var inset = (float)Math.Max(card.BorderThickness.Left, card.BorderThickness.Top);
            var offset = new Vector2(inset, inset);
            var size = new Vector2(Math.Max(0, (float)card.ActualWidth - inset * 2), Math.Max(0, (float)card.ActualHeight - inset * 2));
            var radius = (float)Math.Max(0, card.CornerRadius.TopLeft - inset);
            // While a card grows or shrinks this runs every frame: the clip made the first time is resized in place rather than replaced.
            if (visual.Clip is CompositionGeometricClip { Geometry: CompositionRoundedRectangleGeometry existing })
            {
                existing.Offset = offset; existing.Size = size; existing.CornerRadius = new Vector2(radius, radius);
                return;
            }
            var geometry = visual.Compositor.CreateRoundedRectangleGeometry();
            geometry.Offset = offset;
            geometry.Size = size;
            geometry.CornerRadius = new Vector2(radius, radius);
            visual.Clip = visual.Compositor.CreateGeometricClip(geometry);
        }
        catch (Exception) { }
    }
}
