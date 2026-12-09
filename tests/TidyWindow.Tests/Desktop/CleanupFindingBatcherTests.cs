using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class CleanupFindingBatcherTests
{
    private static readonly string[] GroupOrder = ["Windows", "Browsers", "Apps", "Games", "Developer", "Files"];

    private static CleanupFinding Finding(string group, string id, long bytes) =>
        new(new CleanupRule { Id = id, Group = group, Name = id, Paths = [] }, [], bytes, bytes > 0 ? 1 : 0, 0, false);

    /// <summary>The list the way the view model builds it: groups in their fixed order, rows largest first, a new group made when its first finding arrives.</summary>
    private sealed record Shown(string Group, string Rows);

    private static List<Shown> Apply(IEnumerable<CleanupFinding[]> batches, out int empty)
    {
        var groups = new List<(string Group, List<string> Rows, List<long> Bytes)>();
        var batcher = new CleanupFindingBatcher();
        foreach (var batch in batches)
        {
            foreach (var finding in batch) batcher.Enqueue(finding);
            batcher.Flush(f =>
            {
                var at = groups.FindIndex(x => x.Group == f.Rule.Group);
                if (at < 0)
                {
                    at = CleanupFindingOrder.GroupIndex(groups.Select(x => x.Group), f.Rule.Group, GroupOrder);
                    groups.Insert(at, (f.Rule.Group, [], []));
                }
                var row = CleanupFindingOrder.RowIndex(groups[at].Bytes, f.Bytes);
                groups[at].Rows.Insert(row, f.Rule.Id);
                groups[at].Bytes.Insert(row, f.Bytes);
            });
        }
        empty = batcher.Empty;
        return groups.Select(x => new Shown(x.Group, string.Join(",", x.Rows))).ToList();
    }

    private static CleanupFinding[] Sample() =>
    [
        Finding("Files", "downloads", 500), Finding("Windows", "temp", 900), Finding("Browsers", "chrome", 300), Finding("Windows", "logs", 20), Finding("Apps", "spotify", 0),
        Finding("Browsers", "edge", 700), Finding("Windows", "crash", 900), Finding("Zebra", "odd", 5), Finding("Games", "steam", 250), Finding("Browsers", "other", 300), Finding("Windows", "tiny", 0)
    ];

    [Fact]
    public void FindingsAppliedInBatchesGiveTheSameGroupsRowsAndCountsAsOneAtATime()
    {
        var sample = Sample();
        var oneByOne = Apply(sample.Select(x => new[] { x }), out var emptyOne);
        var allAtOnce = Apply([sample], out var emptyAll);
        var uneven = Apply([sample[..3], sample[3..4], sample[4..9], sample[9..]], out var emptyUneven);

        Assert.Equal(oneByOne, allAtOnce);
        Assert.Equal(oneByOne, uneven);
        Assert.Equal((2, 2, 2), (emptyOne, emptyAll, emptyUneven));
        // Groups in their fixed order, unknown groups last; rows largest first, ties in arrival order.
        Assert.Equal(["Windows", "Browsers", "Games", "Files", "Zebra"], oneByOne.Select(x => x.Group).ToArray());
        Assert.Equal("temp,crash,logs", oneByOne[0].Rows);
        Assert.Equal("edge,chrome,other", oneByOne[1].Rows);
    }

    [Fact]
    public void FlushHandsOverFindingsWithContentInArrivalOrderAndCountsTheEmptyOnes()
    {
        var batcher = new CleanupFindingBatcher();
        Assert.False(batcher.HasPending);
        batcher.Enqueue(Finding("A", "one", 1)); batcher.Enqueue(Finding("A", "none", 0)); batcher.Enqueue(Finding("A", "two", 2));
        Assert.True(batcher.HasPending);
        var seen = new List<string>();
        Assert.Equal(2, batcher.Flush(f => seen.Add(f.Rule.Id)));
        Assert.Equal(["one", "two"], seen);
        Assert.Equal(1, batcher.Empty);
        Assert.False(batcher.HasPending);
        Assert.Equal(0, batcher.Flush(_ => Assert.Fail("Nothing was waiting.")));
    }

    [Fact]
    public async Task FindingsFromManyThreadsAreAllDeliveredExactlyOnce()
    {
        var batcher = new CleanupFindingBatcher();
        var seen = new List<string>();
        var producers = Enumerable.Range(0, 8).Select(p => Task.Run(() => { for (var i = 0; i < 250; i++) batcher.Enqueue(Finding("G", $"{p}-{i}", i % 7)); })).ToArray();
        // Flushes run on one consumer (the UI thread) while the scan is still reporting.
        while (!producers.All(x => x.IsCompleted)) { batcher.Flush(f => seen.Add(f.Rule.Id)); await Task.Yield(); }
        await Task.WhenAll(producers);
        batcher.Flush(f => seen.Add(f.Rule.Id));
        Assert.Equal(2000, seen.Count + batcher.Empty);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        // Per producer, order is kept.
        for (var p = 0; p < 8; p++)
        {
            var indexes = seen.Where(x => x.StartsWith($"{p}-")).Select(x => int.Parse(x[(x.IndexOf('-') + 1)..])).ToList();
            Assert.Equal(indexes.OrderBy(x => x).ToList(), indexes);
        }
    }

    [Fact]
    public void DiscardDropsWhatIsWaitingAndFlushIsRepeatable()
    {
        var batcher = new CleanupFindingBatcher();
        for (var i = 0; i < 10; i++) batcher.Enqueue(Finding("G", i.ToString(), i + 1));
        batcher.Discard();
        Assert.False(batcher.HasPending);
        Assert.Equal(0, batcher.Flush(_ => { }));
        Assert.Equal(0, batcher.Empty);
    }

    [Fact]
    public void TheFlushIntervalIsAFewFrames()
    {
        Assert.InRange(CleanupFindingBatcher.Interval.TotalMilliseconds, 16, 100);
    }

    [Theory]
    [InlineData("Windows", 0)]
    [InlineData("Files", 5)]
    [InlineData("Unknown", 6)]
    public void GroupsHaveAFixedRankAndUnknownOnesComeLast(string group, int rank) => Assert.Equal(rank, CleanupFindingOrder.Rank(group, GroupOrder));

    [Fact]
    public void ARowGoesAfterRowsAsLargeAsItAndBeforeSmallerOnes()
    {
        Assert.Equal(0, CleanupFindingOrder.RowIndex([], 5));
        Assert.Equal(0, CleanupFindingOrder.RowIndex([5, 3], 9));
        Assert.Equal(1, CleanupFindingOrder.RowIndex([5, 3], 5));
        Assert.Equal(1, CleanupFindingOrder.RowIndex([5, 3], 4));
        Assert.Equal(2, CleanupFindingOrder.RowIndex([5, 3], 1));
    }
}
