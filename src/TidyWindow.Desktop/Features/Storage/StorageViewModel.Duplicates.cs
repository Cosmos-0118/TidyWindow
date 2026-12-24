using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

// The Duplicates tab: files that are exact copies, and moving the extra copies to the undo folder. Also the Undo tab, which lists everything this page has held.
public sealed partial class StorageViewModel
{
    private static string[] ShortKeepNames => [L.Get("storage.oldest"), L.Get("storage.newest"), L.Get("storage.shortest_path")];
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
    public IReadOnlyList<string> KeepNames => [L.Get("storage.keep_oldest"), L.Get("storage.keep_newest"), L.Get("storage.keep_shortest_path")];
    public BulkObservableCollection<DuplicateGroupRow> Groups { get; } = new();
    public BulkObservableCollection<object> UndoList { get; } = new();

    public int MinSizeIndex { get => minSizeIndex; set { if (Set(ref minSizeIndex, Math.Clamp(value, 0, MinSizeNames.Count - 1))) { Changed(nameof(MinSizeLabel)); Changed(nameof(MinSizeTip)); } } }
    public int KeepIndex { get => keepIndex; set { if (Set(ref keepIndex, Math.Clamp(value, 0, KeepNames.Count - 1))) { Changed(nameof(KeepLabel)); Changed(nameof(KeepTip)); SelectExtras(); } } }
    /// <summary>The two option buttons beside the folders say only the value; the words for what it means are in their tooltips.</summary>
    public string MinSizeLabel => $"≥ {MinSizeNames[minSizeIndex]}";
    public string MinSizeTip => L.Format("storage.only_compare_files_of_or_more", ("minSizeIndex", MinSizeNames[minSizeIndex]));
    public string KeepLabel => ShortKeepNames[keepIndex];
    public string KeepTip => L.Format("storage.that_copy_stays_unticked_in_every_group", ("keepIndex", KeepNames[keepIndex]));
    private DuplicateKeep KeepRule => (DuplicateKeep)keepIndex;

    public string FindHeading { get => findHeading; private set => Set(ref findHeading, value); }
    public string FindCounter { get => findCounter; private set => Set(ref findCounter, value); }
    public bool DuplicateOverlay => finding;
    public bool CanChangeDuplicateOptions => !finding && !holding;
    public string DuplicateActionLabel => finding ? L.Get("common.stop") : foundOnce ? L.Get("storage.search_again") : L.Get("storage.find_duplicates");
    public bool CanDuplicateAction => finding || (!holding && Chips.Any(x => x.IsSelected));
    public Visibility DuplicatesEmptyVisibility => !finding && Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string DuplicatesEmptyTitle => foundOnce ? L.Get("storage.no_duplicates_found") : L.Get("storage.find_files_that_are_exact_copies");
    public string DuplicatesEmptyText => foundOnce ? L.Get("storage.nothing_in_these_folders_is_the_same_as") : L.Get("storage.choose_the_folders_to_look_in_then_press");
    public Visibility GroupsVisibility => Groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string QuarantineLabel => selectedCount > 0 ? L.Format("storage.quarantine_2", ("selectedCount", selectedCount.ToString("N0", L.Culture)), ("size", StorageText.Size(selectedBytes))) : L.Get("storage.quarantine");
    public bool CanQuarantine => selectedCount > 0 && !holding && !finding;

    public string UndoTabTitle => heldRows.Count > 0 ? L.Format("storage.undo", ("count", heldRows.Count.ToString("N0", L.Culture))) : L.Get("common.undo");
    public string UndoTabCount => heldRows.Count.ToString("N0", L.Culture);
    public Visibility UndoTabCountVisibility => heldRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string UndoSummary => heldFiles == 0 ? "" : L.Plural("storage.files_held_for_14_days", heldFiles, ("count", heldFiles.ToString("N0", L.Culture)), ("size", StorageText.Size(heldBytes)));
    public Visibility UndoEmptyVisibility => heldFiles == 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool CanEmptyHeld => heldFiles > 0 && !Busy && !finding;
    public bool CanChangeHeld => !Busy && !finding;

