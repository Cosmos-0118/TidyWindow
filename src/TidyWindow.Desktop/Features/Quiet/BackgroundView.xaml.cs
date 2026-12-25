using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed partial class BackgroundView : UserControl
{
    public BackgroundView() => InitializeComponent();

    private BackgroundViewModel? Model => DataContext as BackgroundViewModel;

    private async void ScanClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ScanAsync(); }
    private async void TurnOffAgainClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.TurnOffAgainAsync(); }

    // Shows exactly what will be switched off before anything is, and never includes an item marked Careful.
    private async void TurnOffSafeClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var rows = model.SafeRows;
        if (rows.Count == 0) return;
        var list = new StackPanel { Spacing = 4 };
        list.Children.Add(new TextBlock { Text = L.Get("quiet.these_are_safe_to_turn_off_nothing_you"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var row in rows) list.Children.Add(new TextBlock { Text = "•  " + row.Name, TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Plural("quiet.turn_off_items", rows.Count),
            Content = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = L.Get("quiet.turn_off"),
            CloseButtonText = L.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.TurnOffSafeAsync(rows);
    }

    private async void RestoreAllClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.RestoreAllAsync(); }
    private async void TurnBackOnClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is BackgroundChangeRow row) await model.TurnBackOnAsync(row); }
    private void QueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Query = ((TextBox)sender).Text; }
    private void ChangesQueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.ChangesQuery = ((TextBox)sender).Text; }
    private void RowToggled(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is BackgroundRow row) row.ToggleDetails(); }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<BackgroundTab>(tag, out var next)) { model.Tab = next; Motion.RevealTab(TabBody, radio); }
    }

    private void FilterChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } && Enum.TryParse<BackgroundFilter>(tag, out var next)) model.Filter = next;
    }

    // The switch follows the real state: it only stays where the person put it once Windows has accepted the change.
    private async void ToggleChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || toggle.DataContext is not BackgroundRow row || Model is not { } model) return;
        var wanted = toggle.IsOn;
        if (wanted == row.Enabled) return;
        if (!wanted && BackgroundViewModel.Warning(row) is { } warning)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = L.Format("quiet.turn_off_2", ("name", row.Name)),
                Content = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = L.Get("quiet.turn_off"),
                CloseButtonText = L.Get("common.cancel"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = ActualTheme
            };
            if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) { toggle.IsOn = row.Enabled; return; }
        }
        if (!await model.SetAsync(row, wanted)) toggle.IsOn = row.Enabled;
    }

    // Power-user popup: lets the person toggle individual services, tasks or policy settings inside a multi-part item in one batch.
    private async void CustomizeClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as FrameworkElement)?.DataContext is not BackgroundRow row) return;
        var present = row.Entry.Targets.Where(x => x.Present).ToList();
        if (present.Count < 2) return;

        var theme = ThemeEngine.Effective;
        var mono = Application.Current.Resources.TryGetValue("MonoFont", out var font) ? font as FontFamily : null;
        var muted = BrushCache.Of(theme.TextMuted);
        var line = BrushCache.Of(theme.Border);
        var warn = BrushCache.Of(theme.Warn);
        var warnSoft = BrushCache.Of(theme.WarnSoft);
        var surface = BrushCache.Of(theme.Panel);

        var root = new StackPanel { Spacing = 12, MinWidth = 440 };
        root.Children.Add(new TextBlock { Text = row.Entry.Item.DisplaySummary(), Foreground = muted, FontSize = 12.5, TextWrapping = TextWrapping.Wrap });

        if (row.Entry.Item.Risk == BackgroundRisk.Careful)
        {
            var banner = new Border { Background = warnSoft, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8) };
            banner.Child = new TextBlock { Text = row.Entry.Item.DisplayEffect(), FontSize = 12, TextWrapping = TextWrapping.Wrap };
            root.Children.Add(banner);
        }

        var controls = new List<(BackgroundTargetState State, ToggleSwitch Toggle)>();
        var listPanel = new StackPanel();
        var errorText = new TextBlock { Foreground = warn, FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = row.Name,
            PrimaryButtonText = L.Get("common.apply"),
            CloseButtonText = L.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            RequestedTheme = ActualTheme
        };
        DialogChrome.Fit(dialog, 580, 640);

        List<BackgroundTargetChoice> Pending() =>
            controls.Where(x => x.Toggle.IsOn != x.State.On)
                .Select(x => new BackgroundTargetChoice(x.State.Target.Kind, x.State.Target.Name, x.Toggle.IsOn))
                .ToList();

        void RefreshDialogState()
        {
            var pending = Pending();
            var problem = pending.Count > 0 ? model.ValidateTargetChoices(row, pending) : null;
            errorText.Text = problem ?? "";
            errorText.Visibility = problem is not null ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = pending.Count > 0 && problem is null;
            dialog.PrimaryButtonText = pending.Count > 0 ? L.Format("quiet.apply", ("count", pending.Count)) : L.Get("common.apply");
        }

        var headerBar = new Grid { ColumnSpacing = 8 };
        headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerBar.Children.Add(new TextBlock { Text = L.Plural("quiet.parts_on_this_pc", present.Count), FontSize = 12, Foreground = muted, VerticalAlignment = VerticalAlignment.Center });

        var enableAll = new HyperlinkButton { Content = L.Get("quiet.enable_all"), Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
        enableAll.Click += (_, _) => { foreach (var item in controls) if (item.Toggle.IsEnabled) item.Toggle.IsOn = true; RefreshDialogState(); };
        Grid.SetColumn(enableAll, 1);
        headerBar.Children.Add(enableAll);

        var disableAll = new HyperlinkButton { Content = L.Get("quiet.disable_all"), Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
        disableAll.Click += (_, _) => { foreach (var item in controls) if (item.Toggle.IsEnabled) item.Toggle.IsOn = false; RefreshDialogState(); };
        Grid.SetColumn(disableAll, 2);
        headerBar.Children.Add(disableAll);
        root.Children.Add(headerBar);

        for (var i = 0; i < present.Count; i++)
        {
            var state = present[i];
            var locked = state.On && state.Lock is not null;
            var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 10, 12, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var kind = state.Target.Kind switch { BackgroundTargetKind.Service => L.Get("quiet.service"), BackgroundTargetKind.Task => L.Get("quiet.task"), _ => L.Get("quiet.setting") };
            var status = locked ? state.Lock!
                : state.Running ? (state.ProcessId > 0 ? L.Format("quiet.running_pid", ("processId", state.ProcessId)) : L.Get("quiet.running"))
                : state.On ? L.Get("quiet.allowed")
                : state.Target.Kind == BackgroundTargetKind.Policy ? L.Get("quiet.blocked_by_policy") : L.Get("quiet.turned_off");

            info.Children.Add(new TextBlock { Text = state.Target.Name, FontFamily = mono, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            info.Children.Add(new TextBlock { Text = $"{kind} · {status}", Foreground = muted, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
            grid.Children.Add(info);

            var toggle = new ToggleSwitch { IsOn = state.On, IsEnabled = !locked, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, -8, 0) };
            ToolTipService.SetToolTip(toggle, locked ? state.Lock : L.Format("quiet.allow", ("name", state.Target.Name)));
            toggle.Toggled += (_, _) => RefreshDialogState();
            Grid.SetColumn(toggle, 1);
            grid.Children.Add(toggle);
            controls.Add((state, toggle));

            listPanel.Children.Add(new Border
            {
                BorderBrush = line,
                BorderThickness = i == 0 ? new Thickness(0) : new Thickness(0, 1, 0, 0),
                Child = grid
            });
        }

        var card = new Border { Background = surface, BorderBrush = line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = listPanel };
        root.Children.Add(new ScrollViewer { Content = card, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        root.Children.Add(errorText);
        dialog.Content = root;

        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary)
        {
            var pending = Pending();
            if (pending.Count > 0) await model.SetTargetsAsync(row, pending);
        }
    }
}
