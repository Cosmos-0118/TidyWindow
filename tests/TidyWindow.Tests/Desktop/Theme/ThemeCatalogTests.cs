using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class ThemeCatalogTests
{
    public static TheoryData<string> Ids => new(ThemeCatalog.All.Select(t => t.Id));

    [Fact]
    public void CatalogHoldsTheTwentyThreeThemesInTheirGroups()
    {
        Assert.Equal(23, ThemeCatalog.All.Count);
        Assert.Equal(ThemeCatalog.All.Count, ThemeCatalog.All.Select(t => t.Id).Distinct().Count());
        Assert.Equal(13, ThemeCatalog.In(ThemeGroup.Dark).Count());
        Assert.Equal(4, ThemeCatalog.In(ThemeGroup.Light).Count());
        Assert.Equal(6, ThemeCatalog.In(ThemeGroup.Originals).Count());
        Assert.All(ThemeCatalog.In(ThemeGroup.Dark), t => Assert.False(t.IsLight));
        Assert.All(ThemeCatalog.In(ThemeGroup.Light), t => Assert.True(t.IsLight));
        Assert.Equal(["abyssal", "ember", "orchid-dusk", "red-eyed", "risograph", "morning-fog"], ThemeCatalog.In(ThemeGroup.Originals).Select(t => t.Id));
        Assert.Equal(["risograph", "morning-fog"], ThemeCatalog.In(ThemeGroup.Originals).Where(t => t.IsLight).Select(t => t.Id));
    }

    [Fact]
    public void DefaultsAreTokyoNightAndGitHubLight()
    {
        Assert.Equal("tokyo-night", ThemeCatalog.DefaultDark.Id);
        Assert.False(ThemeCatalog.DefaultDark.IsLight);
        Assert.Equal("github-light", ThemeCatalog.DefaultLight.Id);
        Assert.True(ThemeCatalog.DefaultLight.IsLight);
        Assert.Same(ThemeCatalog.DefaultLight, ThemeCatalog.Get("no-such-theme", light: true));
        Assert.Same(ThemeCatalog.DefaultDark, ThemeCatalog.Get(null, light: false));
        Assert.Same(ThemeCatalog.DefaultDark, ThemeCatalog.Find("TOKYO-NIGHT"));
    }

    [Theory, MemberData(nameof(Ids))]
    public void BodyAndMutedTextAreLegibleOnEverySurface(string id)
    {
        var t = ThemeCatalog.Find(id)!;
        Assert.True(ThemeColor.Contrast(t.TextPrimary, t.Canvas) >= 4.5, $"{id}: primary on canvas");
        Assert.True(ThemeColor.Contrast(t.TextPrimary, t.Panel) >= 4.5, $"{id}: primary on panel");
        Assert.True(ThemeColor.Contrast(t.TextPrimary, t.Elevated) >= 4.5, $"{id}: primary on elevated");
        Assert.True(ThemeColor.Contrast(t.TextMuted, t.Canvas) >= 4.5, $"{id}: muted on canvas");
        Assert.True(ThemeColor.Contrast(t.TextMuted, t.Panel) >= 4.5, $"{id}: muted on panel");
        Assert.True(ThemeColor.Contrast(t.TextMuted, t.Elevated) >= 4.5, $"{id}: muted on elevated");
        Assert.True(ThemeColor.Contrast(t.TextPrimary, t.Sidebar) >= 4.5, $"{id}: primary on sidebar");
        Assert.True(ThemeColor.Contrast(t.TextMuted, t.Sidebar) >= 4.5, $"{id}: muted on sidebar");
        // The inside of an opened row: its recessed drawer and the code well behind monospace values.
        Assert.True(ThemeColor.Contrast(t.TextPrimary, t.Tray) >= 4.5, $"{id}: primary on tray");
        Assert.True(ThemeColor.Contrast(t.TextMuted, t.Tray) >= 4.5, $"{id}: muted on tray");
        Assert.True(ThemeColor.Contrast(t.TextPrimary, t.CodeWell) >= 4.5, $"{id}: primary on code well");
        Assert.True(ThemeColor.Contrast(t.TextMuted, t.CodeWell) >= 4.5, $"{id}: muted on code well");
    }

    [Theory, MemberData(nameof(Ids))]
    public void AccentsAndStatusColoursAreLegible(string id)
    {
        var t = ThemeCatalog.Find(id)!;
        Assert.True(ThemeColor.Contrast(t.AccentFg, t.Accent) >= 4.5, $"{id}: accent text on accent");
        Assert.True(ThemeColor.Contrast(t.AccentFg, t.AccentHover) >= 4.5, $"{id}: accent text on hovered accent");
        Assert.True(ThemeColor.Contrast(t.AccentText, t.Canvas) >= 4.5, $"{id}: accent as text on canvas");
        Assert.True(ThemeColor.Contrast(t.AccentText, t.Panel) >= 4.5, $"{id}: accent as text on panel");
        foreach (var (name, colour, soft) in new[] { ("good", t.Good, t.GoodSoft), ("warn", t.Warn, t.WarnSoft), ("error", t.Error, t.ErrorSoft), ("info", t.Info, t.InfoSoft), ("violet", t.Violet, t.VioletSoft) })
        {
            Assert.True(ThemeColor.Contrast(colour, t.Canvas) >= 4.5, $"{id}: {name} on canvas");
            Assert.True(ThemeColor.Contrast(colour, t.Panel) >= 4.5, $"{id}: {name} on panel");
            Assert.True(ThemeColor.Contrast(colour, soft) >= 4.0, $"{id}: {name} on its own fill");
        }
    }

    [Theory, MemberData(nameof(Ids))]
    public void IconsStandOutAndSafeIsNotMistakenForCareful(string id)
    {
        var t = ThemeCatalog.Find(id)!;
        foreach (var (name, icon) in new[] { ("good", t.GoodIcon), ("warn", t.WarnIcon), ("error", t.ErrorIcon), ("accent", t.AccentIcon), ("neutral", t.NeutralIcon) })
            foreach (var surface in new[] { t.Canvas, t.Panel, t.Elevated, t.Tray, t.RowExpanded })
                Assert.True(ThemeColor.Contrast(icon, surface) >= 3, $"{id}: {name} icon {icon} on {surface}");
        Assert.True(ThemeColor.Contrast(t.GoodIcon, t.GoodSoft) >= 3, $"{id}: good icon on its own fill");
        Assert.True(ThemeColor.Contrast(t.WarnIcon, t.WarnSoft) >= 3, $"{id}: warn icon on its own fill");
        Assert.True(ThemeColor.Contrast(t.ErrorIcon, t.ErrorSoft) >= 3, $"{id}: error icon on its own fill");
        Assert.True(AppTheme.Distance(t.GoodIcon, t.WarnIcon) >= 0.10, $"{id}: good {t.GoodIcon} and warn {t.WarnIcon} look alike");
        Assert.True(AppTheme.Distance(t.WarnIcon, t.ErrorIcon) >= 0.08, $"{id}: warn {t.WarnIcon} and error {t.ErrorIcon} look alike");
        Assert.True(AppTheme.Distance(t.NeutralIcon, t.WarnIcon) >= 0.08, $"{id}: neutral {t.NeutralIcon} and warn {t.WarnIcon} look alike");
    }

    [Fact]
    public void AnAmberThatAlreadyStandsOutIsLeftAsTheThemeHasIt()
    {
        Assert.Equal(ThemeColor.Parse("#e0af68"), ThemeCatalog.Find("tokyo-night")!.WarnIcon);
        Assert.Equal(ThemeColor.Parse("#b06d00"), ThemeCatalog.Find("risograph")!.WarnIcon);
    }

    [Theory, MemberData(nameof(Ids))]
    public void CardsAndTilesStandOffTheCanvas(string id)
    {
        var t = ThemeCatalog.Find(id)!;
        Assert.True(ThemeColor.Contrast(t.Panel, t.Canvas) >= 1.04, $"{id}: panel against canvas");
        Assert.True(ThemeColor.Contrast(t.Elevated, t.Canvas) >= 1.06, $"{id}: elevated against canvas");
        Assert.True(ThemeColor.Contrast(t.Border, t.Canvas) >= 1.1, $"{id}: border against canvas");
        Assert.NotEqual(t.Sidebar, t.Canvas);
        Assert.All(new[] { t.Canvas, t.Panel, t.Elevated, t.Sidebar, t.TitleBar, t.Input }, c => Assert.Equal(255, c.A));
    }

    [Theory, MemberData(nameof(Ids))]
    public void TheOpenSegmentIsSolidReadableAndStandsOffItsTrack(string id)
    {
        var t = ThemeCatalog.Find(id)!;
        Assert.All(new[] { t.SegmentTrack, t.SegmentSelected, t.SegmentSelectedBorder }, c => Assert.Equal(255, c.A));
        Assert.NotEqual(t.SegmentSelected, t.SegmentTrack);
        Assert.True(ThemeColor.Contrast(t.SegmentSelectedForeground, t.SegmentSelected) >= 4.5, $"{id}: text on the open segment");
    }

    [Fact]
    public void ErrorIsRedAndNotTheOldBrown()
    {
        foreach (var t in ThemeCatalog.All)
        {
            Assert.True(t.Error.R > t.Error.G && t.Error.R > t.Error.B, $"{t.Id}: error {t.Error} should lean red");
            Assert.NotEqual(ThemeColor.Parse("#865500"), t.Error);
        }
    }

    [Fact]
    public void ColoursParseAndMeasure()
    {
        Assert.Equal(new ThemeColor(255, 0x1A, 0x1B, 0x26), ThemeColor.Parse("#1a1b26"));
        Assert.Equal(new ThemeColor(0x80, 0x11, 0x22, 0x33), ThemeColor.Parse("#80112233"));
        Assert.Equal(new ThemeColor(255, 0xAA, 0xBB, 0xCC), ThemeColor.Parse("#abc"));
        Assert.Throws<FormatException>(() => ThemeColor.Parse("blue"));
        Assert.Equal("#1A1B26", ThemeColor.Parse("#1a1b26").Hex);
        Assert.Equal("#80112233", ThemeColor.Parse("#80112233").Hex);
        Assert.Equal(21.0, ThemeColor.Contrast(ThemeColor.FromRgb(0), ThemeColor.FromRgb(0xFFFFFF)), 1);
        Assert.Equal(1.0, ThemeColor.Contrast(ThemeColor.FromRgb(0x336699), ThemeColor.FromRgb(0x336699)), 3);
        Assert.Equal(ThemeColor.FromRgb(0x808080), ThemeColor.FromRgb(0).Mix(ThemeColor.FromRgb(0xFFFFFF), 0.5));
        Assert.Equal(ThemeColor.FromRgb(0xFFFFFF), new ThemeColor(0, 0, 0, 0).Over(ThemeColor.FromRgb(0xFFFFFF)));
    }

    [Fact]
    public void ThemesKeepTheirAuthoredSurfaceAndAccentColours()
    {
        var tokyo = ThemeCatalog.Find("tokyo-night")!;
        Assert.Equal(ThemeColor.Parse("#7aa2f7"), tokyo.Accent);
        Assert.Equal(ThemeColor.Parse("#1a1b26"), tokyo.Canvas);
        Assert.Equal(ThemeColor.Parse("#11121a"), tokyo.TitleBar);
        Assert.Equal(ThemeColor.Parse("#15161f"), tokyo.Sidebar);
    }
}
