using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

public sealed partial class StartupView : UserControl
{
    private StartupViewModel? watched;

    public StartupView()
    {
        InitializeComponent();
        DataContextChanged += ModelChanged;
    }

    private StartupViewModel? Model => DataContext as StartupViewModel;

    // The model can move the page itself (to a new item's tab, off a filter or a search that hides it), so the tabs, the filter and the search box follow it.
    private void ModelChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (watched is not null) watched.PropertyChanged -= ModelPropertyChanged;
        watched = args.NewValue as StartupViewModel;
        if (watched is not null) watched.PropertyChanged += ModelPropertyChanged;
    }

    private void ModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not StartupViewModel model) return;
        switch (e.PropertyName)
        {
            case nameof(StartupViewModel.Tab):
                Check(model.Tab switch { StartupTab.Apps => AppsTab, StartupTab.Background => BackgroundTab, StartupTab.Protected => ProtectedTab, _ => ChangesTab });
                break;
            case nameof(StartupViewModel.Filter):
                Check(model.Filter switch { StartupFilter.Running => FilterRunning, StartupFilter.On => FilterOn, StartupFilter.Off => FilterOff, _ => FilterAll });
                break;
            case nameof(StartupViewModel.Query):
                if (SearchBox.Text != model.Query) SearchBox.Text = model.Query;
                break;
        }
    }

    private static void Check(RadioButton radio) { if (radio.IsChecked != true) radio.IsChecked = true; }

    private async void AddClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var dialog = new AddStartupDialog(model.CreateAddViewModel()) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
        await dialog.ShowGatedAsync();
    }

    private async void ScanClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ScanAsync(); }
    private async void TurnOffAgainClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.TurnOffAgainAsync(); }
    private void CopyCommandClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is StartupRow row && Model is { } model) model.CopyCommand(row); }

    // Shows exactly what will be switched off before anything is, and never includes an item marked Careful.
    private async void TurnOffSafeClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var rows = model.SafeRows;
        if (rows.Count == 0) return;
        var list = new StackPanel { Spacing = 4 };
        list.Children.Add(new TextBlock { Text = "These are safe to turn off: nothing you are likely to use depends on them, and they only add to how long Windows takes to start. Items marked Careful are not included, and every change can be undone from the Turned off tab.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var row in rows) list.Children.Add(new TextBlock { Text = "•  " + row.Name, TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = rows.Count == 1 ? "Turn off 1 item?" : $"Turn off {rows.Count} items?",
            Content = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "Turn off",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.TurnOffSafeAsync(rows);
    }

    private async void RestoreAllClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.RestoreAllAsync(); }
    private async void TurnBackOnClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is ChangeRow row) await model.TurnBackOnAsync(row); }
    private void QueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Query = ((TextBox)sender).Text; }
    private void ShowFolderClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is StartupRow row) StartupViewModel.ShowInFolder(row); }
    private void DetailsClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is StartupRow row) row.ToggleDetails(); }

    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not StartupRow row || Model is not { } model) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Remove {row.Name} from startup?",
            Content = new TextBlock { Text = $"This takes it out of {row.RemoveWhere}, so it no longer starts with Windows. TidyWindow keeps a copy, and you can put it back any time from Turned off.", TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.RemoveAsync(row);
    }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<StartupTab>(tag, out var next)) { model.Tab = next; Motion.RevealTab(TabBody, radio); }
    }

    private void FilterChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } && Enum.TryParse<StartupFilter>(tag, out var next)) model.Filter = next;
    }

    // Clicking anywhere on a row opens it, except on the controls that do their own thing.
    private void RowTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: StartupRow row } line) return;
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, line); node = VisualTreeHelper.GetParent(node))
            if (node is ToggleSwitch or ButtonBase) return;
        row.ToggleDetails();
    }

    // The switch follows the real state: it only stays where the person put it once Windows has accepted the change.
    private async void ToggleChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || toggle.DataContext is not StartupRow row || Model is not { } model) return;
        var wanted = toggle.IsOn;
        if (wanted == row.Enabled) return;
        if (!wanted && StartupViewModel.Warning(row) is { } warning)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"Turn off {row.Name}?",
                Content = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Turn off",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = ActualTheme
            };
            if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) { toggle.IsOn = row.Enabled; return; }
        }
        if (!await model.SetAsync(row, wanted)) toggle.IsOn = row.Enabled;
    }
}
