using System.Runtime.CompilerServices;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>How the Space Map tints its tiles: by the kind of file that fills them (and the key explains it), or one colour per folder so neighbours are easy to tell apart.</summary>
public enum TreemapColorMode { Category, Folder }

/// <summary>
/// Every colour one tile wears. The tile is a soft diagonal glass: <see cref="FillTop"/> is its lit upper left and <see cref="Fill"/> its resting lower right, which is also the
/// colour the key swatch shows. The small blocks inside a folder step cleanly between <see cref="NestedFill"/> and <see cref="NestedFillAlt"/>.
/// </summary>
internal readonly record struct TreemapTileStyle(
    ThemeColor Fill, ThemeColor FillTop, ThemeColor Border, ThemeColor AccentBar,
    ThemeColor TitleText, ThemeColor SubtitleText, ThemeColor NestedFill, ThemeColor NestedFillAlt, ThemeColor NestedBorder);

/// <summary>
/// The colours of the Space Map, worked out from the theme in use. Plain .NET like <see cref="AppTheme"/>, so the contrast of every tile on every theme is checked by a test.
/// <para>
/// The hues are the theme's own: apps wear its accent, videos its violet, code its info colour, images its green, archives its amber, disk images its red, and documents and audio
/// sit on the OKLCH arcs between those. Where two of them collide (several themes use one blue for three roles) a small, deterministic pass pushes only the colliding ones apart so
/// every kind keeps a hue of its own; the yellow-green band, where a dark tile turns olive, is cut out of the wheel altogether. All of it is done in OKLCH, so equal steps look equal,
/// and the chroma follows the theme's own: Nord and Rosé Pine stay silky, Tokyo Night and Dracula stay crisp.
/// </para>
/// <para>
/// A tile is not a paint slab. Its fill is a tint of that luminous accent in OKLab over the theme's own elevated surface (smoked glass on a dark theme, an airy editorial wash on a
/// light one), so every tile carries the mood of the theme it sits in. The luminous accent itself shows in the tile's dot and on its hovered border.
/// </para>
/// </summary>
internal static class TreemapPalette
{
    /// <summary>The WCAG ratio the text on a tile must reach on every part of it.</summary>
    internal const double TextContrast = 4.5;

    // The yellow-green stretch of the OKLCH wheel (from amber to green) is not used: a dark tile of that hue is olive. Hues are separated along the rest of the wheel, with the band as a wall.
    private const double BandStart = 74, BandEnd = 138, Span = 360 - (BandEnd - BandStart);
    private const double CategorySeparation = 26, FolderSeparation = 22;
    private const double AmberMin = 48, AmberMax = 72;
    private const int FolderStops = 10;

    private static readonly ThemeColor White = ThemeColor.FromRgb(0xFFFFFF), Black = ThemeColor.FromRgb(0x000000);
    private static readonly FileCategory[] Hued =
        [FileCategory.App, FileCategory.Video, FileCategory.Code, FileCategory.Image, FileCategory.Archive, FileCategory.DiskImage, FileCategory.Document, FileCategory.Audio];
    // Neighbouring tiles of one kind differ by a tiny, safe hue step and a little lightness, always inside the kind's own family; an odd one and an even one are the furthest apart.
    private static readonly double[] SiblingHue = [0, 5, -5, 5, -5, 0, 0];
    private static readonly double[] SiblingLight = [0, 0.028, -0.028, 0.05, -0.05, 0.014, -0.014];

    private sealed record Wheel(Dictionary<FileCategory, double> Hues, double[] Folder, double Chroma, ThemeColor System, ThemeColor Other);

    private static readonly ConditionalWeakTable<AppTheme, Wheel> Wheels = new();

    private static Wheel WheelOf(AppTheme theme) => Wheels.GetValue(theme, BuildWheel);

    // ---- The wheel of a theme ----

    private static double Wrap(double hue) => (hue % 360 + 360) % 360;

    private static bool InBand(double hue) { hue = Wrap(hue); return hue > BandStart && hue < BandEnd; }

