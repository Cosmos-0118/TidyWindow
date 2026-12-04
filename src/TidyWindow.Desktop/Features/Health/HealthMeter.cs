using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A thin rounded usage bar (memory in use, a drive's space, a battery's health). The fill keeps its rounded ends at any width, grows in from
/// the left when a new value arrives, and switches to the warning colour when <see cref="Warn"/> is set. The number it shows is always said in
/// words next to it, so the bar itself is hidden from screen readers.
/// </summary>
public sealed partial class HealthMeter : Grid
{
    private readonly Border fill = new() { HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
    private bool grow = true;

    public HealthMeter()
    {
        Height = 6;
        CornerRadius = new CornerRadius(3);
        fill.CornerRadius = new CornerRadius(3);
        Children.Add(fill);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        SizeChanged += (_, _) => Place();
    }

    public static readonly DependencyProperty PercentProperty = DependencyProperty.Register(nameof(Percent), typeof(double), typeof(HealthMeter), new PropertyMetadata(0d, (d, _) => ((HealthMeter)d).Changed()));
    public double Percent { get => (double)GetValue(PercentProperty); set => SetValue(PercentProperty, value); }

    public static readonly DependencyProperty WarnProperty = DependencyProperty.Register(nameof(Warn), typeof(bool), typeof(HealthMeter), new PropertyMetadata(false, (d, _) => ((HealthMeter)d).Paint()));
    public bool Warn { get => (bool)GetValue(WarnProperty); set => SetValue(WarnProperty, value); }

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(HealthMeter), new PropertyMetadata(null, (d, _) => ((HealthMeter)d).Paint()));
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    public static readonly DependencyProperty WarnFillProperty = DependencyProperty.Register(nameof(WarnFill), typeof(Brush), typeof(HealthMeter), new PropertyMetadata(null, (d, _) => ((HealthMeter)d).Paint()));
    public Brush? WarnFill { get => (Brush?)GetValue(WarnFillProperty); set => SetValue(WarnFillProperty, value); }

    private void Changed() { grow = true; Place(); }

    private void Paint() => fill.Background = Warn ? WarnFill ?? Fill : Fill;

    private void Place()
    {
        if (ActualWidth <= 0) return;
        var width = Math.Round(ActualWidth * Math.Clamp(Percent, 0, 100) / 100);
        // A sliver still reads as a dot rather than vanishing.
        if (width > 0 && width < Height) width = Height;
        var before = double.IsNaN(fill.Width) ? 0 : fill.Width;
        fill.Width = width;
        // Only a new value moves; resizing the window just redraws at the new width.
        if (grow && width > 0) { grow = false; HealthMotion.Grow(fill, before / width); }
    }
}
