using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>
/// Makes one change on this PC, after checking again that the item may be changed, and reads it back to be sure it took.
/// With a <paramref name="vault"/>, as in the administrator helper, the copy of a removed item is kept there and a put-back uses only that
/// copy: the app's own record could have been edited by any program running as the ordinary account, and it must never choose what the
/// helper writes with administrator rights.
/// <paramref name="isAdministrator"/> lets the app side say up front that an addition needs the helper, instead of waiting for Windows to refuse it.
/// </summary>
public sealed class LocalStartupChanger(IStartupSystem system, IStartupWriter writer, ProtectedStore? vault = null, Func<bool>? isAdministrator = null) : IStartupChanger
{
    /// <exception cref="UnauthorizedAccessException">The change needs administrator rights this process does not have.</exception>
    public StartupOutcome Change(StartupRequest request)
    {
        try
        {
            return request.Action switch
            {
                StartupAction.Remove => Remove(request),
                StartupAction.Restore => Restore(request),
                StartupAction.Add => Add(request),
                _ => Toggle(request)
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.SecurityException or COMException or Win32Exception or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or FormatException)
        { return new(false, ex.Message); }
    }

    /// <summary>
    /// Adds a startup item. Only a description of it arrives: the command, shortcut or task is built here from that description by the same planner the app
    /// previews with, so a caller can never hand this side finished XML, shortcut bytes or a task path of its choosing. Nothing that already exists is replaced.
    /// </summary>
    private StartupOutcome Add(StartupRequest request)
    {
        var plan = StartupAddBuilder.Plan(request.Add, system);
        if (!plan.Ok) return new(false, plan.Problem);
        if (plan.NeedsAdministrator && isAdministrator is not null && !isAdministrator()) throw new UnauthorizedAccessException("Administrator permission is needed to add this item.");
        if (StartupScan.Find(system, plan.Id) is not null) return new(false, $"\"{plan.Name}\" is already in startup. Choose another name, or remove the existing item first.") { ErrorKey = LocalizableText.Format("reply.already_in_startup", ("name", plan.Name)) };
        switch (plan.EntryKind)
        {
            case StartupKind.RunKey: writer.AddRun(plan.Scope, plan.Source, plan.Key, plan.Command, plan.Expandable); break;
            case StartupKind.StartupFolder when plan.Shortcut is { } shortcut: writer.AddFolderItem(plan.Scope, plan.Key, shortcut); break;
            case StartupKind.ScheduledTask: writer.AddTask(plan.Key, plan.TaskXml); break;
            default: return new(false, "That kind of item cannot be added.") { ErrorKey = LocalizableText.Get("reply.kind_cannot_be_added") };
        }
        var added = StartupScan.Find(system, plan.Id);
        return added is null ? new(false, "Windows did not accept the change.") { ErrorKey = LocalizableText.Get("reply.windows_did_not_accept") } : new(true, null, added);
    }

    private StartupOutcome Toggle(StartupRequest request)
    {
        var entry = StartupScan.Find(system, request.Id);
        if (entry is null) return new(false, "That item is no longer on this PC.") { ErrorKey = LocalizableText.Get("reply.item_no_longer_on_pc") };
        if (!entry.CanChange) return new(false, entry.Reason);
        if (!entry.CanToggle) return new(false, "Windows has no on/off switch for this item. It can only be removed.", entry) { ErrorKey = LocalizableText.Get("reply.no_switch") };
        try { Apply(entry, request); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.SecurityException or COMException or Win32Exception or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { return new(false, ex.Message, entry); }
        var after = StartupScan.Find(system, request.Id);
        return after is null || after.Enabled != request.Enable
            ? new(false, "Windows did not accept the change.", after ?? entry) { ErrorKey = LocalizableText.Get("reply.windows_did_not_accept") }
            : new(true, null, after);
    }

    // Taking an item out is the one change that deletes, so the copy needed to put it back is made first and handed back with the outcome.
    private StartupOutcome Remove(StartupRequest request)
    {
        var entry = StartupScan.Find(system, request.Id);
        if (entry is null) return new(false, "That item is no longer on this PC.") { ErrorKey = LocalizableText.Get("reply.item_no_longer_on_pc") };
        if (!entry.CanChange) return new(false, entry.Reason);
        if (!entry.CanRemove) return new(false, "That kind of item cannot be removed from startup.", entry) { ErrorKey = LocalizableText.Get("reply.kind_cannot_be_removed") };
        StartupVault copy;
        string problem;
        switch (entry.Kind)
        {
            case StartupKind.RunKey:
                var value = system.RunValues().FirstOrDefault(x => x.Scope == entry.Scope && x.Where == entry.Source && string.Equals(x.Name, entry.Key, StringComparison.Ordinal));
                if (value is null) return new(false, "That item is no longer on this PC.") { ErrorKey = LocalizableText.Get("reply.item_no_longer_on_pc") };
                copy = new(entry.Kind, entry.Scope, entry.Source, entry.Key, value.Command, value.Expandable);
                // The copy is kept before the value goes: without it there is no way back.
                if (!Keep(request.Id, copy, out problem)) return new(false, problem, entry);
                writer.RemoveRun(entry.Scope, entry.Source, entry.Key);
                break;
            case StartupKind.StartupFolder:
                var contents = writer.RemoveFolderItem(entry.Scope, entry.Key);
                copy = new(entry.Kind, entry.Scope, entry.Source, entry.Key, entry.Command, Data: Convert.ToBase64String(contents));
                // A copy that could never be put back is no copy at all, so the file goes straight back and the item stays.
                if (StartupGuard.FolderItemProblem(entry.Key, contents) is { } badFile) { writer.RestoreFolderItem(copy.Scope, copy.Key, contents); return new(false, badFile + " It was left alone.", entry); }
                if (!Keep(request.Id, copy, out problem)) { writer.RestoreFolderItem(copy.Scope, copy.Key, contents); return new(false, problem, entry); }
                break;
            case StartupKind.WindowsSetting:
                if (entry.Scope != StartupScope.User || StartupLocations.SettingFor(entry.Key) is null) return new(false, "That kind of item cannot be removed from startup.", entry) { ErrorKey = LocalizableText.Get("reply.kind_cannot_be_removed") };
                var (text, expandable) = writer.ClearSetting(entry.Key);
                copy = new(entry.Kind, entry.Scope, entry.Source, entry.Key, text, expandable);
                if (!Keep(request.Id, copy, out problem)) { writer.RestoreSetting(copy.Key, copy.Command, copy.Expandable); return new(false, problem, entry); }
                break;
            default:
                var xml = writer.RemoveTask(entry.Key);
                copy = new(entry.Kind, entry.Scope, entry.Source, entry.Key, entry.Command, Data: xml);
                if (StartupGuard.TaskDefinitionProblem(xml, entry.Scope) is { } badTask) { writer.RestoreTask(copy.Key, xml); return new(false, badTask + " It was left alone.", entry); }
                if (!Keep(request.Id, copy, out problem)) { writer.RestoreTask(copy.Key, copy.Data); return new(false, problem, entry); }
                break;
        }
        // The item is already gone and the copy is the only way back, so a failure to look again must never cost the caller that copy.
        StartupEntry? remaining;
        try { remaining = StartupScan.Find(system, request.Id); }
        catch (Exception ex) when (ex is IOException or COMException or Win32Exception or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidOperationException) { remaining = null; }
        return remaining is null
            ? new(true, null, null, copy)
            : new(false, "Windows did not accept the change.", entry, copy) { ErrorKey = LocalizableText.Get("reply.windows_did_not_accept") };
    }

    private bool Keep(string id, StartupVault copy, out string problem)
    {
        problem = "";
        if (vault is null) return true;
        try { vault.Save(id, copy); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = "The copy needed to put this item back could not be kept, so it was not removed. " + ex.Message;
            return false;
        }
    }

    // The helper may be asked to put back something it never removed, so it checks the copy is well formed and belongs to the item it was asked for.
    private StartupOutcome Restore(StartupRequest request)
    {
        StartupVault? copy;
        if (vault is not null)
        {
            // Only the helper's own copy is put back with administrator rights, never the one that arrived with the request.
            copy = vault.Load<StartupVault>(request.Id);
            if (copy is null) return new(false, "There is no protected copy of this item to put back. It may have been removed by an earlier version of TidyWindow; add it to startup again by hand.") { ErrorKey = LocalizableText.Get("reply.no_protected_copy") };
        }
        else copy = request.Vault;
        if (copy is null) return new(false, "There is nothing to put back.") { ErrorKey = LocalizableText.Get("reply.nothing_to_put_back") };
        if (StartupScan.IdFor(copy) != request.Id || copy.Key.Length == 0) return new(false, "That copy does not belong to this item.") { ErrorKey = LocalizableText.Get("reply.copy_not_for_item") };
        if (StartupScan.Find(system, request.Id) is { } already)
        {
            // Something with this name is back. The same item (reinstalled, or put back by hand) means the copy is no longer needed; a
            // different one is pointed out and the copy stays, so a newcomer is never reported as the item put back.
            if (copy.Command.Length > 0 && !string.Equals(already.Command.Trim(), copy.Command.Trim(), StringComparison.OrdinalIgnoreCase))
                return new(false, $"Something else has taken this item's place in startup since it was removed. It now runs: {already.Command}. The saved copy was kept; check the new item before you decide what to do with it.", already);
            Forget(request.Id);
            return new(true, null, already);
        }
        // The copy is checked once more here, whoever kept it: it is the one thing the writes below take on trust.
        switch (copy.Kind)
        {
            case StartupKind.RunKey:
                writer.RestoreRun(copy.Scope, copy.Source, copy.Key, copy.Command, copy.Expandable);
                break;
            case StartupKind.StartupFolder:
                var contents = Convert.FromBase64String(copy.Data);
                if (StartupGuard.FolderItemProblem(copy.Key, contents) is { } badFile) return new(false, badFile + " It was not put back.");
                writer.RestoreFolderItem(copy.Scope, copy.Key, contents);
                break;
            case StartupKind.ScheduledTask:
                if (StartupGuard.TaskDefinitionProblem(copy.Data, copy.Scope) is { } badTask) return new(false, badTask + " It was not put back.");
                writer.RestoreTask(copy.Key, copy.Data);
                break;
            case StartupKind.WindowsSetting:
                if (copy.Scope != StartupScope.User || StartupLocations.SettingFor(copy.Key) is null) return new(false, "That kind of item cannot be put back.") { ErrorKey = LocalizableText.Get("reply.kind_cannot_be_put_back") };
                writer.RestoreSetting(copy.Key, copy.Command, copy.Expandable);
                break;
            default:
                return new(false, "That kind of item cannot be put back.") { ErrorKey = LocalizableText.Get("reply.kind_cannot_be_put_back") };
        }
        if (StartupScan.Find(system, request.Id) is { } after) { Forget(request.Id); return new(true, null, after); }
        return new(false, "Windows did not accept the change.") { ErrorKey = LocalizableText.Get("reply.windows_did_not_accept") };
    }

    private void Forget(string id)
    {
        try { vault?.Delete(id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The item is back; a copy that lingers does no harm. */ }
    }

    // Task Manager and Settings switch a machine-wide item off for one person by writing under HKCU. Undoing that needs no administrator rights.
    private void ClearOffSwitchForThisUser(StartupEntry entry)
    {
        if (StartupApproved.IsEnabled(system.Approved(StartupScope.User, entry.Source, entry.Key))) return;
        var ownItem = entry.Kind == StartupKind.StartupFolder
            ? system.FolderItemFor(StartupScope.User, entry.Key) is not null
            : system.RunValues().Any(x => x.Scope == StartupScope.User && x.Where == entry.Source && string.Equals(x.Name, entry.Key, StringComparison.OrdinalIgnoreCase));
        // This person has an item of the same name, so the record under HKCU belongs to that one and is left alone.
        if (!ownItem) writer.SetApproved(StartupScope.User, entry.Source, entry.Key, true);
    }

    private void Apply(StartupEntry entry, StartupRequest request)
    {
        switch (entry.Kind)
        {
            case StartupKind.RunKey or StartupKind.StartupFolder:
                if (request.Enable && entry.Scope == StartupScope.Machine)
                {
                    ClearOffSwitchForThisUser(entry);
                    // The machine-wide record already says on, so nothing machine-wide needs writing (and no administrator permission).
                    if (StartupApproved.IsEnabled(system.Approved(StartupScope.Machine, entry.Source, entry.Key))) break;
                }
                writer.SetApproved(entry.Scope, entry.Source, entry.Key, request.Enable);
                break;
            case StartupKind.ScheduledTask:
                writer.SetTask(entry.Key, request.Enable);
                break;
            case StartupKind.Service:
                // Never "Disabled": Manual lets Windows still start the service when something needs it, so nothing that relies on it breaks.
                if (request.Enable) writer.SetService(entry.Key, 2, request.RestoreDelayed);
                else writer.SetService(entry.Key, 3, false);
                break;
            case StartupKind.StoreApp:
                var parts = entry.Key.Split('|');
                writer.SetStoreTask(parts[0], parts[1], request.Enable);
                break;
            default:
                throw new InvalidOperationException("That item cannot be changed.");
        }
    }
}

/// <summary>What TidyWindow has turned off, kept on disk so it can be turned back on later.</summary>
public sealed class StartupHistory(string folder)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object gate = new();
    private string FilePath => Path.Combine(folder, "turned-off.json");

    public IReadOnlyList<StartupChange> All()
    {
        lock (gate) return Load().OrderByDescending(x => x.When).ToList();
    }

    public StartupChange? Get(string id)
    {
        lock (gate) return Load().FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public void Add(StartupChange change)
    {
        lock (gate)
        {
            var list = Load().Where(x => !string.Equals(x.Id, change.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            list.Add(change);
            Save(list);
        }
    }

    public void Remove(string id)
    {
        lock (gate)
        {
            var list = Load();
            if (list.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) > 0) Save(list);
        }
    }

    /// <summary>Forgets several items with one read and one write.</summary>
    public void RemoveMany(IEnumerable<string> ids)
    {
        var gone = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (gone.Count == 0) return;
        lock (gate)
        {
            var list = Load();
            if (list.RemoveAll(x => gone.Contains(x.Id)) > 0) Save(list);
        }
    }

    private List<StartupChange> Load()
    {
        try { return JsonSerializer.Deserialize<List<StartupChange>>(System.IO.File.ReadAllText(FilePath), Json) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private void Save(List<StartupChange> list)
    {
        Directory.CreateDirectory(folder);
        var temp = FilePath + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(list, Json));
        System.IO.File.Move(temp, FilePath, overwrite: true);
    }
}

/// <summary>Chooses who makes a change: this process when it can, the administrator helper (after one permission prompt) when it must.</summary>
public sealed class StartupService(IStartupChanger user, IStartupChanger machine, Func<Task> unlock, StartupHistory history, Func<DateTimeOffset>? clock = null, StartupLockService? locks = null)
{
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);

    public StartupHistory History => history;

    /// <summary>"Keep off", or null where it is not set up. Anything that turns an item back on, or takes it away, ends its rule first: the person's last word wins.</summary>
    public StartupLockService? Locks => locks;

    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    public async Task<StartupOutcome> SetAsync(StartupEntry entry, bool enable)
    {
        if (!entry.CanChange) return new(false, entry.Reason);
        // A rule that keeps this item off would switch it straight off again, so it goes first. A Windows-wide rule is removed in the same permission prompt as the change itself.
        if (enable && locks is not null) await ForgetRuleAsync(locks, entry.Id).ConfigureAwait(false);
        var remembered = history.Get(entry.Id);
        var request = new StartupRequest(entry.Id, enable, remembered?.ServiceStart ?? 2, remembered?.ServiceDelayed ?? false);
        var outcome = await SendAsync(request).ConfigureAwait(false);
        if (outcome.Ok)
        {
            if (enable) history.Remove(entry.Id);
            else history.Add(new(entry.Id, entry.Name, entry.Kind, entry.Scope, now(), entry.ServiceStart, entry.ServiceDelayed));
        }
        return outcome;
    }

    /// <summary>
    /// Turns several items on or off one after another. The administrator prompt comes at most once, because the helper stays open for the rest. An item that cannot be changed is
    /// reported and skipped. If the person declines the prompt, the rest of the items that need it are not tried (the ones that do not are), and <c>Declined</c> is set.
    /// </summary>
    public async Task<(IReadOnlyList<(StartupEntry Entry, StartupOutcome Outcome)> Results, bool Declined)> SetManyAsync(IReadOnlyList<StartupEntry> entries, bool enable)
    {
        var results = new List<(StartupEntry, StartupOutcome)>();
        var declined = false;
        foreach (var entry in entries)
        {
            // After a "no" the same prompt would only come back for every item that needs it.
            if (declined && entry.Scope == StartupScope.Machine) continue;
            try { results.Add((entry, await SetAsync(entry, enable).ConfigureAwait(false))); }
            catch (OperationCanceledException) { declined = true; }
            // Whatever went wrong with one item is that item's failure; the batch carries on and the page stays up.
            catch (Exception ex) { results.Add((entry, new(false, ex.Message))); }
        }
        return (results, declined);
    }

    /// <summary>
    /// Adds a new item to startup. It is made without any permission prompt when it is for this person only and needs no administrator rights; otherwise
    /// the helper makes it, after one prompt.
    /// </summary>
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    public async Task<StartupOutcome> AddAsync(StartupAddSpec spec)
    {
        // The id is worked out by whoever applies the request, from the description alone.
        return await SendAsync(new("", true, Action: StartupAction.Add, Add: spec)).ConfigureAwait(false);
    }

    /// <summary>Takes an item out of startup, keeping a copy so <see cref="RestoreAsync"/> can put it back exactly as it was.</summary>
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    public async Task<StartupOutcome> RemoveAsync(StartupEntry entry)
    {
        if (!entry.CanRemove) return new(false, entry.CanChange ? "That kind of item cannot be removed from startup." : entry.Reason) { ErrorKey = entry.CanChange ? LocalizableText.Get("reply.kind_cannot_be_removed") : null };
        // Removing an item that was being kept off ends that rule: it can be kept removed from the Turned off tab once it is out.
        if (locks is not null) await ForgetRuleAsync(locks, entry.Id).ConfigureAwait(false);
        var outcome = await SendAsync(new(entry.Id, false, Action: StartupAction.Remove)).ConfigureAwait(false);
        // The copy is saved before anything else can go wrong: it is the only way back.
        if (outcome.Ok && outcome.Vault is { } vault) history.Add(new(entry.Id, entry.Name, entry.Kind, entry.Scope, now(), Removed: true, Vault: vault));
        return outcome;
    }

    /// <summary>Puts back an item <see cref="RemoveAsync"/> took out.</summary>
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    public async Task<StartupOutcome> RestoreAsync(StartupChange change)
    {
        if (change.Vault is not { } vault) { history.Remove(change.Id); return new(false, "There is no saved copy of this item.") { ErrorKey = LocalizableText.Get("reply.no_saved_copy") }; }
        // A rule that keeps this item removed would take it out again the moment it is back.
        if (locks is not null) await ForgetRuleAsync(locks, change.Id).ConfigureAwait(false);
        var outcome = await SendAsync(new(change.Id, true, Action: StartupAction.Restore, Vault: vault)).ConfigureAwait(false);
        if (outcome.Ok) history.Remove(change.Id);
        return outcome;
    }

    // A rule that cannot be ended must not stop the person from turning their item back on: the watcher would only turn it off again, which is shown on the row.
    private static async Task ForgetRuleAsync(StartupLockService locks, string id)
    {
        try { await locks.ClearAsync(id).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or COMException or Win32Exception or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
    }

    private async Task<StartupOutcome> SendAsync(StartupRequest request)
    {
        try { return await Task.Run(() => user.Change(request)).ConfigureAwait(false); }
        catch (UnauthorizedAccessException)
        {
            await unlock().ConfigureAwait(false);
            try { return await Task.Run(() => machine.Change(request)).ConfigureAwait(false); }
            catch (IOException)
            {
                // The helper leaves by itself after five idle minutes, and the app only finds out when it next uses it. Ask again, once.
                await unlock().ConfigureAwait(false);
                return await Task.Run(() => machine.Change(request)).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Turns back on everything TidyWindow turned off or removed. Items that are gone from this PC are forgotten.</summary>
    public async Task<IReadOnlyList<(StartupChange Change, StartupOutcome Outcome)>> RestoreAllAsync(IStartupSystem system)
    {
        var results = new List<(StartupChange, StartupOutcome)>();
        foreach (var change in history.All())
        {
            if (change.Removed) { results.Add((change, await RestoreAsync(change).ConfigureAwait(false))); continue; }
            var entry = await Task.Run(() => StartupScan.Find(system, change.Id)).ConfigureAwait(false);
            if (entry is null) { history.Remove(change.Id); continue; }
            if (entry.Enabled) { history.Remove(change.Id); continue; }
            results.Add((change, await SetAsync(entry, true).ConfigureAwait(false)));
        }
        return results;
    }
}

public sealed record StartupMessage(string Op, StartupRequest? Request = null, StartupLockRequest? Lock = null);

/// <summary>
/// The elevated side of the startup manager. It rebuilds the item from the PC itself and applies the same rules as the app, so it only ever
/// turns off things the app would also turn off. It leaves by itself when idle.
/// </summary>
public static class StartupHost
{
    public const string Command = "--startup";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static async Task<int> RunAsync(string[] args, IStartupChanger? changer = null, Func<bool>? isAdministrator = null, TimeSpan? idle = null, IStartupLockChanger? locker = null)
    {
        if (args.Length < 2 || args[0] != Command) return 64;
        if (changer is null)
        {
            if (!OperatingSystem.IsWindows()) return 66;
            var pc = new WindowsStartupSystem();
            var pcWriter = new WindowsStartupWriter();
            var vault = new ProtectedStore("startup");
            changer = new LocalStartupChanger(pc, pcWriter, vault);
            // The guard program sits beside this helper. Whether that folder is one only administrators can change decides whether a task may run it as SYSTEM.
            locker ??= new LocalStartupLockChanger(pc, pcWriter, ProtectedStartupLockStore.ForThisPc(), vault, new WindowsStartupTaskScheduler(), Path.Combine(AppContext.BaseDirectory, "TidyWindow.Guard.exe"));
        }
        isAdministrator ??= () => OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        using var pipe = await HelperPipe.TryConnectAsync(args[1]).ConfigureAwait(false);
        if (pipe is null) return 65;
        var reader = new PipeLineReader(pipe);
        var writer = new StreamWriter(pipe) { AutoFlush = true };
        using var lifetime = new HelperLifetime(pipe);

        async Task Reply(StartupOutcome reply)
        {
            try { await writer.WriteLineAsync(JsonSerializer.Serialize(reply, Json)).ConfigureAwait(false); }
            catch (IOException) { }
        }

        var admin = false;
        while (true)
        {
            string? line;
            // Ends the wait at once when the app is gone or Windows is closing this program, not only when the pipe closes.
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                timeout.CancelAfter(idle ?? TimeSpan.FromMinutes(5));
                try { line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException) { return 0; }
            }
            if (line is null) return 0;
            StartupMessage? message;
            try { message = JsonSerializer.Deserialize<StartupMessage>(line, Json); }
            catch (JsonException) { message = null; }
            if (message is null) { await Reply(new(false, "That request was not understood.") { ErrorKey = LocalizableText.Get("reply.request_not_understood") }).ConfigureAwait(false); continue; }

            switch (message.Op)
            {
                case "bye": return 0;
                case "hello": admin = isAdministrator(); await Reply(new(admin)).ConfigureAwait(false); break;
                case "set" when admin && message.Request is { } request:
                    StartupOutcome outcome;
                    try { outcome = changer.Change(request); }
                    catch (UnauthorizedAccessException) { outcome = new(false, "Windows refused the change even with administrator permission. This may be a service that belongs to an app package.") { ErrorKey = LocalizableText.Get("reply.refused_even_as_admin") }; }
                    await Reply(outcome).ConfigureAwait(false);
                    break;
                // "Keep off" for Windows-wide items. The op alone says what to do; the request only names the item.
                case "lock-set" or "lock-remove" or "lock-resume" when admin && locker is not null && message.Lock is { } lockRequest:
                    var action = message.Op switch { "lock-set" => StartupLockAction.Set, "lock-remove" => StartupLockAction.Remove, _ => StartupLockAction.Resume };
                    StartupOutcome lockOutcome;
                    try { lockOutcome = locker.Change(lockRequest with { Action = action }); }
                    catch (UnauthorizedAccessException ex) { lockOutcome = new(false, "Windows refused the change even with administrator permission. " + ex.Message); }
                    await Reply(lockOutcome).ConfigureAwait(false);
                    break;
                default: await Reply(new(false, "That request was not understood.") { ErrorKey = LocalizableText.Get("reply.request_not_understood") }).ConfigureAwait(false); break;
            }
        }
    }
}

/// <summary>The app side: starts the helper through the Windows permission prompt and sends it each change over a private pipe.</summary>
/// <param name="replyTimeout">How long one change may take in the helper. Changing a startup item is a few registry or file writes, so a helper that is quiet for the default two minutes is stuck and is let go.</param>
/// <param name="helloTimeout">How long a helper that has connected may take to answer the greeting.</param>
public sealed class StartupSession(Func<string, Task> launch, TimeSpan? replyTimeout = null, TimeSpan? helloTimeout = null) : IStartupChanger, IStartupLockChanger, IDisposable
{
    public static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly TimeSpan timeout = replyTimeout ?? DefaultReplyTimeout;
    // The pipe, and the rule that closing never waits behind a change that is still in flight, live in the channel.
    private readonly HelperChannel channel = new(JsonSerializer.Serialize(new StartupMessage("bye"), Json), helloTimeout);

    public bool IsOpen => channel.IsOpen;

    public static StartupSession Elevated(string helperPath) => new(name => HelperPipe.LaunchElevated(helperPath, StartupHost.Command, name));

    /// <summary>Asks for permission and connects. Throws <see cref="OperationCanceledException"/> if the person says no.</summary>
    public Task OpenAsync(CancellationToken cancellationToken = default) =>
        channel.OpenAsync("startup", launch, JsonSerializer.Serialize(new StartupMessage("hello"), Json), line =>
        {
            if (JsonSerializer.Deserialize<StartupOutcome>(line, Json) is not { Ok: true }) throw new UnauthorizedAccessException("The helper did not get administrator permission.");
        }, cancellationToken);

    public StartupOutcome Change(StartupRequest request) => Send(new StartupMessage("set", request));

    StartupOutcome IStartupLockChanger.Change(StartupLockRequest request) =>
        Send(new StartupMessage(request.Action switch { StartupLockAction.Set => "lock-set", StartupLockAction.Remove => "lock-remove", _ => "lock-resume" }, Lock: request));

    private StartupOutcome Send(StartupMessage message) =>
        channel.Exchange(JsonSerializer.Serialize(message, Json), line => JsonSerializer.Deserialize<StartupOutcome>(line, Json), timeout, new());

    /// <summary>Ends the session without waiting for the helper. A change still in flight fails with "the helper stopped".</summary>
    public void Close() => channel.Close();

    /// <summary>Closes the session unless a change is in flight, which is left alone. True when it was closed. For letting go of a helper that is merely being kept open.</summary>
    public bool CloseIfIdle() => channel.CloseIfIdle();

    public void Dispose() => Close();
}
