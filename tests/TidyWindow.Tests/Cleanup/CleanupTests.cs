using System.Diagnostics;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class CleanupTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-cleanup-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Dictionary<string, string> variables;

    public CleanupTests()
    {
        var profile = Path.Combine(root, "Users", "me");
        variables = new(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = profile, ["LOCALAPPDATA"] = Path.Combine(profile, "AppData", "Local"), ["APPDATA"] = Path.Combine(profile, "AppData", "Roaming"),
            ["TEMP"] = Path.Combine(profile, "AppData", "Local", "Temp"), ["WINDIR"] = Path.Combine(root, "Windows"), ["PROGRAMDATA"] = Path.Combine(root, "ProgramData"),
            ["ProgramFiles"] = Path.Combine(root, "Program Files"), ["SYSTEMDRIVE"] = root
        };
        Directory.CreateDirectory(root);
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private CleanupContext Context(bool admin = false) => new()
    {
        Variable = name => variables.GetValueOrDefault(name), IsAdministrator = admin, Now = () => Now, RunningProcesses = () => new HashSet<string>(), Parallelism = 4
    };

    private string Make(string relative, int bytes = 100, int ageDays = 0, bool readOnly = false)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-ageDays));
        if (readOnly) File.SetAttributes(path, FileAttributes.ReadOnly);
        return path;
    }

    private static CleanupRule Rule(string id, string[] paths, string? files = null, int age = 0, bool recurse = true, bool quarantine = false, bool admin = false, CleanupLevel level = CleanupLevel.Recommended) =>
        new() { Id = id, Group = "Test", Name = id, Paths = paths, Files = files, MinAgeDays = age, Recurse = recurse, Quarantine = quarantine, Admin = admin, Level = level };

    private async Task<CleanupFinding> ScanOne(CleanupRule rule, bool admin = false) => (await new CleanupScanner(Context(admin)).ScanAsync([rule])).Single();

    [Fact]
    public void CatalogLoadsAndEveryRuleIsWellFormed()
    {
        var rules = CleanupCatalog.Load();
        Assert.True(rules.Count >= 60);
        Assert.Equal(rules.Count, rules.Select(x => x.Id).Distinct().Count());
        foreach (var rule in rules)
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.Name));
            Assert.False(string.IsNullOrWhiteSpace(rule.Detail));
            if (rule.Action == CleanupAction.Files && rule.Handlers.Length == 0 && rule.Discover is null) Assert.NotEmpty(rule.Paths.Concat(rule.ChromiumData));
            Assert.All(rule.ChromiumData, path => Assert.StartsWith("%", path));
            if (rule.Action == CleanupAction.DiskCleanup) { Assert.NotEmpty(rule.Handlers); Assert.True(rule.Admin); Assert.Equal(CleanupLevel.Review, rule.Level); }
            Assert.All(rule.Paths, path => Assert.StartsWith("%", path));
            if (rule.Quarantine) Assert.Equal(CleanupLevel.Review, rule.Level);
        }
    }

    [Fact]
    public void EveryCatalogFolderPassesTheSafetyGuardOnAStandardLayout()
    {
        var context = Context();
        var protectedPaths = CleanupPaths.Protected(context);
        foreach (var rule in CleanupCatalog.Load())
            foreach (var pattern in rule.Paths)
            {
                var expanded = CleanupPaths.Expand(pattern, context);
                if (expanded is null) continue;
                var concrete = expanded.Replace("*", "Default");
                Assert.True(CleanupPaths.IsSafeRoot(concrete, rule, protectedPaths), $"{rule.Id}: {pattern}");
            }
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Windows\\System32")]
    [InlineData("Users")]
    [InlineData("Users\\me")]
    [InlineData("Users\\me\\Documents")]
    [InlineData("Users\\me\\Desktop")]
    [InlineData("Users\\me\\AppData\\Local")]
    [InlineData("Users\\me\\Downloads")]
    [InlineData("Program Files")]
    public void TheGuardRefusesFoldersThatAreNeverCleanedWhole(string relative)
    {
        var rule = Rule("bad", ["x"]);
        Assert.False(CleanupPaths.IsSafeRoot(Path.Combine(root, relative), rule, CleanupPaths.Protected(Context())));
    }

    [Fact]
    public void NoCatalogRuleTargetsVisualStudiosInstallerDatastore()
    {
        foreach (var rule in CleanupCatalog.Load())
            Assert.DoesNotContain(rule.Paths, path => path.Replace('/', '\\').Contains(@"Microsoft\VisualStudio\Packages", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(@"ProgramData\Microsoft\VisualStudio\Packages", false)]
    [InlineData(@"ProgramData\Microsoft\VisualStudio\Packages\_Instances", false)]
    [InlineData(@"ProgramData\Microsoft\VisualStudio\Packages\_Channels\abc", false)]
    [InlineData(@"ProgramData\Microsoft\VisualStudio", false)]
    [InlineData(@"Users\me\AppData\Local\Microsoft\VisualStudio\Packages", false)]
    [InlineData(@"Users\me\AppData\Local\Microsoft\VisualStudio\Packages\_Instances", false)]
    [InlineData(@"Users\me\AppData\Local\Microsoft\VisualStudio", false)]
    [InlineData(@"Users\me\AppData\Local\Microsoft\VisualStudio\18.0_abc\ComponentModelCache", true)]
    [InlineData(@"ProgramData\Microsoft\WDF", true)]
    [InlineData(@"ProgramData\Other\Packages", true)]
    public void TheGuardNeverLetsARuleReachVisualStudiosInstallerDatastore(string relative, bool allowed)
    {
        var protectedPaths = CleanupPaths.Protected(Context());
        Assert.Equal(allowed, CleanupPaths.IsSafeRoot(Path.Combine(root, relative), Rule("vs", ["x"]), protectedPaths));
    }

    [Fact]
    public void EvenANamedFileRuleCannotCleanFilesInsideVisualStudiosInstallerDatastore()
    {
        var rule = Rule("vs-files", ["x"], files: "*.msi", recurse: false);
        Assert.False(CleanupPaths.IsSafeRoot(Path.Combine(root, "ProgramData", "Microsoft", "VisualStudio", "Packages", "_Instances"), rule, CleanupPaths.Protected(Context())));
    }

    [Fact]
    public void TheGuardRefusesDrivesAndAnythingThatContainsAProtectedFolder()
    {
        var rule = Rule("bad", ["x"]);
        var protectedPaths = CleanupPaths.Protected(Context());
        Assert.False(CleanupPaths.IsSafeRoot(Path.GetPathRoot(root)!, rule, protectedPaths));
        Assert.False(CleanupPaths.IsSafeRoot(root, rule, protectedPaths));
        Assert.True(CleanupPaths.IsSafeRoot(Path.Combine(root, "Users", "me", "AppData", "Local", "Temp"), rule, protectedPaths));
    }

    [Fact]
    public void NamedFileRulesMayLiveDirectlyInAProtectedFolderButWholeFolderRulesMayNot()
    {
        var protectedPaths = CleanupPaths.Protected(Context());
        var downloads = Path.Combine(root, "Users", "me", "Downloads");
        Assert.True(CleanupPaths.IsSafeRoot(downloads, Rule("a", ["x"], files: "*.exe", recurse: false), protectedPaths));
        Assert.False(CleanupPaths.IsSafeRoot(downloads, Rule("b", ["x"], files: "*.exe"), protectedPaths));
        Assert.False(CleanupPaths.IsSafeRoot(downloads, Rule("c", ["x"], files: "*", recurse: false), protectedPaths));
    }

    [Fact]
    public async Task ScanCountsExactlyTheFilesACleanWouldRemove()
    {
        Make("Users/me/AppData/Local/Temp/a.tmp", 100, ageDays: 5);
        Make("Users/me/AppData/Local/Temp/sub/b.tmp", 250, ageDays: 5);
        Make("Users/me/AppData/Local/Temp/sub/deep/c.tmp", 50, ageDays: 5);
        Make("Users/me/AppData/Local/Temp/fresh.tmp", 999, ageDays: 0);
        var finding = await ScanOne(Rule("temp", ["%TEMP%"], age: 1));
        Assert.Equal(3, finding.Files);
        Assert.Equal(400, finding.Bytes);
    }

    [Fact]
    public async Task MasksAndNonRecursiveRulesOnlyMatchWhatTheyName()
    {
        Make("Users/me/Downloads/setup.exe", 10, ageDays: 90);
        Make("Users/me/Downloads/notes.txt", 20, ageDays: 90);
        Make("Users/me/Downloads/new.exe", 30, ageDays: 2);
        Make("Users/me/Downloads/nested/old.exe", 40, ageDays: 90);
        var finding = await ScanOne(Rule("installers", ["%USERPROFILE%\\Downloads"], files: "*.exe;*.msi", age: 60, recurse: false, quarantine: true, level: CleanupLevel.Review));
        Assert.Equal(1, finding.Files);
        Assert.Equal(10, finding.Bytes);
    }

    [Fact]
    public async Task WildcardFoldersCoverEveryProfile()
    {
        Make("Users/me/AppData/Local/Browser/User Data/Default/Cache/x", 10);
        Make("Users/me/AppData/Local/Browser/User Data/Profile 1/Cache/y", 20);
        Make("Users/me/AppData/Local/Browser/User Data/Profile 1/History", 999);
        var finding = await ScanOne(Rule("browser", ["%LOCALAPPDATA%\\Browser\\User Data\\*\\Cache"]));
        Assert.Equal(2, finding.Roots.Length);
        Assert.Equal(30, finding.Bytes);
    }

    [Fact]
    public async Task MissingFoldersAndUnknownVariablesFindNothingWithoutErrors()
    {
        var finding = await ScanOne(Rule("none", ["%LOCALAPPDATA%\\Nothing", "%NOT_SET%\\x"]));
        Assert.False(finding.HasContent);
        Assert.Empty(finding.Roots);
    }

    [Fact]
    public async Task AdministratorAreasAreMeasuredWithoutElevationButFlaggedAndNeverCleanedWithoutIt()
    {
        var file = Make("Windows/Temp/a.tmp", 100, ageDays: 3);
        var rule = Rule("windows-temp", ["%WINDIR%\\Temp"], admin: true);
        var seen = await ScanOne(rule, admin: false);
        Assert.True(seen.NeedsAdmin);
        Assert.Equal(100, seen.Bytes);
        var result = await new CleanupCleaner(Context(admin: false)).CleanAsync([seen]);
        Assert.Equal(0, result.Removed);
        Assert.True(File.Exists(file));
        Assert.False((await ScanOne(rule, admin: true)).NeedsAdmin);
    }

    [Fact]
    public async Task FoldersThatAnotherRuleAlreadyCleansAreNotCountedTwice()
    {
        Make("Users/me/AppData/Local/Temp/a", 100);
        Make("Users/me/AppData/Local/Temp/Inner/b", 50);
        var outer = Rule("temp", ["%TEMP%"]);
        var inner = Rule("inner", ["%TEMP%\\Inner"]);
        var findings = await new CleanupScanner(Context()).ScanAsync([outer, inner]);
        Assert.Equal(150, findings.Sum(x => x.Bytes));
        Assert.Empty(findings[1].Roots);
    }

    [Fact]
    public async Task JunctionsAreNeverFollowedOutOfAFolder()
    {
        var outside = Path.Combine(root, "outside");
        Make("outside/precious.doc", 777);
        var temp = Path.Combine(root, "Users", "me", "AppData", "Local", "Temp");
        Make("Users/me/AppData/Local/Temp/own.tmp", 10);
        if (!TryLink(Path.Combine(temp, "link"), outside)) return;
        var rule = Rule("temp", ["%TEMP%"]);
        var finding = await ScanOne(rule);
        Assert.Equal(10, finding.Bytes);
        await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.True(File.Exists(Path.Combine(outside, "precious.doc")));
    }

    [Fact]
    public async Task CleaningRemovesFilesAndEmptiedFoldersButKeepsTheRootAndYoungFiles()
    {
        var temp = Path.Combine(root, "Users", "me", "AppData", "Local", "Temp");
        Make("Users/me/AppData/Local/Temp/a.tmp", 100, ageDays: 5);
        Make("Users/me/AppData/Local/Temp/old/b.tmp", 200, ageDays: 5, readOnly: true);
        Make("Users/me/AppData/Local/Temp/mixed/old.tmp", 300, ageDays: 5);
        Make("Users/me/AppData/Local/Temp/mixed/new.tmp", 400, ageDays: 0);
        foreach (var folder in Directory.EnumerateDirectories(temp, "*", SearchOption.AllDirectories)) Directory.SetLastWriteTimeUtc(folder, Now.AddDays(-5));
        var rule = Rule("temp", ["%TEMP%"], age: 1);
        var finding = await ScanOne(rule);
        var result = await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.Equal(finding.Bytes, result.FreedBytes);
        Assert.Equal(3, result.Removed);
        Assert.Equal(0, result.Skipped);
        Assert.True(Directory.Exists(temp));
        Assert.False(Directory.Exists(Path.Combine(temp, "old")));
        Assert.True(File.Exists(Path.Combine(temp, "mixed", "new.tmp")));
        Assert.False(File.Exists(Path.Combine(temp, "mixed", "old.tmp")));
        Assert.False(File.Exists(Path.Combine(temp, "a.tmp")));
    }

    [Fact]
    public async Task AFileThatIsOpenIsSkippedAndCountedNotForced()
    {
        var open = Make("Users/me/AppData/Local/Temp/busy.tmp", 100, ageDays: 5);
        Make("Users/me/AppData/Local/Temp/free.tmp", 50, ageDays: 5);
        var finding = await ScanOne(Rule("temp", ["%TEMP%"], age: 1));
        using var hold = new FileStream(open, FileMode.Open, FileAccess.Read, FileShare.None);
        var result = await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.Equal(1, result.InUse);
        Assert.Equal(50, result.FreedBytes);
        Assert.True(File.Exists(open));
    }

    [Fact]
    public async Task CleaningRefusesAFolderThatBecameUnsafeAfterTheScan()
    {
        var documents = Path.Combine(root, "Users", "me", "Documents");
        Make("Users/me/Documents/thesis.docx", 500);
        var rule = Rule("sneaky", ["x"]);
        var forged = new CleanupFinding(rule, [documents], 500, 1, 0, false);
        var result = await new CleanupCleaner(Context()).CleanAsync([forged]);
        Assert.Equal(0, result.Removed);
        Assert.True(File.Exists(Path.Combine(documents, "thesis.docx")));
    }

    [Fact]
    public async Task HeldFilesMoveOutAndComeBackToTheSamePlace()
    {
        var installer = Make("Users/me/Downloads/setup.exe", 321, ageDays: 90);
        var rule = Rule("installers", ["%USERPROFILE%\\Downloads"], files: "*.exe", age: 60, recurse: false, quarantine: true, level: CleanupLevel.Review);
        var finding = await ScanOne(rule);
        var quarantine = new CleanupQuarantine(Path.Combine(root, "undo"), () => Now);
        var result = await new CleanupCleaner(Context(), quarantine).CleanAsync([finding]);
        Assert.False(File.Exists(installer));
        Assert.Equal(0, result.FreedBytes);
        Assert.Equal(321, result.HeldBytes);
        Assert.NotNull(result.UndoId);
        var restored = quarantine.Restore(result.UndoId!);
        Assert.Equal(1, restored.Restored);
        Assert.True(File.Exists(installer));
        Assert.Null(quarantine.Latest());
    }

    [Fact]
    public async Task RestoreNeverOverwritesANewerFile()
    {
        var installer = Make("Users/me/Downloads/setup.exe", 10, ageDays: 90);
        var finding = await ScanOne(Rule("installers", ["%USERPROFILE%\\Downloads"], files: "*.exe", age: 60, recurse: false, quarantine: true, level: CleanupLevel.Review));
        var quarantine = new CleanupQuarantine(Path.Combine(root, "undo"), () => Now);
        var result = await new CleanupCleaner(Context(), quarantine).CleanAsync([finding]);
        File.WriteAllText(installer, "newer download");
        var restored = quarantine.Restore(result.UndoId!);
        Assert.Equal(1, restored.Conflicts);
        Assert.Equal("newer download", File.ReadAllText(installer));
        Assert.NotNull(quarantine.Latest());
    }

    [Fact]
    public void ExpiredHoldsArePurgedAndRecentOnesKept()
    {
        var clock = Now;
        var quarantine = new CleanupQuarantine(Path.Combine(root, "undo"), () => clock);
        var batch = quarantine.Begin();
        var file = Make("Users/me/Downloads/x.exe", 5);
        batch.Hold("r", 0, Path.GetDirectoryName(file)!, file, 5);
        batch.Commit();
        clock = Now.AddDays(13);
        Assert.Equal(0, quarantine.Purge());
        clock = Now.AddDays(15);
        Assert.Equal(1, quarantine.Purge());
        Assert.Empty(quarantine.List());
    }

    [Fact]
    public async Task CancellingStopsAScanQuickly()
    {
        for (var i = 0; i < 200; i++) Make($"Users/me/AppData/Local/Temp/d{i % 10}/f{i}", 1);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CleanupScanner(Context()).ScanAsync([Rule("temp", ["%TEMP%"])], null, cancel.Token));
    }

    private string Local(string relative = "") => Path.Combine(root, "Users", "me", "AppData", "Local", relative);
    private string Roaming(string relative = "") => Path.Combine(root, "Users", "me", "AppData", "Roaming", relative);

    private static CleanupRule Discovering() => new() { Id = "chromium-apps", Group = "Browsers", Name = "x", Paths = [], Discover = "chromium" };

    [Fact]
    public async Task EveryChromiumAppIsFoundByItsLocalStateAndOnlyItsCachesAreTouched()
    {
        // An Electron app, a WebView2 app inside a Store package, and a folder that merely has a cache-like name but no Local State.
        Make("Users/me/AppData/Roaming/SomeChat/Local State", 5);
        Make("Users/me/AppData/Roaming/SomeChat/Cache/data_0", 100);
        Make("Users/me/AppData/Roaming/SomeChat/Code Cache/js/x", 50);
        Make("Users/me/AppData/Roaming/SomeChat/Cookies", 999);
        Make("Users/me/AppData/Roaming/SomeChat/Local Storage/leveldb/000003.log", 888);
        Make("Users/me/AppData/Local/Packages/Vendor.App_abc/LocalState/EBWebView/Local State", 5);
        Make("Users/me/AppData/Local/Packages/Vendor.App_abc/LocalState/EBWebView/Default/Cache/data_1", 200);
        Make("Users/me/AppData/Local/Packages/Vendor.App_abc/LocalState/EBWebView/Default/Login Data", 777);
        Make("Users/me/AppData/Local/Packages/Vendor.App_abc/LocalState/EBWebView/Default/Service Worker/CacheStorage/a", 25);
        Make("Users/me/AppData/Local/NotChromium/Cache/important.db", 4000);
        Make("Users/me/AppData/Local/Temp/Fake/Local State", 1);
        Make("Users/me/AppData/Local/Temp/Fake/Cache/x", 4000);
        var finding = await ScanOne(Discovering());
        Assert.Equal(100 + 50 + 200 + 25, finding.Bytes);
        Assert.All(finding.Roots, folder => Assert.DoesNotContain("NotChromium", folder));
        var result = await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.Equal(375, result.FreedBytes);
        Assert.True(File.Exists(Roaming("SomeChat/Cookies")));
        Assert.True(File.Exists(Roaming("SomeChat/Local State")));
        Assert.True(File.Exists(Roaming("SomeChat/Local Storage/leveldb/000003.log")));
        Assert.True(File.Exists(Local("Packages/Vendor.App_abc/LocalState/EBWebView/Default/Login Data")));
        Assert.True(File.Exists(Local("NotChromium/Cache/important.db")));
        Assert.True(File.Exists(Local("Temp/Fake/Cache/x")));
    }

    private static CleanupRule Owning(string id, params string[] dataFolders) => new() { Id = id, Group = "Browsers", Name = id, Paths = [], ChromiumData = dataFolders };

    [Fact]
    public async Task AnAppWithItsOwnRuleKeepsEveryCacheOutOfTheCatchAllRule()
    {
        // Chrome's less common cache folders used to fall through to "other browser and app caches", which ignores the Chrome rule being unticked.
        var data = "Users/me/AppData/Local/Google/Chrome/User Data";
        Make($"{data}/Local State", 5);
        foreach (var cache in new[] { "Crashpad", "DawnCache", "GPUPersistentCache", "Default/Cache", "Default/Service Worker/ScriptCache", "Default/Shared Dictionary/cache", "Default/WebStorage/7/CacheStorage" })
            Make($"{data}/{cache}/x", 10);
        Make($"{data}/Default/Shared Dictionary/db", 999);
        Make($"{data}/Default/Login Data", 999);
        Make("Users/me/AppData/Roaming/OtherChat/Local State", 5);
        Make("Users/me/AppData/Roaming/OtherChat/Cache/y", 30);
        var chrome = Owning("chrome", @"%LOCALAPPDATA%\Google\Chrome\User Data");
        var findings = await new CleanupScanner(Context()).ScanAsync([chrome, Discovering()]);
        Assert.Equal(70, findings[0].Bytes);
        Assert.Equal(30, findings[1].Bytes);
        Assert.All(findings[1].Roots, folder => Assert.Contains("OtherChat", folder));
        await new CleanupCleaner(Context()).CleanAsync(findings);
        Assert.True(File.Exists(Local("Google/Chrome/User Data/Default/Login Data")));
        Assert.True(File.Exists(Local("Google/Chrome/User Data/Default/Shared Dictionary/db")));
        Assert.True(File.Exists(Local("Google/Chrome/User Data/Local State")));
    }

    [Fact]
    public async Task ElectronWebviewAndPartitionCachesAreFoundButTheirStorageIsNot()
    {
        Make("Users/me/AppData/Roaming/Editor/Local State", 5);
        Make("Users/me/AppData/Roaming/Editor/WebStorage/3/CacheStorage/a", 40);
        Make("Users/me/AppData/Roaming/Editor/WebStorage/3/IndexedDB/keep", 999);
        Make("Users/me/AppData/Roaming/Editor/Partitions/login/Cache/b", 50);
        Make("Users/me/AppData/Roaming/Editor/Partitions/login/Code Cache/c", 60);
        Make("Users/me/AppData/Roaming/Editor/Partitions/login/Cookies", 999);
        var finding = await ScanOne(Discovering());
        Assert.Equal(150, finding.Bytes);
        await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.True(File.Exists(Roaming("Editor/WebStorage/3/IndexedDB/keep")));
        Assert.True(File.Exists(Roaming("Editor/Partitions/login/Cookies")));
    }

    [Fact]
    public async Task AWebView2HostNestedInsideAnOwnedBrowserIsStillFound()
    {
        var data = "Users/me/AppData/Local/Microsoft/Edge/User Data";
        Make($"{data}/Local State", 5);
        Make($"{data}/Default/Cache/own", 10);
        Make($"{data}/OneAuth/WebView2/EBWebView/Local State", 5);
        Make($"{data}/OneAuth/WebView2/EBWebView/GrShaderCache/n", 25);
        Make($"{data}/OneAuth/WebView2/EBWebView/Default/Login Data", 999);
        var findings = await new CleanupScanner(Context()).ScanAsync([Owning("edge", @"%LOCALAPPDATA%\Microsoft\Edge\User Data"), Discovering()]);
        Assert.Equal(10, findings[0].Bytes);
        Assert.Equal(25, findings[1].Bytes);
    }

    [Fact]
    public async Task AMovedDownloadsFolderIsScannedAndAMovedDocumentsFolderIsProtected()
    {
        var moved = Make("Elsewhere/Downloads/setup.exe", 77, ageDays: 90);
        Make("Elsewhere/Docs/thesis.docx", 500);
        Make("Users/me/Downloads/setup.exe", 11, ageDays: 90);
        variables["DOWNLOADS"] = Path.Combine(root, "Elsewhere", "Downloads");
        variables["DOCUMENTS"] = Path.Combine(root, "Elsewhere", "Docs");
        var rule = Rule("installers", ["%DOWNLOADS%"], files: "*.exe", age: 60, recurse: false, quarantine: true, level: CleanupLevel.Review);
        var finding = await ScanOne(rule);
        Assert.Equal(77, finding.Bytes);
        Assert.Equal(Path.GetFullPath(moved), Assert.Single(Directory.GetFiles(finding.Roots.Single())));
        Assert.False(CleanupPaths.IsSafeRoot(Path.Combine(root, "Elsewhere", "Docs"), Rule("bad", ["x"]), CleanupPaths.Protected(Context())));
    }

    [Fact]
    public async Task AReadOnlyFileCanBeHeldAndComesBackStillReadOnly()
    {
        var installer = Make("Users/me/Downloads/setup.exe", 12, ageDays: 90, readOnly: true);
        var finding = await ScanOne(Rule("installers", [@"%USERPROFILE%\Downloads"], files: "*.exe", age: 60, recurse: false, quarantine: true, level: CleanupLevel.Review));
        var quarantine = new CleanupQuarantine(Path.Combine(root, "undo"), () => Now);
        var result = await new CleanupCleaner(Context(), quarantine).CleanAsync([finding]);
        Assert.Equal(0, result.Skipped);
        Assert.False(File.Exists(installer));
        Assert.Equal(1, quarantine.Restore(result.UndoId!).Restored);
        Assert.True(File.GetAttributes(installer).HasFlag(FileAttributes.ReadOnly));
        File.SetAttributes(installer, FileAttributes.Normal);
    }

    [Fact]
    public async Task AFolderLeftEmptyByTheCleanIsRemovedEvenWhenItWasChangedRecently()
    {
        var temp = Path.Combine(root, "Users", "me", "AppData", "Local", "Temp");
        Make("Users/me/AppData/Local/Temp/session/deep/old.tmp", 100, ageDays: 5);
        Make("Users/me/AppData/Local/Temp/kept/old.tmp", 100, ageDays: 5);
        Make("Users/me/AppData/Local/Temp/kept/new.tmp", 100, ageDays: 0);
        Directory.CreateDirectory(Path.Combine(temp, "untouched"));
        foreach (var folder in Directory.EnumerateDirectories(temp, "*", SearchOption.AllDirectories)) Directory.SetLastWriteTimeUtc(folder, Now);
        var finding = await ScanOne(Rule("temp", ["%TEMP%"], age: 1));
        await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.False(Directory.Exists(Path.Combine(temp, "session", "deep")));
        Assert.False(Directory.Exists(Path.Combine(temp, "session")));
        Assert.True(Directory.Exists(Path.Combine(temp, "kept")));
        // A folder the clean never emptied is not its business, even if it is empty.
        Assert.True(Directory.Exists(Path.Combine(temp, "untouched")));
    }

    [Fact]
    public async Task ADiscoveredCacheThatIsReallyALinkIsNeverFollowed()
    {
        var outside = Path.Combine(root, "outside");
        Make("outside/precious.doc", 777);
        Make("Users/me/AppData/Roaming/App/Local State", 5);
        if (!TryLink(Roaming("App/Cache"), outside)) return;
        var finding = await ScanOne(Discovering());
        Assert.Empty(finding.Roots);
        await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.True(File.Exists(Path.Combine(outside, "precious.doc")));
    }

    [Fact]
    public async Task DiskCleanupFoldersComeFromTheRegistryButOnlyInsideWindowsOwnDataPlaces()
    {
        Make("Windows/SystemTemp/a.tmp", 100, ageDays: 3);
        Make("ProgramData/Microsoft/WDF/b.tmp", 200, ageDays: 3);
        Make("Users/me/Documents/thesis.docx", 999, ageDays: 3);
        Make("Other/data.bin", 888, ageDays: 3);
        var folders = new Dictionary<string, string[]?>
        {
            ["Temporary Files"] = [Path.Combine(root, "Windows", "SystemTemp"), @"%PROGRAMDATA%\Microsoft\WDF", Path.Combine(root, "Users", "me", "Documents"), Path.Combine(root, "Other"), Path.Combine(root, "Windows"), @"?:\FOUND.000"],
            ["Absent"] = null
        };
        var context = new CleanupContext
        {
            Variable = name => variables.GetValueOrDefault(name), IsAdministrator = true, Now = () => Now, RunningProcesses = () => new HashSet<string>(), Parallelism = 4,
            HandlerFolders = handler => folders.GetValueOrDefault(handler)
        };
        var rule = new CleanupRule { Id = "h", Group = "Windows", Name = "h", Admin = true, MinAgeDays = 1, Handlers = ["Temporary Files", "Absent", "Unknown"] };
        var finding = (await new CleanupScanner(context).ScanAsync([rule])).Single();
        Assert.Equal(300, finding.Bytes);
        Assert.Equal(2, finding.Roots.Length);
        await new CleanupCleaner(context).CleanAsync([finding]);
        Assert.True(File.Exists(Path.Combine(root, "Users", "me", "Documents", "thesis.docx")));
        Assert.True(File.Exists(Path.Combine(root, "Other", "data.bin")));
    }

    [Fact]
    public async Task ADiskCleanupRuleIsOfferedOnlyWhenThisWindowsHasTheHandler()
    {
        var rule = new CleanupRule { Id = "drivers", Group = "Windows", Name = "d", Admin = true, Action = CleanupAction.DiskCleanup, Handlers = ["Device Driver Packages"], Level = CleanupLevel.Review };
        CleanupContext With(bool present) => new() { Variable = name => variables.GetValueOrDefault(name), IsAdministrator = true, Now = () => Now, RunningProcesses = () => new HashSet<string>(), HandlerFolders = _ => present ? [] : null };
        var offered = (await new CleanupScanner(With(true)).ScanAsync([rule])).Single();
        Assert.True(offered.HasContent);
        Assert.True(offered.Unmeasured);
        Assert.False((await new CleanupScanner(With(false)).ScanAsync([rule])).Single().HasContent);
    }

    [Fact]
    public async Task StoreAppTemporaryFoldersAreCleanedButTheRestOfAPackageIsNot()
    {
        Make("Users/me/AppData/Local/Packages/A_1/TempState/x", 10, ageDays: 3);
        Make("Users/me/AppData/Local/Packages/A_1/AC/INetCache/y", 20, ageDays: 3);
        Make("Users/me/AppData/Local/Packages/A_1/LocalState/save.dat", 999, ageDays: 3);
        Make("Users/me/AppData/Local/Packages/B_2/TempState/z", 30, ageDays: 3);
        var rule = Rule("store", [@"%LOCALAPPDATA%\Packages\*\TempState", @"%LOCALAPPDATA%\Packages\*\AC\INetCache"], age: 1);
        var finding = await ScanOne(rule);
        Assert.Equal(60, finding.Bytes);
        await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.True(File.Exists(Local("Packages/A_1/LocalState/save.dat")));
        Assert.False(File.Exists(Local("Packages/B_2/TempState/z")));
    }

    [Fact]
    public async Task EachFolderAndSubfolderIsReportedAndTheirSizesAddUpToTheFinding()
    {
        Make("Users/me/AppData/Local/Temp/a/one", 100, ageDays: 3);
        Make("Users/me/AppData/Local/Temp/a/deep/two", 50, ageDays: 3);
        Make("Users/me/AppData/Local/Temp/b/three", 30, ageDays: 3);
        Make("Users/me/AppData/Local/Temp/loose", 10, ageDays: 3);
        Make("Users/me/AppData/Local/Temp/empty/fresh", 999, ageDays: 0);
        Make("Users/me/AppData/Local/pip/Cache/x", 7, ageDays: 3);
        Directory.CreateDirectory(Local("nothing"));
        var finding = await ScanOne(Rule("t", ["%TEMP%", "%LOCALAPPDATA%\\pip\\Cache", "%LOCALAPPDATA%\\nothing"], age: 1));

        var locations = finding.Locations!;
        Assert.Equal(finding.Bytes, locations.Sum(x => x.Bytes));
        Assert.Equal(finding.Files, locations.Sum(x => x.Files));
        // Roots that hold nothing to clean are left out, and the rest come largest first.
        Assert.Equal([CleanupPaths.Normalize(Local("Temp")), CleanupPaths.Normalize(Local("pip/Cache"))], locations.Select(x => x.Path));
        var temp = locations[0];
        Assert.Equal((190L, 4), (temp.Bytes, temp.Files));
        // Subfolders are the top-level folders that have something to clean; files directly in the root are only in the root's own total.
        Assert.Equal(["a", "b"], temp.Children!.Select(x => Path.GetFileName(x.Path)));
        Assert.Equal([(150L, 2), (30L, 1)], temp.Children!.Select(x => (x.Bytes, x.Files)));
        Assert.Equal(temp.Bytes - 10, temp.Children!.Sum(x => x.Bytes));
        Assert.Null(locations[1].Children);
    }

    [Fact]
    public async Task WithoutSubfoldersAFlatRuleStillListsItsRoot()
    {
        Make("Users/me/AppData/Local/Microsoft/Windows/Explorer/thumbcache_32.db", 40, ageDays: 3);
        Make("Users/me/AppData/Local/Microsoft/Windows/Explorer/Other/thumbcache_1.db", 99, ageDays: 3);
        var finding = await ScanOne(Rule("thumbs", ["%LOCALAPPDATA%\\Microsoft\\Windows\\Explorer"], files: "thumbcache_*.db", recurse: false));
        var location = Assert.Single(finding.Locations!);
        Assert.Equal((40L, 1), (location.Bytes, location.Files));
        Assert.Null(location.Children);
        Assert.Null((await new CleanupScanner(Context()).ScanAsync([new CleanupRule { Id = "bin", Group = "Files", Name = "b", Action = CleanupAction.Hibernation, Admin = true, Level = CleanupLevel.Review }])).Single().Locations);
    }

    [Fact]
    public async Task ChromiumDiscoveryFindsLocalLowCrashReportsAndEveryPartitionCache()
    {
        Make("Users/me/AppData/LocalLow/Vendor/App/EBWebView/Local State", 5);
        Make("Users/me/AppData/LocalLow/Vendor/App/EBWebView/Default/Cache/d", 100);
        Make("Users/me/AppData/LocalLow/Vendor/App/EBWebView/Default/Login Data", 777);
        Make("Users/me/AppData/Roaming/Chatty/Local State", 5);
        Make("Users/me/AppData/Roaming/Chatty/Crash Reports/report.dmp", 40);
        Make("Users/me/AppData/Roaming/Chatty/Partitions/abc/DawnWebGPUCache/a", 60);
        Make("Users/me/AppData/Roaming/Chatty/Partitions/abc/Shared Dictionary/cache/b", 70);
        Make("Users/me/AppData/Roaming/Chatty/Partitions/abc/Service Worker/ScriptCache/c", 80);
        Make("Users/me/AppData/Roaming/Chatty/Partitions/abc/Local Storage/leveldb/keep", 999);
        var finding = await ScanOne(Discovering());
        Assert.Equal(100 + 40 + 60 + 70 + 80, finding.Bytes);
        Assert.Contains(finding.Roots, root => root.Contains("LocalLow"));
        await new CleanupCleaner(Context()).CleanAsync([finding]);
        Assert.True(File.Exists(Path.Combine(root, "Users/me/AppData/LocalLow/Vendor/App/EBWebView/Default/Login Data")));
        Assert.True(File.Exists(Roaming("Chatty/Partitions/abc/Local Storage/leveldb/keep")));
        Assert.True(File.Exists(Roaming("Chatty/Local State")));
    }

    [Fact]
    public void TheTreeGroupsManyRootsUnderTheirSharedFoldersAndSizesAddUp()
    {
        var prefixes = CleanupTreeBuilder.Prefixes(Context().Variable);
        // The scanner reports normalized paths.
        static string N(string path) => CleanupPaths.Normalize(path);
        var tree = CleanupTreeBuilder.Build(
        [
            new CleanupLocation(N(Local("Google/Chrome/User Data/Default/Cache")), 100, 2),
            new CleanupLocation(N(Local("Google/Chrome/User Data/Profile 1/Cache")), 50, 1),
            new CleanupLocation(N(Local("Slack/Cache")), 30, 3),
            new CleanupLocation(N(Roaming("discord/Cache")), 20, 1, [new CleanupLocation(N(Roaming("discord/Cache/big")), 15, 1), new CleanupLocation(N(Roaming("discord/Cache/small")), 5, 1)])
        ], prefixes);

        Assert.Equal(["%LOCALAPPDATA%", @"%APPDATA%\discord\Cache"], tree.Select(x => x.Label));
        var local = tree[0];
        Assert.Equal((180L, 6), (local.Bytes, local.Files));
        Assert.Equal(CleanupPaths.Normalize(Local()), local.FullPath);
        // A folder with a single way through is merged with what is below it; the real path stays that of the deepest folder.
        Assert.Equal([@"Google\Chrome\User Data", @"Slack\Cache"], local.Children.Select(x => x.Label));
        var chrome = local.Children[0];
        Assert.Equal(CleanupPaths.Normalize(Local("Google/Chrome/User Data")), chrome.FullPath);
        Assert.Equal(150, chrome.Bytes);
        Assert.Equal([@"Default\Cache", @"Profile 1\Cache"], chrome.Children.Select(x => x.Label));
        Assert.Equal(CleanupPaths.Normalize(Local("Google/Chrome/User Data/Profile 1/Cache")), chrome.Children[1].FullPath);
        Assert.Equal(local.Bytes, local.Children.Sum(x => x.Bytes));
        // Subfolders found by the scan hang below their root, largest first, with the real path.
        var discord = tree[1];
        Assert.Equal(CleanupPaths.Normalize(Roaming("discord/Cache")), discord.FullPath);
        Assert.Equal(20, discord.Bytes);
        Assert.Equal(["big", "small"], discord.Children.Select(x => x.Label));
        Assert.Equal(CleanupPaths.Normalize(Roaming("discord/Cache/big")), discord.Children[0].FullPath);
    }

    [Fact]
    public void ARootOutsideEveryKnownFolderKeepsItsFullPath()
    {
        var path = CleanupPaths.Normalize(Path.Combine(root, "Other", "cache"));
        var entry = Assert.Single(CleanupTreeBuilder.Build([new CleanupLocation(path, 10, 1)], CleanupTreeBuilder.Prefixes(Context().Variable)));
        Assert.Equal(path, entry.FullPath);
        Assert.Equal(path, entry.Label);
        Assert.Equal(10, entry.Bytes);
    }

    [Fact]
    public void SystemItemsGetTheirOwnTreeLines()
    {
        CleanupFinding Found(CleanupRule rule, long bytes = 0, int files = 0) => new(rule, [], bytes, files, 0, false);
        CleanupRule SystemRule(string id, CleanupAction action, params string[] handlers) => new() { Id = id, Group = "Windows", Name = id, Action = action, Admin = true, Level = CleanupLevel.Review, Handlers = handlers };
        var variable = Context().Variable;

        var bin = Assert.Single(CleanupTreeBuilder.For(Found(SystemRule("recycle-bin", CleanupAction.RecycleBin), 50, 2), variable));
        Assert.Equal((TreeKind.RecycleBin, "shell:RecycleBinFolder"), (bin.Kind, bin.FullPath));
        var hibernation = Assert.Single(CleanupTreeBuilder.For(Found(SystemRule("hibernation", CleanupAction.Hibernation), 1000, 1), variable));
        Assert.Equal((TreeKind.File, Path.Combine(root + Path.DirectorySeparatorChar, "hiberfil.sys")), (hibernation.Kind, hibernation.FullPath));
        Assert.Contains("DISM /Online /Cleanup-Image /StartComponentCleanup", Assert.Single(CleanupTreeBuilder.For(Found(SystemRule("component-store", CleanupAction.ComponentStore)), variable)).Label);
        var handlers = CleanupTreeBuilder.For(Found(SystemRule("drivers", CleanupAction.DiskCleanup, "Device Driver Packages", "Setup Log Files")), variable);
        Assert.Equal(2, handlers.Count);
        Assert.All(handlers, line => Assert.Equal(TreeKind.Info, line.Kind));
        Assert.Contains("Setup Log Files", handlers[1].Label);
        // A finding made without locations still lists its roots.
        var plain = new CleanupFinding(Rule("p", ["%TEMP%"]), [CleanupPaths.Normalize(Local("Temp"))], 0, 0, 0, false);
        Assert.Equal(CleanupPaths.Normalize(Local("Temp")), Assert.Single(CleanupTreeBuilder.For(plain, variable)).FullPath);
    }

    [Fact]
    public void NoCatalogPathCanClimbOutOfItsFolder()
    {
        foreach (var rule in CleanupCatalog.Load())
        {
            Assert.All(rule.Paths.Concat(rule.ChromiumData), path => Assert.DoesNotContain("..", path));
            Assert.All(rule.Handlers, handler => Assert.DoesNotContain('\\', handler));
            if (rule.Discover is not null) Assert.Equal("chromium", rule.Discover);
        }
    }

    [Fact]
    public void ReviewRulesAreNeverPreselectedForEverythingThatCouldCostTheUserAnything()
    {
        var rules = CleanupCatalog.Load().ToDictionary(x => x.Id);
        foreach (var id in new[] { "nuget-packages", "gradle", "ai-model-cache", "maven", "go-modules", "pnpm", "driver-packages", "upgrade-leftovers", "prefetch", "ide-caches" })
            Assert.Equal(CleanupLevel.Review, rules[id].Level);
        foreach (var rule in rules.Values.Where(x => x.Admin && x.Action == CleanupAction.DiskCleanup)) Assert.Equal(CleanupLevel.Review, rule.Level);
    }

    private static bool TryLink(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        process!.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }
}
