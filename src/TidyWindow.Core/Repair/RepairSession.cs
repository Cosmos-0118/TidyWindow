using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>
/// One request to the administrator helper. A request names what to change and, for a put-back, the <see cref="Token"/> of the helper's own copy of it;
/// it never carries the copy itself, so nothing that arrives over the pipe is ever written back with administrator rights.
/// </summary>
public sealed record RepairRequest(string Op, string? Path = null, string? Name = null, FootprintRequest? Footprint = null, string? Sid = null, string? File = null, MsiProduct? Product = null, string? Value = null, string? Token = null, string? Publisher = null, IReadOnlyList<string>? Tokens = null, int? Id = null, WingetMatch? Package = null);
public sealed record RepairReply(bool Ok, string? Error = null, KeyBackup? Backup = null, bool Flag = false, FootprintPlan? Plan = null, bool Denied = false, RunResult? Run = null, IReadOnlyList<ShortcutBackup>? Links = null, FolderBackup? Moved = null);

/// <summary>
/// The elevated side of repairs. It runs for one repair, asks Windows for permission once, and can only remove or restore the keys on
/// <see cref="RegistryRepair.Elevated"/>'s allow-list, repair a program from its own installer file, have WinGet install one package or download one program's installer to repair it from, run Microsoft's own DirectX setup, tell Windows that a Store-style app with missing files is damaged, put pip back into a Python from that Python's own copy, put a signed setup program back in (or take it out of) the package cache, remove or restore shortcut files and empty folders in the all-users Start menu and Public Desktop, set aside, put back or delete the installer caches and program folders of the allow-list in <see cref="RepairFolders"/>,
/// stop the Windows Installer service, set it back to start on demand when it was disabled, or end one stuck Windows Installer process,
/// so it cannot run anything else or touch any other setting. It leaves by itself when idle.
/// Whatever it removes it copies into its own protected store first (<see cref="RepairVault"/>) and hands the app a token for the copy; a put-back names the token,
/// and the helper puts back its own copy. A copy stays usable after a put-back, so an undo that failed part way can be tried again; the app says when an undo has finished completely (<c>forget</c>) and only then are its copies let go.
/// The app's copy, kept in files any program running as the ordinary account could edit, is for the Undo tab only.
/// </summary>
public static class RepairHost
{
    public const string Command = "--repair";
    private const string NoCopy = "There is no protected copy of this to put back. It may have been removed by an earlier version of TidyWindow, or its copy may have been cleared.";
    private const string NotThis = "That copy does not belong to what was asked for.";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <param name="opsFor">The installer operations for the account the helper was started for (its SID), so the package cache in that account's profile is the only one reached.</param>
    /// <param name="vault">Where the helper keeps its copies. The protected store under ProgramData unless a test supplies its own.</param>
    public static async Task<int> RunAsync(string[] args, Func<string, IKeyEditor>? editorFor = null, Func<string, IElevatedOps>? opsFor = null, Func<bool>? isAdministrator = null, TimeSpan? idle = null, IShortcutEditor? shortcuts = null, IFolderEditor? folders = null, RepairVault? vault = null)
    {
        if (args.Length < 2 || args[0] != Command) return 64;
        if (!OperatingSystem.IsWindows() && (editorFor is null || opsFor is null || vault is null)) return 66;
        vault ??= new RepairVault(new ProtectedStore("repair"));
        if (OperatingSystem.IsWindows())
        {
            editorFor ??= sid => { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); RegistryNative.EnablePrivileges(); return RegistryRepair.Elevated(sid); };
            opsFor ??= sid => { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); return new WindowsInstallerOps(vault, WindowsInstallerOps.CacheRootsFor(sid), elevated: true); };
            shortcuts ??= FileShortcutEditor.Machine();
            folders ??= FileFolderEditor.Machine(vault.Quarantine);
        }
        isAdministrator ??= () => OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        using var pipe = await HelperPipe.TryConnectAsync(args[1]).ConfigureAwait(false);
        if (pipe is null) return 65;
        var reader = new PipeLineReader(pipe);
        var writer = new StreamWriter(pipe) { AutoFlush = true };
        using var lifetime = new HelperLifetime(pipe);

        async Task Reply(RepairReply reply)
        {
            try { await writer.WriteLineAsync(JsonSerializer.Serialize(reply, Json)).ConfigureAwait(false); }
            catch (IOException) { }
        }

        IKeyEditor? editor = null;
        IElevatedOps? ops = null;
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
            RepairRequest? request;
            try { request = JsonSerializer.Deserialize<RepairRequest>(line, Json); }
            catch (JsonException) { request = null; }
            if (request is null) { await Reply(new(false, "That request was not understood.")).ConfigureAwait(false); continue; }

            if (request.Op == "bye") return 0;
            if (request.Op == "hello")
            {
                var admin = isAdministrator();
                // The account whose hive HKCU means is the one that made the pipe, read from the pipe itself; a request may only repeat it, never name another.
                var owner = OperatingSystem.IsWindows() ? OwnerOf(pipe) : null;
                var sid = owner ?? request.Sid ?? (OperatingSystem.IsWindows() ? RegistryRepair.CurrentSid() : "");
                if (owner is not null && request.Sid is { Length: > 0 } asked && !string.Equals(asked, owner, StringComparison.OrdinalIgnoreCase))
                { await Reply(new(false, "The helper was started for another account.")).ConfigureAwait(false); continue; }
                if (admin)
                {
                    // The protected folder is made (with its administrator-only permissions) before anything is kept in it, and old copies are cleared out.
                    try { vault.Ready(); vault.Prune(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Reply(new(false, "The helper could not make its protected folder: " + ex.Message)).ConfigureAwait(false); continue; }
                    editor = editorFor!(sid);
                    ops = opsFor!(sid);
                }
                await Reply(new(admin)).ConfigureAwait(false);
                continue;
            }
            if (editor is null || ops is null) { await Reply(new(false, "That request was not understood.")).ConfigureAwait(false); continue; }
            await Reply(request.Op is "reinstall" or "installpackage" or "wingetreinstall" or "directx" or "markapp" or "restorepip"
                ? await HandleWatched(request, editor, ops, shortcuts, folders, vault, reader, lifetime.Token).ConfigureAwait(false)
                : Handle(request, editor, ops, shortcuts, folders, vault, lifetime.Token)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs a request that takes minutes (Windows Installer repairing a program) while watching the pipe. The app sends nothing while a request is in flight, so anything that comes back
    /// from the pipe, an end of it above all, means the app closed it (the person pressed Stop, or the app is gone): the request's token is cancelled, which ends the msiexec it runs.
    /// <see cref="HelperLifetime"/> only sees the app's process end, not its pipe.
    /// </summary>
    private static async Task<RepairReply> HandleWatched(RepairRequest request, IKeyEditor editor, IElevatedOps ops, IShortcutEditor? shortcuts, IFolderEditor? folders, RepairVault vault, PipeLineReader reader, CancellationToken lifetime)
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var watch = WatchPipe(reader, running);
        try { return await Task.Run(() => Handle(request, editor, ops, shortcuts, folders, vault, running.Token)).ConfigureAwait(false); }
        finally
        {
            running.Cancel();
            await watch.ConfigureAwait(false);
        }
    }

    private static async Task WatchPipe(PipeLineReader reader, CancellationTokenSource running)
    {
        try { if (await reader.ReadLineAsync(running.Token).ConfigureAwait(false) is null) running.Cancel(); }
        // A pipe that broke is as gone as one that closed; a wait that was cancelled is the request having finished.
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { running.Cancel(); }
        catch (OperationCanceledException) { }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? OwnerOf(PipeStream pipe)
    {
        try { return (pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    private static RepairReply Handle(RepairRequest request, IKeyEditor editor, IElevatedOps ops, IShortcutEditor? shortcuts, IFolderEditor? folders, RepairVault vault, CancellationToken cancellation)
    {
        const string Refused = "TidyWindow does not change that part of the registry.";
        try
        {
            switch (request.Op)
            {
                case "exists" when Allowed(editor, request.Path): return new(true, Flag: editor.Exists(request.Path!));
                case "snapshot" when Allowed(editor, request.Path): return Kept(vault, editor.Snapshot(request.Path!));
                case "delete" when Allowed(editor, request.Path): return KeptOrUndone(vault, editor, editor.Delete(request.Path!));
                case "deletevalue" when ValueRemovable(editor, request.Path, request.Name): return KeptOrUndone(vault, editor, editor.DeleteValue(request.Path!, request.Name!));
                case "settext" when ValueAllowed(editor, request.Path, request.Name) && request.Value is not null: return KeptOrUndone(vault, editor, editor.SetText(request.Path!, request.Name!, request.Value));
                case "removemultistring" when ValueAllowed(editor, request.Path, request.Name) && !string.IsNullOrEmpty(request.Value): return KeptOrUndone(vault, editor, editor.RemoveMultiStringItem(request.Path!, request.Name!, request.Value));
                case "restore" when request.Path is { Length: > 0 } path:
                {
                    // Only the helper's own copy is written back, and only to the key it was taken from; nothing in the request but the token and the path is looked at.
                    // The copy stays: an undo that fails on a later item puts this one back out again and is tried again, and it needs the copy then. "forget" lets it go once the undo is whole.
                    if (vault.Take<KeyBackup>(request.Token) is not { } copy) return new(false, NoCopy);
                    if (!string.Equals(copy.Path, path, StringComparison.OrdinalIgnoreCase) || !editor.CanRestore(copy)) return new(false, NotThis);
                    editor.Restore(copy);
                    return new(true);
                }
                case "forget":
                {
                    // Only a token the helper itself gave out names anything; whatever else a request lists is not a token, and is ignored.
                    foreach (var token in (request.Tokens ?? []).Append(request.Token).Take(2000)) vault.Forget(token);
                    return new(true);
                }
                case "footprint" when request.Footprint is { } footprint: return new(true, Plan: editor.Footprint(footprint));
                // The app closing the pipe (the person pressed Cancel) cancels the helper's lifetime, which ends the msiexec this runs.
                case "reinstall" when request.File is { Length: > 0 } file && request.Product is { } product: return new(true, Run: ops.Reinstall(file, product, cancellation));
                // Only a package's id, version and kind come from the request; the program that is run and everything else it is told are the helper's own.
                case "installpackage" when request.Package is { } package: return new(true, Run: ops.InstallPackage(package, cancellation));
                case "wingetreinstall" when request.Package is { } package && request.Product is { } product: return new(true, Run: ops.ReinstallFromWinget(package, product, cancellation));
                case "directx": return new(true, Run: ops.InstallDirectX(cancellation));
                case "markapp" when request.Name is { Length: > 0 } app: return new(true, Run: ops.MarkStoreApp(app, request.Value is not null, cancellation));
                case "restorepip" when request.Path is { Length: > 0 } python: return new(true, Run: ops.RestorePip(python, cancellation));
                case "stopservice": return new(true, Flag: ops.StopInstallerService());
                case "enableservice": return new(true, Flag: ops.EnableInstallerService());
                case "endinstaller" when request.Id is { } id: return new(true, Flag: ops.EndInstallerProcess(id));
                case "restorebundle" when request.File is { Length: > 0 } setup && request.Name is { Length: > 0 } program && request.Path is { Length: > 0 } target: return new(true, Run: ops.RestoreBundleCopy(setup, program, request.Publisher ?? "", target));
                case "removecopy" when request.Path is { Length: > 0 } copy: return new(true, Flag: ops.RemoveCopy(copy));
                // Where the file goes and whether it needs a signature are the helper's to decide; only the candidate's path and the update it claims to be come from the request.
                case "restorepatch" when request.File is { Length: > 0 } update && request.Name is { Length: > 0 } code && request.Path is { Length: > 0 } saved: return new(true, Run: ops.RestorePatchCopy(update, code, saved));
                // The same for a program's saved installer: the helper decides the place from Windows Installer's own record; the request names the product, a candidate and the place it believes is the record's.
                case "restoremsi" when request.File is { Length: > 0 } installer && request.Product is { } owner && request.Path is { Length: > 0 } cached: return new(true, Run: ops.RestoreMsiCopy(installer, owner, cached));
                case "rmlink" when shortcuts is not null && request.Path is { Length: > 0 } link: return KeptOrUndone(vault, shortcuts, shortcuts.RemoveShortcut(link));
                case "restorelink" when shortcuts is not null && request.Path is { Length: > 0 } path:
                {
                    if (vault.Take<ShortcutBackup>(request.Token) is not { } copy) return new(false, NoCopy);
                    if (!string.Equals(copy.Path, path, StringComparison.OrdinalIgnoreCase)) return new(false, NotThis);
                    // The copy is the helper's own, but what it writes is checked once more: a shortcut file of a sensible size, or a folder, nothing else.
                    if (copy.Data is not null && (!IsShortcutFile(copy.Path) || copy.Data.Length > MaxShortcutBase64)) return new(false, "Only a shortcut file is ever put back here.");
                    shortcuts.RestoreShortcut(copy);
                    return new(true);
                }
                case "setaside" when folders is not null && request.Path is { Length: > 0 } aside:
                {
                    // The folder goes into the helper's own quarantine, under a token, whatever folder the request named.
                    var token = RepairVault.NewToken();
                    var moved = folders.SetAside(aside, Path.Combine(vault.Quarantine, token));
                    if (moved is null) return new(true);
                    try { vault.Keep(token, moved); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        folders.PutBack(moved);
                        return new(false, "The record needed to put this folder back could not be kept, so it was not set aside. " + ex.Message);
                    }
                    return new(true, Moved: moved with { Token = token });
                }
                case "putback" or "takeagain" or "discard" when folders is not null && request.Path is { Length: > 0 } original:
                {
                    var kept = vault.Take<FolderBackup>(request.Token);
                    // A folder that is gone for good is what a discard asks for; a put-back of something the helper never set aside is not.
                    if (kept is null) return request.Op == "discard" ? new(true) : new(false, NoCopy);
                    if (!string.Equals(kept.Original, original, StringComparison.OrdinalIgnoreCase)) return new(false, NotThis);
                    switch (request.Op)
                    {
                        case "putback": folders.PutBack(kept); break;
                        case "takeagain": folders.TakeAgain(kept); break;
                        default: folders.Discard(kept); vault.Forget(request.Token); break;
                    }
                    return new(true);
                }
                case "exists" or "snapshot" or "delete" or "deletevalue" or "settext" or "removemultistring" or "restore": return new(false, Refused);
                default: return new(false, "That request was not understood.");
            }
        }
        catch (UnauthorizedAccessException ex) { return new(false, ex.Message, Denied: true); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.SecurityException or ArgumentException or FormatException) { return new(false, ex.Message); }
    }

    /// <summary>A shortcut file is a few kilobytes; a copy far larger than any real one is not written back, whatever it is.</summary>
    private const int MaxShortcutBase64 = 4 * 1024 * 1024;

    private static bool IsShortcutFile(string path) => path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".url", StringComparison.OrdinalIgnoreCase);

    private static RepairReply Kept(RepairVault vault, KeyBackup? copy) => copy is null ? new(true) : new(true, Backup: copy with { Token = vault.Keep(copy) });

    /// <summary>The copy of a change is kept before the change counts as made: when it cannot be, the change is taken back and refused.</summary>
    private static RepairReply KeptOrUndone(RepairVault vault, IKeyEditor editor, KeyBackup? copy)
    {
        if (copy is null) return new(true);
        try { return Kept(vault, copy); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string back;
            try { editor.Restore(copy); back = "so the change was taken back."; }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { back = "and the change could not be taken back: " + again.Message; }
            return new(false, $"The copy needed to undo this change could not be kept ({ex.Message}), {back}");
        }
    }

    private static RepairReply KeptOrUndone(RepairVault vault, IShortcutEditor shortcuts, IReadOnlyList<ShortcutBackup> copies)
    {
        var kept = new List<ShortcutBackup>(copies.Count);
        try
        {
            foreach (var copy in copies) kept.Add(copy with { Token = vault.Keep(copy) });
            return new(true, Links: kept);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What was removed goes back the way it came out: the folder before the file in it.
            foreach (var copy in Enumerable.Reverse(copies))
            {
                try { shortcuts.RestoreShortcut(copy); }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { }
            }
            foreach (var copy in kept) vault.Forget(copy.Token);
            return new(false, "The copy needed to put this back could not be kept, so it was not removed. " + ex.Message);
        }
    }

    private static bool Allowed(IKeyEditor editor, string? path) => !string.IsNullOrWhiteSpace(path) && editor.IsAllowed(path);

    private static bool ValueAllowed(IKeyEditor editor, string? path, string? name) => !string.IsNullOrWhiteSpace(path) && !string.IsNullOrEmpty(name) && editor.IsValueAllowed(path, name);
    private static bool ValueRemovable(IKeyEditor editor, string? path, string? name) => !string.IsNullOrWhiteSpace(path) && !string.IsNullOrEmpty(name) && editor.IsValueRemovable(path, name);
}

/// <summary>The app side: starts the helper through the Windows permission prompt and sends it each change over a private pipe.</summary>
/// <param name="replyTimeout">How long one request may take in the helper. A repair runs Windows Installer, which the app itself allows twenty minutes, so a helper that is quiet for the default half hour is stuck and is let go.</param>
/// <param name="helloTimeout">How long a helper that has connected may take to answer the greeting.</param>
public sealed class RepairSession(Func<string, Task> launch, TimeSpan? replyTimeout = null, TimeSpan? helloTimeout = null) : IKeyEditor, IElevatedOps, IShortcutEditor, IFolderEditor, IDisposable
{
    public static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly TimeSpan timeout = replyTimeout ?? DefaultReplyTimeout;
    // The pipe, and the rule that closing never waits behind a request that is still in flight, live in the channel.
    private readonly HelperChannel channel = new(JsonSerializer.Serialize(new RepairRequest("bye"), Json), helloTimeout);

    public bool IsOpen => channel.IsOpen;

    public static RepairSession Elevated(string helperPath) => new(name => HelperPipe.LaunchElevated(helperPath, RepairHost.Command, name));

    /// <summary>Asks for permission and connects. Throws <see cref="OperationCanceledException"/> if the person says no, <see cref="IOException"/> if the helper could not be started.</summary>
    public Task OpenAsync(CancellationToken cancellationToken = default) =>
        channel.OpenAsync("repair", launch, JsonSerializer.Serialize(new RepairRequest("hello", Sid: OperatingSystem.IsWindows() ? RegistryRepair.CurrentSid() : null), Json), line =>
        {
            var reply = JsonSerializer.Deserialize<RepairReply>(line, Json);
            if (reply is not { Ok: true }) throw new UnauthorizedAccessException(reply?.Error ?? "The helper did not get administrator permission.");
        }, cancellationToken);
    /// <summary>Removes a key and returns a copy of it, or null if it was already gone. The copy carries the token of the helper's own protected copy.</summary>
    public KeyBackup? Delete(string path) => Send(new("delete", path)).Backup;

    public KeyBackup? DeleteValue(string path, string name) => Send(new("deletevalue", path, Name: name)).Backup;

    public KeyBackup? SetText(string path, string name, string value) => Send(new("settext", path, Name: name, Value: value)).Backup;

    public KeyBackup? RemoveMultiStringItem(string path, string name, string item) => Send(new("removemultistring", path, Name: name, Value: item)).Backup;

    /// <summary>Has the helper put back its own protected copy of the key, named by the copy's token. The values in <paramref name="backup"/> itself are never sent.</summary>
    public void Restore(KeyBackup backup) => Send(new("restore", backup.Path, Token: backup.Token));

    public bool Exists(string path) => Send(new("exists", path)).Flag;

    public KeyBackup? Snapshot(string path) => Send(new("snapshot", path)).Backup;

    public FootprintPlan Footprint(FootprintRequest request) => Send(new("footprint", Footprint: request)).Plan ?? FootprintPlan.Empty;

    public RunResult Reinstall(string msiPath, MsiProduct product, CancellationToken cancellationToken = default) => Watched(new("reinstall", File: msiPath, Product: product), cancellationToken);

    public RunResult InstallPackage(WingetMatch match, CancellationToken cancellationToken = default) => Watched(new("installpackage", Package: match), cancellationToken);

    public RunResult ReinstallFromWinget(WingetMatch match, MsiProduct product, CancellationToken cancellationToken = default) => Watched(new("wingetreinstall", Package: match, Product: product), cancellationToken);

    public RunResult InstallDirectX(CancellationToken cancellationToken = default) => Watched(new("directx"), cancellationToken);

    public RunResult MarkStoreApp(string fullName, bool damaged, CancellationToken cancellationToken = default) => Watched(new("markapp", Name: fullName, Value: damaged ? "damaged" : null), cancellationToken);

    public RunResult RestorePip(string python, CancellationToken cancellationToken = default) => Watched(new("restorepip", python), cancellationToken);

    private RunResult Watched(RepairRequest request, CancellationToken cancellationToken)
    {
        // Cancelling closes the pipe; the helper sees the app go, ends what it started, and the request in flight here fails with "the helper stopped".
        using var cancel = cancellationToken.Register(Close);
        try { return Send(request).Run ?? new(1, "The helper gave no answer."); }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is IOException or InvalidOperationException) { return new(1602, "The repair was stopped before it finished."); }
    }

    public bool StopInstallerService() => Send(new("stopservice")).Flag;

    public bool EnableInstallerService() => Send(new("enableservice")).Flag;

    public bool EndInstallerProcess(int id) => Send(new("endinstaller", Id: id)).Flag;

    public RunResult RestoreMsiCopy(string msiPath, MsiProduct product, string targetPath) =>
        Send(new("restoremsi", targetPath, File: msiPath, Product: product)).Run ?? new(1, "The helper gave no answer.");

    public void ForgetCopies(IReadOnlyList<string> tokens) { if (tokens.Count > 0) Send(new("forget", Tokens: tokens)); }

    public RunResult RestoreBundleCopy(string exePath, string programName, string publisher, string targetPath) => Send(new("restorebundle", targetPath, Name: programName, File: exePath, Publisher: publisher)).Run ?? new(1, "The helper gave no answer.");

    public bool RemoveCopy(string path) => Send(new("removecopy", path)).Flag;

    public RunResult RestorePatchCopy(string mspPath, string patchCode, string targetPath) =>
        Send(new("restorepatch", targetPath, Name: patchCode, File: mspPath)).Run ?? new(1, "The helper gave no answer.");

    public IReadOnlyList<ShortcutBackup> RemoveShortcut(string path) => Send(new("rmlink", path)).Links ?? [];

    public void RestoreShortcut(ShortcutBackup backup) => Send(new("restorelink", backup.Path, Token: backup.Token));

    /// <summary>The helper keeps the folder in its own quarantine; <paramref name="vault"/> is the app's and is not sent.</summary>
    public FolderBackup? SetAside(string path, string vault) => Send(new("setaside", path)).Moved;

    public void PutBack(FolderBackup backup) => Send(new("putback", backup.Original, Token: backup.Token));

    public void TakeAgain(FolderBackup backup) => Send(new("takeagain", backup.Original, Token: backup.Token));

    public void Discard(FolderBackup backup) => Send(new("discard", backup.Original, Token: backup.Token));

    private RepairReply Send(RepairRequest request)
    {
        var reply = channel.Exchange(JsonSerializer.Serialize(request, Json), line => JsonSerializer.Deserialize<RepairReply>(line, Json), timeout, new());
        if (!reply.Ok) throw reply.Denied ? new UnauthorizedAccessException(reply.Error) : new IOException(reply.Error ?? "The change could not be made.");
        return reply;
    }

    /// <summary>Ends the session without waiting for the helper. A request still in flight fails with "the helper stopped".</summary>
    public void Close() => channel.Close();

    /// <summary>Closes the session unless a request is in flight, which is left alone. True when it was closed. For letting go of a helper that is merely being kept open.</summary>
    public bool CloseIfIdle() => channel.CloseIfIdle();

    public void Dispose() => Close();
}
