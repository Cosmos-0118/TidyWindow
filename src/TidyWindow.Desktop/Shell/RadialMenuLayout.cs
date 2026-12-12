namespace TidyWindow.Next.Desktop;

/// <summary>The utilities the orb offers, bottom to top in one column.</summary>
internal enum RadialItem { Settings, Appearance, Logs, Queue, Updates }

/// <summary>
/// Where one floating chip rests. <see cref="Left"/> and <see cref="Bottom"/> are the chip's left and bottom edges measured from the bottom-left corner of the shell;
/// <see cref="OriginX"/> and <see cref="OriginY"/> are how far (right and down are positive) the chip's left cap centre sits from the orb's centre, which is where it flies out from and back to.
/// </summary>
internal readonly record struct ChipSlot(double Left, double Bottom, double OriginX, double OriginY);

/// <summary>
/// The geometry of the utility orb and the chips that fan out around it, with no UI types so it can be tested on its own.
/// The orb is a 40px circle in the 56x64 pocket under the sidebar; the chips are 36px pills of one width on a uniform 44px pitch, stacked in a single straight column 8px to the right of the sidebar.
/// </summary>
internal static class RadialMenuLayout
{
    public const double PocketWidth = 56;
    public const double PocketHeight = 64;
    public const double OrbSize = 40;
    public const double OrbCenterX = 28;
    public const double OrbCenterBottom = 32;
    public const double ChipHeight = 36;
    public const double ChipPitch = 44;
    /// <summary>The left edge shared by every chip: an 8px gap right of the 56px sidebar rail.</summary>
    public const double ChipLeft = PocketWidth + 8;
    /// <summary>The width every chip shares, so each icon and each right edge lines up.</summary>
    public const double ChipWidth = 184;
    /// <summary>The right edge of the chip column.</summary>
    public const double ChipRight = ChipLeft + ChipWidth;
    /// <summary>The bottom edge of a chip whose centre is level with the orb's centre.</summary>
    public const double OrbChipBottom = OrbCenterBottom - ChipHeight / 2;
    /// <summary>The invisible hover bridge starts level with the orb's centre and reaches to the chip column's right edge.</summary>
    public const double BridgeLeft = OrbCenterX;
    public const double BridgeRight = ChipRight;

    public static IReadOnlyList<ChipSlot> Slots(int count)
    {
        var slots = new ChipSlot[Math.Max(0, count)];
        for (var i = 0; i < slots.Length; i++)
        {
            var bottom = OrbChipBottom + i * ChipPitch;
            slots[i] = new(ChipLeft, bottom, OrbCenterX - (ChipLeft + ChipHeight / 2), bottom - OrbChipBottom);
        }
        return slots;
    }

    /// <summary>How tall the hover bridge is: from the bottom of the shell to the top of the highest chip.</summary>
    public static double BridgeHeight(int count) => TotalHeight(count);

    /// <summary>Whether a point (x from the shell's left edge, y up from its bottom) is on the hover bridge, so the pointer can cross from the orb to any chip without a dead zone.</summary>
    public static bool BridgeContains(double x, double y, int count) => x >= BridgeLeft && x <= BridgeRight && y >= 0 && y <= BridgeHeight(count);

    /// <summary>The height from the bottom of the shell to the top of the highest chip.</summary>
    public static double TotalHeight(int count) => count <= 0 ? PocketHeight : OrbChipBottom + (count - 1) * ChipPitch + ChipHeight;
}

internal enum RadialMenuMode { Closed, HoverOpen, PinnedOpen }

/// <summary>What the host should do with its timers after a transition.</summary>
internal enum RadialTimer { Keep, Cancel, HoverIntent, CloseGrace }

/// <summary>The result of one transition: the timer to run, and whether the menu opened, closed or changed mode (so it should be redrawn).</summary>
internal readonly record struct RadialStep(RadialTimer Timer, bool Changed)
{
    public static readonly RadialStep None = new(RadialTimer.Keep, false);
}

/// <summary>
/// When the orb's menu is closed, previewed by hover, or held open by a click, and what each pointer, click and flyout event does about it.
/// Time is passed in by the caller so the rules can be tested without a clock.
/// </summary>
internal sealed class RadialMenuState
{
    /// <summary>How long the pointer rests on the orb before the menu previews.</summary>
    public const int HoverIntentMs = 140;
    /// <summary>How long the pointer may be away from the orb, chips and bridge before a hover preview closes.</summary>
    public const int CloseGraceMs = 260;
    /// <summary>A click this soon after a hover opened the menu keeps it open instead of closing it.</summary>
    public const int UpgradeWindowMs = 400;

