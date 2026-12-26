using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TidyWindow.Next.Core;
using Windows.ApplicationModel.DataTransfer;

namespace TidyWindow.Next.Desktop;

public sealed partial class RepairView : UserControl
{
    public RepairView()
    {
        InitializeComponent();
        ShowTabInfo(ProblemsItem);
        // ArchiveToolbar overrides DataContext with QuarantineState, so the select-all tick in its Lead binds directly to RepairView's own DataContext.
        void SyncSelectAll() { if (QuarantineSelectAll is not null) QuarantineSelectAll.DataContext = DataContext; }
        DataContextChanged += (_, _) => SyncSelectAll();
        Loaded += (_, _) => SyncSelectAll();
    }

    /// <summary>What the (i) beside the title says about the open tab.</summary>
    private void ShowTabInfo(object tab)
    {
        if (RepairHeader is null) return;
        (RepairHeader.InfoSectionTitle, RepairHeader.InfoSectionNote) =
            ReferenceEquals(tab, LeftoversItem) ? (L.Get("repair.leftovers_2"), L.Get("repair.what_programs_you_removed_left_behind"))
            : ReferenceEquals(tab, ProgramsItem) ? (L.Get("repair.all_programs"), L.Get("repair.every_program_installed_on_this_pc_so_you"))
            : ReferenceEquals(tab, UndoItem) ? (L.Get("common.undo"), L.Get("repair.every_repair_is_saved_with_a_full_copy_of"))
            : ReferenceEquals(tab, QuarantineItem) ? (L.Get("repair.quarantine"), L.Get("repair.folders_and_shortcuts_that_repairs"))
            : (L.Get("repair.problems"), L.Get("repair.what_the_scan_found_the_recommended_items"));
    }

    private RepairViewModel? Model => DataContext as RepairViewModel;

