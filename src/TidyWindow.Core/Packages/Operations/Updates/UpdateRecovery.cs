using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <param name="Result">The last command that ran, which decides whether the update worked.</param>
/// <param name="Trail">Each thing that was tried, in order, as a sentence a person can read.</param>
public sealed record UpdateLadderResult(CommandResult Result, IReadOnlyList<string> Trail);

/// <summary>
/// What happens after WinGet fails to update an app, the counterpart of <see cref="UninstallRecovery"/>. An update fails for reasons that each have their own remedy:
/// the internet connection hiccuped, Windows Installer is busy, the installer needs administrator rights (and then reveals the app is still running), the app or a background helper of it is running
/// (an MSI that fails with the opaque 1603 says which in its own log), the vendor changed the installer after WinGet recorded its checksum, or the installer needs its own window. Each remedy is tried at most once and only when the failure points to it.
/// Nothing here runs before the first failure, and nothing here ever switches off WinGet's checksum check.
/// </summary>
/// <param name="appClosePrompt">Asks the person to close an app, or let TidyWindow close it, when something other than a quiet background program keeps the update from finishing. Without one nothing is asked and the update just fails with the reason.</param>
/// <param name="serviceController">Stops the Windows services of a Store package (needs administrator rights, which the package helper has). Without one a blocking service is only named.</param>
/// <param name="msiLogs">Reads the log of an MSI installer that failed, which WinGet names in its output. Without one a failed MSI is only known by its exit code.</param>
public sealed class UpdateRecovery(IInstallSystem system, IUninstallHost host, ICommandRunner runner, IWingetDiagnostics? diagnostics = null, NativeUpdate? native = null, SignedInstallerUpdate? signedUpdate = null,
    IAppClosePrompt? appClosePrompt = null, IPackageServiceController? serviceController = null, IMsiLogReader? msiLogs = null)
{
    /// <summary>How a retried WinGet command differs from the first one.</summary>
    public sealed record Variant(bool Elevated = false, bool Interactive = false, bool Store = false);

    public TimeSpan BusyWait { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan BusyPoll { get; init; } = TimeSpan.FromSeconds(2);
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (time, token) => Task.Delay(time, token);
    /// <summary>How long to wait before the one more try after a network error (a name that would not resolve, a timeout, a busy server).</summary>
    public TimeSpan NetworkRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
    /// <summary>The folder a Store package full name is installed in, or null. Replaceable in tests.</summary>
    public Func<string, string?> PackageFolder { get; init; } = RegistryPackageFolder;

    /// <summary>The app's own updater (tier 1), or null when this PC has none for it.</summary>
    public NativeUpdate? Native => native;
    public IWingetDiagnostics? Diagnostics => diagnostics;

    private static bool Succeeded(CommandResult result) => result.ExitCode is 0 or 1641 or 3010;
    private static bool NotStarted(CommandResult result) => result.ExitCode == -1 && result.Output.Length == 0 && result.Error.Length > 0;
    private static bool Declined(CommandResult result) => result.Error.Contains("declined", StringComparison.OrdinalIgnoreCase);

    /// <summary>A command run through the Windows permission prompt cannot have its output captured; when it fails with nothing to say, keep what the run before it said.</summary>
    private static CommandResult Keep(CommandResult before, CommandResult after) =>
        Succeeded(after) || !string.IsNullOrWhiteSpace(after.Output) || !string.IsNullOrWhiteSpace(after.Error) ? after : after with { Output = before.Output, Error = before.Error };

    private static IReadOnlyList<string> Ids(ManagedPackage app) => app.StoreProductId is { Length: > 0 } store ? [app.Id, store] : [app.Id];

    /// <summary>
    /// The run's result corrected by WinGet's own log for it. Used after an elevated run, whose output cannot be captured, and when WinGet exits 0 without the app changing:
    /// WinGet can report success while Windows' package system refused (0x80073D02, 0x80073D28), and the log holds the real error.
    /// </summary>
    public CommandResult Diagnose(ManagedPackage app, CommandResult result, DateTimeOffset since)
    {
        var findings = diagnostics?.Read(since, Ids(app));
        return findings is { HasFailure: true } ? WingetDiagLog.Apply(result, findings) : result;
    }

    public async Task<UpdateLadderResult> RecoverAsync(ManagedPackage app, CommandResult first, Func<Variant, Task<CommandResult>> rerun, Func<Task<CommandResult>> refreshSource, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var trail = new List<string>();
        var result = first;
        if (app.Manager != ManagerKind.Winget) return new(result, trail);
        var variant = new Variant();
        var tried = new HashSet<string>();
        var retriedAfterRefresh = false;
        // What the log of a failed MSI installer says (error 1603 alone says nothing), and which log that was, so a retry that fails the same way is not reported twice.
        MsiLogFindings? msi = null;
        string? lastMsiLog = null;
        var uninstall = new UninstallRecovery(system, host, runner);
        // WinGet says the new version is staged and only the app's restart is missing; the corrected result keeps those words, and this remembers them across runs.
        var deferredSeen = InstallFailure.UpgradeDeferred(first);

        async Task<CommandResult> Again(string what)
        {
            Say(progress, what);
            var started = Now();
            var next = await rerun(variant).ConfigureAwait(false);
            deferredSeen |= InstallFailure.UpgradeDeferred(next);
            var how = $"{(variant.Elevated ? " as administrator" : "")}{(variant.Store ? " from the Microsoft Store" : "")}{(variant.Interactive ? " with the installer’s own window" : "")}";
            trail.Add(NotStarted(next) ? $"Did not run the update again{how}: {next.Error.Trim()}" : $"Ran the update again{how}; it returned {next.ExitCode}.");
            if (NotStarted(next)) return next;
            var findings = (variant.Elevated || next.ExitCode == 0) ? diagnostics?.Read(started, Ids(app)) : null;
            if (findings is { HasFailure: true })
            {
                var corrected = WingetDiagLog.Apply(next, findings);
                trail.Add(findings.InstallerCode is { } code ? $"WinGet’s own log for that run says the installer failed with {code}." : "WinGet’s own log for that run records a failure.");
                return corrected;
            }
            return variant.Elevated ? Keep(result, next) : next;
        }

        while (!Succeeded(result))
        {
            token.ThrowIfCancellationRequested();
            var inner = InstallFailure.InnerExitCode(result);
            var code = unchecked((uint)result.ExitCode);
            // 0x800704C7 is ERROR_CANCELLED: the person said no to the Windows permission prompt, so it is not asked a second time.
            if (inner is 1602 or 1223 || inner == unchecked((int)0x800704C7) || code is 0x8A15010C or 0x800704C7 || Declined(result)) break;

            // 0. The internet connection or the download server hiccuped (a name that would not resolve, a timeout, a dropped connection, a busy server): one more try, a moment later, often works.
            if (InstallFailure.IsTransientNetworkError(result) && tried.Add("network"))
            {
                Say(progress, "A network problem stopped the download. Waiting a moment, then trying once more…");
                trail.Add($"WinGet could not reach the download server (a network problem). TidyWindow waited {NetworkRetryDelay.TotalSeconds:0} seconds and tried again.");
                await Delay(NetworkRetryDelay, token).ConfigureAwait(false);
                result = await Again("Trying the update again…").ConfigureAwait(false);
                continue;
            }

            // An MSI that fails with 1603 ("a fatal error") has the real reason in its own log, which WinGet names; it decides what is tried next.
            msi = null;
            if (inner == 1603 && msiLogs is not null && UninstallRecovery.Safe(() => msiLogs.Read(result.Output + "\n" + result.Error)) is { } diagnosed)
            {
                msi = diagnosed;
                if (!diagnosed.File.Equals(lastMsiLog, StringComparison.Ordinal))
                {
                    lastMsiLog = diagnosed.File;
                    trail.Add($"Windows Installer’s own log says: {diagnosed.Summary}");
                    result = result with { Output = (result.Output + "\n" + $"Windows Installer’s own log says: {diagnosed.Summary}").Trim() };
                }
            }

            // 1. Windows Installer is busy with something else: wait for it instead of failing the same way again.
            if ((inner == 1618 || code == 0x8A150102) && tried.Add("wait"))
            {
                Say(progress, "Waiting for another Windows Installer task to finish…");
                var idle = await UninstallRecovery.WaitForInstallerAsync(system, BusyWait, BusyPoll, Delay, token).ConfigureAwait(false);
                trail.Add(idle ? "Waited for the other Windows Installer task to finish." : $"Another Windows Installer task was still running after {BusyWait.TotalSeconds:0} seconds.");
                if (idle) result = await Again("Trying the update again…").ConfigureAwait(false);
                continue;
            }

            // 2. The installer needs administrator rights. This comes before closing programs: it ends nothing, and its own log may show what else is in the way.
            if (!host.IsAdministrator && !variant.Elevated && (NeedsAdministrator(result, inner) || msi is { NeedsAdministrator: true }) && tried.Add("admin"))
            {
                variant = variant with { Elevated = true };
                var again = await Again($"{app.Name} needs administrator permission. Asking Windows for it…").ConfigureAwait(false);
                // A run that was not started because WinGet's program must not be given administrator rights leaves the first failure in place.
                if (NotStarted(again) && !Declined(again)) { variant = variant with { Elevated = false }; continue; }
                result = again;
                continue;
            }

            // 3. The app, or a helper of it in the tray, is running, which blocks the update. Windowed programs are asked to close and never ended: a window may be asking to save.
            // What TidyWindow cannot close by itself (a window, a Windows service, a program with more rights) is put to the person, when there is a way to ask.
            var running = InstallFailure.AppIsRunning(result) || msi is { InUse: true };
            List<string>? blockedFolders = null; List<string>? blockedPackages = null;
            // A bare 1603 may be a program or a service of the app holding its files; look before giving up on silent and opening the installer's own window.
            if (!running && inner == 1603 && !tried.Contains("close"))
            {
                blockedFolders = BlockedFolders(app, result, uninstall);
                blockedPackages = BlockingPackages(app, result);
                var seen = Inspect(blockedFolders, blockedPackages);
                if (seen.Any)
                {
                    running = true;
                    trail.Add($"{app.Name}’s installer failed while {seen.Describe()} ran from its folder, which can keep an installer from replacing files.");
                }
            }
            if (running && tried.Add("close"))
            {
                var folders = blockedFolders ?? BlockedFolders(app, result, uninstall);
                var packages = blockedPackages ?? BlockingPackages(app, result);
                var stopped = new List<BlockingService>();
                Closing outcome;
                try { outcome = await CloseBlockersAsync(app, folders, packages, deferredSeen || InstallFailure.UpgradeDeferred(result), stopped, trail, progress, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stopped.Count > 0) { await RestartServicesAsync(packages, stopped, trail, CancellationToken.None).ConfigureAwait(false); throw; }
                if (outcome == Closing.Stop) { await RestartServicesAsync(packages, stopped, trail, token).ConfigureAwait(false); break; }
                if (outcome == Closing.Retry)
                {
                    result = await Again("Trying the update again…").ConfigureAwait(false);
                    // A service that was stopped for an update that still did not go through is put back as it was.
                    if (!Succeeded(result)) await RestartServicesAsync(packages, stopped, trail, token).ConfigureAwait(false);
                }
                continue;
            }

            // 4. The vendor changed the installer after WinGet recorded its checksum. A refreshed catalog may already hold the new checksum; the check itself is never switched off.
            // When the catalog still does not, the installer WinGet names may be run directly, but only if Windows vouches for it (see SignedInstallerUpdate).
            if (InstallFailure.HashMismatch(result))
            {
                if (tried.Add("hash"))
                {
                    Say(progress, "The installer changed since WinGet recorded it. Refreshing WinGet’s catalog…");
                    var refreshed = await refreshSource().ConfigureAwait(false);
                    trail.Add($"Refreshed WinGet’s catalog (winget source update); it returned {refreshed.ExitCode}.");
                    if (Succeeded(refreshed)) { retriedAfterRefresh = true; result = await Again("Trying the update again with the refreshed catalog…").ConfigureAwait(false); continue; }
                }
                if (retriedAfterRefresh && signedUpdate is not null && OperatingSystem.IsWindows() && tried.Add("signed"))
                {
                    var signed = await signedUpdate.RunAsync(app, variant.Interactive, progress, token).ConfigureAwait(false);
                    if (signed.Result is null) trail.Add($"Did not run the downloaded installer directly: {signed.Refusal}.");
                    // A start that was refused (the permission prompt declined) ran nothing, so it is told as a refusal, and nothing is asked again.
                    else if (NotStarted(signed.Result)) { trail.Add($"Did not run the downloaded installer directly: {signed.Result.Error.Trim().TrimEnd('.')}."); result = signed.Result; }
                    else
                    {
                        trail.Add($"Downloaded the installer directly, verified its {signed.Signer} signature matches the installed app, and ran it ({signed.Engine}); it returned {signed.Result.ExitCode}.");
                        result = signed.Result;
                        if (Succeeded(result)) continue;
                    }
                    // Whatever it came to, WinGet is not run again: its checksum check is still what stops it.
                    if (!InstallFailure.HashMismatch(result)) break;
                }
                trail.Add($"The vendor changed {app.Name}’s installer after WinGet recorded its checksum, and WinGet’s catalog does not have the new one yet. TidyWindow does not turn off WinGet’s checksum check. Update it from the app’s own updater or the vendor’s website.");
                break;
            }

            // 5. The newer version installs a different way than the installed one. The app's own updater is tried before this ladder; the Store is the other way.
            if (code == 0x8A15008E)
            {
                if (ManagedPackage.IsStoreProductId(app.StoreProductId) && !variant.Store && tried.Add("store"))
                {
                    variant = variant with { Store = true };
                    result = await Again($"The newer {app.Name} installs a different way. Trying the Microsoft Store’s copy…").ConfigureAwait(false);
                    continue;
                }
                trail.Add($"WinGet can’t update {app.Name} because the newer version installs a different way, and TidyWindow knows no updater of the app’s own to use. Update it from the app itself.");
                break;
            }

            // Windows Installer's saved copy of the installed version is gone: the installer's own window would fail the same way, so the person is told what to repair instead.
            if (msi is { PriorInstallMissing: true })
            {
                trail.Add($"Windows Installer cannot remove the version of {app.Name} that is installed now, because its saved copy is missing or damaged. Repair or uninstall {app.Name} (Repair, Windows Installer), then update it again. Opening the installer’s own window would fail the same way, so TidyWindow did not.");
                break;
            }

            // 6. Last resort: the installer failed even run silently, which usually means it needs its own window. WinGet opens it once.
            if (!variant.Interactive && inner is 1 or 1603 && !NotStarted(result) && tried.Add("interactive"))
            {
                variant = variant with { Interactive = true };
                result = await Again($"{app.Name}’s installer failed silently. Opening its own window…").ConfigureAwait(false);
                continue;
            }
            break;
        }
        return new(result, trail);
    }

    private static bool NeedsAdministrator(CommandResult result, int? inner) =>
        InstallFailure.NeedsAdministrator(result) || inner is 1925 or 5 or unchecked((int)0x80070005) or unchecked((int)0x80073D28);

    /// <summary>Where the app that is blocking the update runs from: the packages Windows named, else the Store package the id carries, else the folder the app's Windows list entry names.</summary>
    private List<string> BlockedFolders(ManagedPackage app, CommandResult result, UninstallRecovery uninstall)
    {
        var folders = new List<string>();
        void Add(string? folder)
        {
            if (folder is { Length: > 0 } && Path.IsPathRooted(folder) && UninstallRecovery.Safe(() => system.FolderExists(folder)) && !folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
        }
        foreach (var name in WingetDiagLog.BlockingPackageNames(result.Output + "\n" + result.Error)) Add(UninstallRecovery.Safe(() => PackageFolder(name)));
        if (folders.Count > 0) return folders;
        if (UninstallRecovery.StoreFullName(app) is { } full) Add(UninstallRecovery.Safe(() => PackageFolder(full)));
        if (folders.Count > 0) return folders;
        if (UninstallRecovery.Safe(() => uninstall.FindEntry(app)) is { } entry) Add(UninstallRecovery.Safe(() => uninstall.ProgramFolder(entry)));
        return folders;
    }

    /// <summary>The Store packages Windows named as in use, and the one the app's own id carries: the full names a service stop is allowed to be asked about.</summary>
    private static List<string> BlockingPackages(ManagedPackage app, CommandResult result)
    {
        var names = new List<string>(WingetDiagLog.BlockingPackageNames(result.Output + "\n" + result.Error));
        if (UninstallRecovery.StoreFullName(app) is { } own) names.Add(own);
        return [.. names.Where(x => PackageFullName.IsValid(x)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private enum Closing { Retry, Continue, Stop }

    private RunningBlockers Inspect(IReadOnlyList<string> folders, IReadOnlyList<string> packages) =>
        UninstallRecovery.Safe(() => host.InspectBlockers(folders, packages)) ?? RunningBlockers.None;

    private async Task<(List<string> Closed, List<string> Open)> CloseAllAsync(IReadOnlyList<string> folders, IReadOnlyList<string> packages, CancellationToken token)
    {
        var closed = new List<string>(); var open = new List<string>();
        foreach (var folder in folders)
        {
            var found = await host.CloseProgramsInAsync(folder, token).ConfigureAwait(false);
            closed.AddRange(found.Closed); open.AddRange(found.StillOpen);
        }
        if (packages.Count > 0)
        {
            var found = await host.ClosePackageProgramsAsync(packages, token).ConfigureAwait(false);
            closed.AddRange(found.Closed); open.AddRange(found.StillOpen);
        }
        return (closed.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), open.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// Gets what keeps the app from updating out of the way, or puts it to the person. Background programs are closed at once. Windows, services and programs with more rights are
    /// only asked about, and only when there is something to ask with; a window is never ended, and a service is stopped only when the person says so.
    /// </summary>
    private async Task<Closing> CloseBlockersAsync(ManagedPackage app, List<string> folders, List<string> packages, bool deferred, List<BlockingService> stopped, List<string> trail, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var blockers = Inspect(folders, packages);
        var prompt = appClosePrompt;
        // With someone to ask, a window or a service is never closed before they have said so; only background programs are closed unasked.
        var askFirst = prompt is not null && blockers.HasUserFacingOrPrivileged;
        if (!askFirst && prompt is null && !blockers.Any && folders.Count == 0)
        {
            trail.Add($"{app.Name} is running, but TidyWindow could not tell where it runs from, so it closed nothing. Close {app.Name} (and its icon by the clock), then update again.");
            return Closing.Stop;
        }
        // Where it runs from is unknown and nothing can be seen running: there is nothing to close, so the person is asked straight away.
        if (!askFirst && (blockers.Any || folders.Count > 0))
        {
            Say(progress, $"Closing {app.Name} if it is running…");
            var (closed, open) = await CloseAllAsync(folders, packages, token).ConfigureAwait(false);
            if (closed.Count > 0) trail.Add($"Closed {string.Join(", ", closed)}, which {(closed.Count == 1 ? "was" : "were")} running in the background.");
            if (prompt is null)
            {
                // A window that stayed open belongs to a person; every other remedy would run the installer into it again.
                if (open.Count > 0) { trail.Add($"{string.Join(", ", open)} is still open. Save your work and close it yourself, then update again."); return Closing.Stop; }
                if (blockers.Services.Count > 0 || blockers.Elevated.Count > 0)
                    trail.Add($"{app.Name} is also held open by {new RunningBlockers([], [], blockers.Elevated, blockers.Services).Describe()}, which TidyWindow does not stop here. Close {app.Name} and stop that, then update again.");
                if (closed.Count > 0) return Closing.Retry;
                if (blockers.Services.Count == 0 && blockers.Elevated.Count == 0) trail.Add($"Nothing was running from the folders {app.Name} said were in use.");
                return Closing.Continue;
            }
            // The quiet case: only background programs, and they are closed. No one has to be asked.
            if (open.Count == 0 && closed.Count > 0) return Closing.Retry;
        }

        var asked = 0; var stayedOpen = false;
        while (prompt is not null)
        {
            blockers = Inspect(folders, packages);
            var known = blockers.Any;
            var canStopServices = blockers.Services.Count > 0 && packages.Count > 0 && serviceController is not null;
            var canClose = blockers.Windowed.Count + blockers.Background.Count > 0 || canStopServices;
            var request = new AppClosePromptRequest(app.Name, app.Id, blockers.Windowed, blockers.Background, blockers.Elevated, blockers.Services, canClose, deferred, stayedOpen,
                known ? () => Inspect(folders, packages).Any : null);
            Say(progress, known ? $"{app.Name} can’t finish updating while {blockers.Describe()} is running. Waiting for you…" : $"Windows says {app.Name} is still in use. Waiting for you to close it…");
            var decision = await prompt.AskAsync(request, token).ConfigureAwait(false);
            asked++;
            switch (decision)
            {
                case AppCloseDecision.Skip:
                    var deferredNote = blockers.Services.Count > 0
                        ? "WinGet had already staged the new version; it finishes after that service stops or Windows restarts."
                        : $"WinGet had already staged the new version; it finishes the next time {app.Name} is restarted.";
                    trail.Add($"You skipped updating {app.Name}. {(known ? $"It was held open by {blockers.Describe()}." : "Windows said it was still in use.")} " +
                        (deferred ? deferredNote : $"{app.Name} was not changed."));
                    return Closing.Stop;
                case AppCloseDecision.ClosedByUser:
                    trail.Add($"{app.Name} was closed, so TidyWindow tried the update again.");
                    return Closing.Retry;
                case AppCloseDecision.Retry:
                    trail.Add("You asked to try again.");
                    return Closing.Retry;
            }

            // CloseAndRetry: what runs for the person is closed, a blocking service is stopped by the administrator helper, and a window that stays open is asked about once more.
            Say(progress, $"Closing {app.Name}…");
            var (nowClosed, nowOpen) = await CloseAllAsync(folders, packages, token).ConfigureAwait(false);
            if (nowClosed.Count > 0) trail.Add($"Closed {string.Join(", ", nowClosed)}.");
            if (canStopServices) await StopServicesAsync(blockers.Services, packages, stopped, trail, progress, token).ConfigureAwait(false);
            if (nowOpen.Count == 0) return Closing.Retry;
            if (asked >= 2)
            {
                trail.Add($"{string.Join(", ", nowOpen)} is still open. Save your work and close it yourself, then update again.");
                return Closing.Stop;
            }
            stayedOpen = true;
            trail.Add($"{string.Join(", ", nowOpen)} stayed open, which may mean it is asking you to save. You were asked to close it yourself.");
        }
        return Closing.Continue;
    }

    /// <summary>
    /// Gets what runs from <paramref name="folder"/> out of the way before an update that TidyWindow runs itself: background programs are closed, and a window, a service or an administrator program is put to the person.
    /// Null when nothing is in the way any more, else the reason that finishes the sentence "X was not updated: …".
    /// </summary>
    public async Task<string?> MakeRoomAsync(ManagedPackage app, string folder, List<string> trail, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        List<string> folders = [folder];
        if (!Inspect(folders, []).Any) return null;
        var outcome = await CloseBlockersAsync(app, folders, [], deferred: false, [], trail, progress, token).ConfigureAwait(false);
        var left = Inspect(folders, []);
        if (outcome != Closing.Stop && !left.Any) return null;
        return left.Any ? $"it is still running ({left.Describe()}). Save your work, quit it completely (including its icon by the clock), then update again" : "you chose to leave it running";
    }

    private async Task StopServicesAsync(IReadOnlyList<BlockingService> services, IReadOnlyList<string> packages, List<BlockingService> stopped, List<string> trail, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var names = string.Join(", ", services.Select(x => x.ServiceName));
        Say(progress, $"Stopping {names}…");
        try
        {
            var reply = await serviceController!.StopPackageServicesAsync(packages, token).ConfigureAwait(false);
            stopped.AddRange(reply.Done);
            if (reply.Done.Count > 0) trail.Add($"Stopped {(reply.Done.Count == 1 ? "the background service" : "the background services")} {string.Join(", ", reply.Done.Select(x => x.ServiceName))}.");
            if (reply.Failed.Count > 0) trail.Add($"{string.Join(", ", reply.Failed.Select(x => x.ServiceName))} did not stop, so the update may fail again.");
        }
        // The person said no to the Windows permission prompt that the helper needs: that is their answer, not a failure of the update.
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { trail.Add($"Administrator permission was declined, so {names} was not stopped."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PackageHostException or InvalidOperationException)
        {
            trail.Add($"{names} could not be stopped: {ex.Message.Trim().TrimEnd('.')}.");
        }
    }

    private async Task RestartServicesAsync(IReadOnlyList<string> packages, List<BlockingService> stopped, List<string> trail, CancellationToken token)
    {
        var again = stopped.Where(x => x.AutoStart).Select(x => x.ServiceName).ToList();
        stopped.Clear();
        if (again.Count == 0 || serviceController is null) return;
        try
        {
            var reply = await serviceController.StartPackageServicesAsync(packages, again, token).ConfigureAwait(false);
            if (reply.Done.Count > 0) trail.Add($"Started {string.Join(", ", reply.Done.Select(x => x.ServiceName))} again, since the update did not go through.");
            if (reply.Failed.Count > 0) trail.Add($"{string.Join(", ", reply.Failed.Select(x => x.ServiceName))} could not be started again; it starts the next time Windows does.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PackageHostException or InvalidOperationException or OperationCanceledException)
        {
            trail.Add($"{string.Join(", ", again)} could not be started again ({ex.Message.Trim().TrimEnd('.')}); it starts the next time Windows does.");
        }
    }

    private static string? RegistryPackageFolder(string fullName) => OperatingSystem.IsWindows() ? ReadPackageFolder(fullName) : null;

    /// <summary>The package's folder: the current user's package list first, else the machine-wide <c>WindowsApps</c> folder. The name is checked against the package full-name pattern first.</summary>
    [SupportedOSPlatform("windows")]
    private static string? ReadPackageFolder(string fullName) => PackageFolders.Resolve(fullName, ReadRepository);

    [SupportedOSPlatform("windows")]
    private static string? ReadRepository(string fullName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages\" + fullName);
        return key?.GetValue("PackageRootFolder") as string;
    }

    private static void Say(IProgress<CommandOutput>? progress, string text)
    {
        try { progress?.Report(new(text, CommandOutputKind.Notice)); }
        catch { /* A display failure must not stop the update. */ }
    }
}
