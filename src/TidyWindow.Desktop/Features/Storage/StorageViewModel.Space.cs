using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

// The Space Map tab: pick a drive or a folder, read it, and walk down the map.
public sealed partial class StorageViewModel
{
    private const int CategoriesShown = 6;
    private CancellationTokenSource? scanWork;
    private long scanGeneration;
    private bool scanning;
    private string? target, scanNote;
    private SpaceTree? tree;
    private int currentId;
    private SpaceList list;
    private string scanHeading = "", scanCounter = "";

    public ObservableCollection<DriveRow> Drives { get; } = [];
    public BulkObservableCollection<CrumbItem> Crumbs { get; } = new();
    public BulkObservableCollection<SpaceRow> Rows { get; } = new();
    public BulkObservableCollection<LargeFileRow> Largest { get; } = new();
    public BulkObservableCollection<CategoryRow> Categories { get; } = new();
    public IReadOnlyList<TreemapItem> TreemapItems { get; private set; } = [];
    public long TreemapRemainder { get; private set; }
    public SmallItemsRow? SmallItems { get; private set; }

    public bool HasMap => tree is not null;
    // Before a map exists the drives sit in the middle of the page; once there is one they move to the top above it.
    public VerticalAlignment SpaceAlignment => HasMap ? VerticalAlignment.Top : VerticalAlignment.Center;
    public Visibility PickerVisibility => HasMap ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>The full path of the folder the map is showing, for the address bar to edit.</summary>
    public string CurrentPath => tree is null ? "" : tree.PathOf(currentId);
    public Visibility MapVisibility => HasMap ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SpaceEmptyVisibility => !HasMap && !scanning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SmallItemsVisibility => SmallItems is null ? Visibility.Collapsed : Visibility.Visible;
    public bool ScanOverlay => scanning;
    public string ScanHeading { get => scanHeading; private set => Set(ref scanHeading, value); }
    public string ScanCounter { get => scanCounter; private set => Set(ref scanCounter, value); }
    public string ScanText => scanning && target is not null ? $"Reading {target}" : "";
    public string? Target => target;
    public bool CanGoUp => tree is not null && currentId != tree.Root.Id;
    public bool CanPickFolder => !scanning;
    public bool CanSpaceAction => scanning || target is not null;
    public string SpaceActionLabel => scanning ? "Stop" : "Scan again";

    public SpaceList List
    {
        get => list;
        set { if (Set(ref list, value)) { Changed(nameof(FoldersVisibility)); Changed(nameof(FilesVisibility)); Changed(nameof(FoldersActive)); Changed(nameof(FilesActive)); } }
    }
    public Visibility FoldersVisibility => list == SpaceList.Folders ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FilesVisibility => list == SpaceList.Files ? Visibility.Visible : Visibility.Collapsed;
    public bool FoldersActive => list == SpaceList.Folders;
    public bool FilesActive => list == SpaceList.Files;
    public string MapTitle => tree?.Find(currentId)?.Name ?? "";
    public string MapSubtitle => tree is null || tree.Find(currentId) is not { } node ? "" : $"{StorageText.Size(node.AllocatedBytes)} · {node.FileCount:N0} files · {node.FolderCount:N0} folders";

    private IEnumerable<StatItem> SpaceStats()
    {
        if (tree is not { } map) yield break;
        var result = map.Result;
        yield return new StatItem("Found", StorageText.Size(result.ScannedAllocatedBytes));
        yield return new StatItem("Files", result.TotalFiles.ToString("N0"));
        yield return new StatItem("Took", result.Elapsed.TotalSeconds < 10 ? $"{result.Elapsed.TotalSeconds:0.0} s" : $"{result.Elapsed.TotalSeconds:0} s");
    }

    public void RefreshDrives()
    {
        var found = engine.Drives();
        Drives.Clear();
        foreach (var drive in found) Drives.Add(new DriveRow(drive) { IsSelected = IsTarget(drive.Root) });
    }

    /// <summary>Asks for a folder and sizes it. Cancelling the picker does nothing.</summary>
    public async Task PickFolderAsync()
    {
        if (scanning) return;
        if (await pickFolder().ConfigureAwait(true) is { Length: > 0 } folder) await ScanAsync(folder).ConfigureAwait(true);
    }

