using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

// The Duplicates tab: files that are exact copies, and moving the extra copies to the undo folder. Also the Undo tab, which lists everything this page has held.
public sealed partial class StorageViewModel
{
    private static readonly string[] ShortKeepNames = ["Oldest", "Newest", "Shortest path"];
    private CancellationTokenSource? findWork;
    private bool finding, holding, foundOnce, bulk;
    private int minSizeIndex, keepIndex;
    private string findHeading = "", findCounter = "";
    private long selectedBytes;
    private int selectedCount, heldFiles;
    private long heldBytes;
    private HeldBatch? latestHeld;
    private List<HeldBatchRow> heldRows = [];
    private readonly HashSet<string> openHeld = new(StringComparer.Ordinal);
    private IReadOnlyList<DuplicateGroup> beforeHold = [];
    private string? beforeHoldId;

    public ObservableCollection<FolderChip> Chips { get; } = [];
    public IReadOnlyList<string> MinSizeNames { get; }
    public IReadOnlyList<string> KeepNames { get; } = ["Keep oldest", "Keep newest", "Keep shortest path"];
    public BulkObservableCollection<DuplicateGroupRow> Groups { get; } = new();
    public BulkObservableCollection<object> UndoList { get; } = new();

    public int MinSizeIndex { get => minSizeIndex; set { if (Set(ref minSizeIndex, Math.Clamp(value, 0, MinSizeNames.Count - 1))) { Changed(nameof(MinSizeLabel)); Changed(nameof(MinSizeTip)); } } }
    public int KeepIndex { get => keepIndex; set { if (Set(ref keepIndex, Math.Clamp(value, 0, KeepNames.Count - 1))) { Changed(nameof(KeepLabel)); Changed(nameof(KeepTip)); SelectExtras(); } } }
    /// <summary>The two option buttons beside the folders say only the value; the words for what it means are in their tooltips.</summary>
    public string MinSizeLabel => $"≥ {MinSizeNames[minSizeIndex]}";
    public string MinSizeTip => $"Only compare files of {MinSizeNames[minSizeIndex]} or more";
    public string KeepLabel => ShortKeepNames[keepIndex];
    public string KeepTip => $"{KeepNames[keepIndex]}: that copy stays unticked in every group";
    private DuplicateKeep KeepRule => (DuplicateKeep)keepIndex;

    public string FindHeading { get => findHeading; private set => Set(ref findHeading, value); }
    public string FindCounter { get => findCounter; private set => Set(ref findCounter, value); }
    public bool DuplicateOverlay => finding;
    public bool CanChangeDuplicateOptions => !finding && !holding;
    public string DuplicateActionLabel => finding ? "Stop" : foundOnce ? "Search again" : "Find duplicates";
    public bool CanDuplicateAction => finding || (!holding && Chips.Any(x => x.IsSelected));
    public Visibility DuplicatesEmptyVisibility => !finding && Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string DuplicatesEmptyTitle => foundOnce ? "No duplicates found" : "Find files that are exact copies";
    public string DuplicatesEmptyText => foundOnce ? "Nothing in these folders is the same as anything else." : "Choose the folders to look in, then press Find duplicates.";
    public Visibility GroupsVisibility => Groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string QuarantineLabel => selectedCount > 0 ? $"Quarantine {selectedCount:N0} · {StorageText.Size(selectedBytes)}" : "Quarantine";
    public bool CanQuarantine => selectedCount > 0 && !holding && !finding;

    public string UndoTabTitle => heldRows.Count > 0 ? $"Undo ({heldRows.Count:N0})" : "Undo";
    public string UndoSummary => heldFiles == 0 ? "" : $"{heldFiles:N0} {(heldFiles == 1 ? "file" : "files")} · {StorageText.Size(heldBytes)} held for 14 days";
    public Visibility UndoEmptyVisibility => heldFiles == 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool CanEmptyHeld => heldFiles > 0 && !Busy && !finding;
    public bool CanChangeHeld => !Busy && !finding;

