using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// The reliability audit of Repair, one group per finding: update registrations removed whole, an undo that can be tried again, long summary values, damaged files that look like uninstallers,
/// the saved installer put back directly, a disabled installer service, a busy multi-package install, no prompt for a per-user bundle, Stop, and the shortcut and WinGet name checks.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RepairReliabilityTests : IDisposable
{
    private readonly RepairSandbox sandbox = new();
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-reliable-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly RepairHistory history;
    private readonly RepairVault vault;

    public RepairReliabilityTests()
    {
        Directory.CreateDirectory(root);
        history = new RepairHistory(Path.Combine(root, "history"));
        vault = new(new ProtectedStore("repair", Path.Combine(root, "vault"), enforce: false));
    }

    public void Dispose()
    {
        sandbox.Dispose();
        try { foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private const string Code = BrokenPython.Code;
    private static string ProgramFiles => Environment.GetEnvironmentVariable("ProgramFiles")!;
    private static string Windows => Environment.GetEnvironmentVariable("SystemRoot")!;
    private static readonly string Packed = BrokenPython.Packed, PatchPacked = BrokenPython.PatchPacked, OtherPatch = InstallRepair.Pack("{BBBBBBBB-BBBB-CCCC-DDDD-EEEEEEEEEEEE}");
    private const string MachineSid = "S-1-5-18";
    private const string Uninstall = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";

    private RepairService Service(FakePc pc, IInstallerOps? ops = null, IElevatedOps? elevated = null, IKeyEditor? machine = null, IKeyEditor? user = null, int[]? unlocks = null, IInstallerFetcher? fetcher = null,
        IFolderEditor? userFolders = null, IFolderEditor? machineFolders = null) =>
        new(pc, user ?? sandbox.User(), machine ?? sandbox.Elevated(), _ => { if (unlocks is not null) unlocks[0]++; return Task.CompletedTask; }, () => { }, history, ops, elevated ?? ops as IElevatedOps, fetcher, null, null, userFolders, machineFolders);

    // ================================================================ 1. Wording and the program's own folder

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSummaryOnlySaysTheProgramsFilesWereLeftWhenItsFolderWasNotSetAside(bool removeFolders)
    {
        var folderPath = Path.Combine(ProgramFiles, "Ghost App");
        var key = Uninstall + "Ghost";
        sandbox.Put(key, ("DisplayName", "Ghost App"));
        var entry = new UninstallEntry(key, "Ghost App", "1.0", "Maker", $"\"{Path.Combine(folderPath, "unins000.exe")}\"", "", folderPath, "", false, false, false, false);
        var pc = new FakePc { Programs = [entry] };
        pc.Folders.Add(folderPath);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { folderPath };
        var finding = new RepairFinding("entry:x", RepairKind.BrokenEntry, "Ghost App", "", key, RepairLevel.Review, [key], Alive: true, Entry: entry);

        var outcome = await Service(pc, userFolders: new MemoryFolders([]), machineFolders: new MemoryFolders(present)).FixAsync([finding], "Removed", options: new(RemoveProgramFolders: removeFolders));

        var result = Assert.Single(outcome.Results!);
        Assert.Equal(RepairStatus.Fixed, result.Status);
        if (removeFolders)
        {
            Assert.DoesNotContain(folderPath, present);
            Assert.DoesNotContain("were left in", result.Summary);
            Assert.Contains("set aside", result.Summary);
        }
        else
        {
            Assert.Contains(folderPath, present);
            Assert.Contains($"files were left in {folderPath}", result.Summary);
        }
    }

    [Fact]
    public async Task OneLeftoverShortcutWasRemovedAndSeveralWereRemoved()
    {
        var entryKey = Uninstall + "Ghost";
        var program = new UninstallEntry(entryKey, "Ghost App", "1.0", "Maker", @"""C:\Program Files\Ghost\unins000.exe""", "", @"C:\Program Files\Ghost", "", false, false, false, false);
        var one = new LinkPc { Programs = [program] };
        var a = one.Link($@"{LinkPc.User}\Ghost App\Ghost App.lnk", @"C:\Program Files\Ghost\ghost.exe").Path;
        var two = new LinkPc { Programs = [program] };
        var b = two.Link($@"{LinkPc.User}\Ghost App\Ghost App.lnk", @"C:\Program Files\Ghost\ghost.exe").Path;
        var c = two.Link($@"{LinkPc.User}\Ghost App\Ghost Help.lnk", @"C:\Program Files\Ghost\help.exe").Path;
        sandbox.Put(entryKey, ("DisplayName", "Ghost App"));
        RepairService Links(LinkPc pc, params string[] present) =>
            new(pc, sandbox.User(), sandbox.Elevated(), _ => Task.CompletedTask, () => { }, history, userLinks: new MemoryLinks(new HashSet<string>(present, StringComparer.OrdinalIgnoreCase)), machineLinks: new MemoryLinks([]));
        RepairFinding Entry() => new("entry:x", RepairKind.BrokenEntry, "Ghost App", "", "k", RepairLevel.Recommended, [entryKey], Entry: program);

        var single = await Links(one, a).FixAsync([Entry()], "Removed");
        sandbox.Put(entryKey, ("DisplayName", "Ghost App"));
        var several = await Links(two, b, c).FixAsync([Entry()], "Removed");

        Assert.Contains("Its leftover 1 shortcut was removed too.", Assert.Single(single.Results!).Summary);
        Assert.Contains("Its leftover 2 shortcuts were removed too.", Assert.Single(several.Results!).Summary);
    }

    [Fact]
    public async Task SettingFoldersAsideSaysTheyStayInTheQuarantineTabForThirtyDays()
    {
        var path = Path.Combine(Windows, "Installer", Code);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
        var finding = new RepairFinding("installer-files", RepairKind.InstallerFiles, "Leftover", "", "e", RepairLevel.Recommended, [], Folders: [path], MachineFolders: true);

        var outcome = await Service(new FakePc(), machineFolders: new MemoryFolders(present)).FixAsync([finding], "Set aside");

        var steps = string.Join(" ", Assert.Single(outcome.Results!).Steps);
        Assert.Contains("until you put them back or 30 days pass", steps);
        Assert.DoesNotContain("ten newer", steps);
    }

    // ================================================================ 2. An update's registration, whole

    private DeadPatch PatchedMachineProduct()
    {
        var data = BrokenPython.UserData(MachineSid);
        sandbox.Put($@"{data}\Products\{Packed}\InstallProperties", ("DisplayName", "Machine product"));
        sandbox.Put($@"{data}\Products\{Packed}\Patches\{PatchPacked}", ("State", 1));
        sandbox.Put($@"{data}\Products\{Packed}\Patches", ("AllPatches", new[] { PatchPacked, OtherPatch }));
        sandbox.Put($@"{data}\Patches\{PatchPacked}", ("LocalPackage", @"C:\Windows\Installer\gone.msp"));
        sandbox.Put($@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches", ("Patches", new[] { OtherPatch, PatchPacked }), (PatchPacked, ":SP1.1;:#SP1.1"), (OtherPatch, ":SP2.1"));
        sandbox.Put($@"HKLM\SOFTWARE\Classes\Installer\Patches\{PatchPacked}", ("Patches", "x"));
        return new DeadPatch(PatchPacked, @"C:\Windows\Installer\gone.msp", ["Machine product"],
            [$@"{data}\Products\{Packed}\Patches\{PatchPacked}", $@"{data}\Patches\{PatchPacked}", $@"HKLM\SOFTWARE\Classes\Installer\Patches\{PatchPacked}"], false,
            [new($@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches", PatchPacked)],
            [new($@"{data}\Products\{Packed}\Patches", "AllPatches"), new($@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches", "Patches")]);
    }

    private string[] ValueLines(string path, string name) { using var key = sandbox.Open(path); return key.GetValue(name) as string[] ?? []; }

    [Fact]
    public async Task ADeadUpdatesRegistrationIsRemovedWholeIncludingItsListsAndTransformAndUndoPutsEverythingBack()
    {
        var dead = PatchedMachineProduct();
        var before = sandbox.Dump();
        var pc = new FakePc { Patches = [dead] };
        var finding = Assert.Single(InstallRepair.Scan(pc).Findings);
        var ops = new FakeOps();
        var service = Service(pc, ops);

        var outcome = await service.FixAsync([finding], "Repaired");

        var result = Assert.Single(outcome.Results!);
        Assert.Equal(RepairStatus.Fixed, result.Status);
        Assert.Contains("name the update", result.Summary);
        // Nothing names the update any more, in any key, value name or value, yet the other update's entries stay exactly as they were.
        Assert.Empty(sandbox.Mentions(PatchPacked));
        Assert.Equal([OtherPatch], ValueLines($@"{BrokenPython.UserData(MachineSid)}\Products\{Packed}\Patches", "AllPatches"));
        Assert.Equal([OtherPatch], ValueLines($@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches", "Patches"));
        using (var key = sandbox.Open($@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches")) Assert.Equal(":SP2.1", key.GetValue(OtherPatch));
        Assert.True(sandbox.Has($@"{BrokenPython.UserData(MachineSid)}\Products\{Packed}\InstallProperties"));

        var undo = await service.UndoAsync(outcome.Batch!);

        Assert.True(undo.Complete, string.Join(" ", undo.Problems));
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public async Task WhenTheLastEntryOfAListGoesTheValueAndTheEmptyKeyGoAndUndoBringsThemBack()
    {
        var data = BrokenPython.UserData(MachineSid);
        sandbox.Put($@"{data}\Products\{Packed}\InstallProperties", ("DisplayName", "Machine product"));
        sandbox.Put($@"{data}\Products\{Packed}\Patches\{PatchPacked}", ("State", 1));
        sandbox.Put($@"{data}\Products\{Packed}\Patches", ("AllPatches", new[] { PatchPacked }));
        sandbox.Put($@"{data}\Patches\{PatchPacked}", ("LocalPackage", @"C:\Windows\Installer\gone.msp"));
        var before = sandbox.Dump();
        var dead = new DeadPatch(PatchPacked, @"C:\Windows\Installer\gone.msp", ["Machine product"], [$@"{data}\Products\{Packed}\Patches\{PatchPacked}", $@"{data}\Patches\{PatchPacked}"], false, null, [new($@"{data}\Products\{Packed}\Patches", "AllPatches")]);
        var pc = new FakePc { Patches = [dead] };
        var service = Service(pc, new FakeOps());

        var outcome = await service.FixAsync([Assert.Single(InstallRepair.Scan(pc).Findings)], "Repaired");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        Assert.False(sandbox.Has($@"{data}\Products\{Packed}\Patches"));
        Assert.True((await service.UndoAsync(outcome.Batch!)).Complete);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public async Task IfAnyPartOfADeadUpdatesRegistrationCannotBeRemovedEverythingIsPutBack()
    {
        var dead = PatchedMachineProduct();
        var before = sandbox.Dump();
        var pc = new FakePc { Patches = [dead] };
        // The list in the second place fails, after the keys, the transform and the first list have already gone.
        var machine = new FlakyEditor(sandbox.Elevated()) { FailMultiString = path => path.Contains(@"\Classes\Installer\Products\", StringComparison.OrdinalIgnoreCase) };

        var outcome = await Service(pc, new FakeOps(), machine: machine).FixAsync([Assert.Single(InstallRepair.Scan(pc).Findings)], "Repaired");

        Assert.Equal(RepairStatus.NotFixed, Assert.Single(outcome.Results!).Status);
        Assert.Null(outcome.Batch);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public async Task OnlyThePatchesOwnFileBeingPutBackLeavesTheRegistrationAlone()
    {
        var dead = PatchedMachineProduct();
        var before = sandbox.Dump();
        var pc = new FakePc { Patches = [dead] };
        var ops = new FakeOps { PatchCandidates = [@"C:\dl\fix.msp"], PatchCodes = { [@"C:\dl\fix.msp"] = InstallRepair.Unpack(PatchPacked) }, OnRestorePatch = () => pc.Files.Add(dead.File) };

        var outcome = await Service(pc, ops).FixAsync([Assert.Single(InstallRepair.Scan(pc).Findings)], "Repaired");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        Assert.Contains("Nothing was removed from the registry", outcome.Results![0].Summary);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public void RemovingOneEntryOfAListKeepsTheOthersExactlyAndUndoRestoresTheRawValue()
    {
        var path = $@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches";
        sandbox.Put(path, ("Patches", new[] { OtherPatch, PatchPacked.ToLowerInvariant(), "Third" }));
        var before = sandbox.Dump();
        var editor = sandbox.Elevated();

        var copy = editor.RemoveMultiStringItem(path, "Patches", PatchPacked)!;

        Assert.Equal([OtherPatch, "Third"], ValueLines(path, "Patches"));
        Assert.True(copy.ValuesOnly);
        Assert.NotNull(copy.Sddl);
        Assert.Null(editor.RemoveMultiStringItem(path, "Patches", PatchPacked));
        // A value that may be changed but is not there, or is not a list, is not an error either.
        Assert.Null(editor.RemoveMultiStringItem(path, OtherPatch, PatchPacked));
        editor.Restore(copy);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public void AListValueWithOnlyTheOneEntryIsRemovedWithItsEmptyKeyAndPutBackWithTheKey()
    {
        var path = $@"{BrokenPython.UserData(MachineSid)}\Products\{Packed}\Patches";
        sandbox.Put(path, ("AllPatches", new[] { PatchPacked }));
        sandbox.Put($@"{BrokenPython.UserData(MachineSid)}\Products\{Packed}\InstallProperties", ("DisplayName", "x"));
        var before = sandbox.Dump();
        var editor = sandbox.Elevated();

        var copy = editor.RemoveMultiStringItem(path, "AllPatches", PatchPacked)!;

        Assert.False(sandbox.Has(path));
        editor.Restore(copy);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public void ARemovalFromAListInAKeyThatForbidsItIsDoneWithBorrowedRightsAndLeavesThePermissionsAsTheyWere()
    {
        var path = $@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches";
        sandbox.Put(path, ("Patches", new[] { OtherPatch, PatchPacked }));
        sandbox.Lock(path);
        var permissions = sandbox.Sddl(path);
        var editor = sandbox.Elevated();

        var copy = editor.RemoveMultiStringItem(path, "Patches", PatchPacked)!;

        Assert.Equal([OtherPatch], ValueLines(path, "Patches"));
        Assert.Equal(permissions, sandbox.Sddl(path));
        Assert.NotNull(copy.Sddl);
    }

    [Fact]
    public void OnlyTheValuesAnUpdateLeavesBehindMayBeChangedAndOnlyInTheKeysItLeavesThemIn()
    {
        var editor = RegistryRepair.Elevated(RepairSandbox.Sid);
        var userData = $@"{BrokenPython.UserData(MachineSid)}\Products\{Packed}\Patches";
        var classes = $@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches";
        var managed = $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Managed\{RepairSandbox.Sid}\Installer\Products\{Packed}\Patches";
        var perUser = $@"HKCU\SOFTWARE\Microsoft\Installer\Products\{Packed}\Patches";

        Assert.True(editor.IsValueAllowed(userData, "AllPatches"));
        Assert.True(editor.IsValueAllowed(classes, "Patches"));
        Assert.True(editor.IsValueAllowed(classes, PatchPacked));
        Assert.True(editor.IsValueAllowed(managed, "Patches"));
        Assert.True(editor.IsValueAllowed(perUser, PatchPacked));
        Assert.True(editor.IsValueAllowed($@"HKCU\SOFTWARE\Classes\Installer\Products\{Packed}\Patches", "Patches"));
        // Not the other list in the other place, not a value of any other name, not the product's own key, not another account's hive.
        Assert.False(editor.IsValueAllowed(userData, "Patches"));
        Assert.False(editor.IsValueAllowed(classes, "AllPatches"));
        Assert.False(editor.IsValueAllowed(classes, "Anything"));
        Assert.False(editor.IsValueAllowed($@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}", "Patches"));
        Assert.False(editor.IsValueAllowed($@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches\{PatchPacked}", "Patches"));
        Assert.False(editor.IsValueAllowed($@"HKU\S-1-5-21-1-2-3-9\SOFTWARE\Microsoft\Installer\Products\{Packed}\Patches", "Patches"));
        Assert.Throws<InvalidOperationException>(() => editor.RemoveMultiStringItem(classes, "Anything", PatchPacked));
        // An alternative of a rule is whole: a longer name that merely starts like one is not allowed.
        Assert.True(editor.IsValueAllowed(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X", "UninstallString"));
        Assert.False(editor.IsValueAllowed(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X", "UninstallStringExtra"));
        Assert.False(editor.IsValueAllowed(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X", "NotQuietUninstallString"));
    }

    [Fact]
    public void ACopyOfValuesFromASharedKeyMayBePutBackWithoutTheKeyBeingRemovable()
    {
        var editor = RegistryRepair.Elevated(RepairSandbox.Sid);
        var classes = $@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}\Patches";
        var values = new KeyBackup(classes, [new("Patches", "MultiString", RawType: 7, Bytes: [0, 0])], [], null, ValuesOnly: true);

        Assert.False(editor.IsAllowed(classes));
        Assert.True(editor.CanRestore(values));
        Assert.False(editor.CanRestore(values with { ValuesOnly = false }));
        Assert.False(editor.CanRestore(values with { Values = [new("Other", "String", Text: "x")] }));
        Assert.False(editor.CanRestore(values with { Children = [new(classes + @"\Child", [], [])] }));
        Assert.Throws<InvalidOperationException>(() => editor.Restore(values with { ValuesOnly = false }));
    }

    // ================================================================ 3. An undo that can be tried again

    private sealed class KeyStore : IKeyEditor
    {
        public Dictionary<string, KeyBackup> Keys = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, bool> FailRestore = _ => false;
        public bool IsAllowed(string path) => path.StartsWith(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\", StringComparison.OrdinalIgnoreCase);
        public bool Exists(string path) => Keys.ContainsKey(path);
        public KeyBackup? Snapshot(string path) => Keys.GetValueOrDefault(path);
        public KeyBackup? Delete(string path) => Keys.Remove(path, out var key) ? key : null;
        public KeyBackup? DeleteValue(string path, string name) => null;
        public KeyBackup? SetText(string path, string name, string value) => null;
        public KeyBackup? RemoveMultiStringItem(string path, string name, string item) => new(path, [], [], ValuesOnly: true);
        public void Restore(KeyBackup backup) { if (FailRestore(backup.Path)) throw new IOException("Windows said no."); Keys[backup.Path] = backup; }
        public FootprintPlan Footprint(FootprintRequest request) => FootprintPlan.Empty;
    }

    private sealed class Shortcuts : IShortcutEditor
    {
        public List<ShortcutBackup> Restored = [];
        public IReadOnlyList<ShortcutBackup> RemoveShortcut(string path) => [new(path, Convert.ToBase64String("real shortcut"u8.ToArray()))];
        public void RestoreShortcut(ShortcutBackup backup) => Restored.Add(backup);
    }

    private sealed class HelperOps : IElevatedOps
    {
        public Func<string, MsiProduct, CancellationToken, RunResult> OnReinstall = (_, _, _) => new(0, "");
        public bool Enabled, EndResult = true, EnableResult = true;
        public List<int> Ended = [];
        public List<(string Installer, string Code, string Target)> MsiRestores = [];
        public RunResult Reinstall(string msiPath, MsiProduct product, CancellationToken cancellationToken = default) => OnReinstall(msiPath, product, cancellationToken);
        public bool StopInstallerService() => true;
        public RunResult RestoreBundleCopy(string exePath, string programName, string publisher, string targetPath) => new(0, "");
        public bool RemoveCopy(string path) => true;
        public RunResult RestorePatchCopy(string mspPath, string patchCode, string targetPath) => new(0, "");
        public RunResult RestoreMsiCopy(string msiPath, MsiProduct product, string targetPath) { MsiRestores.Add((msiPath, product.Code, targetPath)); return new(0, ""); }
        public bool EnableInstallerService() { Enabled = true; return EnableResult; }
        public bool EndInstallerProcess(int id) { Ended.Add(id); return EndResult; }
    }

    private RepairSession Session(IKeyEditor editor, IElevatedOps? ops = null, IShortcutEditor? links = null) =>
        new(pipe => RepairHost.RunAsync([RepairHost.Command, pipe], _ => editor, _ => ops ?? new HelperOps(), () => true, TimeSpan.FromSeconds(30), links, null, vault));

    private const string KeyA = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\A", KeyB = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\B";

    [Fact]
    public async Task AnUndoThatFailsPartWayCanBeTriedAgainBecauseTheHelperStillHasEveryCopyAndLetsThemGoWhenItIsWhole()
    {
        var store = new KeyStore { Keys = { [KeyA] = new(KeyA, [new("DisplayName", "String", Text: "A")], []), [KeyB] = new(KeyB, [new("DisplayName", "String", Text: "B")], []) } };
        using var session = Session(store);
        await session.OpenAsync();
        var copyA = session.Delete(KeyA)!;
        var copyB = session.Delete(KeyB)!;
        var batch = new RepairBatch("20260101-000000-000", DateTimeOffset.Now, "Repaired", [copyA, copyB]);
        var service = new RepairService(new FakePc(), new KeyStore(), session, _ => Task.CompletedTask, () => { }, history, elevated: session);
        // An undo goes through the keys last removed first: B comes back, then A fails, and B is taken out again.
        store.FailRestore = path => path == KeyA;

        var first = await service.UndoAsync(batch);

        Assert.False(first.Complete);
        Assert.Empty(store.Keys);
        Assert.NotNull(vault.Take<KeyBackup>(copyA.Token));
        Assert.NotNull(vault.Take<KeyBackup>(copyB.Token));

        store.FailRestore = _ => false;
        var second = await service.UndoAsync(batch);

        Assert.True(second.Complete, string.Join(" ", second.Problems));
        Assert.Contains(KeyA, store.Keys.Keys);
        Assert.Contains(KeyB, store.Keys.Keys);
        Assert.Null(vault.Take<KeyBackup>(copyA.Token));
        Assert.Null(vault.Take<KeyBackup>(copyB.Token));
    }

    [Fact]
    public async Task AShortcutCopyStaysUsableAfterAPutBackUntilTheAppSaysTheUndoIsWhole()
    {
        var links = new Shortcuts();
        using var session = Session(new KeyStore(), links: links);
        await session.OpenAsync();
        var copy = Assert.Single(session.RemoveShortcut(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Gone\Gone.lnk"));

        session.RestoreShortcut(copy);
        session.RestoreShortcut(copy);
        Assert.Equal(2, links.Restored.Count);
        // Only what the helper itself gave out names anything to let go; the rest of a list is ignored.
        session.ForgetCopies([@"..\..\Windows\evil", "not a token", copy.Token!]);

        Assert.Throws<IOException>(() => session.RestoreShortcut(copy));
        Assert.Equal(2, links.Restored.Count);
        session.ForgetCopies([]);
    }

    // ================================================================ 4 and 7. Long summary values and package codes

    private static string Braced(char fill) => "{" + new string(fill, 8) + "-" + new string(fill, 4) + "-" + new string(fill, 4) + "-" + new string(fill, 4) + "-" + new string(fill, 12) + "}";

    /// <summary>A real installer file with the given product code and summary revision, written through Windows Installer's own automation.</summary>
    private static void BuildPackage(string path, string productCode, string? revision, string? productName = null)
    {
        var type = Type.GetTypeFromProgID("WindowsInstaller.Installer")!;
        var installer = Activator.CreateInstance(type)!;
        var db = type.InvokeMember("OpenDatabase", BindingFlags.InvokeMethod, null, installer, [path, 4])!;
        var dbType = db.GetType();
        void Exec(string sql)
        {
            var view = dbType.InvokeMember("OpenView", BindingFlags.InvokeMethod, null, db, [sql])!;
            try
            {
                view.GetType().InvokeMember("Execute", BindingFlags.InvokeMethod, null, view, null);
                view.GetType().InvokeMember("Close", BindingFlags.InvokeMethod, null, view, null);
            }
            finally { Marshal.FinalReleaseComObject(view); }
        }
        Exec("CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) NOT NULL PRIMARY KEY `Property`)");
        Exec($"INSERT INTO `Property` (`Property`, `Value`) VALUES ('ProductCode', '{productCode}')");
        if (productName is not null) Exec($"INSERT INTO `Property` (`Property`, `Value`) VALUES ('ProductName', '{productName}')");
        if (revision is not null)
        {
            var summary = dbType.InvokeMember("SummaryInformation", BindingFlags.GetProperty, null, db, [20])!;
            summary.GetType().InvokeMember("Property", BindingFlags.SetProperty, null, summary, [9, revision]);
            summary.GetType().InvokeMember("Persist", BindingFlags.InvokeMethod, null, summary, null);
            Marshal.FinalReleaseComObject(summary);
        }
        dbType.InvokeMember("Commit", BindingFlags.InvokeMethod, null, db, null);
        Marshal.FinalReleaseComObject(db);
        Marshal.FinalReleaseComObject(installer);
    }

    private string Package(string name, string productCode, string? revision, string? productName = null)
    {
        var path = Path.Combine(root, name);
        BuildPackage(path, productCode, revision, productName);
        return path;
    }

    [Fact]
    public void ACumulativeUpdatesCodeListIsReadWithOnlyItsOwnCodeReturnedUppercased()
    {
        // Four codes are longer than the 128 characters the first read allows: the call is made again with room for them.
        var own = "{abcdef01-2345-6789-abcd-ef0123456789}";
        var path = Package("cumulative.msp", Braced('1'), own + Braced('2') + Braced('3') + Braced('4'));

        Assert.True(new FileInfo(path).Length >= 512);
        Assert.Equal(own.ToUpperInvariant(), PackageHealth.ReadPatchCode(path));
        Assert.Equal(own.ToUpperInvariant(), new WindowsInstallerOps().ReadPatchCode(path));
    }

    [Fact]
    public void ASummaryThatDoesNotStartWithACodeIsNotAnUpdateCode()
    {
        var path = Package("odd.msp", Braced('1'), "patch " + Braced('2'));

        Assert.Null(PackageHealth.ReadPatchCode(path));
        Assert.Null(new WindowsInstallerOps().ReadPatchCode(path));
    }

    [Fact]
    public void AValueLongerThanTheFirstBufferIsReadInFullWhenAPackageIsRead()
    {
        var longName = new string('n', 400);
        var path = Package("long.msi", Code, Braced('7') + Braced('8') + Braced('9') + Braced('A'), longName);

        var info = new WindowsInstallerOps().ReadPackage(path)!;

        Assert.Equal(Code, info.ProductCode);
        Assert.Equal(longName, info.Name);
        Assert.Equal(Braced('7') + Braced('8') + Braced('9') + Braced('A'), info.PackageCode);
    }

    [Fact]
    public void ASavedInstallerOfAnotherBuildOfTheSameProgramIsDamagedAndTheRightOneIsNot()
    {
        var path = Package("saved.msi", Code, Braced('5'));

        Assert.False(PackageHealth.InstallerDamaged(path, Code));
        Assert.False(PackageHealth.InstallerDamaged(path, Code, Braced('5')));
        Assert.False(PackageHealth.InstallerDamaged(path, Code, Braced('5').ToLowerInvariant()));
        Assert.True(PackageHealth.InstallerDamaged(path, Code, Braced('6')));
        Assert.False(PackageHealth.InstallerDamaged(path, Code, ""));
        Assert.True(PackageHealth.InstallerDamaged(path, BrokenPython.Other, Braced('5')));
        // A package that does not say its own code is not called another build's.
        Assert.False(PackageHealth.InstallerDamaged(Package("silent.msi", Code, null), Code, Braced('6')));
    }

    // ================================================================ 5. Repairing from the saved copy

    private const string Saved = @"C:\Windows\Installer\a.msi", Original = @"C:\Downloads\App.msi";

    [Fact]
    public void ARepairFromTheSavedCopyReinstallsFilesThatAreEqualInVersionToo()
    {
        // "o" repairs only what is older: a file damaged without its version changing is answered with 0 and never put back; "e" puts it back.
        Assert.Equal("/femus", WindowsInstallerOps.SavedCopyFlags);
        Assert.Equal("/fvemus", WindowsInstallerOps.SourceFlags);
    }

    [Theory]
    [InlineData(1612)]
    [InlineData(1635)]
    [InlineData(1636)]
    [InlineData(1706)]
    [InlineData(1714)]
    public async Task AnInstallerAskingForTheOriginalSendsTheRepairLookingForItEvenWhenItsLogCannotBeRead(int exit)
    {
        var product = new MsiProduct(Code, "User", RepairSandbox.Sid, "App", Saved);
        var pc = new FakePc { Files = { Saved }, Msi = [product] };
        var ops = new FakeOps { Output = @"Log: C:\none\such.log", Candidates = [Original] };
        ops.Exits.Enqueue(exit);
        ops.Packages[Original] = new(Code, "", "1", "App");

        var result = await Service(pc, ops).RepairProgramAsync(product, "App");

        Assert.Equal(RepairStatus.Fixed, result.Status);
        Assert.Equal([Saved, Original], ops.Reinstalled);
    }

    [Fact]
    public async Task AFileTheRepairPutBackIsKeptForUndoAndTheRepairItselfLeavesNothingElseToUndo()
    {
        var product = new MsiProduct(Code, "Machine", "", "App", Saved);
        var dead = new DeadPatch(PatchPacked, @"C:\Windows\Installer\gone.msp", ["App"], [$@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\{MachineSid}\Products\{Packed}\Patches\{PatchPacked}"]);
        var pc = new FakePc { Files = { Saved }, Msi = [product], Patches = [dead] };
        var ops = new FakeOps { PatchCandidates = [@"C:\dl\fix.msp"], PatchCodes = { [@"C:\dl\fix.msp"] = InstallRepair.Unpack(PatchPacked) }, OnRestorePatch = () => pc.Files.Add(dead.File) };

        var result = await Service(pc, ops).RepairProgramAsync(product, "App");

        Assert.Equal(RepairStatus.Fixed, result.Status);
        var batch = Assert.IsType<RepairBatch>(history.Latest());
        Assert.Equal("Repaired App", batch.Title);
        Assert.Equal([dead.File], batch.PutBack);
        Assert.Empty(batch.Keys);
    }

    [Fact]
    public async Task ARepairThatChangedNothingLeavesNoUndoEntry()
    {
        var product = new MsiProduct(Code, "User", RepairSandbox.Sid, "App", Saved);

        await Service(new FakePc { Files = { Saved } }, new FakeOps()).RepairProgramAsync(product, "App");

        Assert.Null(history.Latest());
    }

    // ================================================================ 6. Uninstallers that are there but broken

    [Fact]
    public void AnUninstallerThatIsEmptyIsDamagedAndOneThatCannotBeReadRightNowIsNot()
    {
        var system = new WindowsInstallSystem();
        var empty = Path.Combine(root, "empty.exe");
        var shortFile = Path.Combine(root, "short.exe");
        var notExecutable = Path.Combine(root, "text.exe");
        var good = Path.Combine(root, "good.exe");
        var locked = Path.Combine(root, "locked.exe");
        File.WriteAllBytes(empty, []);
        File.WriteAllBytes(shortFile, [.. "MZ"u8, .. new byte[61]]);
        File.WriteAllBytes(notExecutable, [.. "This is not a program at all, it is only text that is long enough to pass for one."u8]);
        File.WriteAllBytes(good, [.. "MZ"u8, .. new byte[200]]);
        File.WriteAllBytes(locked, []);

        Assert.True(system.UninstallerDamaged(empty));
        Assert.True(system.UninstallerDamaged(shortFile));
        Assert.True(system.UninstallerDamaged(notExecutable));
        Assert.False(system.UninstallerDamaged(good));
        Assert.False(system.UninstallerDamaged(Path.Combine(root, "gone.exe")));
        Assert.False(system.UninstallerDamaged(Path.Combine(root, "readme.txt")));
        // A file another program holds open exclusively cannot be read right now, which is not the same as being broken.
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.False(system.UninstallerDamaged(locked));
        Assert.True(system.UninstallerDamaged(locked));
    }

    [Fact]
    public void AnInstallerFileThatIsNotACompoundFileIsADamagedUninstallerAndAnInnoDataFileUnderSixtyFourBytesIsDamaged()
    {
        var system = new WindowsInstallSystem();
        var bad = Path.Combine(root, "bad.msi");
        File.WriteAllBytes(bad, new byte[1024]);
        var data = Path.Combine(root, "unins000.dat");
        File.WriteAllBytes(data, new byte[10]);

        Assert.True(system.UninstallerDamaged(bad));
        Assert.False(system.UninstallerDamaged(Package("fine.msi", Code, null)));
        Assert.True(system.InnoDataDamaged(data));
        File.WriteAllBytes(data, new byte[64]);
        Assert.False(system.InnoDataDamaged(data));
        Assert.False(system.InnoDataDamaged(Path.Combine(root, "none.dat")));
    }

    private static UninstallEntry Plain(string name, string command, string location = @"C:\Games\Ghost", string key = "Ghost_is1", string bundle = "") =>
        new(Uninstall + key, name, "1.0", "Maker", command, "", location, "", false, false, false, false, bundle);

    [Fact]
    public void AnUninstallerFileThatIsEmptyIsReportedWithItsOwnReasonAndItsProgramIsCalledStillThere()
    {
        var pc = new FakePc { Programs = [Plain("Ghost", @"""C:\Games\Ghost\uninstall.exe"" /S")] };
        pc.Files.Add(@"C:\Games\Ghost\uninstall.exe");
        Assert.Empty(InstallRepair.Scan(pc, shortcuts: false).Findings);

        pc.BadUninstallers.Add(@"C:\Games\Ghost\uninstall.exe");
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);

        Assert.Contains("Its uninstaller file is empty or damaged", finding.Detail);
        Assert.True(finding.Alive);
        Assert.Equal(RepairLevel.Review, finding.Level);
        Assert.False(InstallRepair.HasUninstaller(pc, pc.Programs[0]));
    }

    [Fact]
    public void AnInnoDataFileThatIsEmptyIsReportedLikeOneThatIsGone()
    {
        var pc = new FakePc { Programs = [Plain("Ghost", @"""C:\Games\Ghost\unins000.exe""")] };
        pc.Files.UnionWith([@"C:\Games\Ghost\unins000.exe", @"C:\Games\Ghost\unins000.dat"]);
        Assert.Empty(InstallRepair.Scan(pc, shortcuts: false).Findings);

        pc.BadInnoData.Add(@"C:\Games\Ghost\unins000.dat");
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);

        Assert.Contains("unins000.dat", finding.Detail);
        Assert.Contains("empty or damaged", finding.Detail);
        Assert.False(InstallRepair.HasUninstaller(pc, pc.Programs[0]));
    }

    [Fact]
    public async Task AnEmptyCachedSetupOfABundleIsReplacedFromAFolderThePersonChose()
    {
        const string setup = @"C:\ProgramData\Package Cache\{7A1B3C5D-1111-4222-8333-444455556666}\app-setup.exe";
        var key = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{7A1B3C5D-1111-4222-8333-444455556666}";
        sandbox.Put(key, ("DisplayName", "App Bundle"));
        var entry = new UninstallEntry(key, "App Bundle", "1.0", "Maker", $"\"{setup}\" /uninstall", "", "", "", false, false, false, false, "{7A1B3C5D-1111-4222-8333-444455556666}");
        var pc = new FakePc { Programs = [entry], Files = { setup }, BadUninstallers = { setup } };
        var ops = new FakeOps { OnRepairBundle = () => pc.BadUninstallers.Remove(setup) };
        ops.Folders[@"C:\dl"] = [@"C:\dl\app-setup.exe"];
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);
        Assert.Equal(RepairKind.BundleRecord, finding.Kind);
        Assert.Contains("empty or damaged", finding.Detail);

        var outcome = await Service(pc, ops).FixAsync([finding], "Repaired", options: new(Folders: [@"C:\dl"]));

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        Assert.Equal([@"C:\dl\app-setup.exe"], ops.Repaired);
        Assert.Equal([setup], outcome.Batch!.PutBack);
    }

    // ================================================================ 9. Other makers' uninstallers

    [Theory]
    [InlineData("Uninstall T3 Code (Nightly).exe")]
    [InlineData("Uninstall Gemini.exe")]
    [InlineData("Uninstall WinSCP.exe")]
    [InlineData("uninst.exe")]
    [InlineData("uninstall.exe")]
    [InlineData("Uninstaller.exe")]
    [InlineData("unins000.exe")]
    public async Task AnUninstallerNamedTheWayInnoNsisAndElectronBuilderNameThemIsFound(string name)
    {
        var key = Uninstall + "Ghost_is1";
        sandbox.Put(key, ("DisplayName", "Ghost"), ("UninstallString", @"""C:\Games\Ghost\gone.exe"" /S"), ("InstallLocation", @"C:\Games\Ghost"));
        var found = $@"C:\Games\Ghost\{name}";
        var pc = new FakePc();
        pc.Live = () => { using var open = sandbox.Open(key); return [new(key, "Ghost", "1.0", "Maker", open.GetValue("UninstallString") as string ?? "", "", @"C:\Games\Ghost", "", false, false, false, false)]; };
        pc.Folders.Add(@"C:\Games\Ghost");
        pc.FolderFiles[@"C:\Games\Ghost"] = [@"C:\Games\Ghost\Ghost.exe", @"C:\Games\Ghost\Helper Setup.exe", found];
        pc.Files.UnionWith([found, Path.ChangeExtension(found, ".dat")]);
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);

        var outcome = await Service(pc, new FakeOps()).FixAsync([finding], "Repaired");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        using var after = sandbox.Open(key);
        Assert.Equal($"\"{found}\" /S", after.GetValue("UninstallString"));
    }

    [Fact]
    public async Task AnUninstallerThatIsEmptyOrAnInnoOneWithoutItsDataIsNeverChosen()
    {
        var key = Uninstall + "Ghost_is1";
        sandbox.Put(key, ("DisplayName", "Ghost"), ("UninstallString", @"""C:\Games\Ghost\gone.exe"" /S"), ("InstallLocation", @"C:\Games\Ghost"));
        var pc = new FakePc { BadUninstallers = { @"C:\Games\Ghost\Uninstall Ghost.exe" } };
        pc.Live = () => { using var open = sandbox.Open(key); return [new(key, "Ghost", "1.0", "Maker", open.GetValue("UninstallString") as string ?? "", "", @"C:\Games\Ghost", "", false, false, false, false)]; };
        pc.Folders.Add(@"C:\Games\Ghost");
        pc.FolderFiles[@"C:\Games\Ghost"] = [@"C:\Games\Ghost\Uninstall Ghost.exe", @"C:\Games\Ghost\unins000.exe", @"C:\Games\Ghost\unins001.exe", @"C:\Games\Ghost\unins002.exe"];
        // 000 has no data, 001 has an empty one, 002 has it; the empty electron-builder one is damaged itself.
        pc.Files.UnionWith([@"C:\Games\Ghost\Uninstall Ghost.exe", @"C:\Games\Ghost\unins000.exe", @"C:\Games\Ghost\unins001.exe", @"C:\Games\Ghost\unins001.dat", @"C:\Games\Ghost\unins002.exe", @"C:\Games\Ghost\unins002.dat"]);
        pc.BadInnoData.Add(@"C:\Games\Ghost\unins001.dat");
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);

        await Service(pc, new FakeOps()).FixAsync([finding], "Repaired");

        using var after = sandbox.Open(key);
        Assert.Equal(@"""C:\Games\Ghost\unins002.exe"" /S", after.GetValue("UninstallString"));
    }

    // ================================================================ 8. The saved installer put back directly

    private (FakePc Pc, MsiProduct Product) MachineProgram(string? saved = @"C:\Windows\Installer\gone.msi")
    {
        BrokenPython.Machine(sandbox);
        var product = new MsiProduct(Code, "Machine", "", "Machine product", saved, "Contoso");
        var pc = new FakePc { Msi = [product], Folders = { @"C:\Machine" } };
        pc.State = code => string.Equals(code, Code, StringComparison.OrdinalIgnoreCase) && sandbox.Has($@"HKLM\SOFTWARE\Classes\Installer\Products\{Packed}") ? 5 : InstallRepair.Unknown;
        pc.Programs = [new($@"HKLM\{BrokenPython.Cv}\Uninstall\{Code}", product.Name, "1", "Contoso", $"MsiExec.exe /X{Code}", "", @"C:\Machine", "", true, false, false, false)];
        return (pc, product);
    }

    private static FakeOps FailingRepairWith(string installer, int msiExit)
    {
        var ops = new FakeOps { Candidates = [installer], Registered = "{Y}", ExitCode = 1603, MsiExit = msiExit };
        ops.Packages[installer] = new(Code, "{Y}", "1", "core");
        return ops;
    }

    [Fact]
    public async Task WhenWindowsInstallerCannotFinishTheVerifiedInstallerIsPutBackAsTheSavedCopyInsteadOfRemovingTheRecord()
    {
        var (pc, product) = MachineProgram();
        var before = sandbox.Dump();
        var ops = FailingRepairWith(@"C:\cache\core.msi", 0);
        ops.OnRestoreMsi = () => pc.Files.Add(product.LocalPackage!);
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings, x => x.Footprint is { Kind: "product" });

        var outcome = await Service(pc, ops).FixAsync([finding], "Repaired");

        var result = Assert.Single(outcome.Results!);
        Assert.Equal(RepairStatus.Fixed, result.Status);
        Assert.Equal([$@"C:\cache\core.msi -> {product.LocalPackage}"], ops.MsiRestores);
        Assert.Contains("directly", string.Join(" ", result.Steps));
        // The record was not removed; the file that was put back is what Undo takes out again.
        RepairSandbox.AssertSame(before, sandbox.Dump());
        Assert.Equal([product.LocalPackage!], outcome.Batch!.PutBack);
        Assert.Empty(outcome.Batch.Keys);
    }

    [Fact]
    public async Task WhenTheInstallerCannotBePutBackEitherTheRecordIsRemovedAsBefore()
    {
        var (pc, _) = MachineProgram();
        var ops = FailingRepairWith(@"C:\cache\core.msi", 87);
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings, x => x.Footprint is { Kind: "product" });

        var outcome = await Service(pc, ops).FixAsync([finding], "Repaired");

        Assert.Single(ops.MsiRestores);
        Assert.Contains("Could not put the installer file back", string.Join(" ", outcome.Results![0].Steps));
        Assert.Empty(sandbox.Mentions(Packed, Code));
    }

    private static RepairFinding RecordOf(MsiProduct product) =>
        new($"record:{product.Code}", RepairKind.InstallerRecord, product.Name, "", product.Code, RepairLevel.Review, InstallRepair.RecordKeys(product), Footprint: new("product", product.Code, product.Context, product.Sid), Product: product, Alive: true);

    [Fact]
    public async Task ASavedCopyThatIsThereAndUsableIsNeverReplaced()
    {
        var (pc, product) = MachineProgram();
        pc.Files.Add(product.LocalPackage!);
        var ops = FailingRepairWith(@"C:\cache\core.msi", 0);

        await Service(pc, ops).FixAsync([RecordOf(product)], "Repaired");

        Assert.Single(ops.Reinstalled);
        Assert.Empty(ops.MsiRestores);
    }

    [Fact]
    public async Task ASavedCopyThatIsDamagedIsReplacedButOneThatLivesOutsideTheInstallerCacheIsNeverTried()
    {
        var (pc, product) = MachineProgram();
        pc.Files.Add(product.LocalPackage!);
        pc.DamagedCopies.Add(Code);
        var ops = FailingRepairWith(@"C:\cache\core.msi", 0);
        ops.OnRestoreMsi = () => pc.DamagedCopies.Remove(Code);

        var fixedIt = await Service(pc, ops).FixAsync([RecordOf(product)], "Repaired");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(fixedIt.Results!).Status);
        Assert.Single(ops.MsiRestores);

        var (elsewhere, other) = MachineProgram(@"C:\Users\x\core.msi");
        var refused = FailingRepairWith(@"C:\cache\core.msi", 0);

        await Service(elsewhere, refused).FixAsync([RecordOf(other)], "Repaired");

        Assert.Empty(refused.MsiRestores);
    }

    [Fact]
    public async Task TheHelperPassesARestoreOfTheSavedInstallerOnToItsOwnChecksOnly()
    {
        var ops = new HelperOps();
        using var session = Session(new KeyStore(), ops);
        await session.OpenAsync();

        var result = session.RestoreMsiCopy(@"C:\dl\core.msi", new MsiProduct(Code, "Machine", "", "x", @"C:\Windows\Installer\1.msi"), @"C:\Windows\Installer\1.msi");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal((@"C:\dl\core.msi", Code, @"C:\Windows\Installer\1.msi"), Assert.Single(ops.MsiRestores));
    }

    private WindowsInstallerOps InstallerCache(string folder, bool elevated = false, Func<MsiProduct, string?>? record = null, string? registered = null) =>
        new(vault, [Path.Combine(root, "Package Cache")], elevated, null, record, _ => registered, folder);

    private MsiProduct ProductAt(string saved) => new(Code, "Machine", "", "App", saved, "Contoso");

    [Fact]
    public void TheSavedInstallerIsPutBackOnlyWhereItIsMissingOrDamagedAndNeverOverAUsableOne()
    {
        var cache = Path.Combine(root, "Installer");
        Directory.CreateDirectory(cache);
        var target = Path.Combine(cache, "1a2b3c.msi");
        var source = Package("source.msi", Code, Braced('5'));
        var ops = InstallerCache(cache, registered: Braced('5'));

        // Missing: put back, noted so an Undo may take it out again, and nothing is left staged.
        Assert.Equal(0, ops.RestoreMsiCopy(source, ProductAt(target), target).ExitCode);
        Assert.True(File.Exists(target));
        Assert.True(vault.WasStaged(target));
        Assert.False(File.Exists(target + ".tidywindow-new"));
        // Usable: left alone.
        var again = ops.RestoreMsiCopy(source, ProductAt(target), target);
        Assert.Equal(183, again.ExitCode);
        // Damaged (empty, read-only like Windows leaves it): replaced.
        File.WriteAllBytes(target, []);
        File.SetAttributes(target, FileAttributes.ReadOnly);
        Assert.Equal(0, ops.RestoreMsiCopy(source, ProductAt(target), target).ExitCode);
        Assert.False(PackageHealth.InstallerDamaged(target, Code, Braced('5')));
        // Taking it out again leaves the folder.
        Assert.True(ops.RemoveCopy(target));
        Assert.False(File.Exists(target));
        Assert.True(Directory.Exists(cache));
    }

    [Fact]
    public void TheSavedInstallerOfAnotherProgramOrAnotherBuildOrAFileThatIsNotOneIsRefused()
    {
        var cache = Path.Combine(root, "Installer");
        Directory.CreateDirectory(cache);
        var target = Path.Combine(cache, "1a2b3c.msi");
        var ops = InstallerCache(cache, registered: Braced('5'));
        var product = ProductAt(target);

        Assert.Equal(87, ops.RestoreMsiCopy(Package("other.msi", BrokenPython.Other, Braced('5')), product, target).ExitCode);
        Assert.Equal(87, ops.RestoreMsiCopy(Package("build.msi", Code, Braced('6')), product, target).ExitCode);
        Assert.Equal(87, ops.RestoreMsiCopy(Path.Combine(root, "readme.txt"), product, target).ExitCode);
        Assert.Equal(87, ops.RestoreMsiCopy(Package("source.msi", Code, Braced('5')) + ".gone", product, target).ExitCode);
        Assert.False(File.Exists(target));
    }

    [Theory]
    [InlineData(@"Installer\..\evil.msi")]
    [InlineData(@"Installer\sub\core.msi")]
    [InlineData(@"Elsewhere\core.msi")]
    [InlineData(@"Installer\core.exe")]
    [InlineData(@"Installer\core.msp")]
    public void ATargetThatIsNotAnInstallerDirectlyInTheInstallerFolderIsRefusedWhateverItIsCalled(string relative)
    {
        var cache = Path.Combine(root, "Installer");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(Path.Combine(root, "Elsewhere"));
        Directory.CreateDirectory(Path.Combine(cache, "sub"));
        var target = Path.Combine(root, relative);
        var ops = InstallerCache(cache, registered: Braced('5'));

        var result = ops.RestoreMsiCopy(Package("source.msi", Code, Braced('5')), ProductAt(target), target);

        Assert.Equal(87, result.ExitCode);
        Assert.False(File.Exists(Path.GetFullPath(target)));
        Assert.Null(ops.InstallerCacheMsi(target));
        Assert.False(ops.RemoveCopy(target));
    }

    [Fact]
    public void TheSavedInstallerIsNeverWrittenThroughALink()
    {
        var cache = Path.Combine(root, "Installer");
        var elsewhere = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(elsewhere);
        var real = Path.Combine(elsewhere, "real.msi");
        File.WriteAllBytes(real, []);
        var link = Path.Combine(cache, "link.msi");
        try { File.CreateSymbolicLink(link, real); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var ops = InstallerCache(cache, registered: Braced('5'));

        var result = ops.RestoreMsiCopy(Package("source.msi", Code, Braced('5')), ProductAt(link), link);

        Assert.Equal(87, result.ExitCode);
        Assert.Empty(File.ReadAllBytes(real));
    }

    [Fact]
    public void WithAdministratorRightsTheHelperPutsTheSavedInstallerOnlyWhereWindowsInstallersOwnRecordSaysAndOnlyWhenItIsSigned()
    {
        var cache = Path.Combine(root, "Installer");
        Directory.CreateDirectory(cache);
        var target = Path.Combine(cache, "1a2b3c.msi");
        var other = Path.Combine(cache, "other.msi");
        var source = Package("source.msi", Code, Braced('5'));
        var product = ProductAt(target);

        // The record names another file: whatever the request asks, it is not the place for this program.
        Assert.Equal(87, InstallerCache(cache, elevated: true, record: _ => other, registered: Braced('5')).RestoreMsiCopy(source, product, target).ExitCode);
        Assert.Equal(87, InstallerCache(cache, elevated: true, record: _ => null, registered: Braced('5')).RestoreMsiCopy(source, product, target).ExitCode);
        // The record agrees, but the file sits where an ordinary program could have written it and carries no signature of the program's publisher.
        var unsigned = InstallerCache(cache, elevated: true, record: _ => target, registered: Braced('5')).RestoreMsiCopy(source, product, target);
        Assert.Equal(87, unsigned.ExitCode);
        Assert.Contains("not signed", unsigned.Output);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".tidywindow-new"));
    }

    // ================================================================ 10. A disabled installer service

    [Fact]
    public void ADisabledInstallerServiceIsFoundAsARecommendedFindingThatNeedsAdministratorRights()
    {
        var pc = new FakePc { ServiceDisabled = true };

        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);

        Assert.Equal("service-disabled", finding.Id);
        Assert.Equal(RepairKind.InstallerService, finding.Kind);
        Assert.Equal(RepairLevel.Recommended, finding.Level);
        Assert.True(finding.ServiceDisabled);
        Assert.True(finding.NeedsAdmin);
        Assert.True(finding.CanFix);
        Assert.Contains("1719", finding.Detail);
        Assert.Empty(InstallRepair.Scan(new FakePc(), shortcuts: false).Findings);
    }

    [Fact]
    public async Task TheHelperSetsTheServiceBackToStartWhenNeededAndTheResultSaysWhenItCouldNot()
    {
        var pc = new FakePc { ServiceDisabled = true };
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);
        var ops = new FakeOps();
        var unlocks = new[] { 0 };

        var fixedIt = await Service(pc, ops, unlocks: unlocks).FixAsync([finding], "Repaired");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(fixedIt.Results!).Status);
        Assert.True(ops.ServiceEnabled);
        Assert.Equal(1, unlocks[0]);

        var refused = await Service(pc, new FakeOps { EnableWorks = false }).FixAsync([finding], "Repaired");

        Assert.Equal(RepairStatus.NotFixed, Assert.Single(refused.Results!).Status);
        Assert.DoesNotContain("Set the Windows Installer service", string.Join(" ", refused.Results![0].Steps));
    }

    [Fact]
    public async Task TheHelperRunsTheServiceChangeAndTheProcessEndOnlyForTheirOwnRequests()
    {
        var ops = new HelperOps();
        using var session = Session(new KeyStore(), ops);
        await session.OpenAsync();

        Assert.True(session.EnableInstallerService());
        Assert.True(ops.Enabled);
        Assert.True(session.EndInstallerProcess(4321));
        ops.EndResult = false;
        Assert.False(session.EndInstallerProcess(99));
        Assert.Equal([4321, 99], ops.Ended);
    }

    [Fact]
    public void TheRealServiceStartTypeIsReadAndAProcessThatIsNotWindowsInstallerIsNeverEnded()
    {
        var start = WindowsInstallerOps.ServiceStart();

        Assert.True(start is null or >= 0 and <= 4);
        Assert.Equal(start == 4, new WindowsInstallSystem().InstallerServiceDisabled());
        var ops = new WindowsInstallerOps();
        Assert.False(ops.EndInstallerProcess(Environment.ProcessId));
        Assert.False(ops.EndInstallerProcess(int.MaxValue - 7));
    }

    // ================================================================ 11. A multi-package transaction

    [Fact]
    public void AnInstallTransactionFileThatIsHeldOpenOrWasJustWrittenMeansAnInstallIsStillRunningButAnOldOneDoesNot()
    {
        var file = Path.Combine(root, "inprogressinstallinfo.ipi");
        Assert.False(WindowsInstallerOps.InstallTransactionActive(file));

        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.True(WindowsInstallerOps.InstallTransactionActive(file));
        Assert.True(WindowsInstallerOps.InstallTransactionActive(file, DateTime.UtcNow + TimeSpan.FromMinutes(9)));
        Assert.False(WindowsInstallerOps.InstallTransactionActive(file, DateTime.UtcNow + TimeSpan.FromMinutes(11)));

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - TimeSpan.FromHours(3));
        Assert.False(WindowsInstallerOps.InstallTransactionActive(file));
        // Held open by the installer: a sharing violation, whatever the file's age.
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.True(WindowsInstallerOps.InstallTransactionActive(file));
        Assert.False(WindowsInstallerOps.InstallTransactionActive(file));
        Assert.EndsWith(@"Installer\inprogressinstallinfo.ipi", WindowsInstallerOps.TransactionFile, StringComparison.OrdinalIgnoreCase);
    }

    // ================================================================ 12. No prompt where none is needed

    private FakePc PerUserPython(bool machine = false)
    {
        BrokenPython.PerUser(sandbox);
        var pc = new FakePc();
        var arp = machine ? $@"HKLM\{BrokenPython.Cv}\Uninstall\{BrokenPython.Bundle}" : $@"HKCU\{BrokenPython.Cv}\Uninstall\{BrokenPython.Bundle}";
        if (machine) sandbox.Put(arp, ("DisplayName", "Python 3.13.9 (64-bit)"), ("BundleProviderKey", BrokenPython.Bundle));
        pc.Programs = [new(arp, "Python 3.13.9 (64-bit)", "3.13.9", "PSF", @"""C:\gone\python-3.13.9-amd64.exe"" /uninstall", "", "", "", false, false, false, false, BrokenPython.Bundle)];
        return pc;
    }

    [Fact]
    public async Task APerUserBundleIsRemovedWithoutThePermissionPromptAndUndoneWithoutOneToo()
    {
        var pc = PerUserPython();
        var before = sandbox.Dump();
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);
        var unlocks = new[] { 0 };
        Assert.False(finding.NeedsAdmin);
        var service = Service(pc, unlocks: unlocks);

        var outcome = await service.FixAsync([finding], "Removed");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        Assert.False(sandbox.Has(BrokenPython.Arp(BrokenPython.Bundle)));
        Assert.False(sandbox.Has($@"HKCU\SOFTWARE\Classes\Installer\Dependencies\{BrokenPython.Bundle}"));
        Assert.Equal(0, unlocks[0]);

        Assert.True((await service.UndoAsync(outcome.Batch!)).Complete);
        RepairSandbox.AssertSame(before, sandbox.Dump());
        Assert.Equal(0, unlocks[0]);
    }

    [Fact]
    public async Task AWindowsWideBundleStillAsksForPermission()
    {
        var pc = PerUserPython(machine: true);
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);
        Assert.True(finding.NeedsAdmin);
        var unlocks = new[] { 0 };

        await Service(pc, unlocks: unlocks).FixAsync([finding], "Removed");

        Assert.Equal(1, unlocks[0]);
    }

    [Fact]
    public async Task AKeyThatLocksThePerUserBundleOutHandsOverToTheHelper()
    {
        var pc = PerUserPython();
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);
        var handed = new[] { 0 };
        // This account is refused on a dependency record (it does not own the key, so it cannot take it over); the helper is not.
        var user = new FlakyEditor(sandbox.User()) { Failure = new UnauthorizedAccessException("denied"), FailDelete = path => path.Contains("Dependencies", StringComparison.OrdinalIgnoreCase) };

        var outcome = await Service(pc, user: user, unlocks: handed).FixAsync([finding], "Removed");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        Assert.False(sandbox.Has(BrokenPython.Arp(BrokenPython.Bundle)));
        Assert.Equal(1, handed[0]);
    }

    private (FakePc Pc, FakeOps Ops, RepairFinding Finding) AliveUserProgram(bool installerFound)
    {
        BrokenPython.PerUser(sandbox);
        var product = new MsiProduct(Code, "User", RepairSandbox.Sid, "Python 3.13.9 Core Interpreter (64-bit)", @"C:\Windows\Installer\1a2b3c.msi");
        var packed = Packed;
        var pc = new FakePc { Msi = [product], Folders = { @"C:\Python313" } };
        pc.State = c => c == Code && sandbox.Has($@"HKCU\SOFTWARE\Microsoft\Installer\Products\{packed}") ? 5 : -1;
        pc.Programs = [new(BrokenPython.Arp(Code), product.Name, "3.13.9", "PSF", $"MsiExec.exe /X{Code}", "", @"C:\Python313", "", true, false, false, false)];
        var ops = new FakeOps { Registered = "{Y}" };
        if (installerFound)
        {
            ops.Candidates = [Original];
            ops.Packages[Original] = new(Code, "{Y}", "3.13.9", "core");
            ops.OnReinstall = () => { pc.Msi = [product with { LocalPackage = @"C:\Windows\Installer\new.msi" }]; pc.Files.Add(@"C:\Windows\Installer\new.msi"); };
        }
        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings, x => x.Footprint is { Kind: "product" });
        return (pc, ops, finding);
    }

    [Fact]
    public async Task AnAlivePerUserProgramRepairedFromItsOwnInstallerNeverShowsThePrompt()
    {
        var (pc, ops, finding) = AliveUserProgram(installerFound: true);
        Assert.True(finding.Alive);
        Assert.True(finding.NeedsAdmin);
        var unlocks = new[] { 0 };

        var repaired = await Service(pc, ops, unlocks: unlocks).FixAsync([finding], "Repaired");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(repaired.Results!).Status);
        Assert.Equal(0, unlocks[0]);
    }

    [Fact]
    public async Task AnAlivePerUserProgramThatHasToLoseItsRecordAsksForThePromptOnlyThen()
    {
        var (pc, ops, finding) = AliveUserProgram(installerFound: false);
        var asked = new[] { 0 };

        var removed = await Service(pc, ops, unlocks: asked).FixAsync([finding], "Repaired");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(removed.Results!).Status);
        Assert.Equal(1, asked[0]);
        Assert.False(sandbox.Has($@"HKCU\SOFTWARE\Microsoft\Installer\Products\{Packed}"));
    }

    // ================================================================ 13. Ending a process, stopping a service

    [Fact]
    public async Task AProcessThisAccountCannotEndIsEndedByTheHelperAndTheStepsOnlySayWhatHappened()
    {
        var finding = new RepairFinding("process:77", RepairKind.RunningInstaller, "msiexec", "", "Process 77", RepairLevel.Review, [], 77);
        var pc = new FakePc { EndWorks = false };
        var ops = new FakeOps();
        var unlocks = new[] { 0 };

        var done = await Service(pc, ops, unlocks: unlocks).FixAsync([finding], "Ended");

        var result = Assert.Single(done.Results!);
        Assert.Equal(RepairStatus.Fixed, result.Status);
        Assert.Equal([77], ops.HelperEnded);
        Assert.Equal(1, unlocks[0]);
        Assert.Contains("Ended the stuck Windows Installer process.", result.Steps);

        var stubborn = new FakeOps { HelperEndWorks = false };
        var failed = await Service(pc, stubborn).FixAsync([finding], "Ended");

        var step = string.Join(" ", Assert.Single(failed.Results!).Steps);
        Assert.Equal(RepairStatus.NotFixed, failed.Results![0].Status);
        Assert.DoesNotContain("Ended the stuck", step);
        Assert.Contains("would not let", step);
    }

    [Fact]
    public async Task AProcessThisAccountCanEndNeverAsksForThePrompt()
    {
        var finding = new RepairFinding("process:77", RepairKind.RunningInstaller, "msiexec", "", "Process 77", RepairLevel.Review, [], 77);
        var pc = new FakePc();
        var ops = new FakeOps();
        var unlocks = new[] { 0 };

        var outcome = await Service(pc, ops, unlocks: unlocks).FixAsync([finding], "Ended");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        Assert.Equal([77], pc.Ended);
        Assert.Empty(ops.HelperEnded);
        Assert.Equal(0, unlocks[0]);
    }

    [Fact]
    public async Task AServiceThatWillNotStopIsNotSaidToHaveStopped()
    {
        var finding = new RepairFinding("service", RepairKind.InstallerService, "stuck", "", "msiserver", RepairLevel.Recommended, [], ServiceStuck: true);

        var stopped = await Service(new FakePc(), new FakeOps()).FixAsync([finding], "Stopped");
        var stuck = await Service(new FakePc(), new FakeOps { StopWorks = false }).FixAsync([finding], "Stopped");

        Assert.Contains("Stopped the Windows Installer service", string.Join(" ", stopped.Results![0].Steps));
        Assert.Equal(RepairStatus.NotFixed, stuck.Results![0].Status);
        var steps = string.Join(" ", stuck.Results[0].Steps);
        Assert.DoesNotContain("Stopped the Windows Installer service", steps);
        Assert.Contains("would not stop", steps);
    }

    // ================================================================ 14. Stop

    private static readonly MsiProduct Product = new(Code, "Machine", "", "App", @"C:\Windows\Installer\a.msi");

    [Fact]
    public async Task TheHelperIsGivenATokenForTheRepairItRuns()
    {
        var seen = new List<bool>();
        var ops = new HelperOps { OnReinstall = (_, _, token) => { seen.Add(token.CanBeCanceled); return new(0, "ok"); } };
        using var session = Session(new KeyStore(), ops);
        await session.OpenAsync();

        var result = session.Reinstall(@"C:\x\a.msi", Product);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([true], seen);
    }

    [Fact]
    public async Task StoppingARepairClosesThePipeSoTheHelperSeesTheAppGoAndEndsWindowsInstaller()
    {
        using var started = new ManualResetEventSlim();
        using var observed = new ManualResetEventSlim();
        var ops = new HelperOps
        {
            OnReinstall = (_, _, token) =>
            {
                started.Set();
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
                if (token.IsCancellationRequested) observed.Set();
                return new(1602, "stopped");
            }
        };
        using var session = Session(new KeyStore(), ops);
        await session.OpenAsync();
        using var stop = new CancellationTokenSource();
        var run = Task.Run(() => session.Reinstall(@"C:\x\a.msi", Product, stop.Token));
        Assert.True(started.Wait(TimeSpan.FromSeconds(15)));

        stop.Cancel();

        var result = await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1602, result.ExitCode);
        Assert.True(observed.Wait(TimeSpan.FromSeconds(15)), "the helper never saw the app's pipe close");
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task ARepairThatWasAlreadyStoppedNeverReachesTheHelper()
    {
        var called = false;
        var ops = new HelperOps { OnReinstall = (_, _, _) => { called = true; return new(0, ""); } };
        using var session = Session(new KeyStore(), ops);
        await session.OpenAsync();
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        var result = session.Reinstall(@"C:\x\a.msi", Product, stop.Token);

        Assert.Equal(1602, result.ExitCode);
        Assert.False(called);
    }

    // ================================================================ 15. Shortcuts that hand a script to a runtime, and WinGet's names

    private static string Start(string name) => $@"{LinkPc.User}\App\{name}";

    [Theory]
    [InlineData(@"C:\Python\python.exe", @"""C:\Games\Tool\run.py"" --fast", false)]
    [InlineData(@"C:\Python\pythonw.exe", @"C:\Games\Tool\run.pyw", false)]
    [InlineData(@"C:\Java\bin\javaw.exe", @"-jar ""C:\Games\Tool\tool.jar""", false)]
    [InlineData(@"C:\Node\node.exe", @"C:\Games\Tool\index.mjs", false)]
    [InlineData(@"C:\Node\node.exe", @"%ProgramFiles%\Tool\index.js", false)]
    [InlineData(@"C:\Windows\py.exe", @"-3 C:\Games\Tool\run.py", false)]
    // An inline command has no file to lose, a path that is only a flag's value is not a script, and a script that is there is fine.
    [InlineData(@"C:\Python\python.exe", @"-c ""print(1)"" C:\Games\Tool\run.py", true)]
    [InlineData(@"C:\Python\python.exe", @"-m http.server C:\Games\Tool\run.py", true)]
    [InlineData(@"C:\Node\node.exe", @"-e ""1"" C:\Games\Tool\index.js", true)]
    [InlineData(@"C:\Python\python.exe", @"-m pip", true)]
    [InlineData(@"C:\Python\python.exe", @"run.py", true)]
    [InlineData(@"C:\Python\python.exe", @"readme.txt C:\Games\Tool\readme.txt", true)]
    [InlineData(@"C:\Python\python.exe", @"""C:\Games\There\run.py""", true)]
    public void AShortcutThatHandsAScriptToARuntimeIsBrokenOnlyWhenThatScriptIsGone(string runtime, string arguments, bool healthy)
    {
        var pc = new LinkPc();
        pc.Files.UnionWith([runtime, @"C:\Games\There\run.py"]);
        pc.Link(Start("Tool.lnk"), runtime, arguments);

        var broken = InstallRepair.StaleShortcuts(pc);

        Assert.Equal(healthy, broken.Count == 0);
        if (!healthy) Assert.Contains("is gone", Assert.Single(Assert.Single(broken).Links).Reason);
    }

    [Fact]
    public void AScriptOnADriveThatIsNotPluggedInIsOutOfReachAndNotGone()
    {
        var pc = new LinkPc();
        pc.MissingDrives.Add(@"E:\");
        pc.Files.Add(@"C:\Python\python.exe");
        pc.Link(Start("Tool.lnk"), @"C:\Python\python.exe", @"E:\Tool\run.py");

        Assert.Empty(InstallRepair.StaleShortcuts(pc));
    }

    [Fact]
    public void ShortcutsToTheApplicationCompatibilityInstallerAreJudgedByTheDatabaseTheyAreHanded()
    {
        var pc = new LinkPc();
        pc.Files.UnionWith([@"C:\Windows\System32\sdbinst.exe", @"C:\Program Files\Foo\there.sdb"]);
        pc.Link(Start("Gone.lnk"), @"C:\Windows\System32\sdbinst.exe", @"-q ""C:\Program Files\Foo\fix.sdb""");
        pc.Link(Start("There.lnk"), @"C:\Windows\System32\sdbinst.exe", @"-q ""C:\Program Files\Foo\there.sdb""");

        var group = Assert.Single(InstallRepair.StaleShortcuts(pc));

        Assert.Equal([Start("Gone.lnk")], group.Links.Select(x => x.File.Path));
        Assert.Contains(@"C:\Program Files\Foo\fix.sdb", Assert.Single(group.Links).Reason);
    }

    [Fact]
    public void AnUninstallCommandThatRunsTheApplicationCompatibilityInstallerNeedsItsDatabase()
    {
        var command = @"""C:\Windows\System32\sdbinst.exe"" -u ""C:\Program Files\Foo\fix.sdb""";
        var pc = new FakePc { Programs = [Plain("Foo fix", command, location: @"C:\Program Files\Foo", key: "Foo")] };
        pc.Files.Add(@"C:\Windows\System32\sdbinst.exe");

        var finding = Assert.Single(InstallRepair.Scan(pc, shortcuts: false).Findings);

        Assert.Contains("uninstaller is missing", finding.Detail);
        pc.Files.Add(@"C:\Program Files\Foo\fix.sdb");
        Assert.Empty(InstallRepair.Scan(pc, shortcuts: false).Findings);
    }

    [Fact]
    public void WingetIsAskedForTheNameWithItsArchitectureBeforeTheOneWithoutItAndNeverWithADanglingDash()
    {
        var queries = WingetFetcher.Queries("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135").ToList();
        Assert.Equal("Microsoft Visual C++ 2015-2022 Redistributable (x64)", queries[0]);
        Assert.Contains("Microsoft Visual C++ 2015-2022 Redistributable", queries);
        Assert.Equal(queries.Count, queries.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(queries, query => Assert.DoesNotMatch(@"[-–:,]\s*$", query));
        Assert.Equal(["Microsoft Visual C++ 2015-2022 Redistributable (x86)", "Microsoft Visual C++ 2015-2022 Redistributable", "Microsoft Visual C++ 2015-2022", "Microsoft Visual C++", "Microsoft Visual", "Microsoft"],
            WingetFetcher.Queries("Microsoft Visual C++ 2015-2022 Redistributable (x86)"));
        // What was always asked for is asked for in the same order.
        Assert.Equal(["Python 3.12.8", "Python 3.12", "Python 3", "Python"], WingetFetcher.Queries("Python 3.12.8 (64-bit)"));
        Assert.Equal(["WinSCP 6.7", "WinSCP 6", "WinSCP"], WingetFetcher.Queries("WinSCP 6.7"));
        Assert.All(WingetFetcher.Queries("Tool - 1.2.3"), query => Assert.DoesNotMatch(@"[-–:,]\s*$", query));
        Assert.Contains("Tool", WingetFetcher.Queries("Tool - 1.2.3"));
    }

    [Fact]
    public void ANameWithNothingInItIsNeverAskedFor()
    {
        Assert.Null(new WingetFetcher().Match("", "1.0"));
        Assert.Null(new WingetFetcher().Match("  ", ""));
    }

    // ================================================================ 16. Who needs the shield

    [Fact]
    public void ARepairAndAQuarantinedItemNeedTheShieldWhenWhatTheyPutBackIsWindowsWide()
    {
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        var mine = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var machineLink = new ShortcutBackup(Path.Combine(common, "Gone", "Gone.lnk"), "AAAA");
        var userLink = new ShortcutBackup(Path.Combine(mine, "Gone", "Gone.lnk"), "AAAA");
        var folder = new FolderBackup(Path.Combine(ProgramFiles, "Ghost"), @"C:\Users\x\Stored");
        var when = DateTimeOffset.Now;

        QuarantineItem Item(ShortcutBackup? link, FolderBackup? moved) => new("id", "Repaired", when, "x", moved?.Original ?? link!.Path, moved is null ? QuarantineKind.Shortcut : QuarantineKind.Folder, moved, link);

        Assert.True(RepairService.NeedsAdmin(Item(machineLink, null)));
        Assert.False(RepairService.NeedsAdmin(Item(userLink, null)));
        Assert.True(RepairService.NeedsAdmin(Item(null, folder)));

        RepairBatch Batch(IReadOnlyList<KeyBackup>? keys = null, IReadOnlyList<string>? files = null, IReadOnlyList<ShortcutBackup>? links = null, IReadOnlyList<FolderBackup>? moved = null) =>
            new("id", when, "Repaired", keys ?? [], files, links, moved);

        Assert.False(RepairService.NeedsAdmin(Batch()));
        Assert.True(RepairService.NeedsAdmin(Batch(keys: [new(@"HKLM\SOFTWARE\x", [], [])])));
        Assert.False(RepairService.NeedsAdmin(Batch(keys: [new(@"HKCU\SOFTWARE\x", [], [])])));
        // A file a repair put in C:\Windows\Installer or under ProgramData is only removed again with the helper.
        Assert.True(RepairService.NeedsAdmin(Batch(files: [Path.Combine(Windows, "Installer", "1a2b3c.msi")])));
        Assert.True(RepairService.NeedsAdmin(Batch(files: [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Package Cache", "{A}", "setup.exe")])));
        Assert.False(RepairService.NeedsAdmin(Batch(files: [Path.Combine(root, "setup.exe")])));
        Assert.True(RepairService.NeedsAdmin(Batch(links: [machineLink])));
        Assert.False(RepairService.NeedsAdmin(Batch(links: [userLink])));
        Assert.True(RepairService.NeedsAdmin(Batch(moved: [folder])));
    }
}