    /// <summary>The hue itself, or the nearer edge of the yellow-green band when it falls inside it.</summary>
    private static double Allowed(double hue)
    {
        hue = Wrap(hue);
        return !InBand(hue) ? hue : hue - BandStart < BandEnd - hue ? BandStart : BandEnd;
    }

    /// <summary>The signed short way from one hue to another, -180 to 180.</summary>
    private static double Arc(double from, double to) => (to - from + 540) % 360 - 180;

    private static double Bridge(double first, double second) => Wrap(first + Arc(first, second) / 2);

    /// <summary>A hue's place along the allowed stretch of the wheel: 0 at the green edge of the band, running round through blue and red to the amber edge at <see cref="Span"/>.</summary>
    private static double ToSpan(double hue)
    {
        var s = Wrap(hue - BandEnd);
        return s <= Span ? s : s - Span < 360 - s ? Span : 0;
    }

    private static double FromSpan(double s) => Wrap(s + BandEnd);

    /// <summary>How warm a hue is, 0 to 1: full at amber-orange, nothing past red or yellow.</summary>
    private static double Warmth(double hue) => Math.Max(0, 1 - ThemeColor.HueDistance(hue, 62) / 30);

    /// <summary>The amber of a theme: its warning colour, kept between orange and gold. Yellow and lime warnings are pulled back to gold, never forward into green.</summary>
    private static double AmberOf(ThemeColor warn)
    {
        var (_, _, hue) = warn.ToOklch();
        if (hue is >= AmberMin and <= AmberMax) return hue;
        if (hue is > AmberMax and < 125) return AmberMax;
        return hue is > 125 and < 330 ? 62 : AmberMin;
    }

    /// <summary>
    /// Moves the fewest hues the least distance until every neighbouring pair is at least <paramref name="separation"/> apart along the allowed stretch of the wheel (the band is a wall,
    /// not a shortcut). A hue with a mobility of 0 stays where it is and the others give way to it; two hues that already clear each other are never touched, so a theme's true
    /// colours survive wherever they do not collide.
    /// </summary>
    private static double[] Separate(double[] hues, double[] mobility, double separation)
    {
        var count = hues.Length;
        var s = hues.Select(ToSpan).ToArray();
        var order = new int[count];
        for (var pass = 0; pass < 500; pass++)
        {
            for (var i = 0; i < count; i++) order[i] = i;
            Array.Sort(order, (a, b) => s[a].CompareTo(s[b]));
            var moved = false;
            for (var k = 0; k < count - 1; k++)
            {
                int i = order[k], j = order[k + 1];
                var gap = s[j] - s[i];
                if (gap >= separation - 1e-6) continue;
                // A hue against the wall cannot give way into it, so the other one does, pinned or not.
                double wi = s[i] > 0 ? mobility[i] : 0, wj = s[j] < Span ? mobility[j] : 0;
                if (wi + wj <= 0) { wi = s[i] > 0 ? 1 : 0; wj = s[j] < Span ? 1 : 0; }
                var total = wi + wj;
                if (total <= 0) continue;
                var deficit = separation - gap;
                s[i] -= deficit * wi / total;
                s[j] += deficit * wj / total;
                moved = true;
            }
            for (var i = 0; i < count; i++) s[i] = Math.Clamp(s[i], 0, Span);
            if (!moved) break;
        }
        return s.Select(FromSpan).ToArray();
    }

    /// <summary>The smallest distance between two neighbouring hues along the allowed stretch of the wheel.</summary>
    private static double MinGap(double[] hues)
    {
        var s = hues.Select(ToSpan).OrderBy(x => x).ToArray();
        return Enumerable.Range(0, s.Length - 1).Min(i => s[i + 1] - s[i]);
    }