    private long openedAt;

    public RadialMenuMode Mode { get; private set; }
    public bool FlyoutOpen { get; private set; }
    public bool PointerInside { get; private set; }
    public bool IsOpen => Mode != RadialMenuMode.Closed;
    /// <summary>The light-dismiss layer is only there once the menu is held open, so a hover preview never blocks a click on the page.</summary>
    public bool ScrimVisible => Mode == RadialMenuMode.PinnedOpen;

    public RadialStep OrbEntered()
    {
        PointerInside = true;
        return IsOpen ? new(RadialTimer.Cancel, false) : new(RadialTimer.HoverIntent, false);
    }

    /// <summary>The pointer reached a chip or the bridge between the orb and the chips.</summary>
    public RadialStep SurfaceEntered()
    {
        PointerInside = true;
        return IsOpen ? new(RadialTimer.Cancel, false) : RadialStep.None;
    }

    public RadialStep PointerExited()
    {
        PointerInside = false;
        return Mode switch
        {
            RadialMenuMode.Closed => new(RadialTimer.Cancel, false),
            RadialMenuMode.HoverOpen when !FlyoutOpen => new(RadialTimer.CloseGrace, false),
            _ => RadialStep.None
        };
    }

    public RadialStep HoverIntentElapsed(long nowMs)
    {
        if (Mode != RadialMenuMode.Closed || !PointerInside) return new(RadialTimer.Cancel, false);
        Mode = RadialMenuMode.HoverOpen;
        openedAt = nowMs;
        return new(RadialTimer.Cancel, true);
    }

    public RadialStep CloseGraceElapsed()
    {
        if (Mode != RadialMenuMode.HoverOpen || PointerInside || FlyoutOpen) return new(RadialTimer.Cancel, false);
        Mode = RadialMenuMode.Closed;
        return new(RadialTimer.Cancel, true);
    }

    public RadialStep OrbClicked(long nowMs)
    {
        if (Mode == RadialMenuMode.Closed || Mode == RadialMenuMode.HoverOpen && nowMs - openedAt < UpgradeWindowMs)
        {
            if (Mode == RadialMenuMode.Closed) openedAt = nowMs;
            Mode = RadialMenuMode.PinnedOpen;
        }
        else Mode = RadialMenuMode.Closed;
        return new(RadialTimer.Cancel, true);
    }

    /// <summary>Escape, the scrim, picking a page or the pointer entering the sidebar.</summary>
    public RadialStep Close()
    {
        PointerInside = false;
        if (Mode == RadialMenuMode.Closed) return new(RadialTimer.Cancel, false);
        Mode = RadialMenuMode.Closed;
        return new(RadialTimer.Cancel, true);
    }

    /// <summary>
    /// A chip whose result shows in the menu itself (Check for updates) was used: a hover preview becomes a held menu, so the person can watch it change before the pointer drifts away.
    /// Closed and already-held menus are left as they are.
    /// </summary>
    public RadialStep PinOpen()
    {
        if (Mode != RadialMenuMode.HoverOpen) return RadialStep.None;
        Mode = RadialMenuMode.PinnedOpen;
        return new(RadialTimer.Cancel, true);
    }

    /// <summary>The theme menu opened from a chip: the radial menu stays up behind it, whatever the pointer does.</summary>
    public RadialStep FlyoutOpened()
    {
        FlyoutOpen = true;
        return new(RadialTimer.Cancel, false);
    }

    /// <summary>The theme menu closed: the radial menu goes with it unless the pointer is back over the orb or chips.</summary>
    public RadialStep FlyoutClosed()
    {
        FlyoutOpen = false;
        if (Mode == RadialMenuMode.Closed || PointerInside) return RadialStep.None;
        Mode = RadialMenuMode.Closed;
        return new(RadialTimer.Cancel, true);
    }

    /// <summary>The pointer entered the main sidebar: the two never overlap, unless the theme menu is showing.</summary>
    public RadialStep SidebarEntered() => FlyoutOpen ? RadialStep.None : Close();
}
