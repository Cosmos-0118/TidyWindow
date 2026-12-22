namespace TidyWindow.Next.Core;

/// <summary>
/// Tune: a tweak TidyWindow applied whose settings no longer hold the tweaked values. A tweak that is not on this PC (another Windows build) is not drift.
/// Re-applying is exactly the toggle on the Tune page, so a Windows-wide setting asks for the same permission prompt.
/// </summary>
public sealed class TuneDriftSource(ITuneSystem system, IReadOnlyList<TuneItem> catalog, TuneManager manager) : IDriftSource
{
    public DriftDomain Domain => DriftDomain.Tune;

    public Task<DriftScan> ScanAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var recorded = manager.History.All();
        var drifted = new List<DriftItem>();
        foreach (var change in recorded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TuneScan.Find(system, catalog, change.Id) is not { Applied: false } entry) continue;
            drifted.Add(new(Domain, change.Id, entry.Item.Name, entry.Partly ? "Only some of its settings are still on." : "Windows set it back.", change.When,
                entry.CanChange, entry.CanChange ? null : entry.Lock ?? "This setting cannot be changed right now."));
        }
        return new DriftScan(recorded.Count, drifted);
    }, cancellationToken);

    public async Task<DriftOutcome> ReapplyAsync(string id, CancellationToken cancellationToken = default)
    {
        var entry = await Task.Run(() => TuneScan.Find(system, catalog, id), cancellationToken).ConfigureAwait(false);
        if (entry is null) return DriftOutcome.Failed("That setting is not on this PC.", LocalizableText.Get("reply.setting_not_on_pc"));
        if (entry.Applied) return DriftOutcome.Done;
        var outcome = await manager.SetAsync(entry, true).ConfigureAwait(false);
        return outcome.Ok ? DriftOutcome.Done : DriftOutcome.Failed(outcome.Error, outcome.ErrorKey);
    }

    public Task<DriftOutcome> DismissAsync(string id, CancellationToken cancellationToken = default)
    {
        manager.History.Remove(id);
        return Task.FromResult(DriftOutcome.Done);
    }
}

/// <summary>
/// Quiet: something TidyWindow turned off that is fully allowed to run again, which is also what the Quiet page calls reverted. An item with even one target still off is
/// left alone, because that is how a person's own choice from the customize popup looks, and it is never switched off behind their back. Re-applying is the page's own
/// "Turn off again", through <see cref="BackgroundManager"/>.
/// </summary>
public sealed class BackgroundDriftSource(IBackgroundSystem system, IReadOnlyList<BackgroundItem> catalog, BackgroundManager manager) : IDriftSource
{
    public DriftDomain Domain => DriftDomain.Quiet;

    public Task<DriftScan> ScanAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var recorded = manager.History.All();
        var drifted = new List<DriftItem>();
        if (recorded.Count == 0) return new DriftScan(0, drifted);
        var entries = BackgroundScan.Run(system, catalog).Entries.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var change in recorded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entries.TryGetValue(change.Id, out var entry) || !entry.FullyOn) continue;
            drifted.Add(new(Domain, change.Id, entry.Item.Name, "Windows turned it back on.", change.When, entry.CanChange, entry.CanChange ? null : entry.Lock ?? "This cannot be turned off right now."));
        }
        return new DriftScan(recorded.Count, drifted);
    }, cancellationToken);

    public async Task<DriftOutcome> ReapplyAsync(string id, CancellationToken cancellationToken = default)
    {
        var entry = await Task.Run(() => BackgroundScan.Find(system, catalog, id), cancellationToken).ConfigureAwait(false);
        if (entry is null) return DriftOutcome.Failed("That item is not on this PC.", LocalizableText.Get("reply.item_not_on_pc"));
        if (!entry.FullyOn) return DriftOutcome.Done;
        var outcome = await manager.SetAsync(entry, false).ConfigureAwait(false);
        return outcome.Ok ? DriftOutcome.Done : DriftOutcome.Failed(outcome.Error, outcome.ErrorKey);
    }

    public Task<DriftOutcome> DismissAsync(string id, CancellationToken cancellationToken = default)
    {
        manager.History.Remove(id);
        return Task.FromResult(DriftOutcome.Done);
    }
}

