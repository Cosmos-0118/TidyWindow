using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TidyWindow.Next.Core;

/// <summary>
/// Puts an item the person asked to keep off back the way it was whenever something turns it on again, and gives up politely when the app keeps
/// fighting. It never trusts a rule: the item is read again from its id, judged by <see cref="StartupGuard"/> like any other change, and checked
/// against the rule before anything is written. It only writes when the item is really in the wrong state, so its own writes can never set it off.
/// </summary>
public sealed class StartupLockEngine(IStartupSystem system, IStartupWriter writer, StartupLockMode mode, Func<DateTimeOffset>? clock = null)
{
    /// <summary>This many comebacks inside <see cref="BurstWindow"/> start a cool-down.</summary>
    public const int BurstReverts = 3;
    public static readonly TimeSpan BurstWindow = TimeSpan.FromSeconds(60);
    /// <summary>This many comebacks inside <see cref="ConflictWindow"/> stop the rule until the person presses Resume.</summary>
    public const int ConflictReverts = 6;
    public static readonly TimeSpan ConflictWindow = TimeSpan.FromMinutes(30);
    /// <summary>How long each successive cool-down lasts.</summary>
    public static readonly TimeSpan[] CoolDowns = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>Whether this engine writes the rule (otherwise it can only look at it).</summary>
    public bool Writes(StartupLockRule rule) => mode == StartupLockMode.User
        ? rule.Scope == StartupScope.User || rule.UserShadowMachine
        : rule.Scope == StartupScope.Machine && !rule.UserShadowMachine;

    /// <summary>A fresh start for a rule that was paused: the circuit breaker forgets everything it counted.</summary>
    public static StartupLockStatus Resume(StartupLockStatus? status, string id) =>
        (status ?? new(id)) with { State = StartupLockState.Active, RetryAfterUtc = null, RunningWhenPaused = false, Note = "", Recent = [], Backoff = 0 };