    private async void ScanClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ScanAsync(clearResults: true); }
    private void DismissResultsClick(object sender, RoutedEventArgs e) => Model?.DismissResults();
    private async void FixClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var titles = model.SelectedTitles;
        if (titles.Count == 0) return;
        var list = new StackPanel { Spacing = 4 };
        list.Children.Add(new TextBlock { Text = L.Get("repair.these_records_are_repaired_or_removed"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var title in titles) list.Children.Add(new TextBlock { Text = "•  " + title, TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Plural("repair.fix_issues", titles.Count),
            Content = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = L.Get("repair.fix"),
            CloseButtonText = L.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.FixAsync();
    }
    private async void LocateClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.LocateInstallerAsync(); }
    // Shows or hides the list of steps under the button, and turns the arrow to match.
    private void StepsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: StackPanel { Children: [FontIcon arrow, ..] } } button || button.Parent is not StackPanel { Children: [_, Border card] }) return;
        var open = card.Visibility != Visibility.Visible;
        card.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        arrow.Glyph = open ? "" : "";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, open ? L.Get("repair.hide_what_was_tried") : L.Get("repair.show_what_was_tried"));
    }

    private void ClearFoldersClick(object sender, RoutedEventArgs e) => Model?.ClearInstallerFolders();
    private void CancelFixClick(object sender, RoutedEventArgs e) => Model?.CancelOperation();
    private async void RepairProgramClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is ProgramRow row) await model.RepairProgramAsync(row); }
    private async void UndoRowClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is HistoryRow row) await model.UndoAsync(row); }
    private void QueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Query = ((TextBox)sender).Text; }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (UndoTab is null || QuarantineTab is null || LeftoversTab is null || LeftoverActions is null || OptionsButton is null) return;
        ShowTabInfo(sender);
        var shown = ReferenceEquals(sender, ProblemsItem) ? ProblemsTab : ReferenceEquals(sender, LeftoversItem) ? LeftoversTab : ReferenceEquals(sender, ProgramsItem) ? ProgramsTab : ReferenceEquals(sender, UndoItem) ? UndoTab : QuarantineTab;
        // The header's own buttons follow the tab: Scan and Fix for the problems, Scan leftovers and Sweep for the leftovers.
        LeftoverActions.Visibility = ReferenceEquals(shown, LeftoversTab) ? Visibility.Visible : Visibility.Collapsed;
        ProblemsActions.Visibility = ReferenceEquals(shown, LeftoversTab) ? Visibility.Collapsed : Visibility.Visible;
        OptionsButton.Visibility = ReferenceEquals(shown, LeftoversTab) ? Visibility.Collapsed : Visibility.Visible;
        if (!ReferenceEquals(LeftoversTab, shown)) Motion.Stop(LeftoversTab);
        if (!ReferenceEquals(ProblemsTab, shown)) Motion.Stop(ProblemsTab);
        if (!ReferenceEquals(ProgramsTab, shown)) Motion.Stop(ProgramsTab);
        if (!ReferenceEquals(UndoTab, shown)) Motion.Stop(UndoTab);
        if (!ReferenceEquals(QuarantineTab, shown)) Motion.Stop(QuarantineTab);
        ProblemsTab.Visibility = ReferenceEquals(shown, ProblemsTab) ? Visibility.Visible : Visibility.Collapsed;
        LeftoversTab.Visibility = ReferenceEquals(shown, LeftoversTab) ? Visibility.Visible : Visibility.Collapsed;
        ProgramsTab.Visibility = ReferenceEquals(shown, ProgramsTab) ? Visibility.Visible : Visibility.Collapsed;
        UndoTab.Visibility = ReferenceEquals(shown, UndoTab) ? Visibility.Visible : Visibility.Collapsed;
        QuarantineTab.Visibility = ReferenceEquals(shown, QuarantineTab) ? Visibility.Visible : Visibility.Collapsed;
        if (sender is RadioButton radio) Motion.RevealTab(shown, radio);
        // First visit to either scan tab scans straight away so the person does not have to press Scan first.
        if (Model is { } model)
        {
            if (ReferenceEquals(shown, LeftoversTab) && !model.Leftovers.Scanned && !model.Leftovers.Busy && !model.FixOverlay) _ = model.ScanLeftoversAsync();
            else if (ReferenceEquals(shown, ProblemsTab) && !model.Scanned && model.CanScan) _ = model.ScanAsync();
        }
    }
    /// <summary>Shows the Leftovers tab, as the toast after an uninstall asks.</summary>
    public void SelectLeftoversTab() => LeftoversItem.IsChecked = true;

    // ---- Leftovers ----

    private async void ScanLeftoversClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ScanLeftoversAsync(); }
    private async void SweepAppClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ScanLeftoversForQueryAsync(model.Leftovers.LeftoverQuery); }
    private void LeftoverQueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Leftovers.LeftoverQuery = ((TextBox)sender).Text; }

    private async void LeftoverQueryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter || Model is not { } model || !model.Leftovers.CanSweepApp) return;
        e.Handled = true;
        await model.ScanLeftoversForQueryAsync(model.Leftovers.LeftoverQuery);
    }

    private async void RecentClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as FrameworkElement)?.DataContext is not RecentUninstallRow row) return;
        RecentButton.Flyout?.Hide();
        await model.ScanLeftoversForAppAsync(row.App);
    }

    private void ClearRecentClick(object sender, RoutedEventArgs e)
    {
        RecentButton.Flyout?.Hide();
        Model?.ClearRecentUninstalls();
    }
    private void DismissSummaryClick(object sender, RoutedEventArgs e) => Model?.Leftovers.DismissSummary();
    private void SelectAllLeftoversClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is LeftoverGroup group) group.AllSelected = !group.AllSelected; }

    private void OpenLeftoverClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not LeftoverRow { CanOpen: true } row) return;
        var shortcut = row.Finding.Kind == LeftoverKind.Shortcut;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", shortcut ? $"/select,\"{row.Finding.Path}\"" : $"\"{row.Finding.Path}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private void CopyLeftoverPathClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not LeftoverRow row) return;
        try
        {
            var package = new DataPackage();
            package.SetText(row.PathText);
            Clipboard.SetContent(package);
        }
        catch (System.Runtime.InteropServices.COMException) { /* Another program has the clipboard for a moment; copying again works. */ }
    }

    // What is ticked is described before anything moves: where each kind goes, and that every one of them comes back.
    private async void SweepClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        var chosen = model.Leftovers.SelectedFindings();
        if (chosen.Count == 0) return;
        var folders = chosen.Where(x => x.Kind == LeftoverKind.Folder).ToList();
        var links = chosen.Count(x => x.Kind == LeftoverKind.Shortcut);
        var keys = chosen.Count(x => x.Kind == LeftoverKind.RegistryKey);
        var values = chosen.Count(x => x.Kind == LeftoverKind.RegistryValue);
        var list = new StackPanel { Spacing = 6 };
        void Line(string text) => list.Children.Add(new TextBlock { Text = "•  " + text, TextWrapping = TextWrapping.Wrap });
        if (folders.Count > 0)
        {
            var size = folders.Sum(x => x.SizeBytes);
            Line(L.Plural("repair.folders_move_to_quarantine", folders.Count, ("size", size > 0 ? $" ({StorageText.Size(size)})" : "")));
        }
        if (links > 0) Line(L.Plural("repair.shortcuts_move_to_quarantine_too", links, ("count", links.ToString("N0", L.Culture))));
        if (keys > 0) Line(L.Plural("repair.registry_keys_are_backed_up_to_the_undo", keys, ("count", keys.ToString("N0", L.Culture))));
        if (values > 0) Line(L.Plural("repair.startup_or_compatibility_entries_are", values, ("count", values.ToString("N0", L.Culture))));
        list.Children.Add(new TextBlock { Text = L.Get("repair.nothing_is_deleted_at_once_and_a_program"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Opacity = 0.8 });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Plural("repair.sweep_leftovers", chosen.Count, ("count", chosen.Count.ToString("N0", L.Culture))),
            Content = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = L.Get("repair.sweep_2"),
            CloseButtonText = L.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.SweepSelectedLeftoversAsync();
    }

    private async void KeepRowClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is QuarantineRow row) await model.ResolveAsync(row, keep: true); }

    private async void RemoveRowClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as FrameworkElement)?.DataContext is not QuarantineRow row) return;
        if (await Confirm(L.Format("repair.remove_for_good_3", ("name", row.Name)), L.Format("repair.will_be_deleted_and_cannot_be_put_back", ("original", row.Original)))) await model.ResolveAsync(row, keep: false);
    }

    private async void KeepSelectedClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ResolveSelectedAsync(keep: true); }

    private async void RemoveSelectedClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || model.SelectedCount == 0) return;
        var hidden = model.HiddenSelectedCount;
        var note = hidden > 0 ? L.Plural("repair.of_them_are_hidden_by_your_search", hidden, ("count", hidden.ToString("N0", L.Culture))) : "";
        if (await Confirm(L.Format("repair.remove_for_good_4", ("selectedCount", model.SelectedCount.ToString("N0", L.Culture))), note + L.Get("repair.they_will_be_deleted_and_cannot_be_put"))) await model.ResolveSelectedAsync(keep: false);
    }

    private void SelectAllShownClick(object sender, RoutedEventArgs e) { if (Model is { } model) model.AllShownSelected = !model.AllShownSelected; }
    private void ClearSelectionClick(object sender, RoutedEventArgs e) { Model?.ClearSelection(); }
    private void ClearUndoSearchClick(object sender, RoutedEventArgs e) => Model?.UndoState.Clear();
    private void ClearQuarantineSearchClick(object sender, RoutedEventArgs e) => Model?.QuarantineState.Clear();
    private async Task<bool> Confirm(string title, string text)
    {
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = text, PrimaryButtonText = L.Get("repair.remove_for_good"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close, RequestedTheme = ActualTheme };
        return await dialog.ShowGatedAsync() == ContentDialogResult.Primary;
    }

    private async void RemoveProgramClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as FrameworkElement)?.DataContext is not ProgramRow row) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Format("repair.remove_from_the_program_list", ("name", row.Name)),
            // The tick box "Also set aside the program's own folder" decides what happens to the files, so the dialog says which it is.
            Content = L.Get("repair.this_takes_the_program_off_windows_list")
                + (model.RemoveProgramFolders
                    ? L.Get("repair.the_programs_own_folder_under_program")
                    : L.Get("repair.the_programs_own_files_are_not_deleted")),
            PrimaryButtonText = L.Get("repair.remove_entry"),
            CloseButtonText = L.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.RemoveProgramAsync(row);
    }
}
