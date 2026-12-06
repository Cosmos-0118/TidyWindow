using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

public sealed partial class CleanupView : UserControl
{
    public CleanupView() => InitializeComponent();

    private CleanupViewModel? Model => DataContext as CleanupViewModel;

    private async void ScanClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        if (model.CanStop) model.Stop(); else await model.ScanAsync();
    }
    private async void EstimateClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.EstimateAsync(); }
    private async void UndoClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.UndoAsync(); }

    private void DetailsClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is CleanupRow row) row.ToggleDetails(); }

    // Clicking anywhere on a row opens its folders, except on the controls that do their own thing.
    private void RowTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CleanupRow row } line || OnButton(e, line)) return;
        row.ToggleDetails();
    }

    // A folder line opens that folder in File Explorer; its arrow only opens or closes what is inside it.
    private void TreeNodeTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CleanupTreeNode node } line || OnButton(e, line)) return;
        Model?.OpenLocation(node);
    }
    private void TreeChevronClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is CleanupTreeNode node) node.ToggleExpanded(); }

    private static bool OnButton(TappedRoutedEventArgs e, FrameworkElement line)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, line); node = VisualTreeHelper.GetParent(node))
            if (node is ButtonBase) return true;
        return false;
    }

    private async void CleanClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        // Plain caches clean in one click; only items that cannot be undone ask first.
        var warning = model.ConfirmText;
        if (warning.Length > 0 && XamlRoot is not null)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = model.CleanLabel + "?", Content = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Clean", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) return;
        }
        await model.CleanAsync();
    }
}