    private IEnumerable<StatItem> DuplicateStats()
    {
        if (Groups.Count == 0) yield break;
        yield return new StatItem(L.Get("storage.groups"), Groups.Count.ToString("N0"));
        yield return new StatItem(L.Get("storage.copies"), Groups.Sum(x => x.Files.Count).ToString("N0"));
        yield return new StatItem(L.Get("storage.wasted_2"), StorageText.Size(Groups.Sum(x => x.Group.WastedBytes)));
    }

    /// <summary>How many of the folders are switched on, and the words the Folders button and its flyout say about it.</summary>
    public int SelectedFolderCount => Chips.Count(x => x.IsSelected);
    public string FoldersLabel => SelectedFolderCount switch
    {
        0 => L.Get("storage.no_folders"),
        1 => Chips.First(x => x.IsSelected).Label,
        var count => L.Plural("storage.folders", count)
    };
    public string FoldersSummary => L.Format("storage.of_included", ("selectedFolderCount", SelectedFolderCount), ("count", Chips.Count));
    public string FoldersTip => SelectedFolderCount == 0
        ? L.Get("storage.no_folders_selected_choose_at_least_one")
        : L.Get("storage.looking_in") + string.Join(", ", Chips.Where(x => x.IsSelected).Select(x => x.Label));
    public string FoldersAutomationName => L.Format("storage.folders_to_look_in_2", ("foldersLabel", FoldersLabel));
    public string ToggleAllFoldersLabel => Chips.Count > 0 && Chips.All(x => x.IsSelected) ? L.Get("storage.clear_all") : L.Get("common.select_all");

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
        if (folders.Count == 0) { toasts.Show("storage-dup", ToastKind.Info, L.Get("storage.choose_a_folder_first"), L.Get("storage.pick_at_least_one_folder_to_look_in")); return; }
        findWork?.Dispose(); findWork = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = findWork.Token;
        finding = true; FindHeading = L.Get("storage.looking_through_folders"); FindCounter = "";
        SetStatus(StorageTab.Duplicates, CleanupTone.Info, L.Get("storage.working"), L.Get("storage.looking_for_files_that_are_exact_copies"));
        NotifyDuplicates(); NotifyBusy();
        try
        {
            var options = new DuplicateOptions(folders, DuplicateOptions.MinimumSizes[minSizeIndex]);
            var result = await engine.FindDuplicatesAsync(options, new Reporter<DuplicateProgress>(value => post(() =>
            {
                if (!finding) return;
                FindHeading = value.Phase;
                FindCounter = value.Total > 0 ? L.Plural("storage.of_files", value.Total, ("count", value.Total.ToString("N0", L.Culture)), ("done", value.Done.ToString("N0", L.Culture))) : value.Done > 0 ? L.Plural("storage.files", value.Done, ("count", value.Done.ToString("N0", L.Culture))) : "";
            })), token).ConfigureAwait(true);
            foundOnce = true;
            ShowGroups(result.Groups);
            var summary = result.Groups.Count == 0 ? L.Get("storage.no_duplicates_were_found") : L.Plural("storage.groups_wasted_by_the_extra_copies", result.Groups.Count, ("count", result.Groups.Count.ToString("N0", L.Culture)), ("size", StorageText.Size(result.WastedBytes)));
            var skipped = result.Unreadable > 0 ? L.Plural("storage.files_could_not_be_read_and_were_left_out", result.Unreadable, ("count", result.Unreadable.ToString("N0", L.Culture))) : "";
            SetStatus(StorageTab.Duplicates, result.Unreadable > 0 ? CleanupTone.Warn : CleanupTone.Good, result.Unreadable > 0 ? L.Get("storage.needs_a_look") : L.Get("storage.search_finished"), summary + skipped,
                result.Groups.Count > 0 ? L.Get("storage.exact_copies_across_selected_folders") + skipped : null);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Duplicate search finished", $"{result.Groups.Count:N0} groups, {StorageText.Size(result.WastedBytes)} wasted by the extra copies. {result.FilesChecked:N0} files looked at in {result.Elapsed.TotalSeconds:0.0} s.");
        }
        catch (OperationCanceledException) { SetStatus(StorageTab.Duplicates, CleanupTone.Warn, L.Get("storage.search_stopped"), L.Get("storage.the_search_was_stopped_before_it_finished")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(StorageTab.Duplicates, CleanupTone.Warn, L.Get("storage.needs_a_look"), L.Get("storage.the_search_could_not_finish") + ToastPolicy.Brief(LocalizableText.Describe(ex)));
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
            var names = string.Join(", ", emptied.Take(3).Select(x => x.Name)) + (emptied.Count > 3 ? L.Format("storage.and_more_2", ("count", emptied.Count - 3)) : "");
            if (!await confirm(L.Get("storage.move_every_copy"), L.Format("storage.every_copy_of_is_ticked_so_none_would", ("names", names)), L.Get("storage.move_all_copies")).ConfigureAwait(true)) return;
        }
        var chosen = groups.SelectMany(x => x.Files).Where(x => x.IsSelected).Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var snapshot = Groups.Select(x => x.Group).ToList();
        holding = true; NotifyDuplicates(); NotifyBusy();
        DuplicateHoldResult result;
        try { result = await Task.Run(() => quarantiner.Hold(groups.Select(x => x.Group).ToList(), chosen, allowWholeGroups: emptied.Count > 0, lifetime.Token)).ConfigureAwait(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            toasts.Show("storage-dup", ToastKind.Warning, L.Get("storage.the_copies_could_not_be_moved"), ToastPolicy.Brief(LocalizableText.Describe(ex)));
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
        var detail = result.Held > 0 ? L.Format("storage.held_for_14_days_space_is_freed_when_they", ("size", StorageText.Size(result.HeldBytes))) : "";
        if (left > 0) detail += (detail.Length > 0 ? " " : "") + L.Format("storage.left_alone_changed_since_the_search_in", ("left", left.ToString("N0", L.Culture)));
        if (result.Held > 0)
        {
            SetStatus(StorageTab.Duplicates, left > 0 ? CleanupTone.Warn : CleanupTone.Good, left > 0 ? L.Get("storage.needs_a_look") : L.Get("storage.moved_to_the_undo_folder"), L.Plural("storage.files_moved", result.Held, ("count", result.Held.ToString("N0", L.Culture)), ("detail", detail)));
            toasts.Show("storage-dup", left > 0 ? ToastKind.Warning : ToastKind.Success, L.Plural("storage.files_moved_to_the_undo_folder", result.Held, ("count", result.Held.ToString("N0", L.Culture))), detail, L.Get("common.undo"), UndoHeldAsync, 14);
            log.Write(ActivityLevel.Success, ActivityArea.App, $"{what}: files moved to the undo folder", $"{result.Held:N0} files, {StorageText.Size(result.HeldBytes)}.");
        }
        else toasts.Show("storage-dup", ToastKind.Info, L.Get("storage.nothing_was_moved"), detail);
    }

    /// <summary>Moves one big file from the largest-files list to the undo folder, after asking.</summary>
    public async Task QuarantineLargeFileAsync(LargeFileRow row)
    {
        if (holding || finding || lifetime.IsCancellationRequested) return;
        if (!await confirm(L.Format("storage.move", ("name", row.Name)), L.Format("storage.it_goes_to_the_undo_folder_for_14_days", ("path", row.Item.Path)), L.Get("storage.move_2")).ConfigureAwait(true)) return;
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
        SetStatus(StorageTab.Undo, CleanupTone.Info, heldFiles == 0 ? L.Get("storage.nothing_held") : L.Get("storage.held_for_14_days"),
            heldFiles == 0 ? L.Get("storage.files_you_move_from_duplicates_or_the") : L.Format("storage.undo_puts_a_batch_back_empty_now_deletes", ("undoSummary", UndoSummary)),
            heldFiles == 0 ? null : L.Get("storage.undo_puts_a_batch_back_empty_now_deletes_2"));
        foreach (var name in new[] { nameof(UndoTabTitle), nameof(UndoTabCount), nameof(UndoTabCountVisibility), nameof(UndoSummary), nameof(UndoEmptyVisibility), nameof(CanEmptyHeld) }) Changed(name);
    }

    private IEnumerable<StatItem> UndoStats()
    {
        if (heldFiles == 0) yield break;
        yield return new StatItem(L.Get("storage.files_2"), heldFiles.ToString("N0"));
        yield return new StatItem(L.Get("storage.held"), StorageText.Size(heldBytes));
        yield return new StatItem(L.Get("storage.batches"), heldRows.Count.ToString("N0"));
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
            toasts.Show("storage-dup", ToastKind.Warning, L.Get("storage.undo_could_not_finish"), ToastPolicy.Brief(LocalizableText.Describe(ex)));
            return;
        }
        finally { holding = false; NotifyBusy(); }
        // The files are back where they were, and which scan holds them is not known, so none of what is in memory can be trusted.
        if (restored.Restored > 0) ForgetAllScans();
        // Only the search this batch came from is put back on screen. Undoing an older move, or a large file, leaves the groups as they are.
        if (beforeHoldId == batch.Id && restored.Restored > 0) ShowGroups(beforeHold.Where(x => x.Files.Count(y => File.Exists(y.Path)) >= 2).ToList());
        if (beforeHoldId == batch.Id) { beforeHold = []; beforeHoldId = null; }
        RefreshHeld();
        var summary = restored.Conflicts > 0 ? L.Plural("storage.restored_files_were_left_held_because_a", restored.Restored, ("count", restored.Restored.ToString("N0", L.Culture)), ("conflicts", restored.Conflicts.ToString("N0", L.Culture))) : L.Plural("storage.restored_files", restored.Restored, ("count", restored.Restored.ToString("N0", L.Culture)));
        toasts.Show("storage-dup", restored.Conflicts > 0 ? ToastKind.Warning : ToastKind.Success, L.Get("storage.moved_files_put_back"), summary);
        log.Write(ActivityLevel.Info, ActivityArea.App, "Storage undo", $"Restored {restored.Restored:N0} files. {restored.Conflicts:N0} were left held because a file already exists there.");
    }

    /// <summary>Deletes one held batch now, after asking. The rest of the undo folder stays.</summary>
    public async Task DeleteHeldAsync(HeldBatch batch)
    {
        if (Busy || lifetime.IsCancellationRequested) return;
        var name = batch.Items.Count == 1 ? System.IO.Path.GetFileName(batch.Items[0].Original) : L.Plural("storage.files_3", batch.Files, ("count", batch.Files.ToString("N0", L.Culture)));
        if (!await confirm(L.Format("storage.delete_2", ("name", name)), L.Format("storage.is_deleted_for_good_this_cannot_be_undone", ("size", StorageText.Size(batch.Bytes))), L.Get("storage.delete_now")).ConfigureAwait(true)) return;
        holding = true; NotifyBusy();
        bool removed;
        try { removed = await Task.Run(() => undo.DeleteBatch(batch.Id)).ConfigureAwait(true); }
        finally { holding = false; NotifyBusy(); }
        if (beforeHoldId == batch.Id) { beforeHold = []; beforeHoldId = null; }
        RefreshHeld();
        toasts.Show("storage-dup", removed ? ToastKind.Success : ToastKind.Info, removed ? L.Format("storage.freed_2", ("size", StorageText.Size(batch.Bytes))) : L.Get("storage.nothing_was_deleted"), removed ? L.Format("storage.was_removed", ("name", name)) : L.Get("storage.those_files_could_not_be_removed"));
        log.Write(ActivityLevel.Info, ActivityArea.App, "Storage undo batch deleted", $"{(batch.Items.Count == 1 ? System.IO.Path.GetFileName(batch.Items[0].Original) : $"{batch.Files:N0} files")}, {StorageText.Size(batch.Bytes)}.");
    }

    /// <summary>Deletes everything held, now, to get the space back at once. Asks first, because this one cannot be undone.</summary>
    public async Task EmptyHeldAsync()
    {
        if (Busy || heldFiles == 0) return;
        if (!await confirm(L.Get("storage.empty_the_undo_folder"), L.Plural("storage.files_are_deleted_for_good_this_cannot_be", heldFiles, ("count", heldFiles.ToString("N0", L.Culture)), ("size", StorageText.Size(heldBytes))), L.Get("storage.delete_now")).ConfigureAwait(true)) return;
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
        toasts.Show("storage-dup", removed > 0 ? ToastKind.Success : ToastKind.Info, removed > 0 ? L.Format("storage.freed_2", ("size", StorageText.Size(freed))) : L.Get("storage.nothing_was_deleted"), removed > 0 ? L.Plural("storage.files_were_removed", removed, ("count", removed.ToString("N0", L.Culture))) : L.Get("storage.the_held_files_could_not_be_removed"));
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