/// <summary>
/// Debloat: something TidyWindow removed that is installed again (an update re-provisions a Store app). A record that a put-back already allowed back, without installing it,
/// is not drift: the person asked for that. Re-applying removes it again through <see cref="DebloatManager"/>, always behind the administrator prompt.
/// </summary>
public sealed class DebloatDriftSource(IDebloatSystem system, IReadOnlyList<DebloatItem> catalog, DebloatManager manager) : IDriftSource
{
    public DriftDomain Domain => DriftDomain.Debloat;

    public Task<DriftScan> ScanAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var recorded = manager.History.All();
        var drifted = new List<DriftItem>();
        foreach (var removed in recorded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(removed.Note)) continue;
            if (DebloatScan.Find(system, catalog, removed.Id) is not { } entry) continue;
            drifted.Add(new(Domain, removed.Id, entry.Item.Name, "Windows installed it again.", removed.When, entry.CanRemove, entry.CanRemove ? null : entry.Lock));
        }
        return new DriftScan(recorded.Count, drifted);
    }, cancellationToken);

    public async Task<DriftOutcome> ReapplyAsync(string id, CancellationToken cancellationToken = default)
    {
        var entry = await Task.Run(() => DebloatScan.Find(system, catalog, id), cancellationToken).ConfigureAwait(false);
        if (entry is null) return DriftOutcome.Done;
        var outcome = await manager.RemoveAsync(entry, cancellationToken).ConfigureAwait(false);
        return outcome.Ok ? DriftOutcome.WithNote(outcome.Note, outcome.NoteKey) : DriftOutcome.Failed(outcome.Error, outcome.ErrorKey);
    }

    public Task<DriftOutcome> DismissAsync(string id, CancellationToken cancellationToken = default)
    {
        manager.History.Remove(id);
        return Task.FromResult(DriftOutcome.Done);
    }
}

/// <summary>
/// Startup: an item TidyWindow switched off that is on again, or one it took out that has come back. An item with a "Keep off" rule is put right by its own watcher
/// when it runs, but is listed while it is on, so a watcher that is not running does not go unnoticed.
/// </summary>
public sealed class StartupDriftSource(IStartupSystem system, StartupService service) : IDriftSource
{
    public DriftDomain Domain => DriftDomain.Startup;

    public Task<DriftScan> ScanAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var recorded = service.History.All();
        var drifted = new List<DriftItem>();
        foreach (var change in recorded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StartupScan.Find(system, change.Id) is not { } entry) continue;
            if (!change.Removed && !entry.Enabled) continue;
            var can = change.Removed ? entry.CanRemove : entry.CanChange;
            drifted.Add(new(Domain, change.Id, change.Name, change.Removed ? "It came back after you took it out." : "It is switched back on.", change.When, can,
                can ? null : entry.CanChange ? "That kind of item cannot be taken out of startup." : entry.Reason));
        }
        return new DriftScan(recorded.Count, drifted);
    }, cancellationToken);

    public async Task<DriftOutcome> ReapplyAsync(string id, CancellationToken cancellationToken = default)
    {
        var entry = await Task.Run(() => StartupScan.Find(system, id), cancellationToken).ConfigureAwait(false);
        if (entry is null) return DriftOutcome.Done;
        var removed = service.History.Get(id)?.Removed ?? false;
        if (!removed && !entry.Enabled) return DriftOutcome.Done;
        var outcome = removed ? await service.RemoveAsync(entry).ConfigureAwait(false) : await service.SetAsync(entry, false).ConfigureAwait(false);
        return outcome.Ok ? DriftOutcome.Done : DriftOutcome.Failed(outcome.Error, outcome.ErrorKey);
    }

    public async Task<DriftOutcome> DismissAsync(string id, CancellationToken cancellationToken = default)
    {
        // A rule that keeps the item off would fight the person's decision, so it ends first; if that cannot be done the record stays.
        if (service.Locks is { } locks && locks.IsLocked(id))
        {
            var cleared = await locks.ClearAsync(id).ConfigureAwait(false);
            if (!cleared.Ok) return DriftOutcome.Failed(cleared.Error, cleared.ErrorKey);
        }
        service.History.Remove(id);
        return DriftOutcome.Done;
    }
}
