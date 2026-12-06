using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>What happened to each item when several were put back at once. <paramref name="Declined"/> is set when the person said no to the administrator prompt.</summary>
public sealed record DebloatRestoreBatch(IReadOnlyList<(DebloatItem Item, DebloatOutcome Outcome)> Results, bool Declined);

/// <summary>Stops programs by name so Windows starts them again fresh. Best effort: one that is not running, already gone or not ours to stop is skipped.</summary>
public static class DebloatProcesses
{
    private static readonly int Session = Process.GetCurrentProcess().SessionId;

    public static void Stop(IReadOnlyList<string> names)
    {
        foreach (var name in names.Where(DebloatGuard.IsToken))
        {
            Process[] running;
            try { running = Process.GetProcessesByName(name); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or PlatformNotSupportedException) { continue; }
            foreach (var process in running)
            {
                using (process)
                {
                    try { if (process.SessionId == Session) process.Kill(); }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
                }
            }
        }
    }
}
/// <summary>Brings an app back after it was removed: WinGet installs it again from the Store. Items with no Store id are only allowed back for new accounts.</summary>
public sealed class DebloatReinstaller(ICommandRunner runner, IExecutableLocator locator, Action<IReadOnlyList<string>>? stopProcesses = null)
{
    /// <summary>WinGet says the package is already there and up to date (UPDATE_NOT_APPLICABLE) or already installed. Both mean it is installed, which is what putting back asks for.</summary>
    private const uint NoUpdateNeeded = 0x8A15002B, AlreadyInstalled = 0x8A150061;

    /// <summary>A Store product id (9P1J8S7CCWWT or XP8BT8DW290MPQ) as opposed to a WinGet id (Microsoft.Edge). See <see cref="DebloatGuard.IsStoreProduct"/>.</summary>
    public static bool IsStoreProduct(string id) => DebloatGuard.IsStoreProduct(id);

