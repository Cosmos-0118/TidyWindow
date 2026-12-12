using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>One line sent to the long-running search helper.</summary>
/// <param name="Op">status (is the index ready, and what is it), search, or touch (count that file as opened in Everything's run history).</param>
public sealed record ScoutWorkerRequest(int Id, string Op, ScoutRequest? Request = null, bool Fuzzy = false, string? Path = null);
/// <summary>One line the helper answers with.</summary>
public sealed record ScoutWorkerReply(int Id, ScoutReply Reply);

/// <summary>Talks to the helper process that owns the native Everything SDK, so a native failure can never take the app down.</summary>
public interface IScoutWorker : IDisposable
{
    /// <summary>Whether a separate, slower search for near matches can be requested.</summary>
    bool SupportsFuzzy { get; }
    /// <summary>A null request asks whether the index is ready.</summary>
    Task<ScoutReply> QueryAsync(ScoutRequest? request, bool fuzzy, CancellationToken token);
    /// <summary>Best effort: tells Everything this file was opened, so it ranks higher next time. Never throws.</summary>
    Task TouchAsync(string fullPath, CancellationToken token) => Task.CompletedTask;
}

public static class ScoutWorkerErrors
{
    /// <summary>Turns a helper that would not start or stopped early into a message that says what to do.</summary>
    public static string Describe(int exitCode, string? detail)
    {
        detail = detail?.Trim() ?? "";
        if (exitCode == 150 || detail.Contains("You must install", StringComparison.OrdinalIgnoreCase) || detail.Contains("framework", StringComparison.OrdinalIgnoreCase) && detail.Contains(".NET", StringComparison.OrdinalIgnoreCase))
            return "The search helper could not start because the .NET runtime it needs was not found. Reinstall TidyWindow, or choose a folder to search directly.";
        if (detail.Contains("Everything64.dll", StringComparison.OrdinalIgnoreCase) && detail.Contains("load", StringComparison.OrdinalIgnoreCase))
            return "The search helper could not load the Everything library it ships with. Reinstall TidyWindow, or choose a folder to search directly.";
        return $"The index worker stopped unexpectedly (code {exitCode}). Folder search is still available.";
    }
}

/// <summary>Starts the helper once per request. Simple and stateless; every search pays process start-up, so it is the fallback.</summary>
public sealed class OneShotScoutWorker(ICommandRunner runner, string hostPath) : IScoutWorker
{
    public bool SupportsFuzzy => false;

