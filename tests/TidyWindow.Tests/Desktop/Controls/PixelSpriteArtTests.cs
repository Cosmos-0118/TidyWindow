using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class PixelSpriteArtTests
{
    private const string Inks = ".AGVWIiTSsEe";

    [Theory]
    [InlineData(PixelArt.Working)]
    [InlineData(PixelArt.Failed)]
    public void EveryFrameFitsTheGridAndUsesKnownInks(PixelArt art)
    {
        var sprite = PixelSpriteArt.For(art);
        Assert.InRange(sprite.Still, 0, sprite.Frames.Count - 1);
        Assert.All(sprite.Frames, frame =>
        {
            Assert.Equal(sprite.Height, frame.Length);
            Assert.All(frame, row =>
            {
                Assert.Equal(sprite.Width, row.Length);
                Assert.All(row, c => Assert.Contains(c, Inks));
            });
        });
    }

    [Theory]
    [InlineData(PixelArt.Working)]
    [InlineData(PixelArt.Failed)]
    public void TheStillFrameShowsSomethingAndTheLoopMoves(PixelArt art)
    {
        var sprite = PixelSpriteArt.For(art);
        Assert.Contains(sprite.Frames[sprite.Still], row => row.Any(c => c != '.'));
        Assert.True(sprite.Frames.Select(f => string.Join('\n', f)).Distinct().Count() > 10);
    }

    [Fact]
    public void TheStackIsFullBeforeItClearsAndTheLoopStartsEmptyHanded()
    {
        var frames = PixelSpriteArt.Working.Frames;
        // The first frame is a single bar at the top; the well empties at the end so the loop restarts cleanly.
        Assert.All(frames[0].Skip(1), row => Assert.All(row, c => Assert.Equal('.', c)));
        Assert.All(frames[^1], row => Assert.All(row, c => Assert.Equal('.', c)));
        Assert.Contains(frames, f => f[4..].All(row => row.All(c => c != '.' && c != 's')));
    }
}