    private IEnumerable<StatItem> DuplicateStats()
    {
        if (Groups.Count == 0) yield break;
        yield return new StatItem("Groups", Groups.Count.ToString("N0"));
        yield return new StatItem("Copies", Groups.Sum(x => x.Files.Count).ToString("N0"));
        yield return new StatItem("Wasted", StorageText.Size(Groups.Sum(x => x.Group.WastedBytes)));
    }

    /// <summary>How many of the folders are switched on, and the words the Folders button and its flyout say about it.</summary>
    public int SelectedFolderCount => Chips.Count(x => x.IsSelected);
    public string FoldersLabel => SelectedFolderCount switch
    {
        0 => "No folders",
        1 => Chips.First(x => x.IsSelected).Label,
        var count => $"{count} folders"
    };
    public string FoldersSummary => $"{SelectedFolderCount} of {Chips.Count} included";
    public string FoldersTip => SelectedFolderCount == 0
        ? "No folders selected — choose at least one folder to search"
        : "Looking in " + string.Join(", ", Chips.Where(x => x.IsSelected).Select(x => x.Label));
    public string FoldersAutomationName => $"Folders to look in: {FoldersLabel}";
    public string ToggleAllFoldersLabel => Chips.Count > 0 && Chips.All(x => x.IsSelected) ? "Clear all" : "Select all";

    private bool chipBatch;

    private void ChipChanged()
    {
        if (chipBatch) return;
        foreach (var name in new[] { nameof(CanDuplicateAction), nameof(SelectedFolderCount), nameof(FoldersLabel), nameof(FoldersSummary), nameof(FoldersTip), nameof(FoldersAutomationName), nameof(ToggleAllFoldersLabel) }) Changed(name);
    }

    /// <summary>Switches every folder on, or all of them off when they are all on already. The change is announced once, after the last folder.</summary>
    public void ToggleAllFolders()
    {
        if (finding || holding) return;
        var select = !Chips.All(x => x.IsSelected);
        chipBatch = true;
        try { foreach (var chip in Chips) chip.IsSelected = select; }
        finally { chipBatch = false; }
        ChipChanged();
    }

