namespace TidyWindow.Next.Desktop;

/// <summary>The curve and the arithmetic behind <see cref="CollapsiblePanel"/>. Plain .NET so the tests can check them without WinUI.</summary>
internal static class RevealMath
{
    /// <summary>Fast take-off so a click feels instant, then a long soft landing (close to the cubic-bezier 0.16, 1, 0.3, 1 used on the compositor side).</summary>
    public static double ExpoOut(double t) => t <= 0 ? 0 : t >= 1 ? 1 : 1 - Math.Pow(1 - t, 3.8);

    /// <summary>How far through a <paramref name="durationMs"/> animation <paramref name="elapsedMs"/> is, 0..1. A zero or negative duration is already done.</summary>
    public static double Progress(double elapsedMs, double durationMs) => durationMs <= 0 ? 1 : Math.Clamp(elapsedMs / durationMs, 0, 1);

    /// <summary>
    /// The visible height at progress <paramref name="t"/>. Opening glides from where it started toward the child's full height (read live, as it
    /// is measured on the first frame); closing glides from where it started down to nothing. Starting from the current height is what makes a
    /// reversal mid-flight smooth.
    /// </summary>
    public static double Height(bool opening, double from, double full, double t)
    {
        var eased = ExpoOut(t);
        return opening ? from + (full - from) * eased : from * (1 - eased);
    }
}
