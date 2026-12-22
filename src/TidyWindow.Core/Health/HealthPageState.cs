namespace TidyWindow.Next.Core;

public enum HealthLoad { NotLoaded, Loading, Loaded }

/// <summary>
/// What the Health page is doing, without any window in it: nothing read yet, reading, or read; which card's details are open. The page reads everything only
/// when asked (first time the tab opens, Refresh), and a part that fails to read shows as unavailable instead of failing the page. Between those reads, the numbers
/// that move can be patched in with <see cref="ApplyLive"/>; that never reads the PC itself and never touches a card that did not change.
/// </summary>
public sealed class HealthPageState(ISystemInfoReader reader, Func<DateTime>? now = null)
{
    private readonly Func<DateTime> clock = now ?? (() => DateTime.Now);

    public event Action? Changed;

    /// <summary>Raised after <see cref="ApplyLive"/> changed something that shows. The window redraws only the values that moved; nothing else about the page changed.</summary>
    public event Action? LiveChanged;

    public HealthLoad Load { get; private set; } = HealthLoad.NotLoaded;
    public SystemSnapshot? Snapshot { get; private set; }
    public IReadOnlyList<HealthSection> Sections { get; private set; } = Pending();
    public PcSummary? Summary { get; private set; }

    /// <summary>Why the last read failed as a whole. Null when it worked. A single part failing is not a failure here: that part says so on its own card.</summary>
    public string? Failure { get; private set; }

    /// <summary>The card whose details are showing. Null for the list.</summary>
    public HealthSectionId? Open { get; private set; }

    public bool IsBusy => Load == HealthLoad.Loading;

    private static IReadOnlyList<HealthSection> Pending() =>
        Enum.GetValues<HealthSectionId>().Where(x => x != HealthSectionId.Battery).Select(HealthSections.Pending).ToList();

    /// <summary>Puts the words of every card together again from what was last read, after the language changed.</summary>
    public void Relocalize()
    {
        Sections = Snapshot is null ? Pending() : HealthSections.Build(Snapshot);
        if (Snapshot is not null) Summary = HealthSections.Summary(Snapshot);
        Changed?.Invoke();
    }

    public HealthSection? Section(HealthSectionId id) => Sections.FirstOrDefault(x => x.Id == id);

    /// <summary>The first read, when the Health tab opens. Does nothing once something has been read, or while a read is running.</summary>
    public Task EnsureLoadedAsync(CancellationToken cancel = default) => Load == HealthLoad.NotLoaded ? RefreshAsync(cancel) : Task.CompletedTask;

    /// <summary>Reads again. A second request while one is running is ignored. When cancelled, the page goes back to what it showed before.</summary>
    public async Task RefreshAsync(CancellationToken cancel = default)
    {
        if (IsBusy) return;
        var before = Load;
        Load = HealthLoad.Loading;
        Failure = null;
        Changed?.Invoke();
        try
        {
            var taken = clock();
            // Reading goes to a worker thread: the probes call into drivers and can take a moment. The result comes back on the caller's thread.
            var snapshot = await Task.Run(() => reader.Read(taken, cancel), cancel);
            Snapshot = snapshot;
            Sections = HealthSections.Build(snapshot);
            Summary = HealthSections.Summary(snapshot);
            Load = HealthLoad.Loaded;
        }
        catch (OperationCanceledException)
        {
            Load = before == HealthLoad.Loading ? HealthLoad.NotLoaded : before;
            Changed?.Invoke();
            throw;
        }
        catch (Exception ex)
        {
            // Anything else the reader let through: say so, and keep whatever was shown before.
            Load = Snapshot is null ? HealthLoad.NotLoaded : HealthLoad.Loaded;
            Failure = "TidyWindow could not read this PC's details. " + ex.Message;
            Changed?.Invoke();
            return;
        }
        Changed?.Invoke();
    }

    /// <summary>Opens a card's details. Only a card that has been read can open; the battery's own check decides whether it has.</summary>
    public bool OpenSection(HealthSectionId id, bool available = true)
    {
        if (!available || (id != HealthSectionId.Battery && Load != HealthLoad.Loaded)) return false;
        LeaveOpen(id);
        Open = id;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Back to the list.</summary>
    public void Back()
    {
        if (Open is null) return;
        LeaveOpen(null);
        Open = null;
        Changed?.Invoke();
    }

    /// <summary>The connection's speeds are measured only while its details are open, so they are taken off when the details close: a speed from minutes ago is not a speed.</summary>
    private void LeaveOpen(HealthSectionId? next)
    {
        if (Open != HealthSectionId.Network || next == HealthSectionId.Network || Snapshot is not { } snapshot) return;
        var cleared = snapshot.WithoutNetworkThroughput();
        if (ReferenceEquals(cleared, snapshot)) return;
        Snapshot = cleared;
        Replace(HealthSectionId.Network);
    }

    private void Replace(HealthSectionId id)
    {
        if (Snapshot is not { } snapshot) return;
        var sections = Sections.ToList();
        var index = sections.FindIndex(x => x.Id == id);
        if (index >= 0) { sections[index] = HealthSections.Build(snapshot, id); Sections = sections; }
    }

    /// <summary>
    /// Puts live numbers into what was read: <paramref name="patch"/> changes the snapshot (see <see cref="HealthLive"/>), only the cards whose part changed are built
    /// again, and <see cref="LiveChanged"/> is raised only when something that shows is different. Ignored before the first read and while a read is running, so a live
    /// number never lands on top of a refresh. <see cref="SystemSnapshot.TakenAt"/> stays the time of the last full read. True when something showed a change.
    /// </summary>
    public bool ApplyLive(Func<SystemSnapshot, SystemSnapshot> patch)
    {
        if (Snapshot is not { } before || Load != HealthLoad.Loaded) return false;
        var after = patch(before);
        if (ReferenceEquals(after, before)) return false;

        var sections = Sections.ToList();
        var changed = false;
        foreach (var id in Enum.GetValues<HealthSectionId>())
        {
            if (id == HealthSectionId.Battery || !PartChanged(before, after, id)) continue;
            var index = sections.FindIndex(x => x.Id == id);
            if (index < 0) continue;
            var next = HealthSections.Build(after, id);
            if (HealthSections.SameContent(sections[index], next)) continue;
            sections[index] = next;
            changed = true;
        }
        // The header carries the uptime, so it is rebuilt only when the system part moved.
        var summary = !ReferenceEquals(before.System, after.System) ? HealthSections.Summary(after) : Summary;
        if (!HealthSections.SameContent(Summary, summary)) { Summary = summary; changed = true; }

        Snapshot = after;
        if (!changed) return false;
        Sections = sections;
        LiveChanged?.Invoke();
        return true;
    }

    private static bool PartChanged(SystemSnapshot a, SystemSnapshot b, HealthSectionId id) => id switch
    {
        HealthSectionId.System => !ReferenceEquals(a.System, b.System),
        HealthSectionId.Processor => !ReferenceEquals(a.Cpu, b.Cpu),
        HealthSectionId.Memory => !ReferenceEquals(a.Memory, b.Memory),
        HealthSectionId.Graphics => !ReferenceEquals(a.Graphics, b.Graphics),
        HealthSectionId.Storage => !ReferenceEquals(a.Storage, b.Storage),
        HealthSectionId.Network => !ReferenceEquals(a.Network, b.Network),
        _ => false
    };

    /// <summary>The Copy specs text. Null when nothing has been read yet.</summary>
    public string? CopyText(IReadOnlyList<BatteryReading>? batteries) => Snapshot is { } snapshot ? SystemSummaryFormatter.Report(snapshot, batteries) : null;
}
