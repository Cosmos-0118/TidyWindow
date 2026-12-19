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
            ReferenceEquals(tab, LeftoversItem) ? ("Leftovers", "What programs you removed left behind: folders in AppData and ProgramData, registry keys, startup entries and dead shortcuts. Anything swept goes to Quarantine (folders and shortcuts, kept 30 days) or Undo (registry keys). A folder or key that anything installed or running uses is never offered.")
            : ReferenceEquals(tab, ProgramsItem) ? ("All programs", "Every program installed on this PC, so you can repair one on its own even when the scan did not flag it.")
            : ReferenceEquals(tab, UndoItem) ? ("Undo", "Every repair is saved with a full copy of what it removed, so you can put it back whenever you like, even after closing TidyWindow.")
            : ReferenceEquals(tab, QuarantineItem) ? ("Quarantine", "Folders and shortcuts that repairs removed are kept here, not deleted. Put one back where it was, or remove it for good. A folder is deleted by itself 30 days after it was set aside.")
            : ("Problems", "What the scan found. The recommended items come ticked: look them over, then press Fix. Every repair can be undone from the Undo tab.");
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
        list.Children.Add(new TextBlock { Text = "These records are repaired or removed. Every registry key, shortcut and folder that is removed is kept, so the repair can be undone from the Undo tab.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var title in titles) list.Children.Add(new TextBlock { Text = "•  " + title, TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = titles.Count == 1 ? "Fix 1 issue?" : $"Fix {titles.Count} issues?",
            Content = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "Fix",
            CloseButtonText = "Cancel",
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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, open ? "Hide what was tried" : "Show what was tried");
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
            Line($"{folders.Count:N0} {(folders.Count == 1 ? "folder" : "folders")}{(size > 0 ? $" ({StorageText.Size(size)})" : "")} move to Quarantine, where you can put {(folders.Count == 1 ? "it" : "them")} back for 30 days.");
        }
        if (links > 0) Line($"{links:N0} {(links == 1 ? "shortcut moves" : "shortcuts move")} to Quarantine too.");
        if (keys > 0) Line($"{keys:N0} registry {(keys == 1 ? "key is" : "keys are")} backed up to the Undo tab, with {(keys == 1 ? "its" : "their")} permissions, before {(keys == 1 ? "it is" : "they are")} removed.");
        if (values > 0) Line($"{values:N0} startup or compatibility {(values == 1 ? "entry is" : "entries are")} backed up to the Undo tab before {(values == 1 ? "it is" : "they are")} removed.");
        list.Children.Add(new TextBlock { Text = "Nothing is deleted at once, and a program that is installed or running is never touched.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Opacity = 0.8 });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = chosen.Count == 1 ? "Sweep 1 leftover?" : $"Sweep {chosen.Count:N0} leftovers?",
            Content = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "Sweep",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.SweepSelectedLeftoversAsync();
    }

    private async void KeepRowClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is QuarantineRow row) await model.ResolveAsync(row, keep: true); }

    private async void RemoveRowClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as FrameworkElement)?.DataContext is not QuarantineRow row) return;
        if (await Confirm($"Remove {row.Name} for good?", $"{row.Original} will be deleted and cannot be put back afterwards.")) await model.ResolveAsync(row, keep: false);
    }

    private async void KeepSelectedClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ResolveSelectedAsync(keep: true); }

    private async void RemoveSelectedClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || model.SelectedCount == 0) return;
        var hidden = model.HiddenSelectedCount;
        var note = hidden > 0 ? $"{hidden:N0} of them {(hidden == 1 ? "is" : "are")} hidden by your search. " : "";
        if (await Confirm($"Remove {model.SelectedCount:N0} for good?", note + "They will be deleted and cannot be put back afterwards.")) await model.ResolveSelectedAsync(keep: false);
    }

    private void SelectAllShownClick(object sender, RoutedEventArgs e) { if (Model is { } model) model.AllShownSelected = !model.AllShownSelected; }
    private void ClearSelectionClick(object sender, RoutedEventArgs e) { Model?.ClearSelection(); }
    private void ClearUndoSearchClick(object sender, RoutedEventArgs e) => Model?.UndoState.Clear();
    private void ClearQuarantineSearchClick(object sender, RoutedEventArgs e) => Model?.QuarantineState.Clear();
    private async Task<bool> Confirm(string title, string text)
    {
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = text, PrimaryButtonText = "Remove for good", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close, RequestedTheme = ActualTheme };
        return await dialog.ShowGatedAsync() == ContentDialogResult.Primary;
    }

    private async void RemoveProgramClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as FrameworkElement)?.DataContext is not ProgramRow row) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Remove {row.Name} from the program list?",
            // The tick box "Also set aside the program's own folder" decides what happens to the files, so the dialog says which it is.
            Content = "This takes the program off Windows' list, along with Windows Installer's record of it if there is one, so it can be installed again. "
                + (model.RemoveProgramFolders
                    ? "The program's own folder under Program Files will be moved to the Quarantine tab, where you can put it back for 30 days before it is deleted. You can undo this on this page."
                    : "The program's own files are not deleted, and you can undo this on this page."),
            PrimaryButtonText = "Remove entry",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme
        };
        if (await dialog.ShowGatedAsync() == ContentDialogResult.Primary) await model.RemoveProgramAsync(row);
    }
}
