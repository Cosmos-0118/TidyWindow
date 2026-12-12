using System.Runtime.CompilerServices;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class TaskObservationTests
{
    private sealed class Marker : Exception { }

    private static async Task<List<Exception>> WatchAsync(Func<Task> work)
    {
        var seen = new List<Exception>();
        void Watch(object? sender, UnobservedTaskExceptionEventArgs e) { lock (seen) seen.AddRange(e.Exception.Flatten().InnerExceptions); }
        TaskScheduler.UnobservedTaskException += Watch;
        try
        {
            await work();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            lock (seen) return [.. seen];
        }
        finally { TaskScheduler.UnobservedTaskException -= Watch; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<int> AlreadyFaulted(bool observe)
    {
        var task = Task.FromException<int>(new Marker());
        return observe ? task.ObserveFaults() : task;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TaskCompletionSource<int> FaultsLater(bool observe)
    {
        var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (observe) source.Task.ObserveFaults();
        return source;
    }

    [Fact]
    public async Task AFaultThatAlreadyHappenedIsObservedAndStillReachesWhoeverAwaits()
    {
        Task<int>? kept = null;
        var seen = await WatchAsync(() => { kept = AlreadyFaulted(observe: true); return Task.CompletedTask; });

        Assert.DoesNotContain(seen, x => x is Marker);
        await Assert.ThrowsAsync<Marker>(() => kept!);
    }

    [Fact]
    public async Task AFaultThatHappensLaterIsObservedAndStillReachesWhoeverAwaits()
    {
        TaskCompletionSource<int>? kept = null;
        var seen = await WatchAsync(() =>
        {
            kept = FaultsLater(observe: true);
            kept.SetException(new Marker());
            return Task.CompletedTask;
        });

        Assert.DoesNotContain(seen, x => x is Marker);
        await Assert.ThrowsAsync<Marker>(() => kept!.Task);
    }

    [Fact]
    public async Task WithoutObservingTheSameFaultsAreReported()
    {
        // Proves the watcher can see a Marker at all, so the two tests above are not passing for nothing.
        var seen = await WatchAsync(() =>
        {
            _ = AlreadyFaulted(observe: false);
            FaultsLater(observe: false).SetException(new Marker());
            return Task.CompletedTask;
        });

        Assert.Contains(seen, x => x is Marker);
    }

    [Fact]
    public void CompletedAndCancelledTasksPassThroughUntouched()
    {
        var done = Task.CompletedTask;
        var cancelled = Task.FromCanceled<int>(new CancellationToken(true));

        Assert.Same(done, done.ObserveFaults());
        Assert.Same(cancelled, cancelled.ObserveFaults());
        Assert.True(cancelled.IsCanceled);
    }
}
