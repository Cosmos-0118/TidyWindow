using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using TidyWindow.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace TidyWindow.Next.Tests;

/// <summary>A whole made-up PC for the leftover scan: folders, files, registry keys, shortcuts and everything that is in use, all in memory, so every rule can be tried without touching the real one.</summary>
internal sealed class FakeLeftoverPc : ILeftoverSystem
{
    public const string Profile = @"C:\Users\tester";
    public static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset Old = Now.AddDays(-40);
    public static readonly ShortcutRoot UserMenu = new(Profile + @"\AppData\Roaming\Microsoft\Windows\Start Menu\Programs", ShortcutArea.StartMenu, false);
    public static readonly ShortcutRoot CommonMenu = new(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs", ShortcutArea.StartMenu, true);

    private readonly HashSet<string> dirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> written = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> links = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<RegistryText>> values = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Drives = new(StringComparer.OrdinalIgnoreCase) { "C:" };
    public List<UninstallEntry> Entries = [];
    public List<MsiProduct> Products = [];
    public List<AppxPackageInfo> Packages = [];
    public List<string> Processes = [], Services = [], PathFolders = [];
    public List<ShortcutFile> ShortcutList = [];
    public List<ManagedApp> Managed = [];
    public List<string> SteamCommon = [];
    public List<ShortcutRoot> ExtraRoots = [];
    public Dictionary<string, int> ValueReads = new(StringComparer.OrdinalIgnoreCase);
    public bool Busy;
    public int Scans;

    private static readonly Dictionary<string, string> Vars = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SystemRoot"] = @"C:\Windows", ["WINDIR"] = @"C:\Windows", ["ProgramData"] = @"C:\ProgramData", ["LOCALAPPDATA"] = Profile + @"\AppData\Local", ["APPDATA"] = Profile + @"\AppData\Roaming",
        ["USERPROFILE"] = Profile, ["SystemDrive"] = "C:", ["ProgramFiles"] = @"C:\Program Files", ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["ProgramW6432"] = @"C:\Program Files"
    };

    public string? Env(string name) => Vars.GetValueOrDefault(name);

    public LeftoverRoots Roots() => new([@"C:\Program Files", @"C:\Program Files (x86)"], Profile + @"\AppData\Local\Programs", Profile + @"\AppData\Roaming", Profile + @"\AppData\Local", Profile + @"\AppData\LocalLow",
        @"C:\ProgramData", Profile, @"C:\Windows", [@"C:\Program Files\TidyWindow", Profile + @"\AppData\Local\TidyWindow.Next", @"C:\ProgramData\TidyWindow.Next"]);

    private static string? Parent(string path) => Path.GetDirectoryName(path.TrimEnd('\\'));

    public FakeLeftoverPc Dir(string path, DateTimeOffset? at = null)
    {
        for (var p = path.TrimEnd('\\'); p is { Length: > 3 }; p = Parent(p)) dirs.Add(p);
        written[path.TrimEnd('\\')] = at ?? Old;
        return this;
    }

    public FakeLeftoverPc File(string path, long size = 100)
    {
        files[path] = size;
        Dir(Parent(path)!, written.GetValueOrDefault(Parent(path)!, Old));
        return this;
    }

    public FakeLeftoverPc Link(string path) { links.Add(path); Dir(path); return this; }

    public FakeLeftoverPc Key(string path, params (string Name, string Data)[] data)
    {
        for (var p = path; p.Contains('\\'); p = p[..p.LastIndexOf('\\')]) keys.Add(p);
        if (!values.TryGetValue(path, out var list)) values[path] = list = [];
        foreach (var (name, text) in data) { list.RemoveAll(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); list.Add(new(name, text)); }
        return this;
    }

    public FakeLeftoverPc Shortcut(ShortcutRoot root, string name, string target)
    {
        var path = root.Path + "\\" + name;
        File(path, 1);
        ShortcutList.Add(new(path, target));
        return this;
    }

