using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

public sealed partial class TuneView : UserControl
{
    public TuneView()
    {
        InitializeComponent();
        // Only the view can show a dialog, so it lends the page the question that goes before an Explorer restart, from the banner and from toasts alike.
        DataContextChanged += (_, _) => { if (Model is { } model) model.ConfirmRestart = ConfirmRestartAsync; };
    }

    private TuneViewModel? Model => DataContext as TuneViewModel;

    private async Task<bool> ConfirmRestartAsync()
    {
        // Without a place to show the dialog the restart goes ahead: it was still asked for by a click.
        if (XamlRoot is null) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Get("tune.restart_file_explorer"),
            Content = new TextBlock { Text = L.Get("tune.every_file_explorer_window_closes_and_the"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = L.Get("tune.restart_explorer"),
            CloseButtonText = L.Get("common.not_now"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        return await dialog.ShowGatedAsync() == ContentDialogResult.Primary;
    }

    private async void ScanClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ScanAsync(); }
    private async void RestoreAllClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.RestoreAllAsync(); }
    private async void TurnOnAgainClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.TurnOnAgainAsync(); }
    private async void RestartExplorerClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.RestartExplorerAsync(); }
    private async void PutBackClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is TuneChangeRow row) await model.PutBackAsync(row); }
    private void QueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Query = ((TextBox)sender).Text; }
    private void ChangesQueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.ChangesQuery = ((TextBox)sender).Text; }
    private void RowToggled(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is TuneRow row) row.ToggleDetails(); }
    // The popup sits outside the row's tree, so it is handed the row each time it opens; the list reuses its rows as it scrolls.
    private void NoticeOpening(object? sender, object e) { if (sender is Flyout { Content: FrameworkElement panel, Target: { } button }) panel.DataContext = button.DataContext; }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<TuneTab>(tag, out var next)) { model.Tab = next; Motion.RevealTab(TabBody, radio); }
    }

    private void FilterChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } && Enum.TryParse<TuneFilter>(tag, out var next)) model.Filter = next;
    }

    // The switch follows the real state: it only stays where the person put it once Windows has accepted the change.
    private async void ToggleChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || toggle.DataContext is not TuneRow row || Model is not { } model) return;
        var wanted = toggle.IsOn;
        if (wanted == row.Enabled) return;
        if (wanted && TuneViewModel.Warning(row) is { } warning)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = L.Format("tune.turn_on", ("name", row.Name)),
                Content = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = L.Get("tune.turn_on_2"),
                CloseButtonText = L.Get("common.cancel"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = ActualTheme
            };
            if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) { toggle.IsOn = row.Enabled; return; }
        }
        if (!await model.SetAsync(row, wanted)) toggle.IsOn = row.Enabled;
    }
}
