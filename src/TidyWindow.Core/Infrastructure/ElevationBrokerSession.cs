using System.IO.Pipes;
using System.Text.Json;

namespace TidyWindow.Next.Core;

public enum ElevationBrokerState { Inactive, Starting, Active, Declined, Failed }

/// <summary>
/// The app side of "elevate once at launch": asks Windows for administrator permission one time, for <see cref="ElevationBrokerHost"/>, and from then on starts each tool's administrator
/// helper through it, so nothing asks again while the session is open. While the broker is not running (the setting is off, the prompt was declined, it stopped) every launch simply goes
/// the usual way and asks Windows for that tool alone, so a tool never depends on the broker being there.
/// </summary>
public sealed class ElevationBrokerSession : IDisposable
{
    /// <summary>How long the broker may take to say it started (or could not start) a helper. It does that at once; silence means it is stuck.</summary>
    public static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<string, string[], Task> launchFallback;
    private readonly TimeSpan helloTimeout, startTimeout;
    private readonly object gate = new();
    private ElevationBrokerState state = ElevationBrokerState.Inactive;
    private string lastError = "";
    private Task<bool>? opening;
    private CancellationTokenSource? openStop;
    private Connection? current;
    private bool disposed;

    /// <param name="launchFallback">Starts a helper through the Windows permission prompt, and the task ends when it does. It starts the broker too, as <c>--broker</c> and the pipe name.</param>
    /// <param name="helloTimeout">How long the broker, once connected, may take to answer the greeting.</param>
    /// <param name="startTimeout">How long the broker may take to answer a request to start a helper.</param>
    public ElevationBrokerSession(Func<string, string[], Task> launchFallback, TimeSpan? helloTimeout = null, TimeSpan? startTimeout = null)
    {
        this.launchFallback = launchFallback;
        this.helloTimeout = helloTimeout ?? HelperChannel.DefaultHelloTimeout;
        this.startTimeout = startTimeout ?? DefaultStartTimeout;
    }

    /// <summary>The real thing: <paramref name="helperPath"/> is <c>TidyWindow.CleanHost.exe</c>, started through the Windows permission prompt.</summary>
    public static ElevationBrokerSession ForHelper(string helperPath) => new((command, arguments) => HelperPipe.LaunchElevated(helperPath, command, arguments));

    public ElevationBrokerState State { get { lock (gate) return state; } }

    /// <summary>True while the broker is running and connected, so launches go through it.</summary>
    public bool IsOpen { get { lock (gate) return state == ElevationBrokerState.Active && current is { Pipe.IsConnected: true }; } }

    /// <summary>Plain words about why the broker could not start; empty when it did, was declined, or was never asked.</summary>
    public string LastError { get { lock (gate) return lastError; } }

    /// <summary>Raised, on whichever thread made the change, whenever <see cref="State"/> changes.</summary>
    public event Action? StateChanged;

