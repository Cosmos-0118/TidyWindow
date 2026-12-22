using System.Diagnostics;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

// The Virtual Disks tab: the .vhdx files of WSL 2 and Docker Desktop, how much of each is real, shrinking them, and removing one completely.
public sealed partial class StorageViewModel
{
    private CancellationTokenSource? discoverWork;
    private bool discovering, disksLoaded, compacting, deleting;
    private readonly List<string> customDisks = [];
    // What the activity banner shows is the same for compacting and deleting: which disk, the step it is on, and how long it has taken.
    private string compactStep = "", compactElapsed = "0:00", compactName = "";

    public BulkObservableCollection<DiskRow> Disks { get; } = new();
    /// <summary>Hand free space back to Windows from inside Linux before compacting, so more can be given back. Off only for someone who knows why.</summary>
    public bool TrimFirst { get; set; } = true;

    public string CompactStep { get => compactStep; private set { if (Set(ref compactStep, value)) Changed(nameof(DiskActivityStep)); } }
    public string CompactElapsed { get => compactElapsed; private set { if (Set(ref compactElapsed, value)) Changed(nameof(DiskActivityElapsed)); } }
    public string CompactName { get => compactName; private set { if (Set(ref compactName, value)) Changed(nameof(DiskActivityName)); } }
    public Visibility CompactingVisibility => compacting ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The banner at the top while a disk is being compacted or deleted. Neither can be stopped part-way.</summary>
    public Visibility DiskActivityVisibility => compacting || deleting ? Visibility.Visible : Visibility.Collapsed;
    public string DiskActivityVerb => deleting ? L.Get("storage.deleting") : L.Get("storage.compacting");
    public string DiskActivityName => compactName;
    public string DiskActivityStep => compactStep;
    public string DiskActivityElapsed => compactElapsed;
    public string DiskActivityNote => deleting ? L.Get("storage.keep_tidywindow_open_this_cannot_be")
        : L.Get("storage.keep_tidywindow_open_wsl_is_stopped");

    public bool DiskOverlay => discovering && Disks.Count == 0;
    public Visibility DisksEmptyVisibility => disksLoaded && !discovering && Disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DisksListVisibility => Disks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RefreshDisksLabel => discovering ? L.Get("storage.looking") : L.Get("common.refresh");
    public bool CanRefreshDisks => !discovering && !compacting && !deleting;
    public bool CanAddDisk => !compacting && !deleting;
    /// <summary>Whether a disk may be compacted or deleted now: one thing at a time, and not while the list is being read.</summary>
    public bool CanMutateDisks => !discovering && !compacting && !deleting;
    public string DisksOnDriveText => StorageText.Size(Disks.Sum(x => x.Disk.HostOnDiskBytes));
    public string DisksFreeableText => Disks.Sum(x => x.Disk.EstimatedReclaimableBytes) is var bytes and > 0 ? L.Get("storage.about") + StorageText.Size(bytes) : L.Get("storage.nothing_much");
    public string DisksCountText => L.Plural("storage.disks", Disks.Count);

    private IEnumerable<StatItem> DiskStats()
    {
        if (Disks.Count == 0) yield break;
        yield return new StatItem(L.Get("storage.disks_2"), Disks.Count.ToString());
        yield return new StatItem(L.Get("storage.on_this_drive"), DisksOnDriveText);
        yield return new StatItem(L.Get("storage.could_free"), DisksFreeableText);
    }

    /// <summary>Looks for the disks again. Reading them never starts WSL or Docker, so this is safe to do at any time.</summary>
    /// <param name="keepStatus">Leave what the status says alone: after a compaction, what it said about the compaction matters more than what was found.</param>
    public async Task RefreshDisksAsync(bool keepStatus = false)
    {
        if (discovering || compacting || deleting || lifetime.IsCancellationRequested) return;
        discoverWork?.Dispose(); discoverWork = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        discovering = true;
        if (!keepStatus) SetStatus(StorageTab.VirtualDisks, CleanupTone.Info, L.Get("storage.working"), L.Get("storage.looking_for_wsl_and_docker_disks"));
        NotifyDisks(); NotifyBusy();
        try
        {
            var found = await engine.DisksAsync(customDisks, discoverWork.Token).ConfigureAwait(true);
            Disks.Reset(found.Select(x => new DiskRow(x, () => CanMutateDisks)));
            disksLoaded = true;
            var running = found.Count(x => x.IsRunning);
            if (!keepStatus)
                SetStatus(StorageTab.VirtualDisks, CleanupTone.Good, L.Get("storage.disks_found"), found.Count == 0 ? L.Get("storage.no_wsl_or_docker_disks_were_found_on_this")
                    : L.Plural("storage.disks_found_taking", found.Count, ("disksOnDriveText", DisksOnDriveText)) + (running > 0 ? L.Get("storage.running_ones_are_read_when_they_stop") : ""),
                    found.Count == 0 ? null : L.Get("storage.wsl_and_docker_virtual_disks") + (running > 0 ? L.Get("storage.running_ones_are_read_when_they_stop") : ""));
        }
        catch (OperationCanceledException) { }
        finally { discovering = false; NotifyDisks(); NotifyBusy(); }
    }

