using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace TidyWindow.Next.Tests;

/// <summary>
/// What a sweep of a PC finds that the first leftover rules missed: stale per-user Visual Studio records, the Start menu's own folder, apps called by a publisher's name, version-glued names,
/// depth-two vendor folders and keys, dead helper registrations, orphaned startup choices, and the programs Windows remembers by their compatibility notes. Every case also checks what must stay untouched.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LeftoverDetectionTests(ITestOutputHelper output) : IDisposable
{
    private static readonly DateTimeOffset Now = FakeLeftoverPc.Now;
    private const string Roaming = FakeLeftoverPc.Profile + @"\AppData\Roaming";
    private const string Local = FakeLeftoverPc.Profile + @"\AppData\Local";
    private const string LocalLow = FakeLeftoverPc.Profile + @"\AppData\LocalLow";
    private const string Explorer = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string RunKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppCompat = @"HKCU\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";
    private const string MuiCache = @"HKCU\SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";

    private readonly RepairSandbox sandbox = new();
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-detect-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        sandbox.Dispose();
        try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static LeftoverScanner Scanner(FakeLeftoverPc pc) => new(pc, () => Now);

    private LeftoverScanResult Orphans(FakeLeftoverPc pc)
    {
        var result = Scanner(pc).ScanOrphans();
        output.WriteLine(string.Join("\n", result.Findings.Select(x => $"{x.Confidence} {x.Score} {x.Kind} {x.Path} {x.ValueName} :: {x.Why}")));
        return result;
    }

    private static LeftoverFinding Find(LeftoverScanResult result, string path, string? value = null) =>
        result.Findings.SingleOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase) && string.Equals(x.ValueName, value, StringComparison.OrdinalIgnoreCase))
        ?? throw new Xunit.Sdk.XunitException($"Not found: {path} {value}. Found:\n" + string.Join("\n", result.Findings.Select(x => $"  {x.Confidence} {x.Score} {x.Kind} {x.Path} {x.ValueName}")));

    private static bool Has(LeftoverScanResult result, string path, string? value = null) =>
        result.Findings.Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase) && string.Equals(x.ValueName, value, StringComparison.OrdinalIgnoreCase));

    private static UninstallEntry Installed(string name, string publisher = "", string location = "") =>
        new(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Guid.NewGuid().ToString("N")[..8], name, "1.0", publisher, "", "", location, "", false, false, false, false);

    private static UninstalledAppFingerprint Fp(string name, string publisher = "", string location = "") =>
        new("t:" + name, name, publisher, location, "", "", "", "", "", [], DateTimeOffset.MinValue);

    // ---- Names ----

    [Theory]
    [InlineData("AndroidStudio2026.2.1", "androidstudio")]
    [InlineData("AndroidStudio2026", "androidstudio")]
    [InlineData("Python3.13", "python")]
    [InlineData("Office2019", "office")]
    [InlineData("Studio 2019", "studio")]
    // What looks like a version but is part of the name stays.
    [InlineData("7-Zip", "7zip")]
    [InlineData("3D Viewer", "3dviewer")]
    [InlineData("Win32Helper", "win32helper")]
    [InlineData("WinSCP2", "winscp2")]
    [InlineData("PS5 Remote", "ps5remote")]
    [InlineData("Notepad++", "notepad++")]
    public void AVersionGluedToALetterIsDroppedButDigitsThatAreTheNameStay(string name, string compact) => Assert.Equal(compact, LeftoverMatcher.Compact(name));

    [Theory]
    [InlineData("Epic Games Launcher", "epicgames")]
    [InlineData("Opera GX Stable", "operagx")]
    [InlineData("Google Chrome Beta", "googlechrome")]
    [InlineData("Brave Browser Nightly", "brave")]
    [InlineData("Foo Updater Canary", "fooupdater")]
    public void ANameThatEndsInAChannelOrKindWordAlsoGoesByTheNameWithoutIt(string name, string extra)
    {
        var names = LeftoverMatcher.TokensOf(Fp(name)).Names;
        Assert.Contains(names, x => x.Compact == extra);
        Assert.Contains(names, x => x.Compact == LeftoverMatcher.Compact(name));
    }

    [Theory]
    [InlineData("Launcher")]
    [InlineData("Game Launcher")]
    [InlineData("Foo Launcher")]
    [InlineData("Data Browser")]
    public void TheShortenedNameIsNeverShortOrGeneric(string name) =>
        Assert.All(LeftoverMatcher.TokensOf(Fp(name)).Names, x => Assert.True(x.Compact.Length >= 5 && !LeftoverMatcher.IsGeneric(x.Compact), x.Compact));

    // ---- Installed apps by their name without the publisher ----

    [Fact]
    public void AnAppListedUnderItsPublishersNameIsInstalledUnderTheNameWithoutIt()
    {
        var pc = new FakeLeftoverPc();
        pc.Entries.Add(Installed("Microsoft Visual Studio Code (User)", "Microsoft Corporation"));
        pc.Entries.Add(Installed("Google Chrome", "Google LLC"));
        pc.Entries.Add(Installed("Adobe Photoshop 2026", "Adobe Inc."));
        pc.Entries.Add(Installed("Acme Widget", "Globex"));
        pc.Entries.Add(Installed("Microsoft Pen", "Microsoft Corporation"));
        var scanner = Scanner(pc);

        Assert.True(scanner.IsInstalled("Visual Studio Code"));
        Assert.True(scanner.IsInstalled("Microsoft Visual Studio Code"));
        Assert.True(scanner.IsInstalled("Chrome"));
        Assert.True(scanner.IsInstalled("Photoshop"));
        // The remainder must be a name of its own: a different product, a partial name, or a leftover of three letters is not it.
        Assert.False(scanner.IsInstalled("Visual Studio"));
        Assert.False(scanner.IsInstalled("Widget"));
        Assert.False(scanner.IsInstalled("Pen"));
    }

    [Fact]
    public void ASweepForAnAppThatIsInstalledUnderItsPublishersNameFindsNothing()
    {
        var pc = new FakeLeftoverPc();
        pc.Entries.Add(Installed("Microsoft Visual Studio Code (User)", "Microsoft Corporation"));
        pc.File(Roaming + @"\VisualStudioCode\settings.json", 100);
        Assert.Empty(Scanner(pc).ScanForQuery("Visual Studio Code").Findings);
        Assert.Empty(Scanner(pc).ScanForApp(Fp("Visual Studio Code")).Findings);
    }

    // ---- Steam, Scoop and Chocolatey ----

    private static string Vdf(params string[] libraries) =>
        "\"libraryfolders\"\n{\n" + string.Concat(libraries.Select((x, i) => $"\t\"{i}\"\n\t{{\n\t\t\"path\"\t\t\"{x.Replace("\\", "\\\\")}\"\n\t}}\n")) + "}\n";

    private static string Acf(string name, string installDir) => $"\"AppState\"\n{{\n\t\"appid\"\t\t\"10\"\n\t\"name\"\t\t\"{name}\"\n\t\"installdir\"\t\t\"{installDir}\"\n}}\n";

    [Fact]
    public void OnlyTheSteamGamesWithAManifestAreInstalled()
    {
        var steam = Path.Combine(folder, "Steam");
        var second = Path.Combine(folder, "Games", "SteamLibrary");
        foreach (var path in new[] { Path.Combine(steam, "steamapps", "common", "Half Game Dir"), Path.Combine(steam, "steamapps", "common", "Leftover Game"), Path.Combine(second, "steamapps", "common", "Far Game") })
            Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"), Vdf(steam, second, Path.Combine(folder, "Gone Library")));
        File.WriteAllText(Path.Combine(steam, "steamapps", "appmanifest_1.acf"), Acf("Half Game", "Half Game Dir"));
        File.WriteAllText(Path.Combine(second, "steamapps", "appmanifest_2.acf"), Acf("Far Game", "Far Game"));
        File.WriteAllText(Path.Combine(second, "steamapps", "appmanifest_3.acf"), Acf("Escapes", @"..\..\Windows"));

        var libraries = ManagedAppReader.SteamLibraries([steam]);
        Assert.Equal(2, libraries.Count);
        var games = ManagedAppReader.Steam(libraries);
        Assert.Equal(["Far Game", "Half Game"], games.Select(x => x.Name).Order().ToArray());
        Assert.All(games, x => Assert.Equal("Steam", x.Source));
        Assert.Contains(games, x => x.Folder == Path.Combine(steam, "steamapps", "common", "Half Game Dir"));
        // "Leftover Game" has a folder and no manifest: it is not installed. A manifest that names a folder outside common is never believed.
        Assert.DoesNotContain(games, x => x.Folder.Contains("Leftover", StringComparison.Ordinal) || x.Folder.Contains("Windows", StringComparison.Ordinal));
        Assert.Equal(2, ManagedAppReader.SteamCommonFolders(libraries).Count);
    }

    [Fact]
    public void ScoopAppsAndChocolateyPackagesAreInstalledButScoopItselfIsNotAnApp()
    {
        foreach (var path in new[] { @"scoop\apps\git", @"scoop\apps\scoop", @"scoop\apps\7zip", @"choco\lib\nodejs", @"choco\lib\putty" }) Directory.CreateDirectory(Path.Combine(folder, path));
        var scoop = ManagedAppReader.Scoop([Path.Combine(folder, "scoop"), Path.Combine(folder, "missing")]);
        Assert.Equal(["7zip", "git"], scoop.Select(x => x.Name).Order().ToArray());
        Assert.All(scoop, x => Assert.Equal("Scoop", x.Source));
        var choco = ManagedAppReader.Chocolatey([Path.Combine(folder, "choco")]);
        Assert.Equal(["nodejs", "putty"], choco.Select(x => x.Name).Order().ToArray());
    }

    [Fact]
    public void AnAppAManagerKeepsIsNeverSweptForAndItsFolderIsNeverOffered()
    {
        var game = @"C:\Program Files (x86)\Steam\steamapps\common\Once Human";
        var pc = new FakeLeftoverPc();
        pc.Managed.Add(new("Once Human", "Steam", game));
        pc.Managed.Add(new("ripgrep", "Scoop", FakeLeftoverPc.Profile + @"\scoop\apps\ripgrep"));
        pc.File(game + @"\data.pak", 500);
        pc.File(Roaming + @"\Once Human\settings.ini", 200);
        pc.File(Local + @"\OnceHuman\cache.bin", 300);

        var index = pc.Index();
        Assert.True(index.IsInstalled("oncehuman"));
        Assert.NotNull(index.FolderVeto(game));
        Assert.Contains("Steam", index.FolderVeto(game));
        Assert.Empty(Scanner(pc).ScanForQuery("Once Human").Findings);
        Assert.DoesNotContain(Orphans(pc).Findings, x => x.Path.Contains("Once Human", StringComparison.OrdinalIgnoreCase) || x.Path.Contains("OnceHuman", StringComparison.OrdinalIgnoreCase));
    }

    // ---- Vendor folders and keys, one level down ----

    [Fact]
    public void AFolderOneLevelDownInAVendorFolderIsFoundWithoutKnowingThePublisher()
    {
        var pc = new FakeLeftoverPc();
        pc.File(Local + @"\Google\AndroidStudio2026.2.1\caches\x.bin", 4_000);
        pc.File(Roaming + @"\Google\AndroidStudio2026.2.1\options.xml", 300);
        pc.File(Local + @"\Google\Chrome\User Data\Default\prefs", 900);
        pc.File(Local + @"\Microsoft\AndroidStudio2026.2.1\x.bin", 10);
        var result = Scanner(pc).ScanForQuery("Android Studio");

        Assert.Equal(LeftoverConfidence.Review, Find(result, Local + @"\Google\AndroidStudio2026.2.1").Confidence);
        Assert.Equal(LeftoverConfidence.Review, Find(result, Roaming + @"\Google\AndroidStudio2026.2.1").Confidence);
        // Another program's folder in the same vendor folder, the vendor folder itself and Microsoft's own are left alone.
        Assert.Equal(2, result.Findings.Count);
    }

    [Fact]
    public void AKeyOneLevelDownInAVendorKeyIsFoundAndAFolderNamedWithoutTheLauncherWordToo()
    {
        var pc = new FakeLeftoverPc();
        pc.Key(@"HKCU\SOFTWARE\Epic Games\EpicGamesLauncher", ("Theme", "dark"));
        pc.Key(@"HKCU\SOFTWARE\Epic Games\EOS", ("Other", "1"));
        pc.Key(@"HKCU\SOFTWARE\Microsoft\EpicGamesLauncher", ("Nope", "1"));
        pc.File(Local + @"\Epic Games\Launcher\Saved\x.log", 50);
        var result = Scanner(pc).ScanForQuery("Epic Games Launcher");

        Assert.Equal(LeftoverConfidence.Review, Find(result, @"HKCU\SOFTWARE\Epic Games\EpicGamesLauncher").Confidence);
        Assert.False(Has(result, @"HKCU\SOFTWARE\Epic Games\EOS"));
        Assert.False(Has(result, @"HKCU\SOFTWARE\Epic Games"));
        Assert.False(Has(result, @"HKCU\SOFTWARE\Microsoft\EpicGamesLauncher"));
        Assert.Equal(LeftoverConfidence.Review, Find(result, Local + @"\Epic Games").Confidence);
    }

    // ---- Visual-Studio-style dead keys and what must not be touched ----

    [Fact]
    public void AKeyWhoseValueNamesAGoneProgramFolderIsFoundWhateverThatValueIsCalled()
    {
        var pc = new FakeLeftoverPc();
        pc.Key(@"HKLM\SOFTWARE\Ghosty", ("exe64", @"C:\Program Files\Acme Ghost\ghost.exe"));
        pc.Key(@"HKLM\SOFTWARE\Alive", ("exe64", @"C:\Program Files\Alive\alive.exe"));
        pc.File(@"C:\Program Files\Alive\alive.exe");
        pc.Key(@"HKLM\SOFTWARE\Tempy", ("last", @"C:\Windows\Temp\tempy\x.exe"));
        pc.Key(@"HKLM\SOFTWARE\Downy", ("last", @"C:\Users\tester\Downloads\Downy\d.exe"));
        pc.Key(@"HKLM\SOFTWARE\Listy", ("paths", @"C:\Program Files\Listy\a.exe;C:\Program Files\Listy\b.exe"));
        pc.Key(@"HKLM\SOFTWARE\Varry", ("p", @"%UNSET_FOR_TEST%\Varry\v.exe"));
        pc.Key(@"HKLM\SOFTWARE\Faraway", ("p", @"D:\Games\Faraway\f.exe"));
        pc.Key(@"HKLM\SOFTWARE\Plain", ("last", @"C:\Data\Plain\p.txt"));
        var result = Orphans(pc);

        var key = Find(result, @"HKLM\SOFTWARE\Ghosty");
        Assert.Equal(LeftoverConfidence.Review, key.Confidence);
        Assert.Contains("no longer exists", key.Why);
        Assert.True(key.NeedsAdmin);
        Assert.Single(result.Findings);
    }

    [Fact]
    public void AKeyWithAnythingLiveInItOrUnderItIsNeverOfferedButItsDeadSiblingsAre()
    {
        var pc = new FakeLeftoverPc();
        pc.File(FakeLeftoverPc.Profile + @"\Tools\claude-host.json", 100);
        pc.Key(@"HKCU\SOFTWARE\BraveSoftware\Brave-Browser", ("Path", Local + @"\BraveSoftware\Brave-Browser\Application"));
        pc.Key(@"HKCU\SOFTWARE\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.anthropic.claude", ("", FakeLeftoverPc.Profile + @"\Tools\claude-host.json"));
        pc.Key(@"HKCU\SOFTWARE\BraveSoftware\Update", ("InstallerPath", Local + @"\BraveSoftware\Update\BraveUpdate.exe"));
        pc.Key(@"HKCU\SOFTWARE\BraveSoftware\Promo", ("Path", Local + @"\BraveSoftware\Promo"));
        var result = Orphans(pc);

        Assert.True(Has(result, @"HKCU\SOFTWARE\BraveSoftware\Update"));
        Assert.True(Has(result, @"HKCU\SOFTWARE\BraveSoftware\Promo"));
        Assert.False(Has(result, @"HKCU\SOFTWARE\BraveSoftware"));
        Assert.False(Has(result, @"HKCU\SOFTWARE\BraveSoftware\Brave-Browser"));
        Assert.False(Has(result, @"HKCU\SOFTWARE\BraveSoftware\Brave-Browser\NativeMessagingHosts"));
        Assert.False(Has(result, @"HKCU\SOFTWARE\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.anthropic.claude"));
        Assert.Equal(2, result.Findings.Count);
    }

    // ---- Browser helper registrations ----

    [Fact]
    public void ABrowserHelperWhoseManifestIsGoneIsFoundAndItsLiveSiblingsAndTheListAreNot()
    {
        var pc = new FakeLeftoverPc();
        pc.Key(@"HKCU\SOFTWARE\Google\Chrome\NativeMessagingHosts\com.dead.host", ("", @"C:\Gone\com.dead.host.json"));
        pc.Key(@"HKCU\SOFTWARE\Google\Chrome\NativeMessagingHosts\com.live.host", ("", @"C:\Tools\live.json"));
        pc.File(@"C:\Tools\live.json", 10);
        pc.Key(@"HKLM\SOFTWARE\Microsoft\Edge\NativeMessagingHosts\com.dead.edge", ("", @"C:\Gone\edge.json"));
        pc.Key(@"HKLM\SOFTWARE\Microsoft\Edge\NativeMessagingHosts\com.microsoft.thing", ("", @"C:\Gone\ms.json"));
        pc.Key(@"HKLM\SOFTWARE\Mozilla\NativeMessagingHosts\com.unset", ("", @"%UNSET_FOR_TEST%\x.json"));
        pc.Key(@"HKLM\SOFTWARE\Mozilla\NativeMessagingHosts\com.store", ("", @"C:\Program Files\WindowsApps\Foo_1\x.json"));
        pc.Key(@"HKLM\SOFTWARE\Mozilla\NativeMessagingHosts\com.nodefault", ("Other", "x"));
        pc.Key(@"HKLM\SOFTWARE\Mozilla\NativeMessagingHosts\com.windows", ("", @"C:\Windows\System32\gone.json"));
        var result = Orphans(pc);

        var dead = Find(result, @"HKCU\SOFTWARE\Google\Chrome\NativeMessagingHosts\com.dead.host");
        Assert.Equal(LeftoverConfidence.High, dead.Confidence);
        Assert.False(dead.NeedsAdmin);
        var edge = Find(result, @"HKLM\SOFTWARE\Microsoft\Edge\NativeMessagingHosts\com.dead.edge");
        Assert.Equal(LeftoverConfidence.High, edge.Confidence);
        Assert.True(edge.NeedsAdmin);
        Assert.Equal(2, result.Findings.Count);
        Assert.False(Has(result, @"HKCU\SOFTWARE\Google\Chrome\NativeMessagingHosts"));
        Assert.False(Has(result, @"HKLM\SOFTWARE\Microsoft\Edge"));
    }

    [Fact]
    public void ABrowserHelperOfAProgramThatIsStillInstalledIsLeftToThatProgram()
    {
        var pc = new FakeLeftoverPc();
        pc.Entries.Add(Installed("Acme Sync", "Acme", @"C:\Program Files\Acme Sync"));
        pc.File(@"C:\Program Files\Acme Sync\sync.exe", 10);
        pc.Key(@"HKLM\SOFTWARE\Google\Chrome\NativeMessagingHosts\com.acme.sync", ("", @"C:\Program Files\Acme Sync\host\com.acme.sync.json"));
        Assert.Empty(Orphans(pc).Findings);
    }

    // ---- App Paths ----

    [Fact]
    public void AnAppPathsEntryForAProgramThatIsGoneIsFoundAndWindowsOwnAndLiveOnesAreNot()
    {
        var holder = @"HKLM\" + AppPaths;
        var pc = new FakeLeftoverPc();
        pc.Key(holder + @"\ghost.exe", ("", @"C:\Program Files\Ghost\ghost.exe"), ("Path", @"C:\Program Files\Ghost"));
        pc.Key(holder + @"\alive.exe", ("", @"C:\Program Files\Alive\alive.exe"));
        pc.File(@"C:\Program Files\Alive\alive.exe");
        pc.Key(holder + @"\store.exe", ("", @"C:\Program Files\WindowsApps\X_1\store.exe"));
        pc.Key(holder + @"\win.exe", ("", @"C:\Windows\System32\gone.exe"));
        pc.Key(holder + @"\office.exe", ("", @"C:\Program Files\Microsoft Office\root\office.exe"));
        pc.Key(holder + @"\blank.exe", ("Path", @"C:\Program Files\Blank"));
        pc.Key(holder + @"\notexe.dll", ("", @"C:\Program Files\Ghost\ghost.dll"));
        pc.Key(@"HKCU\" + AppPaths + @"\userghost.exe", ("", Local + @"\UserGhost\userghost.exe"));
        var result = Orphans(pc);

        var machine = Find(result, holder + @"\ghost.exe");
        Assert.Equal(LeftoverConfidence.High, machine.Confidence);
        Assert.True(machine.NeedsAdmin);
        Assert.False(Find(result, @"HKCU\" + AppPaths + @"\userghost.exe").NeedsAdmin);
        Assert.Equal(2, result.Findings.Count);
        Assert.False(Has(result, holder));
    }

    // ---- Startup choices left behind ----

    [Fact]
    public void AStartupChoiceWhoseEntryIsGoneIsFoundAndOnesThatAreStillUsedOrWindowsOwnAreNot()
    {
        var pc = new FakeLeftoverPc();
        var run = @"HKCU\" + Explorer + @"\Run";
        pc.Key(run, ("Ghosty", ""), ("Present", ""), ("SecurityHealth", ""), ("OneDrive", ""), ("Installed App", ""), ("MicrosoftEdgeAutoLaunch_0123456789ABC", ""), ("Daxon", ""));
        pc.Key(RunKey, ("Present", @"C:\x\present.exe"));
        pc.File(@"C:\x\present.exe").File(@"C:\x\once.exe");
        pc.Entries.Add(Installed("Installed App", "Acme"));
        pc.Key(@"HKLM\" + Explorer + @"\Run32", ("Ghost32", ""), ("Once32", ""));
        pc.Key(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", ("Once32", @"C:\x\once.exe"));
        var startupKey = @"HKCU\" + Explorer + @"\StartupFolder";
        pc.Key(startupKey, ("Gone Tool.lnk", ""), ("Kept Tool.lnk", ""));
        pc.File(Roaming + @"\Microsoft\Windows\Start Menu\Programs\Startup\Kept Tool.lnk", 1);
        // Daxon still has programs in its own folder: it is installed whatever the lists say.
        pc.File(Local + @"\Daxon\daxon.exe", 100);
        var result = Orphans(pc);

        var ghost = Find(result, run, "Ghosty");
        Assert.Equal(LeftoverKind.RegistryValue, ghost.Kind);
        Assert.Equal(LeftoverArea.RegistryStartup, ghost.Area);
        Assert.Equal(LeftoverConfidence.High, ghost.Confidence);
        Assert.False(ghost.NeedsAdmin);
        Assert.True(Find(result, @"HKLM\" + Explorer + @"\Run32", "Ghost32").NeedsAdmin);
        Assert.Equal(LeftoverConfidence.High, Find(result, startupKey, "Gone Tool.lnk").Confidence);
        Assert.Equal(3, result.Findings.Count);
    }

    [Fact]
    public void WhatAnOrphanedStartupChoiceNamesLeadsToItsDataButOnlyForReview()
    {
        var pc = new FakeLeftoverPc();
        pc.Key(@"HKCU\" + Explorer + @"\Run", ("NortonUI.exe", ""), ("Opera GX Stable", ""));
        pc.File(Roaming + @"\Norton\prefs.dat", 3_000);
        pc.File(LocalLow + @"\Opera Software\Opera GX\x.bin", 100);
        pc.File(Local + @"\Opera GX\x.bin", 100);
        pc.File(Local + @"\Norton\a.dat", 100);
        var result = Orphans(pc);

        Assert.Equal(LeftoverConfidence.Review, Find(result, Roaming + @"\Norton").Confidence);
        Assert.Equal(LeftoverConfidence.Review, Find(result, Local + @"\Norton").Confidence);
        Assert.Equal(LeftoverConfidence.Review, Find(result, Local + @"\Opera GX").Confidence);
        Assert.All(result.Findings.Where(x => x.Kind == LeftoverKind.Folder), x => Assert.Equal(LeftoverConfidence.Review, x.Confidence));
    }

    // ---- Start menu: broken shortcuts and what they lead to ----

    [Fact]
    public void ABrokenShortcutStraightUnderTheStartMenuIsFoundAndLeadsToTheDataOfItsProgram()
    {
        var menu = new ShortcutRoot(@"C:\ProgramData\Microsoft\Windows\Start Menu", ShortcutArea.StartMenu, true);
        var pc = new FakeLeftoverPc();
        pc.ExtraRoots.Add(menu);
        pc.Shortcut(menu, @"QuadSpinner\Gaea 2.0.lnk", @"C:\Program Files\QuadSpinner\Gaea 2\Gaea.exe");
        pc.Shortcut(FakeLeftoverPc.CommonMenu, @"Fine\Fine.lnk", @"C:\Program Files\Fine\fine.exe");
        pc.File(@"C:\Program Files\Fine\fine.exe", 10);
        pc.File(LocalLow + @"\QuadSpinner\Gaea 2\Player.log", 800);
        var result = Orphans(pc);

        var link = Find(result, menu.Path + @"\QuadSpinner\Gaea 2.0.lnk");
        Assert.Equal(LeftoverKind.Shortcut, link.Kind);
        Assert.Equal(LeftoverConfidence.High, link.Confidence);
        Assert.True(link.NeedsAdmin);
        // The program it started left data under its publisher's name: found through the shortcut, and only for review.
        var data = Find(result, LocalLow + @"\QuadSpinner");
        Assert.Equal(LeftoverConfidence.Review, data.Confidence);
        Assert.Equal(1, result.Findings.Count(x => x.Kind == LeftoverKind.Shortcut));
    }

    // ---- What Windows remembers of programs that ran from places that are gone ----

    private static FakeLeftoverPc Tombstoned()
    {
        var pc = new FakeLeftoverPc();
        pc.Key(AppCompat,
            (@"C:\Program Files\Ghostware\ghostware.exe", ""),
            (@"C:\Program Files\Ghostware\Tools\helper.exe", ""),
            (@"C:\Users\tester\AppData\Local\Discord\app-1.0.9250\Discord.exe", ""),
            (@"C:\Users\tester\AppData\Local\Roblox\Versions\version-old\RobloxPlayerBeta.exe", ""),
            (@"C:\Users\tester\Downloads\Setupper\setup.exe", ""),
            (@"C:\Windows\Temp\Tempy\tempy.exe", ""),
            (@"C:\Users\tester\Developer\Proj\bin\Debug\proj.exe", ""),
            (@"C:\Users\tester\Developer\Proj2\target\release\proj2.exe", ""),
            (@"C:\Program Files\WindowsApps\Storey_1\storey.exe", ""),
            (@"C:\Program Files\TidyWindow\TidyWindow.exe", ""),
            (@"C:\Program Files\Installed\inst.exe", ""),
            (@"C:\Program Files\Blocked\blocked.exe", ""),
            (@"C:\Program Files\Hollow\hollow.exe", ""),
            (@"C:\Program Files\Microsoft Office\office.exe", ""),
            (@"D:\Away\away.exe", ""));
        pc.Key(MuiCache, (@"C:\Program Files\Ghostware\ghostware.exe.FriendlyAppName", "Ghostware Studio"), (@"C:\Program Files\Ghostware\ghostware.exe.ApplicationCompany", "Ghostware Inc."));
        pc.File(@"C:\Users\tester\AppData\Local\Discord\app-1.0.9253\Discord.exe", 10);
        pc.File(@"C:\Users\tester\AppData\Local\Roblox\Versions\version-new\RobloxPlayerBeta.exe", 10);
        pc.File(@"C:\Program Files\Installed\inst.exe", 10);
        pc.File(@"C:\Program Files\Hollow\readme.txt", 10);
        pc.Dir(@"C:\Program Files\Blocked");
        pc.Entries.Add(Installed("Totally Other", "Other Co", @"C:\Program Files\Blocked"));
        foreach (var name in new[] { "Ghostware", "Discord", "Roblox", "Setupper", "Tempy", "Proj", "Proj2", "Storey", "Installed", "Blocked", "Hollow" })
            pc.File(Roaming + @"\" + name + @"\data.json", 1_000);
        pc.File(Local + @"\Ghostware\cache.bin", 3_000);
        pc.Key(@"HKCU\SOFTWARE\Ghostware\Settings", ("Theme", "dark"));
        pc.Key(@"HKCU\SOFTWARE\Ghostware\Live", ("Folder", FakeLeftoverPc.Profile));
        return pc;
    }

    [Fact]
    public void AProgramWhoseCompatibilityNoteNamesAGoneFolderLeadsToItsLeftoversButOnlyForReview()
    {
        var result = Orphans(Tombstoned());

        // The data folders: an exact match on the install folder's name is worth 6, which would be High, and is held at Review.
        var roaming = Find(result, Roaming + @"\Ghostware");
        Assert.Equal(LeftoverConfidence.Review, roaming.Confidence);
        Assert.True(roaming.Score >= 6);
        Assert.Equal(LeftoverConfidence.Review, Find(result, Local + @"\Ghostware").Confidence);
        Assert.Equal(LeftoverConfidence.Review, Find(result, Roaming + @"\Hollow").Confidence);

        // The notes themselves, for the gone folder.
        var note = Find(result, AppCompat, @"C:\Program Files\Ghostware\ghostware.exe");
        Assert.Equal(LeftoverArea.RegistryAppCompat, note.Area);
        Assert.Equal(LeftoverConfidence.Review, note.Confidence);
        Assert.Equal(LeftoverConfidence.Review, Find(result, AppCompat, @"C:\Program Files\Ghostware\Tools\helper.exe").Confidence);
        // Registry keys of the program are found as well, unless one of them holds something that is there.
        Assert.False(Has(result, @"HKCU\SOFTWARE\Ghostware"));
    }

    [Fact]
    public void AppsThatAreStillThereAreNeverTakenForGone()
    {
        var result = Orphans(Tombstoned());
        // Version folders of an app that updates itself, an app that is installed, one that a list entry still covers, and every place a program does not live.
        foreach (var kept in new[] { "Discord", "Roblox", "Setupper", "Tempy", "Proj", "Proj2", "Storey", "Installed", "Blocked", "Microsoft Office" })
        {
            Assert.False(result.Findings.Any(x => x.Kind == LeftoverKind.Folder && (x.Path.Contains(@"\" + kept + @"\", StringComparison.OrdinalIgnoreCase) || x.Path.EndsWith(@"\" + kept, StringComparison.OrdinalIgnoreCase))), kept);
            Assert.False(result.Findings.Any(x => x.ValueName is { } name && name.Contains(@"\" + kept + @"\", StringComparison.OrdinalIgnoreCase)), kept);
        }
        Assert.DoesNotContain(result.Findings, x => x.ValueName is { } name && name.Contains("TidyWindow", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Findings, x => x.ValueName is { } name && name.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AnUninstalledSteamGameWithNoManifestAndNoProgramLeadsToItsDataOnlyForReview()
    {
        var common = @"C:\Program Files (x86)\Steam\steamapps\common";
        var pc = new FakeLeftoverPc();
        pc.SteamCommon.Add(common);
        pc.File(common + @"\Gone Game\data\save.dat", 1_000);
        pc.File(common + @"\Steamworks Shared\x.dat", 10);
        pc.File(common + @"\Live Game\game.exe", 10);
        pc.File(common + @"\Manifested Data Game\x.dat", 10);
        pc.Managed.Add(new("Manifested Data Game", "Steam", common + @"\Manifested Data Game"));
        foreach (var name in new[] { "Gone Game", "Steamworks Shared", "Live Game", "Manifested Data Game" }) pc.File(Roaming + @"\" + name + @"\c.ini", 100);
        var result = Orphans(pc);

        Assert.Equal(LeftoverConfidence.Review, Find(result, Roaming + @"\Gone Game").Confidence);
        Assert.False(Has(result, Roaming + @"\Steamworks Shared"));
        Assert.False(Has(result, Roaming + @"\Live Game"));
        Assert.False(Has(result, Roaming + @"\Manifested Data Game"));
    }

    // ---- Speed ----

    [Fact]
    public void EveryRegistryKeyIsReadOnceWhateverNumberOfAppsAreCorrelated()
    {
        var pc = Tombstoned();
        pc.Key(@"HKCU\" + Explorer + @"\Run", ("Ghosty", ""), ("Daxon", ""), ("ClearVox", ""));
        pc.Key(@"HKLM\SOFTWARE\Ghosty", ("exe64", @"C:\Program Files\Acme Ghost\ghost.exe"));
        pc.Key(@"HKLM\SOFTWARE\Vendor\App", ("Path", @"C:\Program Files\Vendor\App"));
        Orphans(pc);
        Assert.NotEmpty(pc.ValueReads);
        Assert.All(pc.ValueReads, x => Assert.True(x.Value == 1, $"{x.Key} was read {x.Value} times"));
    }

    // ---- What the repair rules allow ----

    [Theory]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe")]
    [InlineData(@"HKCU\SOFTWARE\Mozilla\NativeMessagingHosts\com.norton.vpn")]
    [InlineData(@"HKCU\SOFTWARE\Google\Chrome\NativeMessagingHosts\com.norton.vpn")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Edge\NativeMessagingHosts\com.norton.vpn")]
    [InlineData(@"HKCU\SOFTWARE\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.anthropic.claude")]
    public void ADeadAppPathOrBrowserHelperMayBeRemovedByTheUser(string key)
    {
        Assert.True(RegistryRepair.User.IsAllowed(key), key);
        Assert.False(RegistryRepair.Machine.IsAllowed(key), key);
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe")]
    [InlineData(@"HKLM\SOFTWARE\Mozilla\NativeMessagingHosts\com.norton.vpn")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Google\Chrome\NativeMessagingHosts\com.norton.vpn")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Edge\NativeMessagingHosts\com.norton.vpn")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Edge\NativeMessagingHosts\com.norton.vpn")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Norton\Browser\NativeMessagingHosts\com.norton.vpn")]
    public void ADeadAppPathOrBrowserHelperMayBeRemovedByTheHelper(string key)
    {
        Assert.True(RegistryRepair.Machine.IsAllowed(key), key);
        Assert.True(RegistryRepair.Elevated(RepairSandbox.Sid).IsAllowed(key), key);
        Assert.False(RegistryRepair.User.IsAllowed(key), key);
    }

    [Theory]
    // The lists themselves, the browsers' own keys, and every protected key stay out of reach.
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\a\b")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe\Sub")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppPaths\WinRAR.exe")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Edge")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Edge\NativeMessagingHosts")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Edge\NativeMessagingHosts\h\Deep")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Other\NativeMessagingHosts\h")]
    [InlineData(@"HKLM\SOFTWARE\Windows\NativeMessagingHosts\h")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Foo\NativeMessagingHosts\h")]
    [InlineData(@"HKLM\SOFTWARE\Intel\App\NativeMessagingHosts\h")]
    [InlineData(@"HKLM\SOFTWARE\Google\Chrome\NativeMessagingHosts\h\Deep")]
    [InlineData(@"HKLM\SOFTWARE\Mozilla\Other\Deeper\NativeMessagingHosts\h")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run")]
    public void NothingElseNearThemMayBeRemoved(string key)
    {
        Assert.False(RegistryRepair.Machine.IsAllowed(key), key);
        Assert.False(RegistryRepair.User.IsAllowed(key.Replace("HKLM", "HKCU")), key);
    }

    [Theory]
    [InlineData(@"HKCU\" + Explorer + @"\Run", "Daxon")]
    [InlineData(@"HKCU\" + Explorer + @"\Run32", "Daxon")]
    [InlineData(@"HKCU\" + Explorer + @"\StartupFolder", "Gone Tool.lnk")]
    public void AStartupChoiceMayBeRemovedByTheUser(string key, string name)
    {
        Assert.True(RegistryRepair.User.IsValueRemovable(key, name));
        Assert.False(RegistryRepair.User.IsValueAllowed(key, name));
    }

    [Theory]
    [InlineData(@"HKLM\" + Explorer + @"\Run", "NortonUI.exe")]
    [InlineData(@"HKLM\" + Explorer + @"\Run32", "Daxon")]
    [InlineData(@"HKLM\" + Explorer + @"\StartupFolder", "Tailscale.lnk")]
    public void AStartupChoiceMayBeRemovedByTheHelper(string key, string name)
    {
        Assert.True(RegistryRepair.Machine.IsValueRemovable(key, name));
        Assert.False(RegistryRepair.Machine.IsValueAllowed(key, name));
    }

    [Theory]
    [InlineData(@"HKCU\" + Explorer + @"\Other", "Daxon")]
    [InlineData(@"HKCU\" + Explorer, "Run")]
    [InlineData(@"HKCU\" + Explorer + @"\Run\Sub", "Daxon")]
    [InlineData(@"HKCU\" + Explorer + @"\Run", "")]
    public void NoOtherExplorerValueMayBeRemoved(string key, string name)
    {
        Assert.False(RegistryRepair.User.IsValueRemovable(key, name));
        Assert.False(RegistryRepair.Machine.IsValueRemovable(key, name));
    }

    [Theory]
    [InlineData(@"HKCU\" + Explorer + @"\Run")]
    [InlineData(@"HKCU\" + Explorer + @"\Run32")]
    [InlineData(@"HKCU\" + Explorer + @"\StartupFolder")]
    [InlineData(@"HKLM\" + Explorer + @"\Run")]
    [InlineData(@"HKLM\" + Explorer + @"\Run32")]
    [InlineData(@"HKLM\" + Explorer + @"\StartupFolder")]
    public void AStartupChoiceIsBackedUpPutBackAndNeverLeavesTheListGone(string key)
    {
        var binary = new byte[] { 3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        sandbox.Put(key, ("Daxon", binary), ("Other", binary));
        var before = sandbox.Dump();
        var repair = sandbox.Elevated();

        Assert.False(repair.IsValueAllowed(key, "Evil"));
        Assert.Throws<InvalidOperationException>(() => repair.SetText(key, "Evil", "x"));
        var copy = repair.DeleteValue(key, "Daxon")!;
        Assert.True(copy.ValuesOnly);
        Assert.False(sandbox.HasValue(key, "Daxon"));
        Assert.True(sandbox.HasValue(key, "Other"));
        Assert.True(repair.CanRestore(copy));
        // Taking out the last value leaves the list: Windows keeps it whether or not it holds anything.
        repair.DeleteValue(key, "Other");
        Assert.True(sandbox.Has(key));
        repair.Restore(copy);
        Assert.True(sandbox.HasValue(key, "Daxon"));
        Assert.False(sandbox.HasValue(key, "Other"));
        Assert.NotEqual(before, sandbox.Dump());
        Assert.False(repair.CanRestore(copy with { Path = key.Replace("StartupApproved", "Other") }));
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Mozilla\NativeMessagingHosts\com.norton.vpn", @"HKLM\SOFTWARE\Mozilla\NativeMessagingHosts")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Edge\NativeMessagingHosts\com.norton.vpn", @"HKLM\SOFTWARE\Microsoft\Edge\NativeMessagingHosts")]
    [InlineData(@"HKLM\SOFTWARE\BraveSoftware\Brave-Browser\NativeMessagingHosts\com.norton.vpn", @"HKLM\SOFTWARE\BraveSoftware\Brave-Browser\NativeMessagingHosts")]
    [InlineData(@"HKLM\" + AppPaths + @"\WinRAR.exe", @"HKLM\" + AppPaths)]
    [InlineData(@"HKCU\" + AppPaths + @"\WinRAR.exe", @"HKCU\" + AppPaths)]
    public void ADeadHelperOrAppPathIsBackedUpAndPutBackExactlyAndItsNeighboursAreUntouched(string key, string holder)
    {
        sandbox.Put(key, ("", @"C:\Gone\x.json"), ("Path", @"C:\Gone"));
        sandbox.Put(holder + @"\neighbour", ("", @"C:\Here\y.json"));
        var before = sandbox.Dump();
        var repair = sandbox.Elevated();

        var copy = repair.Delete(key)!;
        Assert.False(sandbox.Has(key));
        Assert.True(sandbox.Has(holder + @"\neighbour"));
        Assert.True(sandbox.Has(holder));
        Assert.True(repair.CanRestore(copy));
        repair.Restore(copy);
        Assert.Equal(before, sandbox.Dump());
        // The list of helpers (or App Paths) is not on the list: only a program's own key, which the general rules already name, could be.
        if (!RegistryRepair.Machine.IsAllowed(holder) && !RegistryRepair.User.IsAllowed(holder)) Assert.Throws<InvalidOperationException>(() => repair.Delete(holder));
    }

    [Fact]
    public void AKeyThatIsNotAHelperOrAnAppPathIsNeverReachedByTheirRules()
    {
        sandbox.Put(@"HKLM\SOFTWARE\Microsoft\Edge\Other", ("a", "b"));
        var repair = sandbox.Elevated();
        Assert.Throws<InvalidOperationException>(() => repair.Delete(@"HKLM\SOFTWARE\Microsoft\Edge\Other"));
        Assert.True(sandbox.Has(@"HKLM\SOFTWARE\Microsoft\Edge\Other"));
    }

    [Theory]
    [InlineData("x64dbg", "x64dbg")]
    [InlineData("Mp3tag", "mp3tag")]
    [InlineData("Log4j", "log4j")]
    [InlineData("H264Decoder", "h264decoder")]
    [InlineData("Foo 1.2.3", "foo")]
    [InlineData("Foo-v2", "foo")]
    public void ADigitRunWithoutADotOrAYearIsPartOfTheName(string name, string compact) => Assert.Equal(compact, LeftoverMatcher.Compact(name));

    [Fact]
    public void ABundledSetupHelperInATombstoneDoesNotFlagASharedOrActiveServiceComponent()
    {
        var pc = new FakeLeftoverPc();
        pc.File(@"C:\Program Files (x86)\EasyAntiCheat\EasyAntiCheat.exe");
        pc.Services.Add(@"C:\Program Files (x86)\EasyAntiCheat\EasyAntiCheat.exe");
        pc.File(Roaming + @"\EasyAntiCheat\loader.log", 2048);
        pc.Key(@"HKLM\SOFTWARE\WOW6432Node\EasyAntiCheat", ("GamesInstalled", "112"));
        pc.Key(AppCompat, (@"C:\Program Files\Epic Games\Paladins\Binaries\EasyAntiCheat\EasyAntiCheat_Setup.exe", "1"));

        var result = Orphans(pc);
        Assert.DoesNotContain(result.Findings, x => x.Path.Contains("EasyAntiCheat", StringComparison.OrdinalIgnoreCase) && x.Area != LeftoverArea.RegistryAppCompat);
    }

    [Fact]
    public void AnActiveWindowsServiceProtectsItsNameWhileADeadServiceDoesNot()
    {
        var pc = new FakeLeftoverPc();
        pc.File(@"C:\Program Files (x86)\EasyAntiCheat\EasyAntiCheat.exe");
        pc.Services.Add(@"C:\Program Files (x86)\EasyAntiCheat\EasyAntiCheat.exe");
        pc.Services.Add(@"C:\Program Files (x86)\Steam\steamapps\common\Once Human\NEProtect.sys");

        var index = new InstalledFootprintIndex(pc.Footprint(), pc);
        Assert.True(index.IsInstalled("easyanticheat"));
        Assert.False(index.IsInstalled("neprotect"));
    }

    [Fact]
    public void OrphanSweepDropsRedundantChildRegistryKeyWhenParentIsOfferedAtSameOrStrongerConfidence()
    {
        var pc = new FakeLeftoverPc();
        pc.Key(@"HKLM\SOFTWARE\WOW6432Node\EpicGames\Epic Games Updater", ("EpicGamesLauncherExecutable", @"C:\Program Files\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe"));
        pc.Key(AppCompat, (@"C:\Program Files\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe", "1"));

        var result = Orphans(pc);
        Assert.Contains(result.Findings, x => x.Path.Equals(@"HKLM\SOFTWARE\WOW6432Node\EpicGames", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Findings, x => x.Path.Equals(@"HKLM\SOFTWARE\WOW6432Node\EpicGames\Epic Games Updater", StringComparison.OrdinalIgnoreCase));
    }
}
