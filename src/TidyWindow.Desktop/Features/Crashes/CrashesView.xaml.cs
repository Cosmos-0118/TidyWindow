using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed partial class CrashesView : UserControl
{
    public CrashesView() => InitializeComponent();

    private CrashesViewModel? Model => DataContext as CrashesViewModel;

    private async void RefreshClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.RefreshAsync(); }
    private async void ReadAgainClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ReadEverythingAgainAsync(); }
    private void QueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Query = ((TextBox)sender).Text; }

    private void EventViewerClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("eventvwr.msc") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { /* Event Viewer is not available on every edition, and there is nothing to add */ }
    }

    private async void ClearClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Get("crashes.clear_saved_crash_history"),
            Content = new TextBlock { Text = L.Get("crashes.this_forgets_what_tidywindow_saved"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = L.Get("common.clear"),
            CloseButtonText = L.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.ClearHistoryAsync();
    }

    private async void CopyClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var ok = TryCopy(model.Report());
        CopyLabel.Text = ok ? L.Get("common.copied") : L.Get("crashes.clipboard_busy");
        CopyIcon.Glyph = ok ? "" : "";
        await Task.Delay(1500);
        CopyLabel.Text = L.Get("common.copy");
        CopyIcon.Glyph = "";
    }

    private static bool TryCopy(string text)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return false; }
    }

    private void TabChecked(object sender, RoutedEventArgs e) { if (Model is { } model && sender is RadioButton radio && TagOf(sender) is { } tag && Enum.TryParse<CrashTab>(tag, out var next)) { model.Tab = next; Motion.RevealTab(TabBody, radio); } }
    private void RangeChecked(object sender, RoutedEventArgs e) { if (Model is { } model && TagOf(sender) is { } tag && Enum.TryParse<CrashRange>(tag, out var next)) model.Range = next; }
    private void FilterChecked(object sender, RoutedEventArgs e) { if (Model is { } model && TagOf(sender) is { } tag && Enum.TryParse<CrashFilter>(tag, out var next)) model.Filter = next; }
    private void SortChecked(object sender, RoutedEventArgs e) { if (Model is { } model && TagOf(sender) is { } tag && Enum.TryParse<CrashSort>(tag, out var next)) model.Sort = next; }
    // The popup sits outside the page's tree, so it is handed the page's data context each time it opens, and its choices are set from what the page shows now.
    private void FilterOpening(object? sender, object e) { FilterPanel.DataContext = DataContext; ShowChoices(); }
    private void FilterOpened(object? sender, object e) => FocusRange();
    private void ResetFiltersClick(object sender, RoutedEventArgs e) { Model?.ResetFilters(); ShowChoices(); FocusRange(); }
    // Without this the focus lands on the first time range, or is lost when Reset hides itself.
    private void FocusRange() => RangeOptions.Children.OfType<RadioButton>().FirstOrDefault(x => x.IsChecked == true)?.Focus(FocusState.Programmatic);
    private void ShowChoices()
    {
        if (Model is not { } model) return;
        Choose(RangeOptions, model.Range.ToString());
        Choose(KindOptions, model.Filter.ToString());
        Choose(SortOptions, model.Sort.ToString());
    }
    private static void Choose(Panel options, string tag) { foreach (var option in options.Children.OfType<RadioButton>()) option.IsChecked = TagOf(option) == tag; }
    private static string? TagOf(object sender) => (sender as RadioButton)?.Tag as string;

    private static T? Row<T>(object sender) where T : class => (sender as FrameworkElement)?.DataContext as T;

    private void TechnicalClick(object sender, RoutedEventArgs e) => Row<CrashEventRow>(sender)?.ToggleTechnical();
    private void DismissInsightClick(object sender, RoutedEventArgs e) { if (Row<CrashInsight>(sender) is { } insight) Model?.DismissInsight(insight); }
    private void AppToggled(object sender, RoutedEventArgs e) => Row<CrashAppRow>(sender)?.Toggle();
    private void EventToggled(object sender, RoutedEventArgs e) => Row<CrashEventRow>(sender)?.Toggle();
    private void ShowAllClick(object sender, RoutedEventArgs e) => Row<CrashAppRow>(sender)?.ShowAll();

    private async void CopyEventClick(object sender, RoutedEventArgs e)
    {
        if (Row<CrashEventRow>(sender) is not { } row || !TryCopy(CrashReport.Format([row.Event]))) return;
        row.SetCopied(true);
        await Task.Delay(1500);
        row.SetCopied(false);
    }

    private async void CopyAppClick(object sender, RoutedEventArgs e)
    {
        if (Row<CrashAppRow>(sender) is not { } row || !TryCopy(CrashReport.Format(row.App))) return;
        row.SetCopied(true);
        await Task.Delay(1500);
        row.SetCopied(false);
    }
    private void SearchWebClick(object sender, RoutedEventArgs e) { if (Row<CrashEventRow>(sender) is { } row) Model?.SearchWeb(row.Event); }
    private void OpenReportClick(object sender, RoutedEventArgs e) { if (Row<CrashEventRow>(sender) is { } row) Model?.OpenReport(row.Event); }
    private void ShowProgramClick(object sender, RoutedEventArgs e) { if (Row<CrashEventRow>(sender) is { } row) Model?.ShowFile(row.Event.AppPath, L.Get("crashes.that_program_is_no_longer_where_it_was")); }
    private void ShowAppFolderClick(object sender, RoutedEventArgs e) { if (Row<CrashAppRow>(sender) is { } row) Model?.ShowFile(row.Path, L.Get("crashes.that_program_is_no_longer_where_it_was")); }
}
