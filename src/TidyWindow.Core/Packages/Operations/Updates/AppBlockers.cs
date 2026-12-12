namespace TidyWindow.Next.Core;

/// <summary>A Windows service that runs from an app's folder and so keeps Windows from replacing the app (a packaged service such as Claude's <c>CoworkVMService</c>).</summary>
/// <param name="AutoStart">Whether Windows starts it by itself, so it is worth starting again if the update does not go through.</param>
public sealed record BlockingService(string ServiceName, string DisplayName, bool AutoStart);

/// <summary>
/// What is running from an app's folder (or under its package identity), sorted by what can be done about it: windowed programs a person may be working in, background programs
/// TidyWindow can end, programs that run with more rights than TidyWindow (so only their owner can end them), and Windows services.
/// </summary>
public sealed record RunningBlockers(IReadOnlyList<string> Windowed, IReadOnlyList<string> Background, IReadOnlyList<string> Elevated, IReadOnlyList<BlockingService> Services)
{
    public static RunningBlockers None { get; } = new([], [], [], []);
    public bool Any => Windowed.Count > 0 || Background.Count > 0 || Elevated.Count > 0 || Services.Count > 0;
    /// <summary>Something a quiet close of background programs does not deal with: a window, a program TidyWindow may not end, or a service.</summary>
    public bool HasUserFacingOrPrivileged => Windowed.Count > 0 || Elevated.Count > 0 || Services.Count > 0;

    /// <summary>The blockers in a sentence, such as "the open window of Claude.exe and the background service CoworkVMService".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Windowed.Count > 0) parts.Add($"{(Windowed.Count == 1 ? "the open window of " : "the open windows of ")}{string.Join(", ", Windowed)}");
        if (Background.Count > 0) parts.Add($"{string.Join(", ", Background)} running in the background");
        if (Elevated.Count > 0) parts.Add($"{(Elevated.Count == 1 ? "the administrator program " : "the administrator programs ")}{string.Join(", ", Elevated)}");
        if (Services.Count > 0) parts.Add($"{(Services.Count == 1 ? "the background service " : "the background services ")}{string.Join(", ", Services.Select(x => x.ServiceName))}");
        return parts.Count switch { 0 => "", 1 => parts[0], _ => string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1] };
    }
}

/// <summary>What the update flow shows a person who has to deal with something that keeps an app from updating.</summary>
/// <param name="CanAutoClose">TidyWindow can close what is in the way itself (the person only has to say go).</param>
/// <param name="IsDeferredUpgrade">WinGet staged the new version and only the restart of the app is missing.</param>
/// <param name="RetriedAfterWindowStayedOpen">A window refused to close the first time (it may be asking to save), so this is the second ask.</param>
/// <param name="StillBlocked">Whether something still blocks the update; polled while waiting so a person who closes the app themselves is not kept waiting. Null when there is nothing to poll.</param>
public sealed record AppClosePromptRequest(string AppName, string PackageId, IReadOnlyList<string> WindowedProcesses, IReadOnlyList<string> BackgroundProcesses, IReadOnlyList<string> ElevatedProcesses,
    IReadOnlyList<BlockingService> Services, bool CanAutoClose, bool IsDeferredUpgrade, bool RetriedAfterWindowStayedOpen, Func<bool>? StillBlocked);

/// <summary>What the person chose: let TidyWindow close what it can and try again, try again (they closed it), give up on this update, or the app was closed by the person meanwhile.</summary>
public enum AppCloseDecision { CloseAndRetry, Retry, Skip, ClosedByUser }

/// <summary>Asks the person to deal with an app that keeps an update from finishing. Implemented by the interface; the update flow never waits on anything but this and the person.</summary>
public interface IAppClosePrompt
{
    Task<AppCloseDecision> AskAsync(AppClosePromptRequest request, CancellationToken token);
}

/// <param name="Done">The services that were stopped (or started).</param>
/// <param name="Failed">The services that were found but did not stop (or start).</param>
public sealed record PackageServiceReply(IReadOnlyList<BlockingService> Done, IReadOnlyList<BlockingService> Failed)
{
    public static PackageServiceReply Empty { get; } = new([], []);
}

/// <summary>Stops and starts the Windows services of Store packages. Stopping one needs administrator rights, which the elevated package helper has.</summary>
public interface IPackageServiceController
{
    /// <summary>Stops every running service that runs from one of the packages' folders. <see cref="PackageServiceReply.Done"/> holds those that stopped.</summary>
    Task<PackageServiceReply> StopPackageServicesAsync(IReadOnlyList<string> packageFullNames, CancellationToken token);
    /// <summary>Starts the named services again, each only if it still runs from one of the packages' folders.</summary>
    Task<PackageServiceReply> StartPackageServicesAsync(IReadOnlyList<string> packageFullNames, IReadOnlyList<string> serviceNames, CancellationToken token);
}