    private static Wheel BuildWheel(AppTheme theme)
    {
        var accent = theme.Accent.ToOklch(); var info = theme.Info.ToOklch(); var violet = theme.Violet.ToOklch();
        var good = theme.Good.ToOklch(); var error = theme.Error.ToOklch();
        // The theme's chroma signature: how colourful its own status colours are, softly mapped to a refined band so a muted theme keeps its pastel and a vivid one never glares.
        var mean = new[] { accent.C, info.C, violet.C, good.C, theme.Warn.ToOklch().C, error.C }.Average();
        var chroma = 0.07 + 0.07 * Math.Clamp((mean - 0.04) / 0.18, 0, 1);

        var amber = AmberOf(theme.Warn);
        double app = Allowed(accent.H), video = Allowed(violet.H), code = Allowed(info.H), image = Allowed(good.H), disk = Allowed(error.H);
        double[] wanted = [app, video, code, image, amber, disk, Allowed(Bridge(info.H, good.H)), Allowed(Bridge(violet.H, error.H))];
        var hues = Separate(wanted, [0.35, 1, 1, 1, 0, 1, 0.7, 0.7], CategorySeparation);

        // "By folder": the theme's own six chromatic anchors plus four midpoints in its widest gaps, spread apart, then walked in strides of three so consecutive folders are far apart.
        double[] anchors = [app, code, image, disk, video, amber];
        var along = anchors.Select(ToSpan).OrderBy(x => x).ToArray();
        var midpoints = Enumerable.Range(0, along.Length - 1)
            .Select(i => (Start: along[i], Gap: along[i + 1] - along[i]))
            .OrderByDescending(x => x.Gap).Take(FolderStops - anchors.Length).Select(x => FromSpan(x.Start + x.Gap / 2));
        var chord = Separate([.. anchors, .. midpoints], [0, 1, 1, 1, 1, 1, 1, 1, 1, 1], FolderSeparation);
        if (MinGap(chord) < FolderSeparation - 0.5)
        {
            // The anchors were squeezed against the wall or the accent, and neither can be stepped over: start again from evenly spread stops, with the accent in the nearest slot.
            var accentAt = ToSpan(app);
            var slots = Enumerable.Range(0, FolderStops).Select(i => Span * i / (FolderStops - 1)).OrderBy(x => Math.Abs(x - accentAt)).Skip(1).Select(FromSpan);
            chord = Separate([app, .. slots], [0, 1, 1, 1, 1, 1, 1, 1, 1, 1], FolderSeparation);
        }
        var sorted = Enumerable.Range(0, FolderStops).OrderBy(i => ToSpan(chord[i])).ToArray();
        var first = Array.IndexOf(sorted, 0);
        var folder = Enumerable.Range(0, FolderStops).Select(k => chord[sorted[(first + 3 * k) % FolderStops]]).ToArray();

        var (_, elevatedChroma, elevatedHue) = theme.Elevated.ToOklch();
        var slateHue = elevatedChroma > 0.008 ? elevatedHue : 255;
        var system = ThemeColor.FromOklch(theme.IsLight ? 0.54 : 0.70, 0.034, slateHue + Arc(slateHue, 255) * 0.4);
        var (_, mutedChroma, mutedHue) = theme.TextMuted.ToOklch();
        var other = ThemeColor.FromOklch(theme.IsLight ? 0.50 : 0.62, Math.Min(mutedChroma, 0.022), mutedChroma > 0.006 ? mutedHue : slateHue);

        return new Wheel(Hued.Zip(hues).ToDictionary(x => x.First, x => x.Second), folder, chroma, system, other);
    }

    /// <summary>The luminous colour of a hue on this theme: bright and clear on a dark one, deeper on a light one, warm hues a touch lighter so amber reads as gold, not brown.</summary>
    private static ThemeColor Luminous(double hue, double chroma, bool light) =>
        ThemeColor.FromOklch(light ? 0.60 : 0.76 + 0.03 * Warmth(hue), chroma, hue);

    /// <summary>Whether a kind has a hue of its own (the system and "other" kinds are tinted greys).</summary>
    internal static bool IsChromatic(FileCategory category) => category is not (FileCategory.System or FileCategory.Other);

