using System.IO.Pipes;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>What an app-side session says when something goes wrong, so each page keeps its own words for it.</summary>
/// <param name="NotRunning">The helper was never opened, or has been closed.</param>
/// <param name="Stopped">The helper ended, or closed the pipe, while a request was in flight.</param>
/// <param name="TimedOut">The helper stayed quiet for longer than the request may take and was let go.</param>
internal sealed record HelperWording(
    string NotRunning = "The administrator helper is not running.",
    string Stopped = "The administrator helper stopped. Try again.",
    string TimedOut = "The administrator helper did not answer in time, so it was closed. Try again.")
{
    public LocalizableText NotRunningKey { get; init; } = LocalizableText.Get("helper.not_running");
    public LocalizableText StoppedKey { get; init; } = LocalizableText.Get("helper.stopped");
    public LocalizableText TimedOutKey { get; init; } = LocalizableText.Get("helper.timed_out");
}

/// <summary>
/// The app side of a one-request-at-a-time conversation with an administrator helper over its private pipe: the part every page's session shares. One request goes
/// through <c>gate</c> at a time. The pipe itself sits behind <c>state</c>, which is never held while waiting on the pipe, so closing the channel never waits behind a
/// request that is still in flight: it cuts that request off, and the request fails with "stopped". Every wait on the helper has a limit, so a helper that hangs can
/// hold up neither a worker thread nor the app closing.
/// </summary>
internal sealed class HelperChannel(string bye, TimeSpan? helloTimeout = null)
{
    /// <summary>How long a helper that has connected may take to answer the first message. It answers at once; one that stays silent has gone wrong.</summary>
    public static readonly TimeSpan DefaultHelloTimeout = TimeSpan.FromSeconds(30);
    /// <summary>How long saying goodbye may take. A helper that has stopped reading is let go either way, and closing the pipe ends the write.</summary>
    public static readonly TimeSpan ByeTimeout = TimeSpan.FromMilliseconds(500);

    private readonly TimeSpan hello = helloTimeout ?? DefaultHelloTimeout;
    private readonly object gate = new(), state = new();
    private NamedPipeServerStream? pipe;
    private PipeLineReader? reader;
    private StreamWriter? writer;
    private CancellationTokenSource? waiting;
    private bool interrupted;

    public bool IsOpen { get { lock (state) return pipe is { IsConnected: true }; } }

