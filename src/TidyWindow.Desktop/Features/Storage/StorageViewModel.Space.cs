using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

// The Space Map tab: pick a drive or a folder, read it, and walk down the map.
public sealed partial class StorageViewModel
{
    private const int CategoriesShown = 6;
    /// <summary>The most tiles handed to the map for one folder. The rest of a bigger folder joins what is left over, so a folder of thousands of subfolders is still drawn at once.</summary>
    internal const int MaxMapTiles = 64;
    /// <summary>How many of the biggest folders on the map also show what is inside them, and how many things they show.</summary>
    private const int PreviewFolders = 16, PreviewItems = 6;
    /// <summary>How many finished scans are kept to be shown again without reading anything: the drives and a few folders.</summary>
    private const int CachedScans = 8;
    private readonly Dictionary<string, CachedSpaceScan> scanCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> scanCacheOrder = [];
    private CancellationTokenSource? scanWork;
    private long scanGeneration;
    private bool scanning;
    private string? target, scanNote;
    private SpaceTree? tree;
    private int currentId;
    private SpaceTree? shownTree;
    private SpaceList list;
    private TreemapColorMode colorMode;
    private AppTheme? palette;
    private string scanHeading = "", scanCounter = "";

    public ObservableCollection<DriveRow> Drives { get; } = [];
    /// <summary>The folders the person added to the root page, shown beside the drives.</summary>
    public ObservableCollection<SpaceFolderRow> AddedFolders { get; } = [];
    public Visibility AddedFoldersVisibility => AddedFolders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    private readonly string? foldersFilePath;
    private bool foldersLoaded;
    public BulkObservableCollection<CrumbItem> Crumbs { get; } = new();
    public BulkObservableCollection<SpaceRow> Rows { get; } = new();
    public BulkObservableCollection<LargeFileRow> Largest { get; } = new();
    public BulkObservableCollection<CategoryRow> Categories { get; } = new();
    public IReadOnlyList<TreemapItem> TreemapItems { get; private set; } = [];
    public long TreemapRemainder { get; private set; }
    /// <summary>The map of the folder being looked at, in one piece, with which way the page moved to reach it. The control lays out from this once per change.</summary>
    public TreemapSnapshot? TreemapSnapshot { get; private set; }

    /// <summary>Whether tiles are tinted by the kind of file in them or one colour per folder.</summary>
    public TreemapColorMode TreemapColorMode
    {
        get => colorMode;
        set { if (Set(ref colorMode, value)) { Changed(nameof(ColorByType)); Changed(nameof(ColorByFolder)); } }
    }
    public bool ColorByType => colorMode == TreemapColorMode.Category;
    public bool ColorByFolder => colorMode == TreemapColorMode.Folder;

    /// <summary>The theme the colour key is drawn in. Asked again by the page whenever the theme changes.</summary>
    internal void UseTheme(AppTheme theme)
    {
        palette = theme;
        foreach (var row in Categories) row.UpdateTheme(theme);
    }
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
    public string ScanText => scanning && target is not null ? L.Format("storage.reading", ("target", target)) : "";
    public string? Target => target;
    public bool CanGoUp => tree is not null && currentId != tree.Root.Id;
    public bool CanPickFolder => !scanning;
    public bool CanSpaceAction => scanning || target is not null;
    public string SpaceActionLabel => scanning ? L.Get("common.stop") : L.Get("storage.scan_again");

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
    public string MapSubtitle => tree is null || tree.Find(currentId) is not { } node ? "" : L.Plural("storage.files_folders", node.FileCount, ("count", node.FileCount.ToString("N0", L.Culture)), ("size", StorageText.Size(node.AllocatedBytes)), ("folderCount", node.FolderCount.ToString("N0", L.Culture)));

    /// <summary>A finished scan of a drive or folder, kept so opening it again is instant. <paramref name="Path"/> is what was scanned.</summary>
    private sealed record CachedSpaceScan(string Path, SpaceTree Tree, string? Note);

    /// <summary>How long a scan took, in the unit that reads best: milliseconds when it was quick (a refresh from the change journal is), seconds otherwise.</summary>
    internal static string TookText(TimeSpan elapsed) => elapsed.TotalMilliseconds < 1000 ? L.Format("storage.ms", ("round", Math.Clamp((int)Math.Round(elapsed.TotalMilliseconds), 1, 999)))
        : elapsed.TotalSeconds < 10 ? $"{elapsed.TotalSeconds:0.0} s" : $"{elapsed.TotalSeconds:0} s";

