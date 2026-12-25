using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed partial class DebloatView : UserControl
{
    public DebloatView() => InitializeComponent();

    private DebloatViewModel? Model => DataContext as DebloatViewModel;

    private async void ScanClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ScanAsync(); }
    private void QueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Query = ((TextBox)sender).Text; }
    private void RemovedQueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.RemovedQuery = ((TextBox)sender).Text; }
    // The popup sits outside the row's tree, so it is handed the row each time it opens; the list reuses its rows as it scrolls.
    private void NoticeOpening(object? sender, object e) { if (sender is Flyout { Content: FrameworkElement panel, Target: { } button }) panel.DataContext = button.DataContext; }
    private void SuggestClick(object sender, RoutedEventArgs e) => Model?.SelectSuggested();
    private void ClearClick(object sender, RoutedEventArgs e) => Model?.ClearSelection();
    private void RowToggled(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is DebloatRow row) row.ToggleDetails(); }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<DebloatTab>(tag, out var next)) { model.Tab = next; Motion.RevealTab(TabBody, radio); }
    }

    // Nothing is removed without the person reading what goes and what it costs.
    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        if (model.CanStop) { model.Stop(); return; }
        var rows = model.Selected();
        if (rows.Count == 0) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = rows.Count == 1 ? L.Format("debloat.remove", ("name", rows[0].Name)) : L.Plural("debloat.remove_items", rows.Count, ("count", rows.Count.ToString("N0", L.Culture))),
            Content = new ScrollViewer { MaxHeight = 360, Content = new TextBlock { Text = DebloatViewModel.Warning(rows), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } },
            PrimaryButtonText = L.Get("common.remove"),
            CloseButtonText = L.Get("common.cancel"),
            // Enter must never remove something for every account: the safe button is the default, careful or not.
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) return;
        await model.RemoveAsync(rows);
    }

    // Putting everything back installs apps again from the Store, which can take a while, so it is confirmed once.
    private async void PutAllBackClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var count = model.Removed.Count(x => x.Item is not null);
        if (count == 0) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Plural("debloat.put_items_back", count, ("count", count.ToString("N0", L.Culture))),
            Content = new TextBlock { Text = L.Get("debloat.windows_will_be_allowed_to_install_each"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = L.Get("debloat.put_back"),
            CloseButtonText = L.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) return;
        await model.PutAllBackAsync();
    }

    private async void PutBackClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && (sender as FrameworkElement)?.DataContext is DebloatRemovedRow row) await model.PutBackAsync(row);
    }
}
