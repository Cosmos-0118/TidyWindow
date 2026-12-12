using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class RadialMenuLayoutTests
{
    // The narrowest chip is about as wide as its icon and a short word; the width never matters for the vertical rules.
    private const double SmallestChipWidth = 80;

    [Fact]
    public void FiveChipsStandInOneStraightColumn()
    {
        var slots = RadialMenuLayout.Slots(5);
        Assert.Equal([14.0, 58.0, 102.0, 146.0, 190.0], slots.Select(x => x.Bottom));
        Assert.All(slots, slot => Assert.Equal(64.0, slot.Left));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void EveryLeftEdgeSitsTheSameClearGapRightOfTheSidebar(int count)
    {
        var slots = RadialMenuLayout.Slots(count);
        Assert.Equal(count, slots.Count);
        Assert.All(slots, slot =>
        {
            Assert.Equal(RadialMenuLayout.ChipLeft, slot.Left);
            Assert.True(slot.Left > RadialMenuLayout.PocketWidth);
            Assert.Equal(8, slot.Left - RadialMenuLayout.PocketWidth);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void ChipsKeepAnEvenPitchWithAClearGap(int count)
    {
        var slots = RadialMenuLayout.Slots(count);
        for (var i = 1; i < slots.Count; i++)
        {
            Assert.Equal(RadialMenuLayout.ChipPitch, slots[i].Bottom - slots[i - 1].Bottom);
            var gap = slots[i].Bottom - (slots[i - 1].Bottom + RadialMenuLayout.ChipHeight);
            Assert.Equal(8, gap);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void NoChipTouchesTheOrb(int count)
    {
        foreach (var slot in RadialMenuLayout.Slots(count))
        {
            // The closest point of the chip's rectangle to the orb's centre must be farther away than the orb's radius.
            var nearestX = Math.Clamp(RadialMenuLayout.OrbCenterX, slot.Left, slot.Left + SmallestChipWidth);
            var nearestY = Math.Clamp(RadialMenuLayout.OrbCenterBottom, slot.Bottom, slot.Bottom + RadialMenuLayout.ChipHeight);
            var distance = Math.Sqrt(Math.Pow(nearestX - RadialMenuLayout.OrbCenterX, 2) + Math.Pow(nearestY - RadialMenuLayout.OrbCenterBottom, 2));
            Assert.True(distance > RadialMenuLayout.OrbSize / 2, $"chip at {slot.Left},{slot.Bottom} is {distance} from the orb's centre");
        }
    }

    [Fact]
    public void TheOrbAndFiveChipsFitTheSmallestWindow()
    {
        // The window may be 480x420; the title bar takes 40, leaving 380 for the shell.
        const double shellHeight = 380, shellWidth = 480;
        Assert.Equal(226, RadialMenuLayout.TotalHeight(5));
        Assert.True(RadialMenuLayout.TotalHeight(5) < shellHeight);
        Assert.True(RadialMenuLayout.ChipRight < shellWidth);
        foreach (var slot in RadialMenuLayout.Slots(5)) Assert.True(slot.Left + RadialMenuLayout.ChipWidth < shellWidth);
        Assert.True(RadialMenuLayout.OrbCenterX + RadialMenuLayout.OrbSize / 2 <= RadialMenuLayout.PocketWidth);
        Assert.True(RadialMenuLayout.OrbCenterBottom + RadialMenuLayout.OrbSize / 2 <= RadialMenuLayout.PocketHeight);
    }

    [Fact]
    public void ChipsShareOneWidthSoTheRightEdgesFormAColumnToo()
    {
        Assert.Equal(248, RadialMenuLayout.ChipRight);
        Assert.Equal(RadialMenuLayout.ChipLeft + RadialMenuLayout.ChipWidth, RadialMenuLayout.ChipRight);
    }

    [Fact]
    public void BridgeCoversTheOrbAndEveryChipWithNoDeadZone()
    {
        var slots = RadialMenuLayout.Slots(5);
        // The orb's centre and right edge, every corner and centre of every chip, and every gap between two chips are on the bridge.
        Assert.True(RadialMenuLayout.BridgeContains(RadialMenuLayout.OrbCenterX, RadialMenuLayout.OrbCenterBottom, 5));
        Assert.True(RadialMenuLayout.BridgeContains(RadialMenuLayout.OrbCenterX + RadialMenuLayout.OrbSize / 2, RadialMenuLayout.OrbCenterBottom, 5));
        foreach (var slot in slots)
        {
            foreach (var x in new[] { slot.Left, slot.Left + RadialMenuLayout.ChipWidth / 2, slot.Left + RadialMenuLayout.ChipWidth })
            foreach (var y in new[] { slot.Bottom, slot.Bottom + RadialMenuLayout.ChipHeight / 2, slot.Bottom + RadialMenuLayout.ChipHeight })
                Assert.True(RadialMenuLayout.BridgeContains(x, y, 5), $"({x}, {y}) is not on the bridge");
        }
        for (var i = 1; i < slots.Count; i++)
        {
            var gapY = slots[i - 1].Bottom + RadialMenuLayout.ChipHeight + 4;
            Assert.True(RadialMenuLayout.BridgeContains(slots[i].Left + 20, gapY, 5));
        }
        // The gap between the orb and the chip column is bridged.
        Assert.True(RadialMenuLayout.BridgeContains(56, 40, 5));
        Assert.Equal(226, RadialMenuLayout.BridgeHeight(5));
        Assert.False(RadialMenuLayout.BridgeContains(RadialMenuLayout.ChipRight + 1, 40, 5));
        Assert.False(RadialMenuLayout.BridgeContains(100, RadialMenuLayout.BridgeHeight(5) + 1, 5));
    }

    [Fact]
    public void FoldedChipsSitOnTheOrbsCentre()
    {
        foreach (var slot in RadialMenuLayout.Slots(5))
        {
            // Moving the chip by its origin offset puts its left cap centre exactly on the orb's centre (y grows downward).
            var capX = slot.Left + RadialMenuLayout.ChipHeight / 2 + slot.OriginX;
            var capYFromBottom = slot.Bottom + RadialMenuLayout.ChipHeight / 2 - slot.OriginY;
            Assert.Equal(RadialMenuLayout.OrbCenterX, capX, 6);
            Assert.Equal(RadialMenuLayout.OrbCenterBottom, capYFromBottom, 6);
        }
        Assert.Equal(0, RadialMenuLayout.Slots(5)[0].OriginY);
        Assert.True(RadialMenuLayout.Slots(5)[4].OriginY > RadialMenuLayout.Slots(5)[1].OriginY);
    }

    // ---- the state machine ----

    [Fact]
    public void HoveringTheOrbPreviewsAfterTheIntentDelay()
    {
        var state = new RadialMenuState();
        var step = state.OrbEntered();
        Assert.Equal(RadialTimer.HoverIntent, step.Timer);
        Assert.False(state.IsOpen);
        step = state.HoverIntentElapsed(1000);
        Assert.True(step.Changed);
        Assert.Equal(RadialMenuMode.HoverOpen, state.Mode);
        Assert.False(state.ScrimVisible);
    }

    [Fact]
    public void LeavingBeforeTheIntentDelayNeverOpens()
    {
        var state = new RadialMenuState();
        state.OrbEntered();
        Assert.Equal(RadialTimer.Cancel, state.PointerExited().Timer);
        Assert.False(state.HoverIntentElapsed(1000).Changed);
        Assert.False(state.IsOpen);
    }

    [Fact]
    public void LeavingAPreviewStartsTheGraceAndReturningCancelsIt()
    {
        var state = Previewing();
        Assert.Equal(RadialTimer.CloseGrace, state.PointerExited().Timer);
        Assert.Equal(RadialTimer.Cancel, state.SurfaceEntered().Timer);
        Assert.False(state.CloseGraceElapsed().Changed);
        Assert.True(state.IsOpen);
        state.PointerExited();
        Assert.True(state.CloseGraceElapsed().Changed);
        Assert.False(state.IsOpen);
    }

    [Fact]
    public void ClickingAClosedOrbHoldsItOpenWithAScrim()
    {
        var state = new RadialMenuState();
        var step = state.OrbClicked(0);
        Assert.True(step.Changed);
        Assert.Equal(RadialMenuMode.PinnedOpen, state.Mode);
        Assert.True(state.ScrimVisible);
    }

    [Fact]
    public void ClickingSoonAfterTheHoverOpenedKeepsItOpen()
    {
        var state = Previewing(openedAt: 1000);
        state.OrbClicked(1000 + RadialMenuState.UpgradeWindowMs - 1);
        Assert.Equal(RadialMenuMode.PinnedOpen, state.Mode);
    }

    [Fact]
    public void ClickingLongAfterTheHoverOpenedClosesIt()
    {
        var state = Previewing(openedAt: 1000);
        state.OrbClicked(1000 + RadialMenuState.UpgradeWindowMs);
        Assert.Equal(RadialMenuMode.Closed, state.Mode);
    }

    [Fact]
    public void PinningAHoverPreviewHoldsItOpenWithAScrim()
    {
        var state = Previewing();
        Assert.False(state.ScrimVisible);
        var step = state.PinOpen();
        Assert.True(step.Changed);
        Assert.Equal(RadialTimer.Cancel, step.Timer);
        Assert.Equal(RadialMenuMode.PinnedOpen, state.Mode);
        Assert.True(state.ScrimVisible);
        // The pointer leaving no longer starts a close.
        Assert.Equal(RadialTimer.Keep, state.PointerExited().Timer);
        Assert.False(state.CloseGraceElapsed().Changed);
        Assert.True(state.IsOpen);
    }

    [Fact]
    public void PinningDoesNothingWhenClosedOrAlreadyHeld()
    {
        var closed = new RadialMenuState();
        Assert.Equal(RadialStep.None, closed.PinOpen());
        Assert.False(closed.IsOpen);

        var held = new RadialMenuState();
        held.OrbClicked(0);
        Assert.Equal(RadialStep.None, held.PinOpen());
        Assert.Equal(RadialMenuMode.PinnedOpen, held.Mode);
    }

    [Fact]
    public void ClickingAHeldOrbClosesIt()
    {
        var state = new RadialMenuState();
        state.OrbClicked(0);
        state.OrbClicked(5);
        Assert.False(state.IsOpen);
        Assert.False(state.ScrimVisible);
    }

    [Fact]
    public void AHeldMenuIgnoresThePointerLeaving()
    {
        var state = new RadialMenuState();
        state.OrbClicked(0);
        Assert.Equal(RadialTimer.Keep, state.PointerExited().Timer);
        Assert.False(state.CloseGraceElapsed().Changed);
        Assert.True(state.IsOpen);
    }

    [Fact]
    public void TheThemeMenuKeepsTheRadialMenuUpUntilItCloses()
    {
        var state = Previewing();
        state.FlyoutOpened();
        Assert.Equal(RadialTimer.Keep, state.PointerExited().Timer);
        Assert.False(state.CloseGraceElapsed().Changed);
        Assert.False(state.SidebarEntered().Changed);
        Assert.True(state.IsOpen);
        Assert.True(state.FlyoutClosed().Changed);
        Assert.False(state.IsOpen);
    }

    [Fact]
    public void TheThemeMenuClosingLeavesTheMenuIfThePointerIsBackOnIt()
    {
        var state = Previewing();
        state.FlyoutOpened();
        state.SurfaceEntered();
        Assert.False(state.FlyoutClosed().Changed);
        Assert.True(state.IsOpen);
    }

    [Fact]
    public void EnteringTheSidebarClosesTheMenu()
    {
        var state = new RadialMenuState();
        state.OrbClicked(0);
        Assert.True(state.SidebarEntered().Changed);
        Assert.False(state.IsOpen);
        Assert.False(state.Close().Changed);
    }

    [Fact]
    public void PointerEnteringAChipWhileClosedDoesNothing()
    {
        var state = new RadialMenuState();
        Assert.Equal(RadialStep.None, state.SurfaceEntered());
        Assert.False(state.IsOpen);
    }

    private static RadialMenuState Previewing(long openedAt = 0)
    {
        var state = new RadialMenuState();
        state.OrbEntered();
        state.HoverIntentElapsed(openedAt);
        return state;
    }
}
