namespace TidyWindow.Next.Core;

public enum HealthLoad { NotLoaded, Loading, Loaded }

/// <summary>
/// What the Health page is doing, without any window in it: nothing read yet, reading, or read; which card's details are open. The page reads only when
/// asked (first time the tab opens, Refresh), never on a timer, and a part that fails to read shows as unavailable instead of failing the page.
/// </summary>
public sealed class HealthPageState(ISystemInfoReader reader, Func<DateTime>? now = null)
{
    private readonly Func<DateTime> clock = now ?? (() => DateTime.Now);

    public event Action? Changed;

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
        Open = id;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Back to the list.</summary>
    public void Back()
    {
        if (Open is null) return;
        Open = null;
        Changed?.Invoke();
    }

    /// <summary>The Copy specs text. Null when nothing has been read yet.</summary>
    public string? CopyText(IReadOnlyList<BatteryReading>? batteries) => Snapshot is { } snapshot ? SystemSummaryFormatter.Report(snapshot, batteries) : null;
}
