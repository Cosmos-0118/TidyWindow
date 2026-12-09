using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Games that a launcher (Steam, Riot, Ubisoft Connect, GOG Galaxy, Battle.net) installs and updates are recognized by what Windows records about them, never by name.</summary>
public sealed class LauncherGamesTests
{
    [Theory]
    [InlineData("Steam App 730", "Steam")]
    [InlineData(@"ARP\Machine\X86\Steam App 730", "Steam")]
    [InlineData("steam app 440", "Steam")]
    [InlineData("Riot Game valorant.live", "Riot Client")]
    [InlineData(@"ARP\Machine\X64\Riot Game league_of_legends.live", "Riot Client")]
    [InlineData("Uplay Install 1234", "Ubisoft Connect")]
    [InlineData(@"ARP\Machine\X86\Uplay Install 3539", "Ubisoft Connect")]
    public void AGameIsKnownByTheKeyItsLauncherRegistersWithoutAnyOtherDetail(string key, string launcher) => Assert.Equal(launcher, LauncherGames.UpdatedBy(key));

    [Theory]
    [InlineData("Steam")]
    [InlineData("Steam App Helper")]
    [InlineData("Uplay")]
    [InlineData("Uplay Install")]
    [InlineData("Uplay Install abc")]
    [InlineData("Ubisoft Connect")]
    [InlineData("Riot Client")]
    [InlineData("123456_is1")]          // an Inno Setup key is any installer's: nothing says it is GOG's
    [InlineData("Valve.Steam")]
    [InlineData("")]
    [InlineData(null)]
    public void TheLaunchersThemselvesAndEverythingElseAreNotLauncherGames(string? key) => Assert.Null(LauncherGames.UpdatedBy(key));

    [Theory]
    [InlineData("123456_is1", "GOG.com", null, "GOG Galaxy")]
    [InlineData(@"ARP\Machine\X86\1207658924_is1", "gog.com", null, "GOG Galaxy")]
    [InlineData("123456_is1", null, @"D:\GOG Galaxy\Games\The Witcher 3", "GOG Galaxy")]
    [InlineData("123456_is1", "Somebody", @"C:\Program Files (x86)\gog galaxy\games\Gwent\", "GOG Galaxy")]
    [InlineData("123456_is1", "Somebody Else", @"C:\Program Files\Tool", null)]
    [InlineData("123456_is1", null, null, null)]
    [InlineData("Tool_is1", "GOG.com", null, null)]
    [InlineData("123456_is1x", "GOG.com", null, null)]
    public void AGogGameNeedsGogsPublisherOrItsGalaxyGamesFolderAsWellAsTheInnoSetupKey(string key, string? publisher, string? location, string? launcher) =>
        Assert.Equal(launcher, LauncherGames.UpdatedBy(key, publisher, location));

    [Theory]
    [InlineData(@"""C:\ProgramData\Battle.net\Agent\Blizzard Uninstaller.exe"" --lang=enUS --uid=wow --displayname=""World of Warcraft""", "Battle.net")]
    [InlineData(@"C:\ProgramData\Battle.net\Agent\Agent.9999\Blizzard Uninstaller.exe --uid=prometheus", "Battle.net")]
    [InlineData(@"""D:\Games\Blizzard Uninstaller.exe"" --uid=d3", "Battle.net")]
    [InlineData(@"""C:\PROGRAMDATA\BATTLE.NET\AGENT\Uninstall.exe"" --uid=s2", "Battle.net")]
    // Battle.net's own entry removes itself the same way: it is the launcher, not a game it installed.
    [InlineData(@"""C:\ProgramData\Battle.net\Agent\Blizzard Uninstaller.exe"" --uid=battlenet --lang=enUS", null)]
    [InlineData(@"""C:\Program Files\Tool\unins000.exe""", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ABattleNetGameIsKnownByItsUninstallerAndNotTheLauncherItself(string? uninstall, string? launcher) =>
        Assert.Equal(launcher, LauncherGames.UpdatedBy("Some Blizzard Game", uninstallString: uninstall));

    [Fact]
    public void TheOneArgumentFormStillWorksAndNeedsNoKeyForBattleNet()
    {
        Assert.Equal("Steam", LauncherGames.UpdatedBy("Steam App 1"));
        Assert.Null(LauncherGames.UpdatedBy(null));
        Assert.Equal("Battle.net", LauncherGames.UpdatedBy(null, uninstallString: @"C:\ProgramData\Battle.net\Agent\Blizzard Uninstaller.exe --uid=hs_beta"));
    }
}
