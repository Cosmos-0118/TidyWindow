namespace TidyWindow.Next.Core;

/// <summary>
/// Knows how many programs this process has started and is still supervising (PowerShell, package managers, DISM, the search worker, the administrator helpers).
/// Programs that may be ended with this process also join <see cref="ProcessJob"/>, which ends them if this process dies without getting to wait. Cancelling the work that owns
/// one ends its process tree, but that happens a moment later on another thread. If the app exits in that moment the program is left running with
/// nobody reading its output, and it reports a broken pipe. Closing therefore waits here, briefly, for the supervisors to finish ending theirs.
/// </summary>
public static class ChildProcesses
{
    internal static readonly ChildProcessTracker Shared = new();

    /// <summary>How many supervised programs are running right now.</summary>
    public static int Active => Shared.Active;

    /// <summary>Marks one program as supervised until the returned lease is disposed. Take it before starting the program and keep it until the program has ended.</summary>
    public static IDisposable Begin() => Shared.Begin();

    /// <summary>Completes when no supervised program is left, or after <paramref name="limit"/>. True when none is left.</summary>
    public static Task<bool> WaitIdleAsync(TimeSpan limit) => Shared.WaitIdleAsync(limit);
}

/// <summary>The counting behind <see cref="ChildProcesses"/>. Its own instances let tests check leases without the programs other tests start at the same time.</summary>
public sealed class ChildProcessTracker
{
    private readonly object gate = new();
    private int active;
    private TaskCompletionSource idle = Done();

    public int Active { get { lock (gate) return active; } }

    public IDisposable Begin()
    {
        lock (gate)
        {
            if (active++ == 0) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return new Lease(this);
    }

    public async Task<bool> WaitIdleAsync(TimeSpan limit)
    {
        Task waiting; lock (gate) waiting = idle.Task;
        try { await waiting.WaitAsync(limit).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }

    private void Release()
    {
        lock (gate) { if (--active == 0) idle.TrySetResult(); }
    }

    private static TaskCompletionSource Done() { var source = new TaskCompletionSource(); source.SetResult(); return source; }

    private sealed class Lease(ChildProcessTracker owner) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 1) return;
            owner.Release();
        }
    }
}