    private IEnumerable<StatItem> SpaceStats()
    {
        if (tree is not { } map) yield break;
        var result = map.Result;
        yield return new StatItem(L.Get("storage.found"), StorageText.Size(result.ScannedAllocatedBytes));
        yield return new StatItem(L.Get("storage.files_2"), result.TotalFiles.ToString("N0"));
        yield return new StatItem(L.Get("storage.took"), TookText(result.Elapsed));
    }

    public void RefreshDrives()
    {
        var found = engine.Drives();
        Drives.Clear();
        foreach (var drive in found) Drives.Add(new DriveRow(drive) { IsSelected = IsTarget(drive.Root) });
        SyncFolders();
    }

    private static bool SamePath(string first, string second) => string.Equals(first.TrimEnd('\\'), second.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Brings the added folders' cards up to date: which one is open, and what the last read of each found.</summary>
    private void SyncFolders()
    {
        foreach (var row in AddedFolders)
        {
            row.IsSelected = IsTarget(row.Path);
            if (scanCache.TryGetValue(CacheKey(row.Path), out var cached)) row.SetScan(cached.Tree.Result.ScannedAllocatedBytes, cached.Tree.Result.TotalFiles);
        }
    }

    /// <summary>Asks for a folder and puts it on the root page beside the drives, ready to be read or taken off again. Cancelling the picker, or choosing one that is already there, changes nothing.</summary>
    public async Task AddSpaceFolderAsync()
    {
        if (scanning) return;
        LoadAddedFolders();
        if (await pickFolder().ConfigureAwait(true) is not { Length: > 0 } picked) return;
        string folder;
        var typed = picked.Trim().Trim('"');
        // A bare "d:" means that drive's current folder to Windows, not the drive; the card is for the whole drive.
        if (typed.Length == 2 && typed[1] == ':') typed += '\\';
        try { folder = CacheKey(Path.GetFullPath(typed)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        if (AddedFolders.Any(x => SamePath(x.Path, folder)) || Drives.Any(x => SamePath(x.Root, folder)))
        {
            toasts.Show("storage-folder", ToastKind.Info, L.Get("storage.that_folder_is_already_on_the_page"), ToastCenter.Flat(folder));
            return;
        }
        AddedFolders.Add(new SpaceFolderRow(folder));
        Changed(nameof(AddedFoldersVisibility));
        SyncFolders();
        SaveAddedFolders();
    }

    /// <summary>Takes a folder off the root page. Only the card goes; the folder and what is in it are not touched.</summary>
    public void RemoveSpaceFolder(SpaceFolderRow folder)
    {
        if (scanning || !AddedFolders.Remove(folder)) return;
        Changed(nameof(AddedFoldersVisibility));
        SaveAddedFolders();
    }

    /// <summary>Reads the kept folders once, skipping any that are not there any more.</summary>
    private void LoadAddedFolders()
    {
        if (foldersLoaded) return;
        foldersLoaded = true;
        if (foldersFilePath is null || !File.Exists(foldersFilePath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<string[]>(File.ReadAllText(foldersFilePath)) ?? [];
            foreach (var path in saved)
            {
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;
                var folder = CacheKey(path);
                if (!AddedFolders.Any(x => SamePath(x.Path, folder)) && !Drives.Any(x => SamePath(x.Root, folder))) AddedFolders.Add(new SpaceFolderRow(folder));
            }
            Changed(nameof(AddedFoldersVisibility));
            SyncFolders();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException) { /* An unreadable file just means no kept folders. */ }
    }

    /// <summary>Writes the folders to a temporary file and moves it into place, so a crash half-way never leaves a broken list.</summary>
    private void SaveAddedFolders()
    {
        if (foldersFilePath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(foldersFilePath)!);
            var temporary = foldersFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(AddedFolders.Select(x => x.Path).ToArray()));
            File.Move(temporary, foldersFilePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The folders added to Storage Lens could not be saved", ex.Message);
        }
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
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { toasts.Show("storage-path", ToastKind.Info, L.Get("storage.that_is_not_a_path"), ToastCenter.Flat(typed)); return; }
        if (tree?.FindFolder(path) is { } node) { Navigate(node.Id); return; }
        // A folder inside a drive or folder read earlier is in memory too, as long as the map kept it.
        if (Recall(path) is { } remembered) { Restore(remembered.Scan, remembered.Folder); return; }
        if (!Directory.Exists(path)) { toasts.Show("storage-path", ToastKind.Info, L.Get("storage.that_folder_is_not_there"), path); return; }
        await ScanAsync(path).ConfigureAwait(true);
    }

    /// <summary>
    /// Opens a drive or folder. One that was read before (or that lies inside one that was) is shown again from memory at once; anything else is read. "Scan again" is how what is
    /// remembered is brought up to date.
    /// </summary>
    public async Task OpenTargetAsync(string path)
    {
        if (scanning || lifetime.IsCancellationRequested) return;
        if (Recall(path) is { } remembered) { Restore(remembered.Scan, remembered.Folder); return; }
        await ScanAsync(path).ConfigureAwait(true);
    }

    /// <summary>The scan in memory that has the folder, and the folder's number in its map (null when the folder is the scan's own root).</summary>
    private (CachedSpaceScan Scan, int? Folder)? Recall(string path)
    {
        var key = CacheKey(path);
        if (scanCache.TryGetValue(key, out var exact)) return (exact, null);
        // The most recently used scan that has the folder wins.
        for (var i = scanCacheOrder.Count - 1; i >= 0; i--)
        {
            var candidate = scanCache[scanCacheOrder[i]];
            if (candidate.Tree.FindFolder(path) is { } node) return (candidate, node.Id);
        }
        return null;
    }

    private void Restore(CachedSpaceScan cached, int? folder)
    {
        scanGeneration++;
        target = cached.Path;
        Touch(CacheKey(cached.Path));
        foreach (var row in Drives) row.IsSelected = IsTarget(row.Root);
        SyncFolders();
        Present(cached.Tree, cached.Note, remembered: true);
        if (folder is { } id) Navigate(id);
    }

    private static string CacheKey(string path)
    {
        try { path = Path.GetFullPath(path.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { path = path.Trim(); }
        return path.Length > 3 ? path.TrimEnd('\\') : path;
    }

    private void Touch(string key) { scanCacheOrder.Remove(key); scanCacheOrder.Add(key); }

    private void Remember(string path, SpaceTree built, string? note)
    {
        // What was kept of anything inside this is older than this, and must not be shown in its place.
        ForgetScansInside(path);
        var key = CacheKey(path);
        scanCache[key] = new CachedSpaceScan(path, built, note);
        Touch(key);
        while (scanCacheOrder.Count > CachedScans) { scanCache.Remove(scanCacheOrder[0]); scanCacheOrder.RemoveAt(0); }
    }

    private void ForgetScansInside(string folder)
    {
        foreach (var key in scanCacheOrder.Where(x => SpaceTree.IsInside(scanCache[x].Path, folder)).ToList()) { scanCache.Remove(key); scanCacheOrder.Remove(key); }
    }

    /// <summary>Forgets every scan in memory that holds one of these paths, because the files there have been moved or put back and what was remembered no longer matches the drive.</summary>
    private void ForgetScansHolding(IEnumerable<string> paths)
    {
        var moved = paths.ToList();
        foreach (var key in scanCacheOrder.Where(x => moved.Any(y => SpaceTree.IsInside(y, scanCache[x].Path))).ToList()) { scanCache.Remove(key); scanCacheOrder.Remove(key); }
    }

    private void ForgetAllScans() { scanCache.Clear(); scanCacheOrder.Clear(); }

    /// <summary>Leaves the map and shows the drives again. What was read stays in memory, so picking the same drive again is instant.</summary>
    public void CloseMap()
    {
        if (scanning) return;
        scanGeneration++;
        tree = null; shownTree = null; target = null; currentId = 0; SmallItems = null; TreemapItems = []; TreemapRemainder = 0; TreemapSnapshot = null;
        Crumbs.Reset([]); Rows.Reset([]); Largest.Reset([]); Categories.Reset([]);
        foreach (var row in Drives) row.IsSelected = false;
        SyncFolders();
        SetStatus(StorageTab.SpaceMap, CleanupTone.Info, L.Get("storage.ready"), L.Get("storage.pick_a_drive_or_a_folder_to_read"));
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
        target = path; scanning = true; ScanHeading = L.Get("storage.reading_the_drive"); ScanCounter = "";
        foreach (var row in Drives) row.IsSelected = IsTarget(row.Root);
        SyncFolders();
        SetStatus(StorageTab.SpaceMap, CleanupTone.Info, L.Get("storage.working"), L.Format("storage.reading_2", ("path", path)));
        NotifySpace();
        try
        {
            var outcome = await engine.ScanAsync(path, new Reporter<SpaceScanProgress>(value => post(() =>
            {
                if (current != scanGeneration) return;
                ScanHeading = value.Phase;
                ScanCounter = value.RecordsScanned > 0 ? L.Plural("storage.items_2", value.RecordsScanned, ("count", value.RecordsScanned.ToString("N0", L.Culture))) : "";
            })), token).ConfigureAwait(true);
            if (current != scanGeneration) return;
            // Laying a whole drive's nodes out for walking is real work; it is done off the page's thread so the progress overlay keeps moving.
            var built = await Task.Run(() => new SpaceTree(outcome.Result), token).ConfigureAwait(true);
            if (current != scanGeneration) return;
            Show(outcome, built);
        }
        catch (OperationCanceledException)
        {
            SetStatus(StorageTab.SpaceMap, CleanupTone.Warn, L.Get("storage.scan_stopped"), tree is null ? L.Get("storage.the_scan_was_stopped_before_it_finished") : L.Get("storage.the_scan_was_stopped_the_map_shown_is"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(StorageTab.SpaceMap, CleanupTone.Warn, L.Get("storage.needs_a_look"), L.Get("storage.the_scan_could_not_finish") + ToastPolicy.Brief(LocalizableText.Describe(ex)));
            toasts.Show("storage-scan", ToastKind.Warning, L.Get("storage.the_scan_could_not_finish_2"), ToastPolicy.Brief(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Storage scan could not finish", ex.Message);
        }
        finally
        {
            if (current == scanGeneration) { scanning = false; NotifySpace(); NotifyBusy(); }
        }
    }

    private bool IsTarget(string root) => target is not null && string.Equals(root.TrimEnd('\\'), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private void Show(SpaceScanOutcome outcome, SpaceTree built)
    {
        var result = outcome.Result;
        Remember(target ?? result.TargetPath, built, outcome.Note);
        SyncFolders();
        Present(built, outcome.Note, remembered: false);
        log.Write(ActivityLevel.Info, ActivityArea.App, "Storage scan finished", $"{result.TargetPath}: {StorageText.Size(result.ScannedAllocatedBytes)} in {result.TotalFiles:N0} files. Method: {result.Method}.");
    }

    /// <summary>Puts a finished scan on the page: the map, the kinds of file and what the scan has to say about itself. Returns the one-line summary.</summary>
    private string Present(SpaceTree built, string? note, bool remembered)
    {
        var result = built.Result;
        tree = built;
        scanNote = note;
        Categories.Reset(result.CategoryBytes.OrderByDescending(x => x.Value).Take(CategoriesShown).Select(x => new CategoryRow(x.Key, x.Value, result.ScannedAllocatedBytes, palette)));
        Navigate(built.Root.Id);
        // A new map changes more than a step into a folder does: the page's whole state is announced once.
        NotifySpace();
        var problems = new List<string>();
        if (scanNote is not null) problems.Add(scanNote);
        if (result.AccessDeniedCount > 0) problems.Add(L.Plural("storage.folders_could_not_be_opened_so_their_size", result.AccessDeniedCount, ("count", result.AccessDeniedCount.ToString("N0", L.Culture))));
        var summary = remembered ? L.Plural("storage.in_files_as_last_read_scan_again_to_check", result.TotalFiles, ("count", result.TotalFiles.ToString("N0", L.Culture)), ("size", StorageText.Size(result.ScannedAllocatedBytes)))
            : L.Plural("storage.in_files_read_in", result.TotalFiles, ("count", result.TotalFiles.ToString("N0", L.Culture)), ("size", StorageText.Size(result.ScannedAllocatedBytes)), ("tookText", TookText(result.Elapsed)));
        // The stat strip already shows the size, the file count and the time, so the popup only adds where it looked and anything that went wrong.
        var detail = problems.Count > 0 ? $"{result.TargetPath} · {string.Join(" ", problems)}"
            : remembered ? L.Format("storage.as_last_read_scan_again_to_check_for", ("targetPath", result.TargetPath)) : result.TargetPath;
        SetStatus(StorageTab.SpaceMap, problems.Count > 0 ? CleanupTone.Warn : CleanupTone.Good, problems.Count > 0 ? L.Get("storage.needs_a_look") : L.Get("storage.scan_finished"), string.Join(" ", problems.Prepend(summary)), detail);
        return summary;
    }

    /// <summary>Shows one folder of the scanned tree: its tiles, its ranked lines and the way back up.</summary>
    public void Navigate(int id)
    {
        if (tree?.Find(id) is not { IsFile: false } folder) return;
        var direction = DirectionTo(id);
        currentId = id; shownTree = tree;
        var children = tree.Children(id);

        // The map is handed the biggest folders only; what a huge folder has beyond them is counted in what is left over, so the map still adds up to the folder.
        var shown = Math.Min(children.Count, MaxMapTiles);
        var items = new List<TreemapItem>(shown);
        long beyond = 0;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (i >= shown) { beyond += child.AllocatedBytes; continue; }
            items.Add(new TreemapItem(child.Id, child.Name, child.AllocatedBytes, tree.CategoryOf(child), !child.IsFile, !child.IsFile && i < PreviewFolders ? PreviewOf(child) : null));
        }
        var smaller = tree.Remainder(id);
        TreemapItems = items;
        TreemapRemainder = smaller + beyond;
        TreemapSnapshot = new TreemapSnapshot(id, items, TreemapRemainder, direction);

        var trail = tree.TrailTo(id);
        Crumbs.Reset(trail.Select((x, i) => new CrumbItem(x.Name, x.Id, i == trail.Count - 1)));
        var largest = children.Count > 0 ? children[0].AllocatedBytes : 0;
        Rows.Reset(children.Select(x => new SpaceRow(x, tree.CategoryOf(x), folder.AllocatedBytes, largest)));
        SmallItems = smaller > 0 ? new SmallItemsRow(smaller, folder.AllocatedBytes) : null;
        // The ranked files are the drive's biggest; inside a folder only the ones in it are shown.
        var here = tree.PathOf(id);
        Largest.Reset(tree.Result.LargestFiles.Where(x => SpaceTree.IsInside(x.Path, here)).Select(x => new LargeFileRow(x)));
        NotifyNavigation();
    }

    /// <summary>Which way a step went: +1 into a folder below the one shown, -1 up to one above it, 0 for anything else (a new map, another branch, the same folder again).</summary>
    private int DirectionTo(int id)
    {
        if (tree is null || !ReferenceEquals(shownTree, tree) || id == currentId) return 0;
        if (IsBelow(id, currentId)) return 1;
        return IsBelow(currentId, id) ? -1 : 0;
    }

    /// <summary>True when <paramref name="descendant"/> is somewhere inside <paramref name="ancestor"/>.</summary>
    private bool IsBelow(int descendant, int ancestor)
    {
        var steps = 0;
        for (var node = tree?.Find(descendant); node is { ParentId: >= 0 } && steps++ < 256; node = tree!.Find(node.ParentId))
            if (node.ParentId == ancestor) return true;
        return false;
    }

    /// <summary>What a folder's tile shows of what is inside it: its biggest few contents, and one more block for the rest when there is any.</summary>
    private List<TreemapPreview>? PreviewOf(SpaceNode folder)
    {
        var inside = tree!.Children(folder.Id);
        if (inside.Count == 0) return null;
        var preview = new List<TreemapPreview>(PreviewItems + 1);
        long listed = 0;
        for (var i = 0; i < Math.Min(inside.Count, PreviewItems); i++)
        {
            preview.Add(new TreemapPreview(inside[i].Name, inside[i].AllocatedBytes, tree.CategoryOf(inside[i]), !inside[i].IsFile));
            listed += inside[i].AllocatedBytes;
        }
        if (folder.AllocatedBytes > listed) preview.Add(new TreemapPreview(SquarifiedTreemap.OtherName, folder.AllocatedBytes - listed, FileCategory.Other, false));
        return preview;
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
        : node.IsFile ? (node.Modified is { } when ? L.Format("storage.changed_2", ("toLocalTime", when.ToLocalTime().ToString("d MMM yyyy", L.Culture))) : "") : L.Plural("storage.files_folders_2", node.FileCount, ("count", node.FileCount.ToString("N0", L.Culture)), ("folderCount", node.FolderCount.ToString("N0", L.Culture)));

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

    /// <summary>Only what a step into another folder changes. The scan's own numbers, its status and the page's layout stay as they were, so none of that is announced (or rebuilt) on a click.</summary>
    private void NotifyNavigation()
    {
        foreach (var name in new[] { nameof(CurrentPath), nameof(SmallItemsVisibility), nameof(SmallItems), nameof(TreemapItems), nameof(TreemapRemainder), nameof(TreemapSnapshot), nameof(CanGoUp), nameof(MapTitle), nameof(MapSubtitle) }) Changed(name);
    }

    private void NotifySpace()
    {
        foreach (var name in new[] { nameof(HasMap), nameof(SpaceAlignment), nameof(PickerVisibility), nameof(CurrentPath), nameof(MapVisibility), nameof(SpaceEmptyVisibility), nameof(SmallItemsVisibility), nameof(SmallItems), nameof(TreemapItems), nameof(TreemapRemainder), nameof(TreemapSnapshot), nameof(CanGoUp),
            nameof(MapTitle), nameof(MapSubtitle), nameof(ScanOverlay), nameof(ScanText), nameof(SpaceActionLabel), nameof(CanSpaceAction), nameof(CanPickFolder) }) Changed(name);
    }
}
