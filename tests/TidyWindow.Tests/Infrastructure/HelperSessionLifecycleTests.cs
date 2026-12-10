using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

// Every page that talks to an administrator helper does it through a session built on the same channel. These tests run the same three promises against each of the
// four sessions that share it: closing never waits behind a request in flight, a helper that stays silent is let go, and a helper that is merely kept open can be closed
// without cutting off a request.
public sealed class HelperSessionLifecycleTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(10);
    // Every session's helper answers the greeting with a reply whose "Ok" is true; the other members of each reply are optional.
    private const string Accepted = "{\"Ok\":true}";

    public static TheoryData<string> Sessions => ["startup", "repair", "debloat", "path"];

    /// <summary>One session of any of the four kinds, seen only through what these tests need.</summary>
    private sealed class Probe(string kind, Func<string, Task> launch, TimeSpan? replyTimeout = null, TimeSpan? helloTimeout = null) : IDisposable
    {
        private readonly StartupSession? startup = kind == "startup" ? new(launch, replyTimeout, helloTimeout) : null;
        private readonly RepairSession? repair = kind == "repair" ? new(launch, replyTimeout, helloTimeout) : null;
        private readonly DebloatSession? debloat = kind == "debloat" ? new(launch, replyTimeout, helloTimeout) : null;
        private readonly MachinePathSession? path = kind == "path" ? new(launch, replyTimeout, helloTimeout) : null;

        public bool IsOpen => startup?.IsOpen ?? repair?.IsOpen ?? debloat?.IsOpen ?? path?.IsOpen ?? false;

        public Task OpenAsync(CancellationToken cancellationToken = default) => kind switch
        {
            "startup" => startup!.OpenAsync(cancellationToken),
            "repair" => repair!.OpenAsync(cancellationToken),
            "debloat" => debloat!.OpenAsync(cancellationToken),
            _ => path!.OpenAsync(cancellationToken)
        };

        /// <summary>Sends one request and waits for its answer.</summary>
        public void Request()
        {
            switch (kind)
            {
                case "startup": startup!.Change(new StartupRequest("x", true)); break;
                case "repair": repair!.Exists(@"HKEY_CURRENT_USER\Software\TidyWindowTest"); break;
                case "debloat": debloat!.Change(new DebloatRequest("x")); break;
                default: path!.Write("a", "b"); break;
            }
        }

        public void Close() { startup?.Close(); repair?.Close(); debloat?.Close(); path?.Close(); }

        public bool CloseIfIdle() => kind switch
        {
            "startup" => startup!.CloseIfIdle(),
            "repair" => repair!.CloseIfIdle(),
            "debloat" => debloat!.CloseIfIdle(),
            _ => path!.CloseIfIdle()
        };

        public void Dispose() { startup?.Dispose(); repair?.Dispose(); debloat?.Dispose(); path?.Dispose(); }
    }

    /// <summary>A helper that accepts the greeting, hears the first request and then says nothing, until the app lets go of the pipe.</summary>
    private static Func<string, Task> StuckHelper(TaskCompletionSource asked) => async pipe =>
    {
        using var client = await HelperPipe.ConnectAsync(pipe);
        var reader = new PipeLineReader(client);
        var writer = new StreamWriter(client) { AutoFlush = true };
        await reader.ReadLineAsync();
        await writer.WriteLineAsync(Accepted);
        await reader.ReadLineAsync();
        asked.TrySetResult();
        try { while (await reader.ReadLineAsync() is not null) { } } catch (IOException) { }
    };

    /// <summary>A helper that connects and reads the greeting, but never answers it.</summary>
    private static Func<string, Task> SilentHelper(TaskCompletionSource connected) => async pipe =>
    {
        using var client = await HelperPipe.ConnectAsync(pipe);
        var reader = new PipeLineReader(client);
        await reader.ReadLineAsync();
        connected.TrySetResult();
        try { while (await reader.ReadLineAsync() is not null) { } } catch (IOException) { }
    };

    /// <summary>A helper that accepts the greeting and then waits for whatever comes, noting when the app says goodbye or lets go.</summary>
    private static Func<string, Task> IdleHelper(TaskCompletionSource ended) => async pipe =>
    {
        using var client = await HelperPipe.ConnectAsync(pipe);
        var reader = new PipeLineReader(client);
        var writer = new StreamWriter(client) { AutoFlush = true };
        await reader.ReadLineAsync();
        await writer.WriteLineAsync(Accepted);
        try { while (await reader.ReadLineAsync() is not null) { } } catch (IOException) { }
        ended.TrySetResult();
    };

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task ClosingWhileARequestIsBlockedOnThePipeReturnsPromptlyAndFailsTheRequest(string kind)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Probe(kind, StuckHelper(asked));
        await session.OpenAsync();
        var request = Task.Run(session.Request);
        await asked.Task.WaitAsync(Step);

        // Well within the minutes the request itself would wait.
        await Task.Run(session.Close).WaitAsync(TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<IOException>(() => request.WaitAsync(Step));
        Assert.Contains("stopped", ex.Message);
        Assert.False(session.IsOpen);
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task ClosingAnIdleSessionTellsTheHelperToLeaveAndClosingAgainIsHarmless(string kind)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Probe(kind, IdleHelper(ended));
        await session.OpenAsync();
        Assert.True(session.IsOpen);

        session.Close();
        session.Close();

        await ended.Task.WaitAsync(Step);
        Assert.False(session.IsOpen);
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task AHelperThatStaysSilentAfterConnectingIsLetGoInsteadOfWaitingForever(string kind)
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Probe(kind, SilentHelper(connected), helloTimeout: TimeSpan.FromMilliseconds(400));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<IOException>(() => session.OpenAsync().WaitAsync(Step));

        Assert.Contains("did not answer", ex.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"Took {clock.Elapsed}.");
        Assert.True(connected.Task.IsCompleted);
        Assert.False(session.IsOpen);
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task ACallerThatCancelsWhileWaitingForTheGreetingStillGetsACancellation(string kind)
    {
        // A helper that stays silent must not turn the caller's own cancellation into "did not answer".
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Probe(kind, SilentHelper(connected), helloTimeout: TimeSpan.FromMinutes(5));
        using var cancel = new CancellationTokenSource();
        var opening = session.OpenAsync(cancel.Token);
        await connected.Task.WaitAsync(Step);

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(Step));
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task CloseIfIdleClosesASessionWithNothingInFlight(string kind)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Probe(kind, IdleHelper(ended));
        await session.OpenAsync();
        Assert.True(session.IsOpen);

        Assert.True(session.CloseIfIdle());

        Assert.False(session.IsOpen);
        await ended.Task.WaitAsync(Step);
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public async Task CloseIfIdleLeavesASessionWithARequestInFlightOpen(string kind)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Probe(kind, StuckHelper(asked));
        await session.OpenAsync();
        var request = Task.Run(session.Request);
        await asked.Task.WaitAsync(Step);

        Assert.False(await Task.Run(session.CloseIfIdle).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(session.IsOpen);
        Assert.False(request.IsCompleted);

        // A forced close then ends the request that was left alone.
        session.Close();
        await Assert.ThrowsAsync<IOException>(() => request.WaitAsync(Step));
        Assert.False(session.IsOpen);
    }

    [Theory]
    [MemberData(nameof(Sessions))]
    public void CloseIfIdleOnASessionThatWasNeverOpenedIsHarmless(string kind)
    {
        using var session = new Probe(kind, _ => Task.CompletedTask);

        Assert.True(session.CloseIfIdle());
        Assert.False(session.IsOpen);
    }
}