    /// <summary>Looks at one rule and, if the item has come back, puts it right. <paramref name="finalSweep"/> is the last look before sign-out: it writes even through a pause, and counts nothing.</summary>
    public StartupLockResult Enforce(StartupLockRule rule, StartupLockStatus? previous, bool finalSweep = false)
    {
        var at = now();
        var status = previous ?? new StartupLockStatus(rule.Id);
        if (status.State == StartupLockState.UnsupportedInstall) return new(rule, status, StartupLockOutcome.Refused, status.Note);

        StartupEntry? entry;
        try { entry = StartupScan.Find(system, rule.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or COMException or Win32Exception or System.Security.SecurityException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { return new(rule, status, StartupLockOutcome.WriteFailed, ex.Message); }

        var violating = Violating(rule, entry);
        if (!Writes(rule))
            // A machine-wide rule seen from a person's own watcher: only report that the administrator task has work to do.
            return new(rule, status, violating ? StartupLockOutcome.NeedsMachine : StartupLockOutcome.Compliant);

        // A quiet half hour forgets old comebacks, and so the cool-down steps go back to the shortest.
        var recent = status.Reverts.Where(x => at - x < ConflictWindow).ToList();
        if (recent.Count == 0 && status.State is StartupLockState.Active or StartupLockState.CoolingDown && status.Backoff != 0) status = status with { Backoff = 0 };

        if (!violating)
        {
            // An elapsed cool-down ends by itself once the item has stayed as wanted.
            if (status.State == StartupLockState.CoolingDown && status.RetryAfterUtc is { } over && at >= over) status = status with { State = StartupLockState.Active, RetryAfterUtc = null, Note = "" };
            return new(rule, status with { Recent = recent }, entry is null ? StartupLockOutcome.Absent : StartupLockOutcome.Compliant);
        }

        if (!entry!.CanChange) return new(rule, status, StartupLockOutcome.Refused, "Windows or security software owns this item, so it is never changed.");
        if (Mismatch(rule, entry) is { } wrong) return new(rule, status, StartupLockOutcome.Refused, wrong);

        if (!finalSweep)
        {
            if (status.State == StartupLockState.Conflict) return new(rule, status, StartupLockOutcome.Paused, status.Note);
            if (status.State == StartupLockState.CoolingDown)
            {
                if (status.RetryAfterUtc is { } retry && at < retry) return new(rule, status, StartupLockOutcome.Paused, status.Note);
                status = status with { State = StartupLockState.Active, RetryAfterUtc = null, Note = "" };
            }
            recent.Add(at);
            if (recent.Count >= ConflictReverts)
            {
                var note = $"{rule.Name} turned itself back on {recent.Count} times in half an hour, so TidyWindow stopped switching it off. Turn off its startup in its own settings, or close it, then press Resume.";
                return new(rule, status with { State = StartupLockState.Conflict, RunningWhenPaused = entry.Running, Note = note, RetryAfterUtc = null, Recent = recent }, StartupLockOutcome.Conflict, note);
            }
        }

        try { Put(rule, entry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or COMException or Win32Exception or System.Security.SecurityException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { return new(rule, status with { Recent = recent }, StartupLockOutcome.WriteFailed, ex.Message); }

        status = status with { BlockedCount = status.BlockedCount + 1, LastBlockedUtc = at, Recent = recent };
        // The write is read back: a rule is never reported as working when the item is still wrong.
        StartupEntry? after;
        try { after = StartupScan.Find(system, rule.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or COMException or Win32Exception or System.Security.SecurityException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { return new(rule, status, StartupLockOutcome.Blocked, ex.Message); }
        if (Violating(rule, after)) return new(rule, status, StartupLockOutcome.WriteFailed, "Windows did not accept the change.");

        if (!finalSweep && recent.Count(x => at - x < BurstWindow) >= BurstReverts)
        {
            var wait = CoolDowns[Math.Min(status.Backoff, CoolDowns.Length - 1)];
            status = status with { State = StartupLockState.CoolingDown, RetryAfterUtc = at + wait, Backoff = Math.Min(status.Backoff + 1, CoolDowns.Length - 1), Note = $"{rule.Name} keeps turning itself back on. TidyWindow will look again in {(wait.TotalMinutes < 2 ? "a minute" : $"{wait.TotalMinutes:0} minutes")}." };
        }
        return new(rule, status, StartupLockOutcome.Blocked);
    }

    // The item is wrong when it exists where a removed one should not, or is switched on where an off one should not be. One that is missing is only
    // "wrong" for a removed rule's opposite, which is nothing: an updater deletes and recreates its Run value within milliseconds, so a switched-off rule is never pruned for an absence.
    private static bool Violating(StartupLockRule rule, StartupEntry? entry) => entry is not null && (rule.KeepRemoved || entry.Enabled);

    // Everything on the rule other than its id must agree with the item the id finds.
    private static string? Mismatch(StartupLockRule rule, StartupEntry entry) =>
        entry.Kind == rule.Kind && entry.Scope == rule.Scope && string.Equals(entry.Source, rule.Source, StringComparison.Ordinal) && string.Equals(entry.Key, rule.Key, StringComparison.Ordinal)
            ? null
            : "This rule no longer matches the item it was made for, so nothing was changed.";

    private void Put(StartupLockRule rule, StartupEntry entry)
    {
        if (rule.KeepRemoved)
        {
            // Only the kinds the rule file can describe, and only ones TidyWindow also removes on request.
            switch (entry.Kind)
            {
                case StartupKind.RunKey when entry.CanRemove:
                    writer.RemoveRun(entry.Scope, entry.Source, entry.Key);
                    // The writer forgets the item's "off" record when it removes a value. Putting the 03 back means that if the app writes the value
                    // again without touching Explorer's record, Windows still skips it at the next sign-in.
                    if (StartupLocations.ApprovedKey(entry.Source) is { } runKey) writer.SetApproved(entry.Scope, runKey, entry.Key, false);
                    break;
                case StartupKind.StartupFolder when entry.CanRemove:
                    writer.RemoveFolderItem(entry.Scope, entry.Key);
                    writer.SetApproved(entry.Scope, "StartupFolder", entry.Key, false);
                    break;
                default: throw new InvalidOperationException("That kind of item cannot be kept removed.");
            }
            return;
        }
        if (!entry.CanToggle) throw new InvalidOperationException("Windows has no on/off switch for this item.");
        switch (entry.Kind)
        {
            case StartupKind.RunKey or StartupKind.StartupFolder:
                var approved = entry.Kind == StartupKind.StartupFolder ? "StartupFolder" : StartupLocations.ApprovedKey(entry.Source) ?? throw new InvalidOperationException("Windows has no on/off record for this item.");
                writer.SetApproved(rule.UserShadowMachine ? StartupScope.User : entry.Scope, approved, entry.Key, false);
                break;
            case StartupKind.ScheduledTask: writer.SetTask(entry.Key, false); break;
            // Manual, never Disabled: Windows can still start the service when something needs it.
            case StartupKind.Service: writer.SetService(entry.Key, 3, false); break;
            case StartupKind.StoreApp:
                var parts = entry.Key.Split('|');
                if (parts.Length != 2) throw new InvalidOperationException("That app's startup task cannot be changed.");
                writer.SetStoreTask(parts[0], parts[1], false);
                break;
            default: throw new InvalidOperationException("That item cannot be changed.");
        }
    }
}

/// <summary>
/// Coalesces a burst of change notifications into one sweep. A sweep runs once things have been quiet for <c>quiet</c>, and never later than
/// <c>longest</c> after the first notification, so an app that keeps writing cannot hold it off forever.
/// </summary>
public sealed class StartupSweepDebounce(TimeSpan? quiet = null, TimeSpan? longest = null)
{
    private readonly TimeSpan quietFor = quiet ?? TimeSpan.FromMilliseconds(250);
    private readonly TimeSpan most = longest ?? TimeSpan.FromSeconds(2);
    private DateTimeOffset? first, last;

    public bool Pending => last is not null;

    public void Signal(DateTimeOffset at) { first ??= at; last = at; }

    /// <summary>How long until the sweep is due (zero when it is due now), or null when nothing is waiting.</summary>
    public TimeSpan? Due(DateTimeOffset at)
    {
        if (first is not { } start || last is not { } end) return null;
        var due = Min(end + quietFor, start + most);
        return due <= at ? TimeSpan.Zero : due - at;
    }

    /// <summary>True once, when a sweep is due; the notifications that made it due are then spent.</summary>
    public bool Take(DateTimeOffset at)
    {
        if (Due(at) != TimeSpan.Zero) return false;
        first = last = null;
        return true;
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;
}

/// <summary>Runs every rule of a store through the engine once and keeps what happened beside the rules.</summary>
public sealed class StartupLockSweeper(StartupLockEngine engine, IStartupLockStore store, IStartupLockStore? alsoLooksAt = null)
{
    /// <summary>One look at every rule. Rules the engine cannot write (a person's watcher looking at machine rules) come back as <see cref="StartupLockOutcome.NeedsMachine"/>.</summary>
    public IReadOnlyList<StartupLockResult> Sweep(bool finalSweep = false)
    {
        var rules = store.Rules();
        var kept = store.Statuses();
        var statuses = new Dictionary<string, StartupLockStatus>(StringComparer.OrdinalIgnoreCase);
        var results = new List<StartupLockResult>();
        foreach (var rule in rules)
        {
            var result = engine.Enforce(rule, kept.GetValueOrDefault(rule.Id), finalSweep);
            statuses[rule.Id] = result.Status;
            results.Add(result);
        }
        // Rules of a store that only this watcher looks at are never written and their status is not kept here.
        if (alsoLooksAt is not null)
            foreach (var rule in alsoLooksAt.Rules()) results.Add(engine.Enforce(rule, alsoLooksAt.Statuses().GetValueOrDefault(rule.Id), finalSweep));
        // Written only when something changed, so an idle sweep touches no file (and wakes nothing that is watching for one).
        if (!Same(kept, statuses)) store.SaveStatuses([.. statuses.Values]);
        return results;
    }

    private static bool Same(IReadOnlyDictionary<string, StartupLockStatus> a, Dictionary<string, StartupLockStatus> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (id, status) in b)
            if (!a.TryGetValue(id, out var old) || !Equal(old, status)) return false;
        return true;
    }

    private static bool Equal(StartupLockStatus x, StartupLockStatus y) =>
        x.State == y.State && x.BlockedCount == y.BlockedCount && x.LastBlockedUtc == y.LastBlockedUtc && x.RetryAfterUtc == y.RetryAfterUtc && x.RunningWhenPaused == y.RunningWhenPaused
        && x.Note == y.Note && x.Backoff == y.Backoff && x.Reverts.SequenceEqual(y.Reverts);
}
