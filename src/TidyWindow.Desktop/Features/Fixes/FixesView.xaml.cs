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
    }

    private FixesViewModel? Model => DataContext as FixesViewModel;

    private static FixRow? Row(object sender) => (sender as FrameworkElement)?.DataContext as FixRow;

    private void QueueClick(object sender, RoutedEventArgs e) => Model?.OpenQueue();
    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (Model is not { } model) return;
        model.Query = ((TextBox)sender).Text;
        // The answers come from every tab, so none of them is shown as open meanwhile.
        if (model.Searching && resting is null)
        {
            resting = Tabs.Children.OfType<RadioButton>().FirstOrDefault(x => x.IsChecked == true);
            if (resting is not null) resting.IsChecked = false;
        }
        else if (!model.Searching && resting is { } back) { resting = null; back.IsChecked = true; }
    }

    // The tab that was open before a search, and is again after it.
    private RadioButton? resting;

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<FixesTab>(tag, out var next))
        {
            resting = null;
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

    // ---- Cards ----

    private const double CardWidth = 520;
    private readonly List<UniformGridLayout> layouts = [];

    private void CardsLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ItemsRepeater { Layout: UniformGridLayout layout } || layouts.Contains(layout)) return;
        layouts.Add(layout);
        FitCards();
    }

    private void BodyResized(object sender, SizeChangedEventArgs e) => FitCards();

    // A card is never wider than the page, however narrow the window is.
    private void FitCards()
    {
        if (Body.ActualWidth <= 0) return;
        var width = Math.Min(CardWidth, Math.Floor(Body.ActualWidth));
        foreach (var layout in layouts) if (Math.Abs(layout.MinItemWidth - width) > 0.5) layout.MinItemWidth = width;
    }

    /// <summary>A card opens the fix, or its run while it is on one.</summary>
    private void CardClick(object sender, RoutedEventArgs e) { if (Row(sender) is { } row) Open(row, row.Busy ? FixPage.Run : FixPage.Home); }
    private void WatchClick(object sender, RoutedEventArgs e) { if (Row(sender) is { } row) Open(row, FixPage.Run); }

    private async void Open(FixRow row, FixPage page)
    {
        if (Model is not { } model) return;
        var dialog = new FixDetailsDialog(row, model, page);
        dialog.Prepare(XamlRoot);
        await dialog.ShowGatedAsync();
        if (dialog.OpenQueueRequested) model.OpenQueue();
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