    /// <summary>The luminous colour of a kind of file: its accent dot, and what its tiles are tinted with.</summary>
    internal static ThemeColor BaseOf(FileCategory category, AppTheme theme)
    {
        var wheel = WheelOf(theme);
        return category switch
        {
            FileCategory.System => wheel.System,
            FileCategory.Other => wheel.Other,
            _ => Luminous(wheel.Hues[category], wheel.Chroma, theme.IsLight)
        };
    }

    /// <summary>The luminous colour of the <paramref name="index"/>th folder in "by folder" colouring. The largest folder wears the theme's own accent; the rest follow its chord.</summary>
    internal static ThemeColor FolderBaseOf(AppTheme theme, int index)
    {
        var wheel = WheelOf(theme);
        return Luminous(wheel.Folder[(index % FolderStops + FolderStops) % FolderStops], wheel.Chroma, theme.IsLight);
    }

    /// <summary>A hue stepped by a few degrees without ever drifting toward olive: warm hues only turn toward red, and a step into the yellow-green band turns the other way.</summary>
    private static double Nudge(double hue, double step)
    {
        if (Warmth(hue) > 0.2) step = -Math.Abs(step);
        var next = hue + step;
        if (InBand(next)) next = hue - step;
        return InBand(next) ? hue : Wrap(next);
    }

    /// <summary>The exact solid fill and hairline border that tiles of <paramref name="category"/> wear at rest, so the file-type key matches the map one to one.</summary>
    internal static (ThemeColor Fill, ThemeColor Border) SwatchOf(FileCategory category, AppTheme theme)
    {
        var style = Style(new TreemapTile(0, "", "", 1, category, true, false, 0, 0, 100, 100), theme, TreemapColorMode.Category, 0, hover: false);
        return (style.Fill, style.Border);
    }