    /// <summary>What was typed in the address bar: a folder of the map is gone into, any other folder is read. Nothing happens for a path that is not there.</summary>
    public async Task GoToPathAsync(string typed)
    {
        var path = typed.Trim().Trim('"');
        if (path.Length == 0 || scanning) return;
        try { path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Length == 2 && path[1] == ':' ? path + '\\' : path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { toasts.Show("storage-path", ToastKind.Info, "That is not a path", ToastCenter.Flat(typed)); return; }
        if (tree?.FindFolder(path) is { } node) { Navigate(node.Id); return; }
        if (!Directory.Exists(path)) { toasts.Show("storage-path", ToastKind.Info, "That folder is not there", path); return; }
        await ScanAsync(path).ConfigureAwait(true);
    }

    /// <summary>Leaves the map and shows the drives again.</summary>
    public void CloseMap()
    {
        if (scanning) return;
        scanGeneration++;
        tree = null; target = null; currentId = 0; SmallItems = null; TreemapItems = []; TreemapRemainder = 0;
        Crumbs.Reset([]); Rows.Reset([]); Largest.Reset([]); Categories.Reset([]);
        foreach (var row in Drives) row.IsSelected = false;
        SetStatus(StorageTab.SpaceMap, CleanupTone.Info, "Ready", "Pick a drive or a folder to read.");
        NotifySpace();
        NotifyStatus();
    }

    public Task ScanAgainAsync() => scanning ? Task.CompletedTask : target is { } path ? ScanAsync(path) : Task.CompletedTask;

    /// <summary>Stops the scan in progress. What had been read is thrown away; the map shown before it stays.</summary>
    public void StopScan() { if (scanning) scanWork?.Cancel(); }

    public async Task ScanAsync(string path)
    {
        if (scanning || lifetime.IsCancellationRequested) return;
        var current = ++scanGeneration;
        scanWork?.Dispose(); scanWork = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = scanWork.Token;
        target = path; scanning = true; ScanHeading = "Reading the drive"; ScanCounter = "";
        foreach (var row in Drives) row.IsSelected = IsTarget(row.Root);
        SetStatus(StorageTab.SpaceMap, CleanupTone.Info, "Working", $"Reading {path}…");
        NotifySpace();
        try
        {
            var outcome = await engine.ScanAsync(path, new Reporter<SpaceScanProgress>(value => post(() =>
            {
                if (current != scanGeneration) return;
                ScanHeading = value.Phase;
                ScanCounter = value.RecordsScanned > 0 ? $"{value.RecordsScanned:N0} items" : "";
            })), token).ConfigureAwait(true);
            if (current != scanGeneration) return;
            Show(outcome);
        }
        catch (OperationCanceledException)
        {
            SetStatus(StorageTab.SpaceMap, CleanupTone.Warn, "Scan stopped", tree is null ? "The scan was stopped before it finished." : "The scan was stopped. The map shown is from before.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(StorageTab.SpaceMap, CleanupTone.Warn, "Needs a look", "The scan could not finish: " + ToastPolicy.Brief(ex.Message));
            toasts.Show("storage-scan", ToastKind.Warning, "The scan could not finish", ToastPolicy.Brief(ex.Message));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Storage scan could not finish", ex.Message);
        }
        finally
        {
            if (current == scanGeneration) { scanning = false; NotifySpace(); NotifyBusy(); }
        }
    }

    private bool IsTarget(string root) => target is not null && string.Equals(root.TrimEnd('\\'), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private void Show(SpaceScanOutcome outcome)
    {
        var result = outcome.Result;
        tree = new SpaceTree(result);
        scanNote = outcome.Note;
        Categories.Reset(result.CategoryBytes.OrderByDescending(x => x.Value).Take(CategoriesShown).Select(x => new CategoryRow(x.Key, x.Value, result.ScannedAllocatedBytes)));
        Navigate(tree.Root.Id);
        var problems = new List<string>();
        if (scanNote is not null) problems.Add(scanNote);
        if (result.AccessDeniedCount > 0) problems.Add($"{result.AccessDeniedCount:N0} folders could not be opened, so their size is missing.");
        var summary = $"{StorageText.Size(result.ScannedAllocatedBytes)} in {result.TotalFiles:N0} files, read in {result.Elapsed.TotalSeconds:0.0} s.";
        SetStatus(StorageTab.SpaceMap, problems.Count > 0 ? CleanupTone.Warn : CleanupTone.Good, problems.Count > 0 ? "Needs a look" : "Scan finished", string.Join(" ", problems.Prepend(summary)));
        log.Write(ActivityLevel.Info, ActivityArea.App, "Storage scan finished", $"{result.TargetPath}: {summary} Method: {result.Method}.");
    }

    /// <summary>Shows one folder of the scanned tree: its tiles, its ranked lines and the way back up.</summary>
    public void Navigate(int id)
    {
        if (tree?.Find(id) is not { IsFile: false } folder) return;
        currentId = id;
        var children = tree.Children(id);
        TreemapItems = children.Select(x => new TreemapItem(x.Id, x.Name, x.AllocatedBytes, tree.CategoryOf(x), !x.IsFile)).ToList();
        TreemapRemainder = tree.Remainder(id);
        var trail = tree.TrailTo(id);
        Crumbs.Reset(trail.Select((x, i) => new CrumbItem(x.Name, x.Id, i == trail.Count - 1)));
        var largest = children.Count > 0 ? children[0].AllocatedBytes : 0;
        Rows.Reset(children.Select(x => new SpaceRow(x, tree.CategoryOf(x), folder.AllocatedBytes, largest)));
        SmallItems = TreemapRemainder > 0 ? new SmallItemsRow(TreemapRemainder, folder.AllocatedBytes) : null;
        // The ranked files are the drive's biggest; inside a folder only the ones in it are shown.
        var here = tree.PathOf(id);
        Largest.Reset(tree.Result.LargestFiles.Where(x => SpaceTree.IsInside(x.Path, here)).Select(x => new LargeFileRow(x)));
        NotifySpace();
        NotifyStatus();
    }

    /// <summary>Goes into a folder of the map. A file does nothing.</summary>
    public void OpenNode(int id) => Navigate(id);

    public void GoUp() { if (tree?.Find(currentId) is { ParentId: >= 0 } node) Navigate(node.ParentId); }

    /// <summary>The path of a tile or a line, for opening it, copying it or searching it for duplicates.</summary>
    public string? PathOfNode(int id) => tree?.Find(id) is null ? null : tree.PathOf(id);

    public void RevealNode(int id)
    {
        if (tree?.Find(id) is { } node) Reveal(tree.PathOf(id), node.IsFile);
    }

    /// <summary>What a tile's tooltip says besides its size: how much is inside a folder, or when a file last changed.</summary>
    public string DescribeTile(TreemapTile tile) => tree?.Find(tile.NodeId) is not { } node || tile.IsOther ? ""
        : node.IsFile ? (node.Modified is { } when ? $"Changed {when.ToLocalTime():d MMM yyyy}" : "") : $"{node.FileCount:N0} files · {node.FolderCount:N0} folders";

    public void RunTileCommand(TreemapTile tile, TreemapCommand command)
    {
        if (PathOfNode(tile.NodeId) is not { } path) return;
        if (command == TreemapCommand.Open) Reveal(path, !tile.IsFolder);
        else if (command == TreemapCommand.FindDuplicates) _ = FindDuplicatesInAsync(path);
    }

    /// <summary>A tile was clicked: a folder is gone into, a file is shown in Explorer.</summary>
    public void InvokeTile(TreemapTile tile)
    {
        if (tile.IsOther) return;
        if (tile.IsFolder) OpenNode(tile.NodeId); else RevealNode(tile.NodeId);
    }

    private void NotifySpace()
    {
        foreach (var name in new[] { nameof(HasMap), nameof(SpaceAlignment), nameof(PickerVisibility), nameof(CurrentPath), nameof(MapVisibility), nameof(SpaceEmptyVisibility), nameof(SmallItemsVisibility), nameof(SmallItems), nameof(TreemapItems), nameof(TreemapRemainder), nameof(CanGoUp),
            nameof(MapTitle), nameof(MapSubtitle), nameof(ScanOverlay), nameof(ScanText), nameof(SpaceActionLabel), nameof(CanSpaceAction), nameof(CanPickFolder) }) Changed(name);
    }
}
