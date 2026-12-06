using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

public enum PackageAction { Update, Uninstall }
public enum ActionOutcome { Completed, RestartRequired, Unverified, Failed }
/// <summary>Where an installed app came from. WinGet also lists what it did not install: registry programs and Store apps, which it can still uninstall.</summary>
public enum AppOrigin { Package, WindowsProgram, StoreApp }
public sealed record ManagedPackage(ManagerKind Manager, string Id, string Name, string Version,
    string? AvailableVersion = null, bool Global = false, bool Held = false, string Note = "", string Source = "", string? StoreVersion = null,
    IReadOnlyList<InstalledCopy>? Copies = null, InstalledCopy? OnlyCopy = null, bool AllCopies = false, string? StoreProductId = null)
{
    /// <summary>The package is installed more than once (two versions, or 32-bit and 64-bit), which WinGet will not choose between.</summary>
    public bool HasCopies => Copies is { Count: > 1 };
    /// <summary>A newer version the Microsoft Store lists that WinGet's own catalog does not know of. It can be installed from the Store when its product id is known (<see cref="CanUpdateFromStore"/>); otherwise it is shown, not acted on.</summary>
    public bool HasStoreUpdate => StoreVersion is { Length: > 0 } && AvailableVersion is null && !Held;
    /// <summary>The Store update can be queued: WinGet applies it from the <c>msstore</c> source by the Store's own product id (for example <c>9PLM9XGG6VKS</c>).</summary>
    public bool CanUpdateFromStore => HasStoreUpdate && IsStoreProductId(StoreProductId);
    /// <summary>A Microsoft Store product id: twelve letters and digits for Store packages (9…), or fourteen for Store-listed desktop apps (XP…).</summary>
    public static bool IsStoreProductId(string? id) => id is { Length: 12 or 14 } && Regex.IsMatch(id, "^[A-Za-z0-9]{12,14}$");
    /// <summary>Something newer exists, whether TidyWindow can install it or only point to where it can be installed.</summary>
    public bool HasUpdateInfo => AvailableVersion is not null && !Held || HasStoreUpdate;
    public string Key => $"{Manager}:{Id}:{Global}";
    public string ManagerName => ManagerDefinition.All.Single(x => x.Kind == Manager).Name;
    public AppOrigin Origin => Manager != ManagerKind.Winget ? AppOrigin.Package
        : Id.StartsWith(@"ARP\", StringComparison.Ordinal) ? AppOrigin.WindowsProgram
        : Id.StartsWith(@"MSIX\", StringComparison.Ordinal) ? AppOrigin.StoreApp : AppOrigin.Package;
    public bool Updatable => Origin == AppOrigin.Package;
    /// <summary>An update can be queued: WinGet lists one, or the Store has one WinGet can install by product id.</summary>
    public bool CanQueueUpdate => !Held && (Updatable && AvailableVersion is not null || CanUpdateFromStore);
    /// <summary>The version, only when it is a plain version WinGet can match with <c>--version</c>: not "Unknown", not a cut-off cell (…), not a range (&lt; 1.2).</summary>
    public static string? UsableVersion(string? version) =>
        version?.Trim() is { Length: > 0 and <= 64 } v && !v.Equals("Unknown", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(v, @"^[0-9A-Za-z][0-9A-Za-z._+\-]*$") ? v : null;
}
/// <summary>One of several installed copies of a package, as WinGet lists it.</summary>
public sealed record InstalledCopy(string Name, string Version);
public sealed record ManagedInventory(ManagerKind Manager, IReadOnlyList<ManagedPackage> Packages, string? Error = null, string? UpdateError = null);
public sealed record PackageActionResult(ActionOutcome Outcome, string Message, string Detail);

/// <summary>Manages exact installed identities. Shares the install/setup operation gate.</summary>
/// <param name="store">Asked about newer Microsoft Store versions after WinGet has answered. Without it only the package managers' own answers are shown.</param>
public sealed class InstallationService(PackageService packages, ICommandRunner runner, IExecutableLocator locator, SkippedUpdates? skipped = null, UninstallRecovery? recovery = null, StoreUpdateCheck? store = null, UpdateRecovery? updateRecovery = null)
{
    private readonly SkippedUpdates skipped = skipped ?? new();

    /// <param name="installedReady">Told what is installed as soon as it is known, before the (much slower) check for updates starts, so a page can show the list while the check runs.</param>
    public async Task<ManagedInventory> ReadAsync(ManagerStatus manager, bool checkUpdates = true, CancellationToken token = default, IProgress<ManagedInventory>? installedReady = null)
    {
        var kind = manager.Definition.Kind;
        if (manager.Health != ManagerHealth.Ready || manager.Executable is null)
            return new(kind, [], $"{manager.Definition.Name} is unavailable. Check Overview.");
        try
        {
            IReadOnlyList<ManagedPackage> installed;
            if (kind == ManagerKind.Scoop)
            {
                var list = await runner.RunAsync(ScoopJson(manager, "list", "Name,Version,Source,Info"), token).ConfigureAwait(false);
                if (list.ExitCode == 1 && list.Output.Contains("There aren't any apps installed", StringComparison.OrdinalIgnoreCase)) return new(kind, []);
                if (list.ExitCode != 0) return new(kind, [], Failure(list));
                installed = InstallationOutput.ParseScoop(list.Output, updates: false);
            }
            else
            {
                var inventory = await packages.ReadInstalledAsync(manager, token, windowsApps: true).ConfigureAwait(false);
                if (inventory.Error is not null) return new(kind, [], inventory.Error);
                installed = inventory.Apps.Select(x => new ManagedPackage(kind, x.Id!, x.Name, x.Version, Source: x.Source, Copies: x.Copies))
                    .Where(x => !InstallationOutput.IsPlatformComponent(x)).ToArray();
            }
            if (!checkUpdates || installed.Count == 0) return new(kind, installed);
            try { installedReady?.Report(new(kind, installed)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* A display failure must not stop the update check. */ }
            try
            {
                var command = kind switch
                {
                    ManagerKind.Winget => packages.BuildCommand(kind, manager.Executable,
                        ["list", "--upgrade-available", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"], TimeSpan.FromSeconds(45)),
                    ManagerKind.Chocolatey => packages.BuildCommand(kind, manager.Executable,
                        ["outdated", "--limit-output", "--no-progress"], TimeSpan.FromSeconds(45)),
                    _ => ScoopJson(manager, "status --local", "Name,'Installed Version','Latest Version',Info")
                };
                var result = await runner.RunAsync(command, token).ConfigureAwait(false);
                if (kind == ManagerKind.Winget && result.ExitCode == unchecked((int)0x8A150014)) return new(kind, installed);
                if (result.ExitCode != 0 && !(kind == ManagerKind.Chocolatey && result.ExitCode == 2))
                    return new(kind, installed, UpdateError: Failure(result));
                var updates = kind == ManagerKind.Scoop ? InstallationOutput.ParseScoop(result.Output, updates: true)
                    : InstallationOutput.ParseUpdates(kind, result.Output);
                var updatesById = updates.ToLookup(x => x.Id, StringComparer.OrdinalIgnoreCase);
                var reconciled = installed.Select(app =>
                {
                    // Scoop status has no scope column. Reconcile by name AND installed version;
                    // list supplies global scope and hold state for the actual command.
                    var update = updatesById[app.Id].FirstOrDefault(x => kind != ManagerKind.Scoop || x.Version == app.Version);
                    if (update is null) return app;
                    // A pre-release build is never offered the stable release of the same or an older number: that is a downgrade.
                    if (update.AvailableVersion is { Length: > 0 } stable && PreReleaseGuard.WouldDowngrade(app.Version, stable))
                        return app with { Note = $"{app.Version} is a pre-release build, so TidyWindow does not offer the older release {stable}." };
                    // An app with an updater of its own (Edge) is updated through it, so a version WinGet once rejected is not hidden.
                    if (update.AvailableVersion is { Length: > 0 } latest && !(NativeUpdate.Handles(app.Id) && updateRecovery?.Native is not null) && skipped.IsSkipped(app, latest))
                        return app with { Note = $"{manager.Definition.Name} can’t apply the {latest} update. Update it from the app itself." };
                    return app with { AvailableVersion = update.AvailableVersion, Held = app.Held || update.Held };
                }).ToArray();
                // WinGet lists no update for a Store app that updates itself, and its catalog lags a vendor's release. The Store's own catalog does not.
                if (kind == ManagerKind.Winget && store is not null)
                {
                    var newer = await store.NewerAsync(reconciled, token).ConfigureAwait(false);
                    if (newer.Count > 0) reconciled = reconciled.Select(app => newer.TryGetValue(app.Key, out var info) ? app with { StoreVersion = info.Version, StoreProductId = info.ProductId } : app).ToArray();
                }
                return new(kind, reconciled);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { return new(kind, installed, UpdateError: ex.Message); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(kind, [], ex.Message); }
    }

    /// <summary>Waits between re-reads. Installers and uninstallers often finish registering their change after the process exits.</summary>
    public IReadOnlyList<TimeSpan> VerifyDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4)];

    /// <summary>
    /// Extra waits for a WinGet uninstall that reported success while the app is still listed. Many uninstallers (NSIS ones especially) copy themselves to a
    /// temporary folder, end the process WinGet is waiting for, and keep deleting files for a while.
    /// </summary>
    public IReadOnlyList<TimeSpan> LateVerifyDelays { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)];

    /// <summary>Reads the inventory, re-reading for a bounded time until <paramref name="settled"/> holds. Returns the last read.</summary>
    internal async Task<ManagedInventory> ReadSettledAsync(ManagerStatus manager, Func<ManagedInventory, bool> settled, CancellationToken token, IReadOnlyList<TimeSpan>? delays = null)
    {
        var inventory = await ReadAsync(manager, checkUpdates: false, token).ConfigureAwait(false);
        foreach (var delay in delays ?? VerifyDelays)
        {
            if (inventory.Error is not null || settled(inventory)) break;
            await Task.Delay(delay, token).ConfigureAwait(false);
            packages.ClearSearchCache();
            inventory = await ReadAsync(manager, checkUpdates: false, token).ConfigureAwait(false);
        }
        return inventory;
    }

    private CommandSpec ScoopJson(ManagerStatus manager, string command, string fields)
    {
        // Select objects before formatting to retain long names, custom manifests, scope and holds.
        var script = "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; try { $items = @(& '" +
            manager.Executable!.Replace("'", "''") + "' " + command + " | Select-Object " + fields +
            "); $code=$LASTEXITCODE; Write-Output ('TIDYWINDOW_JSON:' + (ConvertTo-Json -InputObject $items -Compress -Depth 4)); if ($code) { exit $code } } catch { [Console]::Error.WriteLine($_); exit 1 }";
        return new(locator.PowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], TimeSpan.FromSeconds(30));
    }

    /// <param name="withoutSource">For a WinGet uninstall, leaves out <c>--source</c> so WinGet works from what is installed on this PC, not from its catalog.</param>
    /// <param name="version">For a WinGet uninstall, adds <c>--version</c>: which of several installed versions goes.</param>
    /// <param name="allVersions">For a WinGet uninstall, adds <c>--all-versions</c>: every installed copy goes.</param>
    /// <param name="productCode">For a WinGet uninstall, names one installed copy by the key of its list entry. WinGet then needs no package id, which is the only way to pick between copies that have the same version.</param>
    /// <param name="useStore">For a WinGet update, installs the Store's copy by its product id from the <c>msstore</c> source, even when WinGet's own catalog lists the app too.</param>
    public CommandSpec ActionCommand(ManagerStatus manager, ManagedPackage app, PackageAction action, bool interactive = false, bool withoutSource = false, string? version = null, bool allVersions = false, string? productCode = null, bool useStore = false)
    {
        if (manager.Health != ManagerHealth.Ready || manager.Executable is null || manager.Definition.Kind != app.Manager)
            throw new InvalidOperationException("The package manager is unavailable. Check Overview.");
        if (!Enum.IsDefined(action) || !PackageOutputParser.IsSafeInstalledId(app.Id) || app.Id.Equals("all", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The installed package identifier is incomplete or invalid.");
        if (action == PackageAction.Update && app.Held) throw new InvalidOperationException("This package is pinned or held in its package manager.");
        if (action == PackageAction.Update && !app.Updatable && !app.CanUpdateFromStore) throw new InvalidOperationException("WinGet did not install this app, so it can’t update it. Use the app itself.");
        var uninstall = action == PackageAction.Uninstall;
        // A Store app is updated by the Store's own product id, which WinGet only knows in its msstore source; --include-unknown lets it update an app whose installed version it cannot read.
        var storeId = !uninstall && app.Manager == ManagerKind.Winget && ManagedPackage.IsStoreProductId(app.StoreProductId) && (useStore || app.CanUpdateFromStore) ? app.StoreProductId : null;
        var fromStore = storeId is not null || !uninstall && app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase);
        // WinGet's own packages keep their source; a registry program or Store app has none to name, and Store packages are uninstalled from msstore.
        string[] winget = withoutSource || app.Origin != AppOrigin.Package ? []
            : app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) ? ["--source", "msstore"] : ["--source", "winget"];
        string[] args = app.Manager switch
        {
            ManagerKind.Winget when uninstall && productCode is not null && Regex.IsMatch(productCode, @"^[\w{}.() \-]{1,128}$") =>
                ["uninstall", "--product-code", productCode, "--accept-source-agreements", .. (interactive ? new[] { "--interactive" } : ["--disable-interactivity"])],
            ManagerKind.Winget => uninstall
                ? ["uninstall", "--id", app.Id, "--exact", .. winget,
                    .. (!allVersions && ManagedPackage.UsableVersion(version) is { } pinned ? new[] { "--version", pinned } : []),
                    .. (allVersions ? new[] { "--all-versions" } : []),
                    "--accept-source-agreements", .. (interactive ? new[] { "--interactive" } : ["--disable-interactivity"])]
                : ["upgrade", "--id", storeId ?? app.Id, "--exact", "--source", fromStore ? "msstore" : "winget", .. (fromStore ? new[] { "--include-unknown" } : []),
                    "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"],
            ManagerKind.Chocolatey => [uninstall ? "uninstall" : "upgrade", app.Id, "--yes", "--no-progress"],
            _ => app.Global ? [uninstall ? "uninstall" : "update", app.Id, "--global"] : [uninstall ? "uninstall" : "update", app.Id]
        };
        // WinGet only: Chocolatey's --not-silent wipes the package's own installer arguments (see PackageService.InstallCommand).
        if (interactive && !uninstall && app.Manager == ManagerKind.Winget) args = [.. args, "--interactive"];
        return packages.BuildCommand(app.Manager, manager.Executable, args, PackageService.OperationTimeout) with
        { Elevate = app.Manager == ManagerKind.Chocolatey || app.Manager == ManagerKind.Scoop && app.Global, MayShowInstaller = true };
    }

    /// <summary>
    /// The command ready to run. One that asks for administrator rights is refused unless its program lives where only administrators can change it (see <see cref="ElevatedProgram"/>);
    /// for Scoop that includes the script the PowerShell host would run, which Scoop keeps in the person's profile, so Scoop's all-users operations are refused here.
    /// </summary>
    private CommandSpec Launchable(CommandSpec command, ManagerStatus manager)
    {
        try { return ElevatedProgram.Checked(command, locator, manager.Definition.Kind == ManagerKind.Scoop ? manager.Executable : null); }
        catch (InvalidOperationException ex) when (manager.Definition.Kind == ManagerKind.Scoop)
        { throw new InvalidOperationException(ex.Message + " Use an administrator PowerShell window for Scoop apps installed for all users.", ex); }
    }

    public async Task<PackageActionResult> RunAsync(ManagerStatus manager, ManagedPackage app, PackageAction action, CancellationToken token = default, IProgress<CommandOutput>? progress = null, bool interactive = false)
    {
        // Validate before taking the gate, and again against the fresh inventory below.
        ActionCommand(manager, app, action);
        if (!await packages.OperationGate.WaitAsync(0, token).ConfigureAwait(false)) throw new InvalidOperationException("Another package operation is already running.");
        try
        {
            var before = await ReadAsync(manager, checkUpdates: false, token).ConfigureAwait(false);
            if (before.Error is not null) return new(ActionOutcome.Failed, "Couldn’t verify the installed app", before.Error);
            var current = before.Packages.SingleOrDefault(x => x.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase));
            if (current is null) return new(ActionOutcome.Unverified, "This app is no longer listed", "Refresh the list before trying again. No command was started.");
            if (action == PackageAction.Update && app.AvailableVersion is { Length: > 0 } target && current.Version == target)
                return new(ActionOutcome.Completed, $"{app.Name} is already up to date", "The queued target version is already installed. No update was started.");
            // Several installed copies of one package: the person chose which go (see the Installed page), and that decides how WinGet is told.
            string? version = null, productCode = null; var allCopies = false; InstalledCopy? onlyCopy = null;
            if (action == PackageAction.Uninstall && app.Manager == ManagerKind.Winget && current.HasCopies)
            {
                if (app.AllCopies) allCopies = true;
                else if (app.OnlyCopy is { } only)
                {
                    onlyCopy = only;
                    if (current.Copies!.Count(c => PackageOutputParser.SameVersion(c.Version, only.Version)) == 1 && ManagedPackage.UsableVersion(only.Version) is { } unique) version = unique;
                    else if (recovery?.CopyProductCode(only) is { } code) productCode = code;
                    else return new(ActionOutcome.Failed, $"Couldn’t tell which copy of {app.Name} to remove",
                        $"{only.Name} can’t be told apart from the other copy by version, and Windows’ list of programs has no single entry for it. Nothing was uninstalled. Remove it from Windows’ Installed apps.");
                }
            }
            // What the queued row knew about a newer Store version (the fresh read above does not look for updates) decides whether the Store's own copy is installed.
            var subject = action == PackageAction.Update ? current with { AvailableVersion = app.AvailableVersion, StoreVersion = app.StoreVersion, StoreProductId = app.StoreProductId } : current;
            var started = DateTimeOffset.UtcNow;
            var trailLines = new List<string>();
            // Tier 1: an app with an updater of its own (Visual Studio, Microsoft 365, Edge, Chrome) is updated by it, when it is installed where it can be trusted.
            CommandResult? nativeResult = null; NativeUpdatePlan? plan = null;
            if (action == PackageAction.Update && updateRecovery?.Native is { } nativeUpdate)
            {
                var (found, note) = await nativeUpdate.PlanAsync(current, interactive, token).ConfigureAwait(false);
                if (note is not null) trailLines.Add(note);
                if (found is not null)
                {
                    try
                    {
                        var spec = ElevatedProgram.Checked(new CommandSpec(found.FileName, found.Arguments, PackageService.OperationTimeout, found.Elevate) { Progress = progress, MayShowInstaller = true }, locator);
                        try { progress?.Report(new($"Updating {app.Name} with {found.Engine}…", CommandOutputKind.Notice)); } catch { /* A display failure must not stop the update. */ }
                        nativeResult = await runner.RunAsync(spec, token).ConfigureAwait(false);
                        plan = found;
                        trailLines.Add($"Ran {found.Engine} ({found.FileName}); it returned {nativeResult.ExitCode}.");
                        if (nativeResult.ExitCode is not (0 or 1641 or 3010) && !nativeResult.Error.Contains("declined", StringComparison.OrdinalIgnoreCase))
                            nativeResult = nativeResult with { Output = (nativeResult.Output + $"\nInstaller failed with exit code: {nativeResult.ExitCode}").Trim() };
                    }
                    catch (InvalidOperationException ex) { trailLines.Add($"Did not run {found.Engine}: {ex.Message} TidyWindow used WinGet instead."); }
                }
            }
            // Tier 2: WinGet. With recovery, the ladder owns asking for administrator rights, so the first try is a plain run.
            var ladder = action == PackageAction.Uninstall ? recovery : null;
            var updateLadder = action == PackageAction.Update && plan is null ? updateRecovery : null;
            CommandResult result;
            if (nativeResult is not null) result = nativeResult;
            else
            {
                var command = Launchable(ActionCommand(manager, subject, action, interactive, false, version, allCopies, productCode) with { Progress = progress }, manager);
                result = app.Manager == ManagerKind.Winget && ladder is null && updateLadder is null ? await InstallFailure.RunAsync(runner, command, app.Name, token, locator).ConfigureAwait(false) : await runner.RunAsync(command, token).ConfigureAwait(false);
                // WinGet can exit 0 while Windows' package system refused the update; its own log has the real error.
                if (updateLadder is not null && app.Manager == ManagerKind.Winget && result.ExitCode == 0) result = updateLadder.Diagnose(subject, result, started);
            }
            IReadOnlyList<string> trail = trailLines;
            var entryRemoved = false;
            Task<CommandResult> RerunWith(bool elevated, bool interactiveRun, bool withoutSource, bool useStore)
            {
                var again = Launchable(ActionCommand(manager, subject, action, interactiveRun, withoutSource, version, allCopies, productCode, useStore) with { Progress = progress }, manager);
                if (elevated && !again.Elevate)
                {
                    // Nothing starts when the program must not be given administrator rights, the same way nothing starts when the prompt is declined; the ladder reads the reason from the error text.
                    var (file, problem) = locator.Elevated(again.FileName);
                    if (problem is not null) return Task.FromResult(new CommandResult(-1, "", problem));
                    again = again with { FileName = file, Elevate = true };
                }
                return runner.RunAsync(again, token);
            }
            Task<CommandResult> Rerun(UninstallRecovery.Variant variant) => RerunWith(variant.Elevated, variant.Interactive, variant.WithoutSource, false);
            if (ladder is not null && result.ExitCode is not (0 or 1641 or 3010))
            {
                var recovered = await ladder.RecoverAsync(current, result, Rerun, progress, token).ConfigureAwait(false);
                result = recovered.Result; trail = recovered.Trail; entryRemoved = recovered.EntryRemoved;
            }
            if (updateLadder is not null && result.ExitCode is not (0 or 1641 or 3010))
            {
                var recovered = await updateLadder.RecoverAsync(subject, result, variant => RerunWith(variant.Elevated, variant.Interactive || interactive, false, variant.Store), RefreshSourceAsync, progress, token).ConfigureAwait(false);
                result = recovered.Result; trail = [.. trailLines, .. recovered.Trail];
            }

            // Refreshing WinGet's catalog is how a vendor's republished installer reaches WinGet; nothing else about the check changes.
            Task<CommandResult> RefreshSourceAsync() => runner.RunAsync(packages.BuildCommand(manager.Definition.Kind, manager.Executable!,
                ["source", "update", "--name", "winget", "--disable-interactivity"], TimeSpan.FromMinutes(3)) with { Progress = progress }, token);
            var reason = InstallFailure.Explain(result, action == PackageAction.Uninstall);
            var detail = $"{current.ManagerName} · {current.Id}\n" + (trail.Count > 0 ? "What TidyWindow tried:\n" + string.Join("\n", trail.Select(x => "• " + x)) + "\n" : "")
                + $"Exit code: {result.ExitCode}\n" + (reason is null ? "" : reason + "\n") + PackageOutputParser.Clean(result.Output + "\n" + result.Error).Trim();
            if (result.ExitCode is not (0 or 1641 or 3010))
            {
                if (action == PackageAction.Update && InstallFailure.UpdateCannotBeApplied(result.ExitCode) && app.AvailableVersion is { Length: > 0 } rejected)
                {
                    skipped.Skip(current, rejected);
                    detail += $"\nTidyWindow won’t offer version {rejected} again. A newer version will be offered when one is released.";
                }
                return new(ActionOutcome.Failed, $"Couldn’t {(action == PackageAction.Update ? "update" : "uninstall")} {app.Name}", detail);
            }
            packages.ClearSearchCache();
            if (result.ExitCode is 1641 or 3010) return new(ActionOutcome.RestartRequired, $"{app.Name}: restart required", detail + "\nRestart Windows to finish applying the change.");
            ManagedPackage? Find(ManagedInventory x) => x.Packages.FirstOrDefault(p => p.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase));
            // After one copy of several is removed, the others stay listed under the same id: only the copy that was chosen must be gone.
            bool Gone(ManagedPackage? p) => p is null || onlyCopy is not null
                && !(p.Copies ?? [new InstalledCopy(p.Name, p.Version)]).Any(c => c.Name == onlyCopy.Name && PackageOutputParser.SameVersion(c.Version, onlyCopy.Version));
            if (allCopies) detail += $"\nAll {current.Copies!.Count} installed copies of {app.Name} were removed.";
            else if (onlyCopy is not null) detail += $"\nOnly “{onlyCopy.Name}” was removed; the other {(current.Copies!.Count == 2 ? "copy was" : "copies were")} kept.";
            Func<ManagedInventory, bool> settled = x => action == PackageAction.Uninstall ? Gone(Find(x)) : Find(x) is { } now && now.Version != current.Version;
            var after = await ReadSettledAsync(manager, settled, token).ConfigureAwait(false);
            if ((action == PackageAction.Uninstall && app.Manager == ManagerKind.Winget || plan?.Background == true) && after.Error is null && !settled(after) && LateVerifyDelays.Count > 0)
            {
                try { progress?.Report(new(plan?.Background == true ? $"Waiting for {plan.Engine} to finish…" : "Waiting for the uninstaller to finish removing files…", CommandOutputKind.Notice)); }
                catch { /* A display failure must not stop verification. */ }
                after = await ReadSettledAsync(manager, settled, token, LateVerifyDelays).ConfigureAwait(false);
            }
            var remaining = Find(after);
            if (after.Error is not null) return new(ActionOutcome.Unverified, "The manager finished; verification failed", detail + "\n" + after.Error);
            var verified = action == PackageAction.Uninstall ? Gone(remaining) : remaining is not null && remaining.Version != current.Version;
            // Scoop prints "ERROR … still running" and exits 0. A manager that says success while the app is still installed has failed in everything but its exit code.
            if (!verified && ladder is not null && app.Manager != ManagerKind.Winget && remaining is not null)
            {
                var silent = await ladder.RecoverAsync(current, result with { ExitCode = 1 }, Rerun, progress, token).ConfigureAwait(false);
                if (silent.Trail.Count > 0) detail += "\nThe manager reported success, but the app is still installed.\nWhat TidyWindow tried:\n" + string.Join("\n", silent.Trail.Select(x => "• " + x));
                if (silent.Result.ExitCode is 0 or 1641 or 3010 && silent.Trail.Count > 0)
                {
                    packages.ClearSearchCache();
                    after = await ReadSettledAsync(manager, settled, token).ConfigureAwait(false);
                    remaining = Find(after);
                    if (after.Error is not null) return new(ActionOutcome.Unverified, "The manager finished; verification failed", detail + "\n" + after.Error);
                    verified = remaining is null;
                }
            }
            if (verified && entryRemoved) detail += "\nThe program itself was already gone from this PC. Only its leftover entry in Windows’ list was removed.";
            // An updater that hands the work to a background service returns before the new version is installed; saying so is honest, saying it failed is not.
            if (!verified && plan?.Background == true)
                return new(ActionOutcome.Unverified, $"{app.Name}: {plan.Engine} is still working", detail + $"\n{plan.Engine} updates in the background and may need a few minutes, or for {app.Name} to be closed and opened again. Refresh later to see the new version.");
            return verified ? new(ActionOutcome.Completed, $"{(onlyCopy?.Name ?? app.Name)} {(action == PackageAction.Update ? "updated" : "uninstalled")}", detail)
                : new(ActionOutcome.Unverified, action == PackageAction.Update ? $"{app.Name}: no version change detected" : $"{app.Name} is still listed", detail + "\nFollow any installer window, then refresh. The manager’s exit code alone does not confirm the change.");
        }
        finally { packages.OperationGate.Release(); }
    }

    private static string Failure(CommandResult result) => $"Exit {result.ExitCode}: " + PackageOutputParser.Clean(string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error).Trim();
}

public static partial class InstallationOutput
{
    // Store packages that other apps depend on or that make up Windows itself. Windows' own Installed apps list hides them, and removing one breaks what depends on it.
    [GeneratedRegex(@"^MSIX\\(?:[^_\\]*\.)?(?:NET\.Native|VCLibs|UI\.Xaml|WinAppRuntime|WindowsAppRuntime|DirectX|Services\.Store\.Engagement|Winget\.Source|WidgetsPlatformRuntime|StartExperiencesApp|StorePurchaseApp|Xbox\.TCUI|XboxIdentityProvider|ApplicationCompatibilityEnhancements|Client\.(?:WebExperience|CBS|Core|FileExp|AIX)|Speech\.[\w-]+|OfficePushNotificationUtility|Office\.ActionsServer)[\w.\-]*_", RegexOptions.IgnoreCase)]
    private static partial Regex PlatformStorePackage();

    /// <summary>A Store package that is part of Windows or a library for other apps, not something a person installed to use. The package managers themselves count too:
    /// they are updated and repaired on Overview, and removing or upgrading one from inside itself would cut off the branch the queue is sitting on.</summary>
    public static bool IsPlatformComponent(ManagedPackage package) =>
        package.Origin == AppOrigin.StoreApp && PlatformStorePackage().IsMatch(package.Id) || IsPackageManager(package);

    /// <summary>WinGet's own App Installer package, or Chocolatey's own package, as the manager lists it among the apps it installed.</summary>
    public static bool IsPackageManager(ManagedPackage package) => package.Manager switch
    {
        ManagerKind.Winget => package.Id.Equals("Microsoft.AppInstaller", StringComparison.OrdinalIgnoreCase)
            || package.Id.StartsWith(@"MSIX\Microsoft.DesktopAppInstaller_", StringComparison.OrdinalIgnoreCase),
        ManagerKind.Chocolatey => package.Id.Equals("chocolatey", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public static IReadOnlyList<ManagedPackage> ParseScoop(string output, bool updates)
    {
        var line = PackageOutputParser.Clean(output).Split('\n').LastOrDefault(x => x.StartsWith("TIDYWINDOW_JSON:", StringComparison.Ordinal))
            ?? throw new FormatException("Scoop returned an unreadable inventory. Refresh or check Scoop on Overview.");
        using var document = JsonDocument.Parse(line["TIDYWINDOW_JSON:".Length..]);
        var result = new List<ManagedPackage>();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            string Field(string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            var name = Field("Name");
            if (!PackageOutputParser.IsSafeId(name)) continue;
            var info = Field("Info");
            var version = Field(updates ? "Installed Version" : "Version");
            var latest = updates ? Field("Latest Version") : "";
            result.Add(new(ManagerKind.Scoop, name, name, version, latest.Length == 0 ? null : latest,
                info.Contains("Global install", StringComparison.OrdinalIgnoreCase), info.Contains("Held package", StringComparison.OrdinalIgnoreCase), info));
        }
        return result;
    }

    public static IReadOnlyList<ManagedPackage> ParseUpdates(ManagerKind manager, string output)
    {
        var lines = PackageOutputParser.Clean(output).Split('\n').Select(x => x.TrimEnd('\r')).ToArray();
        var result = new List<ManagedPackage>();
        if (manager == ManagerKind.Chocolatey)
        {
            foreach (var line in lines)
            {
                var fields = line.Trim().Split('|');
                if (fields.Length == 4 && PackageOutputParser.IsSafeId(fields[0]) && bool.TryParse(fields[3], out var pinned) && fields[2].Length > 0)
                    result.Add(new(manager, fields[0], fields[0], fields[1], fields[2], Held: pinned));
            }
            if (result.Count == 0 && lines.Any(x => x.Contains('|'))) throw new FormatException("Chocolatey’s update list could not be read.");
            return result;
        }
        for (var i = 1; i < lines.Length; i++)
        {
            if (!Regex.IsMatch(lines[i], @"^\s*-{2,}[\s-]*$")) continue;
            var columns = PackageOutputParser.HeaderColumns(lines[i - 1]);
            if (columns.Length < 4) throw new FormatException("WinGet’s update list could not be read.");
            foreach (var row in lines.Skip(i + 1))
            {
                var fields = columns.Select((start, index) => PackageOutputParser.SliceCells(row, start, index + 1 < columns.Length ? columns[index + 1] : int.MaxValue).Trim()).ToArray();
                if (PackageOutputParser.IsSafeId(fields[1]) && fields[0].Length > 0 && fields[3].Length > 0 && !fields[3].Contains('…'))
                    result.Add(new(manager, fields[1], fields[0], fields[2], fields[3]));
            }
            return result.DistinctBy(x => x.Key).ToArray();
        }
        // With nothing to update, WinGet prints a sentence instead of a table (and may still exit 0).
        if (string.IsNullOrWhiteSpace(output) || Regex.IsMatch(string.Join("\n", lines), @"No installed package found|No applicable upgrade|No available upgrade|No newer package versions", RegexOptions.IgnoreCase)) return result;
        throw new FormatException("WinGet’s update list could not be read. No update status was assumed.");
    }
}
