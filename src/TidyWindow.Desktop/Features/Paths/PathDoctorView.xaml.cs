using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidyWindow.Next.Core;
using Windows.System;

namespace TidyWindow.Next.Desktop;

public sealed partial class PathDoctorView : UserControl
{
    public PathDoctorView()
    {
        InitializeComponent();
        ShowTabInfo(ProgramsItem);
    }

    /// <summary>What the (i) beside the title says about the open tab. The note about programs that are already open applies wherever the PATH can change.</summary>
    private void ShowTabInfo(object tab)
    {
        if (PathHeader is null) return;
        const string reopen = "Programs that are already open keep the old PATH until you reopen them.";
        (PathHeader.InfoSectionTitle, PathHeader.InfoSectionNote, PathHeader.InfoNote) =
            ReferenceEquals(tab, FoldersItem) ? ("Your PATH folders", "The folders Windows searches, top to bottom, when you type a command. Folders higher up win. Changes only affect your account, and every change can be undone.", reopen)
            : ReferenceEquals(tab, MachineItem) ? ("Windows-wide folders", "Shared by every user on this PC and searched before your own folders. Changing them needs administrator permission, and every change can be undone.", reopen)
            : ReferenceEquals(tab, ToolsItem) ? ("Add tools to PATH", "Installed developer tools whose folder is missing from your PATH, so their command is not recognized in a terminal. Add them here, or pick another folder that holds programs.", reopen)
            : ("Which program runs", "Windows runs the first copy it finds, checking the folders in order. Open a row to choose a different one to run instead.", reopen);
    }

    private PathDoctorViewModel? Model => DataContext as PathDoctorViewModel;

    private async void RefreshClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.CheckAgainAsync(); }
    private async void UndoClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.UndoAsync(); }
    private async void JavaFixClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.FixJavaHomeAsync(); }
    private async void AddClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.AddFolderAsync(); }

    private async void LookupKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || Model is not { } model) return;
        e.Handled = true;
        // The box's own text: the binding may not have pushed the last keystrokes yet.
        await model.LookUpAsync((sender as TextBox)?.Text);

    }

    private async void UpClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is PathRow row) await model.MoveAsync(row, -1); }
    private async void DownClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is PathRow row) await model.MoveAsync(row, 1); }
    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as FrameworkElement)?.DataContext is not PathRow row) return;
        // A Windows-wide entry is every account's, not just this one's; it can be undone, but nothing should be one stray click from asking for it.
        if (row.Entry.Scope == PathScope.Machine)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
                Title = "Remove this folder for everyone?",
                Content = new TextBlock { Text = $"{row.Folder}\n\nThis changes the Windows-wide list of folders, which every account on this PC uses.{(AdminPrompts.WillAsk ? " Windows asks for permission, and you can undo it afterwards." : " You can undo it afterwards.")}", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                PrimaryButtonText = "Remove", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) return;
        }
        await model.RemoveAsync(row);
    }
    private async void AddAllClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.AddAllToolsAsync(); }
    private async void AddToolClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is ToolRow row) await model.AddToolAsync(row); }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (ToolsTab is null) return;
        ShowTabInfo(sender);
        var shown = ReferenceEquals(sender, ProgramsItem) ? ProgramsTab : ReferenceEquals(sender, FoldersItem) ? FoldersTab : ReferenceEquals(sender, MachineItem) ? MachineTab : ToolsTab;
        if (!ReferenceEquals(ProgramsTab, shown)) Motion.Stop(ProgramsTab);
        if (!ReferenceEquals(FoldersTab, shown)) Motion.Stop(FoldersTab);
        if (!ReferenceEquals(MachineTab, shown)) Motion.Stop(MachineTab);
        if (!ReferenceEquals(ToolsTab, shown)) Motion.Stop(ToolsTab);
        ProgramsTab.Visibility = ReferenceEquals(shown, ProgramsTab) ? Visibility.Visible : Visibility.Collapsed;
        FoldersTab.Visibility = ReferenceEquals(shown, FoldersTab) ? Visibility.Visible : Visibility.Collapsed;
        MachineTab.Visibility = ReferenceEquals(shown, MachineTab) ? Visibility.Visible : Visibility.Collapsed;
        ToolsTab.Visibility = ReferenceEquals(shown, ToolsTab) ? Visibility.Visible : Visibility.Collapsed;
        if (sender is RadioButton radio) Motion.RevealTab(shown, radio);
    }

    private async void UnlockClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.UnlockMachineAsync(); }
    private void LockClick(object sender, RoutedEventArgs e) => Model?.LockMachine();
    private async void AddMachineClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.AddMachineFolderAsync(); }
    private async void MachineFixClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.MachineFixAsync(); }
    private async void MachineUndoClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.MachineUndoAsync(); }
    private void ToggleClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is CommandRow row) row.Toggle(); }
    private async void MakeFirstClick(object sender, RoutedEventArgs e) { if (Model is { } model && (sender as FrameworkElement)?.DataContext is CandidateRow row) await model.MakeFirstAsync(row); }
}
