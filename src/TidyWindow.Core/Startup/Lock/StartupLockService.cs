using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TidyWindow.Next.Core;

/// <summary>
/// The app's side of "Keep off": a person's own rules are written here (no permission prompt, nothing elevated); a Windows-wide rule goes to the administrator
/// helper, which rebuilds it from the item's id and keeps it where only administrators can change it. The person's watcher task exists exactly while at least one rule does.
/// </summary>
public sealed class StartupLockService(IStartupSystem system, IStartupWriter writer, IStartupLockStore userStore, IStartupLockStore machineStore, IStartupLockChanger machine, Func<Task> unlock,
    IStartupTaskScheduler scheduler, IStartupGuardSignal signal, string guardExe, Func<string, string?>? protectedPathProblem = null, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<string, string?> protectedProblem = protectedPathProblem ?? (path => OperatingSystem.IsWindows() ? ElevatedProgram.ProtectedPathProblem(path) : "Not Windows.");
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    public const string UnsupportedNote = "TidyWindow cannot keep this Windows-wide item off while you are away from this copy. That needs TidyWindow installed for all users (in Program Files), where an unattended task can run safely.";

    public string GuardPath => guardExe;

    public IReadOnlyList<StartupLockRule> Rules() => [.. userStore.Rules(), .. machineStore.Rules()];

    public StartupLockRule? RuleFor(string id) => Rules().FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

    public bool IsLocked(string id) => RuleFor(id) is not null;

    /// <summary>Every rule with where it stands, read once. The page uses this to mark its rows.</summary>
    public IReadOnlyList<(StartupLockRule Rule, StartupLockStatus Status)> Snapshot()
    {
        var mine = userStore.Statuses();
        var wide = machineStore.Statuses();
        return
        [
            .. userStore.Rules().Select(x => (x, mine.GetValueOrDefault(x.Id) ?? new StartupLockStatus(x.Id))),
            .. machineStore.Rules().Select(x => (x, wide.GetValueOrDefault(x.Id) ?? new StartupLockStatus(x.Id)))
        ];
    }

    /// <summary>The file the person's watcher writes what it did to, so the open page can be told the moment it changes. Null where the rules are not kept in a file.</summary>
    public string? StatusFile => (userStore as FileStartupLockStore)?.StatusFile;

    /// <summary>What the watcher has done about an item's rule (how often it blocked it, whether it is paused), or null when it has no rule.</summary>
    public StartupLockStatus? StatusOf(string id)
    {
        if (RuleFor(id) is not { } rule) return null;
        var store = rule.Scope == StartupScope.Machine && !rule.UserShadowMachine ? machineStore : userStore;
        return store.Statuses().GetValueOrDefault(id) ?? new StartupLockStatus(id);
    }

    /// <summary>Whether a Windows-wide item can be kept off unattended by this install, and if not, why.</summary>
    public string? MachineProblem() => protectedProblem(guardExe);

    /// <summary>Keeps an item that is switched off from being switched back on.</summary>
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    public async Task<StartupOutcome> KeepOffAsync(StartupEntry entry)
    {
        if (!entry.CanChange) return new(false, entry.Reason, entry);
        if (!entry.CanToggle) return new(false, "Windows has no on/off switch for this item, so it cannot be kept off. It can only be removed.", entry);
        if (entry.Enabled) return new(false, "Turn it off first, then keep it off.", entry);
        if (!system.FileExists(guardExe)) return new(false, "The part of TidyWindow that watches for this is missing from its install folder. Reinstall TidyWindow to use Keep off.", entry);

        if (entry.Scope == StartupScope.User)
        {
            userStore.Save(Rule(entry, keepRemoved: false, shadow: false));
            return Reconciled(entry, userStore);
        }

        if (MachineProblem() is { } problem)
        {
            // Without an unattended administrator task the only thing a person's own watcher can do for a Windows-wide item is to keep it off for them,
            // which is what Task Manager does too. That needs an item that is theirs to switch: a Run value or a Startup folder shortcut they do not also own.
            if (entry.Kind is StartupKind.RunKey or StartupKind.StartupFolder && !UserHasOwn(entry))
            {
                userStore.Save(Rule(entry, keepRemoved: false, shadow: true));
                return Reconciled(entry, userStore);
            }
            return new(false, UnsupportedNote, entry, null, new(entry.Id, StartupLockState.UnsupportedInstall, Note: UnsupportedNote + " " + problem));
        }

        var outcome = await SendAsync(new(entry.Id, StartupLockAction.Set)).ConfigureAwait(false);
        if (outcome.Ok) EnsureGuard();
        return outcome with { Entry = entry };
    }

    /// <summary>Keeps an item that was taken out of startup from coming back: a copy that turns up again is taken out again.</summary>
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    public async Task<StartupOutcome> KeepRemovedAsync(StartupChange change)
    {
        if (!change.Removed || change.Vault is not { } vault || vault.Kind is not (StartupKind.RunKey or StartupKind.StartupFolder) || StartupScan.IdFor(vault) != change.Id)
            return new(false, "Only an item taken out of the Run keys or a Startup folder can be kept removed.");
        if (!system.FileExists(guardExe)) return new(false, "The part of TidyWindow that watches for this is missing from its install folder. Reinstall TidyWindow to use Keep off.");

        if (vault.Scope == StartupScope.User)
        {
            userStore.Save(new(change.Id, change.Name, vault.Kind, vault.Scope, vault.Source, vault.Key, "", true, false, now()));
            // Explorer's own record keeps saying "off" for this name, so a copy that is written back without it is skipped by Windows at once.
            if (ApprovedSubKey(vault) is { } subKey) TryWrite(() => writer.SetApproved(StartupScope.User, subKey, vault.Key, false));
            return Reconciled(null, userStore);
        }
        if (MachineProblem() is { } problem) return new(false, UnsupportedNote, null, null, new(change.Id, StartupLockState.UnsupportedInstall, Note: UnsupportedNote + " " + problem));
        var outcome = await SendAsync(new(change.Id, StartupLockAction.Set, KeepRemoved: true)).ConfigureAwait(false);
        if (outcome.Ok) EnsureGuard();
        return outcome;
    }

    /// <summary>Stops keeping an item off. Nothing happens, and no prompt appears, when it has no rule. Called before anything turns an item back on, so the watcher never fights the person.</summary>
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    public async Task<StartupOutcome> ClearAsync(string id)
    {
        if (RuleFor(id) is not { } rule) return new(true);
        if (rule.Scope == StartupScope.Machine && !rule.UserShadowMachine)
        {
            var outcome = await SendAsync(new(id, StartupLockAction.Remove)).ConfigureAwait(false);
            if (!outcome.Ok) return outcome;
        }
        else userStore.Remove(id);
        EnsureGuard();
        return new(true);
    }

    /// <summary>Starts watching again after the circuit breaker paused a rule: it forgets how often the item came back.</summary>
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    public async Task<StartupOutcome> ResumeAsync(string id)
    {
        if (RuleFor(id) is not { } rule) return new(false, "That item is not being kept off.");
        if (rule.Scope == StartupScope.Machine && !rule.UserShadowMachine) return await SendAsync(new(id, StartupLockAction.Resume)).ConfigureAwait(false);
        var statuses = userStore.Statuses().Values.Where(x => !string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
        var fresh = StartupLockEngine.Resume(userStore.Statuses().GetValueOrDefault(id), id);
        statuses.Add(fresh);
        userStore.SaveStatuses(statuses);
        signal.Reload();
        return new(true, null, null, null, fresh);
    }

    /// <summary>Makes the watcher match the rules: registered and running while there is at least one, gone (and its process asked to leave) when there is none.</summary>
    public void EnsureGuard()
    {
        var any = userStore.Rules().Count > 0 || machineStore.Rules().Count > 0;
        if (!any)
        {
            signal.Stop();
            scheduler.RemoveUserGuard();
            return;
        }
        scheduler.EnsureUserGuard(guardExe, system.CurrentUserId);
        // A watcher that is already running only needs to know the rules changed; one that is not is started.
        signal.Reload();
        scheduler.RunUserGuard();
    }

    private StartupOutcome Reconciled(StartupEntry? entry, IStartupLockStore store)
    {
        try { EnsureGuard(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or COMException or Win32Exception or IOException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return new(false, "The watcher could not be set up: " + ex.Message, entry);
        }
        return new(true, null, entry, null, store.Statuses().GetValueOrDefault(entry?.Id ?? "") ?? (entry is null ? null : new(entry.Id)));
    }

    private StartupLockRule Rule(StartupEntry entry, bool keepRemoved, bool shadow) =>
        new(entry.Id, entry.Name, entry.Kind, entry.Scope, entry.Source, entry.Key, entry.ExePath, keepRemoved, shadow, now());

    // A person who has their own item of the same name owns the record under HKCU, so it is not theirs to use as a shadow of the machine-wide one.
    private bool UserHasOwn(StartupEntry entry) => entry.Kind == StartupKind.StartupFolder
        ? system.FolderItemFor(StartupScope.User, entry.Key) is not null
        : system.RunValues().Any(x => x.Scope == StartupScope.User && x.Where == entry.Source && string.Equals(x.Name, entry.Key, StringComparison.OrdinalIgnoreCase));

    private static string? ApprovedSubKey(StartupVault vault) => vault.Kind == StartupKind.StartupFolder ? "StartupFolder" : StartupLocations.ApprovedKey(vault.Source);

    private static void TryWrite(Action write)
    {
        try { write(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException) { }
    }

    private async Task<StartupOutcome> SendAsync(StartupLockRequest request)
    {
        try { return await Task.Run(() => machine.Change(request)).ConfigureAwait(false); }
        catch (UnauthorizedAccessException)
        {
            await unlock().ConfigureAwait(false);
            try { return await Task.Run(() => machine.Change(request)).ConfigureAwait(false); }
            catch (IOException)
            {
                // The helper leaves by itself after five idle minutes; ask again, once.
                await unlock().ConfigureAwait(false);
                return await Task.Run(() => machine.Change(request)).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// The administrator helper's side of "Keep off" for Windows-wide items. Whatever the request says, the item is read from the PC by its id, judged by
/// <see cref="StartupGuard"/>, and the rule is written only to <see cref="ProtectedStore"/>. No task that runs as SYSTEM is ever registered unless the guard program sits
/// where only administrators can change it.
/// </summary>
public sealed class LocalStartupLockChanger(IStartupSystem system, IStartupWriter writer, IStartupLockStore store, ProtectedStore? vault, IStartupTaskScheduler scheduler, string guardExe,
    Func<string, string?>? protectedPathProblem = null, Func<DateTimeOffset>? clock = null) : IStartupLockChanger
{
    private readonly Func<string, string?> protectedProblem = protectedPathProblem ?? (path => OperatingSystem.IsWindows() ? ElevatedProgram.ProtectedPathProblem(path) : "Not Windows.");
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    public StartupOutcome Change(StartupLockRequest request)
    {
        try
        {
            return request.Action switch
            {
                StartupLockAction.Set => Set(request),
                StartupLockAction.Remove => Remove(request),
                _ => Resume(request)
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.SecurityException or COMException or Win32Exception or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { return new(false, ex.Message); }
    }

    private StartupOutcome Set(StartupLockRequest request)
    {
        var entry = StartupScan.Find(system, request.Id);
        StartupLockRule rule;
        if (request.KeepRemoved)
        {
            // The helper trusts only its own copy of what was removed, never anything that came with the request.
            var copy = vault?.Load<StartupVault>(request.Id);
            if (copy is null) return new(false, "There is no protected copy of this item, so it cannot be kept removed.");
            if (StartupScan.IdFor(copy) != request.Id || copy.Scope != StartupScope.Machine || copy.Kind is not (StartupKind.RunKey or StartupKind.StartupFolder) || copy.Key.Length == 0)
                return new(false, "That copy does not belong to a Windows-wide item that can be kept removed.");
            if (entry is not null && !entry.CanChange) return new(false, entry.Reason, entry);
            rule = new(request.Id, entry?.Name ?? Path.GetFileNameWithoutExtension(copy.Key), copy.Kind, copy.Scope, copy.Source, copy.Key, entry?.ExePath ?? "", true, false, now());
        }
        else
        {
            if (entry is null) return new(false, "That item is no longer on this PC.");
            if (!entry.CanChange) return new(false, entry.Reason, entry);
            if (entry.Scope != StartupScope.Machine) return new(false, "That item belongs to one person, not the whole PC.", entry);
            if (!entry.CanToggle) return new(false, "Windows has no on/off switch for this item.", entry);
            if (entry.Enabled) return new(false, "Turn it off first, then keep it off.", entry);
            rule = new(entry.Id, entry.Name, entry.Kind, entry.Scope, entry.Source, entry.Key, entry.ExePath, false, false, now());
        }
        // A task that runs as SYSTEM starts a program from this folder. If ordinary accounts can change the folder, that would be a way to run their code as SYSTEM.
        if (protectedProblem(guardExe) is { } problem)
            return new(false, problem, entry, null, new(request.Id, StartupLockState.UnsupportedInstall, Note: problem));

        store.Save(rule);
        // A removed item's "off" record is kept (or written) so a copy that is written back without touching it is skipped by Windows at once.
        if (rule.KeepRemoved && (rule.Kind == StartupKind.StartupFolder ? "StartupFolder" : StartupLocations.ApprovedKey(rule.Source)) is { } subKey)
            writer.SetApproved(StartupScope.Machine, subKey, rule.Key, false);
        Reconcile();
        return new(true, null, entry, null, store.Statuses().GetValueOrDefault(request.Id) ?? new(request.Id));
    }

    private StartupOutcome Remove(StartupLockRequest request)
    {
        store.Remove(request.Id);
        Reconcile();
        return new(true);
    }

    private StartupOutcome Resume(StartupLockRequest request)
    {
        if (!store.Rules().Any(x => string.Equals(x.Id, request.Id, StringComparison.OrdinalIgnoreCase))) return new(false, "That item is not being kept off.");
        var kept = store.Statuses().Values.Where(x => !string.Equals(x.Id, request.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        var fresh = StartupLockEngine.Resume(store.Statuses().GetValueOrDefault(request.Id), request.Id);
        kept.Add(fresh);
        store.SaveStatuses(kept);
        // Look again straight away instead of waiting for the next trigger.
        if (protectedProblem(guardExe) is null) scheduler.RunMachineGuard();
        return new(true, null, null, null, fresh);
    }

    // The SYSTEM task exists exactly while there is a machine-wide rule, and only runs every 15 minutes while one of them is a scheduled task (the one thing nothing can watch).
    private void Reconcile()
    {
        var rules = store.Rules();
        if (rules.Count == 0 || protectedProblem(guardExe) is not null) { scheduler.RemoveMachineGuard(); return; }
        scheduler.EnsureMachineGuard(guardExe, periodic: rules.Any(x => x.Kind == StartupKind.ScheduledTask));
    }
}
