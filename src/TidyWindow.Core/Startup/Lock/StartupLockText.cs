namespace TidyWindow.Next.Core;

/// <summary>The plain words the Startup page shows for "Keep off", worked out here so they can be checked without the page.</summary>
public static class StartupLockText
{
    /// <summary>The name of the kept-off mark, with how many times the item was put back.</summary>
    public static string Badge(StartupLockStatus? status)
    {
        if (status is null) return "Kept off";
        var blocked = status.BlockedCount switch { 0 => "", 1 => " · stopped it once", var n => $" · stopped it {n:N0} times" };
        return status.State switch
        {
            StartupLockState.Conflict => "Keep off paused" + blocked,
            StartupLockState.CoolingDown => "Kept off, resting briefly" + blocked,
            _ => "Kept off" + blocked
        };
    }

    /// <summary>The tooltip on the kept-off mark: why it is watched, plus the count or the resting note when there is one.</summary>
    public static string Tip(StartupLockStatus? status)
    {
        const string why = "If this switches itself back on, TidyWindow switches it off again.";
        var extra = status is { BlockedCount: > 0 } || status?.State is StartupLockState.CoolingDown or StartupLockState.Conflict;
        return extra ? $"{Badge(status)}. {why}" : why;
    }

    /// <summary>The warning for an item that kept turning itself back on until TidyWindow stopped fighting it, or null when the rule is not paused.</summary>
    public static string? Conflict(string name, StartupLockStatus? status)
    {
        if (status is not { State: StartupLockState.Conflict }) return null;
        var times = Math.Max(status.Reverts.Count, StartupLockEngine.ConflictReverts);
        var running = status.RunningWhenPaused ? $" {name} is running right now, so closing it also helps." : "";
        return $"{name} turned itself back on {times:N0} times in half an hour, so TidyWindow stopped switching it off. " +
               $"Turn off its startup in {name}'s own settings, or close it, then press Resume.{running}";
    }

    /// <summary>A short note while the circuit breaker is resting between attempts, or null.</summary>
    public static string? Resting(StartupLockStatus? status) =>
        status is { State: StartupLockState.CoolingDown, RetryAfterUtc: { } retry } ? $"It keeps turning itself back on. TidyWindow will look again at {retry.ToLocalTime():h:mm tt}." : null;

    /// <summary>The heading for the page-wide banner when one or more items kept fighting Keep off until TidyWindow paused.</summary>
    public static string ConflictBannerTitle(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => $"{names[0]} keeps turning itself back on",
        <= 3 => $"{names.Count} items keep turning themselves back on ({string.Join(", ", names)})",
        _ => $"{names.Count:N0} items keep turning themselves back on ({string.Join(", ", names.Take(3))} and {names.Count - 3:N0} more)"
    };

    /// <summary>The plain explanation beneath the conflict banner heading.</summary>
    public static string ConflictBannerNote(int count) => count switch
    {
        <= 0 => "",
        1 => "TidyWindow paused keeping it off so it is not fighting the app. Close the app or turn off its built-in auto-start setting before resuming.",
        _ => "TidyWindow paused keeping them off so it is not fighting those apps. Close those apps or turn off their built-in auto-start settings before resuming."
    };
}
