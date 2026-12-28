using System.Runtime.Versioning;
using Microsoft.Win32;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Installed programs that have lost files: finding them without calling a healthy program broken, putting the files back, and never calling something fixed that is not.</summary>
[SupportedOSPlatform("windows")]
public sealed class DamagedProgramTests : IDisposable
{
    private const string Code = "{11111111-2222-3333-4444-555555555555}";
    private const string Saved = @"C:\Windows\Installer\1a.msi", Exe = @"C:\Apps\Widget\widget.exe", Dll = @"C:\Apps\Widget\core.dll";
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-damaged-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static MsiProduct Product(string context = "User") => new(Code, context, "", "Widget", Saved);
    private static UninstallEntry MsiEntry(string icon = "") => new(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Code, "Widget", "1.0", "Maker", $"MsiExec.exe /X{Code}", "", "", icon, true, false, false, false);
    private static UninstallEntry InnoEntry(string icon = Exe, string location = @"C:\Apps\Widget") => new(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Widget_is1", "Widget", "1.0", "Maker", @"""C:\Apps\Widget\unins000.exe""", "", location, icon, false, false, false, false);

    private static FakePc MsiPc(int checkedFiles, params string[] missing)
    {
        var pc = new FakePc { Msi = [Product()], Programs = [MsiEntry(Exe)], State = _ => 5 };
        pc.Files.Add(Saved);
        pc.Owned[Code] = (checkedFiles, missing);
        return pc;
    }

    private static FakePc InnoPc()
    {
        var pc = new FakePc { Programs = [InnoEntry()] };
        pc.Files.UnionWith([@"C:\Apps\Widget\unins000.exe", @"C:\Apps\Widget\unins000.dat"]);
        pc.Folders.Add(@"C:\Apps\Widget");
        return pc;
    }

    private RepairService Service(FakePc pc, FakeOps? ops = null, FakeFetcher? fetcher = null, int[]? unlocks = null) =>
        new(pc, RegistryRepair.User, RegistryRepair.Machine, _ => { if (unlocks is not null) unlocks[0]++; return Task.CompletedTask; }, () => { }, new RepairHistory(folder), ops, ops, fetcher);

    private static RepairFinding Damage(FakePc pc) => Assert.Single(InstallRepair.Scan(pc).Findings, x => x.Kind == RepairKind.DamagedProgram);

    // ---- Finding them ----

    [Fact]
    public void AnInstalledProgramWithoutItsMainFileIsFoundAndNothingIsTickedOrRemoved()
    {
        var finding = Damage(MsiPc(40, Exe));

        Assert.Equal(RepairLevel.Review, finding.Level);
        Assert.True(finding.CanFix);
        Assert.False(finding.NeedsAdmin);
        Assert.Empty(finding.Keys);
        Assert.Contains("widget.exe", finding.Detail);
        Assert.Equal([Exe], finding.Missing);
    }

    [Theory]
    [InlineData(40, true, @"C:\Apps\Widget\core.dll")]           // a library is never optional
    [InlineData(5, false, @"C:\Apps\Widget\extra-tool.exe")]     // one optional tool of five: what AMD's own updater leaves behind on a healthy PC
    [InlineData(37, false, @"C:\Apps\Widget\extra-tool.exe")]
    [InlineData(2, true, @"C:\Apps\Widget\a.exe")]               // half of it
    [InlineData(100, true, @"C:\Apps\Widget\1.exe", @"C:\Apps\Widget\2.exe", @"C:\Apps\Widget\3.exe", @"C:\Apps\Widget\4.exe", @"C:\Apps\Widget\5.exe")]
    [InlineData(40, false)]
    public void OnlyALossThatBreaksAProgramCounts(int files, bool damaged, params string[] missing) =>
        Assert.Equal(damaged, InstallRepair.Scan(MsiPc(files, missing)).Findings.Any(x => x.Kind == RepairKind.DamagedProgram));

    [Fact]
    public void NothingIsJudgedWhileAnInstallIsRunning()
    {
        var pc = MsiPc(1, Exe); pc.Busy = true;
        Assert.DoesNotContain(InstallRepair.Scan(pc).Findings, x => x.Kind == RepairKind.DamagedProgram);
    }

    [Fact]
    public void AProgramAlsoMissingItsSavedCopyIsReportedOnceAsThat()
    {
        var pc = MsiPc(1, Exe); pc.Files.Remove(Saved);
        Assert.Equal(RepairKind.InstallerRecord, Assert.Single(InstallRepair.Scan(pc).Findings).Kind);
    }

    [Fact]
    public void AVisualStudioPackageIsReportedWithTheWayThatWorksAndNoFix()
    {
        var pc = MsiPc(1, Exe); pc.NeedVisualStudio.Add(Code);
        var finding = Damage(pc);
        Assert.False(finding.CanFix);
        Assert.Contains("Visual Studio Installer", finding.Detail);
    }

    [Fact]
    public void AWindowsWideProgramNeedsTheHelper() => Assert.True(new RepairFinding("x", RepairKind.DamagedProgram, "", "", "", RepairLevel.Review, [], Product: Product("Machine")).NeedsAdmin);

    [Fact]
    public void AProgramWithItsOwnInstallerIsFoundWhenItsMainFileIsGone()
    {
        var pc = InnoPc();
        Assert.Equal([Exe], Damage(pc).Missing);
        pc.Files.Add(Exe);
        Assert.Empty(InstallRepair.Scan(pc).Findings);
    }

    [Fact]
    public void AProgramThatMovedItsMainFileToANewVersionsFolderIsNotDamaged()
    {
        var pc = InnoPc(); pc.Anywhere.Add("widget.exe");
        Assert.Empty(InstallRepair.Scan(pc).Findings);
    }

    [Theory]
    [InlineData(@"C:\Apps\Widget\unins000.exe")]
    [InlineData(@"C:\Apps\Widget\logo.ico")]
    [InlineData(@"C:\ProgramData\Package Cache\{1}\setup.exe")]
    [InlineData(@"C:\Windows\Installer\{1}\icon.exe")]
    public void AnIconThatIsNotTheProgramSaysNothingAboutIt(string icon)
    {
        var pc = InnoPc(); pc.Programs = [InnoEntry(icon)];
        Assert.DoesNotContain(InstallRepair.Scan(pc).Findings, x => x.Kind == RepairKind.DamagedProgram);
    }

    [Fact]
    public void AShortcutIsNotCalledALeftoverWhenRepairingItsProgramBringsItBack()
    {
        var root = new ShortcutRoot(@"C:\Menu", ShortcutArea.StartMenu, false);
        var pc = MsiPc(40, Exe);
        pc.LinkRoots = [root];
        pc.LinkFiles = [new(@"C:\Menu\Widget.lnk", Exe), new(@"C:\Menu\Other.lnk", @"C:\Apps\Other\other.exe")];

        var findings = InstallRepair.Scan(pc).Findings;

        Assert.Single(findings, x => x.Kind == RepairKind.DamagedProgram);
        Assert.StartsWith("Other", Assert.Single(findings, x => x.Kind == RepairKind.BrokenShortcut).Title);
    }

    [Fact]
    public void AMissingFileAShortcutStartsIsTheMainOneEvenWithoutAListIcon()
    {
        var pc = MsiPc(40, Exe); pc.Programs = [];
        Assert.Empty(InstallRepair.Scan(pc).Findings);
        pc.LinkRoots = [new(@"C:\Menu", ShortcutArea.StartMenu, false)];
        pc.LinkFiles = [new(@"C:\Menu\Widget.lnk", Exe)];
        Assert.Equal(RepairKind.DamagedProgram, Assert.Single(InstallRepair.Scan(pc).Findings).Kind);
    }

    [Fact]
    public void AShortcutWhoseScriptIsGoneIsItsInstalledProgramsLossAndNotALeftover()
    {
        const string script = @"C:\Apps\Widget\Lib\idle.pyw";
        var pc = MsiPc(40);
        pc.LinkRoots = [new(@"C:\Menu", ShortcutArea.StartMenu, false)];
        pc.Files.Add(@"C:\Apps\Widget\pythonw.exe");
        pc.LinkFiles = [new(@"C:\Menu\IDLE.lnk", @"C:\Apps\Widget\pythonw.exe", $"\"{script}\"")];
        Assert.Equal(RepairKind.BrokenShortcut, Assert.Single(InstallRepair.Scan(pc).Findings).Kind);

        pc.Owners = [(script, Code)];
        var finding = Assert.Single(InstallRepair.Scan(pc).Findings);
        Assert.Equal(RepairKind.DamagedProgram, finding.Kind);
        Assert.Equal([script], finding.Missing);
    }

    // ---- Putting the files back ----

    [Theory]
    [InlineData(new[] { 1601, 1601, 0 }, 0, 3)]
    [InlineData(new[] { 1618, 3010 }, 3010, 2)]
    [InlineData(new[] { 1618, 1618, 1618, 1618, 0 }, 1618, 4)]
    [InlineData(new[] { 1603, 0 }, 1603, 1)]
    public void WindowsInstallerIsAskedAgainOnlyWhenItNeverStarted(int[] answers, int expected, int runs)
    {
        var asked = 0;
        var waits = new List<TimeSpan>();
        Assert.Equal(expected, WindowsInstallerOps.Retrying(() => new(answers[asked++], ""), wait => { waits.Add(wait); return false; }).ExitCode);
        Assert.Equal(runs, asked);
        Assert.Equal(runs - 1, waits.Count);
        // A service that crashed on the package would crash again.
        asked = 0;
        Assert.Equal(1601, WindowsInstallerOps.Retrying(() => { asked++; return new(1601, "Log: x\n" + WindowsInstallerOps.ServiceCrashed); }, _ => false).ExitCode);
        Assert.Equal(1, asked);
        // A stop while it waits ends it there.
        Assert.Equal(1602, WindowsInstallerOps.Retrying(() => new(1601, ""), _ => true).ExitCode);
    }

    [Fact]
    public async Task TheFilesArePutBackFromTheSavedInstallerWithoutAdminOrAnythingRemoved()
    {
        var pc = MsiPc(40, Exe, Dll);
        var ops = new FakeOps { OnReinstall = () => pc.Files.UnionWith([Exe, Dll]) };
        var unlocks = new int[1];

        var outcome = await Service(pc, ops, unlocks: unlocks).FixAsync([Damage(pc)], "Repaired");

        var result = Assert.Single(outcome.Results!);
        Assert.Equal(RepairStatus.Fixed, result.Status);
        Assert.Contains("2 files were put back", result.Summary);
        Assert.Equal([Saved], ops.Reinstalled);
        Assert.Equal(0, unlocks[0]);
        Assert.Null(outcome.Batch);
    }

    [Fact]
    public async Task AnInstallerThatSaysItWorkedWithoutTheFilesBeingThereHasNotFixedIt()
    {
        var pc = MsiPc(40, Exe, Dll);
        var ops = new FakeOps { OnReinstall = () => pc.Files.Add(Exe) };

        var result = Assert.Single((await Service(pc, ops).FixAsync([Damage(pc)], "Repaired")).Results!);

        Assert.Equal(RepairStatus.NotFixed, result.Status);
        Assert.Contains("1 file is still missing or damaged", result.Summary);
        Assert.Contains(result.Steps, x => x.Contains(Dll));
    }

    [Fact]
    public async Task AWindowsWideProgramIsRepairedByTheHelperAfterOnePrompt()
    {
        var pc = MsiPc(40, Dll); pc.Msi = [Product("Machine")];
        var ops = new FakeOps { OnReinstall = () => pc.Files.Add(Dll) };
        var unlocks = new int[1];
        Assert.Equal(RepairStatus.Fixed, Assert.Single((await Service(pc, ops, unlocks: unlocks).FixAsync([Damage(pc)], "Repaired")).Results!).Status);
        Assert.Equal(1, unlocks[0]);
    }

    [Fact]
    public async Task AProgramWithItsOwnInstallerIsInstalledOverItselfAndChecked()
    {
        var pc = InnoPc();
        var fetcher = new FakeFetcher { Found = new("Maker.Widget", "Widget", "1.0"), OnReinstall = () => pc.Files.Add(Exe) };
        Assert.Equal(RepairStatus.Fixed, Assert.Single((await Service(pc, new FakeOps(), fetcher).FixAsync([Damage(pc)], "Repaired", options: new(Download: true))).Results!).Status);

        pc = InnoPc();
        fetcher = new FakeFetcher { Found = new("Maker.Widget", "Widget", "1.0") };
        Assert.Equal(RepairStatus.NotFixed, Assert.Single((await Service(pc, new FakeOps(), fetcher).FixAsync([Damage(pc)], "Repaired", options: new(Download: true))).Results!).Status);
    }

    [Fact]
    public async Task WithoutDownloadingAProgramWithItsOwnInstallerIsLeftAloneAndSaysWhy()
    {
        var pc = InnoPc();
        var fetcher = new FakeFetcher { Found = new("Maker.Widget", "Widget", "1.0") };
        var result = Assert.Single((await Service(pc, new FakeOps(), fetcher).FixAsync([Damage(pc)], "Repaired", options: new(Download: false))).Results!);
        Assert.Equal(RepairStatus.NotFixed, result.Status);
        Assert.Contains("Allow downloading", result.Summary);
        Assert.Empty(fetcher.Calls);
    }

    private const string LibraryCode = "{22222222-2222-3333-4444-555555555555}", LibrarySaved = @"C:\Windows\Installer\2b.msi", LibraryDll = @"C:\Apps\Widget\lib\ssl.dll";

    /// <summary>A program of two packages, as Python is: the library's installer looks for the executable the other package owns, and Windows Installer crashes on it while that is missing.</summary>
    private static (FakePc Pc, FakeOps Ops) Suite()
    {
        var pc = MsiPc(1, Exe);
        pc.Msi = [new(LibraryCode, "User", "", "A Widget library", LibrarySaved), .. pc.Msi];
        pc.Files.Add(LibrarySaved);
        pc.Owned[LibraryCode] = (1, [LibraryDll]);
        var ops = new FakeOps();
        ops.Answer = package =>
        {
            if (package == Saved) { pc.Files.Add(Exe); return 0; }
            if (!pc.Files.Contains(Exe)) return 1601;
            pc.Files.Add(LibraryDll);
            return 0;
        };
        return (pc, ops);
    }

    [Fact]
    public async Task ThePartThatOwnsTheExecutableIsRepairedFirst()
    {
        var (pc, ops) = Suite();
        var findings = InstallRepair.Scan(pc).Findings;
        Assert.Equal("A Widget library", findings[0].Title);

        var outcome = await Service(pc, ops).FixAsync(findings, "Repaired");

        Assert.Equal(2, outcome.Fixed);
        Assert.Equal([Saved, LibrarySaved], ops.Reinstalled);
    }

    [Fact]
    public async Task APartThatFailedIsTriedOnceMoreWhenAnotherPartCameBackAfterIt()
    {
        var (pc, ops) = Suite();
        // The library lost an executable too, so nothing says which goes first.
        const string tool = @"C:\Apps\Widget\lib\tool.exe";
        pc.Owned[LibraryCode] = (1, [tool]);
        var answer = ops.Answer!;
        ops.Answer = package => { var code = answer(package); if (code == 0 && package == LibrarySaved) pc.Files.Add(tool); return code; };

        var outcome = await Service(pc, ops).FixAsync(InstallRepair.Scan(pc).Findings, "Repaired");

        Assert.Equal(2, outcome.Fixed);
        Assert.Equal([LibrarySaved, Saved, LibrarySaved], ops.Reinstalled);
        Assert.Contains(outcome.Results![0].Steps, x => x.StartsWith("Tried once more", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AShortcutThatWorksAgainIsKept()
    {
        var pc = MsiPc(40);
        pc.LinkRoots = [new(@"C:\Menu", ShortcutArea.StartMenu, false)];
        pc.LinkFiles = [new(@"C:\Menu\Widget.lnk", Exe)];
        var stale = Assert.Single(InstallRepair.Scan(pc).Findings);
        Assert.Equal(RepairKind.BrokenShortcut, stale.Kind);
        pc.Files.Add(Exe);

        var outcome = await Service(pc, new FakeOps()).FixAsync([stale], "Repaired");

        Assert.Contains("kept", Assert.Single(outcome.Results!).Summary);
        Assert.Null(outcome.Batch);
    }

    [Fact]
    public void AShortcutOfAProgramThatAlsoLostItsUninstallerIsNotALeftover()
    {
        var pc = InnoPc();
        pc.Files.Clear();
        pc.LinkRoots = [new(@"C:\Menu", ShortcutArea.StartMenu, false)];
        pc.LinkFiles = [new(@"C:\Menu\Widget.lnk", Exe)];
        Assert.Equal(RepairKind.BrokenEntry, Assert.Single(InstallRepair.Scan(pc).Findings).Kind);
    }

    // ---- Looking twice, and checking afterwards ----

    [Fact]
    public void WhatIsGoneASecondLaterWasNeverAProblem()
    {
        var pc = InnoPc();
        var scan = InstallRepair.ScanSettled(new Changing(pc, () => pc.Files.Add(Exe)), settle: TimeSpan.Zero);
        Assert.Empty(scan.Findings);

        pc = InnoPc();
        Assert.Single(InstallRepair.ScanSettled(pc, settle: TimeSpan.Zero).Findings);
    }

    /// <summary>A PC that changes between the first look and the second, as one does while a program updates itself.</summary>
    private sealed class Changing(FakePc inner, Action change) : IInstallSystem
    {
        private int scans;
        public void BeginScan() { if (++scans == 2) change(); }
        public IReadOnlyList<UninstallEntry> Entries() => inner.Entries();
        public IReadOnlyList<MsiProduct> Products() => inner.Products();
        public int ProductState(string code) => inner.ProductState(code);
        public bool FileExists(string path) => inner.FileExists(path);
        public bool FolderExists(string path) => inner.FolderExists(path);
        public bool DriveAvailable(string path) => true;
        public string? FindOnPath(string fileName) => null;
        public string Expand(string text) => text;
        public bool InstallLockExists() => false;
        public bool InstallerBusy() => false;
        public IReadOnlyList<RunningInstaller> Installers() => [];
        public IReadOnlyList<string> PendingRestart() => [];
        public bool EndProcess(int id) => false;
    }

    [Fact]
    public void ARepairThatTheNextScanContradictsIsNotCalledFixed()
    {
        static RepairFinding Found(string id) => new(id, RepairKind.BrokenEntry, id, "", "", RepairLevel.Review, []);
        static RepairResult Said(string id, RepairStatus status) => new(id, id, status, "Said so.", []);
        var outcome = new RepairOutcome(3, [], null, [Said("back", RepairStatus.Fixed), Said("gone", RepairStatus.Fixed), Said("restart", RepairStatus.FixedAfterRestart)]);

        var after = InstallRepair.Checked(outcome, new([], [], [Found("back"), Found("restart")]));

        Assert.Equal(2, after.Fixed);
        Assert.Equal([RepairStatus.NotFixed, RepairStatus.Fixed, RepairStatus.FixedAfterRestart], after.Results!.Select(x => x.Status));
        Assert.Single(after.Problems);
        Assert.Same(outcome, InstallRepair.Checked(outcome, new([], [], [])));
    }

    // ---- Windows Installer's own list of files ----

    [Theory]
    [InlineData(@"C:\?WINDOWS\system32\msvcp140.dll", @"C:\WINDOWS\system32\msvcp140.dll")]
    [InlineData(@"C?\WINDOWS\system32\msvcp140.dll", @"C:\WINDOWS\system32\msvcp140.dll")]
    [InlineData(@"C:\Apps\a.exe", @"C:\Apps\a.exe")]
    [InlineData(@"02:\Software\Vendor\Value", null)]
    [InlineData(@"<\Assembly,version=""1.0""", null)]
    [InlineData("", null)]
    public void AComponentsKeyPathIsReadTheWayWindowsInstallerWritesIt(string written, string? file) => Assert.Equal(file, ComponentIndex.FileOf(written));

    [Fact]
    public void TheComponentListIsReadWholeAndKnowsWhenItChanged()
    {
        const string product = "00004109110000000000000000F01FEC", other = "ABCDEF0123456789ABCDEF0123456789";
        var name = @"SOFTWARE\TidyWindowTests\components-" + Guid.NewGuid().ToString("N")[..8];
        var longPath = @"C:\" + new string('é', 1500) + ".dll";
        try
        {
            using (var list = Registry.CurrentUser.CreateSubKey(name))
            {
                // More than one thread's share, so every range has to be read and none twice.
                for (var i = 0; i < 2500; i++) using (var key = list.CreateSubKey(i.ToString("X32"))) key.SetValue(product, $@"C:\Apps\{i}.dll");
                using (var shared = list.CreateSubKey(new string('F', 32))) { shared.SetValue(product, longPath); shared.SetValue(other, new[] { "a", "b" }, RegistryValueKind.MultiString); shared.SetValue("not a code", "x"); shared.SetValue(new string('x', 100), "x"); }
                list.CreateSubKey("not a component").Dispose();
            }

            using var index = ComponentIndex.Read(Registry.CurrentUser, name);

            Assert.Equal([product, other], index.Products.Order(StringComparer.Ordinal));
            Assert.Equal(2501, index.PathsOf(product).Distinct().Count());
            Assert.Equal(2501, index.ComponentsOf(product).Distinct().Count());
            Assert.Contains(longPath, index.PathsOf(product));
            Assert.Equal([""], index.PathsOf(other));
            Assert.Empty(index.PathsOf("nonsense"));
            Assert.False(index.Changed);

            using (var key = Registry.CurrentUser.OpenSubKey(name + @"\" + 7.ToString("X32"), true)!) key.SetValue(product, @"C:\Apps\moved.dll");
            Assert.True(SpinWait.SpinUntil(() => index.Changed, 5000));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(name, false); }

        using var missing = ComponentIndex.Read(Registry.CurrentUser, name);
        Assert.Empty(missing.Products);
        Assert.True(missing.Changed);
    }
}
