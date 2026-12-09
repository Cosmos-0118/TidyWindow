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
    private async void TurnOffAndKeepOffClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.TurnOffAndKeepOffAsync(); }
    private async void KeepOffClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is StartupRow row) await model.KeepOffAsync(row); }
    private async void KeepOffChangeClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is ChangeRow row) await model.KeepOffAsync(row); }
    private async void StopKeepingClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is StartupRow row) await model.StopKeepingOffAsync(row.Id, row.Name); }
    private async void ResumeClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is StartupRow row) await model.ResumeAsync(row); }
    private async void ResumeChangeClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is ChangeRow row) await model.ResumeAsync(row); }
    private void CopyCommandClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is StartupRow row && Model is { } model) model.CopyCommand(row); }

    // Shows every conflicting item cleanly in one pop-up when the person clicks the critical warning icon in the page header.
    private async void ConflictsClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var items = model.ConflictItems;
        if (items.Count == 0) return;

        var errorBrush = ThemeBrush("ErrorBrush");
        var mutedBrush = ThemeBrush("MutedBrush");
        var lineBrush = ThemeBrush("LineBrush");
        var canvasBrush = ThemeBrush("CanvasBrush");

        Viewbox AlertIcon(double size)
        {
            var path = new Microsoft.UI.Xaml.Shapes.Path
            {
                Stroke = errorBrush,
                StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                UseLayoutRounding = true
            };
            FixIcon.SetKind(path, "AlertCircle");
            return new Viewbox { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, UseLayoutRounding = true, Child = path };
        }

        Func<Task>? followUp = null;
        ContentDialog? dialog = null;

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock { Text = model.ConflictNote, FontSize = 12, Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 2) });

        foreach (var item in items)
        {
            var card = new Border { Background = canvasBrush, BorderBrush = lineBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 12) };
            var stack = new StackPanel { Spacing = 6 };

            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            head.Children.Add(new TextBlock { Text = item.Name, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(new TextBlock { Text = item.Kind, FontSize = 12, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center });
            if (item.Running)
            {
                var bolt = new RunningBolt();
                ToolTipService.SetToolTip(bolt, "Running right now — close it before resuming so it stops turning startup back on.");
                head.Children.Add(bolt);
            }
            stack.Children.Add(head);

            stack.Children.Add(new TextBlock { Text = item.Detail, FontSize = 12, Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };

            var showButton = new Button { Padding = new Thickness(10, 5, 10, 5), FontSize = 12, Content = "Show item" };
            showButton.Click += (_, _) => { followUp = () => { model.ShowConflict(item.Id); return Task.CompletedTask; }; dialog?.Hide(); };
            actions.Children.Add(showButton);

            var resumeButton = new Button { Padding = new Thickness(10, 5, 10, 5), FontSize = 12, IsEnabled = !model.Busy, Content = "Resume" };
            ToolTipService.SetToolTip(resumeButton, "Close the app or turn off its built-in auto-start setting before resuming, or it may trigger the pause again.");
            resumeButton.Click += (_, _) => { followUp = () => model.ResumeByIdAsync(item.Id, item.Name); dialog?.Hide(); };
            actions.Children.Add(resumeButton);

            var stopButton = new Button { Padding = new Thickness(10, 5, 10, 5), FontSize = 12, IsEnabled = !model.Busy, Content = "Stop keeping off" };
            ToolTipService.SetToolTip(stopButton, "Stops automatic Keep off for this item.");
            stopButton.Click += (_, _) => { followUp = () => model.StopKeepingOffAsync(item.Id, item.Name); dialog?.Hide(); };
            actions.Children.Add(stopButton);

            stack.Children.Add(actions);
            card.Child = stack;
            body.Children.Add(card);
        }

        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        title.Children.Add(AlertIcon(18));
        title.Children.Add(new TextBlock { Text = items.Count == 1 ? "Startup conflict" : $"{items.Count:N0} startup conflicts", VerticalAlignment = VerticalAlignment.Center });

        dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new ScrollViewer { Content = body, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = model.ConflictResumeLabel,
            IsPrimaryButtonEnabled = model.CanResumeConflicts,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };

        var result = await dialog.ShowGatedAsync();
        if (followUp is not null) await followUp();
        else if (result == ContentDialogResult.Primary) await model.ResumeAllConflictsAsync();
    }

    private Brush? ThemeBrush(string key)
    {
        var themeKey = ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out var dict) && dict is ResourceDictionary theme && theme.TryGetValue(key, out var found) && found is Brush brush)
            return brush;
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue("Default", out var def) && def is ResourceDictionary fallbackTheme && fallbackTheme.TryGetValue(key, out var defFound) && defFound is Brush defBrush)
            return defBrush;
        return Application.Current.Resources.TryGetValue(key, out var top) ? top as Brush : null;
    }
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