    public IReadOnlyList<string> Folders(string path) => [.. dirs.Where(x => string.Equals(Parent(x), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && !links.Contains(x))];

    public FolderFacts? Folder(string path)
    {
        path = path.TrimEnd('\\');
        if (!dirs.Contains(path)) return null;
        var under = files.Where(x => x.Key.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
        var childDirs = dirs.Where(x => string.Equals(Parent(x), path, StringComparison.OrdinalIgnoreCase)).ToList();
        var childFiles = under.Where(x => string.Equals(Parent(x.Key), path, StringComparison.OrdinalIgnoreCase)).Select(x => x.Key).ToList();
        var executables = under.Any(x => x.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || x.Key.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
        return new(path, under.Sum(x => x.Value), under.Count, executables, true, written.GetValueOrDefault(path, Old), links.Contains(path), links.Any(x => x.Length < path.Length && path.StartsWith(x + "\\", StringComparison.OrdinalIgnoreCase)), childDirs, childFiles);
    }

    public IReadOnlyList<string> RegistrySubKeys(string key) =>
        [.. keys.Where(x => x.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase) && x.IndexOf('\\', key.Length + 1) < 0).Select(x => x[(key.Length + 1)..])];

    public IReadOnlyList<RegistryText> RegistryValues(string key)
    {
        ValueReads[key] = ValueReads.GetValueOrDefault(key) + 1;
        return values.TryGetValue(key, out var list) ? list : [];
    }

    public bool RegistryKeyExists(string key) => keys.Contains(key);
    public ActiveFootprint Footprint() => new(Entries, Products, Packages, Processes, Services, ShortcutList, PathFolders, Managed, SteamCommon);
    public bool FileExists(string path) => files.ContainsKey(path);
    public bool FolderExists(string path) => dirs.Contains(path.TrimEnd('\\'));
    public bool DriveAvailable(string path) => Path.GetPathRoot(path) is { Length: >= 2 } root && Drives.Contains(root[..2]);
    public IReadOnlyList<ShortcutRoot> ShortcutRoots() => [UserMenu, CommonMenu, .. ExtraRoots];
    public IReadOnlyList<ShortcutFile> ShortcutsIn(ShortcutRoot root) =>
        [.. ShortcutList.Where(x => ShortcutPlaces.Under(x.Path, root.Path) && !ShortcutPlaces.InNestedRoot(x.Path, root, ShortcutRoots()))];
    public string Expand(string text) => Regex.Replace(text, "%([^%]+)%", m => Vars.GetValueOrDefault(m.Groups[1].Value, m.Value));
    public bool InstallerBusy() => Busy;
    public void BeginScan() => Scans++;

    public InstalledFootprintIndex Index(Func<UninstallEntry, bool>? ignore = null) => new(Footprint(), this, ignore);
}

[SupportedOSPlatform("windows")]
public sealed class LeftoverSweepTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = FakeLeftoverPc.Now;
    private const string Code = "{11111111-2222-3333-4444-555555555555}";
    private const string UninstallKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Code;
    private const string RunKey = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Roaming = FakeLeftoverPc.Profile + @"\AppData\Roaming";
    private const string Local = FakeLeftoverPc.Profile + @"\AppData\Local";
    private const string LocalLow = FakeLeftoverPc.Profile + @"\AppData\LocalLow";

    private static LeftoverScanner Scanner(FakeLeftoverPc pc) => new(pc, () => Now);

    private static UninstalledAppFingerprint Foo(DateTimeOffset? at = null) => new("fp-foo", "Foo Tool Pro", "Acme Inc.", @"C:\Program Files\Acme\FooTool", Code, UninstallKey, "",
        @"C:\Program Files\Acme\FooTool\unins000.exe", "Acme.FooToolPro", ["footool"], at ?? Now.AddMinutes(-2));

    private static UninstallEntry FooEntry() => new(UninstallKey, "Foo Tool Pro", "2.1", "Acme Inc.", "\"C:\\Program Files\\Acme\\FooTool\\unins000.exe\"", "", @"C:\Program Files\Acme\FooTool", "", false, false, false, false);

    /// <summary>The PC after Foo Tool Pro was uninstalled: its folder is empty of programs, and its data, shortcut, keys and startup entry are all still there.</summary>
    private static FakeLeftoverPc AfterFoo()
    {
        var pc = new FakeLeftoverPc();
        pc.Entries.Add(FooEntry());
        pc.Key(UninstallKey, ("DisplayName", "Foo Tool Pro"));
        pc.File(@"C:\Program Files\Acme\FooTool\readme.txt", 2_000);
        pc.File(@"C:\Program Files\Acme\Other\other.exe", 10);
        pc.File(Roaming + @"\Foo Tool Pro\settings.json", 4_000);
        pc.File(Local + @"\FooTool\cache.dat", 9_000);
        pc.File(LocalLow + @"\Acme\Foo Tool Pro\x.dat", 500);
        pc.File(Roaming + @"\Acme\Foo Tool Pro\a.dat", 700);
        pc.File(Roaming + @"\Acme\Other\b.dat", 800);
        pc.File(@"C:\ProgramData\FooTool\data.db", 12_000);
        pc.Shortcut(FakeLeftoverPc.UserMenu, "Foo Tool Pro.lnk", @"C:\Program Files\Acme\FooTool\foo.exe");
        pc.Key(@"HKCU\SOFTWARE\Acme\Foo Tool Pro", ("Theme", "dark"));
        pc.Key(@"HKCU\SOFTWARE\Acme\Other", ("Keep", "1"));
        pc.Key(@"HKLM\SOFTWARE\WOW6432Node\FooTool", ("InstallDir", @"C:\Program Files\Acme\FooTool"));
        pc.Key(RunKey, ("FooTool", "\"C:\\Program Files\\Acme\\FooTool\\foo.exe\" /min"), ("Keep", @"C:\Program Files\Acme\Other\other.exe"));
        return pc;
    }

    private static LeftoverFinding Find(LeftoverScanResult result, string path, string? value = null) =>
        result.Findings.SingleOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase) && string.Equals(x.ValueName, value, StringComparison.OrdinalIgnoreCase))
        ?? throw new Xunit.Sdk.XunitException($"Not found: {path} {value}. Found:\n" + string.Join("\n", result.Findings.Select(x => $"  {x.Confidence} {x.Score} {x.Kind} {x.Path} {x.ValueName}")));

    // ---- Names ----

    [Theory]
    [InlineData("Python 3.13.9 (64-bit)", "python")]
    [InlineData("Acme Setup v2.1 x64", "acme")]
    [InlineData("Visual Studio Code", "visualstudiocode")]
    [InlineData("visual-studio-code", "visualstudiocode")]
    [InlineData("VisualStudioCode", "visualstudiocode")]
    [InlineData("Notepad++ (x86) 8.6.2", "notepad++")]
    [InlineData("Foo Client for Windows 2024", "foo")]
    [InlineData("Some App Installer", "some")]
    public void VersionsArchitecturesAndEditionWordsAreStrippedFromNames(string name, string compact) => Assert.Equal(compact, LeftoverMatcher.Compact(name));

    [Theory]
    [InlineData("Acme Software, Inc.", "acme")]
    [InlineData("Globex Corporation", "globex")]
    [InlineData("Initech GmbH", "initech")]
    [InlineData("Umbrella Technologies LLC", "umbrella")]
    [InlineData("Hooli", "hooli")]
    public void PublisherLegalWordsAreDropped(string publisher, string compact) => Assert.Equal(compact, LeftoverMatcher.PublisherCompact(publisher));

    [Fact]
    public void ShortAndGenericNamesNeverBecomeSearchNames()
    {
        var app = new UninstalledAppFingerprint("x", "Cache", "Acme", @"C:\Program Files\Data", "", "", "", "", "Acme.Tools", ["bin", "app", "toolbox", "cfg"], Now);
        var tokens = LeftoverMatcher.TokensOf(app);
        Assert.DoesNotContain(tokens.Names, x => x.Compact is "cache" or "data" or "tools" or "bin" or "app" or "cfg" or "acme");
        // A name of five or more letters that is not on the list is kept, as an executable's.
        Assert.Contains(tokens.Names, x => x.Compact == "toolbox" && x.Source == TokenSource.Executable);
    }

    [Fact]
    public void FourLettersCountOnlyWhenTheyAreTheFolderTheAppWasInstalledIn()
    {
        var plain = LeftoverMatcher.TokensOf(new("x", "Zork", "", "", "", "", "", "", "", [], Now));
        Assert.Empty(plain.Names);
        var folder = LeftoverMatcher.TokensOf(new("x", "Zork Game", "", @"C:\Program Files\Zork", "", "", "", "", "", [], Now));
        Assert.Contains(folder.Names, x => x.Compact == "zork" && x.Source == TokenSource.InstallFolder);
    }

    [Fact]
    public void ThePublisherPrefixIsTakenOffTheProductName()
    {
        var tokens = LeftoverMatcher.TokensOf(new("x", "Mozilla Firefox", "Mozilla", "", "", "", "", "", "", [], Now));
        Assert.Contains(tokens.Names, x => x.Compact == "firefox" && x.Source == TokenSource.NameWithoutPublisher);
    }

    [Theory]
    [InlineData("kitten", "kitten", 0)]
    [InlineData("kitten", "kitter", 1)]
    [InlineData("kitten", "kittens", 1)]
    [InlineData("kitten", "mitten", 1)]
    [InlineData("kitten", "sitting", 2)]
    [InlineData("abcdefgh", "zzzzzzzz", 2)]
    public void TheEditDistanceStopsCountingOncePastTheLimit(string a, string b, int expected) => Assert.Equal(expected, Math.Min(LeftoverMatcher.Distance(a, b, 1), 2));

    [Fact]
    public void ANameEarnsTheSignalThatMatchesHowCloseItIs()
    {
        var tokens = LeftoverMatcher.TokensOf(Foo());
        Assert.Equal(5, LeftoverMatcher.BestMatch("Foo Tool Pro", tokens)!.Value.Signal.Score);
        Assert.Equal(6, LeftoverMatcher.BestMatch("FooTool", tokens)!.Value.Signal.Score);
        Assert.Equal(4, LeftoverMatcher.BestMatch("FooToolPrx", tokens)!.Value.Signal.Score);
        Assert.Equal(2, LeftoverMatcher.BestMatch("Foo Tool Pro Backup Files", tokens)!.Value.Signal.Score);
        Assert.Null(LeftoverMatcher.BestMatch("Bar Tool", tokens));
        Assert.Null(LeftoverMatcher.BestMatch("Foo", tokens));
    }

    // ---- What may never be flagged ----

    [Fact]
    public void AFolderAProgramRunsFromIsNeverOfferedAndNeitherIsAnythingAroundIt()
    {
        var pc = new FakeLeftoverPc().File(Local + @"\Runner\bin\run.exe");
        pc.Processes.Add(Local + @"\Runner\bin\run.exe");
        var index = pc.Index();
        Assert.NotNull(index.FolderVeto(Local + @"\Runner\bin", pc.Folder(Local + @"\Runner\bin")));
        Assert.NotNull(index.FolderVeto(Local + @"\Runner", pc.Folder(Local + @"\Runner")));
        Assert.NotNull(index.FolderVeto(Local + @"\Runner\bin\deeper"));
        Assert.Null(index.FolderVeto(Local + @"\Runner2"));
    }

    [Fact]
    public void AProgramRunningFromTheTopOfADriveDoesNotMakeEveryFolderOnItInUse()
    {
        var pc = new FakeLeftoverPc().File(@"C:\tool.exe").Dir(@"C:\Stale");
        pc.Processes.Add(@"C:\tool.exe");
        pc.Services.Add(@"C:\svc.exe");
        pc.PathFolders.Add(@"C:\");
        Assert.Null(pc.Index().FolderVeto(@"C:\Stale"));
    }

    [Fact]
    public void AFolderAWindowsServiceRunsFromIsNeverOffered()
    {
        var pc = new FakeLeftoverPc().File(@"C:\Program Files\Svc\svc.exe");
        pc.Services.Add(@"C:\Program Files\Svc\svc.exe");
        Assert.Contains("service", pc.Index().FolderVeto(@"C:\Program Files\Svc")!);
    }

    [Fact]
    public void AStoreAppsFolderIsNeverOffered()
    {
        var pc = new FakeLeftoverPc().Dir(@"C:\Program Files\StoreThing");
        pc.Packages.Add(new("Contoso.Thing", "Thing", "CN=Contoso", "Contoso.Thing_abc", "Contoso.Thing_1.0_x64__abc", "1.0", true, false, @"C:\Program Files\StoreThing"));
        Assert.NotNull(pc.Index().FolderVeto(@"C:\Program Files\StoreThing"));
        Assert.Contains(pc.Index().Apps, x => x.NameCompact == "thing");
    }

    [Fact]
    public void AFolderAWorkingShortcutPointsIntoIsNeverOffered()
    {
        var pc = new FakeLeftoverPc().File(@"C:\Program Files\Tool\tool.exe");
        pc.Shortcut(FakeLeftoverPc.UserMenu, "Tool.lnk", @"C:\Program Files\Tool\tool.exe");
        Assert.NotNull(pc.Index().FolderVeto(@"C:\Program Files\Tool"));
    }

    [Fact]
    public void AFolderOnPathIsNeverOffered()
    {
        var pc = new FakeLeftoverPc().File(@"C:\Tools\bin\x.exe");
        pc.PathFolders.Add(@"C:\Tools\bin");
        Assert.NotNull(pc.Index().FolderVeto(@"C:\Tools\bin"));
    }

    [Fact]
    public void AnInstalledProgramsFolderIsNeverOfferedEvenWhenItIsHidden()
    {
        var pc = new FakeLeftoverPc().Dir(@"C:\Program Files\Hidden Thing");
        pc.Entries.Add(new(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Hidden", "Hidden Thing", "1", "X", "", "", @"C:\Program Files\Hidden Thing", "", false, SystemComponent: true, false, false));
        Assert.NotNull(pc.Index().FolderVeto(@"C:\Program Files\Hidden Thing"));
        Assert.NotNull(pc.Index().FolderVeto(@"C:\Program Files\Hidden Thing\data"));
    }

    [Fact]
    public void ALinkAndAnythingBehindALinkAreNeverOffered()
    {
        var pc = new FakeLeftoverPc().File(Local + @"\Real\a.dat").Link(Local + @"\Jump");
        pc.File(Local + @"\Jump\inner\b.dat");
        var index = pc.Index();
        Assert.Contains("link", index.FolderVeto(Local + @"\Jump", pc.Folder(Local + @"\Jump"))!);
        Assert.Contains("link", index.FolderVeto(Local + @"\Jump\inner", pc.Folder(Local + @"\Jump\inner"))!);
        Assert.Null(index.FolderVeto(Local + @"\Real", pc.Folder(Local + @"\Real")));
    }

    [Fact]
    public void NothingOnADriveThatIsNotThereIsOffered()
    {
        var pc = new FakeLeftoverPc();
        Assert.Contains("drive", pc.Index().FolderVeto(@"D:\Games\Old")!);
        pc.Drives.Add("D:");
        Assert.Null(pc.Index().FolderVeto(@"D:\Games\Old"));
    }

    [Theory]
    [InlineData(@"C:\Program Files\TidyWindow")]
    [InlineData(@"C:\Program Files\TidyWindow\Plugins")]
    [InlineData(FakeLeftoverPc.Profile + @"\AppData\Local\TidyWindow.Next")]
    [InlineData(FakeLeftoverPc.Profile + @"\AppData\Local\TidyWindow.Next\RepairBackups")]
    [InlineData(@"C:\ProgramData\TidyWindow.Next")]
    [InlineData(Roaming + @"\TidyWindow Notes")]
    public void TidyWindowsOwnFoldersAreNeverOffered(string path) => Assert.Contains("TidyWindow", new FakeLeftoverPc().Index().FolderVeto(path)!);

    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Users")]
    [InlineData(FakeLeftoverPc.Profile)]
    [InlineData(FakeLeftoverPc.Profile + @"\Desktop")]
    [InlineData(FakeLeftoverPc.Profile + @"\Documents")]
    [InlineData(FakeLeftoverPc.Profile + @"\Downloads")]
    [InlineData(FakeLeftoverPc.Profile + @"\OneDrive")]
    [InlineData(FakeLeftoverPc.Profile + @"\AppData")]
    [InlineData(Roaming)]
    [InlineData(Local)]
    [InlineData(LocalLow)]
    [InlineData(Local + @"\Temp")]
    [InlineData(Local + @"\Packages")]
    [InlineData(Local + @"\Packages\Contoso.App_abc")]
    [InlineData(Roaming + @"\Microsoft")]
    [InlineData(Roaming + @"\Microsoft\Windows")]
    [InlineData(Local + @"\Microsoft\Edge")]
    [InlineData(Local + @"\NuGet")]
    [InlineData(Local + @"\pip")]
    [InlineData(Roaming + @"\npm")]
    [InlineData(@"C:\ProgramData\Package Cache")]
    [InlineData(@"C:\Program Files\Common Files\Vendor")]
    [InlineData(@"C:\Program Files\dotnet")]
    [InlineData(@"C:\Program Files\WindowsApps")]
    public void WindowsAndSharedFoldersAreNeverOffered(string path) => Assert.NotNull(new FakeLeftoverPc().Index().FolderVeto(path));

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Policies\Foo")]
    [InlineData(@"HKLM\SOFTWARE\NVIDIA Corporation\Global")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Intel\Thing")]
    [InlineData(@"HKCU\SOFTWARE\TidyWindow.Next")]
    [InlineData(@"HKCU\SOFTWARE\Acme\TidyWindow")]
    [InlineData(@"HKLM\SOFTWARE")]
    [InlineData(@"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\Microsoft\Foo")]
    public void WindowsAndDriverKeysAreNeverOffered(string key) => Assert.NotNull(InstalledFootprintIndex.KeyVeto(key));

    [Theory]
    [InlineData(@"HKCU\SOFTWARE\Acme\Foo")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Acme")]
    [InlineData(@"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\Acme\Foo")]
    public void AProgramsOwnKeyIsNotVetoedByItsName(string key) => Assert.Null(InstalledFootprintIndex.KeyVeto(key));

    // ---- Looking for one removed app ----

    [Fact]
    public void AllThatARemovedAppLeftBehindIsFoundAndSureMatchesAreHigh()
    {
        var pc = AfterFoo();
        var result = Scanner(pc).ScanForApp(Foo());
        foreach (var x in result.Findings) output.WriteLine($"{x.Confidence,-7} {x.Score,3} {x.Kind,-13} {x.Path} {x.ValueName} :: {x.Why}");

        var folder = Find(result, @"C:\Program Files\Acme\FooTool");
        Assert.Equal(LeftoverConfidence.High, folder.Confidence);
        Assert.Contains(folder.Signals, x => x.Reason.Contains("installed in"));
        Assert.Equal(2_000, folder.SizeBytes);
        Assert.Equal(LeftoverArea.ProgramFiles, folder.Area);

        Assert.Equal(LeftoverConfidence.High, Find(result, Roaming + @"\Foo Tool Pro").Confidence);
        Assert.Equal(LeftoverArea.AppDataRoaming, Find(result, Roaming + @"\Foo Tool Pro").Area);
        Assert.Equal(LeftoverArea.AppDataLocal, Find(result, Local + @"\FooTool").Area);
        Assert.Equal(LeftoverArea.ProgramData, Find(result, @"C:\ProgramData\FooTool").Area);
        Assert.True(Find(result, @"C:\ProgramData\FooTool").NeedsAdmin);
        Assert.False(Find(result, Roaming + @"\Foo Tool Pro").NeedsAdmin);

        var link = Find(result, FakeLeftoverPc.UserMenu.Path + @"\Foo Tool Pro.lnk");
        Assert.Equal(LeftoverKind.Shortcut, link.Kind);
        Assert.Equal(LeftoverConfidence.High, link.Confidence);

        Assert.Equal(LeftoverConfidence.High, Find(result, @"HKCU\SOFTWARE\Acme\Foo Tool Pro").Confidence);
        var wow = Find(result, @"HKLM\SOFTWARE\WOW6432Node\FooTool");
        Assert.True(wow.NeedsAdmin);
        Assert.Contains(wow.Signals, x => x.Reason.Contains("points into the folder"));

        var run = Find(result, RunKey, "FooTool");
        Assert.Equal(LeftoverKind.RegistryValue, run.Kind);
        Assert.Equal(LeftoverArea.RegistryStartup, run.Area);
        Assert.Equal(LeftoverConfidence.High, run.Confidence);

        var uninstall = Find(result, UninstallKey);
        Assert.Equal(LeftoverArea.RegistryUninstall, uninstall.Area);
        Assert.Contains(uninstall.Signals, x => x.Score == 10);

        // What belongs to someone else is not in the list.
        Assert.DoesNotContain(result.Findings, x => x.Path.Contains("Other", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Findings, x => x.ValueName == "Keep");
        Assert.All(result.Findings, x => Assert.True(x.IsTargeted));
    }

    [Fact]
    public void EveryThingOfferedIsOneTheRepairRulesWouldChange()
    {
        var pc = AfterFoo();
        var result = Scanner(pc).ScanForApp(Foo());
        Assert.NotEmpty(result.Findings);
        foreach (var x in result.Findings)
        {
            switch (x.Kind)
            {
                case LeftoverKind.Folder: Assert.NotEqual(FolderKind.None, RepairFolders.Classify(x.Path, pc.Env)); break;
                case LeftoverKind.RegistryKey: Assert.True((x.Path.StartsWith("HKLM") ? RegistryRepair.Machine : RegistryRepair.User).IsAllowed(x.Path), x.Path); break;
                case LeftoverKind.RegistryValue: Assert.True((x.Path.StartsWith("HKLM") ? RegistryRepair.Machine : RegistryRepair.User).IsValueRemovable(x.Path, x.ValueName!), x.Path); break;
                default: Assert.Contains(pc.ShortcutRoots(), r => ShortcutPlaces.Under(x.Path, r.Path)); break;
            }
        }
    }

    [Fact]
    public void AVendorFolderWithOtherProgramsInItKeepsOnlyTheAppsOwnFolder()
    {
        var result = Scanner(AfterFoo()).ScanForApp(Foo());
        Assert.Equal(LeftoverConfidence.High, Find(result, Roaming + @"\Acme\Foo Tool Pro").Confidence);
        Assert.DoesNotContain(result.Findings, x => x.Path.Equals(Roaming + @"\Acme", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Findings, x => x.Path.Equals(@"HKCU\SOFTWARE\Acme", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Findings, x => x.Path.Equals(@"C:\Program Files\Acme", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AVendorFolderWithNothingElseInItGoesWithTheAppsFolder()
    {
        var result = Scanner(AfterFoo()).ScanForApp(Foo());
        var vendor = Find(result, LocalLow + @"\Acme");
        Assert.Equal(LeftoverConfidence.High, vendor.Confidence);
        Assert.DoesNotContain(result.Findings, x => x.Path.Equals(LocalLow + @"\Acme\Foo Tool Pro", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(500, vendor.SizeBytes);
    }

    [Fact]
    public void AVendorFolderIsKeptOutWhenAnotherInstalledProgramIsBySamePublisher()
    {
        var pc = AfterFoo();
        pc.Entries.Add(new(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Other", "Other Thing", "1", "Acme Inc.", "", "", @"C:\Program Files\Acme\Other", "", false, false, false, false));
        var result = Scanner(pc).ScanForApp(Foo());
        Assert.DoesNotContain(result.Findings, x => x.Path.Equals(LocalLow + @"\Acme", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Findings, x => x.Path.Equals(LocalLow + @"\Acme\Foo Tool Pro", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AnAppThatStillRunsItsUninstallerIsNotConsideredRemovedAndNothingIsOffered()
    {
        var pc = AfterFoo();
        pc.File(@"C:\Program Files\Acme\FooTool\unins000.exe");
        Assert.Empty(Scanner(pc).ScanForApp(Foo()).Findings);
    }

    [Fact]
    public void AnAppThatWasInstalledAgainIsNotConsideredRemoved()
    {
        var pc = AfterFoo();
        pc.Entries.Add(new(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Again", "Foo Tool Pro", "3.0", "Acme Inc.", "", "", @"D:\Foo", "", false, false, false, false));
        Assert.Empty(Scanner(pc).ScanForApp(Foo()).Findings);
    }

    [Fact]
    public void ADifferentInstalledAppWithASimilarNameMakesAMatchMuchLessSure()
    {
        var pc = AfterFoo();
        pc.Entries.Add(new(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Plus", "Foo Tool Pro Plus", "1", "Someone Else", "", "", @"C:\Program Files\FooPlus", "", false, false, false, false));
        var result = Scanner(pc).ScanForApp(Foo());
        var folder = Find(result, Roaming + @"\Foo Tool Pro");
        Assert.Equal(LeftoverConfidence.Low, folder.Confidence);
        Assert.Contains(folder.Signals, x => x.Score == -5);
        Assert.DoesNotContain(result.Shown, x => x.Path == folder.Path);
    }

    [Fact]
    public void ARunningProgramsFolderIsLeftEvenWhenItsNameMatches()
    {
        var pc = AfterFoo();
        pc.File(Roaming + @"\Foo Tool Pro\helper.exe");
        pc.Processes.Add(Roaming + @"\Foo Tool Pro\helper.exe");
        var result = Scanner(pc).ScanForApp(Foo());
        Assert.DoesNotContain(result.Findings, x => x.Path.Equals(Roaming + @"\Foo Tool Pro", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AFolderThatStillHoldsProgramsIsLessSureThanOneThatDoesNot()
    {
        var pc = AfterFoo();
        pc.File(Local + @"\FooTool\updater.exe");
        var result = Scanner(pc).ScanForApp(Foo());
        var folder = Find(result, Local + @"\FooTool");
        Assert.Contains(folder.Signals, x => x.Score == -4);
    }

    [Fact]
    public void ANameTypedByAPersonFindsTheLeftoversOfAnAppThatIsNotInstalled()
    {
        var pc = AfterFoo();
        pc.Entries.Clear();
        var result = Scanner(pc).ScanForQuery("Foo Tool Pro");
        Assert.Equal(LeftoverConfidence.Review, Find(result, Roaming + @"\Foo Tool Pro").Confidence);
        Assert.Equal("Foo Tool Pro", result.TargetAppName);
    }

    [Fact]
    public void ANameTypedByAPersonForAnInstalledAppFindsNothing()
    {
        var pc = AfterFoo();
        pc.Entries.Clear();
        pc.Entries.Add(FooEntry());
        pc.File(@"C:\Program Files\Acme\FooTool\unins000.exe");
        Assert.Empty(Scanner(pc).ScanForQuery("Foo Tool Pro").Findings);
        Assert.True(Scanner(pc).IsInstalled("foo tool pro"));
        Assert.Empty(Scanner(pc).ScanForQuery("ab").Findings);
    }

    [Fact]
    public void AnAppWithNoNameToGoByFindsNothing()
    {
        var result = Scanner(AfterFoo()).ScanForApp(new("x", "App", "", "", "", "", "", "", "", [], Now));
        Assert.Empty(result.Findings);
    }

    // ---- Looking for orphans ----

    [Fact]
    public void ARegistryKeyThatPointsAtAFolderThatIsGoneIsFoundAndSoIsWhatItLeftInAppData()
    {
        var pc = new FakeLeftoverPc();
        pc.Key(@"HKLM\SOFTWARE\Ghosty", ("InstallDir", @"C:\Program Files\Ghosty"));
        pc.File(Roaming + @"\Ghosty\prefs.json", 300);
        pc.File(Local + @"\Ghosty\cache.dat", 900);
        var result = Scanner(pc).ScanOrphans();
        output.WriteLine(string.Join("\n", result.Findings.Select(x => $"{x.Confidence} {x.Score} {x.Path} :: {x.Why}")));

        var key = Find(result, @"HKLM\SOFTWARE\Ghosty");
        Assert.Equal(LeftoverConfidence.High, key.Confidence);
        Assert.Contains(key.Signals, x => x.Reason.Contains("no longer exists"));
        Assert.True(key.NeedsAdmin);
        Assert.False(key.IsTargeted);

        // The folders it names are linked to it, and are never more than something to look at first.
        var roaming = Find(result, Roaming + @"\Ghosty");
        Assert.Equal(LeftoverConfidence.Review, roaming.Confidence);
        Assert.Contains(roaming.Signals, x => x.Reason.Contains("registry still points"));
        Assert.Equal(LeftoverConfidence.Review, Find(result, Local + @"\Ghosty").Confidence);
    }

    [Fact]
    public void ARegistryKeyWhoseFolderIsStillThereOrWhoseDriveIsAwayIsNotFound()
    {
        var pc = new FakeLeftoverPc().File(@"C:\Program Files\Alive\alive.exe");
        pc.Key(@"HKLM\SOFTWARE\Alive", ("InstallDir", @"C:\Program Files\Alive"));
        pc.Key(@"HKLM\SOFTWARE\Faraway", ("InstallDir", @"D:\Games\Faraway"));
        Assert.Empty(Scanner(pc).ScanOrphans().Findings);
    }

    [Fact]
    public void ARegistryKeyOfAnInstalledAppIsNotFoundEvenWhenItsPathIsMissing()
    {
        var pc = new FakeLeftoverPc();
        pc.Key(@"HKLM\SOFTWARE\Livelier", ("InstallDir", @"C:\Gone\Livelier"));
        pc.Entries.Add(new(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Livelier", "Livelier", "1", "X", "", "", @"C:\Gone\Livelier", "", false, false, false, false));
        Assert.Empty(Scanner(pc).ScanOrphans().Findings);
    }

    [Fact]
    public void ADeadStartupEntryIsFoundAndALiveOneIsNot()
    {
        var pc = new FakeLeftoverPc().File(@"C:\Tools\live.exe");
        pc.Key(RunKey, ("Dead", "\"C:\\Gone\\dead.exe\" --boot"), ("Live", @"C:\Tools\live.exe"), ("Away", @"D:\Games\away.exe"), ("Command", "cmd /c echo hi"));
        var result = Scanner(pc).ScanOrphans();
        Assert.Equal(LeftoverConfidence.High, Find(result, RunKey, "Dead").Confidence);
        Assert.Single(result.Findings);
    }

    [Fact]
    public void AnEmptyProgramFilesFolderIsFoundAndAPortableAppWithAnExecutableNever()
    {
        var pc = new FakeLeftoverPc();
        pc.Dir(@"C:\Program Files\Hollow");
        pc.File(@"C:\Program Files\Portable\portable.exe");
        pc.File(@"C:\Program Files\Libs\thing.dll");
        pc.File(@"C:\Program Files\Notes\readme.txt");
        pc.Dir(@"C:\Program Files\Acme\Empty");
        var result = Scanner(pc).ScanOrphans();
        Assert.Equal(LeftoverConfidence.High, Find(result, @"C:\Program Files\Hollow").Confidence);
        Assert.DoesNotContain(result.Findings, x => x.Path.Contains("Portable") || x.Path.Contains("Libs"));
        // A folder of plain files with nothing to run is only something to look at.
        Assert.Equal(LeftoverConfidence.Review, Find(result, @"C:\Program Files\Notes").Confidence);
        // The vendor folder that holds only an empty folder goes as one.
        Assert.Equal(LeftoverConfidence.High, Find(result, @"C:\Program Files\Acme").Confidence);
        Assert.DoesNotContain(result.Findings, x => x.Path == @"C:\Program Files\Acme\Empty");
    }

    [Fact]
    public void AnEmptyFolderInUseOrInFluxIsNotFound()
    {
        var pc = new FakeLeftoverPc().Dir(@"C:\Program Files\Hollow").Dir(@"C:\Program Files\Fresh", Now.AddHours(-1));
        pc.PathFolders.Add(@"C:\Program Files\Hollow");
        Assert.DoesNotContain(Scanner(pc).ScanOrphans().Findings, x => x.Path.EndsWith("Hollow"));
        // A folder made in the last day is likely still being set up: it scores less and is only something to look at.
        Assert.Equal(LeftoverConfidence.Review, Find(Scanner(pc).ScanOrphans(), @"C:\Program Files\Fresh").Confidence);
        pc.Busy = true;
        Assert.Empty(Scanner(pc).ScanOrphans().Findings);
    }

    [Fact]
    public void ABrokenShortcutIntoAMissingProgramFilesFolderIsFound()
    {
        var pc = new FakeLeftoverPc();
        pc.Shortcut(FakeLeftoverPc.CommonMenu, "Gone.lnk", @"C:\Program Files\Gone\gone.exe");
        pc.Shortcut(FakeLeftoverPc.CommonMenu, "Elsewhere.lnk", @"C:\Games\Gone\gone.exe");
        pc.File(@"C:\Program Files\Alive\alive.exe");
        pc.Shortcut(FakeLeftoverPc.CommonMenu, "Alive.lnk", @"C:\Program Files\Alive\alive.exe");
        var result = Scanner(pc).ScanOrphans();
        var gone = Find(result, FakeLeftoverPc.CommonMenu.Path + @"\Gone.lnk");
        Assert.True(gone.NeedsAdmin);
        Assert.Equal(LeftoverConfidence.High, gone.Confidence);
        Assert.Single(result.Findings);
    }

    [Fact]
    public void RecentlyRemovedAppsAreSweptAgainByTheOrphanScanOnlyWhileTheyAreStillGone()
    {
        var pc = AfterFoo();
        var result = Scanner(pc).ScanOrphans([Foo()]);
        Assert.Contains(result.Findings, x => x.Path == Roaming + @"\Foo Tool Pro" && x.IsTargeted);
        pc.Entries.Add(new(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Again", "Foo Tool Pro", "3.0", "Acme Inc.", "", "", @"D:\Foo", "", false, false, false, false));
        Assert.DoesNotContain(Scanner(pc).ScanOrphans([Foo()]).Findings, x => x.Path == Roaming + @"\Foo Tool Pro");
    }

    // ---- Real PC, read only ----

    [LiveFact]
    public void WhatTheSweepSeesOnThisPcAndWhatItRulesOutIsReported()
    {
        var system = new WindowsLeftoverSystem(new WindowsInstallSystem());
        var clock = System.Diagnostics.Stopwatch.StartNew();
        system.BeginScan();
        var footprint = system.Footprint();
        output.WriteLine($"Footprint: {clock.ElapsedMilliseconds} ms; {footprint.Entries.Count} list entries, {footprint.Products.Count} products, {footprint.Packages.Count} store apps, {footprint.ProcessFiles.Count} running files, {footprint.ServiceFiles.Count} service files, {footprint.Shortcuts.Count} shortcuts, {footprint.PathFolders.Count} PATH folders");
        var index = new InstalledFootprintIndex(footprint, system);
        output.WriteLine($"Active places: {index.ActivePaths.Count}; installed apps known by name: {index.Apps.Count}");
        var roots = system.Roots();
        foreach (var root in roots.ProgramFiles.Append(roots.LocalPrograms))
        {
            var children = system.Folders(root);
            var vetoed = children.Count(x => index.FolderVeto(x, system.Folder(x)) is not null);
            output.WriteLine($"{root}: {children.Count} folders, {vetoed} ruled out");
            foreach (var child in children)
            {
                var why = index.FolderVeto(child, system.Folder(child));
                var facts = system.Folder(child);
                output.WriteLine($"    {Path.GetFileName(child),-34} {(why is null ? "-> candidate" : why)}  [{facts?.FileCount} files, exe: {facts?.HasExecutables}, complete: {facts?.Complete}]");
            }
        }
        var dead = 0;
        foreach (var hive in new[] { @"HKCU\SOFTWARE", @"HKLM\SOFTWARE", @"HKLM\SOFTWARE\WOW6432Node" })
            foreach (var name in system.RegistrySubKeys(hive))
                foreach (var value in system.RegistryValues(hive + "\\" + name))
                    if (new[] { "InstallDir", "InstallPath", "InstallLocation", "ApplicationPath", "Path", "ExePath", "TargetDir" }.Contains(value.Name, StringComparer.OrdinalIgnoreCase)
                        && LeftoverSafety.FileIn(value.Data, system.Expand) is { Length: > 4 } file && file[1] == ':' && !system.FileExists(file) && !system.FolderExists(file) && system.DriveAvailable(file))
                    {
                        dead++;
                        output.WriteLine($"  dead-looking value: {hive}\\{name} {value.Name} = {value.Data}  (installed by that name: {index.IsInstalled(LeftoverMatcher.Compact(name))}; blocked: {index.Blocks(Path.GetDirectoryName(file) ?? file)})");
                    }
        output.WriteLine($"Dead-looking depth-0 software values: {dead}");
        foreach (var key in new[] { @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" })
            foreach (var value in system.RegistryValues(key))
            {
                var file = LeftoverSafety.FileIn(value.Data, system.Expand);
                output.WriteLine($"  startup {key.Split('\\')[0]} {value.Name}: {(file is null ? "(no file)" : system.FileExists(file) ? "present" : "MISSING")} {file}");
            }

        // A program that is installed is never swept for, and an invented name finds nothing, both quickly.
        var scanner = new LeftoverScanner(system);
        var installed = footprint.Entries.First(x => !x.IsUpdate && x.Name.Length > 5 && !x.SystemComponent);
        clock.Restart();
        var again = scanner.ScanForApp(new("live", installed.Name, installed.Publisher, installed.InstallLocation, "", installed.Key, installed.DisplayIcon, installed.UninstallString, "", [], DateTimeOffset.Now));
        output.WriteLine($"Sweep for installed '{installed.Name}': {again.Findings.Count} findings in {clock.ElapsedMilliseconds} ms");
        Assert.Empty(again.Findings);
        clock.Restart();
        Assert.Empty(scanner.ScanForQuery("Zzqxv Nonexistent Utility").Findings);
        output.WriteLine($"Sweep for an invented name: {clock.ElapsedMilliseconds} ms");
    }

    [LiveFact]
    public void SweepsForNamedAppsOnThisPcOfferNothingThatIsInUseOrProtected()
    {
        var system = new WindowsLeftoverSystem(new WindowsInstallSystem());
        var scanner = new LeftoverScanner(system);
        foreach (var name in new[] { "Opera GX", "Daxon", "Epic Games Launcher", "Android Studio", "Microsoft Edge", "Google Chrome", "Python", "Windows", "Microsoft", "Steam", "Discord", "NVIDIA", "Visual Studio Code", "Windows Terminal" })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = scanner.ScanForQuery(name);
            output.WriteLine($"'{name}': installed={scanner.IsInstalled(name)}, {result.Findings.Count} findings in {clock.ElapsedMilliseconds} ms");
            foreach (var x in result.Findings) output.WriteLine($"    {x.Confidence,-6} {x.Score,3} {x.Kind,-13} {x.Path}{(x.ValueName is null ? "" : " -> " + x.ValueName)} :: {x.Why}");
            if (scanner.IsInstalled(name)) Assert.Empty(result.Findings);
            foreach (var x in result.Findings.Where(x => x.Kind == LeftoverKind.Folder))
            {
                Assert.NotEqual(FolderKind.None, RepairFolders.Classify(x.Path));
                Assert.DoesNotContain("TidyWindow", x.Path, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [LiveFact]
    public void ARealOrphanSweepOfThisPcFindsNothingProtectedAndFinishesQuickly()
    {
        var install = new WindowsInstallSystem();
        var system = new WindowsLeftoverSystem(install);
        var scanner = new LeftoverScanner(system);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = scanner.ScanOrphans();
        clock.Stop();
        output.WriteLine($"Orphan sweep: {clock.ElapsedMilliseconds} ms, {result.Findings.Count} findings ({result.Findings.Count(x => x.Confidence == LeftoverConfidence.High)} high, {result.Findings.Count(x => x.Confidence == LeftoverConfidence.Review)} review, {result.Findings.Count(x => x.Confidence == LeftoverConfidence.Low)} low)");
        foreach (var x in result.Findings)
            output.WriteLine($"  {x.Confidence,-6} {x.Score,3} {x.Kind,-13} {x.Path}{(x.ValueName is null ? "" : "  ->  " + x.ValueName)}  [{x.SizeBytes:N0} B]  {(x.NeedsAdmin ? "admin" : "")}\n         why: {x.Why}");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"The sweep took {clock.Elapsed}.");

        // The same checks the scanner makes, made again from outside: nothing offered may be protected, ours, or in use.
        var index = new InstalledFootprintIndex(system.Footprint(), system);
        var processes = ProcessSnapshot.Capture().Processes.Where(x => x.Path is not null).Select(x => x.Path!).ToList();
        foreach (var x in result.Findings)
        {
            if (x.Kind == LeftoverKind.Folder)
            {
                Assert.NotEqual(FolderKind.None, RepairFolders.Classify(x.Path));
                Assert.Null(index.FolderVeto(x.Path, system.Folder(x.Path)));
                Assert.DoesNotContain(processes, p => ShortcutPlaces.Under(p, x.Path));
                Assert.DoesNotContain("TidyWindow", x.Path, StringComparison.OrdinalIgnoreCase);
                Assert.False(((File.GetAttributes(x.Path) & FileAttributes.ReparsePoint) != 0));
            }
            else if (x.Kind == LeftoverKind.RegistryKey)
            {
                Assert.True((x.Path.StartsWith("HKLM") ? RegistryRepair.Machine : RegistryRepair.User).IsAllowed(x.Path), x.Path);
                // A browser's helper or an App Paths entry sits under Microsoft or a browser's key: those are decided by RegistryRepair's own narrow rules, which IsAllowed already checked.
                var byRule = Regex.IsMatch(x.Path, @"\\NativeMessagingHosts\\[^\\]+$|\\Microsoft\\Windows\\CurrentVersion\\App Paths\\[^\\]+$", RegexOptions.IgnoreCase);
                if (x.Area == LeftoverArea.RegistrySoftware && !byRule) Assert.Null(InstalledFootprintIndex.KeyVeto(x.Path));
                Assert.DoesNotContain("TidyWindow", x.Path, StringComparison.OrdinalIgnoreCase);
            }
            else if (x.Kind == LeftoverKind.RegistryValue) Assert.True((x.Path.StartsWith("HKLM") ? RegistryRepair.Machine : RegistryRepair.User).IsValueRemovable(x.Path, x.ValueName!), x.Path);
            else Assert.Contains(system.ShortcutRoots(), r => ShortcutPlaces.Under(x.Path, r.Path));
        }
    }
}
