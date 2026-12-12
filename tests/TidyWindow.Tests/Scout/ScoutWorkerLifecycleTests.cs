using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

// The search helper holds the Everything library open, so closing the app (or an update replacing it) has to wait until the helper is really gone.
// Each test counts with its own tracker, so the programs other tests start at the same time do not matter.
public sealed class ScoutWorkerLifecycleTests : IDisposable
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(30);
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-scout-life-" + Guid.NewGuid().ToString("N")[..8]);

    public ScoutWorkerLifecycleTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    // A stand-in helper written as a batch file: it answers every request line with a ready reply and otherwise waits for more input.
    private const string Echo = "@echo off\r\nsetlocal enabledelayedexpansion\r\nset n=0\r\n:loop\r\nset line=\r\nset /p line=\r\nif \"!line!\"==\"\" goto :eof\r\nset /a n+=1\r\necho {\"Id\":!n!,\"Reply\":{\"Ready\":true,\"Entries\":[],\"Total\":7,\"Limited\":false,\"Error\":null,\"Indexing\":false}}\r\ngoto loop\r\n";

    private string Stub(string body)
    {
        var path = Path.Combine(root, "host" + Guid.NewGuid().ToString("N")[..4] + ".cmd");
        File.WriteAllText(path, body);
        return path;
    }

    private static async Task<bool> BecomesIdle(ChildProcessTracker tracker) => await tracker.WaitIdleAsync(TimeSpan.FromSeconds(15));

    [Fact]
    public async Task TheHelperIsCountedWhileItRunsAndDisposingWaitsForItToEnd()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var worker = new PersistentScoutWorker(Stub(Echo), statusLimit: TimeSpan.FromSeconds(60), processes: tracker);
        try
        {
            var reply = await worker.QueryAsync(null, false, CancellationToken.None);
            Assert.True(reply.Ready, reply.Error);
            Assert.Equal(1, tracker.Active);
        }
        finally { worker.Dispose(); }

        // No waiting here: Dispose itself returns only once the helper is gone and its lease is given back.
        Assert.Equal(0, tracker.Active);
    }

    [Fact]
    public async Task DisposingTwiceAndAfterTheHelperEndedIsHarmless()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var worker = new PersistentScoutWorker(Stub(Echo), statusLimit: TimeSpan.FromSeconds(60), processes: tracker);
        Assert.True((await worker.QueryAsync(null, false, CancellationToken.None)).Ready);

        worker.Dispose();
        var ex = Record.Exception(worker.Dispose);

        Assert.Null(ex);
        Assert.Equal(0, tracker.Active);
    }

    [Fact]
    public async Task AWorkerThatWasDisposedRefusesNewRequestsInsteadOfStartingAHelper()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var worker = new PersistentScoutWorker(Stub(Echo), processes: tracker);
        worker.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => worker.QueryAsync(null, false, CancellationToken.None));

        Assert.Equal(0, tracker.Active);
    }

    [Fact]
    public async Task AHelperThatEndsByItselfGivesItsLeaseBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        using var worker = new PersistentScoutWorker(Stub("@exit /b 7\r\n"), processes: tracker);

        var reply = await worker.QueryAsync(null, false, CancellationToken.None);

        Assert.False(reply.Ready);
        Assert.Contains("code 7", reply.Error);
        Assert.True(await BecomesIdle(tracker));
        Assert.Equal(0, tracker.Active);
    }

    [Fact]
    public async Task AHelperThatCouldNotStartIsNeverCounted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        // The file exists, but Windows cannot run it as a program.
        var broken = Path.Combine(root, "broken.exe");
        File.WriteAllText(broken, "not a program");
        using var worker = new PersistentScoutWorker(broken, processes: tracker);

        var reply = await worker.QueryAsync(null, false, CancellationToken.None);

        Assert.False(reply.Ready);
        Assert.Contains("could not be started", reply.Error);
        Assert.Equal(0, tracker.Active);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(30)]
    [InlineData(120)]
    [InlineData(400)]
    public async Task DisposingWhileASessionIsStartingLeavesNoHelperAndNoStrayException(int delayMilliseconds)
    {
        if (!OperatingSystem.IsWindows()) return;
        var unobserved = new List<Exception>();
        void Watch(object? sender, UnobservedTaskExceptionEventArgs e) { lock (unobserved) unobserved.AddRange(e.Exception.Flatten().InnerExceptions); }
        TaskScheduler.UnobservedTaskException += Watch;
        try
        {
            var tracker = new ChildProcessTracker();
            var worker = new PersistentScoutWorker(Stub(Echo), statusLimit: TimeSpan.FromSeconds(60), processes: tracker);
            var query = Task.Run(() => worker.QueryAsync(null, false, CancellationToken.None));
            if (delayMilliseconds > 0) await Task.Delay(delayMilliseconds);

            worker.Dispose();

            // The request that was waiting for the helper either got its answer before the worker closed or hears that the worker is closed; nothing else.
            try { await query.WaitAsync(Step); }
            catch (ObjectDisposedException) { }

            Assert.True(await BecomesIdle(tracker), "A helper was left running.");
            Assert.Equal(0, tracker.Active);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            lock (unobserved)
                Assert.DoesNotContain(unobserved, x => x is ObjectDisposedException { ObjectName: nameof(PersistentScoutWorker) } || x.GetType().Name == "ScoutWorkerExited");
        }
        finally { TaskScheduler.UnobservedTaskException -= Watch; }
    }

    [Fact]
    public async Task ManyRequestsWaitingWhenTheWorkerClosesAllFinishWithoutLeakingAHelper()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tracker = new ChildProcessTracker();
        var worker = new PersistentScoutWorker(Stub(Echo), statusLimit: TimeSpan.FromSeconds(60), processes: tracker);
        Assert.True((await worker.QueryAsync(null, false, CancellationToken.None)).Ready);
        var waiting = Enumerable.Range(0, 8).Select(_ => Task.Run(() => worker.QueryAsync(new ScoutRequest("x", null), false, CancellationToken.None))).ToArray();

        worker.Dispose();

        foreach (var request in waiting)
        {
            try { await request.WaitAsync(Step); }
            catch (ObjectDisposedException) { }
        }
        Assert.True(await BecomesIdle(tracker));
        Assert.Equal(0, tracker.Active);
    }
}
