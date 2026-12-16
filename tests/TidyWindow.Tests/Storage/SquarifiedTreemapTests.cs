using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class SquarifiedTreemapTests
{
    private static TreemapItem Item(int id, long bytes, bool folder = true) => new(id, $"item {id}", bytes, FileCategory.Other, folder);

    private static List<TreemapItem> Sizes(params long[] bytes) => bytes.Select((x, i) => Item(i + 1, x)).ToList();

    private static double Area(TreemapTile tile) => tile.Width * tile.Height;

    [Fact]
    public void TheTilesFillTheWholeSpaceExactly()
    {
        var tiles = SquarifiedTreemap.Layout(Sizes(600, 300, 200, 100, 80, 70, 40, 30, 20, 10), 0, 800, 500);
        Assert.Equal(800 * 500, tiles.Sum(Area), 3);
        Assert.All(tiles, t => { Assert.InRange(t.X, -0.001, 800.001); Assert.InRange(t.Y, -0.001, 500.001); Assert.InRange(t.X + t.Width, 0, 800.001); Assert.InRange(t.Y + t.Height, 0, 500.001); });
    }

    [Fact]
    public void NoTwoTilesOverlap()
    {
        var tiles = SquarifiedTreemap.Layout(Sizes(900, 500, 400, 300, 250, 200, 150, 120, 100, 90, 80, 70), 0, 640, 480);
        for (var i = 0; i < tiles.Count; i++)
            for (var j = i + 1; j < tiles.Count; j++)
            {
                var overlapX = Math.Min(tiles[i].X + tiles[i].Width, tiles[j].X + tiles[j].Width) - Math.Max(tiles[i].X, tiles[j].X);
                var overlapY = Math.Min(tiles[i].Y + tiles[i].Height, tiles[j].Y + tiles[j].Height) - Math.Max(tiles[i].Y, tiles[j].Y);
                Assert.False(overlapX > 0.001 && overlapY > 0.001, $"tiles {i} and {j} overlap");
            }
    }

    [Fact]
    public void AreaFollowsSize()
    {
        var tiles = SquarifiedTreemap.Layout(Sizes(500, 300, 200), 0, 400, 300);
        Assert.Equal(0.5, tiles.Single(t => t.NodeId == 1).Share, 6);
        Assert.Equal(0.5 * 400 * 300, Area(tiles.Single(t => t.NodeId == 1)), 3);
        Assert.Equal(0.2 * 400 * 300, Area(tiles.Single(t => t.NodeId == 3)), 3);
    }

    [Fact]
    public void TheBiggestIsPlacedFirstAndTilesAreNotTooThin()
    {
        var tiles = SquarifiedTreemap.Layout(Sizes(40, 35, 30, 28, 25, 22, 20, 18, 15, 12, 10, 9), 0, 800, 500);
        Assert.Equal(1, tiles[0].NodeId);
        // The squarified rows keep every tile close to a square; a plain slice-and-dice layout of this would make strips far thinner.
        Assert.All(tiles, t => Assert.True(Math.Max(t.Width / t.Height, t.Height / t.Width) < 4.5, $"{t.Name}: {t.Width:0}x{t.Height:0}"));
    }

    [Fact]
    public void TinyItemsShareOneOtherItemsTile()
    {
        var items = Sizes([.. new long[] { 5000, 3000 }, .. Enumerable.Repeat(10L, 30)]);
        var tiles = SquarifiedTreemap.Layout(items, 0, 600, 400);
        Assert.Equal(3, tiles.Count);
        var other = Assert.Single(tiles, t => t.IsOther);
        Assert.Equal(SquarifiedTreemap.OtherName, other.Name);
        Assert.Equal(-1, other.NodeId);
        Assert.Equal(300 / 8300d, other.Share, 6);
    }

    [Fact]
    public void NeverMoreTilesThanTheBudget()
    {
        var tiles = SquarifiedTreemap.Layout(Sizes([.. Enumerable.Range(1, 200).Select(x => 1000L + x)]), 0, 900, 600, maxTiles: 12, minShare: 0);
        Assert.Equal(12, tiles.Count);
        Assert.Single(tiles, t => t.IsOther);
        Assert.Equal(900 * 600, tiles.Sum(Area), 3);
    }

    [Fact]
    public void WhatTheListLeavesOutJoinsOtherItems()
    {
        var tiles = SquarifiedTreemap.Layout(Sizes(500, 300), remainderBytes: 200, 100, 100);
        var other = Assert.Single(tiles, t => t.IsOther);
        Assert.Equal(0.2, other.Share, 6);
    }

    [Fact]
    public void RemainderOnlyFolderStillDrawsAnOtherItemsTile()
    {
        var tile = Assert.Single(SquarifiedTreemap.Layout([], remainderBytes: 450_000_000, 800, 400));
        Assert.True(tile.IsOther);
        Assert.Equal(SquarifiedTreemap.OtherName, tile.Name);
        Assert.Equal((0, 0, 800, 400), (tile.X, tile.Y, tile.Width, tile.Height));
        Assert.Equal(1, tile.Share, 6);
    }

    [Fact]
    public void ALoneSmallItemKeepsItsNameInsteadOfBecomingOther()
    {
        var tiles = SquarifiedTreemap.Layout(Sizes(10000, 20), 0, 500, 300);
        Assert.Equal(2, tiles.Count);
        Assert.DoesNotContain(tiles, t => t.IsOther);
    }

    [Fact]
    public void NothingToDrawGivesNothing()
    {
        Assert.Empty(SquarifiedTreemap.Layout([], 0, 100, 100));
        Assert.Empty(SquarifiedTreemap.Layout(Sizes(0, 0), 0, 100, 100));
        Assert.Empty(SquarifiedTreemap.Layout(Sizes(10), 0, 0, 100));
        Assert.Empty(SquarifiedTreemap.Layout(Sizes(10), 0, 100, -1));
    }

    [Fact]
    public void ASingleItemTakesEverything()
    {
        var tile = Assert.Single(SquarifiedTreemap.Layout(Sizes(1234), 0, 320, 200));
        Assert.Equal((0, 0, 320, 200), (tile.X, tile.Y, tile.Width, tile.Height));
        Assert.Equal(1, tile.Share, 6);
    }

    [Fact]
    public void TilesCarryWhatTheyAre()
    {
        var items = new[] { new TreemapItem(7, "movie.mkv", 3L << 30, FileCategory.Video, false), new TreemapItem(8, "Games", 1L << 30, FileCategory.App, true) };
        var tiles = SquarifiedTreemap.Layout(items, 0, 400, 300);
        var movie = tiles.Single(t => t.NodeId == 7);
        Assert.Equal("3 GB", movie.SizeText);
        Assert.Equal(FileCategory.Video, movie.Category);
        Assert.False(movie.IsFolder);
        Assert.True(tiles.Single(t => t.NodeId == 8).IsFolder);
    }

    [Fact]
    public void OtherItemsIsAlwaysTheLastTileEvenWhenItIsTheBiggest()
    {
        // The leftover is far bigger than any folder, and still sits last: the far corner, never between folders.
        var tiles = SquarifiedTreemap.Layout(Sizes(500, 400, 300, 200), remainderBytes: 5000, 800, 500);
        Assert.True(tiles[^1].IsOther);
        Assert.Single(tiles, t => t.IsOther);
        Assert.Equal(new[] { 1, 2, 3, 4 }, tiles.Take(4).Select(t => t.NodeId).ToArray());
        Assert.Equal(800 * 500, tiles.Sum(Area), 3);

        var folded = SquarifiedTreemap.Layout(Sizes([.. new long[] { 9000, 8000, 7000 }, .. Enumerable.Repeat(5L, 40)]), 0, 600, 400);
        Assert.True(folded[^1].IsOther);
        Assert.Equal(new[] { 1, 2, 3 }, folded.Take(3).Select(t => t.NodeId).ToArray());
    }

    [Fact]
    public void AListThatIsAlreadyBiggestFirstLaysOutLikeTheSameListInAnyOrder()
    {
        var sorted = Sizes(900, 700, 700, 400, 300, 120, 90, 40, 5);
        var shuffled = new[] { 5, 0, 7, 3, 8, 1, 6, 2, 4 }.Select(i => sorted[i]).ToList();
        var first = SquarifiedTreemap.Layout(sorted, 30, 700, 420);
        var second = SquarifiedTreemap.Layout(shuffled, 30, 700, 420);
        Assert.Equal(first.Select(t => (t.Name, t.X, t.Y, t.Width, t.Height, t.IsOther)), second.Select(t => (t.Name, t.X, t.Y, t.Width, t.Height, t.IsOther)));
        // Zero-byte entries in an otherwise sorted list are still left out.
        Assert.Equal(first.Count, SquarifiedTreemap.Layout([.. sorted, Item(99, 0)], 30, 700, 420).Count);
    }

    [Fact]
    public void WhatAFolderShowsOfItsContentsPassesThroughToItsTile()
    {
        TreemapPreview[] inside = [new("src", 600, FileCategory.Code, true), new("big.bin", 300, FileCategory.Other, false), new(SquarifiedTreemap.OtherName, 100, FileCategory.Other, false)];
        var items = new[] { new TreemapItem(1, "project", 1000, FileCategory.Code, true, inside), new TreemapItem(2, "movie.mkv", 800, FileCategory.Video, false) };
        var tiles = SquarifiedTreemap.Layout(items, 200, 500, 300);
        Assert.Same(inside, tiles.Single(t => t.NodeId == 1).Preview);
        Assert.Null(tiles.Single(t => t.NodeId == 2).Preview);
        Assert.Null(tiles.Single(t => t.IsOther).Preview);
    }

    [Fact]
    public void TheSameInputAlwaysGivesTheSameLayout()
    {
        var first = SquarifiedTreemap.Layout(Sizes(70, 70, 70, 30, 30, 10), 0, 500, 300);
        var second = SquarifiedTreemap.Layout(Sizes(70, 70, 70, 30, 30, 10), 0, 500, 300);
        Assert.Equal(first.Select(t => (t.NodeId, t.X, t.Y, t.Width, t.Height)), second.Select(t => (t.NodeId, t.X, t.Y, t.Width, t.Height)));
    }
}