    /// <summary>Asks for a .vhdx file that was not found by itself, and lists it.</summary>
    public async Task AddDiskAsync()
    {
        if (compacting || deleting) return;
        if (await pickFile([".vhdx"]).ConfigureAwait(true) is not { Length: > 0 } path) return;
        if (VhdxPathValidator.Validate(path) is { } problem) { toasts.Show("storage-disk", ToastKind.Info, L.Get("storage.that_disk_cannot_be_added"), problem); return; }
        if (!customDisks.Contains(path, StringComparer.OrdinalIgnoreCase)) customDisks.Add(path);
        await RefreshDisksAsync().ConfigureAwait(true);
    }

    public void OpenDiskFolder(DiskRow row) => Reveal(row.Path, isFile: true);

    /// <summary>
    /// Compacts one disk after asking. Compacting stops WSL for a few minutes (it has to, or Windows cannot open the file), so the question says so, and says more when something is running.
    /// Nothing inside the disk changes. It cannot be stopped part-way, so the app warns before it closes while this runs.
    /// </summary>
    public async Task CompactAsync(DiskRow row)
    {
        if (!row.CanCompact || lifetime.IsCancellationRequested) return;
        if (VhdxPathValidator.Validate(row.Path) is { } problem) { toasts.Show("storage-disk", ToastKind.Info, L.Get("storage.that_disk_cannot_be_compacted"), problem); return; }
        var body = Disks.Any(x => x.IsRunning)
            ? L.Get("storage.wsl_or_docker_desktop_is_running")
            : L.Get("storage.wsl_is_stopped_while_the_disk_is");
        if (!await confirm(L.Format("storage.compact_2", ("name", row.Name)), body, L.Get("storage.compact")).ConfigureAwait(true)) return;

        compacting = true; CompactName = row.Name; CompactStep = L.Get("storage.waiting_for_administrator_permission"); CompactElapsed = "0:00";
        var timer = Stopwatch.StartNew();
        using var clockStop = new CancellationTokenSource();
        SetStatus(StorageTab.VirtualDisks, CleanupTone.Info, L.Get("storage.working"), L.Format("storage.compacting_2", ("name", row.Name)));
        NotifyDisks(); NotifyBusy();
        _ = RunClockAsync(timer, clockStop.Token);
        try
        {
            // Docker's disks have a distribution behind them for unregistering, but trimming one would start it, which compacting must not do.
            var result = await engine.CompactAsync(new VhdxCompactRequest(row.Path, row.Disk.Kind == VhdxKind.Docker ? null : row.Disk.Distro, TrimFirst),
                new Reporter<string>(step => post(() => CompactStep = step))).ConfigureAwait(true);
            var headline = result.ReclaimedBytes > 0 ? L.Format("storage.freed_from", ("size", StorageText.Size(result.ReclaimedBytes)), ("name", row.Name)) : L.Format("storage.was_already_compact", ("name", row.Name));
            var detail = L.Format("storage.before_now", ("size", StorageText.Size(result.BeforeBytes)), ("size2", StorageText.Size(result.AfterBytes)), ("detail", result.Detail));
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Good, L.Get("storage.compact_finished"), headline + ". " + detail);
            toasts.Show("storage-disk", result.ReclaimedBytes > 0 ? ToastKind.Success : ToastKind.Info, headline, detail);
            log.Write(ActivityLevel.Success, ActivityArea.App, "Virtual disk compacted", $"{row.Path}: {StorageText.Size(result.BeforeBytes)} before, {StorageText.Size(result.AfterBytes)} now. {result.Detail}");
        }
        catch (OperationCanceledException)
        {
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Warn, L.Get("storage.needs_a_look"), L.Get("storage.administrator_permission_was_declined_so"));
            toasts.Show("storage-disk", ToastKind.Info, L.Get("storage.the_disk_was_not_compacted"), L.Get("storage.administrator_permission_was_declined"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Warn, L.Get("storage.needs_a_look"), ToastPolicy.Brief(LocalizableText.Describe(ex)));
            toasts.Show("storage-disk", ToastKind.Warning, L.Get("storage.the_disk_could_not_be_compacted"), ToastPolicy.Brief(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Virtual disk could not be compacted", $"{row.Path}: {ex.Message}");
        }
        finally
        {
            clockStop.Cancel();
            compacting = false; NotifyDisks(); NotifyBusy();
        }
        await RefreshDisksAsync(keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>
    /// Deletes one disk for good, after a deliberate question. The WSL distribution on it is unregistered, its registration is cleaned, the file is removed and so is the folder WSL made for
    /// it, if that is empty (see <see cref="VhdxDeleter"/>). It does not go to the undo folder: a disk can be many gigabytes, and what is inside it is not ours to hold. It cannot be stopped
    /// part-way, so the app warns before it closes while this runs.
    /// </summary>
    public async Task DeleteDiskAsync(DiskRow row)
    {
        if (compacting || deleting || discovering || lifetime.IsCancellationRequested) return;
        var problem = VhdxPathValidator.Validate(row.Path) ?? VhdxPathValidator.ValidateDistro(row.Disk.Distro);
        if (problem is not null) { toasts.Show("storage-disk", ToastKind.Info, L.Get("storage.that_disk_cannot_be_deleted"), problem); return; }
        var confirmed = confirmDelete is not null ? await confirmDelete(row).ConfigureAwait(true) : await confirm(L.Format("storage.delete_2", ("name", row.Name)), DeleteWarning(row), L.Get("storage.delete_permanently")).ConfigureAwait(true);
        // Something else may have started while the question was open.
        if (!confirmed || compacting || deleting || discovering || lifetime.IsCancellationRequested) return;

        deleting = true; CompactName = row.Name; CompactStep = L.Get("storage.starting"); CompactElapsed = "0:00";
        var timer = Stopwatch.StartNew();
        using var clockStop = new CancellationTokenSource();
        SetStatus(StorageTab.VirtualDisks, CleanupTone.Info, L.Get("storage.working"), L.Format("storage.deleting_2", ("name", row.Name)));
        NotifyDisks(); NotifyBusy();
        _ = RunClockAsync(timer, clockStop.Token);
        try
        {
            var result = await engine.DeleteDiskAsync(new VhdxDeleteRequest(row.Path, row.Disk.Kind, row.Disk.Distro),
                new Reporter<string>(step => post(() => CompactStep = step))).ConfigureAwait(true);
            customDisks.RemoveAll(x => string.Equals(x, row.Path, StringComparison.OrdinalIgnoreCase));
            var detail = L.Format("storage.freed", ("size", StorageText.Size(result.FreedBytes)), ("detail", result.Detail));
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Good, L.Get("storage.disk_deleted"), L.Format("storage.was_deleted", ("name", row.Name), ("detail", detail)));
            toasts.Show("storage-disk", ToastKind.Success, L.Format("storage.deleted", ("name", row.Name)), detail);
            log.Write(ActivityLevel.Success, ActivityArea.App, "Virtual disk deleted", $"{row.Path}: {StorageText.Size(result.FreedBytes)} freed. {result.Detail}");
        }
        catch (OperationCanceledException)
        {
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Warn, L.Get("storage.needs_a_look"), L.Get("storage.administrator_permission_was_declined_so_2"));
            toasts.Show("storage-disk", ToastKind.Info, L.Get("storage.the_disk_was_not_fully_deleted"), L.Get("storage.administrator_permission_was_declined"));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Virtual disk was not fully deleted", $"{row.Path}: administrator permission was declined.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Warn, L.Get("storage.needs_a_look"), ToastPolicy.Brief(LocalizableText.Describe(ex)));
            toasts.Show("storage-disk", ToastKind.Warning, L.Get("storage.the_disk_could_not_be_deleted"), ToastPolicy.Brief(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Virtual disk could not be deleted", $"{row.Path}: {ex.Message}");
        }
        finally
        {
            clockStop.Cancel();
            deleting = false; NotifyDisks(); NotifyBusy();
        }
        await RefreshDisksAsync(keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>The question when the page has no dialog of its own: concise summary plus running notice if active.</summary>
    private static string DeleteWarning(DiskRow row) => row.DeleteRunningNotice is { Length: > 0 } notice ? $"{row.DeleteSummaryText} {notice}" : row.DeleteSummaryText;

    private async Task RunClockAsync(Stopwatch timer, CancellationToken stop)
    {
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await tick.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                var elapsed = timer.Elapsed;
                post(() => CompactElapsed = elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours}:{elapsed:mm\\:ss}" : $"{(int)elapsed.TotalMinutes}:{elapsed:ss}");
            }
        }
        catch (OperationCanceledException) { }
    }

    private void NotifyDisks()
    {
        foreach (var name in new[] { nameof(CompactingVisibility), nameof(DiskActivityVisibility), nameof(DiskActivityVerb), nameof(DiskActivityNote), nameof(DiskOverlay), nameof(DisksEmptyVisibility), nameof(DisksListVisibility),
            nameof(RefreshDisksLabel), nameof(CanRefreshDisks), nameof(CanAddDisk), nameof(CanMutateDisks), nameof(DisksOnDriveText), nameof(DisksFreeableText), nameof(DisksCountText) }) Changed(name);
        foreach (var row in Disks) row.RefreshState();
    }
}
