using System.Text.RegularExpressions;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class EmptySceneTests
{
    public static IEnumerable<object[]> Scenes() => Enum.GetValues<EmptyScene>().Select(x => new object[] { x });

    [Theory]
    [MemberData(nameof(Scenes))]
    public void EverySceneHasAnIconOnTheGrid(EmptyScene scene)
    {
        var data = EmptySceneArt.PathOf(scene);
        Assert.StartsWith("M", data);
        // Only absolute commands, and every coordinate inside the 24-unit grid, so the Viewbox frames it the same as the other icons.
        Assert.Matches("^[MLHVACQZ0-9., -]+$", data);
        foreach (Match number in Regex.Matches(data, @"-?\d+(\.\d+)?"))
            Assert.InRange(double.Parse(number.Value, System.Globalization.CultureInfo.InvariantCulture), -1, 24);
    }

    [Fact]
    public void ColourOnlyMeansSomething()
    {
        Assert.Equal(EmptyTone.Good, EmptySceneArt.ToneOf(EmptyScene.Clear));
        Assert.Equal(EmptyTone.Warn, EmptySceneArt.ToneOf(EmptyScene.Trouble));
        Assert.Equal(EmptyTone.Neutral, EmptySceneArt.ToneOf(EmptyScene.Search));
        Assert.Equal(EmptyTone.Neutral, EmptySceneArt.ToneOf(EmptyScene.Queue));
    }

    [Fact]
    public void CircularArrowsTurnAndNoMatchWiggles()
    {
        Assert.Equal(EmptyMotion.Turn, EmptySceneArt.MotionOf(EmptyScene.Restart));
        Assert.Equal(EmptyMotion.Wiggle, EmptySceneArt.MotionOf(EmptyScene.Search));
        Assert.Equal(EmptyMotion.Bounce, EmptySceneArt.MotionOf(EmptyScene.Clear));
    }
}
