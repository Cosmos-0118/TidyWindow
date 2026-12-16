using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class TreemapPaletteTests
{
    private static readonly FileCategory[] Chromatic = [.. Enum.GetValues<FileCategory>().Where(TreemapPalette.IsChromatic)];

    public static TheoryData<string> ThemeIds => [.. ThemeCatalog.All.Select(x => x.Id)];

    private static AppTheme Theme(string id) => ThemeCatalog.All.Single(x => x.Id == id);

    private static TreemapTile Tile(FileCategory category, bool other = false, bool folder = true) =>
        new(1, other ? SquarifiedTreemap.OtherName : "tile", "1 MB", 0.2, category, folder, other, 0, 0, 200, 120);

    private static double Hue(ThemeColor color) => color.ToOklch().H;

    /// <summary>The yellow-green stretch of the wheel where a dark tile turns olive (with a few degrees of room for 8-bit rounding of faint colours).</summary>
    private static bool IsOlive(ThemeColor color, double minChroma = 0) => color.ToOklch() is var (_, c, h) && c >= minChroma && h is > 80 and < 132;

    private static double Distance(ThemeColor first, ThemeColor second)
    {
        var (l1, a1, b1) = first.ToOklab(); var (l2, a2, b2) = second.ToOklab();
        return Math.Sqrt((l1 - l2) * (l1 - l2) + (a1 - a2) * (a1 - a2) + (b1 - b2) * (b1 - b2));
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void TextIsReadableOnEveryPartOfEveryTile(string id)
    {
        var theme = Theme(id);
        foreach (var category in Enum.GetValues<FileCategory>())
            foreach (var mode in Enum.GetValues<TreemapColorMode>())
                foreach (var hover in new[] { false, true })
                    foreach (var dimmed in new[] { false, true })
                        for (var sibling = 0; sibling < 12; sibling++)
                            foreach (var other in new[] { false, true })
                            {
                                var style = TreemapPalette.Style(Tile(category, other), theme, mode, sibling, hover, dimmed);
                                var where = $"{id} {category} {mode} hover={hover} dimmed={dimmed} #{sibling} other={other}";
                                foreach (var (name, surface) in new[] { ("fill", style.Fill), ("top of the fill", style.FillTop), ("nested block", style.NestedFill), ("second nested block", style.NestedFillAlt) })
                                {
                                    Assert.True(ThemeColor.Contrast(style.TitleText, surface) >= TreemapPalette.TextContrast, $"{where}: title on {name} {ThemeColor.Contrast(style.TitleText, surface):0.00}");
                                    Assert.True(ThemeColor.Contrast(style.SubtitleText, surface) >= TreemapPalette.TextContrast, $"{where}: subtitle on {name} {ThemeColor.Contrast(style.SubtitleText, surface):0.00}");
                                }
                            }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void NoTwoKindsOfFileShareAHue(string id)
    {
        var theme = Theme(id);
        var hues = Chromatic.Select(x => (Category: x, Hue: Hue(TreemapPalette.BaseOf(x, theme)))).ToList();
        Assert.Equal(8, hues.Count);
        for (var i = 0; i < hues.Count; i++)
            for (var j = i + 1; j < hues.Count; j++)
                Assert.True(ThemeColor.HueDistance(hues[i].Hue, hues[j].Hue) >= 22, $"{id}: {hues[i].Category} and {hues[j].Category} are {ThemeColor.HueDistance(hues[i].Hue, hues[j].Hue):0}° apart");
        // And so no two kinds can melt into one on the map either.
        Assert.Equal(8, Chromatic.Select(x => TreemapPalette.Style(Tile(x), theme, TreemapColorMode.Category, 0, hover: false).Fill).Distinct().Count());
    }

    [Theory]
    [InlineData("tokyo-night")]
    [InlineData("one-dark-pro")]
    [InlineData("rose-pine")]
    [InlineData("dracula")]
    public void ThemesWhoseStatusColoursCollideStillGiveCodeAndDocumentsAndAppsTheirOwnColours(string id)
    {
        var theme = Theme(id);
        // These themes use nearly one colour for Accent and Info, which is what made the old map look all one blue and grey.
        var app = TreemapPalette.BaseOf(FileCategory.App, theme); var code = TreemapPalette.BaseOf(FileCategory.Code, theme); var document = TreemapPalette.BaseOf(FileCategory.Document, theme);
        Assert.True(ThemeColor.HueDistance(Hue(app), Hue(code)) >= 22);
        Assert.True(ThemeColor.HueDistance(Hue(code), Hue(document)) >= 22);
        Assert.True(ThemeColor.HueDistance(Hue(app), Hue(document)) >= 22);
        Assert.Equal(10, Enum.GetValues<FileCategory>().Select(x => TreemapPalette.BaseOf(x, theme)).Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void TheKeyColourMatchesTheRestingTileFillAndBorderExactly(string id)
    {
        var theme = Theme(id);
        foreach (var category in Enum.GetValues<FileCategory>())
        {
            var style = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: false);
            var swatch = TreemapPalette.SwatchOf(category, theme);
            Assert.Equal(style.Fill, swatch.Fill);
            Assert.Equal(style.Border, swatch.Border);
        }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void NeighbouringTilesOfOneKindAreToldApartButStayInTheKindsFamily(string id)
    {
        var theme = Theme(id);
        foreach (var category in Chromatic)
        {
            var styles = Enumerable.Range(0, 7).Select(i => TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, i, hover: false)).ToList();
            Assert.Equal(7, styles.Select(x => x.Fill).Distinct().Count());
            var (homeL, _, homeH) = TreemapPalette.BaseOf(category, theme).ToOklch();
            foreach (var style in styles)
            {
                var (l, _, h) = style.AccentBar.ToOklch();
                Assert.True(ThemeColor.HueDistance(h, homeH) <= 8, $"{id} {category}: {h:0}° vs {homeH:0}°");
                Assert.True(Math.Abs(l - homeL) <= 0.03, $"{id} {category}");
                Assert.False(IsOlive(style.AccentBar, 0.05), $"{id} {category}: sibling {style.AccentBar.Hex} drifted toward olive");
            }
        }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void ByFolderGivesTenDifferentColoursAndNeighboursDiffer(string id)
    {
        var theme = Theme(id);
        var tiles = Enumerable.Range(0, 10).Select(i => TreemapPalette.Style(Tile(FileCategory.Code), theme, TreemapColorMode.Folder, i, hover: false)).ToList();
        Assert.Equal(10, tiles.Select(x => x.AccentBar).Distinct().Count());
        Assert.Equal(10, tiles.Select(x => x.Fill).Distinct().Count());
        // Consecutive folders (the layout puts the biggest side by side) are at least a clear step apart, the last wrapping round to the first.
        for (var i = 0; i < 10; i++)
            Assert.True(ThemeColor.HueDistance(Hue(tiles[i].AccentBar), Hue(tiles[(i + 1) % 10].AccentBar)) >= 38, $"{id}: folder {i} and {i + 1}");
        // The same folder colour whatever kind of file it is mostly made of.
        Assert.Equal(tiles[3].AccentBar, TreemapPalette.Style(Tile(FileCategory.Video), theme, TreemapColorMode.Folder, 3, hover: false).AccentBar);
        // The eleventh folder starts the wheel again.
        Assert.Equal(tiles[0].AccentBar, TreemapPalette.Style(Tile(FileCategory.Code), theme, TreemapColorMode.Folder, 10, hover: false).AccentBar);
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void TheLargestFolderWearsTheThemesOwnAccentAndTheKindsFollowTheThemesOwnColours(string id)
    {
        var theme = Theme(id);
        var (_, accentChroma, accentHue) = theme.Accent.ToOklch();
        var largest = Hue(TreemapPalette.FolderBaseOf(theme, 0));
        // Unless the accent sits in the yellow-green band (which the map never uses), it is followed to within a few degrees.
        if (accentChroma > 0.03 && accentHue is not (> 70 and < 142))
            Assert.True(ThemeColor.HueDistance(largest, accentHue) <= 6, $"{id}: folder 0 is {largest:0}°, accent {accentHue:0}°");
        else
            Assert.True(ThemeColor.HueDistance(largest, accentHue) <= 70, $"{id}: folder 0 is {largest:0}°, accent {accentHue:0}°");
        // Apps wear the accent too; only a theme that gives the accent to another kind as well (violet and accent are one colour in several) asks them to step aside a little.
        if (accentChroma > 0.03 && accentHue is not (> 70 and < 142))
            Assert.True(ThemeColor.HueDistance(Hue(TreemapPalette.BaseOf(FileCategory.App, theme)), accentHue) <= 45, $"{id}: apps are {Hue(TreemapPalette.BaseOf(FileCategory.App, theme)):0}°, accent {accentHue:0}°");

        // A kind keeps the theme's own colour unless another kind collides with it; at least the kinds that do not collide are exactly the theme's.
        var own = new (FileCategory Kind, ThemeColor Color)[] { (FileCategory.Video, theme.Violet), (FileCategory.Code, theme.Info), (FileCategory.Image, theme.Good), (FileCategory.DiskImage, theme.Error) };
        var close = own.Count(x => ThemeColor.HueDistance(Hue(TreemapPalette.BaseOf(x.Kind, theme)), x.Color.ToOklch().H) <= 25);
        Assert.True(close >= 2, $"{id}: only {close} of the kinds still wear the theme's own hue");
    }

    [Fact]
    public void ThemesGetSurfacesOfTheirOwnRatherThanOneSharedRainbow()
    {
        var themes = ThemeCatalog.All.ToList();
        foreach (var category in new[] { FileCategory.App, FileCategory.Code, FileCategory.Video })
        {
            var fills = themes.Select(x => TreemapPalette.Style(Tile(category), x, TreemapColorMode.Category, 0, hover: false).Fill).ToList();
            Assert.True(fills.Distinct().Count() >= themes.Count - 2, $"{category}: only {fills.Distinct().Count()} different fills across {themes.Count} themes");
        }
        // The tile is grounded in its own theme's surface: dark glass on a dark theme, a pastel wash on a light one.
        foreach (var theme in themes)
        {
            var fill = TreemapPalette.Style(Tile(FileCategory.Code), theme, TreemapColorMode.Category, 0, hover: false).Fill;
            var ground = theme.IsLight ? theme.Canvas.MixOklab(theme.Panel, 0.35) : theme.Panel.MixOklab(theme.Elevated, 0.45);
            Assert.True(Distance(fill, ground) <= 0.2, $"{theme.Id}: the fill {fill.Hex} is far from its ground {ground.Hex}");
            Assert.Equal(theme.IsLight, fill.ToOklab().L > 0.6);
        }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void TilesAreSolidAndOpaque(string id)
    {
        var theme = Theme(id);
        foreach (var category in Enum.GetValues<FileCategory>())
        {
            var style = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: false);
            Assert.All(new[] { style.Fill, style.FillTop, style.Border, style.AccentBar, style.TitleText, style.SubtitleText, style.NestedFill, style.NestedFillAlt, style.NestedBorder }, x => Assert.Equal(255, x.A));
        }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void NoTileIsOliveOrMuddyBrown(string id)
    {
        var theme = Theme(id);
        var accents = Chromatic.Select(x => TreemapPalette.BaseOf(x, theme)).Concat(Enumerable.Range(0, 10).Select(i => TreemapPalette.FolderBaseOf(theme, i))).ToList();
        // Nothing lands in the yellow-green band, where tiles on a dark card turn olive; the amber stays a clean gold.
        Assert.All(accents, x => Assert.False(IsOlive(x), $"{id}: {x.Hex} is olive ({Hue(x):0}°)"));
        Assert.True(Hue(TreemapPalette.BaseOf(FileCategory.Archive, theme)) is >= 40 and <= 74, $"{id}: archives are {Hue(TreemapPalette.BaseOf(FileCategory.Archive, theme)):0}°");
        // Nor is any tile that actually gets painted, in any mode, at any sibling rank, resting, hovered or dimmed.
        foreach (var mode in Enum.GetValues<TreemapColorMode>())
            for (var i = 0; i < 12; i++)
                foreach (var category in Chromatic)
                    foreach (var (hover, dimmed) in new[] { (false, false), (true, false), (false, true) })
                    {
                        var style = TreemapPalette.Style(Tile(category), theme, mode, i, hover, dimmed);
                        var where = $"{id} {mode} {category} #{i} hover={hover} dimmed={dimmed}";
                        Assert.False(IsOlive(style.Fill, 0.02), $"{where}: {style.Fill.Hex} is olive ({Hue(style.Fill):0}°)");
                        Assert.False(IsOlive(style.FillTop, 0.02), $"{where}: {style.FillTop.Hex} is olive");
                        Assert.False(IsOlive(style.Border, 0.02), $"{where}: border {style.Border.Hex} is olive");
                        Assert.False(IsOlive(style.AccentBar, 0.04), $"{where}: dot {style.AccentBar.Hex} is olive");
                    }
        // A warm tile on a dark theme is a smoked copper, never a khaki: a clearly red-orange hue, and as light as its neighbours.
        if (theme.IsLight) return;
        var amber = TreemapPalette.Style(Tile(FileCategory.Archive), theme, TreemapColorMode.Category, 0, hover: false).Fill;
        Assert.True(Hue(amber) is >= 28 and <= 72, $"{id}: archive fill {amber.Hex} is {Hue(amber):0}°");
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void TilesAreRichNotGreyedOut(string id)
    {
        var theme = Theme(id);
        var ground = theme.IsLight ? theme.Canvas.MixOklab(theme.Panel, 0.35) : theme.Panel.MixOklab(theme.Elevated, 0.45);
        foreach (var category in Chromatic)
        {
            var style = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: false);
            // A silky theme (Nord, Catppuccin) is not forced into garish saturation, but a chromatic tile always carries a real tint and stands clearly off the neutral surface.
            Assert.True(style.Fill.ToOklch().C >= 0.02, $"{id} {category}: {style.Fill.Hex} is washed out");
            Assert.True(Distance(style.Fill, ground) >= 0.04, $"{id} {category}: {style.Fill.Hex} is lost against {ground.Hex}");
            Assert.True(Distance(style.AccentBar, style.Fill) >= 0.12, $"{id} {category}: the accent does not stand off its tile");
            Assert.True(Distance(style.Fill, style.FillTop) > 0.005, $"{id} {category}: no depth");
            Assert.True(style.FillTop.Luminance >= style.Fill.Luminance, $"{id} {category}: the light does not come from the upper left");
        }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void HoveringChangesTheLookAndTheLeftOverTileSitsBack(string id)
    {
        var theme = Theme(id);
        foreach (var category in Chromatic)
        {
            var rest = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: false);
            var over = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: true);
            Assert.NotEqual(rest.Fill, over.Fill);
            Assert.NotEqual(rest.Border, over.Border);
            // The border is the brighter edge of the tile on hover: further from the card than it was.
            Assert.True(ThemeColor.Contrast(over.Border, theme.Panel) >= ThemeColor.Contrast(rest.Border, theme.Panel), $"{id} {category}");
            // Dimmed tiles recede toward the surface without turning into something else.
            var dim = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: false, dimmed: true);
            Assert.NotEqual(rest.Fill, dim.Fill);
        }

        var leftOver = TreemapPalette.Style(Tile(FileCategory.Other, other: true), theme, TreemapColorMode.Category, 0, hover: false);
        var folder = TreemapPalette.Style(Tile(FileCategory.Other), theme, TreemapColorMode.Category, 0, hover: false);
        Assert.NotEqual(folder.Fill, leftOver.Fill);
        Assert.Equal(theme.Tray, leftOver.Fill);
        // It carries no tint of any kind: it is the page's own recessed surface, not a colour from the wheel.
        Assert.NotEqual(TreemapPalette.BaseOf(FileCategory.Other, theme), leftOver.AccentBar);
        Assert.Equal(theme.TextMuted, leftOver.AccentBar);
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void NestedBlocksAreEtchedIntoTheirFolder(string id)
    {
        var theme = Theme(id);
        foreach (var category in Chromatic)
        {
            var style = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: false);
            Assert.NotEqual(style.Fill, style.NestedFill);
            Assert.NotEqual(style.NestedFill, style.NestedFillAlt);
            // Quiet partitions: close to the parent, never a loud second colour.
            Assert.True(Distance(style.Fill, style.NestedFill) <= 0.12, $"{id} {category}");
            Assert.True(Distance(style.Fill, style.NestedBorder) <= 0.12, $"{id} {category}");
        }
    }

[Fact]
    public void HslConversionRoundTrips()
    {
        foreach (var rgb in new[] { 0x1A2B3C, 0xFF8800, 0x00FFAA, 0x808080, 0xF0F0F0, 0x123456 })
        {
            var color = ThemeColor.FromRgb(rgb);
            var (h, s, l) = color.ToHsl();
            var back = ThemeColor.FromHsl(h, s, l);
            Assert.True(Math.Abs(back.R - color.R) <= 1 && Math.Abs(back.G - color.G) <= 1 && Math.Abs(back.B - color.B) <= 1, $"{color} -> {back}");
        }
        Assert.Equal(0, ThemeColor.HueDistance(10, 370));
        Assert.Equal(20, ThemeColor.HueDistance(350, 10));
    }

    [Fact]
    public void OklabAndOklchRoundTrip()
    {
        foreach (var rgb in new[] { 0x000000, 0xFFFFFF, 0x1A2B3C, 0xFF8800, 0x00FFAA, 0x808080, 0xF0F0F0, 0x123456, 0xCBA6F7, 0x1E1E2E, 0xFF0000, 0x0000FF })
        {
            var color = ThemeColor.FromRgb(rgb);
            var (l, a, b) = color.ToOklab();
            var viaLab = ThemeColor.FromOklab(l, a, b);
            Assert.True(Math.Abs(viaLab.R - color.R) <= 1 && Math.Abs(viaLab.G - color.G) <= 1 && Math.Abs(viaLab.B - color.B) <= 1, $"Lab: {color} -> {viaLab}");
            var (lightness, chroma, hue) = color.ToOklch();
            var viaLch = ThemeColor.FromOklch(lightness, chroma, hue);
            Assert.True(Math.Abs(viaLch.R - color.R) <= 1 && Math.Abs(viaLch.G - color.G) <= 1 && Math.Abs(viaLch.B - color.B) <= 1, $"Lch: {color} -> {viaLch}");
        }
        // Reference values: white is L 1, black is L 0, and a pure red is the well-known (0.628, 0.2249, 0.1258).
        Assert.Equal(1, ThemeColor.FromRgb(0xFFFFFF).ToOklab().L, 3);
        Assert.Equal(0, ThemeColor.FromRgb(0x000000).ToOklab().L, 3);
        var (redL, redA, redB) = ThemeColor.FromRgb(0xFF0000).ToOklab();
        Assert.Equal(0.628, redL, 3); Assert.Equal(0.2249, redA, 3); Assert.Equal(0.1258, redB, 3);
        Assert.Equal(29.23, ThemeColor.FromRgb(0xFF0000).ToOklch().H, 1);
    }

    [Fact]
    public void OutOfGamutChromaIsReducedWithoutShiftingTheHue()
    {
        foreach (var hue in new[] { 30.0, 90, 145, 200, 265, 330 })
        {
            var color = ThemeColor.FromOklch(0.62, 0.4, hue);
            var (_, chroma, back) = color.ToOklch();
            Assert.True(chroma < 0.4);
            Assert.True(ThemeColor.HueDistance(hue, back) <= 3, $"{hue}° came back as {back:0.0}°");
        }
        Assert.Equal(ThemeColor.FromRgb(0xFFFFFF), ThemeColor.FromOklch(1.2, 0.1, 40));
        Assert.Equal(ThemeColor.FromRgb(0x000000), ThemeColor.FromOklch(-0.1, 0.1, 40));
    }

    [Fact]
    public void OklabMixIsCleanAndKeepsItsEnds()
    {
        var blue = ThemeColor.FromRgb(0x2255DD); var amber = ThemeColor.FromRgb(0xF5A524);
        Assert.Equal(blue, blue.MixOklab(amber, 0));
        Assert.Equal(amber, blue.MixOklab(amber, 1));
        var middle = blue.MixOklab(amber, 0.5);
        var (blueL, _, _) = blue.ToOklab(); var (amberL, _, _) = amber.ToOklab(); var (middleL, _, _) = middle.ToOklab();
        Assert.Equal((blueL + amberL) / 2, middleL, 2);
        Assert.Equal(128d, (double)blue.WithAlpha(0).MixOklab(blue.WithAlpha(255), 0.5).A, 1);
    }
}
