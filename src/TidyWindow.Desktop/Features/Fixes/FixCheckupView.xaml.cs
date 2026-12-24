using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TidyWindow.Next.Desktop;

/// <summary>The "For you" tab of Fixes. Running a fix and opening its details belong to the page, which asks for confirmation and owns the popup.</summary>
public sealed partial class FixCheckupView : UserControl
{
    public FixCheckupView() => InitializeComponent();

    public event Action<FixAdviceRow>? RunRequested;
    public event Action<FixAdviceRow>? DetailsRequested;
    public event Action<string>? SearchRequested;

    private FixCheckupViewModel? Model => DataContext as FixCheckupViewModel;
    private static FixAdviceRow? Row(object sender) => (sender as FrameworkElement)?.DataContext as FixAdviceRow;

    private FlyoutBase? details;

    // One popover serves every row, so it takes the row it was opened from.
    private void DetailsOpening(object? sender, object e)
    {
        if (sender is not Flyout { Content: FrameworkElement content, Target: { } target } flyout) return;
        details = flyout;
        // A readable share of the window: wider where there is room, never wider than the window.
        var wide = XamlRoot?.Size.Width ?? 1200;
        content.Width = Math.Min(Math.Clamp(wide * 0.32, 380, 580), Math.Max(280, wide - 80));
        content.DataContext = target.DataContext;
    }
    private void RunClick(object sender, RoutedEventArgs e) { if (Row(sender) is { CanRun: true } row) RunRequested?.Invoke(row); }
    private void DetailsClick(object sender, RoutedEventArgs e) { if (Row(sender) is not { } row) return; details?.Hide(); DetailsRequested?.Invoke(row); }
    private void IgnoreClick(object sender, RoutedEventArgs e) { if (Row(sender) is not { } row) return; details?.Hide(); Model?.Ignore(row); }
    private void SymptomClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is FixSymptom symptom) SearchRequested?.Invoke(symptom.Query); }
    private void FineToggled(object sender, RoutedEventArgs e) { if (Model is { } model) model.FineOpen = !model.FineOpen; }
    private void ShowIgnoredClick(object sender, RoutedEventArgs e) => Model?.ShowIgnored();
}
