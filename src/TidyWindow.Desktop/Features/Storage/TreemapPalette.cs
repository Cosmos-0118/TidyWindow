using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>How the Space Map tints its tiles: by the kind of file that fills them (and the key explains it), or one colour per folder so neighbours are easy to tell apart.</summary>
public enum TreemapColorMode { Category, Folder }

/// <summary>
/// Every colour one tile wears. Both fill and border are solid, so the map reads calmly at a glance and every swatch in the key matches its tiles exactly.
/// The small blocks inside a folder step cleanly between <see cref="NestedFill"/> and <see cref="NestedFillAlt"/>.
/// </summary>
internal readonly record struct TreemapTileStyle(
    ThemeColor Fill, ThemeColor Border, ThemeColor AccentBar,
    ThemeColor TitleText, ThemeColor SubtitleText, ThemeColor NestedFill, ThemeColor NestedFillAlt, ThemeColor NestedBorder);

/// <summary>
/// The colours of the Space Map, worked out from the theme in use. Plain .NET like <see cref="AppTheme"/>, so the contrast of every tile on every theme is checked by a test.
/// Each kind of file gets its own place on the colour wheel (so no two kinds can melt into one, which several themes' own status colours do), pulled a few degrees toward the
/// theme's matching status colour and given that colour's saturation, so the map still looks like it belongs to the theme. "By folder" walks a curated ring of jewel hues that
/// skips the olive and brown part of the wheel.
/// <para>
/// A tile is not the colour mixed into the card (that greys it out); it is the hue itself, solved for a target brightness, so every hue sits at the same depth: deep glass on a
/// dark theme, a fresh pastel on a light one. Warm hues are given a little more light, because a dark amber or orange reads as brown. The gradient runs from a slightly brighter,
/// slightly cooler upper left to a deeper, richer lower right; nothing is mixed with white, so nothing looks chalky.
/// </para>
/// </summary>
internal static class TreemapPalette
{
    /// <summary>The WCAG ratio the text on a tile must reach on every part of it.</summary>
    internal const double TextContrast = 4.5;
    /// <summary>The most a kind's hue follows the theme's own colour, in degrees. Its place on the wheel decides the rest.</summary>
    private const double MaxPull = 5;
    /// <summary>The most the folder ring turns toward the theme's accent, in degrees.</summary>
    private const double FolderPull = 6;

    private static readonly ThemeColor White = ThemeColor.FromRgb(0xFFFFFF), Black = ThemeColor.FromRgb(0x000000);
    // Neighbouring tiles of one kind differ by a little hue and lightness, always inside the kind's own family: the kind's own colour, then the four corners and the two
    // lightness-only steps, so two tiles side by side (an odd one and an even one) are as far apart as the family allows.
    private static readonly double[] SiblingHue = [0, 12, -12, 12, -12, 0, 0];
    private static readonly double[] SiblingLight = [0, 0.05, -0.05, -0.05, 0.05, 0.06, -0.06];

    /// <summary>
    /// The "by folder" ring, in the order folders get them: sapphire, amethyst, emerald, coral, sky, rose, amber, indigo, seafoam, orchid. Consecutive stops are at least 50
    /// degrees apart, so the biggest folders (which the layout puts side by side) never look alike, and no stop sits between 60 and 140 degrees, where dark tiles turn olive.
    /// </summary>
    private static readonly double[] FolderRing = [214, 272, 156, 12, 192, 332, 36, 244, 172, 302];

    /// <summary>Where a kind sits on the colour wheel, in degrees. Eight chromatic kinds at least 28 degrees apart, none in the olive band; the other two are tinted greys.</summary>
    private static double Slot(FileCategory category) => category switch
    {
        FileCategory.DiskImage => 10, FileCategory.Archive => 40, FileCategory.Image => 150, FileCategory.Code => 186,
        FileCategory.Document => 218, FileCategory.App => 252, FileCategory.Video => 288, FileCategory.Audio => 330, _ => 0
    };

    private static ThemeColor Anchor(FileCategory category, AppTheme theme) => category switch
    {
        FileCategory.Video => theme.Violet, FileCategory.Archive => theme.Warn, FileCategory.DiskImage or FileCategory.Audio => theme.Error, FileCategory.App => theme.Accent,
        FileCategory.Code or FileCategory.Document => theme.Info, FileCategory.Image => theme.Good, _ => theme.TextMuted
    };

    /// <summary>Whether a kind has a hue of its own (the system and "other" kinds are greys with a tint).</summary>
    internal static bool IsChromatic(FileCategory category) => category is not (FileCategory.System or FileCategory.Other);

