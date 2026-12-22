using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>
/// Notices what a Windows update (or anything else) undid: it asks each page whether the PC still matches what that page recorded, and puts an item right,
/// or accepts Windows' version of it, only through that page's own manager. So privilege separation, the administrator helper's permission prompt, the
/// protected copies and the Undo history all stay exactly as they are on the page. Nothing here writes to Windows itself.
/// </summary>
public sealed class DriftService(IReadOnlyList<IDriftSource> sources, IDriftStateStore store, IWindowsBuildReader windows, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);

    /// <summary>Reads the Windows build, compares it with the build seen last time, remembers it, and lists everything that has drifted.</summary>
    public async Task<DriftReport> CheckAsync(CancellationToken cancellationToken = default, IProgress<DriftScanProgress>? progress = null)
    {
        var current = windows.Read();
        var at = now();
        var previous = store.Load();
        var updated = previous?.Updated;
        // A build that could not be read never replaces the one on record: that would report the next good read as an update.
        var known = current.Known ? current : previous is { Build: > 0 } p ? new WindowsBuild(current.Name, p.DisplayVersion, p.Build, p.Revision) : current;
        if (current.Known && previous is { Build: > 0 } before && (before.Build != current.Build || before.Revision != current.Revision))
            updated = new BuildChange(new WindowsBuild("", "", before.Build, before.Revision).Number, current.Number, at);

        var items = new List<DriftItem>();
        var problems = new List<string>();
        var tracked = 0;
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new(source.Domain, Finished: false));
            try
            {
                var scan = await source.ScanAsync(cancellationToken).ConfigureAwait(false);
                tracked += scan.Tracked;
                items.AddRange(scan.Drifted);
                progress?.Report(new(source.Domain, Finished: true, Drifted: scan.Drifted.Count));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                problems.Add($"{source.Domain} could not be read: {ex.Message}");
                progress?.Report(new(source.Domain, Finished: true));
            }
        }

        Save(new(known.Build, known.Revision, known.DisplayVersion, at, updated));
        return new(known, updated, items, tracked, problems, at);
    }

    /// <summary>Puts one drifted item right through its own page's manager. A declined permission prompt is reported, not thrown.</summary>
    public async Task<DriftOutcome> ReapplyAsync(DriftItem item, CancellationToken cancellationToken = default) =>
        await RunAsync(item, (source, id) => source.ReapplyAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false);

    /// <summary>Accepts Windows' current state for one item, so it stops being listed.</summary>
    public async Task<DriftOutcome> DismissAsync(DriftItem item, CancellationToken cancellationToken = default) =>
        await RunAsync(item, (source, id) => source.DismissAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Puts several items right one after another. The administrator prompt comes at most once, because the helper stays open for the rest. An item that fails is reported
    /// and the others carry on; if the person declines the prompt the remaining items are not tried, since asking again would only repeat it.
    /// </summary>
    public async Task<DriftBatch> ReapplyAllAsync(IEnumerable<DriftItem> items, CancellationToken cancellationToken = default, IProgress<DriftStepProgress>? progress = null)
    {
        var list = items as IReadOnlyList<DriftItem> ?? items.ToList();
        var results = new List<(DriftItem, DriftOutcome)>();
        for (var i = 0; i < list.Count; i++)
        {
            var item = list[i];
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new(i + 1, list.Count, item, Finished: false));
            if (!item.CanReapply)
            {
                var skipped = DriftOutcome.Failed(item.Note ?? "That cannot be changed on this PC right now.", item.Note is null ? LocalizableText.Get("reply.cannot_change_right_now") : LockReplies.For(item.Note));
                results.Add((item, skipped));
                progress?.Report(new(i + 1, list.Count, item, Finished: true, Outcome: skipped));
                continue;
            }
            var outcome = await ReapplyAsync(item, cancellationToken).ConfigureAwait(false);
            results.Add((item, outcome));
            progress?.Report(new(i + 1, list.Count, item, Finished: true, Outcome: outcome));
            if (outcome.Declined) return new(results, true);
        }
        return new(results, false);
    }

    /// <summary>The person has seen that Windows updated: the notice goes away until the next update.</summary>
    public void AcknowledgeUpdate()
    {
        if (store.Load() is { Updated: not null } state) Save(state with { Updated = null });
    }

    private void Save(DriftState state)
    {
        // Losing the record only means the next update is not announced; it must never fail the check.
        try { store.Save(state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<DriftOutcome> RunAsync(DriftItem item, Func<IDriftSource, string, Task<DriftOutcome>> work, CancellationToken cancellationToken)
    {
        if (sources.FirstOrDefault(x => x.Domain == item.Domain) is not { } source) return DriftOutcome.Failed("That page is not available.", LocalizableText.Get("reply.page_not_available"));
        try { return await work(source, item.Id).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return DriftOutcome.Cancelled; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return DriftOutcome.Failed(ex.Message, LocalizableText.From(ex)); }
    }
}

/// <summary>Reads the Windows build from the same registry key System info reads (nothing here writes, and none of it needs administrator permission).</summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryWindowsBuildReader : IWindowsBuildReader
{
    private const string Key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public WindowsBuild Read()
    {
        try
        {
            string Text(string name) => Registry.GetValue(Key, name, null) as string ?? "";
            int Number(string name) => Registry.GetValue(Key, name, null) switch { int i => i, string s when int.TryParse(s, out var parsed) => parsed, _ => 0 };
            _ = int.TryParse(Text("CurrentBuildNumber"), out var build);
            var version = Text("DisplayVersion") is { Length: > 0 } display ? display : Text("ReleaseId");
            return new(HealthFormat.NormalizeWindowsName(Text("ProductName"), build), version, build, Number("UBR"));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return WindowsBuild.Unknown; }
    }
}
