namespace TidyWindow.Next.Core;

/// <summary>Where one "Keep off" rule stands. <see cref="CoolingDown"/> and <see cref="Conflict"/> are the circuit breaker: the app keeps turning itself back on, so TidyWindow backs off instead of fighting it forever.</summary>
public enum StartupLockState
{
    /// <summary>Watching, and putting the item back the way it was whenever something changes it.</summary>
    Active,
    /// <summary>The item came back several times in a minute. Nothing is written until <see cref="StartupLockStatus.RetryAfterUtc"/>.</summary>
    CoolingDown,
    /// <summary>The item came back many times in half an hour. Nothing is written until the person presses Resume.</summary>
    Conflict,
    /// <summary>This install cannot protect the item without an unattended administrator task (it is portable, or installed for one person only).</summary>
    UnsupportedInstall
}

/// <summary>
/// One item the person asked to keep off. Only <see cref="Id"/> is ever acted on: every write looks the item up again from that id, judges it with
/// <see cref="StartupGuard"/>, and compares what it finds with the other fields, so an edited rule file cannot point a write at something else.
/// </summary>
/// <param name="KeepRemoved">The item was taken out of startup (not just switched off), so a copy of it that turns up again is taken out again.</param>
/// <param name="UserShadowMachine">A machine-wide item kept off for this person only, by the "off" record under HKCU, because the install cannot run an unattended machine task.</param>
public sealed record StartupLockRule(string Id, string Name, StartupKind Kind, StartupScope Scope, string Source, string Key, string ExePath, bool KeepRemoved, bool UserShadowMachine, DateTimeOffset LockedAt);

/// <summary>What the watcher has done for one rule, kept beside the rules so the Startup page can show it. <see cref="Recent"/> and <see cref="Backoff"/> are the circuit breaker's memory.</summary>
public sealed record StartupLockStatus(
    string Id, StartupLockState State = StartupLockState.Active, int BlockedCount = 0, DateTimeOffset? LastBlockedUtc = null, DateTimeOffset? RetryAfterUtc = null,
    bool RunningWhenPaused = false, string Note = "", IReadOnlyList<DateTimeOffset>? Recent = null, int Backoff = 0)
{
    public IReadOnlyList<DateTimeOffset> Reverts => Recent ?? [];
}

public enum StartupLockOutcome
{
    /// <summary>The item is already as the rule wants it. Nothing was written.</summary>
    Compliant,
    /// <summary>The item had come back and was put right.</summary>
    Blocked,
    /// <summary>The item is not there (a removed one stays removed; a switched-off one may only be mid-update, so the rule is kept).</summary>
    Absent,
    /// <summary>The rule is cooling down or paused, so nothing was written.</summary>
    Paused,
    /// <summary>The rule tripped the circuit breaker on this check.</summary>
    Conflict,
    /// <summary>The item must not be changed (it is protected), or it no longer matches its rule.</summary>
    Refused,
    /// <summary>The item came back but belongs to the machine and this process cannot write there; the administrator task has to do it.</summary>
    NeedsMachine,
    /// <summary>A write was tried and the item is still not as wanted, or the PC could not be read.</summary>
    WriteFailed
}

public sealed record StartupLockResult(StartupLockRule Rule, StartupLockStatus Status, StartupLockOutcome Outcome, string? Message = null);

public enum StartupLockMode
{
    /// <summary>The person's own watcher: writes this person's rules and the HKCU shadows, and only looks at machine rules.</summary>
    User,
    /// <summary>The short-lived SYSTEM sweep: writes machine rules only.</summary>
    Machine
}

/// <summary>Where the rules and what was done about them are kept. A person's own live in their profile; the machine-wide ones in <see cref="ProtectedStore"/>.</summary>
public interface IStartupLockStore
{
    IReadOnlyList<StartupLockRule> Rules();
    void Save(StartupLockRule rule);
    bool Remove(string id);
    IReadOnlyDictionary<string, StartupLockStatus> Statuses();
    /// <summary>Replaces what is kept with exactly these statuses.</summary>
    void SaveStatuses(IReadOnlyCollection<StartupLockStatus> statuses);
}

/// <summary>Registers, removes and starts the scheduled tasks that run the guard. Implemented on a real PC by Task Scheduler.</summary>
public interface IStartupTaskScheduler
{
    /// <summary>Creates or updates the person's watcher task: at their sign-in, hidden, without elevation. Returns once it is registered.</summary>
    void EnsureUserGuard(string guardExe, string userSid);
    void RemoveUserGuard();
    /// <summary>Creates or updates the SYSTEM sweep task. <paramref name="periodic"/> adds the 15-minute trigger, needed only while a scheduled task is kept off.</summary>
    void EnsureMachineGuard(string guardExe, bool periodic);
    void RemoveMachineGuard();
    bool MachineGuardInstalled();
    /// <summary>Starts the SYSTEM sweep now (the watcher does this the moment it sees a machine-wide item come back). False when it is not installed or could not start.</summary>
    bool RunMachineGuard();
    /// <summary>Starts the person's watcher task now.</summary>
    bool RunUserGuard();
}

/// <summary>Tells a running watcher that the rules changed, or that it should leave. Both are no-ops when it is not running.</summary>
public interface IStartupGuardSignal
{
    void Reload();
    void Stop();
}

/// <summary>What the app asks the administrator helper to do about a machine-wide rule. The helper rebuilds everything from <see cref="Id"/> itself.</summary>
public enum StartupLockAction { Set, Remove, Resume }
public sealed record StartupLockRequest(string Id, StartupLockAction Action, bool KeepRemoved = false);

public interface IStartupLockChanger
{
    StartupOutcome Change(StartupLockRequest request);
}
