using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

// A request that is given up on (cancelled, timed out, or sent to a helper that was already gone) must never leave a failure behind for the finalizer to rethrow
// as an unobserved exception, which the app logs as "A background task failed".
public sealed class ScoutWorkerAbandonedRequestTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-scout-gone-" + Guid.NewGuid().ToString("N")[..8]);

    public ScoutWorkerAbandonedRequestTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private const string Ready = "{\"Id\":1,\"Reply\":{\"Ready\":true,\"Entries\":[],\"Total\":7,\"Limited\":false,\"Error\":null,\"Indexing\":false}}";
    // Reads the first request and never answers.
    private const string Silent = "@echo off\r\nset /p line=\r\nping -n 120 127.0.0.1 >nul\r\n";
    // Answers the first request, then goes quiet.
    private const string AnswerThenSilent = "@echo off\r\nset /p line=\r\necho " + Ready + "\r\nping -n 120 127.0.0.1 >nul\r\n";
    // Answers the first request, then ends when the second arrives without answering it.
    private const string AnswerThenDie = "@echo off\r\nset /p line=\r\necho " + Ready + "\r\nset /p line=\r\nexit /b 3\r\n";
    // Ends at once, so a request is sent to a helper that is gone or going.
    private const string Gone = "@exit /b 7\r\n";

    // The first request waits for a cmd.exe to start, which on a busy CI runner can outlast the worker's 3 second default.
    private static readonly TimeSpan StartupLimit = TimeSpan.FromSeconds(30);

    private string Stub(string body)
    {
        var path = Path.Combine(root, "host" + Guid.NewGuid().ToString("N")[..4] + ".cmd");
        File.WriteAllText(path, body);
        return path;
    }

    private static bool IsOurs(Exception x) => x.GetType().Name == "ScoutWorkerExited" || x is ObjectDisposedException { ObjectName: nameof(PersistentScoutWorker) };

    private static async Task<List<Exception>> WatchAsync(Func<Task> work)
    {
        var seen = new List<Exception>();
        void Watch(object? sender, UnobservedTaskExceptionEventArgs e) { lock (seen) seen.AddRange(e.Exception.Flatten().InnerExceptions); }
        TaskScheduler.UnobservedTaskException += Watch;
        try
        {
            await work();
            // Faulted tasks are only reported once they are collected.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            lock (seen) return [.. seen];
        }
        finally { TaskScheduler.UnobservedTaskException -= Watch; }
    }

    private static async Task WaitUntilRunning(ChildProcessTracker tracker)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (tracker.Active == 0 && DateTime.UtcNow < until) await Task.Delay(20);
        // Long enough for the request to have been written and waited on.
        await Task.Delay(300);
    }

    private static void AssertNoneOurs(List<Exception> seen) => Assert.DoesNotContain(seen, IsOurs);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingAQueryTheHelperIsStillWorkingOnLeavesNothingUnobserved(bool killOnCancel)
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var seen = await WatchAsync(async () =>
        {
            var worker = new PersistentScoutWorker(Stub(Silent), killOnCancel, TimeSpan.FromSeconds(60), tracker);
            try
            {
                using var typing = new CancellationTokenSource();
                var query = worker.QueryAsync(null, false, typing.Token);
                await WaitUntilRunning(tracker);
                typing.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
            }
            // With killOnCancel off the helper is still alive and still holds the abandoned request when the worker ends.
            finally { worker.Dispose(); }
            Assert.True(await tracker.WaitIdleAsync(TimeSpan.FromSeconds(15)));
        });

        AssertNoneOurs(seen);
    }

    [Fact]
    public async Task ATimedOutQueryLeavesNothingUnobservedWhenTheHelperIsEnded()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var seen = await WatchAsync(async () =>
        {
            using var worker = new PersistentScoutWorker(Stub(Silent), false, TimeSpan.FromMilliseconds(400), tracker);

            var reply = await worker.QueryAsync(null, false, CancellationToken.None);

            Assert.False(reply.Ready);
            Assert.Contains("took too long", reply.Error);
            Assert.True(await tracker.WaitIdleAsync(TimeSpan.FromSeconds(15)));
        });

        AssertNoneOurs(seen);
    }

    [Fact]
    public async Task QueriesSentToAHelperThatIsGoneLeaveNothingUnobserved()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var seen = await WatchAsync(async () =>
        {
            using var worker = new PersistentScoutWorker(Stub(Gone), processes: tracker);
            // Every request starts a fresh helper that ends at once: some are sent before it ends, some after, some while it is ending.
            for (var i = 0; i < 6; i++)
            {
                var reply = await worker.QueryAsync(new ScoutRequest("x", null), false, CancellationToken.None);
                Assert.False(reply.Ready);
            }
            Assert.True(await tracker.WaitIdleAsync(TimeSpan.FromSeconds(15)));
        });

        AssertNoneOurs(seen);
    }

    [Fact]
    public async Task ARequestThatTheHelperDiesOnLeavesNothingUnobservedAndIsReported()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var seen = await WatchAsync(async () =>
        {
            using var worker = new PersistentScoutWorker(Stub(AnswerThenDie), statusLimit: StartupLimit, processes: tracker);
            Assert.True((await worker.QueryAsync(null, false, CancellationToken.None)).Ready);

            var reply = await worker.QueryAsync(new ScoutRequest("x", null), false, CancellationToken.None);

            Assert.False(reply.Ready);
            Assert.Contains("code 3", reply.Error);
            Assert.True(await tracker.WaitIdleAsync(TimeSpan.FromSeconds(15)));
        });

        AssertNoneOurs(seen);
    }

    [Fact]
    public async Task ATouchThatTimesOutOrIsCancelledLeavesNothingUnobserved()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var seen = await WatchAsync(async () =>
        {
            var worker = new PersistentScoutWorker(Stub(AnswerThenSilent), statusLimit: StartupLimit, processes: tracker);
            try
            {
                Assert.True((await worker.QueryAsync(null, false, CancellationToken.None)).Ready);

                using var typing = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                await worker.TouchAsync(@"C:\file.txt", typing.Token);
                // The helper is still there, still holding the touch nobody waits for any more, when the worker ends.
                await worker.TouchAsync(@"C:\other.txt", new CancellationToken(true));
            }
            finally { worker.Dispose(); }
            Assert.True(await tracker.WaitIdleAsync(TimeSpan.FromSeconds(15)));
        });

        AssertNoneOurs(seen);
    }

    [Fact]
    public async Task ATouchSentToAHelperThatEndsInsteadOfAnsweringLeavesNothingUnobserved()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var seen = await WatchAsync(async () =>
        {
            using var worker = new PersistentScoutWorker(Stub(AnswerThenDie), statusLimit: StartupLimit, processes: tracker);
            Assert.True((await worker.QueryAsync(null, false, CancellationToken.None)).Ready);

            await worker.TouchAsync(@"C:\file.txt", CancellationToken.None);
            await worker.TouchAsync(@"C:\again.txt", CancellationToken.None);

            Assert.True(await tracker.WaitIdleAsync(TimeSpan.FromSeconds(15)));
        });

        AssertNoneOurs(seen);
    }
}