    /// <summary>
    /// Asks for permission and connects. True when the broker is running. False (never an exception) when the person declined the prompt (<see cref="ElevationBrokerState.Declined"/>), it
    /// could not start (<see cref="ElevationBrokerState.Failed"/>), or the session was closed meanwhile. Calls made while one is already waiting for the prompt share it, so only one prompt is ever open.
    /// </summary>
    public Task<bool> OpenAsync(CancellationToken cancellationToken = default)
    {
        Task<bool> task;
        var started = false;
        lock (gate)
        {
            if (disposed) return Task.FromResult(false);
            if (state == ElevationBrokerState.Active) return Task.FromResult(true);
            if (opening is { } running) task = running;
            else
            {
                state = ElevationBrokerState.Starting;
                lastError = "";
                var stop = new CancellationTokenSource();
                openStop = stop;
                // Starting an elevated process waits for the permission prompt, so it never runs on the caller's thread.
                opening = task = Task.Run(() => OpenCoreAsync(stop), CancellationToken.None);
                started = true;
            }
        }
        if (started) RaiseStateChanged();
        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    private async Task<bool> OpenCoreAsync(CancellationTokenSource stop)
    {
        NamedPipeServerStream? server = null;
        try
        {
            var name = HelperPipe.NewName("broker");
            server = HelperPipe.CreateServer(name);
            var launched = Task.Run(() => launchFallback(ElevationBrokerHost.Command, [name]), CancellationToken.None);
            if (!await HelperPipe.ConnectedFirstAsync(server, launched, stop.Token).ConfigureAwait(false))
            {
                if (HelperPipe.WasDeclined(launched)) return Finish(stop, ElevationBrokerState.Declined, "", server);
                await launched.ConfigureAwait(false);
                throw new IOException("The administrator helper stopped before it could connect.");
            }
            var input = new PipeLineReader(server);
            var output = new StreamWriter(server) { AutoFlush = true };
            string? line;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                limit.CancelAfter(helloTimeout);
                try
                {
                    await output.WriteLineAsync(Serialize(new("hello"))).ObserveFaults().WaitAsync(limit.Token).ConfigureAwait(false);
                    line = await input.ReadLineAsync(limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new IOException("The administrator helper did not answer."); }
            }
            if (line is null || Deserialize(line)?.Type != "ok") throw new IOException("The administrator helper stopped before it answered.");

            var connection = new Connection(server, input, output);
            bool closed;
            lock (gate)
            {
                closed = disposed || stop.IsCancellationRequested || !ReferenceEquals(openStop, stop);
                if (!closed)
                {
                    current = connection;
                    state = ElevationBrokerState.Active;
                    lastError = "";
                    opening = null;
                    openStop = null;
                }
            }
            if (closed) return Finish(stop, ElevationBrokerState.Inactive, "", server);
            _ = ReadLoopAsync(connection);
            RaiseStateChanged();
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Finish(stop, ElevationBrokerState.Inactive, "", server); }
        // A launcher that reports the person's "no" as a cancellation reaches here when it is not already seen as declined above.
        catch (OperationCanceledException) { return Finish(stop, ElevationBrokerState.Declined, "", server); }
        catch (Exception ex) { return Finish(stop, ElevationBrokerState.Failed, ex is IOException or UnauthorizedAccessException or InvalidOperationException ? ex.Message : "The administrator helper could not be started.", server); }
        finally { stop.Dispose(); }
    }

    /// <summary>Ends an attempt that did not produce a broker: records why, lets go of the pipe, and tells listeners. Always false.</summary>
    private bool Finish(CancellationTokenSource stop, ElevationBrokerState result, string error, IDisposable? server)
    {
        try { server?.Dispose(); } catch (IOException) { }
        var changed = false;
        lock (gate)
        {
            if (ReferenceEquals(openStop, stop))
            {
                state = result;
                lastError = error;
                opening = null;
                openStop = null;
                changed = true;
            }
        }
        if (changed) RaiseStateChanged();
        return false;
    }

    /// <summary>
    /// Starts a helper with administrator rights and completes when it ends, like <see cref="HelperPipe.LaunchElevated"/>, so it can stand in for it anywhere. Through the broker nothing
    /// is asked; without it this is that same call. Waits for a prompt that is still open first, so two prompts are never open at once.
    /// </summary>
    /// <exception cref="IOException">The broker refused the request or could not start the helper.</exception>
    public async Task Launch(string command, params string[] arguments)
    {
        Task<bool>? waiting;
        lock (gate) waiting = state == ElevationBrokerState.Starting ? opening : null;
        if (waiting is not null)
        {
            try { await waiting.ConfigureAwait(false); }
            catch (Exception) { }
        }

        var connection = ActiveConnection();
        if (connection is null) { await launchFallback(command, arguments).ConfigureAwait(false); return; }

        // Counted until the helper has really ended, so closing the app waits for it instead of leaving it behind.
        using var lease = ChildProcesses.Begin();
        var id = Guid.NewGuid().ToString("N");
        var request = new Pending();
        (Reply Kind, string? Error) reply;
        if (!connection.TryAdd(id, request)) reply = (Reply.Broken, null);
        else
        {
            try
            {
                await WriteAsync(connection, new("launch", id, command, arguments), startTimeout).ConfigureAwait(false);
                reply = await request.Started.Task.WaitAsync(startTimeout).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { reply = (Reply.Broken, null); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // A broker that has stopped answering is let go; this request is not repeated, since it may have started.
                connection.Remove(id);
                End(connection);
                throw new IOException("The administrator session did not answer in time, so it was closed. Try again.");
            }
        }
        switch (reply.Kind)
        {
            case Reply.Broken:
                connection.Remove(id);
                await launchFallback(command, arguments).ConfigureAwait(false);
                return;
            case Reply.Failed:
                connection.Remove(id);
                throw new IOException(string.IsNullOrWhiteSpace(reply.Error) ? "The administrator session could not start that tool." : reply.Error);
        }
        await request.Exited.Task.ConfigureAwait(false);
    }

    private Connection? ActiveConnection()
    {
        lock (gate) return state == ElevationBrokerState.Active && current is { Pipe.IsConnected: true } active ? active : null;
    }

    /// <summary>Says goodbye and lets go of the broker. Helpers it started keep running until they finish. Safe to call at any time, more than once, from any thread.</summary>
    public void Close()
    {
        Connection? connection; CancellationTokenSource? stopOpening;
        var cleared = false;
        lock (gate)
        {
            connection = current;
            stopOpening = state == ElevationBrokerState.Starting ? openStop : null;
            if (connection is null && state is ElevationBrokerState.Declined or ElevationBrokerState.Failed)
            {
                state = ElevationBrokerState.Inactive;
                lastError = "";
                cleared = true;
            }
        }
        try { stopOpening?.Cancel(); } catch (ObjectDisposedException) { }
        if (cleared) RaiseStateChanged();
        if (connection is null) return;
        SayBye(connection);
        End(connection);
    }

    public void Dispose()
    {
        lock (gate) disposed = true;
        Close();
    }

    private async Task ReadLoopAsync(Connection connection)
    {
        try
        {
            while (await connection.Reader.ReadLineAsync(connection.Stop.Token).ConfigureAwait(false) is { } line)
            {
                var message = Deserialize(line);
                if (message?.Id is not { } id) continue;
                var request = connection.Find(id);
                switch (message.Type)
                {
                    case "started":
                        request?.Started.TrySetResult((Reply.Started, null));
                        break;
                    case "failed":
                        connection.Remove(id);
                        request?.Started.TrySetResult((Reply.Failed, message.Error));
                        request?.Exited.TrySetResult();
                        break;
                    case "exited":
                        connection.Remove(id);
                        request?.Started.TrySetResult((Reply.Started, null));
                        request?.Exited.TrySetResult();
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { End(connection); }
    }

    /// <summary>
    /// The broker is gone, closed or not: whoever waits for it is released at once (a launch still waiting to hear it started falls back to the usual prompt; one whose helper was
    /// running is told it ended, which releases its lease), the pipe is closed, and the session is inactive. Runs once however many paths get here.
    /// </summary>
    private void End(Connection connection)
    {
        var open = connection.Finish();
        if (open is null) return;
        var changed = false;
        lock (gate)
        {
            if (ReferenceEquals(current, connection))
            {
                current = null;
                if (state == ElevationBrokerState.Active) { state = ElevationBrokerState.Inactive; changed = true; }
            }
        }
        try { connection.Stop.Cancel(); } catch (ObjectDisposedException) { }
        try { connection.Pipe.Dispose(); } catch (IOException) { }
        foreach (var request in open)
        {
            request.Started.TrySetResult((Reply.Broken, null));
            request.Exited.TrySetResult();
        }
        if (changed) RaiseStateChanged();
    }

    private static async Task WriteAsync(Connection connection, BrokerMessage message, TimeSpan limit)
    {
        var line = Serialize(message);
        using var timeout = new CancellationTokenSource(limit);
        // Replies and launches come from different threads; one line at a time keeps them from mixing.
        await connection.WriteGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try { await connection.Writer.WriteLineAsync(line).ObserveFaults().WaitAsync(timeout.Token).ConfigureAwait(false); }
        finally { connection.WriteGate.Release(); }
    }

    private static void SayBye(Connection connection)
    {
        try
        {
            if (!connection.WriteGate.Wait(HelperChannel.ByeTimeout)) return;
            try { connection.Writer.WriteLineAsync(Serialize(new("bye"))).ObserveFaults().Wait(HelperChannel.ByeTimeout); }
            finally { connection.WriteGate.Release(); }
        }
        catch (Exception ex) when (ex is AggregateException or IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    private static string Serialize(BrokerMessage message) => JsonSerializer.Serialize(message, ElevationBrokerHost.Json);

    private static BrokerMessage? Deserialize(string line)
    {
        try { return JsonSerializer.Deserialize<BrokerMessage>(line, ElevationBrokerHost.Json); }
        catch (JsonException) { return null; }
    }

    private enum Reply { Started, Failed, Broken }

    /// <summary>One helper the broker was asked to start: first whether it did, then, when it ends, that it did.</summary>
    private sealed class Pending
    {
        public readonly TaskCompletionSource<(Reply Kind, string? Error)> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Connection(NamedPipeServerStream pipe, PipeLineReader reader, StreamWriter writer)
    {
        private readonly Dictionary<string, Pending> requests = new();
        private bool ended;

        public NamedPipeServerStream Pipe => pipe;
        public PipeLineReader Reader => reader;
        public StreamWriter Writer => writer;
        public readonly SemaphoreSlim WriteGate = new(1, 1);
        public readonly CancellationTokenSource Stop = new();

        public bool TryAdd(string id, Pending request)
        {
            lock (requests)
            {
                if (ended) return false;
                requests[id] = request;
                return true;
            }
        }

        public Pending? Find(string id) { lock (requests) return requests.GetValueOrDefault(id); }

        public void Remove(string id) { lock (requests) requests.Remove(id); }

        /// <summary>Marks the connection ended and hands back what was still waiting; null when it had already ended.</summary>
        public Pending[]? Finish()
        {
            lock (requests)
            {
                if (ended) return null;
                ended = true;
                var open = requests.Values.ToArray();
                requests.Clear();
                return open;
            }
        }
    }
}