    /// <summary>Installs the item again. An item with no Store id, or a PC without WinGet, is reported as allowed back but not installed, never as installed.</summary>
    public async Task<DebloatOutcome> InstallAsync(DebloatItem item, CancellationToken cancellationToken = default)
    {
        var ids = item.RestoreIds;
        if (ids.Count == 0 || ids.Any(x => !DebloatGuard.IsToken(x))) return new(true, null, "Windows may install it again, but it was not installed: open the Microsoft Store to install it.", AllowedOnly: true);
        if (locator.Find(ManagerKind.Winget) is not { } winget) return new(true, null, "WinGet is not available, so it was not installed. Install WinGet from the Microsoft Store, then put it back again.", AllowedOnly: true);
        var restart = false;
        // In the order the catalog lists them. One that is already installed is fine, so a put back that stopped half way can simply be run again.
        foreach (var id in ids)
        {
            var arguments = new List<string> { "install", "--id", id, "--exact", "--source", IsStoreProduct(id) ? "msstore" : "winget", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" };
            CommandResult result;
            try { result = await runner.RunAsync(new CommandSpec(winget, arguments, TimeSpan.FromMinutes(10)), cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { return new(false, $"WinGet took too long to install {item.Name}. Open the Microsoft Store to install it."); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException) { return new(false, $"WinGet could not be started to install {item.Name}: {ex.Message}"); }
            var code = unchecked((uint)result.ExitCode);
            if (result.ExitCode is 1641 or 3010 || InstallFailure.NotAFailure(result.ExitCode) == ActionOutcome.RestartRequired) { restart = true; continue; }
            if (result.ExitCode == 0 || code is NoUpdateNeeded or AlreadyInstalled || InstallFailure.NotAFailure(result.ExitCode) is not null) continue;
            var why = InstallFailure.Explain(result);
            return new(false, $"WinGet could not install {item.Name}{(ids.Count > 1 ? $" ({id})" : "")}. {(why is null ? "" : why + " ")}Open the Microsoft Store to install it.");
        }
        // What was running while the item was missing keeps what it found then, so it is stopped and Windows starts it again with everything in place.
        if (item.RestartProcesses.Length > 0) stopProcesses?.Invoke(item.RestartProcesses);
        return restart ? new(true, null, "Installed, but Windows needs a restart to finish.") : new(true);
    }
}

/// <summary>
/// Decides how a removal is made. Removing needs administrator rights, so everything goes through the helper after one permission prompt;
/// the page itself never changes anything. What was removed is kept so that it can be put back, even after the app is closed.
/// </summary>
public sealed class DebloatManager(IDebloatChanger machine, Func<Task> unlock, DebloatHistory history, DebloatReinstaller? reinstaller = null, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);

    public DebloatHistory History => history;

    /// <summary>
    /// Removes one item. The token is only looked at before the helper is asked: once a removal is under way it is waited for, because stopping it
    /// part-way would leave an app half registered, and the next request on the pipe would read this one's answer.
    /// </summary>
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt, or asked to stop before this item started.</exception>
    public async Task<DebloatOutcome> RemoveAsync(DebloatEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!entry.CanRemove) return new(false, entry.Lock ?? "That cannot be removed.");
        var outcome = await SendAsync(new DebloatRequest(entry.Id)).ConfigureAwait(false);
        if (outcome.Ok) history.Add(new(entry.Id, entry.Item.Name, now(), outcome.Families ?? entry.Families));
        return outcome;
    }

    /// <summary>
    /// Lets Windows have the item back and installs it again where that is possible. When it could only be allowed back (nothing to install it from or with),
    /// the record stays, marked with that, instead of the item being reported as back.
    /// </summary>
    public async Task<DebloatOutcome> RestoreAsync(DebloatItem item, CancellationToken cancellationToken = default)
    {
        var saved = history.Get(item.Id);
        var outcome = await SendAsync(new DebloatRequest(item.Id, Restore: true, saved?.Families)).ConfigureAwait(false);
        if (!outcome.Ok) return outcome;
        var note = outcome.Note;
        if (reinstaller is not null && item.Kind != DebloatKind.Recall)
        {
            var install = await reinstaller.InstallAsync(item, cancellationToken).ConfigureAwait(false);
            if (!install.Ok) return install;
            if (install.AllowedOnly)
            {
                history.Note(item.Id, install.Note);
                return install;
            }
            note = install.Note ?? note;
        }
        history.Remove(item.Id);
        return new(true, null, note);
    }

    /// <summary>
    /// Puts back several items one after another. The permission prompt appears once, because the helper stays open between them. An item that fails does not stop the
    /// others, but a declined prompt or a helper that has gone does, since asking again for each would only repeat the prompt.
    /// </summary>
    public async Task<DebloatRestoreBatch> RestoreAllAsync(IReadOnlyList<DebloatItem> items, Action<DebloatItem, DebloatOutcome?>? progress = null, CancellationToken cancellationToken = default)
    {
        var results = new List<(DebloatItem Item, DebloatOutcome Outcome)>();
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Deliberately without ConfigureAwait(false): progress is reported on the caller's thread, which for the page is the one that may touch the screen.
            progress?.Invoke(item, null);
            try
            {
                var outcome = await RestoreAsync(item, cancellationToken);
                results.Add((item, outcome));
                progress?.Invoke(item, outcome);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(results, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or Win32Exception)
            {
                results.Add((item, new(false, ex.Message)));
                break;
            }
        }
        return new(results, false);
    }

    private async Task<DebloatOutcome> SendAsync(DebloatRequest request)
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

public sealed record DebloatMessage(string Op, DebloatRequest? Request = null);

/// <summary>
/// The elevated side of the page. It rebuilds the item from the catalog and from the PC itself and applies the same rules as the app,
/// so it only ever removes what the app would also remove. It leaves by itself when idle.
/// </summary>
public static class DebloatHost
{
    public const string Command = "--debloat";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static async Task<int> RunAsync(string[] args, IDebloatChanger? changer = null, Func<bool>? isAdministrator = null, TimeSpan? idle = null)
    {
        if (args.Length < 2 || args[0] != Command) return 64;
        if (changer is null)
        {
            if (!OperatingSystem.IsWindows()) return 66;
            var system = new WindowsDebloatSystem(elevated: true);
            changer = new LocalDebloatChanger(system, new AppxRemover(system, new WindowsAppxStore(), new WindowsAppxOps()), new WindowsPlaybooks(), DebloatCatalog.Load());
        }
        isAdministrator ??= () => OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        using var pipe = await HelperPipe.TryConnectAsync(args[1]).ConfigureAwait(false);
        if (pipe is null) return 65;
        // The account that asked is the one whose name the pipe was made in. That is read from the pipe itself, so a request cannot claim to be from another account.
        var owner = OperatingSystem.IsWindows() ? PipeOwner(pipe) : null;
        var reader = new PipeLineReader(pipe);
        var writer = new StreamWriter(pipe) { AutoFlush = true };

        async Task Reply(DebloatOutcome reply)
        {
            try { await writer.WriteLineAsync(JsonSerializer.Serialize(reply, Json)).ConfigureAwait(false); }
            catch (IOException) { }
        }

        var admin = false;
        while (true)
        {
            string? line;
            using (var timeout = new CancellationTokenSource(idle ?? TimeSpan.FromMinutes(5)))
            {
                try { line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException) { return 0; }
            }
            if (line is null) return 0;
            DebloatMessage? message;
            try { message = JsonSerializer.Deserialize<DebloatMessage>(line, Json); }
            catch (JsonException) { message = null; }
            if (message is null) { await Reply(new(false, "That request was not understood.")).ConfigureAwait(false); continue; }

            switch (message.Op)
            {
                case "bye": return 0;
                case "hello": admin = isAdministrator(); await Reply(new(admin)).ConfigureAwait(false); break;
                case "run" when admin && message.Request is { } request:
                    if (owner is not null) request = request with { UserSid = owner };
                    DebloatOutcome outcome;
                    try { outcome = changer.Change(request); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or Win32Exception or JsonException or ArgumentException)
                    {
                        outcome = new(false, ex.Message);
                    }
                    await Reply(outcome).ConfigureAwait(false);
                    break;
                default: await Reply(new(false, "That request was not understood.")).ConfigureAwait(false); break;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? PipeOwner(NamedPipeClientStream pipe)
    {
        try
        {
            var sid = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return sid is not null && sid.IsAccountSid() ? sid.Value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }
}

/// <summary>The app side: starts the helper through the Windows permission prompt and sends it each request over a private pipe.</summary>
public sealed class DebloatSession(Func<string, Task> launch) : IDebloatChanger, IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    /// <summary>How long a helper that has connected may take to answer the first message. It answers at once; one that stays silent has gone wrong.</summary>
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(30);
    private static readonly string? CurrentSid = OperatingSystem.IsWindows() ? ReadCurrentSid() : null;
    private readonly object gate = new();
    private NamedPipeServerStream? pipe;
    private PipeLineReader? reader;
    private StreamWriter? writer;

    public bool IsOpen => pipe is { IsConnected: true };

    public static DebloatSession Elevated(string helperPath) => new(name => HelperPipe.LaunchElevated(helperPath, DebloatHost.Command, name));

    [SupportedOSPlatform("windows")]
    private static string? ReadCurrentSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value;
    }

    /// <summary>Asks for permission and connects. Throws <see cref="OperationCanceledException"/> if the person says no.</summary>
    /// <exception cref="IOException">The helper could not be started, or connected and then stopped or stayed silent.</exception>
    /// <exception cref="UnauthorizedAccessException">The helper is running without administrator rights.</exception>
    public async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        if (IsOpen) return;
        Close();
        var name = HelperPipe.NewName("debloat");
        var server = HelperPipe.CreateServer(name);
        try
        {
            var launched = Task.Run(() => launch(name), CancellationToken.None);
            var connecting = server.WaitForConnectionAsync(cancellationToken);
            if (await Task.WhenAny(connecting, launched).ConfigureAwait(false) != connecting)
            {
                await launched.ConfigureAwait(false);
                throw new IOException("The administrator helper stopped before it could connect.");
            }
            await connecting.ConfigureAwait(false);
            var input = new PipeLineReader(server);
            var output = new StreamWriter(server) { AutoFlush = true };
            await output.WriteLineAsync(JsonSerializer.Serialize(new DebloatMessage("hello"), Json)).ConfigureAwait(false);
            string? line;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(HelloTimeout);
                try { line = await input.ReadLineAsync(limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new IOException("The administrator helper did not answer."); }
            }
            DebloatOutcome? reply;
            try { reply = line is null ? null : JsonSerializer.Deserialize<DebloatOutcome>(line, Json); }
            catch (JsonException) { reply = null; }
            // An empty or unreadable answer means the helper stopped, not that permission was refused.
            if (reply is null) throw new IOException("The administrator helper stopped before it answered.");
            if (!reply.Ok) throw new UnauthorizedAccessException("The helper did not get administrator permission.");
            lock (gate) { pipe = server; reader = input; writer = output; }
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public DebloatOutcome Change(DebloatRequest request)
    {
        // The helper may be running as another administrator; the request says which account asked, so per-account checks look at the right profile.
        if (request.UserSid is null && CurrentSid is not null) request = request with { UserSid = CurrentSid };
        lock (gate)
        {
            if (!IsOpen || reader is null || writer is null) throw new InvalidOperationException("The administrator helper is not running.");
            DebloatOutcome? reply;
            try
            {
                writer.WriteLine(JsonSerializer.Serialize(new DebloatMessage("run", request), Json));
                reply = JsonSerializer.Deserialize<DebloatOutcome>(reader.ReadLine() ?? "", Json);
            }
            catch (Exception ex) when (ex is IOException or JsonException or ObjectDisposedException)
            {
                CloseCore();
                throw new IOException("The administrator helper stopped. Try again.");
            }
            if (reply is null) { CloseCore(); throw new IOException("The administrator helper stopped. Try again."); }
            return reply;
        }
    }

    public void Close() { lock (gate) CloseCore(); }

    private void CloseCore()
    {
        try { writer?.WriteLine(JsonSerializer.Serialize(new DebloatMessage("bye"), Json)); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        try { pipe?.Dispose(); } catch (IOException) { }
        pipe = null; reader = null; writer = null;
    }

    public void Dispose() => Close();
}
