using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

public sealed partial class FixesView : UserControl
{
    public FixesView()
    {
        InitializeComponent();
        // The first look starts when the page is opened, not at launch: it only reads, but it is still work nobody asked for before then.
        Loaded += (_, _) => _ = Model?.Checkup.EnsureScannedAsync();
        Checkup.SearchRequested += query => { SearchBox.Text = query; SearchBox.Focus(FocusState.Programmatic); SearchBox.Select(query.Length, 0); };
        Checkup.DetailsRequested += row => { if (!row.Fix.Busy) FixCheckupViewModel.Prepare(row); Open(row.Fix, row.Fix.Busy ? FixDialogTab.Output : FixDialogTab.Overview); };
        Checkup.RunRequested += async row => { FixCheckupViewModel.Prepare(row); await ConfirmAndRunAsync(row.Fix); };
    }

    /// <summary>Runs every fix the check asks for, one after another, after one confirmation that lists them and what each one gives up.</summary>
    private async void FixAll()
    {
        if (Model is not { } model) return;
        var rows = model.Checkup.Runnable;
        if (rows.Count == 0) return;
        var list = new StackPanel { Spacing = 12, MaxWidth = 460 };
        foreach (var row in rows)
        {
            var item = new StackPanel { Spacing = 2 };
            item.Children.Add(new TextBlock { Text = row.Fix.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            item.Children.Add(new TextBlock { Text = FixesViewModel.Warning(row.Fix) ?? row.Title, FontSize = 12.5, Opacity = 0.8, TextWrapping = TextWrapping.Wrap });
            list.Children.Add(item);
        }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Format("fixes.checkup_run_all_title", ("count", rows.Count)),
            Content = new ScrollViewer { Content = list, MaxHeight = 420 },
            PrimaryButtonText = L.Get("fixes.checkup_run_all"),
            CloseButtonText = L.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) return;
        foreach (var row in rows.Where(x => x.CanRun)) { FixCheckupViewModel.Prepare(row); model.Run(row.Fix); }
    }

    private FixesViewModel? Model => DataContext as FixesViewModel;

    private static FixRow? Row(object sender) => (sender as FrameworkElement)?.DataContext as FixRow;

    private void ScanClick(object sender, RoutedEventArgs e) => _ = Model?.Checkup.ScanAsync();
    private void FixAllClick(object sender, RoutedEventArgs e) => FixAll();
    private void QueueClick(object sender, RoutedEventArgs e) => Model?.OpenQueue();
    private void QueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Query = ((TextBox)sender).Text; }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<FixesTab>(tag, out var next))
        {
            model.Tab = next;
            Motion.RevealTab(TabBody, radio);
            // Picking a tab means "show me that one", so a search, which looks at every tab, is put away.
            if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        }
    }

    private void FilterChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } && Enum.TryParse<FixFilter>(tag, out var next)) model.Filter = next;
    }

    private void LayoutChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } && Enum.TryParse<FixLayoutMode>(tag, out var next)) model.Layout = next;
    }

    // Hover feedback: the card's first child is a backdrop painted with RowHoverBrush, so every theme (including high contrast) follows for free.
    private static void SetHover(object sender, double opacity) { if (sender is Grid { Children.Count: > 0 } card && card.Children[0] is Border backdrop) backdrop.Opacity = opacity; }
    private void RowPointerEntered(object sender, PointerRoutedEventArgs e) => SetHover(sender, 1);
    private void RowPointerExited(object sender, PointerRoutedEventArgs e) => SetHover(sender, 0);

    // Clicking anywhere on a card opens its details, except on the buttons that do their own thing. A busy fix opens on its output.
    private void CardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FixRow row } card) return;
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, card); node = VisualTreeHelper.GetParent(node))
            if (node is ButtonBase) return;
        Open(row, row.Busy ? FixDialogTab.Output : FixDialogTab.Overview);
    }

    private void DetailsClick(object sender, RoutedEventArgs e) { if (Row(sender) is { } row) Open(row, FixDialogTab.Overview); }
    private void OptionsClick(object sender, RoutedEventArgs e) { if (Row(sender) is { } row) Open(row, FixDialogTab.Overview); }
    private void CommandsClick(object sender, RoutedEventArgs e) { if (Row(sender) is { } row) Open(row, FixDialogTab.Commands); }
    private void WatchClick(object sender, RoutedEventArgs e) { if (Row(sender) is { } row) Open(row, FixDialogTab.Output); }

    private async void Open(FixRow row, FixDialogTab tab)
    {
        if (Model is not { } model) return;
        // The popup closes itself when the person asks to run a fix that needs a confirmation first (only one dialog can be up at a time);
        // once confirmed, it opens again on the output.
        while (true)
        {
            var dialog = new FixDetailsDialog(row, model, tab);
            dialog.Prepare(XamlRoot);
            await dialog.ShowGatedAsync();
            if (dialog.OpenQueueRequested) { model.OpenQueue(); return; }
            if (!dialog.RunRequested || !await ConfirmAndRunAsync(row)) return;
            tab = FixDialogTab.Output;
        }
    }
    private async void RestartClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Get("fixes.restart_windows_now"),
            Content = new TextBlock { Text = L.Get("fixes.windows_restarts_after_a_30_second"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = L.Get("fixes.restart"),
            CloseButtonText = L.Get("common.not_now"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) model.RestartWindows();
    }

    private async void RunClick(object sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { Busy: false } row) return;
        await ConfirmAndRunAsync(row);
    }

    /// <summary>Asks first when the fix has a trade-off or Windows is waiting for a restart, then queues it. True when it was queued.</summary>
    private async Task<bool> ConfirmAndRunAsync(FixRow row)
    {
        if (Model is not { } model || row.Busy) return false;
        if (FixesViewModel.Warning(row) is { } warning)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = L.Format("fixes.run", ("name", row.Name)),
                Content = new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = L.Get("common.run"),
                CloseButtonText = L.Get("common.cancel"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = ActualTheme
            };
            if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) return false;
        }
        return model.Run(row);
    }
}
