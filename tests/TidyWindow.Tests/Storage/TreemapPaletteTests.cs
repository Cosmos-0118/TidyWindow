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
                                Assert.True(ThemeColor.Contrast(style.TitleText, style.Fill) >= TreemapPalette.TextContrast, $"{where}: title on fill {ThemeColor.Contrast(style.TitleText, style.Fill):0.00}");
                                Assert.True(ThemeColor.Contrast(style.SubtitleText, style.Fill) >= TreemapPalette.TextContrast, $"{where}: subtitle on fill");
                                Assert.True(ThemeColor.Contrast(style.SubtitleText, style.NestedFill) >= TreemapPalette.TextContrast, $"{where}: nested label");
                                Assert.True(ThemeColor.Contrast(style.SubtitleText, style.NestedFillAlt) >= TreemapPalette.TextContrast, $"{where}: nested label on the second tone");
                                Assert.True(ThemeColor.Contrast(style.TitleText, style.NestedFill) >= TreemapPalette.TextContrast, $"{where}: nested name");
                                Assert.True(ThemeColor.Contrast(style.TitleText, style.NestedFillAlt) >= TreemapPalette.TextContrast, $"{where}: nested name on the second tone");
                            }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void NoTwoKindsOfFileShareAHue(string id)
    {
        var theme = Theme(id);
        var hues = Chromatic.Select(x => (Category: x, Hue: TreemapPalette.BaseOf(x, theme).ToHsl().Hue)).ToList();
        for (var i = 0; i < hues.Count; i++)
            for (var j = i + 1; j < hues.Count; j++)
                Assert.True(ThemeColor.HueDistance(hues[i].Hue, hues[j].Hue) >= 15, $"{id}: {hues[i].Category} and {hues[j].Category} are {ThemeColor.HueDistance(hues[i].Hue, hues[j].Hue):0}° apart");
    }

    [Theory]
    [InlineData("tokyo-night")]
    [InlineData("one-dark-pro")]
    [InlineData("rose-pine")]
    public void ThemesWhoseStatusColoursCollideStillGiveCodeAndDocumentsAndAppsTheirOwnColours(string id)
    {
        var theme = Theme(id);
        // These themes use nearly one colour for Accent and Info, which is what made the old map look all one blue and grey.
        var app = TreemapPalette.BaseOf(FileCategory.App, theme); var code = TreemapPalette.BaseOf(FileCategory.Code, theme); var document = TreemapPalette.BaseOf(FileCategory.Document, theme);
        Assert.True(ThemeColor.HueDistance(app.ToHsl().Hue, code.ToHsl().Hue) >= 20);
        Assert.True(ThemeColor.HueDistance(code.ToHsl().Hue, document.ToHsl().Hue) >= 20);
        Assert.True(ThemeColor.HueDistance(app.ToHsl().Hue, document.ToHsl().Hue) >= 20);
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
            var home = TreemapPalette.BaseOf(category, theme).ToHsl();
            foreach (var style in styles)
            {
                var hsl = style.AccentBar.ToHsl();
                Assert.True(ThemeColor.HueDistance(hsl.Hue, home.Hue) <= 15, $"{id} {category}");
                Assert.True(Math.Abs(hsl.Lightness - home.Lightness) <= 0.07, $"{id} {category}");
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
        // The same folder colour whatever kind of file it is mostly made of.
        Assert.Equal(tiles[3].AccentBar, TreemapPalette.Style(Tile(FileCategory.Video), theme, TreemapColorMode.Folder, 3, hover: false).AccentBar);
        // The eleventh folder starts the wheel again.
        Assert.Equal(tiles[0].AccentBar, TreemapPalette.Style(Tile(FileCategory.Code), theme, TreemapColorMode.Folder, 10, hover: false).AccentBar);
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void TilesAreSolidAndOpaque(string id)
    {
        var theme = Theme(id);
        foreach (var category in Enum.GetValues<FileCategory>())
        {
            var style = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: false);
            Assert.All(new[] { style.Fill, style.Border, style.TitleText, style.SubtitleText, style.NestedFill, style.NestedFillAlt, style.NestedBorder }, x => Assert.Equal(255, x.A));
        }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void NoTileIsOliveOrMuddyBrown(string id)
    {
        var theme = Theme(id);
        var accents = Chromatic.Select(x => TreemapPalette.BaseOf(x, theme)).Concat(Enumerable.Range(0, 10).Select(i => TreemapPalette.FolderBaseOf(theme, i))).ToList();
        // Nothing lands in the yellow-green band, where tiles on a dark card turn olive.
        Assert.All(accents, x => Assert.False(x.ToHsl().Hue is > 60 and < 140, $"{id}: {x.Hex} is olive ({x.ToHsl().Hue:0}°)"));
        if (theme.IsLight) return;
        // A warm tile on a dark theme stays bright enough to read as amber or coral, never as brown.
        foreach (var mode in Enum.GetValues<TreemapColorMode>())
            for (var i = 0; i < 10; i++)
                foreach (var category in Chromatic)
                {
                    var style = TreemapPalette.Style(Tile(category), theme, mode, i, hover: false);
                    var (hue, saturation, _) = style.Fill.ToHsl();
                    if (ThemeColor.HueDistance(hue, 40) <= 22 && saturation > 0.2)
                        Assert.True(style.Fill.Luminance >= 0.085, $"{id} {mode} {category} #{i}: {style.Fill.Hex} reads as brown");
                }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void TilesAreRichNotGreyedOut(string id)
    {
        var theme = Theme(id);
        foreach (var category in Chromatic)
        {
            var style = TreemapPalette.Style(Tile(category), theme, TreemapColorMode.Category, 0, hover: false);
            Assert.True(style.Fill.ToHsl().Saturation >= 0.3, $"{id} {category}: {style.Fill.Hex} is washed out");
        }
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void HoveringChangesTheLookAndTheLeftOverTileSitsBack(string id)
    {
        var theme = Theme(id);
        var rest = TreemapPalette.Style(Tile(FileCategory.Code), theme, TreemapColorMode.Category, 0, hover: false);
        var over = TreemapPalette.Style(Tile(FileCategory.Code), theme, TreemapColorMode.Category, 0, hover: true);
        Assert.NotEqual(rest.Fill, over.Fill);
        Assert.NotEqual(rest.Border, over.Border);
        // The border is the brighter edge of the tile on hover: further from the card than it was.
        Assert.True(ThemeColor.Contrast(over.Border, theme.Panel) >= ThemeColor.Contrast(rest.Border, theme.Panel));

        var leftOver = TreemapPalette.Style(Tile(FileCategory.Other, other: true), theme, TreemapColorMode.Category, 0, hover: false);
        var folder = TreemapPalette.Style(Tile(FileCategory.Other), theme, TreemapColorMode.Category, 0, hover: false);
        Assert.NotEqual(folder.Fill, leftOver.Fill);
        // It carries no tint of any kind: it is the page's own recessed surface, not a colour from the wheel.
        Assert.NotEqual(TreemapPalette.BaseOf(FileCategory.Other, theme), leftOver.AccentBar);
        Assert.Equal(theme.TextMuted, leftOver.AccentBar);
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
}
