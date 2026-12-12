using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class RevealMathTests
{
    [Fact]
    public void TheCurveStartsAtNothingEndsAtOneAndNeverGoesBackwards()
    {
        Assert.Equal(0, RevealMath.ExpoOut(0));
        Assert.Equal(1, RevealMath.ExpoOut(1));
        Assert.Equal(0, RevealMath.ExpoOut(-1));
        Assert.Equal(1, RevealMath.ExpoOut(2));
        var last = 0.0;
        for (var t = 0.0; t <= 1.0; t += 0.01)
        {
            var value = RevealMath.ExpoOut(t);
            Assert.True(value >= last);
            last = value;
        }
    }

    [Fact]
    public void ItTakesOffFastSoAClickFeelsInstant()
    {
        // A tenth of the way in, it is already about a third of the way there; a linear curve would be at a tenth.
        Assert.True(RevealMath.ExpoOut(0.1) > 0.3);
    }

    [Theory]
    [InlineData(0, 200, 0)]
    [InlineData(100, 200, 0.5)]
    [InlineData(250, 200, 1)]
    [InlineData(-5, 200, 0)]
    [InlineData(10, 0, 1)]
    public void ProgressIsClampedAndAZeroDurationIsDone(double elapsed, double duration, double expected) =>
        Assert.Equal(expected, RevealMath.Progress(elapsed, duration), 6);

    [Fact]
    public void OpeningGrowsFromWhereItStartedToTheFullHeight()
    {
        Assert.Equal(40, RevealMath.Height(opening: true, from: 40, full: 200, t: 0), 6);
        Assert.Equal(200, RevealMath.Height(opening: true, from: 40, full: 200, t: 1), 6);
        Assert.InRange(RevealMath.Height(opening: true, from: 40, full: 200, t: 0.3), 40, 200);
    }

    [Fact]
    public void ClosingShrinksFromWhereItStartedToNothing()
    {
        Assert.Equal(120, RevealMath.Height(opening: false, from: 120, full: 200, t: 0), 6);
        Assert.Equal(0, RevealMath.Height(opening: false, from: 120, full: 200, t: 1), 6);
    }

    [Fact]
    public void TurningRoundMidFlightContinuesFromTheCurrentHeightWithoutAJump()
    {
        // Opening, caught a third of the way up, then closed: the first closing frame is where the opening frame was.
        var caught = RevealMath.Height(opening: true, from: 0, full: 180, t: 0.33);
        Assert.Equal(caught, RevealMath.Height(opening: false, from: caught, full: 180, t: 0), 6);
        // And closing, caught and reopened, starts from the same spot too.
        var closing = RevealMath.Height(opening: false, from: 180, full: 180, t: 0.4);
        Assert.Equal(closing, RevealMath.Height(opening: true, from: closing, full: 180, t: 0), 6);
    }
}
