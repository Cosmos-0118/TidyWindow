using System.Diagnostics;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

// The Virtual Disks tab: the .vhdx files of WSL 2 and Docker Desktop, how much of each is real, and shrinking them.
public sealed partial class StorageViewModel
{
    private CancellationTokenSource? discoverWork;
    private bool discovering, disksLoaded, compacting;
    private readonly List<string> customDisks = [];
    private string compactStep = "", compactElapsed = "0:00", compactName = "";

    public BulkObservableCollection<DiskRow> Disks { get; } = new();
    /// <summary>Hand free space back to Windows from inside Linux before compacting, so more can be given back. Off only for someone who knows why.</summary>
    public bool TrimFirst { get; set; } = true;

    public string CompactStep { get => compactStep; private set => Set(ref compactStep, value); }
    public string CompactElapsed { get => compactElapsed; private set => Set(ref compactElapsed, value); }
    public string CompactName { get => compactName; private set => Set(ref compactName, value); }
    public Visibility CompactingVisibility => compacting ? Visibility.Visible : Visibility.Collapsed;
    public bool DiskOverlay => discovering && Disks.Count == 0;
    public Visibility DisksEmptyVisibility => disksLoaded && !discovering && Disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DisksSummaryVisibility => Disks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RefreshDisksLabel => discovering ? "Looking…" : "Refresh";
    public bool CanRefreshDisks => !discovering && !compacting;
    public bool CanAddDisk => !compacting;
    public string DisksOnDriveText => StorageText.Size(Disks.Sum(x => x.Disk.HostOnDiskBytes));
    public string DisksFreeableText => Disks.Sum(x => x.Disk.EstimatedReclaimableBytes) is var bytes and > 0 ? "About " + StorageText.Size(bytes) : "Nothing much";
    public string DisksCountText => Disks.Count == 1 ? "1 disk" : $"{Disks.Count} disks";

    private IEnumerable<StatItem> DiskStats()
    {
        if (Disks.Count == 0) yield break;
        yield return new StatItem("Disks", Disks.Count.ToString());
        yield return new StatItem("On this drive", DisksOnDriveText);
        yield return new StatItem("Could free", DisksFreeableText);
    }

    /// <summary>Looks for the disks again. Reading them never starts WSL or Docker, so this is safe to do at any time.</summary>
    /// <param name="keepStatus">Leave what the status says alone: after a compaction, what it said about the compaction matters more than what was found.</param>
    public async Task RefreshDisksAsync(bool keepStatus = false)
    {
        if (discovering || compacting || lifetime.IsCancellationRequested) return;
        discoverWork?.Dispose(); discoverWork = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        discovering = true;
        if (!keepStatus) SetStatus(StorageTab.VirtualDisks, CleanupTone.Info, "Working", "Looking for WSL and Docker disks…");
        NotifyDisks(); NotifyBusy();
        try
        {
            var found = await engine.DisksAsync(customDisks, discoverWork.Token).ConfigureAwait(true);
            Disks.Reset(found.Select(x => new DiskRow(x)));
            disksLoaded = true;
            var running = found.Count(x => x.IsRunning);
            if (!keepStatus)
                SetStatus(StorageTab.VirtualDisks, CleanupTone.Good, "Disks found", found.Count == 0 ? "No WSL or Docker disks were found on this PC."
                    : $"{found.Count} {(found.Count == 1 ? "disk" : "disks")} found, taking {DisksOnDriveText}." + (running > 0 ? " Running ones are read when they stop." : ""));
        }
        catch (OperationCanceledException) { }
        finally { discovering = false; NotifyDisks(); NotifyBusy(); }
    }

    /// <summary>Asks for a .vhdx file that was not found by itself, and lists it.</summary>
    public async Task AddDiskAsync()
    {
        if (compacting) return;
        if (await pickFile([".vhdx"]).ConfigureAwait(true) is not { Length: > 0 } path) return;
        if (VhdxPathValidator.Validate(path) is { } problem) { toasts.Show("storage-disk", ToastKind.Info, "That disk cannot be added", problem); return; }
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
        if (compacting || discovering || !row.CanCompact || lifetime.IsCancellationRequested) return;
        if (VhdxPathValidator.Validate(row.Path) is { } problem) { toasts.Show("storage-disk", ToastKind.Info, "That disk cannot be compacted", problem); return; }
        var body = Disks.Any(x => x.IsRunning)
            ? "WSL or Docker Desktop is running. Compacting stops WSL for a few minutes, so anything open in a Linux terminal or a container is closed. Nothing inside the disk changes."
            : "WSL is stopped while the disk is compacted, which takes a few minutes. Nothing inside the disk changes.";
        if (!await confirm($"Compact {row.Name}?", body, "Compact").ConfigureAwait(true)) return;

        compacting = true; CompactName = row.Name; CompactStep = "Waiting for administrator permission…"; CompactElapsed = "0:00";
        var timer = Stopwatch.StartNew();
        using var clockStop = new CancellationTokenSource();
        SetStatus(StorageTab.VirtualDisks, CleanupTone.Info, "Working", $"Compacting {row.Name}…");
        NotifyDisks(); NotifyBusy();
        _ = RunClockAsync(timer, clockStop.Token);
        try
        {
            var result = await engine.CompactAsync(new VhdxCompactRequest(row.Path, row.Disk.Distro, TrimFirst),
                new Reporter<string>(step => post(() => CompactStep = step))).ConfigureAwait(true);
            var headline = result.ReclaimedBytes > 0 ? $"{StorageText.Size(result.ReclaimedBytes)} freed from {row.Name}" : $"{row.Name} was already compact";
            var detail = $"{StorageText.Size(result.BeforeBytes)} before, {StorageText.Size(result.AfterBytes)} now. {result.Detail}";
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Good, "Compact finished", headline + ". " + detail);
            toasts.Show("storage-disk", result.ReclaimedBytes > 0 ? ToastKind.Success : ToastKind.Info, headline, detail);
            log.Write(ActivityLevel.Success, ActivityArea.App, "Virtual disk compacted", $"{row.Path}: {detail}");
        }
        catch (OperationCanceledException)
        {
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Warn, "Needs a look", "Administrator permission was declined, so the disk was not compacted.");
            toasts.Show("storage-disk", ToastKind.Info, "The disk was not compacted", "Administrator permission was declined.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus(StorageTab.VirtualDisks, CleanupTone.Warn, "Needs a look", ToastPolicy.Brief(ex.Message));
            toasts.Show("storage-disk", ToastKind.Warning, "The disk could not be compacted", ToastPolicy.Brief(ex.Message));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Virtual disk could not be compacted", $"{row.Path}: {ex.Message}");
        }
        finally
        {
            clockStop.Cancel();
            compacting = false; NotifyDisks(); NotifyBusy();
        }
        await RefreshDisksAsync(keepStatus: true).ConfigureAwait(true);
    }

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
        foreach (var name in new[] { nameof(CompactingVisibility), nameof(DiskOverlay), nameof(DisksEmptyVisibility), nameof(DisksSummaryVisibility), nameof(RefreshDisksLabel), nameof(CanRefreshDisks), nameof(CanAddDisk),
            nameof(DisksOnDriveText), nameof(DisksFreeableText), nameof(DisksCountText) }) Changed(name);
    }
}