    /// <summary>Asks for permission and connects, then greets the helper. <paramref name="accept"/> reads its answer and throws when it is not the one wanted.</summary>
    /// <param name="greeting">The first line sent to the helper.</param>
    /// <exception cref="OperationCanceledException">The person declined the permission prompt, or the caller cancelled.</exception>
    /// <exception cref="IOException">The helper could not be started, or connected and then stopped or stayed silent.</exception>
    public async Task OpenAsync(string area, Func<string, Task> launch, string greeting, Action<string> accept, CancellationToken cancellationToken)
    {
        if (IsOpen) return;
        Close();
        var name = HelperPipe.NewName(area);
        var server = HelperPipe.CreateServer(name);
        try
        {
            // Starting an elevated process waits for the permission prompt, so it never runs on the caller's thread and has no timer of its own.
            var launched = Task.Run(() => launch(name), CancellationToken.None);
            if (!await HelperPipe.ConnectedFirstAsync(server, launched, cancellationToken).ConfigureAwait(false))
            {
                await launched.ConfigureAwait(false);
                throw new IOException("The administrator helper stopped before it could connect.");
            }
            var input = new PipeLineReader(server);
            var output = new StreamWriter(server) { AutoFlush = true };
            string? line;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(hello);
                try
                {
                    await output.WriteLineAsync(greeting).ObserveFaults().WaitAsync(limit.Token).ConfigureAwait(false);
                    line = await input.ReadLineAsync(limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new IOException("The administrator helper did not answer."); }
            }
            // An empty or unreadable answer means the helper stopped, not that permission was refused.
            if (line is null) throw new IOException("The administrator helper stopped before it answered.");
            try { accept(line); }
            catch (JsonException) { throw new IOException("The administrator helper sent something unreadable."); }
            lock (state) { pipe = server; reader = input; writer = output; interrupted = false; }
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    /// <summary>Sends one request and waits for its answer, for at most <paramref name="timeout"/>.</summary>
    /// <param name="parse">Reads the answer line; a line it cannot read counts as the helper having stopped.</param>
    /// <exception cref="InvalidOperationException">The helper is not running.</exception>
    /// <exception cref="IOException">The helper stopped, did not answer in time and was let go, or the channel was closed meanwhile.</exception>
    public T Exchange<T>(string request, Func<string, T?> parse, TimeSpan timeout, HelperWording words) where T : class => Converse(request, parse, timeout, words, streamed: false);

    /// <summary>
    /// Sends one request that is answered over time: every line goes to <paramref name="parse"/>, which returns null for a line that only reports progress and the answer for the last one.
    /// <paramref name="quiet"/> is how long the helper may say nothing between lines, so a long job that keeps reporting can run for as long as it needs.
    /// </summary>
    public T Stream<T>(string request, Func<string, T?> parse, TimeSpan quiet, HelperWording words) where T : class => Converse(request, parse, quiet, words, streamed: true);

    private T Converse<T>(string request, Func<string, T?> parse, TimeSpan timeout, HelperWording words, bool streamed) where T : class
    {
        lock (gate)
        {
            NamedPipeServerStream current; PipeLineReader input; StreamWriter output;
            using var limit = new CancellationTokenSource(timeout);
            lock (state)
            {
                if (pipe is not { IsConnected: true } || reader is null || writer is null) throw LocalizableText.Attach(new InvalidOperationException(words.NotRunning), words.NotRunningKey);
                (current, input, output) = (pipe, reader, writer);
                waiting = limit; interrupted = false;
            }
            T? reply;
            try
            {
                // The pipe only takes a line once the helper reads it, so the write is bounded by the same clock as the reply.
                output.WriteLineAsync(request).ObserveFaults().WaitAsync(limit.Token).GetAwaiter().GetResult();
                while (true)
                {
                    var line = input.ReadLineAsync(limit.Token).GetAwaiter().GetResult();
                    reply = line is null ? null : parse(line);
                    if (reply is not null || line is null || !streamed) break;
                    limit.CancelAfter(timeout);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException or ObjectDisposedException)
            {
                bool timedOut;
                lock (state) timedOut = limit.IsCancellationRequested && !interrupted;
                Drop(current);
                throw LocalizableText.Attach(new IOException(timedOut ? words.TimedOut : words.Stopped), timedOut ? words.TimedOutKey : words.StoppedKey);
            }
            finally { lock (state) if (waiting == limit) waiting = null; }
            if (reply is null) { Drop(current); throw LocalizableText.Attach(new IOException(words.Stopped), words.StoppedKey); }
            return reply;
        }
    }

    /// <summary>Lets go of a pipe whose helper stopped, or stopped answering. Closing the pipe is what ends the helper: its next read finds the pipe gone.</summary>
    private void Drop(NamedPipeServerStream current)
    {
        lock (state) if (ReferenceEquals(pipe, current)) { pipe = null; reader = null; writer = null; }
        try { current.Dispose(); } catch (IOException) { }
    }

    /// <summary>
    /// Ends the conversation only when no request is in flight, and says goodbye to the helper in the proper way. False when a request is running, which is left alone.
    /// For letting go of a helper that is merely being kept open (before an update starts, say).
    /// </summary>
    public bool CloseIfIdle()
    {
        if (!Monitor.TryEnter(gate)) return false;
        try { Close(); return true; }
        finally { Monitor.Exit(gate); }
    }

    /// <summary>Ends the conversation without waiting for the helper or for a request in flight. That request fails with "stopped".</summary>
    public void Close()
    {
        NamedPipeServerStream? current; StreamWriter? output; bool busy;
        lock (state)
        {
            current = pipe; output = writer;
            pipe = null; reader = null; writer = null;
            busy = waiting is not null;
            if (waiting is { } pending) { interrupted = true; pending.Cancel(); }
        }
        if (current is null) return;
        // A helper that is between requests is told to leave. One busy with a request is not reading, so it is simply cut off.
        if (!busy) SayBye(output, bye);
        try { current.Dispose(); } catch (IOException) { }
    }

    /// <summary>
    /// Writes one line and waits at most <paramref name="limit"/> for the pipe to take it. A pipe only takes a line as the helper reads it, so a helper that has stopped
    /// reading would otherwise hold the caller, and whoever waits behind the caller, for good.
    /// </summary>
    /// <exception cref="IOException">The pipe broke, or the helper did not take the line in time.</exception>
    internal static void WriteLine(StreamWriter output, string line, TimeSpan limit)
    {
        try { output.WriteLineAsync(line).ObserveFaults().WaitAsync(limit).GetAwaiter().GetResult(); }
        catch (TimeoutException) { throw new IOException("The administrator helper did not take the request."); }
    }

    /// <summary>Says goodbye to a helper without waiting more than <see cref="ByeTimeout"/> for it: a pipe that is full because the helper stopped reading must not hold up whoever is closing. Closing the pipe afterwards ends the write if it is still pending.</summary>
    internal static void SayBye(StreamWriter? output, string bye)
    {
        if (output is null) return;
        try { output.WriteLineAsync(bye).ObserveFaults().Wait(ByeTimeout); }
        catch (Exception ex) when (ex is AggregateException or IOException or ObjectDisposedException or InvalidOperationException) { }
    }
}
