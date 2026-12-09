using System.Collections.Concurrent;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Collects the findings a scan reports from its worker threads, so the list can take them in batches: a scan reports tens of findings within a tenth of a second, and
/// updating the list, every group total and the selection summary once per finding makes the window stutter. The batch is applied on the UI thread by <see cref="Flush"/>.
/// </summary>
internal sealed class CleanupFindingBatcher
{
    private readonly ConcurrentQueue<CleanupFinding> arrived = new();
    private int empty;

    /// <summary>How long a scan waits between flushes, a few frames: new rows still appear almost at once.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    /// <summary>How many findings arrived with nothing to clean.</summary>
    public int Empty => Volatile.Read(ref empty);

    public bool HasPending => !arrived.IsEmpty;

    /// <summary>Safe from any thread.</summary>
    public void Enqueue(CleanupFinding finding) => arrived.Enqueue(finding);

    /// <summary>Hands every finding that has arrived, in arrival order, to <paramref name="add"/> (the ones with something to clean), and counts the empty ones. Returns how many were added.</summary>
    public int Flush(Action<CleanupFinding> add)
    {
        var added = 0;
        while (arrived.TryDequeue(out var finding))
        {
            if (finding.HasContent) { add(finding); added++; }
            else Interlocked.Increment(ref empty);
        }
        return added;
    }

    /// <summary>Drops whatever is waiting: the scan it belonged to is no longer the one on screen.</summary>
    public void Discard() { while (arrived.TryDequeue(out _)) { } }
}

/// <summary>Where a finding goes in the list: groups in a fixed order, rows largest first. Rows of equal size keep their arrival order.</summary>
internal static class CleanupFindingOrder
{
    public static int Rank(string group, IReadOnlyList<string> order)
    {
        for (var i = 0; i < order.Count; i++) if (order[i] == group) return i;
        return order.Count;
    }

    /// <summary>The position of a new group among the existing ones.</summary>
    public static int GroupIndex(IEnumerable<string> existing, string group, IReadOnlyList<string> order)
    {
        var rank = Rank(group, order);
        return existing.TakeWhile(name => Rank(name, order) < rank).Count();
    }

    /// <summary>The position of a new row among a group's rows, which are sorted largest first.</summary>
    public static int RowIndex(IEnumerable<long> existingBytes, long bytes) => existingBytes.TakeWhile(x => x >= bytes).Count();
}
