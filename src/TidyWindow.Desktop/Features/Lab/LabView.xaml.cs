using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed partial class LabView : UserControl
{
    private LabViewModel? watched;

    public LabView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Watch();
    }

    private LabViewModel? Model => DataContext as LabViewModel;

    // A check can start from a toast while another tab is open; the tab strip follows the model from here.
    private void Watch()
    {
        if (watched is not null) watched.PropertyChanged -= ModelChanged;
        watched = Model;
        if (watched is null) return;
        watched.PropertyChanged += ModelChanged;
        watched.AskFlash = AskFlashAsync;
        // A flyout sits outside the page's tree, so its content is handed the model directly.
        AlertsPanel.DataContext = watched;
        ShowTab(watched.Tab);
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LabViewModel.Tab) && watched is not null) ShowTab(watched.Tab);
        // The picker's choice is set from here, after its list has settled; binding it left the picker blank.
        if (e.PropertyName == nameof(LabViewModel.SelectedBaseline) && watched is not null) DispatcherQueue.TryEnqueue(() => { if (BaselinePicker.SelectedItem != watched?.SelectedBaseline) BaselinePicker.SelectedItem = watched?.SelectedBaseline; });
    }

    /// <summary>Asked once, before the first check: the screen that follows flashes, so a still one is offered.</summary>
    private async Task<bool?> AskFlashAsync()
    {
        if (XamlRoot is null) return true; // cannot ask: the safe choice, which can be switched while it runs
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Flashing animation",
            Content = new TextBlock { Text = "While the check runs, the page shows a flashing pixel animation. If flashing lights affect you, choose a still screen. You can switch any time while it runs.", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Run with animation",
            SecondaryButtonText = "Run with a still screen",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Secondary,
            RequestedTheme = ActualTheme
        };
        return await dialog.ShowGatedAsync() switch { ContentDialogResult.Primary => false, ContentDialogResult.Secondary => true, _ => null };
    }

    private void ShowTab(LabTab tab)
    {
        var button = tab switch { LabTab.Tweaks => TweaksTab, LabTab.Apps => AppsTab, LabTab.History => HistoryTab, _ => CheckTab };
        if (button.IsChecked != true) button.IsChecked = true;
    }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<LabTab>(tag, out var next))
        {
            FrameworkElement shown = next switch { LabTab.Tweaks => TweaksBody, LabTab.Apps => AppsBody, LabTab.History => HistoryBody, _ => CheckBody };
            if (!ReferenceEquals(CheckBody, shown)) Motion.Stop(CheckBody);
            if (!ReferenceEquals(TweaksBody, shown)) Motion.Stop(TweaksBody);
            if (!ReferenceEquals(AppsBody, shown)) Motion.Stop(AppsBody);
            if (!ReferenceEquals(HistoryBody, shown)) Motion.Stop(HistoryBody);
            model.Tab = next;
            Motion.RevealTab(shown, radio);
        }
    }

    private async void RunClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.RunCheckAsync(); }
    private void StopClick(object sender, RoutedEventArgs e) => Model?.StopCheck();
    private void DetailsClick(object sender, RoutedEventArgs e) => Model?.ToggleDetails();
    private void CalmClick(object sender, RoutedEventArgs e) => Model?.ToggleCalm();
    private async void ClearHistoryClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ClearHistoryAsync(); }
    private async void PowerClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.SwitchPowerAsync(); }
    private void TuneClick(object sender, RoutedEventArgs e) => Model?.OpenTune();
    private async void RefreshClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.RefreshAppsAsync(); }
    private async void PutBackClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.PutBackAllAsync(); }

    private void CompareClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CheckHistoryRow row }) Model?.CompareWith(row.Run);
    }

    // Also fires when the page itself fills or empties the list, which has nothing added or is the choice already in force, and both are ignored.
    private void BaselineChanged(object sender, SelectionChangedEventArgs e)
    {
        // Deferred: the page must not change the picker's list while the picker is still handling the pick.
        if (e.AddedItems.FirstOrDefault() is BaselineChoice choice) DispatcherQueue.TryEnqueue(() => Model?.CompareWith(choice.Run));
    }

    private async void EaseClick(object sender, RoutedEventArgs e) => await Choose(sender, BoostLevel.Ease);
    private async void NormalClick(object sender, RoutedEventArgs e) => await Choose(sender, BoostLevel.Normal);
    private async void BoostClick(object sender, RoutedEventArgs e) => await Choose(sender, BoostLevel.Boost);

    private async Task Choose(object sender, BoostLevel level)
    {
        if (sender is FrameworkElement { DataContext: AppRow row } && Model is { } model) await model.SetAppAsync(row, level);
    }
}