    /// <summary>
    /// How one tile is painted. <paramref name="siblingIndex"/> is its rank among the tiles of its kind (in "by folder" colouring, among all folders); <paramref name="dimmed"/> quietens
    /// it while another tile has the pointer. The title and subtitle reach <see cref="TextContrast"/> on both ends of the fill and on both kinds of small block nested inside it.
    /// </summary>
    internal static TreemapTileStyle Style(TreemapTile tile, AppTheme theme, TreemapColorMode mode, int siblingIndex, bool hover, bool dimmed = false)
    {
        var light = theme.IsLight;
        ThemeColor accent, fill, fillTop, border, inset, insetAlt, insetBorder;
        if (tile.IsOther)
        {
            // What is left over sits back: the recessed surface of the page, no tint, a quiet hairline.
            accent = theme.TextMuted;
            fill = fillTop = hover ? theme.Tray.MixOklab(theme.Hover, 0.5) : theme.Tray;
            border = theme.Border.MixOklab(fill, hover ? 0.1 : 0.45);
            inset = insetAlt = fill.MixOklab(theme.Border, 0.2);
            insetBorder = border;
        }
        else
        {
            var folderMode = mode == TreemapColorMode.Folder;
            var at = (siblingIndex % SiblingHue.Length + SiblingHue.Length) % SiblingHue.Length;
            var lift = folderMode ? 0 : SiblingLight[at] * (light ? 0.8 : 1);
            accent = folderMode ? FolderBaseOf(theme, siblingIndex) : BaseOf(tile.Category, theme);
            var (accentL, accentC, accentH) = accent.ToOklch();
            if (!folderMode && IsChromatic(tile.Category) && SiblingHue[at] != 0)
            {
                accentH = Nudge(accentH, SiblingHue[at]);
                accent = ThemeColor.FromOklch(accentL, accentC, accentH);
            }

            // The ground is the theme's own surface: the elevated card on a dark theme, the paper on a light one.
            var ground = light ? theme.Canvas.MixOklab(theme.Panel, 0.35) : theme.Panel.MixOklab(theme.Elevated, 0.45);
            var (groundL, _, _) = ground.ToOklch();
            var tint = (light ? 0.17 : 0.26) + (hover ? (light ? 0.09 : 0.08) : 0);
            if (dimmed) tint *= 0.55;
            var (mixedL, mixedC, mixedH) = ground.MixOklab(accent, tint).ToOklch();

            // The blend keeps the ground's mood; where the ground would hijack the hue, the accent's own is used. Warm hues turn toward copper, never toward khaki.
            var hue = Allowed(ThemeColor.HueDistance(mixedH, accentH) <= 30 && mixedC > 0.01 ? mixedH : accentH);
            var warmth = Warmth(hue);
            if (warmth > 0) hue = Wrap(54 + Arc(54, hue) * (1 - 0.5 * warmth));
            var chroma = Math.Max(mixedC, accentC * (light ? 0.30 : 0.40)) * (hover ? 1.15 : 1) * (dimmed ? 0.6 : 1);

            double fillL;
            if (light) fillL = mixedL - (hover ? 0.03 : 0);
            else fillL = groundL + 0.085 + 0.012 * warmth + (hover ? 0.045 : 0);
            if (dimmed) fillL = groundL + (fillL - groundL) * 0.5;
            fillL = Math.Clamp(fillL + lift, 0.08, 0.97);

            fill = ThemeColor.FromOklch(fillL, chroma, hue);
            var (settledL, settledC, settledH) = fill.ToOklch();
            fillTop = light
                ? ThemeColor.FromOklch(Math.Min(settledL + 0.018, 0.985), settledC * 0.95, settledH)
                : ThemeColor.FromOklch(settledL + 0.032, settledC * 1.12, settledH);

            // The hairline is the fill moved toward the accent: calm at rest, clearer and further from the card on hover.
            var deep = light ? ThemeColor.FromOklch(0.50, accentC, accentH) : accent;
            border = fill.MixOklab(deep, hover ? 0.55 : dimmed ? 0.20 : 0.30);
            // The blocks inside a folder are etched partitions of it, not cards on it: barely off the fill, outlined by a whisper.
            if (light)
            {
                inset = fill.MixOklab(deep, 0.07); insetAlt = fill.MixOklab(White, 0.30); insetBorder = fill.MixOklab(deep, 0.20);
            }
            else
            {
                inset = fill.MixOklab(theme.Canvas, 0.30); insetAlt = fill.MixOklab(theme.Canvas, 0.14); insetBorder = fill.MixOklab(accent, 0.14);
            }

            if (hover) accent = ThemeColor.FromOklch(light ? accentL - 0.03 : accentL + 0.04, accentC * 1.05, accentH);
            else if (dimmed) accent = accent.MixOklab(ground, 0.3);
        }

        // Text: the theme's own, moved toward black or white only as far as the contrast needs. When even that is not enough the surfaces themselves are pushed the other way.
        ThemeColor title = theme.TextPrimary, subtitle = theme.TextMuted;
        for (var attempt = 0; attempt < 14; attempt++)
        {
            var pole = Worst(White, fill, fillTop, inset, insetAlt) >= Worst(Black, fill, fillTop, inset, insetAlt) ? White : Black;
            var found = false;
            for (var step = 0; step <= 10 && !found; step++)
            {
                title = theme.TextPrimary.Mix(pole, step / 10.0);
                found = Worst(title, fill, fillTop, inset, insetAlt) >= TextContrast;
            }
            if (found) break;
            var away = pole == White ? Black : White;
            fill = fill.Mix(away, 0.10); fillTop = fillTop.Mix(away, 0.10); inset = inset.Mix(away, 0.10); insetAlt = insetAlt.Mix(away, 0.10);
        }
        for (var step = 1; step <= 10 && Worst(subtitle, fill, fillTop, inset, insetAlt) < TextContrast; step++) subtitle = theme.TextMuted.Mix(title, step / 10.0);

        return new TreemapTileStyle(fill, fillTop, border, accent, title, subtitle, inset, insetAlt, insetBorder);
    }

    private static double Worst(ThemeColor text, ThemeColor fill, ThemeColor fillTop, ThemeColor inset, ThemeColor insetAlt) =>
        Math.Min(Math.Min(ThemeColor.Contrast(text, fill), ThemeColor.Contrast(text, fillTop)), Math.Min(ThemeColor.Contrast(text, inset), ThemeColor.Contrast(text, insetAlt)));
}