    private FolderChip ChipFor(string folder)
    {
        var chip = Chips.FirstOrDefault(x => string.Equals(x.Path, folder, StringComparison.OrdinalIgnoreCase));
        if (chip is null) Chips.Add(chip = new FolderChip(folder, System.IO.Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } name ? name : folder, custom: true, ChipChanged));
        return chip;
    }

    /// <summary>Takes a folder that was added by hand off the list. The personal folders stay; they are only switched off.</summary>
    public void RemoveFolder(FolderChip chip)
    {
        if (finding || holding || !chip.IsCustom) return;
        if (Chips.Remove(chip)) ChipChanged();
    }

    public async Task AddFolderAsync()
    {
        if (finding || holding) return;
        if (await pickFolder().ConfigureAwait(true) is not { Length: > 0 } folder) return;
        ChipFor(folder).IsSelected = true;
    }

    /// <summary>Looks for copies in just one folder: the "Find duplicates here" of a tile or a line. Switches to the Duplicates tab.</summary>
    public Task FindDuplicatesInAsync(string folder)
    {
        if (finding || holding) return Task.CompletedTask;
        var chip = ChipFor(folder);
        foreach (var other in Chips) other.IsSelected = other == chip;
        Tab = StorageTab.Duplicates;
        return FindDuplicatesAsync();
    }

    public void StopDuplicates() { if (finding) findWork?.Cancel(); }

    public async Task FindDuplicatesAsync()
    {
        if (finding || holding || lifetime.IsCancellationRequested) return;
        var folders = Chips.Where(x => x.IsSelected).Select(x => x.Path).ToList();
        if (folders.Count == 0) { toasts.Show("storage-dup", ToastKind.Info, "Choose a folder first", "Pick at least one folder to look in."); return; }
        findWork?.Dispose(); findWork = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = findWork.Token;
        finding = true; FindHeading = "Looking through folders"; FindCounter = "";
        SetStatus(StorageTab.Duplicates, CleanupTone.Info, "Working", "Looking for files that are exact copies…");
        NotifyDuplicates(); NotifyBusy();
        try
        {
            var options = new DuplicateOptions(folders, DuplicateOptions.MinimumSizes[minSizeIndex]);
            var result = await engine.FindDuplicatesAsync(options, new Reporter<DuplicateProgress>(value => post(() =>
            {
                if (!finding) return;
                FindHeading = value.Phase;
                FindCounter = value.Total > 0 ? $"{value.Done:N0} of {value.Total:N0} files" : value.Done > 0 ? $"{value.Done:N0} files" : "";
            })), token).ConfigureAwait(true);
            foundOnce = true;
            ShowGroups(result.Groups);
            var summary = result.Groups.Count == 0 ? "No duplicates were found." : $"{result.Groups.Count:N0} {(result.Groups.Count == 1 ? "group" : "groups")}, {StorageText.Size(result.WastedBytes)} wasted by the extra copies.";
            var skipped = result.Unreadable > 0 ? $" {result.Unreadable:N0} files could not be read and were left out." : "";
            SetStatus(StorageTab.Duplicates, result.Unreadable > 0 ? CleanupTone.Warn : CleanupTone.Good, result.Unreadable > 0 ? "Needs a look" : "Search finished", summary + skipped,
                result.Groups.Count > 0 ? "Exact copies across selected folders." + skipped : null);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Duplicate search finished", $"{summary} {result.FilesChecked:N0} files looked at in {result.Elapsed.TotalSeconds:0.0} s.");
        }
        catch (OperationCanceledException) { SetStatus(StorageTab.Duplicates, CleanupTone.Warn, "Search stopped", "The search was stopped before it finished."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(StorageTab.Duplicates, CleanupTone.Warn, "Needs a look", "The search could not finish: " + ToastPolicy.Brief(ex.Message));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Duplicate search could not finish", ex.Message);
        }
        finally { finding = false; NotifyDuplicates(); NotifyBusy(); }
    }

    private void ShowGroups(IReadOnlyList<DuplicateGroup> groups)
    {
        Groups.Reset(groups.Select(x => new DuplicateGroupRow(x, Recount)));
        SelectExtras();
    }

    /// <summary>Ticks every copy but the one the keep rule picks, in every group. One copy of each is always left unticked.</summary>
    private void SelectExtras()
    {
        bulk = true;
        foreach (var group in Groups)
        {
            var keeper = DuplicateSelection.Keeper(group.Group, KeepRule);
            foreach (var file in group.Files) file.IsSelected = !ReferenceEquals(file.File, keeper);
        }
        bulk = false;
        Recount();
    }

    private void Recount()
    {
        if (bulk) return;
        var chosen = Groups.SelectMany(x => x.Files).Where(x => x.IsSelected).ToList();
        selectedCount = chosen.Count; selectedBytes = chosen.Sum(x => x.File.Length);
        NotifyDuplicates();
    }

    /// <summary>
    /// Moves the ticked copies to the undo folder. If ticking has left a group with no copy at all, that is said first and needs a yes of its own: it is the one way to lose a file for good by mistake.
    /// </summary>
    public async Task QuarantineAsync()
    {
        if (holding || finding || selectedCount == 0 || lifetime.IsCancellationRequested) return;
        var groups = Groups.Where(x => x.Files.Any(y => y.IsSelected)).ToList();
        var emptied = groups.Where(x => x.AllSelected).ToList();
        if (emptied.Count > 0)
        {
            var names = string.Join(", ", emptied.Take(3).Select(x => x.Name)) + (emptied.Count > 3 ? $" and {emptied.Count - 3} more" : "");
            if (!await confirm("Move every copy?", $"Every copy of {names} is ticked, so none would stay where it is. They all go to the undo folder for 14 days.", "Move all copies").ConfigureAwait(true)) return;
        }
        var chosen = groups.SelectMany(x => x.Files).Where(x => x.IsSelected).Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var snapshot = Groups.Select(x => x.Group).ToList();
        holding = true; NotifyDuplicates(); NotifyBusy();
        DuplicateHoldResult result;
        try { result = await Task.Run(() => quarantiner.Hold(groups.Select(x => x.Group).ToList(), chosen, allowWholeGroups: emptied.Count > 0, lifetime.Token)).ConfigureAwait(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            toasts.Show("storage-dup", ToastKind.Warning, "The copies could not be moved", ToastPolicy.Brief(ex.Message));
            return;
        }
        finally { holding = false; NotifyDuplicates(); NotifyBusy(); }
        if (result.Held > 0) { beforeHold = snapshot; beforeHoldId = result.BatchId; ForgetScansHolding(chosen); }
        RemoveHeldFromGroups();
        RefreshHeld();
        ReportHold(result, "Duplicates");
    }

    /// <summary>The files that were moved are gone from their places; groups left with fewer than two copies are no longer duplicates.</summary>
    private void RemoveHeldFromGroups()
    {
        var remaining = new List<DuplicateGroup>();
        foreach (var group in Groups.Select(x => x.Group))
        {
            var files = group.Files.Where(x => File.Exists(x.Path)).ToList();
            if (files.Count >= 2) remaining.Add(group with { Files = files });
        }
        ShowGroups(remaining);
        NotifyStatus();
    }

    private void ReportHold(DuplicateHoldResult result, string what)
    {
        var left = result.Refused + result.Changed + result.Failed;
        var detail = result.Held > 0 ? $"{StorageText.Size(result.HeldBytes)} held for 14 days. Space is freed when they expire, or sooner with Empty now." : "";
        if (left > 0) detail += (detail.Length > 0 ? " " : "") + $"{left:N0} left alone: changed since the search, in use, or the last copy.";
        if (result.Held > 0)
        {
            SetStatus(StorageTab.Duplicates, left > 0 ? CleanupTone.Warn : CleanupTone.Good, left > 0 ? "Needs a look" : "Moved to the undo folder", $"{result.Held:N0} files moved. {detail}");
            toasts.Show("storage-dup", left > 0 ? ToastKind.Warning : ToastKind.Success, $"{result.Held:N0} {(result.Held == 1 ? "file" : "files")} moved to the undo folder", detail, "Undo", UndoHeldAsync, 14);
            log.Write(ActivityLevel.Success, ActivityArea.App, $"{what}: files moved to the undo folder", $"{result.Held:N0} files, {StorageText.Size(result.HeldBytes)}.");
        }
        else toasts.Show("storage-dup", ToastKind.Info, "Nothing was moved", detail);
    }

    /// <summary>Moves one big file from the largest-files list to the undo folder, after asking.</summary>
    public async Task QuarantineLargeFileAsync(LargeFileRow row)
    {
        if (holding || finding || lifetime.IsCancellationRequested) return;
        if (!await confirm($"Move {row.Name}?", $"It goes to the undo folder for 14 days, where Undo puts it back. Nothing is deleted yet.\n\n{row.Item.Path}", "Move").ConfigureAwait(true)) return;
        holding = true; NotifyDuplicates(); NotifyBusy();
        DuplicateHoldResult result;
        try { result = await Task.Run(() => quarantiner.HoldFile(new DuplicateFile(row.Item.Path, row.Item.LogicalBytes, row.Item.Modified))).ConfigureAwait(true); }
        finally { holding = false; NotifyDuplicates(); NotifyBusy(); }
        if (result.Held > 0) { Largest.Remove(row); ForgetScansHolding([row.Item.Path]); }
        RefreshHeld();
        ReportHold(result, "Storage");
    }

    // ---- The undo folder ----

    public void RefreshHeld()
    {
        foreach (var row in UndoList.OfType<HeldBatchRow>())
            if (row.IsOpen) openHeld.Add(row.Id); else openHeld.Remove(row.Id);
        var batches = undo.List().Where(x => x.Source is not null && DuplicateQuarantiner.Sources.Contains(x.Source)).ToList();
        heldFiles = batches.Sum(x => x.Files); heldBytes = batches.Sum(x => x.Bytes);
        latestHeld = batches.OrderByDescending(x => x.Created).FirstOrDefault();
        heldRows = batches.Select(x => new HeldBatchRow(x, openHeld.Contains(x.Id))).ToList();
        UndoList.Sync(GroupHeld(heldRows), HeldKey);
        SetStatus(StorageTab.Undo, CleanupTone.Info, heldFiles == 0 ? "Nothing held" : "Held for 14 days",
            heldFiles == 0 ? "Files you move from duplicates or the largest-files list wait here for 14 days." : $"{UndoSummary}. Undo puts a batch back. Empty now deletes them.",
            heldFiles == 0 ? null : "Undo puts a batch back. Empty now deletes them.");
        foreach (var name in new[] { nameof(UndoTabTitle), nameof(UndoSummary), nameof(UndoEmptyVisibility), nameof(CanEmptyHeld) }) Changed(name);
    }

    private IEnumerable<StatItem> UndoStats()
    {
        if (heldFiles == 0) yield break;
        yield return new StatItem("Files", heldFiles.ToString("N0"));
        yield return new StatItem("Held", StorageText.Size(heldBytes));
        yield return new StatItem("Batches", heldRows.Count.ToString("N0"));
    }

    private static object HeldKey(object row) => row is HeldDateHeader header ? "header:" + header.Label : row is HeldBatchRow held ? held.Id : row;

    /// <summary>Newest first, under a label for each day: Today, Yesterday, then the older buckets the Repair lists use.</summary>
    private static List<object> GroupHeld(IReadOnlyList<HeldBatchRow> rows)
    {
        var now = DateTimeOffset.Now;
        var result = new List<object>();
        foreach (var group in rows.GroupBy(x => ArchiveDates.Bucket(x.Created, now)).OrderBy(g => g.Key.Order))
        {
            var items = group.OrderByDescending(x => x.Created).ToList();
            result.Add(new HeldDateHeader(group.Key.Label, items.Count, items.Count == 0 ? "" : StorageText.Size(items.Sum(x => x.Bytes))));
            result.AddRange(items);
        }
        return result;
    }

    /// <summary>Puts the newest batch back. The toast after a move offers this, so the last thing done can be undone without opening the tab.</summary>
    public Task UndoHeldAsync() => latestHeld is { } batch ? UndoBatchAsync(batch) : Task.CompletedTask;

    /// <summary>Puts one batch back exactly where it was.</summary>
    public async Task UndoBatchAsync(HeldBatch batch)
    {
        if (Busy || lifetime.IsCancellationRequested) return;
        holding = true; NotifyBusy();
        RestoreResult restored;
        try { restored = await Task.Run(() => undo.Restore(batch.Id)).ConfigureAwait(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            toasts.Show("storage-dup", ToastKind.Warning, "Undo could not finish", ToastPolicy.Brief(ex.Message));
            return;
        }
        finally { holding = false; NotifyBusy(); }
        // The files are back where they were, and which scan holds them is not known, so none of what is in memory can be trusted.
        if (restored.Restored > 0) ForgetAllScans();
        // Only the search this batch came from is put back on screen. Undoing an older move, or a large file, leaves the groups as they are.
        if (beforeHoldId == batch.Id && restored.Restored > 0) ShowGroups(beforeHold.Where(x => x.Files.Count(y => File.Exists(y.Path)) >= 2).ToList());
        if (beforeHoldId == batch.Id) { beforeHold = []; beforeHoldId = null; }
        RefreshHeld();
        var summary = restored.Conflicts > 0 ? $"Restored {restored.Restored:N0} files. {restored.Conflicts:N0} were left held because a file already exists there." : $"Restored {restored.Restored:N0} files.";
        toasts.Show("storage-dup", restored.Conflicts > 0 ? ToastKind.Warning : ToastKind.Success, "Moved files put back", summary);
        log.Write(ActivityLevel.Info, ActivityArea.App, "Storage undo", summary);
    }

    /// <summary>Deletes one held batch now, after asking. The rest of the undo folder stays.</summary>
    public async Task DeleteHeldAsync(HeldBatch batch)
    {
        if (Busy || lifetime.IsCancellationRequested) return;
        var name = batch.Items.Count == 1 ? System.IO.Path.GetFileName(batch.Items[0].Original) : $"{batch.Files:N0} files";
        if (!await confirm($"Delete {name}?", $"{StorageText.Size(batch.Bytes)} is deleted for good. This cannot be undone.", "Delete now").ConfigureAwait(true)) return;
        holding = true; NotifyBusy();
        bool removed;
        try { removed = await Task.Run(() => undo.DeleteBatch(batch.Id)).ConfigureAwait(true); }
        finally { holding = false; NotifyBusy(); }
        if (beforeHoldId == batch.Id) { beforeHold = []; beforeHoldId = null; }
        RefreshHeld();
        toasts.Show("storage-dup", removed ? ToastKind.Success : ToastKind.Info, removed ? $"{StorageText.Size(batch.Bytes)} freed" : "Nothing was deleted", removed ? $"{name} was removed." : "Those files could not be removed.");
        log.Write(ActivityLevel.Info, ActivityArea.App, "Storage undo batch deleted", $"{name}, {StorageText.Size(batch.Bytes)}.");
    }

    /// <summary>Deletes everything held, now, to get the space back at once. Asks first, because this one cannot be undone.</summary>
    public async Task EmptyHeldAsync()
    {
        if (Busy || heldFiles == 0) return;
        if (!await confirm("Empty the undo folder?", $"{heldFiles:N0} files ({StorageText.Size(heldBytes)}) are deleted for good. This cannot be undone.", "Delete now").ConfigureAwait(true)) return;
        var removed = 0; var freed = heldBytes;
        holding = true; NotifyBusy();
        try
        {
            foreach (var batch in undo.List().Where(x => x.Source is not null && DuplicateQuarantiner.Sources.Contains(x.Source)).ToList())
                if (await Task.Run(() => undo.DeleteBatch(batch.Id)).ConfigureAwait(true)) removed += batch.Files;
        }
        finally { holding = false; NotifyBusy(); }
        beforeHold = [];
        beforeHoldId = null;
        RefreshHeld();
        toasts.Show("storage-dup", removed > 0 ? ToastKind.Success : ToastKind.Info, removed > 0 ? $"{StorageText.Size(freed)} freed" : "Nothing was deleted", removed > 0 ? $"{removed:N0} files were removed." : "The held files could not be removed.");
        log.Write(ActivityLevel.Info, ActivityArea.App, "Storage undo folder emptied", $"{removed:N0} files, {StorageText.Size(freed)}.");
    }

    private void NotifyDuplicates()
    {
        foreach (var name in new[] { nameof(DuplicateOverlay), nameof(CanChangeDuplicateOptions), nameof(DuplicateActionLabel), nameof(CanDuplicateAction), nameof(DuplicatesEmptyVisibility), nameof(DuplicatesEmptyTitle), nameof(DuplicatesEmptyText),
            nameof(GroupsVisibility), nameof(QuarantineLabel), nameof(CanQuarantine),
            nameof(SelectedFolderCount), nameof(FoldersLabel), nameof(FoldersSummary), nameof(FoldersTip), nameof(FoldersAutomationName), nameof(ToggleAllFoldersLabel) }) Changed(name);
        NotifyStatus();
    }
}