    public async Task<ScoutReply> QueryAsync(ScoutRequest? request, bool fuzzy, CancellationToken token)
    {
        if (!File.Exists(hostPath)) return new(false, [], Error: "The search worker is unavailable. Rebuild TidyWindow.");
        var argument = request is null ? "--status" : Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));
        try
        {
            var result = await runner.RunAsync(new(hostPath, [argument], TimeSpan.FromSeconds(request is null ? 3 : 10)), token).ConfigureAwait(false);
            if (result.ExitCode != 0) return new(false, [], Error: ScoutWorkerErrors.Describe(result.ExitCode, result.Error + " " + result.Output));
            return JsonSerializer.Deserialize<ScoutReply>(result.Output.Trim()) ?? new(false, [], Error: "The index worker returned no result.");
        }
        catch (TimeoutException) { return new(false, [], Error: "The local file index took too long to respond. Try a more specific name or refresh instant search."); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(false, [], Error: ex.Message); }
    }

    public async Task TouchAsync(string fullPath, CancellationToken token)
    {
        if (!File.Exists(hostPath)) return;
        try { await runner.RunAsync(new(hostPath, ["--touch", fullPath], TimeSpan.FromSeconds(3)), token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    public void Dispose() { }
}

/// <summary>
/// Keeps one helper alive and sends it a line per request, so a search costs the query itself (milliseconds) instead of a
/// process start (about 150 ms). A helper that crashes or stalls is replaced on the next request, and a request that
/// reached a crashing helper is retried once on a fresh one.
/// </summary>
/// <param name="processes">Counts the helper while it runs, so closing the app waits for it to be gone and release its files. The app-wide count unless a test supplies its own.</param>
public sealed class PersistentScoutWorker(string hostPath, bool killOnCancel = false, TimeSpan? statusLimit = null, ChildProcessTracker? processes = null) : IScoutWorker
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan DefaultStatusLimit = TimeSpan.FromSeconds(3), SearchLimit = TimeSpan.FromSeconds(10), FuzzyLimit = TimeSpan.FromSeconds(20);
    // Never disposed: a request that is still waiting its turn or finishing when the window closes must be able to release it. It holds no handle of its own unless
    // its wait handle is asked for, which nothing does, so there is nothing to give back.
    private readonly SemaphoreSlim gate = new(1, 1);
    // "session" and "disposed" change together: a helper that finishes starting after the worker was disposed must be ended, not kept.
    private readonly object sessionGate = new();
    private readonly ChildProcessTracker tracker = processes ?? ChildProcesses.Shared;
    private Session? session;
    private int nextId;
    private bool disposed;

    public bool SupportsFuzzy => true;

    private bool IsDisposed { get { lock (sessionGate) return disposed; } }

    /// <summary>The running helper, or a fresh one. A helper that was started while the worker was being disposed is ended on the spot.</summary>
    /// <exception cref="ObjectDisposedException">The worker was disposed.</exception>
    private async Task<Session> CurrentAsync(CancellationToken token)
    {
        Session? stale;
        lock (sessionGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session is { Alive: true } alive) return alive;
            stale = session; session = null;
        }
        stale?.Kill();
        var started = await Task.Run(() => Session.Start(hostPath, Json, tracker), CancellationToken.None).ConfigureAwait(false);
        bool lost;
        lock (sessionGate)
        {
            lost = disposed;
            // A helper that did not start has nothing to keep; the next request tries again.
            if (!lost && started.StartError is null) session = started;
        }
        if (lost) { started.Kill(); throw new ObjectDisposedException(nameof(PersistentScoutWorker)); }
        token.ThrowIfCancellationRequested();
        return started;
    }

    public async Task<ScoutReply> QueryAsync(ScoutRequest? request, bool fuzzy, CancellationToken token)
    {
        if (!File.Exists(hostPath)) return new(false, [], Error: "The search worker is unavailable. Rebuild TidyWindow.");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string failure = "The index worker did not answer.";
            for (var attempt = 0; attempt < 2; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var current = await CurrentAsync(token).ConfigureAwait(false);
                if (current.StartError is { } startError) return new(false, [], Error: startError);
                var id = ++nextId;
                // A request that is given up on is let go before the helper is, so ending the helper has nothing left to fail and nobody is left holding an unobserved fault.
                using var pending = current.Expect(id);
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(request is null ? statusLimit ?? DefaultStatusLimit : fuzzy ? FuzzyLimit : SearchLimit);
                    await current.SendAsync(new ScoutWorkerRequest(id, request is null ? "status" : "search", request, fuzzy), limit.Token).ConfigureAwait(false);
                    return await pending.Task.WaitAsync(limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    pending.Dispose();
                    // Stale searches while typing: let a quick one finish and ignore its answer; stop a slow one outright.
                    if (killOnCancel) Drop(current);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    pending.Dispose();
                    Drop(current);
                    return new(false, [], Error: "The local file index took too long to respond. Try a more specific name or refresh instant search.");
                }
                catch (ScoutWorkerExited exited)
                {
                    pending.Dispose();
                    Drop(current);
                    failure = ScoutWorkerErrors.Describe(exited.ExitCode, exited.Detail);
                    // A helper that died before ever answering may just have been unlucky; one fresh start is cheap. A helper that cannot start at all is reported at once.
                    if (current.AnsweredAny || exited.ExitCode == 150) break;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    pending.Dispose();
                    Drop(current);
                    failure = "The index worker closed unexpectedly. Folder search is still available.";
                }
            }
            return new(false, [], Error: failure);
        }
        // The window can close while a search is waiting its turn or finishing; the gate is never disposed, so this always has something to release.
        finally { gate.Release(); }
    }

    public async Task TouchAsync(string fullPath, CancellationToken token)
    {
        if (IsDisposed || !File.Exists(hostPath)) return;
        try
        {
            // A search in flight has the helper; opening a file never waits long for it, and never starts a helper of its own.
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false)) return;
            try
            {
                Session? running; lock (sessionGate) running = disposed ? null : session;
                if (running is not { Alive: true } current) return;
                var id = ++nextId;
                using var pending = current.Expect(id);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(2));
                await current.SendAsync(new ScoutWorkerRequest(id, "touch", Path: fullPath), limit.Token).ConfigureAwait(false);
                await pending.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException or ScoutWorkerExited) { }
    }

    private void Drop(Session dead)
    {
        lock (sessionGate) { if (ReferenceEquals(session, dead)) session = null; }
        dead.Kill();
    }

    /// <summary>Ends the helper and waits, briefly, for it to be gone, so its files (the worker program and the Everything library) are no longer locked when this returns.</summary>
    public void Dispose()
    {
        Session? last;
        lock (sessionGate) { disposed = true; last = session; session = null; }
        // A helper that is still starting is ended by CurrentAsync as soon as it is up.
        last?.Kill();
    }

    private sealed class ScoutWorkerExited(int exitCode, string detail) : Exception("The index worker exited.")
    {
        public int ExitCode { get; } = exitCode;
        public string Detail { get; } = detail;
    }

    private sealed class Session
    {
        private readonly Process process;
        private readonly StreamWriter input;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<ScoutReply>> pending = new();
        private readonly StringBuilder errors = new();
        // How the helper ended, read once: every request that was waiting is told the same thing, and the process is not asked again after it is disposed.
        private readonly object exitGate = new();
        private (int Code, string Detail)? exitInfo;
        private readonly JsonSerializerOptions json;
        private volatile bool answered, exited;
        // Held from before the helper starts until it has really ended, so closing the app waits for it to let go of its files. Released once, by whichever of the
        // reader (the helper ended by itself) and Kill (it was ended) sees it gone first.
        private IDisposable? lease;
        private int killed;

        public string? StartError { get; private init; }
        public bool Alive => StartError is null && !exited;
        public bool AnsweredAny => answered;

        private Session(Process process, JsonSerializerOptions json, IDisposable lease)
        {
            this.process = process; this.json = json; this.lease = lease;
            input = process.StandardInput;
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (errors) { errors.AppendLine(e.Data); if (errors.Length > 2000) errors.Remove(0, errors.Length - 2000); } };
            process.BeginErrorReadLine();
            _ = Task.Run(ReadAsync);
        }

        private Session(string error) { process = null!; input = null!; json = null!; StartError = error; }

        public static Session Start(string hostPath, JsonSerializerOptions json, ChildProcessTracker tracker)
        {
            var start = new ProcessStartInfo(hostPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(hostPath) ?? ""
            };
            start.ArgumentList.Add("--serve");
            // The helper watches this process itself, so it ends even when something else it was started beside holds the other end of its input open.
            start.ArgumentList.Add("--parent-pid");
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var lease = tracker.Begin();
            Process? started = null;
            try
            {
                started = Process.Start(start) ?? throw new InvalidOperationException("The index worker could not be started.");
                // Ends with this process whatever happens to it: a crash must not leave the helper holding the Everything library open.
                ProcessJob.TryAttach(started);
                return new Session(started, json, lease);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                try { if (started is { HasExited: false }) started.Kill(entireProcessTree: true); } catch (Exception inner) when (inner is InvalidOperationException or Win32Exception) { }
                started?.Dispose();
                lease.Dispose();
                return new Session("The index worker could not be started. " + ex.Message);
            }
        }

        /// <summary>A request waiting for its answer. Disposing it gives the request up: it is forgotten, and whatever would later have failed it is observed instead of left to the finalizer.</summary>
        public readonly struct PendingRequest(Session session, int id, TaskCompletionSource<ScoutReply> source) : IDisposable
        {
            public Task<ScoutReply> Task => source.Task;

            public void Dispose()
            {
                session.pending.TryRemove(id, out _);
                // Wins against a failure that has not been recorded yet; a failure that already won is observed next. Either way nothing is left unobserved.
                source.TrySetCanceled();
                if (source.Task.IsFaulted) _ = source.Task.Exception;
            }
        }

        public PendingRequest Expect(int id)
        {
            var source = new TaskCompletionSource<ScoutReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = source;
            // A process that already ended answers nothing; fail now rather than waiting out the timeout. Checked after the entry is in place, so one that
            // raced with the helper ending is failed by whichever side sees the other.
            if (exited) FailPending();
            return new PendingRequest(this, id, source);
        }

        /// <summary>Writes one request, for at most as long as <paramref name="token"/> allows: a helper that stopped reading must not hold the caller for good.</summary>
        public Task SendAsync(ScoutWorkerRequest request, CancellationToken token) => WriteAsync(request).ObserveFaults().WaitAsync(token);

        private async Task WriteAsync(ScoutWorkerRequest request)
        {
            await input.WriteLineAsync(JsonSerializer.Serialize(request, json)).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
        }

        private async Task ReadAsync()
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    ScoutWorkerReply? reply;
                    try { reply = JsonSerializer.Deserialize<ScoutWorkerReply>(line, json); }
                    catch (JsonException) { lock (errors) errors.AppendLine(line); continue; }
                    if (reply is null) continue;
                    answered = true;
                    if (pending.TryRemove(reply.Id, out var source)) source.TrySetResult(reply.Reply);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            exited = true;
            // The output closing normally means the helper ended; the lease is let go only once it really has.
            if (WaitForExit()) ReleaseLease();
            FailPending();
        }

        /// <summary>Waits a moment for the helper to end. True when it has. A helper that was already disposed counts as ended: Kill only disposes one it has seen end.</summary>
        private bool WaitForExit()
        {
            try { return process.WaitForExit(2000) || process.HasExited; }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException) { return true; }
        }

        private void ReleaseLease() => Interlocked.Exchange(ref lease, null)?.Dispose();

        /// <summary>Tells every request still waiting that the helper is gone. Each is taken out as it is failed, so none is failed twice.</summary>
        private void FailPending(bool wait = true)
        {
            foreach (var id in pending.Keys)
                if (pending.TryRemove(id, out var source)) source.TrySetException(ExitInfo(wait));
        }

        /// <summary>How the helper ended. Asked once, waiting a moment for it to be gone; every later call gets the same answer.</summary>
        private ScoutWorkerExited ExitInfo(bool wait)
        {
            lock (exitGate)
            {
                if (exitInfo is not { } info)
                {
                    int code;
                    try { if (wait) process.WaitForExit(2000); code = process.HasExited ? process.ExitCode : -1; }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException) { code = -1; }
                    string detail; lock (errors) detail = errors.ToString();
                    exitInfo = info = (code, detail);
                }
                return new ScoutWorkerExited(info.Code, info.Detail);
            }
        }

        /// <summary>
        /// Ends the helper and waits, briefly, for it to be gone: until it is, its program file and the Everything library it loaded stay locked, which would
        /// stop an update from replacing them. Closing its input comes first, because that is how a well-behaved helper is asked to leave.
        /// </summary>
        public void Kill()
        {
            exited = true;
            if (StartError is not null || Interlocked.Exchange(ref killed, 1) == 1) return;
            try { input.Close(); } catch { /* The helper may already be gone, and with it the pipe. */ }
            var gone = false;
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                gone = process.WaitForExit(2000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { gone = true; }
            // Whoever is still waiting hears how it ended now, before the process object is disposed, and without waiting for its output to close.
            if (gone) ExitInfo(wait: false);
            FailPending(wait: false);
            // A helper that did not end in time keeps its lease and its process object; the reader lets both go when its output finally closes.
            if (!gone) return;
            try { process.Dispose(); } catch (InvalidOperationException) { }
            ReleaseLease();
        }
    }
}
