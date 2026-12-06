namespace TidyWindow.Next.Desktop;

/// <summary>
/// The one decision the page header makes: do the title, the tabs and the actions fit on a single row, or do the tabs drop onto a second row?
/// It works from the natural widths of the three parts (measured without any limit), so the answer does not depend on where the tabs currently sit.
/// </summary>
internal static class HeaderLayout
{
    /// <summary>Space (including the 1px vertical separator) between the title and the tabs.</summary>
    public const double TabsGap = 29;
    /// <summary>Space between the tabs and the actions.</summary>
    public const double ActionsGap = 16;
    /// <summary>Once wrapped, the header only goes back to one row when it would fit with this much to spare, so a width right on the edge cannot flip it back and forth.</summary>
    public const double Hysteresis = 12;

    public static double RequiredWidth(double title, double tabs, double actions) =>
        title + (tabs > 0 ? TabsGap + tabs : 0) + (actions > 0 ? ActionsGap + actions : 0);

    public static bool ShouldWrap(double available, double title, double tabs, double actions, bool currentlyWrapped = false)
    {
        if (tabs <= 0 || available <= 0) return false;
        var required = RequiredWidth(title, tabs, actions);
        return currentlyWrapped ? required + Hysteresis > available : required > available;
    }
}
