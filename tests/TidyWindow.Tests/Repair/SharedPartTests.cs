using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>What programs need besides their own files (runtimes, services, pip, Windows' own app packages), and programs installed for everyone. Each case was first done to a real program on a real PC.</summary>
[SupportedOSPlatform("windows")]
public sealed class SharedPartTests : IDisposable
{
    private const string Home = @"C:\Apps\Widget", Exe = Home + @"\widget.exe", Everyone = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Widget";
    private const string Code = "{11112222-3333-4444-5555-666677778888}";
    private readonly RepairSandbox sandbox = new();
    private readonly string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tw-shared-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    public void Dispose() { sandbox.Dispose(); try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static UninstallEntry Entry(string location = Home, string icon = Exe, string key = Everyone, bool portable = false) =>
        new(key, "Widget", "1.0", "Maker", $"\"{Home}\\unins000.exe\"", "", location, icon, false, false, false, false, WingetId: portable ? "Maker.Widget" : "", Portable: portable);

    private static FakePc Pc(UninstallEntry? entry = null)
    {
        var pc = new FakePc { Programs = [entry ?? Entry()], Bits64 = true };
        pc.Files.UnionWith([Home + @"\unins000.exe", Home + @"\unins000.dat", Exe]);
        pc.Folders.Add(Home);
        return pc;
    }

    private static readonly RepairOptions Download = new(Download: true);

    private RepairService Service(FakePc pc, FakeOps? ops = null, FakeFetcher? fetcher = null, int[]? unlocks = null) =>
        new(pc, sandbox.User(), sandbox.Elevated(), _ => { if (unlocks is not null) unlocks[0]++; return Task.CompletedTask; }, () => { }, new RepairHistory(folder), ops, ops, fetcher);

    private static IReadOnlyList<RepairFinding> Scan(FakePc pc) => InstallRepair.Scan(pc).Findings;

    // ---- Runtimes ----

    [Theory]
    [InlineData("VCRUNTIME140.dll", true, "Microsoft.VCRedist.2015+.x64")]
    [InlineData("vcruntime140_1.dll", true, "Microsoft.VCRedist.2015+.x64")]
    [InlineData("msvcp140_atomic_wait.dll", false, "Microsoft.VCRedist.2015+.x86")]
    [InlineData("mfc140u.dll", false, "Microsoft.VCRedist.2015+.x86")]
    [InlineData("msvcr120.dll", false, "Microsoft.VCRedist.2013.x86")]
    [InlineData("msvcp110.dll", true, "Microsoft.VCRedist.2012.x64")]
    [InlineData("msvcr100.dll", true, "Microsoft.VCRedist.2010.x64")]
    [InlineData("d3dx9_43.dll", false, "Microsoft.DirectX")]
    [InlineData("xinput1_3.dll", true, "Microsoft.DirectX")]
    [InlineData("vcruntime140d.dll", true, null)]
    [InlineData("msvcp140_1d.dll", true, null)]
    [InlineData("msvcr90.dll", false, null)]
    [InlineData("msvcr120_clr0400.dll", false, null)]
    [InlineData("d3dcompiler_47.dll", true, null)]
    [InlineData("core.dll", true, null)]
    public void ALibraryIsTiedToTheRuntimeThatBringsIt(string library, bool bits64, string? package) => Assert.Equal(package, InstallRepair.RuntimeOf(library, bits64)?.Package);

    [Fact]
    public void AProgramWithoutItsRuntimeIsNotDamagedAndProgramsThatShareItAreOneProblem()
    {
        var pc = Pc();
        pc.Programs.Add(Entry(@"C:\Apps\Gadget", @"C:\Apps\Gadget\gadget.exe", Everyone + "2") with { Name = "Gadget" });
        pc.Folders.Add(@"C:\Apps\Gadget"); pc.Files.Add(@"C:\Apps\Gadget\gadget.exe");
        pc.Linked[Exe] = ["msvcr120.dll"]; pc.Linked[@"C:\Apps\Gadget\gadget.exe"] = ["msvcr120.dll"];

        var finding = Assert.Single(Scan(pc));

        Assert.Equal((RepairKind.MissingRuntime, "runtime:Microsoft.VCRedist.2013.x64:x64"), (finding.Kind, finding.Id));
        Assert.Contains("Gadget, Widget cannot start", finding.Detail);
        Assert.True(finding.CanFix && finding.NeedsAdmin);
        // The copy for the other kind of program is no use to this one, and its own is.
        pc.OtherBits.Add("msvcr120.dll");
        Assert.Single(Scan(pc));
        pc.InWindows.Add("msvcr120.dll");
        Assert.Empty(Scan(pc));
    }

    [Fact]
    public void ALibraryTheProgramCarriesItselfIsNotLookedForInWindows()
    {
        var pc = Pc();
        pc.Linked[Exe] = ["msvcr120.dll"];
        pc.Files.Add(Home + @"\msvcr120.dll");
        Assert.Empty(Scan(pc));
        pc.Files.Remove(Home + @"\msvcr120.dll");
        pc.Anywhere.Add("msvcr120.dll");
        Assert.Empty(Scan(pc));
        pc.Anywhere.Clear(); pc.Bits64 = null;
        // What kind of program it is cannot be told, so nor can which runtime it needs; it is then short of a file, as before.
        Assert.Equal(RepairKind.DamagedProgram, Assert.Single(Scan(pc)).Kind);
    }

    [Fact]
    public async Task AMissingRuntimeIsInstalledByTheHelperAndLookedForAfterwards()
    {
        var pc = Pc(); pc.Linked[Exe] = ["msvcr120.dll"];
        var finding = Assert.Single(Scan(pc));
        var ops = new FakeOps(); var unlocks = new int[1];

        var refused = await Service(pc, ops, new FakeFetcher()).FixAsync([finding], "x");
        Assert.Equal(RepairStatus.NotFixed, refused.Results!.Single().Status);
        Assert.Empty(ops.Packaged);

        var empty = await Service(pc, ops, new FakeFetcher()).FixAsync([finding], "x", options: Download);
        Assert.Equal(RepairStatus.NotFixed, empty.Results!.Single().Status);

        ops.OnPackage = () => pc.InWindows.Add("msvcr120.dll");
        var done = await Service(pc, ops, new FakeFetcher(), unlocks).FixAsync([finding], "x", options: Download);
        Assert.Equal(RepairStatus.Fixed, done.Results!.Single().Status);
        Assert.Equal(1, unlocks[0]);
        var asked = ops.Packaged[^1];
        Assert.Equal(("Microsoft.VCRedist.2013.x64", "", "x64"), (asked.Id, asked.Version, asked.Architecture));
    }

    [Fact]
    public async Task DirectXComesFromMicrosoftsOwnSetupAndNotFromTheStorePackage()
    {
        var pc = Pc(); pc.Linked[Exe] = ["d3dx9_43.dll"];
        var ops = new FakeOps { OnDirectX = () => pc.InWindows.Add("d3dx9_43.dll") }; var fetcher = new FakeFetcher();
        var done = await Service(pc, ops, fetcher).FixAsync(Scan(pc).ToList(), "x", options: Download);
        Assert.Equal(RepairStatus.Fixed, done.Results!.Single().Status);
        Assert.Empty(ops.Packaged); Assert.Empty(fetcher.Calls);
    }

    private static string Config(string version, string roll = "", string name = "Microsoft.WindowsDesktop.App") =>
        $$"""{ "runtimeOptions": { {{(roll.Length > 0 ? $"\"rollForward\": \"{roll}\"," : "")}} "frameworks": [ { "name": "Microsoft.NETCore.App", "version": "{{version}}" }, { "name": "{{name}}", "version": "{{version}}" } ] } }""";

    [Theory]
    [InlineData("9.0.0", "", "Microsoft.DotNet.DesktopRuntime.9")]
    [InlineData("8.0.0", "", null)]
    [InlineData("8.5.0", "", "Microsoft.DotNet.DesktopRuntime.8")]
    [InlineData("6.0.0", "", "Microsoft.DotNet.DesktopRuntime.6")]
    [InlineData("6.0.0", "Major", null)]
    [InlineData("6.0.0", "LatestMajor", null)]
    [InlineData("12.0.0", "Major", "Microsoft.DotNet.DesktopRuntime.12")]
    [InlineData("3.1.0", "", "Microsoft.DotNet.DesktopRuntime.3_1")]
    [InlineData("8.0.0-preview.3", "LatestPatch", null)]
    public void ADotNetProgramNeedsAVersionThatServesIt(string asked, string roll, string? package)
    {
        var pc = Pc();
        pc.Files.UnionWith([Home + @"\widget.dll", Home + @"\widget.runtimeconfig.json"]);
        pc.Texts[Home + @"\widget.runtimeconfig.json"] = Config(asked, roll);
        pc.DotNet = [("Microsoft.NETCore.App", new(8, 0, 34)), ("Microsoft.WindowsDesktop.App", new(8, 0, 34)), ("Microsoft.NETCore.App", new(11, 0, 1)), ("Microsoft.WindowsDesktop.App", new(11, 0, 1))];
        Assert.Equal(package, Scan(pc).SingleOrDefault()?.Runtime?.Package);
    }

    [Fact]
    public void AProgramThatBringsItsOwnDotNetOrSaysNothingReadableNeedsNone()
    {
        var pc = Pc(); var config = Home + @"\widget.runtimeconfig.json";
        pc.Files.UnionWith([Home + @"\widget.dll", config]);
        foreach (var text in new[] { """{ "runtimeOptions": { "includedFrameworks": [ { "name": "Microsoft.NETCore.App", "version": "9.0.0" } ] } }""", "not json", "{}", """{ "runtimeOptions": { "framework": 3 } }""", """{ "runtimeOptions": { "framework": { "name": "Vendor.Own.App", "version": "9.0.0" } } }""" })
        {
            pc.Texts[config] = text;
            Assert.Empty(Scan(pc));
        }
    }

    // ---- Services ----

    [Fact]
    public void AServiceWhoseProgramIsGoneIsItsProgramsLossOrALeftover()
    {
        var pc = Pc(Entry(location: "", icon: Home + @"\widget.ico"));
        pc.Services = [new("WidgetSvc", "Widget Service", Home + @"\svc.exe", false), new("Old", "Old Service", @"C:\Gone\old.exe", false), new("Off", "Off", @"C:\Gone\off.exe", true), new("Win", "Win", @"C:\Windows\System32\gone.exe", false), new("Fine", "Fine", Exe, false)];

        var findings = Scan(pc);

        Assert.Equal(2, findings.Count);
        // The entry names no folder, so its uninstaller says where it lives.
        Assert.Equal([Home + @"\svc.exe"], Assert.Single(findings, x => x.Kind == RepairKind.DamagedProgram).Missing);
        var dead = Assert.Single(findings, x => x.Kind == RepairKind.DeadService);
        Assert.Equal([@"HKLM\SYSTEM\CurrentControlSet\Services\Old"], dead.Keys);
        Assert.True(dead.NeedsAdmin && dead.CanFix);
        pc.Busy = true;
        Assert.DoesNotContain(Scan(pc), x => x.Kind == RepairKind.DeadService);
    }

    [Fact]
    public void OnlyADeadServiceOfItsOwnMayBeRemovedAndOnlyItsCopyBringsItBack()
    {
        const string Services = @"HKLM\SYSTEM\CurrentControlSet\Services\";
        var here = Environment.ProcessPath!;
        sandbox.Put(Services + "Dead", ("Type", 0x10), ("Start", 2), ("ImagePath", "\"" + Path.Combine(folder, "gone.exe") + "\" --run"));
        sandbox.Put(Services + "Alive", ("Type", 0x10), ("ImagePath", "\"" + here + "\""));
        sandbox.Put(Services + "Driver", ("Type", 1), ("ImagePath", @"\??\" + Path.Combine(folder, "gone.sys")));
        sandbox.Put(Services + "Windows", ("Type", 0x20), ("ImagePath", @"C:\Windows\System32\nothing-here.exe"));
        sandbox.Put(Services + "Blank", ("Start", 2));
        var editor = sandbox.Elevated();

        foreach (var name in new[] { "Alive", "Driver", "Windows", "Blank", "Nothing", @"Dead\Parameters", @"..\Dead" }) Assert.False(editor.IsAllowed(Services + name), name);
        Assert.False(sandbox.User().IsAllowed(Services + "Dead"));
        Assert.False(editor.IsValueAllowed(Services + "Dead", "ImagePath"));

        var before = sandbox.Dump();
        var copy = editor.Delete(Services + "Dead")!;
        Assert.False(sandbox.Has(Services + "Dead"));
        Assert.True(editor.CanRestore(copy));
        // A copy cannot make a driver, or write over a service that is there.
        Assert.False(editor.CanRestore(copy with { Path = Services + "Alive" }));
        Assert.False(editor.CanRestore(copy with { Values = [new("Type", "DWord", Bytes: [1, 0, 0, 0]), .. copy.Values.Where(x => x.Name != "Type")] }));
        editor.Restore(copy);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public void AServicesCommandNamesItsProgramHoweverItIsWritten()
    {
        var spaced = Path.Combine(folder, "My Service"); Directory.CreateDirectory(spaced);
        var program = Path.Combine(spaced, "svc.exe"); File.WriteAllText(program, "");
        foreach (var command in new[] { $"\"{program}\" -k run", $"{program} -k run", $@"\??\{program}", program })
            Assert.Equal(program, WindowsInstallSystem.ServiceFile(command), ignoreCase: true);
        Assert.Equal(@"C:\Gone Away\svc.exe", WindowsInstallSystem.ServiceFile(@"C:\Gone Away\svc.exe --run"));
        Assert.Null(WindowsInstallSystem.ServiceFile(""));
        Assert.Null(WindowsInstallSystem.ServiceFile("svc.exe"));
    }

    // ---- Programs installed for everyone ----

    [Fact]
    public async Task AProgramForEveryoneIsReinstalledByTheHelperAsTheSameKindOfCopy()
    {
        var pc = Pc(Entry(portable: true)); pc.Portables["Widget"] = [Exe]; pc.Files.Remove(Exe);
        var finding = Assert.Single(Scan(pc));
        Assert.True(finding.NeedsAdmin);
        var ops = new FakeOps { OnPackage = () => pc.Files.Add(Exe) }; var fetcher = new FakeFetcher();

        var done = await Service(pc, ops, fetcher).FixAsync([finding], "x", options: Download);

        Assert.Equal(RepairStatus.Fixed, done.Results!.Single().Status);
        Assert.DoesNotContain(fetcher.Calls, x => x.StartsWith("reinstall", StringComparison.Ordinal));
        var asked = Assert.Single(ops.Packaged);
        Assert.True(asked.Portable && asked.Machine == true);
        Assert.Contains("--installer-type portable --scope machine", string.Join(' ', WingetFetcher.InstallArguments(asked, scope: true)!));

        // An administrator's own account may have no WinGet; this account's is asked then.
        pc.Files.Remove(Exe); ops.PackageExit = 87; fetcher.OnReinstall = () => pc.Files.Add(Exe);
        Assert.Equal(RepairStatus.Fixed, (await Service(pc, ops, fetcher).FixAsync([finding], "x", options: Download)).Results!.Single().Status);
        Assert.Contains("reinstall Maker.Widget", fetcher.Calls);
    }

    [Fact]
    public void WhatWinGetIsToldIsCheckedAndOnlySaysWhatIsKnown()
    {
        string? Line(WingetMatch match, bool scope = true) => WingetFetcher.InstallArguments(match, scope) is { } found ? string.Join(' ', found) : null;
        Assert.DoesNotContain("--scope", Line(new("Maker.Widget", "Widget", "1.0")));
        Assert.Contains("--version 1.0", Line(new("Maker.Widget", "Widget", "1.0")));
        Assert.Contains("--scope user", Line(new("Maker.Widget", "Widget", "1.0", Machine: false)));
        Assert.DoesNotContain("--scope", Line(new("Maker.Widget", "Widget", "1.0", Machine: false), scope: false));
        Assert.DoesNotContain("--version", Line(new("Maker.Widget", "Widget", "")));
        Assert.Contains("--source msstore", Line(new("9MSMLRH6LZF3", "Notepad", "", Source: "msstore")));
        foreach (var bad in new WingetMatch[] { new("--manifest", "x", ""), new("Maker.Widget", "x", "1 --override"), new("Maker.Widget", "x", "", Architecture: "x64 --custom"), new("Maker.Widget", "x", "", Source: "evil"), new("", "x", "") }) Assert.Null(Line(bad));
    }

    private FakePc Broken(out FakeOps ops, out FakeFetcher fetcher)
    {
        var product = new MsiProduct(Code, "Machine", "", "Widget", @"C:\Windows\Installer\gone.msi", "Widget Team");
        BrokenPython.Machine(sandbox);
        var pc = new FakePc { Msi = [product], State = _ => 5, Programs = [Entry() with { Key = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Code, UninstallString = $"MsiExec.exe /X{Code}", WindowsInstaller = true }] };
        pc.Files.Add(Exe); pc.Folders.Add(Home); pc.ProductsWithFiles.Add(Code);
        ops = new FakeOps { ExitCode = 87, Packages = { ["widget.msi"] = new(Code, "{pkg}", "1.0", "Widget") } };
        fetcher = new FakeFetcher { Found = new("Maker.Widget", "Widget", "1.0"), Files = ["widget.msi"] };
        return pc;
    }

    [Fact]
    public async Task AnInstallerTheHelperCannotTrustIsDownloadedByTheHelperItself()
    {
        var pc = Broken(out var ops, out var fetcher);
        ops.OnWinget = () => pc.Files.Add(@"C:\Windows\Installer\gone.msi"); ops.WingetExit = 0;
        var done = await Service(pc, ops, fetcher).FixAsync([Assert.Single(Scan(pc), x => x.Kind == RepairKind.InstallerRecord)], "x", options: Download);
        Assert.Equal(RepairStatus.Fixed, done.Results!.Single().Status);
        Assert.Equal("Maker.Widget", Assert.Single(ops.Wingets).Id);
        Assert.Null(done.Batch);
    }

    [Theory]
    [InlineData(87)]
    [InlineData(1618)]
    [InlineData(1601)]
    public async Task AProgramThatIsStillThereKeepsItsRecordWhenItsInstallerWasNeverTried(int exit)
    {
        var pc = Broken(out var ops, out var fetcher);
        ops.WingetExit = exit;
        var before = sandbox.Dump();
        var done = await Service(pc, ops, fetcher).FixAsync([Assert.Single(Scan(pc), x => x.Kind == RepairKind.InstallerRecord)], "x", options: Download);
        Assert.Equal(RepairStatus.NotFixed, done.Results!.Single().Status);
        Assert.Contains("Nothing was removed", done.Results!.Single().Summary);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    // ---- pip ----

    private string Python(bool whole = true)
    {
        var home = Path.Combine(folder, "py" + Guid.NewGuid().ToString("N")[..4]);
        foreach (var file in new[] { "python.exe", @"Scripts\pip.exe", @"Lib\site-packages\pip\__init__.py", @"Lib\site-packages\pip\__main__.py", @"Lib\site-packages\pip\_internal\cli\main.py" })
        {
            var path = Path.Combine(home, file); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "");
        }
        var info = Path.Combine(home, @"Lib\site-packages\pip-25.0.1.dist-info"); Directory.CreateDirectory(info);
        File.WriteAllText(Path.Combine(info, "RECORD"), "pip/__init__.py,sha256=x,1\npip/__main__.py,sha256=x,1\npip/_internal/cli/main.py,sha256=x,1\n../../Scripts/pip.exe,,\n");
        if (!whole) File.Delete(Path.Combine(home, @"Lib\site-packages\pip\_internal\cli\main.py"));
        return home;
    }

    [Fact]
    public void PipIsHeldAgainstItsOwnListOfFiles()
    {
        Assert.Empty(PythonPips.Lost(Python()));
        var home = Python(whole: false);
        Assert.Equal([Path.Combine(home, @"Lib\site-packages\pip\_internal\cli\main.py")], PythonPips.Lost(home));
        File.Delete(Path.Combine(home, @"Scripts\pip.exe"));
        Assert.Equal(["main.py", "pip.exe"], PythonPips.Lost(home).Select(Path.GetFileName).Order());
        Directory.Delete(Path.Combine(home, @"Lib\site-packages"), true);
        Assert.Equal(3, PythonPips.Lost(home).Count);
        // An upgrade that was cut short left the list of the old pip behind; the one that is there is whole.
        home = Python(); var old = Directory.CreateDirectory(Path.Combine(home, @"Lib\site-packages\pip-24.0.dist-info")).FullName;
        File.WriteAllText(Path.Combine(old, "RECORD"), "pip/gone.py,,\n");
        Assert.Empty(PythonPips.Lost(home));
    }

    [Fact]
    public async Task PipIsOnlyMissedWhenPythonWasInstalledWithItAndComesBackFromItsOwnCopy()
    {
        var lost = @"C:\Python312\Lib\site-packages\pip\__main__.py";
        var pc = new FakePc { Pips = [new("3.12", @"C:\Python312", true, [lost])], State = _ => 5 };
        Assert.Empty(Scan(pc));
        MsiProduct Bootstrap(string context, string name = "Python 3.12.10 pip Bootstrap (64-bit)") => new(Code, context, "", name, @"C:\Windows\Installer\1.msi");
        pc.Files.Add(@"C:\Windows\Installer\1.msi");
        pc.Msi = [Bootstrap("User")]; Assert.Empty(Scan(pc));
        pc.Msi = [Bootstrap("Machine", "Python 3.12.10 pip Bootstrap (32-bit)")]; Assert.Empty(Scan(pc));
        pc.Msi = [Bootstrap("Machine", "Python 3.1.10 pip Bootstrap (64-bit)")]; Assert.Empty(Scan(pc));
        pc.Msi = [Bootstrap("Machine")];
        var finding = Assert.Single(Scan(pc));
        Assert.Equal(("pip for Python 3.12", true), (finding.Title, finding.NeedsAdmin));

        // Nothing is downloaded, so it needs no leave to.
        var ops = new FakeOps { OnPip = () => pc.Files.Add(lost) };
        Assert.Equal(RepairStatus.Fixed, (await Service(pc, ops).FixAsync([finding], "x")).Results!.Single().Status);
        Assert.Equal([@"C:\Python312"], ops.PipsRestored);

        // The helper will not start a Python that anyone could change; this account can.
        pc.Files.Remove(lost); ops.PipExits.Enqueue(87); ops.PipExits.Enqueue(0); ops.PipsRestored.Clear();
        Assert.Equal(RepairStatus.Fixed, (await Service(pc, ops).FixAsync([finding], "x")).Results!.Single().Status);
        Assert.Equal(2, ops.PipsRestored.Count);
    }

    [Fact]
    public void PipIsRepairedAfterThePythonItNeeds()
    {
        RepairFinding Damaged(string id, PythonPip? pip, params string[] missing) => new(id, RepairKind.DamagedProgram, id, "", "", RepairLevel.Review, [], Missing: missing, Pip: pip);
        var ordered = RepairService.ExecutablesFirst([Damaged("pip", new("3.12", "x", true, ["pip.exe"]), "pip.exe"), Damaged("lib", null, "os.py"), Damaged("exe", null, "python.exe")]);
        Assert.Equal(["exe", "lib", "pip"], ordered.Select(x => x.Id));
    }

    // ---- Store-style apps ----

    private string Package(byte[] program)
    {
        var home = Directory.CreateDirectory(Path.Combine(folder, "app" + Guid.NewGuid().ToString("N")[..4])).FullName;
        File.WriteAllBytes(Path.Combine(home, "app.exe"), program); File.WriteAllBytes(Path.Combine(home, "core.dll"), [1, 2, 3]);
        string Blocks(byte[] bytes) => string.Concat(bytes.Chunk(65536).Select(x => $"<Block Hash=\"{Convert.ToBase64String(SHA256.HashData(x))}\"/>"));
        File.WriteAllText(Path.Combine(home, "AppxBlockMap.xml"), $"""<BlockMap xmlns="http://schemas.microsoft.com/appx/2010/blockmap" HashMethod="http://www.w3.org/2001/04/xmlenc#sha256"><File Name="core.dll" Size="3" LfhSize="1">{Blocks([1, 2, 3])}</File><File Name="app.exe" Size="{program.Length}" LfhSize="1">{Blocks(program)}</File><File Name="logo.png" Size="9" LfhSize="1"/></BlockMap>""");
        return home;
    }

    [Fact]
    public void AnAppPackageIsHeldAgainstTheListItBrings()
    {
        var program = new byte[150_000]; Random.Shared.NextBytes(program);
        var home = Package(program); var exe = Path.Combine(home, "app.exe");
        // A picture that is gone keeps nothing from opening.
        Assert.Null(StoreApps.Look(home));
        File.Delete(Path.Combine(home, "core.dll"));
        Assert.Equal([Path.Combine(home, "core.dll")], StoreApps.Look(home)!.Missing);

        home = Package(program); exe = Path.Combine(home, "app.exe");
        File.WriteAllBytes(exe, program[..1000]);
        Assert.Equal([exe], StoreApps.Look(home)!.Damaged);

        home = Package(program); exe = Path.Combine(home, "app.exe");
        var changed = (byte[])program.Clone(); changed[140_000] ^= 1;
        File.WriteAllBytes(exe, changed); File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddHours(1));
        Assert.Equal([exe], StoreApps.Look(home)!.Damaged);
        File.WriteAllBytes(exe, program); File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddHours(1));
        Assert.Null(StoreApps.Look(home));
        Assert.Null(StoreApps.Look(Path.Combine(folder, "nothing")));
    }

    [Fact]
    public async Task AStoreAppIsMarkedReinstalledAndUnmarkedAgainWhenThatFails()
    {
        var app = new BrokenStoreApp("Maker.Notes_1.2.0.0_x64__abcdefghjkmnp", "Notes", [@"C:\x\notes.exe"], []);
        Assert.Equal("Maker.Notes_abcdefghjkmnp", app.Family);
        var pc = new FakePc { Store = [app] }; var finding = Assert.Single(Scan(pc));
        Assert.True(finding.NeedsAdmin && finding.CanFix);
        var ops = new FakeOps(); var fetcher = new FakeFetcher();
        async Task<RepairResult> Fix() => (await Service(pc, ops, fetcher).FixAsync([finding], "x", options: Download)).Results!.Single();

        // An app that cannot be had again is never marked: a marked app does not open at all.
        Assert.Equal(RepairStatus.NotFixed, (await Fix()).Status);
        Assert.Empty(ops.Marks);

        fetcher.StoreFound = new("9ABC", "Notes", "", Source: "msstore");
        Assert.Equal(RepairStatus.NotFixed, (await Fix()).Status);
        Assert.Equal([(app.FullName, true), (app.FullName, false)], ops.Marks);

        // An update came with it, in a folder of its own.
        ops.Marks.Clear(); fetcher.OnReinstall = () => pc.Store = [];
        Assert.Equal(RepairStatus.Fixed, (await Fix()).Status);
        Assert.Equal([(app.FullName, true)], ops.Marks);
    }

    [Theory]
    [InlineData("Maker.Notes_1.2.0.0_x64__abcdefghjkmnp'); Remove-Item C:\\ -Recurse #")]
    [InlineData(@"..\..\Windows")]
    [InlineData("")]
    public void OnlyThePlainNameOfAPackageIsEverPassedOn(string name)
    {
        Assert.False(StoreApps.IsBroken(name));
        Assert.Equal(87, StoreApps.Mark(name, false, CancellationToken.None).ExitCode);
    }

    [Fact]
    public void TemporaryFilesWaitingToBeDeletedAreNoReasonToRestart()
    {
        const string Temp = @"*1\??\C:\Users\me\AppData\Local\Temp\DEL7920.tmp", Real = @"\??\C:\Program Files\Widget\core.dll";
        Assert.False(WindowsInstallSystem.NeedsRestart([]));
        Assert.False(WindowsInstallSystem.NeedsRestart([Temp, "", Temp, ""]));
        Assert.False(WindowsInstallSystem.NeedsRestart([Temp, "", Temp]));
        Assert.True(WindowsInstallSystem.NeedsRestart([Temp, "", Real, ""]));
        Assert.True(WindowsInstallSystem.NeedsRestart([Temp, "!" + Real]));
        Assert.True(WindowsInstallSystem.NeedsRestart([Real]));
    }

    // ---- Files changed after they were installed ----

    [Fact]
    public void OnlyASignedFileThatWasWrittenToLaterCanBeChanged()
    {
        // A signed program every Windows has; the signature of a copy is as good.
        var signed = new[] { "msedgewebview2.exe", "msedge.exe" }.SelectMany(x => new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }.Select(y => Path.Combine(Environment.GetFolderPath(y), "Microsoft", "Edge", "Application", x))).FirstOrDefault(File.Exists);
        if (signed is null) return;
        var copy = Path.Combine(folder, "copy.exe"); File.Copy(signed, copy); File.SetAttributes(copy, FileAttributes.Normal);
        void Times(int later) { File.SetCreationTimeUtc(copy, DateTime.UtcNow.AddHours(-2)); File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddHours(-2 + later)); }
        Times(1);
        Assert.False(ProgramBinary.Altered(copy));

        using (var stream = File.OpenWrite(copy)) { stream.Position = stream.Length / 2; stream.Write([1, 2, 3, 4, 5, 6, 7, 8]); }
        Times(-1);
        Assert.False(ProgramBinary.Altered(copy));
        Times(1);
        Assert.False(ProgramBinary.Read(copy).Damaged);
        Assert.True(ProgramBinary.Altered(copy));

        // Something stuck on at the end, the way a virus does it: Windows then sees no signature at all.
        File.Copy(signed, copy, true);
        using (var stream = new FileStream(copy, FileMode.Append)) stream.Write(new byte[4096]);
        Times(1);
        Assert.True(ProgramBinary.Altered(copy));
    }

    [Fact]
    public void AChangedProgramIsDamagedAndPutBack()
    {
        var pc = Pc(); pc.Changed.Add(Exe);
        var finding = Assert.Single(Scan(pc));
        Assert.Equal([Exe], finding.Damaged);
        Assert.Contains("no longer what its maker signed", finding.Detail);
    }
}
