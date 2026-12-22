namespace TidyWindow.Next.Core;

/// <summary>The plain words the Startup page shows for "Keep off", worked out here so they can be checked without the page.</summary>
public static class StartupLockText
{
    /// <summary>The name of the kept-off mark, with how many times the item was put back.</summary>
    public static string Badge(StartupLockStatus? status)
    {
        if (status is null) return L.Get("startup.lock.kept_off");
        var blocked = status.BlockedCount == 0 ? "" : L.Plural("startup.lock.stopped_it", status.BlockedCount, ("count", status.BlockedCount.ToString("N0", L.Culture)));
        return status.State switch
        {
            StartupLockState.Conflict => L.Get("startup.lock.keep_off_paused") + blocked,
            StartupLockState.CoolingDown => L.Get("startup.lock.resting_briefly") + blocked,
            _ => L.Get("startup.lock.kept_off") + blocked
        };
    }

    /// <summary>The tooltip on the kept-off mark: why it is watched, plus the count or the resting note when there is one.</summary>
    public static string Tip(StartupLockStatus? status)
    {
        var why = L.Get("startup.lock.why");
        var extra = status is { BlockedCount: > 0 } || status?.State is StartupLockState.CoolingDown or StartupLockState.Conflict;
        return extra ? $"{Badge(status)}. {why}" : why;
    }

    /// <summary>The warning for an item that kept turning itself back on until TidyWindow stopped fighting it, or null when the rule is not paused.</summary>
    public static string? Conflict(string name, StartupLockStatus? status)
    {
        if (status is not { State: StartupLockState.Conflict }) return null;
        var times = Math.Max(status.Reverts.Count, StartupLockEngine.ConflictReverts);
        var running = status.RunningWhenPaused ? " " + L.Format("startup.lock.is_running_now", ("name", name)) : "";
        return L.Format("startup.lock.conflict", ("name", name), ("times", times.ToString("N0", L.Culture))) + running;
    }

    /// <summary><see cref="Conflict"/> in English, for the activity log.</summary>
    public static string? ConflictForLog(string name, StartupLockStatus? status)
    {
        if (status is not { State: StartupLockState.Conflict }) return null;
        var times = Math.Max(status.Reverts.Count, StartupLockEngine.ConflictReverts);
        var running = status.RunningWhenPaused ? $" {name} is running right now, so closing it also helps." : "";
        return $"{name} turned itself back on {times:N0} times in half an hour, so TidyWindow stopped switching it off. " +
               $"Turn off its startup in {name}'s own settings, or close it, then press Resume.{running}";
    }

    /// <summary>A short note while the circuit breaker is resting between attempts, or null.</summary>
    public static string? Resting(StartupLockStatus? status) =>
        status is { State: StartupLockState.CoolingDown, RetryAfterUtc: { } retry } ? L.Format("startup.lock.resting", ("time", retry.ToLocalTime().ToString("h:mm tt", L.Culture))) : null;

    /// <summary>The heading for the page-wide banner when one or more items kept fighting Keep off until TidyWindow paused.</summary>
    public static string ConflictBannerTitle(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => L.Format("startup.lock.banner_one", ("name", names[0])),
        <= 3 => L.Format("startup.lock.banner_few", ("count", names.Count), ("names", string.Join(", ", names))),
        _ => L.Format("startup.lock.banner_many", ("count", names.Count.ToString("N0", L.Culture)), ("names", string.Join(", ", names.Take(3))), ("more", (names.Count - 3).ToString("N0", L.Culture)))
    };

    /// <summary>The plain explanation beneath the conflict banner heading.</summary>
    public static string ConflictBannerNote(int count) => count switch
    {
        <= 0 => "",
        1 => L.Get("startup.lock.banner_note_one"),
        _ => L.Get("startup.lock.banner_note_many")
    };
}
