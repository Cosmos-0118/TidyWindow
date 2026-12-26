using System.Xml.Linq;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class ThemeResourceMapTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string Repository()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "TidyWindow.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("The repository root was not found above the test output.");
    }

    private static XElement Dictionary(XDocument app, string name) => app.Descendants()
        .First(e => e.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
        .Elements().First(e => (string?)e.Attribute(X + "Key") == name);

    [Fact]
    public void EveryKeyIsListedOnceAndEveryThemeFillsTheSameKeys()
    {
        var reference = ThemeResourceMap.For(ThemeCatalog.DefaultDark).Select(r => r.Key).ToList();
        Assert.Equal(reference.Count, reference.Distinct().Count());
        foreach (var theme in ThemeCatalog.All)
            Assert.Equal(reference, ThemeResourceMap.For(theme).Select(r => r.Key));
    }

    [Fact]
    public void StockControlKeysAreCovered()
    {
        var keys = ThemeResourceMap.For(ThemeCatalog.DefaultDark).Select(r => r.Key).ToHashSet();
        string[] required =
        [
            "TextFillColorPrimaryBrush", "AccentFillColorDefaultBrush", "SystemAccentColor", "SystemAccentColorDark3", "CardBackgroundFillColorDefaultBrush",
            "ButtonBackground", "ButtonBackgroundPointerOver", "AccentButtonBackground", "AccentButtonForeground", "TextControlBackground", "TextControlBorderBrushFocused",
            "ComboBoxBackground", "ComboBoxItemBackgroundSelected", "ToggleSwitchFillOn", "ToggleSwitchKnobFillOff", "CheckBoxCheckBackgroundFillChecked",
            "ContentDialogBackground", "FlyoutPresenterBackground", "MenuFlyoutPresenterBackground", "ToolTipBackground", "ExpanderHeaderBackground",
            "ProgressBarForeground", "ProgressRingForeground", "HyperlinkButtonForeground", "SurfaceStrokeColorFlyoutBrush", "DividerStrokeColorDefaultBrush",
            "TitleBarBrush", "SidebarBrush", "CanvasBrush", "PanelBrush", "ElevatedBrush", "InputBrush", "InkBrush", "AccentBrush", "AccentSoftBrush", "PrimaryFillBrush",
            "ErrorSoftBrush", "VioletSoftBrush", "LoadingTintColor", "LoadingGoldBrush", "ScrollThumbBrush", "ScrollThumbHoverBrush"
        ];
        Assert.All(required, k => Assert.Contains(k, keys));
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("Light")]
    public void AppXamlDeclaresEveryKeyInBothThemeDictionaries(string name)
    {
        var app = XDocument.Load(Path.Combine(Repository(), "src", "TidyWindow.Desktop", "App.xaml"));
        var declared = Dictionary(app, name).Elements().ToDictionary(e => (string)e.Attribute(X + "Key")!, e => e.Name.LocalName);
        var expected = ThemeResourceMap.For(ThemeCatalog.DefaultDark).ToDictionary(r => r.Key, r => r.Kind == ResourceKind.Brush ? "SolidColorBrush" : "Color");
        Assert.Empty(expected.Keys.Except(declared.Keys));
        Assert.Empty(declared.Keys.Except(expected.Keys));
        Assert.All(expected, pair => Assert.Equal(pair.Value, declared[pair.Key]));
    }

    [Theory]
    [InlineData("Default", false)]
    [InlineData("Light", true)]
    public void AppXamlHoldsTheOpenedRowColoursOfTheDefaultThemes(string name, bool light)
    {
        var app = XDocument.Load(Path.Combine(Repository(), "src", "TidyWindow.Desktop", "App.xaml"));
        var declared = Dictionary(app, name).Elements().ToDictionary(e => (string)e.Attribute(X + "Key")!, e => (string?)e.Attribute("Color"));
        foreach (var resource in ThemeResourceMap.For(light ? ThemeCatalog.DefaultLight : ThemeCatalog.DefaultDark).Where(r => r.Key is "TrayBrush" or "RowExpandedBrush" or "LineSubtleBrush" or "CodeWellBrush"
            or "SegmentTrackBrush" or "SegmentSelectedBrush" or "SegmentSelectedBorderBrush" or "SegmentSelectedForegroundBrush"
            or "GoodIconBrush" or "WarnIconBrush" or "ErrorIconBrush" or "AccentIconBrush" or "NeutralIconBrush"))
            Assert.Equal(resource.Color.Hex, declared[resource.Key]);
    }

    [Fact]
    public void OpenedRowColoursAreSolidAndStepOffTheCard()
    {
        foreach (var theme in ThemeCatalog.All)
        {
            Assert.Equal(255, theme.Tray.A);
            Assert.Equal(255, theme.CodeWell.A);
            Assert.NotEqual(theme.Panel, theme.Tray);
            Assert.NotEqual(theme.Tray, theme.CodeWell);
            Assert.NotEqual(theme.Panel, theme.RowExpanded);
        }
    }

    [Fact]
    public void SegmentSurfacesAreSolidAndTheOpenSegmentStandsOffItsTrack()
    {
        foreach (var theme in ThemeCatalog.All)
        {
            Assert.All(new[] { theme.SegmentTrack, theme.SegmentSelected, theme.SegmentSelectedBorder }, c => Assert.Equal(255, c.A));
            Assert.NotEqual(theme.SegmentSelected, theme.SegmentTrack);
            Assert.True(theme.SegmentSelected.Luminance > theme.SegmentTrack.Luminance, $"{theme.Id}: open segment should lift brighter than its track");
            Assert.NotEqual(theme.SegmentSelected, theme.SegmentSelectedBorder);
        }
        var keys = ThemeResourceMap.For(ThemeCatalog.DefaultDark).Select(r => r.Key).ToHashSet();
        Assert.All(new[] { "SegmentTrackBrush", "SegmentSelectedBrush", "SegmentSelectedBorderBrush", "SegmentSelectedForegroundBrush" }, k => Assert.Contains(k, keys));
    }

    [Fact]
    public void HighContrastKeepsEveryOwnKeyAndNoStockOnes()
    {
        var app = XDocument.Load(Path.Combine(Repository(), "src", "TidyWindow.Desktop", "App.xaml"));
        var contrast = Dictionary(app, "HighContrast").Elements().Select(e => (string)e.Attribute(X + "Key")!).ToHashSet();
        string[] own =
        [
            "TitleBarBrush", "SidebarBrush", "CanvasBrush", "PanelBrush", "ElevatedBrush", "InputBrush", "RowHoverBrush", "ActiveBrush", "BadgeBrush", "LineBrush", "LineStrongBrush",
            "InkBrush", "MutedBrush", "DimBrush", "AccentBrush", "AccentHoverBrush", "AccentForegroundBrush", "AccentTextBrush", "AccentSoftBrush", "PrimaryFillBrush", "PrimaryFillHoverBrush",
            "PrimaryTextBrush", "GoodBrush", "GoodSoftBrush", "WarnBrush", "WarnSoftBrush", "ErrorBrush", "ErrorSoftBrush", "InfoBrush", "InfoSoftBrush", "VioletBrush", "VioletSoftBrush",
            "NavHoverBrush", "NavHoverForeground", "ScrollThumbBrush", "ScrollThumbHoverBrush", "LoadingTintColor", "LoadingFallbackColor", "LoadingAccentStart", "LoadingAccentEnd",
            "LoadingGoldBrush", "LoadingQuietBrush", "ToggleSwitchFillOn", "ToggleSwitchKnobFillOn", "TrayBrush", "RowExpandedBrush", "LineSubtleBrush", "CodeWellBrush",
            "SegmentTrackBrush", "SegmentSelectedBrush", "SegmentSelectedBorderBrush", "SegmentSelectedForegroundBrush",
            "GoodIconBrush", "WarnIconBrush", "ErrorIconBrush", "AccentIconBrush", "NeutralIconBrush"
        ];
        Assert.All(own, k => Assert.Contains(k, contrast));
        // Windows draws stock controls in high contrast itself.
        Assert.DoesNotContain("ButtonBackground", contrast);
        Assert.DoesNotContain("TextFillColorPrimaryBrush", contrast);
        Assert.DoesNotContain("SystemAccentColor", contrast);
    }

    [Fact]
    public void StyleFilesCarryNoColoursOfTheirOwn()
    {
        // A theme dictionary in a style file would be copied for every page that merges it, and those copies would not change with the theme.
        foreach (var file in new[] { "ListStyles.xaml", "PageStyles.xaml", "ScrollStyles.xaml" })
            Assert.DoesNotContain("ThemeDictionaries", File.ReadAllText(Path.Combine(Repository(), "src", "TidyWindow.Desktop", "Styles", file)));
    }
}
