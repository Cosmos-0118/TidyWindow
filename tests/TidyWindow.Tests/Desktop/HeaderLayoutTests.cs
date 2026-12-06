using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class HeaderLayoutTests
{
    // Natural widths of a busy header: "Debloat" with its note button, six tabs with counts, and a status text with a scan button.
    private const double Title = 120;
    private const double Tabs = 560;
    private const double Actions = 230;

    /// <summary>The width the page has for its content at a window width, the way the shell works it out.</summary>
    private static double Content(double window) => window - AdaptiveLayout.RailWidth - 2 * AdaptiveLayout.ForWidth(window).Padding;

    [Theory]
    [InlineData(1920)]
    [InlineData(1600)]
    public void WideWindowKeepsEverythingOnOneRow(double window) =>
        Assert.False(HeaderLayout.ShouldWrap(Content(window), Title, Tabs, Actions));

    [Fact]
    public void DefaultWindowKeepsABusyHeaderOnOneRow() =>
        Assert.False(HeaderLayout.ShouldWrap(Content(1100), Title, Tabs, Actions));

    [Fact]
    public void MediumWindowWrapsTheTabsWhenTheyNoLongerFit() =>
        Assert.True(HeaderLayout.ShouldWrap(Content(860), Title, Tabs, Actions));

    [Fact]
    public void NarrowWindowWraps() =>
        Assert.True(HeaderLayout.ShouldWrap(Content(480), Title, Tabs, Actions));

    [Fact]
    public void ASmallHeaderStaysOnOneRowEvenWhenNarrow() =>
        Assert.False(HeaderLayout.ShouldWrap(Content(480), 80, 220, 0));

    [Fact]
    public void NoTabsNeverWraps() =>
        Assert.False(HeaderLayout.ShouldWrap(100, 300, 0, 300));

    [Fact]
    public void ZeroWidthIsNotAnAnswer() =>
        Assert.False(HeaderLayout.ShouldWrap(0, Title, Tabs, Actions));

    [Fact]
    public void RequiredWidthCountsTheGapsOnlyForPartsThatExist()
    {
        Assert.Equal(Title + HeaderLayout.TabsGap + Tabs, HeaderLayout.RequiredWidth(Title, Tabs, 0));
        Assert.Equal(Title + HeaderLayout.TabsGap + Tabs + HeaderLayout.ActionsGap + Actions, HeaderLayout.RequiredWidth(Title, Tabs, Actions));
        Assert.Equal(Title + HeaderLayout.ActionsGap + Actions, HeaderLayout.RequiredWidth(Title, 0, Actions));
    }

    [Fact]
    public void ExactFitStaysOnOneRow()
    {
        var needed = HeaderLayout.RequiredWidth(Title, Tabs, Actions);
        Assert.False(HeaderLayout.ShouldWrap(needed, Title, Tabs, Actions));
        Assert.True(HeaderLayout.ShouldWrap(needed - 1, Title, Tabs, Actions));
    }

    [Fact]
    public void WrappedHeaderOnlyReturnsToOneRowWithRoomToSpare()
    {
        var needed = HeaderLayout.RequiredWidth(Title, Tabs, Actions);
        // Just wide enough to fit, but inside the buffer: a header that wrapped stays wrapped, so a width on the edge cannot flip it back and forth.
        Assert.True(HeaderLayout.ShouldWrap(needed + HeaderLayout.Hysteresis - 1, Title, Tabs, Actions, currentlyWrapped: true));
        Assert.False(HeaderLayout.ShouldWrap(needed + HeaderLayout.Hysteresis, Title, Tabs, Actions, currentlyWrapped: true));
        // The same width does not wrap a header that is on one row.
        Assert.False(HeaderLayout.ShouldWrap(needed + HeaderLayout.Hysteresis - 1, Title, Tabs, Actions, currentlyWrapped: false));
    }
}
