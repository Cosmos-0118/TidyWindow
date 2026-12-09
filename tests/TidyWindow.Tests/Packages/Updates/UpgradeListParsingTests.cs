using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>What `winget upgrade --include-unknown` prints: up to three tables (upgradable, needs explicit targeting, held back by pins), a Source column, and "Unknown" installed versions.</summary>
public sealed class UpgradeListParsingTests
{
    private const string WithSource = """
        Name           Id                     Version     Available   Source
        -------------------------------------------------------------------
        Discord        Discord.Discord        1.0.9271    1.0.9272    winget
        MSYS2          MSYS2.MSYS2            20260611    20260927    winget
        Roblox         Roblox.Roblox          Unknown     0.747       winget
        Notepad        9MSMLRH6LZF3           Unknown     11.2609     msstore
        4 upgrades available.
        """;

    [Fact]
    public void TheSourceColumnIsReadIncludingMsstore()
    {
        var updates = InstallationOutput.ParseUpdates(ManagerKind.Winget, WithSource);
        Assert.Equal(4, updates.Count);
        Assert.Equal("winget", updates.Single(x => x.Id == "Discord.Discord").Source);
        Assert.Equal("msstore", updates.Single(x => x.Id == "9MSMLRH6LZF3").Source);
        Assert.Equal("0.747", updates.Single(x => x.Id == "Roblox.Roblox").AvailableVersion);
    }

    [Fact]
    public void AnUnknownInstalledVersionIsKeptAndFlagged()
    {
        var updates = InstallationOutput.ParseUpdates(ManagerKind.Winget, WithSource);
        Assert.True(updates.Single(x => x.Id == "Roblox.Roblox").VersionUnknown);
        Assert.False(updates.Single(x => x.Id == "MSYS2.MSYS2").VersionUnknown);
    }

    [Fact]
    public void AFourColumnTableDefaultsToTheWingetSource()
    {
        var table = """
            Name  Id       Version  Available
            ----------------------------------
            Git   Git.Git  2.56.0   2.57.0
            """;
        var git = Assert.Single(InstallationOutput.ParseUpdates(ManagerKind.Winget, table));
        Assert.Equal(("winget", "2.57.0"), (git.Source, git.AvailableVersion));
    }

    [Fact]
    public void ThePinnedPackagesTableAndTheSentencesAroundTablesAreNotUpdates()
    {
        var output = """
            Name     Id                  Version  Available  Source
            ------------------------------------------------------
            Git      Git.Git             2.56.0   2.57.0     winget
            1 upgrades available.
            The following packages have an upgrade available, but require explicit targeting for upgrade:
            Name     Id                  Version  Available  Source
            ------------------------------------------------------
            Python   Python.Python.3.13  3.13.1   3.13.2     winget
            1 package(s) have pins that prevent upgrade. Use the 'winget pin' command to view and edit pins.
            Name     Id                  Version  Available  Source
            ------------------------------------------------------
            Pinned   Vendor.Pinned       1.0      2.0        winget
            """;
        var updates = InstallationOutput.ParseUpdates(ManagerKind.Winget, output);
        Assert.Equal(["Git.Git", "Python.Python.3.13"], updates.Select(x => x.Id).ToArray());
        Assert.DoesNotContain(updates, x => x.Id == "Vendor.Pinned");
        // The header of the next table is never read as a package named "Id".
        Assert.DoesNotContain(updates, x => x.Id == "Id");
    }

    [Fact]
    public void ASingleRowWithOneSpaceBetweenColumnsStillParses()
    {
        var output = "Name    Id              Version  Available Source\r\n----------------------------------------------------\r\nDiscord Discord.Discord 1.0.9271 1.0.9272  winget\r\n";
        var one = Assert.Single(InstallationOutput.ParseUpdates(ManagerKind.Winget, output));
        Assert.Equal(("Discord.Discord", "1.0.9272"), (one.Id, one.AvailableVersion));
    }

    [Theory]
    [InlineData("")]
    [InlineData("No installed package found matching input criteria.\r\n")]
    [InlineData("No applicable upgrade found.")]
    public void NothingToUpdateIsAnEmptyListNotAnError(string output) => Assert.Empty(InstallationOutput.ParseUpdates(ManagerKind.Winget, output));

    [Fact]
    public async Task TheWingetUpdateCheckAsksForUnknownVersionsAndEverySource()
    {
        var runner = new Recording("""
            Name  Id       Version  Available  Source
            ----------------------------------------
            Git   Git.Git  2.56.0   2.57.0     winget
            """);
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator());
        var inventory = await service.ReadAsync(new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1", "winget.exe", "Ready"));
        var upgrade = runner.Commands.Single(x => x.Arguments.Contains("upgrade"));
        Assert.Equal(["upgrade", "--include-unknown", "--accept-source-agreements", "--disable-interactivity"], upgrade.Arguments);
        Assert.DoesNotContain("--source", upgrade.Arguments);
        Assert.Equal("2.57.0", inventory.Packages.Single(x => x.Id == "Git.Git").AvailableVersion);
    }

    private sealed class Recording(string upgrades) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(new CommandResult(0, command.Arguments.Contains("upgrade") ? upgrades
                : "Name  Id       Version  Source\r\n----------------------------------\r\nGit   Git.Git  2.56.0   winget\r\n", ""));
        }
    }

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "winget.exe";
        public string PowerShell => "powershell.exe";
    }
}
