using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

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

    // The person's own code folders. When the list changed, the page scans again so the build caches of a new folder (or the absence of a removed one) show at once.
    private async void ProjectFoldersClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || XamlRoot is null) return;
        var dialog = new ProjectFoldersDialog(model);
        dialog.Prepare(XamlRoot);
        await dialog.ShowGatedAsync();
        if (dialog.FoldersChanged && !model.Busy) await model.ScanAsync();
    }

    // The popup sits outside the page's tree, so it is handed the page's data context each time it opens.
    private void StatusFlyoutOpening(object? sender, object e) => StatusPanel.DataContext = DataContext;
    private async void UndoClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.UndoAsync(); }

    private void RowToggled(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is CleanupRow row) row.ToggleDetails(); }

    // The eye opens the whole description in a popup; rows only show its opening sentence.
    private async void AboutClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CleanupRow row) return;
        var dialog = new CleanupDetailsDialog(row);
        dialog.Prepare(XamlRoot);
        await dialog.ShowGatedAsync();
        if (dialog.ShowFoldersRequested) row.ShowDetails();
    }

    // Interactive folder-tree lines highlight softly and nudge the open-in-Explorer glyph so it is clear what clicking does.
    private static void SetTreeHover(object sender, bool hovered)
    {
        if (sender is not Grid { DataContext: CleanupTreeNode node, Children.Count: >= 2 } line) return;
        if (hovered && !node.IsMore && node.Kind == TreeKind.Info) return;
        if (line.Children[0] is Border backdrop) backdrop.Opacity = hovered ? 1 : 0;
        if (line.Children[1] is Grid { Children.Count: > 0 } content && content.Children[^1] is FontIcon openIcon)
        {
            openIcon.Opacity = hovered ? 1 : 0.6;
            openIcon.Translation = hovered ? new Vector3(2, -1, 0) : Vector3.Zero;
        }
    }
    private void TreeNodePointerEntered(object sender, PointerRoutedEventArgs e) => SetTreeHover(sender, true);
    private void TreeNodePointerExited(object sender, PointerRoutedEventArgs e) => SetTreeHover(sender, false);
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
                PrimaryButtonText = L.Get("cleanup.clean"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) return;
        }
        await model.CleanAsync();
    }
}