    /// <summary>The colour of a kind of file: its dot in the key, and what its tiles are tinted with.</summary>
    internal static ThemeColor BaseOf(FileCategory category, AppTheme theme)
    {
        var light = theme.IsLight;
        if (category == FileCategory.System) return ThemeColor.FromHsl(212, 0.24, light ? 0.42 : 0.64);
        if (category == FileCategory.Other)
        {
            var (muted, saturation, _) = theme.TextMuted.ToHsl();
            return ThemeColor.FromHsl(saturation > 0.05 ? muted : 215, 0.10, light ? 0.50 : 0.58);
        }
        var (hue, s, l) = Anchor(category, theme).ToHsl();
        var slot = Slot(category);
        var pull = Math.Clamp((hue - slot + 540) % 360 - 180, -MaxPull, MaxPull);
        return ThemeColor.FromHsl(slot + pull, Vivid(s, light), Lit(l, light));
    }

    /// <summary>The colour of the <paramref name="index"/>th folder in "by folder" colouring: the curated ring, starting at the stop nearest the theme's accent and turned a few degrees toward it.</summary>
    internal static ThemeColor FolderBaseOf(AppTheme theme, int index)
    {
        var light = theme.IsLight;
        var (accentHue, _, _) = theme.Accent.ToHsl();
        var start = 0; var nearest = double.MaxValue;
        for (var i = 0; i < FolderRing.Length; i++)
        {
            var distance = ThemeColor.HueDistance(FolderRing[i], accentHue);
            if (distance < nearest) { nearest = distance; start = i; }
        }
        var pull = Math.Clamp((accentHue - FolderRing[start] + 540) % 360 - 180, -FolderPull, FolderPull);
        double s = 0, l = 0;
        foreach (var anchor in new[] { theme.Accent, theme.Good, theme.Info, theme.Warn, theme.Violet }) { var (_, anchorS, anchorL) = anchor.ToHsl(); s += anchorS / 5; l += anchorL / 5; }
        var stop = FolderRing[((start + index) % FolderRing.Length + FolderRing.Length) % FolderRing.Length];
        // Warm stops barely follow the accent: a few degrees toward yellow is enough to turn amber olive on a dark card.
        var hue = stop + pull * (1 - Warmth(stop) * 0.8);
        return ThemeColor.FromHsl(hue, Vivid(s, light), Lit(l, light));
    }

    private static double Vivid(double saturation, bool light) => Math.Clamp(saturation, light ? 0.55 : 0.58, light ? 0.82 : 0.84);
    private static double Lit(double lightness, bool light) => light ? Math.Clamp(lightness, 0.38, 0.50) : Math.Clamp(lightness, 0.60, 0.70);

    /// <summary>The colour a kind's tile gets when it has the <paramref name="siblingIndex"/>th place among tiles of its kind. The first is the kind's own colour.</summary>
    private static ThemeColor Sibling(ThemeColor color, int siblingIndex)
    {
        var at = (siblingIndex % SiblingHue.Length + SiblingHue.Length) % SiblingHue.Length;
        if (at == 0) return color;
        var (h, s, l) = color.ToHsl();
        return ThemeColor.FromHsl(h + SiblingHue[at], s, l + SiblingLight[at]);
    }

    /// <summary>How warm a hue is, 0 to 1: full at amber, nothing past orange-red or yellow-green. Warm tiles get a little more light so they read as gold, not brown.</summary>
    private static double Warmth(double hue) => Math.Max(0, 1 - ThemeColor.HueDistance(hue, 44) / 34);

    /// <summary>The colour of a hue and saturation whose WCAG luminance is as close to <paramref name="luminance"/> as lightness allows.</summary>
    internal static ThemeColor Solve(double hue, double saturation, double luminance)
    {
        saturation = Math.Clamp(saturation, 0, 1);
        luminance = Math.Clamp(luminance, 0.002, 0.95);
        double low = 0, high = 1;
        for (var i = 0; i < 18; i++)
        {
            var mid = (low + high) / 2;
            if (ThemeColor.FromHsl(hue, saturation, mid).Luminance < luminance) low = mid; else high = mid;
        }
        return ThemeColor.FromHsl(hue, saturation, (low + high) / 2);
    }

    /// <summary>The exact solid fill and hairline border that tiles of <paramref name="category"/> wear at rest, so the file-type key matches the map one to one.</summary>
    internal static (ThemeColor Fill, ThemeColor Border) SwatchOf(FileCategory category, AppTheme theme)
    {
        var style = Style(new TreemapTile(0, "", "", 1, category, true, false, 0, 0, 100, 100), theme, TreemapColorMode.Category, 0, hover: false);
        return (style.Fill, style.Border);
    }

