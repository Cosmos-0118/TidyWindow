using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace TidyWindow.Next.Desktop;

/// <summary>Picks the look of a row on the Undo tab: a date, or one held batch.</summary>
public sealed class HeldRowsSelector : DataTemplateSelector
{
    public DataTemplate? Header { get; set; }
    public DataTemplate? Batch { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch { HeldDateHeader => Header, HeldBatchRow => Batch, _ => null };
    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

public sealed partial class StorageView : UserControl
{
    public StorageView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Connect();
        // The key's colours are the map's own, so they are worked out again whenever the theme changes.
        Loaded += (_, _) => { ThemeEngine.Changed += OnTheme; Model?.UseTheme(ThemeEngine.Effective); };
        Unloaded += (_, _) => ThemeEngine.Changed -= OnTheme;
        Map.TileInvoked += tile => Model?.InvokeTile(tile);
        Map.TileCommand += (tile, command) =>
        {
            if (Model is not { } model) return;
            if (command == TreemapCommand.CopyPath) { if (model.PathOfNode(tile.NodeId) is { } path) Copy(path); }
            else model.RunTileCommand(tile, command);
        };
    }

    private StorageViewModel? Model => DataContext as StorageViewModel;

    private void Connect()
    {
        if (Model is { } model) { Map.Describe = model.DescribeTile; model.UseTheme(ThemeEngine.Effective); SyncColourRadios(model); }
    }

    private void OnTheme(AppTheme theme) => Model?.UseTheme(theme);

    private static void Run(Func<Task> work, string doing) => MainWindow.Open?.Run(work, doing);

    // The popups sit outside the page's tree, so they are handed the page's data context each time they open.
    private void StatusFlyoutOpening(object? sender, object e) => StatusPanel.DataContext = DataContext;
    private void OptionsFlyoutOpening(object? sender, object e) => OptionsPanel.DataContext = DataContext;
    private void FoldersFlyoutOpening(object? sender, object e) => FoldersPanel.DataContext = DataContext;
    private void LegendFlyoutOpening(object? sender, object e)
    {
        LegendPanel.DataContext = DataContext;
        Model?.UseTheme(ThemeEngine.Effective);
    }

    private void ColorModeChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } && Enum.TryParse<TreemapColorMode>(tag, out var next)) { model.TreemapColorMode = next; SyncColourRadios(model); }
    }

    /// <summary>The switch beside the list always shows the colouring in use, including one restored with the page.</summary>
    private void SyncColourRadios(StorageViewModel model)
    {
        if (MapByTypeRadio.IsChecked != model.ColorByType) MapByTypeRadio.IsChecked = model.ColorByType;
        if (MapByFolderRadio.IsChecked != model.ColorByFolder) MapByFolderRadio.IsChecked = model.ColorByFolder;
    }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<StorageTab>(tag, out var next)) { model.Tab = next; Motion.RevealTab(TabBody, radio); }
    }

    private static T? Row<T>(object sender) where T : class => (sender as FrameworkElement)?.DataContext as T;

    private static void Copy(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch (System.Runtime.InteropServices.COMException) { /* Another program has the clipboard for a moment; copying again works. */ }
    }

    // ---- Space Map ----

    private void SpaceActionClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        if (model.ScanOverlay) model.StopScan(); else Run(model.ScanAgainAsync, "reading the drive");
    }

    private void DriveClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && Row<DriveRow>(sender) is { } drive) Run(() => model.OpenTargetAsync(drive.Root), "reading the drive");
    }

    private void CloseMapClick(object sender, RoutedEventArgs e) => Model?.CloseMap();

    // A click on the empty part of the address bar (not on a folder in it) turns it into text.
    private void AddressTapped(object sender, TappedRoutedEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, sender); node = VisualTreeHelper.GetParent(node))
            if (node is Button) return;
        if (Model is not { HasMap: true } model) return;
        AddressBox.Text = model.CurrentPath;
        CrumbBar.Visibility = Visibility.Collapsed;
        AddressEditFrame.Visibility = Visibility.Visible;
        AddressBox.Visibility = Visibility.Visible;
        AddressBox.Focus(FocusState.Programmatic);
        AddressBox.SelectAll();
    }

    private void EndAddressEdit()
    {
        AddressBox.Visibility = Visibility.Collapsed;
        AddressEditFrame.Visibility = Visibility.Collapsed;
        CrumbBar.Visibility = Visibility.Visible;
    }

    private void AddressKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            var typed = AddressBox.Text;
            EndAddressEdit();
            if (Model is { } model) Run(() => model.GoToPathAsync(typed), "reading the folder");
        }
        else if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; EndAddressEdit(); }
    }

    private void AddressLostFocus(object sender, RoutedEventArgs e) => EndAddressEdit();

    private void AddSpaceFolderClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(model.AddSpaceFolderAsync, "adding a folder"); }

    private void SpaceFolderClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && Row<SpaceFolderRow>(sender) is { } folder) Run(() => model.OpenTargetAsync(folder.Path), "reading the folder");
    }

    private void RemoveSpaceFolderClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && Row<SpaceFolderRow>(sender) is { } folder) model.RemoveSpaceFolder(folder);
    }
    private void ScanCancelled(object sender, RoutedEventArgs e) => Model?.StopScan();
    private void UpClick(object sender, RoutedEventArgs e) => Model?.GoUp();
    private void CrumbClick(object sender, RoutedEventArgs e) { if (Row<CrumbItem>(sender) is { } crumb) Model?.Navigate(crumb.NodeId); }

    private void ListChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } && Enum.TryParse<SpaceList>(tag, out var next)) model.List = next;
    }

    // A folder line goes into the folder; a file line shows the file in Explorer.
    private void RowClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || Row<SpaceRow>(sender) is not { } row) return;
        if (!row.IsFolder) { model.RevealNode(row.NodeId); return; }
        // The list is far below the map; going into the folder shows the new map and the top of the new list instead of wherever the old scroll position falls.
        model.OpenNode(row.NodeId);
        SpaceScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void RowOpenClick(object sender, RoutedEventArgs e) { if (Row<SpaceRow>(sender) is { } row) Model?.RevealNode(row.NodeId); }
    private void LargeOpenClick(object sender, RoutedEventArgs e) { if (Row<LargeFileRow>(sender) is { } row) Model?.Reveal(row.Item.Path, isFile: true); }
    private void LargeCopyClick(object sender, RoutedEventArgs e) { if (Row<LargeFileRow>(sender) is { } row) Copy(row.Item.Path); }

    private void LargeQuarantineClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && Row<LargeFileRow>(sender) is { } row) Run(() => model.QuarantineLargeFileAsync(row), "moving a file to the undo folder");
    }

    // ---- Virtual Disks ----

    private void RefreshDisksClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(() => model.RefreshDisksAsync(), "looking for virtual disks"); }
    private void AddDiskClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(model.AddDiskAsync, "adding a virtual disk"); }
    private void OpenDiskFolderClick(object sender, RoutedEventArgs e) { if (Row<DiskRow>(sender) is { } row) Model?.OpenDiskFolder(row); }

    private void CompactClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && Row<DiskRow>(sender) is { } row) Run(() => model.CompactAsync(row), "compacting a virtual disk");
    }

    private void DiskToggled(object sender, RoutedEventArgs e) { if (Row<DiskRow>(sender) is { } row) row.Expanded = !row.Expanded; }
    private void CopyDiskPathClick(object sender, RoutedEventArgs e) { if (Row<DiskRow>(sender) is { } row) Copy(row.Path); }

    private void DeleteDiskClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && Row<DiskRow>(sender) is { } row) Run(() => model.DeleteDiskAsync(row), "deleting a virtual disk");
    }

    // ---- Duplicates ----

    private void DuplicateActionClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        if (model.DuplicateOverlay) model.StopDuplicates(); else Run(model.FindDuplicatesAsync, "looking for duplicates");
    }

    private void DuplicatesCancelled(object sender, RoutedEventArgs e) => Model?.StopDuplicates();
    private void AddDuplicateFolderClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        FoldersFlyout.Hide(); // a light-dismiss popup must not be open while the Win32 folder picker is
        Run(model.AddFolderAsync, "choosing a folder");
    }
    private void ToggleAllFoldersClick(object sender, RoutedEventArgs e) => Model?.ToggleAllFolders();
    private void QuarantineClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(model.QuarantineAsync, "moving duplicates to the undo folder"); }
    private void EmptyHeldClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(model.EmptyHeldAsync, "emptying the undo folder"); }
    private void UndoBatchClick(object sender, RoutedEventArgs e) { if (Model is { } model && Row<HeldBatchRow>(sender) is { } row) Run(() => model.UndoBatchAsync(row.Batch), "putting files back"); }
    private void DeleteHeldClick(object sender, RoutedEventArgs e) { if (Model is { } model && Row<HeldBatchRow>(sender) is { } row) Run(() => model.DeleteHeldAsync(row.Batch), "deleting held files"); }
    private void GroupToggled(object sender, RoutedEventArgs e) { if (Row<DuplicateGroupRow>(sender) is { } group) group.Expanded = !group.Expanded; }
    private void FileOpenClick(object sender, RoutedEventArgs e) { if (Row<DuplicateFileRow>(sender) is { } file) Model?.Reveal(file.Path, isFile: true); }
    private void RemoveDuplicateFolderClick(object sender, RoutedEventArgs e) { if (Row<FolderChip>(sender) is { } chip) Model?.RemoveFolder(chip); }

    // The two option buttons open a plain menu of their choices, the current one marked, built when it opens so it always matches the model.
    private void MinSizeMenuOpening(object sender, object e)
    {
        if (sender is MenuFlyout menu && Model is { } model) FillChoices(menu, model.MinSizeNames.Select(x => "≥ " + x).ToList(), model.MinSizeIndex, i => model.MinSizeIndex = i);
    }

    private void KeepMenuOpening(object sender, object e)
    {
        if (sender is MenuFlyout menu && Model is { } model) FillChoices(menu, model.KeepNames, model.KeepIndex, i => model.KeepIndex = i);
    }

    private static void FillChoices(MenuFlyout menu, IReadOnlyList<string> names, int chosen, Action<int> choose)
    {
        menu.Items.Clear();
        var group = "choices-" + menu.GetHashCode().ToString(System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < names.Count; i++)
        {
            var index = i;
            var item = new RadioMenuFlyoutItem { Text = names[i], GroupName = group, IsChecked = i == chosen };
            item.Click += (_, _) => choose(index);
            menu.Items.Add(item);
        }
    }
}
