using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Searching WinGet's package index on disk, and the Install page's use of it. The index is a small real SQLite file with WinGet's version 2 tables, read through winsqlite3.dll,
/// so the search is tested against the real thing; the command line is a fake that fails the test when it is asked and the index should have answered.
/// </summary>
public sealed class WingetCatalogSearchTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-search-" + Guid.NewGuid().ToString("N"));

    public WingetCatalogSearchTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    // rowid: 1 Git, 2 GitHub Desktop, 3 Chrome, 4 Chrome Beta, 5 VS Code, 6 VLC, 7 7-Zip, 8 Discord, 9 Discord PTB, 10 Firefox, 11 Brave, 12 Notepad++
    private string Build(bool monikers = true, bool tags = true)
    {
        var path = Path.Combine(folder, "index-" + Guid.NewGuid().ToString("N") + ".db");
        using var db = SqliteDb.Create(path);
        db.Execute($$"""
            CREATE TABLE metadata(name TEXT, value TEXT);
            INSERT INTO metadata VALUES('majorVersion','2');
            CREATE TABLE packages(rowid INTEGER PRIMARY KEY, id TEXT NOT NULL, name TEXT NOT NULL, {{(monikers ? "moniker TEXT," : "")}} latest_version TEXT NOT NULL, arp_min_version TEXT, arp_max_version TEXT);
            INSERT INTO packages(id,name,{{(monikers ? "moniker," : "")}}latest_version) VALUES
              ('Git.Git','Git',{{(monikers ? "'git'," : "")}}'2.57.0'),
              ('GitHub.GitHubDesktop','GitHub Desktop',{{(monikers ? "'github'," : "")}}'3.7.2'),
              ('Google.Chrome','Google Chrome',{{(monikers ? "'chrome'," : "")}}'158.0'),
              ('Google.Chrome.Beta','Google Chrome Beta',{{(monikers ? "'chrome-beta'," : "")}}'159.0'),
              ('Microsoft.VisualStudioCode','Microsoft Visual Studio Code',{{(monikers ? "'vscode'," : "")}}'1.149.0'),
              ('VideoLAN.VLC','VLC media player',{{(monikers ? "'vlc'," : "")}}'3.0.24'),
              ('7zip.7zip','7-Zip',{{(monikers ? "'7zip'," : "")}}'26.06'),
              ('Discord.Discord','Discord',{{(monikers ? "'discord'," : "")}}'1.0.9272'),
              ('Discord.Discord.PTB','Discord PTB',{{(monikers ? "NULL," : "")}}'1.0.1236'),
              ('Mozilla.Firefox','Mozilla Firefox (en-US)',{{(monikers ? "'firefox'," : "")}}'161.0'),
              ('Brave.Brave','Brave',{{(monikers ? "'brave'," : "")}}'158.1'),
              ('Notepad++.Notepad++','Notepad++',{{(monikers ? "'notepad++'," : "")}}'8.9');
            CREATE TABLE norm_names2(norm_name TEXT, package INTEGER);
            INSERT INTO norm_names2 VALUES('git',1),('githubdesktop',2),('googlechrome',3),('googlechromebeta',4),('microsoftvisualstudiocode',5),('vlcmediaplayer',6),('7zip',7),
              ('discord',8),('discordptb',9),('mozillafirefox',10),('brave',11),('notepad++',12);
            """);
        if (tags)
            db.Execute("""
                CREATE TABLE tags2(rowid INTEGER PRIMARY KEY, tag TEXT NOT NULL);
                CREATE TABLE tags2_map(tag INTEGER NOT NULL, package INTEGER NOT NULL);
                INSERT INTO tags2(rowid, tag) VALUES (1,'browser'),(2,'editor'),(3,'vcs');
                INSERT INTO tags2_map VALUES (1,10),(1,11),(1,3),(2,5),(2,12),(3,1);
                CREATE TABLE commands2(rowid INTEGER PRIMARY KEY, command TEXT NOT NULL);
                CREATE TABLE commands2_map(command INTEGER NOT NULL, package INTEGER NOT NULL);
                INSERT INTO commands2(rowid, command) VALUES (1,'7z'),(2,'git'),(3,'code');
                INSERT INTO commands2_map VALUES (1,7),(2,1),(3,5);
                """);
        return path;
    }

    private WingetCatalogIndex Open(bool monikers = true, bool tags = true) => WingetCatalogIndex.Open(Build(monikers, tags));

    [Theory]
    [InlineData("git", "Git.Git")]
    [InlineData("chrome", "Google.Chrome")]
    [InlineData("vscode", "Microsoft.VisualStudioCode")]
    [InlineData("vlc", "VideoLAN.VLC")]
    [InlineData("7zip", "7zip.7zip")]
    [InlineData("discord", "Discord.Discord")]
    [InlineData("GOOGLE.CHROME", "Google.Chrome")]
    [InlineData("Git", "Git.Git")]
    [InlineData("notepad++", "Notepad++.Notepad++")]
    public void WhatWasTypedExactlyIsTheFirstAnswer(string query, string expected)
    {
        using var index = Open();
        var found = index.Search(query);
        Assert.Equal(expected, found[0].Id);
    }

    [Fact]
    public void EveryRowIsAWingetPackageWithItsLatestVersion()
    {
        using var index = Open();
        var git = index.Search("git").Single(x => x.Id == "Git.Git");
        Assert.Equal((ManagerKind.Winget, "Git", "2.57.0", "winget"), (git.Manager, git.Name, git.Version, git.Source));
        Assert.Equal("Winget:Git.Git", git.Key);
        // The moniker rides along for ranking, so another source's ranking of the same list still knows "vscode" is VS Code.
        Assert.Contains("vscode", index.Search("vscode")[0].Hint);
    }

    [Fact]
    public void PartOfANameOrIdFindsThePackage()
    {
        using var index = Open();
        Assert.Contains(index.Search("visual studio"), x => x.Id == "Microsoft.VisualStudioCode");
        Assert.Contains(index.Search("studiocode"), x => x.Id == "Microsoft.VisualStudioCode");
        Assert.Contains(index.Search("hub desk"), x => x.Id == "GitHub.GitHubDesktop");
        Assert.Contains(index.Search("firefox"), x => x.Id == "Mozilla.Firefox");
        // Every word counts, in any order.
        Assert.Contains(index.Search("code visual"), x => x.Id == "Microsoft.VisualStudioCode");
        Assert.DoesNotContain(index.Search("code visual"), x => x.Id == "Git.Git");
    }

    [Fact]
    public void ANameWrittenDifferentlyFindsItsNormalizedForm()
    {
        using var index = Open();
        // "7 zip" and "7-zip" are what people type for "7zip"; the index normalizes names to letters and digits.
        Assert.Equal("7zip.7zip", index.Search("7-zip")[0].Id);
        Assert.Equal("7zip.7zip", index.Search("7 zip")[0].Id);
    }

    [Fact]
    public void ATagAndACommandFindThePackagesThatHaveThem()
    {
        using var index = Open();
        var browsers = index.Search("browser").Select(x => x.Id).ToArray();
        Assert.Contains("Mozilla.Firefox", browsers);
        Assert.Contains("Brave.Brave", browsers);
        Assert.Contains("Google.Chrome", browsers);
        Assert.DoesNotContain("VideoLAN.VLC", browsers);
        // 7z is a command 7-Zip installs, not part of its name or id.
        Assert.Equal("7zip.7zip", index.Search("7z")[0].Id);
        Assert.Equal("Microsoft.VisualStudioCode", index.Search("code")[0].Id);
    }

    [Fact]
    public void ThePrefixOfAnIdOutranksAMatchInTheMiddle()
    {
        using var index = Open();
        var ids = index.Search("google").Select(x => x.Id).ToArray();
        Assert.Equal(["Google.Chrome", "Google.Chrome.Beta"], ids);
        // The stable release before its beta.
        Assert.Equal("Google.Chrome", index.Search("chrom")[0].Id);
    }

    [Fact]
    public void TheAnswerIsCappedAtTheLimit()
    {
        using var index = Open();
        Assert.Equal(2, index.Search("o", 2).Count);
        Assert.True(index.Search("o", 60).Count > 2);
        Assert.Empty(index.Search("git", 0));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("zzzz-no-such-app")]
    [InlineData("'; DROP TABLE packages; --")]
    public void NothingMatchesAnEmptyQueryAWildcardOrAnUnknownApp(string query)
    {
        using var index = Open();
        Assert.Empty(index.Search(query));
        // The index still works afterwards.
        Assert.Equal("Git.Git", index.Search("git")[0].Id);
    }

    [Fact]
    public void AnIndexWithoutTagsOrCommandsStillSearchesNames()
    {
        using var index = Open(tags: false);
        Assert.Equal("Git.Git", index.Search("git")[0].Id);
        Assert.Empty(index.Search("browser"));
    }

    [Fact]
    public void AnEmptyIndexAnswersNothingAndSaysItIsNotAvailable()
    {
        Assert.False(WingetCatalogIndex.Empty.IsAvailable);
        Assert.Empty(WingetCatalogIndex.Empty.Search("git"));
        using var missing = WingetCatalogIndex.Open(Path.Combine(folder, "none.db"));
        Assert.False(missing.IsAvailable);
        Assert.Empty(missing.Search("git"));
    }

    [Fact]
    public void AnIndexWithATableMissingItsColumnsFailsLoudSoTheCommandLineIsAsked()
    {
        using var index = Open(monikers: false);
        Assert.True(index.IsAvailable);
        Assert.Throws<InvalidOperationException>(() => index.Search("git"));
    }

    [Fact]
    public void ASearchIsFastEnoughToRunOnEveryKeystroke()
    {
        using var index = Open();
        index.Search("git");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 50; i++) index.Search("visual studio code");
        Assert.True(clock.ElapsedMilliseconds / 50.0 < 50, $"A search took {clock.ElapsedMilliseconds / 50.0:F1} ms on average.");
    }

    // ---- the Install page's search ----

    private static ManagerStatus Ready(ManagerKind kind) => new(ManagerDefinition.All.Single(x => x.Kind == kind), ManagerHealth.Ready, "1.0", kind + ".exe", "Ready");

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => manager + ".exe";
        public string PowerShell => "powershell.exe";
    }

    private sealed class Runner(Func<CommandSpec, CommandResult> handler) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) { lock (Commands) Commands.Add(command); return Task.FromResult(handler(command)); }
    }

    private const string CliTable = "Name Id      Version\n--------------------\nGit  Git.Git 2.56.0\n";

    [Fact]
    public async Task WingetIsSearchedFromItsIndexWithNoProcessStarted()
    {
        var path = Build();
        var runner = new Runner(_ => throw new InvalidOperationException("winget.exe must not be started."));
        var service = new PackageService(runner, new Locator(), wingetIndex: () => WingetCatalogIndex.Open(path));
        var result = await service.SearchAsync(Ready(ManagerKind.Winget), "vscode");
        Assert.Null(result.Error);
        Assert.Equal("Microsoft.VisualStudioCode", result.Packages[0].Id);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task WithoutAnIndexWingetItselfIsAsked()
    {
        var runner = new Runner(_ => new(0, CliTable, ""));
        foreach (var service in new[] { new PackageService(runner, new Locator()), new PackageService(runner, new Locator(), wingetIndex: () => WingetCatalogIndex.Empty), new PackageService(runner, new Locator(), wingetIndex: () => throw new IOException("locked")) })
        {
            runner.Commands.Clear();
            var result = await service.SearchAsync(Ready(ManagerKind.Winget), "git");
            Assert.Equal("Git.Git", Assert.Single(result.Packages).Id);
            var command = Assert.Single(runner.Commands);
            Assert.Equal(["search", "--query", "git", "--source", "winget", "--count", "60", "--accept-source-agreements", "--disable-interactivity"], command.Arguments.ToArray());
        }
    }

    [Fact]
    public async Task AnIndexThatCannotBeSearchedFallsBackToWingetItselfAndNotesItOnce()
    {
        var path = Build(monikers: false);
        var runner = new Runner(_ => new(0, CliTable, ""));
        var log = new ActivityLog();
        var service = new PackageService(runner, new Locator(), wingetIndex: () => WingetCatalogIndex.Open(path)) { Log = log };
        Assert.Equal("Git.Git", Assert.Single((await service.SearchAsync(Ready(ManagerKind.Winget), "git")).Packages).Id);
        Assert.Equal("Git.Git", Assert.Single((await service.SearchAsync(Ready(ManagerKind.Winget), "gitt")).Packages).Id);
        Assert.Equal(2, runner.Commands.Count);
        Assert.Single(log.Snapshot(), x => x.Message.Contains("command line"));
    }

    [Fact]
    public async Task AHealthProbeStillGoesThroughWingetsOwnCommandLine()
    {
        var path = Build();
        var runner = new Runner(_ => new(0, CliTable, ""));
        var service = new PackageService(runner, new Locator(), wingetIndex: () => WingetCatalogIndex.Open(path));
        var result = await service.ProbeSourceAsync(Ready(ManagerKind.Winget), "git");
        Assert.Equal("Git.Git", Assert.Single(result.Packages).Id);
        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task WarmingUpOpensTheIndexOnceSoTheFirstSearchIsNotTheSlowOne()
    {
        var path = Build();
        var opened = 0;
        var service = new PackageService(new Runner(_ => new(0, "", "")), new Locator(), wingetIndex: () => { Interlocked.Increment(ref opened); return WingetCatalogIndex.Open(path); });
        await service.WarmUpAsync([Ready(ManagerKind.Winget)]);
        Assert.Equal(1, opened);
    }

    [Fact]
    public void TheOpenerFindsTheIndexOnceAndAgainOnlyWhenTheFileIsGone()
    {
        var path = Build();
        var reads = 0;
        // A fake inventory pointing at the folder the index file sits in (…\Public\index.db inside the Microsoft.Winget.Source package).
        var packageFolder = Path.Combine(folder, "Microsoft.Winget.Source_1_neutral__8wekyb3d8bbwe");
        Directory.CreateDirectory(Path.Combine(packageFolder, "Public"));
        File.Copy(path, Path.Combine(packageFolder, "Public", "index.db"));
        var source = new AppxPackageInfo("Microsoft.Winget.Source", "Winget Source", "Microsoft", "Microsoft.Winget.Source_8wekyb3d8bbwe", "Microsoft.Winget.Source_1_neutral__8wekyb3d8bbwe", "1", true, false, packageFolder);
        var open = WingetCatalogIndex.Opener(new Appx(() => { reads++; return [source]; }), Path.Combine(folder, "no-windowsapps"));
        for (var i = 0; i < 3; i++) { using var index = open(); Assert.True(index.IsAvailable); }
        Assert.Equal(1, reads);
        File.Delete(Path.Combine(packageFolder, "Public", "index.db"));
        using var gone = open();
        Assert.False(gone.IsAvailable);
        Assert.Equal(2, reads);
    }

    private sealed class Appx(Func<IReadOnlyList<AppxPackageInfo>> read) : IAppxInventory { public IReadOnlyList<AppxPackageInfo> Read() => read(); }
}