    /// <summary>
    /// How one tile is painted. <paramref name="siblingIndex"/> is its rank among the tiles drawn; <paramref name="dimmed"/> quietens it while another tile has the pointer. The
    /// title and subtitle reach <see cref="TextContrast"/> on the tile fill and on both kinds of small block nested inside it.
    /// </summary>
    internal static TreemapTileStyle Style(TreemapTile tile, AppTheme theme, TreemapColorMode mode, int siblingIndex, bool hover, bool dimmed = false)
    {
        var light = theme.IsLight;
        ThemeColor accent, fill, border, inset, insetAlt, insetBorder;
        if (tile.IsOther)
        {
            // What is left over sits back: the recessed surface of the page, no tint, a quiet hairline.
            accent = theme.TextMuted;
            fill = hover ? theme.Tray.Mix(theme.Hover, 0.5) : theme.Tray;
            border = theme.Border.Mix(fill, hover ? 0.1 : 0.45);
            inset = insetAlt = fill.Mix(theme.Border, 0.2);
            insetBorder = border;
        }
        else
        {
            accent = mode == TreemapColorMode.Folder ? FolderBaseOf(theme, siblingIndex) : Sibling(BaseOf(tile.Category, theme), siblingIndex);
            var (h, s, l) = accent.ToHsl();
            var warm = Warmth(h);
            if (light)
            {
                // Fresh solid pastels with the theme's dark text and a calm, slightly deeper hairline border of the same hue.
                var fs = s < 0.3 ? s * 0.9 : Math.Clamp(s * 0.80, 0.42, 0.76);
                var target = (0.52 + 0.08 * warm) * (1 + (l - 0.44) * 1.6);
                if (hover) { target *= 0.90; fs = Math.Min(fs + 0.06, 0.85); }
                if (dimmed) { target = 1 - (1 - target) * 0.72; fs *= 0.70; }
                fill = Solve(h, fs, Math.Min(target, 0.86));
                border = Solve(h, Math.Min(fs + 0.08, 0.9), hover ? target * 0.26 : dimmed ? target * 0.62 : target * 0.50);
                inset = Solve(h + 2, fs * 0.70, Math.Min(target * 1.20, 0.9));
                insetAlt = Solve(h - 6, fs * 0.78, Math.Min(target * 1.12, 0.88));
                insetBorder = Solve(h, fs, target * 0.66);
            }
            else
            {
                // Calm, solid deep tones: solved for one depth (warm hues a touch brighter so amber never reads as brown) with a quiet low-chroma hairline.
                // Greys (the system and "other" kinds) keep their own faint tint; forcing colour into them turns a warm grey brown.
                var fs = s < 0.3 ? s * 0.9 : Math.Clamp(s * 0.64, 0.30, 0.50);
                var target = (0.082 + 0.082 * warm) * (1 + (l - 0.64) * 2.0);
                if (hover) { target *= 1.24; fs = Math.Min(fs + 0.08, 0.66); }
                if (dimmed) { target *= 0.76; fs *= 0.72; }
                fill = Solve(h, fs, 0.18 * Math.Tanh(target / 0.18));
                border = hover ? Solve(h, Math.Min(fs + 0.14, 0.72), Math.Min(target * 2.35, 0.32)) : Solve(h, fs * 0.52, dimmed ? target * 1.15 : target * 1.32);
                // The blocks inside a folder are etched partitions of it, not cards on it: barely off the fill, outlined by a whisper.
                inset = Solve(h + 2, fs * 0.78, target * 0.74);
                insetAlt = Solve(h - 4, fs * 0.82, target * 0.86);
                insetBorder = Solve(h, fs * 0.40, target * 1.16);
            }
        }

        // Text: the theme's own, moved toward black or white only as far as the contrast needs. When even that is not enough the surfaces themselves are pushed the other way.
        ThemeColor title = theme.TextPrimary, subtitle = theme.TextMuted;
        for (var attempt = 0; attempt < 14; attempt++)
        {
            var pole = Worst(White, fill, inset, insetAlt) >= Worst(Black, fill, inset, insetAlt) ? White : Black;
            var found = false;
            for (var step = 0; step <= 10 && !found; step++)
            {
                title = theme.TextPrimary.Mix(pole, step / 10.0);
                found = Worst(title, fill, inset, insetAlt) >= TextContrast;
            }
            if (found) break;
            var away = pole == White ? Black : White;
            fill = fill.Mix(away, 0.10); inset = inset.Mix(away, 0.10); insetAlt = insetAlt.Mix(away, 0.10);
        }
        for (var step = 1; step <= 10 && Worst(subtitle, fill, inset, insetAlt) < TextContrast; step++) subtitle = theme.TextMuted.Mix(title, step / 10.0);

        return new TreemapTileStyle(fill, border, hover ? accent.Mix(White, 0.12) : accent, title, subtitle, inset, insetAlt, insetBorder);
    }

    private static double Worst(ThemeColor text, ThemeColor fill, ThemeColor inset, ThemeColor insetAlt) =>
        Math.Min(ThemeColor.Contrast(text, fill), Math.Min(ThemeColor.Contrast(text, inset), ThemeColor.Contrast(text, insetAlt)));
}
