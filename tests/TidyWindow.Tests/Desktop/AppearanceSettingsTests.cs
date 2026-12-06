using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class AppearanceSettingsTests
{
    private static string NewFile() => Path.Combine(Path.GetTempPath(), "tidywindow-theme-" + Guid.NewGuid().ToString("N"), "appearance.json");

    [Fact]
    public void ChoiceSurvivesReload()
    {
        var file = NewFile();
        var settings = new AppearanceSettings(file);
        Assert.Equal(ThemePreference.Default, settings.Load());
        Assert.True(settings.Load().FollowSystem);

        var picked = ThemePreference.Default.Pick(ThemeCatalog.Find("dracula")!).Pick(ThemeCatalog.Find("rose-pine-dawn")!);
        settings.Save(picked);
        var loaded = new AppearanceSettings(file).Load();
        Assert.Equal(picked, loaded);
        Assert.False(loaded.FollowSystem);
        Assert.Equal("rose-pine-dawn", loaded.ThemeId);
        Assert.Equal("dracula", loaded.DarkThemeId);
        Assert.Equal("rose-pine-dawn", loaded.LightThemeId);
    }

    [Theory]
    [InlineData("0", true, "tokyo-night")]
    [InlineData("1", false, "github-light")]
    [InlineData("2", false, "tokyo-night")]
    [InlineData("999", true, "tokyo-night")]
    [InlineData("invalid json", true, "tokyo-night")]
    [InlineData("\"text\"", true, "tokyo-night")]
    [InlineData("", true, "tokyo-night")]
    public void OlderAndBrokenFilesOpenCleanly(string content, bool follow, string themeId)
    {
        var file = NewFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        var loaded = new AppearanceSettings(file).Load();
        Assert.Equal(follow, loaded.FollowSystem);
        Assert.Equal(themeId, loaded.Resolve(systemIsLight: false).Id);
        Assert.Equal("tokyo-night", loaded.DarkThemeId);
        Assert.Equal("github-light", loaded.LightThemeId);
    }

    [Fact]
    public void UnknownThemesFallBackToTheDefaultOfTheirKind()
    {
        var file = NewFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{"followSystem":false,"themeId":"gone","darkThemeId":"github-light","lightThemeId":"dracula"}""");
        var loaded = new AppearanceSettings(file).Load();
        Assert.Equal("tokyo-night", loaded.ThemeId);
        Assert.Equal("tokyo-night", loaded.DarkThemeId);
        Assert.Equal("github-light", loaded.LightThemeId);
    }

    [Fact]
    public void FollowingWindowsPicksTheRememberedThemeOfTheMatchingKind()
    {
        var preference = ThemePreference.Default.Pick(ThemeCatalog.Find("nord")!).Pick(ThemeCatalog.Find("catppuccin-latte")!);
        var following = preference.WithFollowSystem(true, ThemeCatalog.Find("catppuccin-latte")!);
        Assert.True(following.FollowSystem);
        Assert.Equal("nord", following.Resolve(systemIsLight: false).Id);
        Assert.Equal("catppuccin-latte", following.Resolve(systemIsLight: true).Id);

        // Choosing a theme while following turns it off and keeps that theme.
        var pinned = following.WithFollowSystem(false, ThemeCatalog.Find("nord")!);
        Assert.False(pinned.FollowSystem);
        Assert.Equal("nord", pinned.Resolve(systemIsLight: true).Id);
        Assert.Equal("catppuccin-latte", pinned.LightThemeId);
    }
}
