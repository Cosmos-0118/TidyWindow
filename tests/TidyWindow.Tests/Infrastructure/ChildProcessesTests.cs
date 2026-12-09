using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

// Each test uses its own tracker: the shared one also counts the programs other tests start in parallel, so waiting for it to go idle is not up to the test.
public sealed class ChildProcessesTests
{
    [Fact]
    public void A_lease_counts_until_it_is_disposed_and_disposing_twice_counts_once()
    {
        var tracker = new ChildProcessTracker();
        var lease = tracker.Begin();
        Assert.Equal(1, tracker.Active);
        lease.Dispose();
        lease.Dispose();
        Assert.Equal(0, tracker.Active);
    }

    [Fact]
    public async Task Waiting_gives_up_after_the_limit_while_a_lease_is_held()
    {
        var tracker = new ChildProcessTracker();
        using var lease = tracker.Begin();
        Assert.False(await tracker.WaitIdleAsync(TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task A_waiter_is_released_when_the_last_lease_ends()
    {
        var tracker = new ChildProcessTracker();
        var first = tracker.Begin();
        var second = tracker.Begin();
        var waiting = tracker.WaitIdleAsync(TimeSpan.FromSeconds(30));
        first.Dispose();
        Assert.False(waiting.IsCompleted);
        second.Dispose();
        Assert.True(await waiting);
    }

    [Fact]
    public async Task An_idle_tracker_does_not_wait()
    {
        Assert.True(await new ChildProcessTracker().WaitIdleAsync(TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public void The_shared_tracker_counts_a_lease()
    {
        using var lease = ChildProcesses.Begin();
        Assert.True(ChildProcesses.Active >= 1);
    }
}
