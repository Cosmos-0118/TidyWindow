using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Programs whose files are there but broken, or that cannot start for want of something beside them. Each case was first done to a real program on a real PC.</summary>
[SupportedOSPlatform("windows")]
public sealed class BrokenProgramTests : IDisposable
{
    private const string Home = @"C:\Apps\Widget", Exe = Home + @"\widget.exe", Dll = Home + @"\core.dll";
    private readonly string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tw-broken-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static UninstallEntry Entry(string icon = Exe, string uninstall = Home + @"\unins000.exe", string location = Home, string winget = "", bool portable = false) =>
        new(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Widget", "Widget", "1.0", "Maker", portable ? uninstall : $"\"{uninstall}\"", "", location, icon, false, false, false, false, WingetId: winget, Portable: portable);

    private static FakePc Pc(params string[] files)
    {
        var pc = new FakePc { Programs = [Entry()] };
        pc.Files.UnionWith([Home + @"\unins000.exe", Home + @"\unins000.dat", Exe, .. files]);
        pc.Folders.Add(Home);
        return pc;
    }

    private static RepairFinding? Damage(FakePc pc) => InstallRepair.Scan(pc).Findings.SingleOrDefault(x => x.Kind == RepairKind.DamagedProgram);

    // ---- Reading a program file ----

    /// <summary>A small 64-bit program: one section with code at its start and a list of the libraries it is linked to.</summary>
    private static byte[] Program(params string[] imports)
    {
        const int header = 0x80, optional = 240, start = 0x400, address = 0x1000, table = 0x100;
        var bytes = new byte[start + 0x800];
        void Set(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
        bytes[0] = (byte)'M'; bytes[1] = (byte)'Z'; Set(0x3C, header);
        bytes[header] = (byte)'P'; bytes[header + 1] = (byte)'E'; bytes[header + 6] = 1; bytes[header + 20] = optional;
        var options = header + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(options), 0x20B);
        Set(options + 16, address); Set(options + 112 + 8, address + table);
        var section = options + optional;
        Set(section + 12, address); Set(section + 16, 0x800); Set(section + 20, start); Set(section + 36, 0x60000020);
        bytes.AsSpan(start, 32).Fill(0xCC);
        for (var i = 0; i < imports.Length; i++)
        {
            Set(start + table + i * 20 + 12, (uint)(address + 0x400 + i * 40));
            Encoding.ASCII.GetBytes(imports[i], bytes.AsSpan(start + 0x400 + i * 40));
        }
        return bytes;
    }

    private static ProgramBinary.Facts Parse(byte[] bytes) => ProgramBinary.Parse(new MemoryStream(bytes));

    [Fact]
    public void AWholeProgramIsFineAndNamesItsLibraries()
    {
        var facts = Parse(Program("KERNEL32.dll", "core.dll"));
        Assert.False(facts.Damaged);
        Assert.Equal(["KERNEL32.dll", "core.dll"], facts.Imports);
    }

    [Fact]
    public void AnEmptyCutShortOrBlankProgramIsBroken()
    {
        var whole = Program("core.dll");
        Assert.True(Parse([]).Damaged);
        Assert.True(Parse(new byte[whole.Length]).Damaged);
        foreach (var length in new[] { 63, 100, 0x120, 0x400, whole.Length / 2, whole.Length - 1 }) Assert.True(Parse(whole[..length]).Damaged, $"cut to {length}");
        // The start was written and the rest never was, which keeps the size and the headers.
        var half = (byte[])whole.Clone(); half.AsSpan(0x400).Clear();
        Assert.True(Parse(half).Damaged);
        var header = (byte[])whole.Clone(); header.AsSpan(0x80).Clear();
        Assert.True(Parse(header).Damaged);
    }

    [Fact]
    public void WhatFollowsAProgramOrIsNotForThisWindowsIsNotDamage()
    {
        // An installer carries its data after the program.
        Assert.False(Parse([.. Program(), .. new byte[5000]]).Damaged);
        // A 16-bit program has another signature, and an MS-DOS one no second header at all.
        var old = Program(); old[0x80] = (byte)'N';
        Assert.False(Parse(old).Damaged);
        Assert.False(Parse([.. "MZ"u8, .. new byte[200]]).Damaged);
        // A library with no code to start with says nothing.
        var resources = Program(); BinaryPrimitives.WriteUInt32LittleEndian(resources.AsSpan(0x80 + 24 + 16), 0); resources.AsSpan(0x400).Clear();
        Assert.False(Parse(resources).Damaged);
    }

    [Fact]
    public void AnImportListThatMakesNoSenseEndsQuietly()
    {
        var random = new Random(5);
        for (var i = 0; i < 2000; i++)
        {
            var bytes = Program("core.dll", "other.dll");
            for (var j = 0; j < 12; j++) bytes[random.Next(64, 0x620)] = (byte)random.Next(256);
            _ = Parse(bytes);
        }
    }

    [Fact]
    public void AFileThatWasRepairedIsReadAgain()
    {
        var path = Path.Combine(folder, "widget.exe");
        var system = new WindowsInstallSystem();
        File.WriteAllBytes(path, new byte[Program().Length]);
        Assert.True(system.UninstallerDamaged(path));
        File.WriteAllBytes(path, Program("core.dll"));
        Assert.False(system.UninstallerDamaged(path));
        Assert.Equal(["core.dll"], system.LibrariesOf(path));
        File.WriteAllBytes(path, []);
        Assert.True(system.UninstallerDamaged(path));
    }

    [Fact]
    public void WindowsOwnLibrariesAreFoundAndAnInventedOneIsNot()
    {
        var system = new WindowsInstallSystem();
        var program = Path.Combine(folder, "widget.exe");
        Assert.True(system.LibraryElsewhere(program, "kernel32.dll"));
        Assert.True(system.LibraryElsewhere(program, "MSVCR90.dll"));
        Assert.False(system.LibraryElsewhere(program, "tw-no-such-library.dll"));
        Directory.CreateDirectory(Path.Combine(folder, "bin"));
        File.WriteAllBytes(Path.Combine(folder, "bin", "tw-no-such-library.dll"), []);
        Assert.True(system.LibraryElsewhere(program, "tw-no-such-library.dll"));
    }

    // ---- Programs with their own installer ----

    [Fact]
    public void AMainProgramThatIsThereButBrokenIsFound()
    {
        var pc = Pc();
        Assert.Null(Damage(pc));
        pc.BadUninstallers.Add(Exe);
        var finding = Damage(pc)!;
        Assert.Equal([Exe], finding.Damaged);
        Assert.Empty(finding.Missing!);
        Assert.Contains("widget.exe is damaged", finding.Detail);
        Assert.True(finding.CanFix);
        Assert.Equal(RepairLevel.Review, finding.Level);
        Assert.False(finding.NeedsAdmin);
    }

    [Fact]
    public void ALibraryItCannotStartWithoutIsFoundHoweverDeep()
    {
        var pc = Pc(Dll);
        pc.Linked[Exe] = ["KERNEL32.dll", "core.dll", "api-ms-win-crt-runtime-l1-1-0.dll"];
        pc.Linked[Dll] = ["deep.dll", "core.dll"];
        pc.WindowsHas.Add("KERNEL32.dll");
        Assert.Equal([Home + @"\deep.dll"], Damage(pc)!.Missing);
        pc.WindowsHas.Add("deep.dll");
        Assert.Null(Damage(pc));
        pc.BadUninstallers.Add(Dll);
        Assert.Equal([Dll], Damage(pc)!.Damaged);
    }

    [Fact]
    public void AProgramWithoutAnIconIsKnownByItsShortcut()
    {
        var pc = Pc(); pc.Programs = [Entry(icon: "")];
        pc.LinkRoots = [new(@"C:\Menu", ShortcutArea.StartMenu, false)];
        pc.LinkFiles = [new(@"C:\Menu\Widget.lnk", Exe), new(@"C:\Menu\Uninstall Widget.lnk", Home + @"\unins000.exe")];
        Assert.Empty(InstallRepair.Scan(pc).Findings);
        pc.Files.Remove(Exe);
        // It used to be called a leftover of a removed program, ticked for removal.
        Assert.Equal(RepairKind.DamagedProgram, Assert.Single(InstallRepair.Scan(pc).Findings).Kind);
    }

    [Fact]
    public void ADeadShortcutToAnOldNameDoesNotMakeAWorkingProgramDamaged()
    {
        var pc = Pc(); pc.Programs = [Entry(icon: "")];
        pc.LinkRoots = [new(@"C:\Menu", ShortcutArea.StartMenu, false)];
        pc.LinkFiles = [new(@"C:\Menu\Widget.lnk", Exe), new(@"C:\Menu\Widget Classic.lnk", Home + @"\classic.exe")];
        Assert.Equal(RepairKind.BrokenShortcut, Assert.Single(InstallRepair.Scan(pc).Findings).Kind);
    }

    [Fact]
    public void ADotNetProgramWithoutItsLibraryAndAFlutterOneWithoutItsAppCannotStart()
    {
        var pc = Pc(Home + @"\widget.runtimeconfig.json");
        Assert.Equal([Home + @"\widget.dll"], Damage(pc)!.Missing);
        pc.Files.Add(Home + @"\widget.dll");
        Assert.Null(Damage(pc));

        pc = Pc(Home + @"\flutter_windows.dll"); pc.Linked[Exe] = ["flutter_windows.dll"];
        Assert.Equal([Home + @"\data\app.so"], Damage(pc)!.Missing);
        pc.Files.Add(Home + @"\data\app.so");
        Assert.Null(Damage(pc));
    }

    [Theory]
    [InlineData("", "resources\\app.asar|ffmpeg.dll|icudtl.dat|resources.pak")]
    [InlineData("resources\\app.asar", "ffmpeg.dll|icudtl.dat|resources.pak")]
    [InlineData("ffmpeg.dll", "resources\\app.asar|icudtl.dat|resources.pak")]
    public void AnElectronProgramNeedsItsAppAndItsEngine(string gone, string there)
    {
        var pc = Pc([Home + @"\chrome_100_percent.pak", .. there.Split('|').Select(x => Path.Combine(Home, x))]);
        pc.Folders.Add(Home + @"\resources");
        pc.FolderFiles[Home + @"\resources"] = [.. pc.Files.Where(x => x.EndsWith(".asar"))];
        Assert.Equal(gone.Length == 0 ? null : Path.Combine(Home, gone), Damage(pc)?.Missing?.Single());
        // The same folder names in a program built on Chromium another way mean nothing.
        pc.Files.Add(Home + @"\libcef.dll");
        Assert.Null(Damage(pc));
    }

    // ---- Squirrel ----

    private static FakePc Squirrel(params string[] versions)
    {
        var pc = Pc(Home + @"\Update.exe");
        pc.Programs = [Entry(icon: "", uninstall: Home + @"\Update.exe")];
        pc.LinkRoots = [new(@"C:\Menu", ShortcutArea.StartMenu, false)];
        pc.LinkFiles = [new(@"C:\Menu\Widget.lnk", Home + @"\Update.exe", "--processStart \"widget.exe\"")];
        pc.SubFolders[Home] = [.. versions.Select(x => $@"{Home}\app-{x}"), Home + @"\packages"];
        return pc;
    }

    [Fact]
    public void ASquirrelProgramWithNoWorkingVersionIsFound()
    {
        var pc = Squirrel("1.9.0", "1.10.0");
        Assert.Equal([Home + @"\app-1.10.0\widget.exe"], Damage(pc)!.Missing);
        // One version that works is enough, whichever it is.
        pc.Files.Add(Home + @"\app-1.9.0\widget.exe");
        Assert.Null(Damage(pc));
        pc.BadUninstallers.Add(Home + @"\app-1.9.0\widget.exe");
        Assert.NotNull(Damage(pc));

        Assert.Equal([Home + @"\app-1.0\widget.exe"], Damage(Squirrel())!.Missing);
    }

    // ---- WinGet's portable packages ----

    private static FakePc Portable()
    {
        var pc = Pc(); pc.OnPath.Add("winget.exe");
        pc.Programs = [Entry(icon: "", uninstall: "winget uninstall --product-code Widget", winget: "Maker.Widget", portable: true)];
        pc.Portables["Widget"] = [Exe];
        return pc;
    }

    [Fact]
    public async Task APortablePackageIsPutBackByTheIdItsEntryNames()
    {
        var pc = Portable();
        Assert.Empty(InstallRepair.Scan(pc).Findings);
        pc.Files.Remove(Exe);
        var finding = Damage(pc)!;
        Assert.Equal([Exe], finding.Missing);

        var fetcher = new FakeFetcher { OnReinstall = () => pc.Files.Add(Exe) };
        var service = new RepairService(pc, RegistryRepair.User, RegistryRepair.Machine, _ => Task.CompletedTask, () => { }, new RepairHistory(folder), new FakeOps(), new FakeOps(), fetcher);
        var result = Assert.Single((await service.FixAsync([finding], "Repaired", options: new(Download: true))).Results!);
        Assert.Equal(RepairStatus.Fixed, result.Status);
        Assert.Equal(["reinstall Maker.Widget"], fetcher.Calls);
    }

    [Fact]
    public void APortablePackageWhoseFolderIsGoneIsOnlyAnEntry()
    {
        var pc = Portable();
        pc.Folders.Clear();
        var finding = Assert.Single(InstallRepair.Scan(pc).Findings);
        Assert.Equal(RepairKind.BrokenEntry, finding.Kind);
        Assert.Equal(RepairLevel.Recommended, finding.Level);
        Assert.Equal([finding.Entry!.Key], finding.Keys);
    }

    // ---- Windows Installer programs ----

    [Theory]
    [InlineData(@"C:\Py\Lib\os.py", true)]                  // Python cannot start without it
    [InlineData(@"C:\Py\Lib\test\test_os.py", false)]       // people remove these to save space
    [InlineData(@"C:\Py\Lib\idlelib\idle_test\test_x.py", false)]
    [InlineData(@"C:\Py\DLLs\_ssl.pyd", true)]
    [InlineData(@"C:\Py\readme.txt", false)]
    public void ALostScriptCountsUnlessItIsATest(string file, bool damaged) =>
        Assert.Equal(damaged, InstallRepair.LooksDamaged(new(600, [file]), _ => false));

    [Fact]
    public async Task ADamagedFileCountsAsPutBackOnlyWhenItIsWhole()
    {
        const string code = "{11111111-2222-3333-4444-555555555555}", saved = @"C:\Windows\Installer\1a.msi";
        var pc = new FakePc { Msi = [new(code, "User", "", "Widget", saved)], State = _ => 5 };
        pc.Files.UnionWith([saved, Exe, Dll]);
        pc.BadUninstallers.Add(Dll);
        var finding = new RepairFinding("files:x", RepairKind.DamagedProgram, "Widget", "", Dll, RepairLevel.Review, [], Product: pc.Msi[0], Missing: [], Damaged: [Dll]);
        var ops = new FakeOps();
        RepairService Service() => new(pc, RegistryRepair.User, RegistryRepair.Machine, _ => Task.CompletedTask, () => { }, new RepairHistory(folder), ops, ops);

        Assert.Equal(RepairStatus.NotFixed, Assert.Single((await Service().FixAsync([finding], "Repaired")).Results!).Status);
        ops.OnReinstall = () => pc.BadUninstallers.Clear();
        Assert.Equal(RepairStatus.Fixed, Assert.Single((await Service().FixAsync([finding], "Repaired")).Results!).Status);
    }

    // ---- Shortcuts ----

    [Fact]
    public void AnEmptyOrZeroedShortcutIsBrokenAndSaysItIsTheShortcut()
    {
        var empty = Path.Combine(folder, "Widget.lnk"); File.WriteAllBytes(empty, []);
        var zeroed = Path.Combine(folder, "Zeroed.lnk"); File.WriteAllBytes(zeroed, new byte[1200]);
        var other = Path.Combine(folder, "Other.lnk"); File.WriteAllBytes(other, [.. "not a shortcut"u8]);
        var read = ShortcutReader.ReadAll([empty, zeroed, other]);
        Assert.Equal([true, true, false], read.Select(x => x.Blank));

        var pc = Pc(); pc.LinkRoots = [new(folder, ShortcutArea.StartMenu, false)]; pc.LinkFiles = read;
        var findings = InstallRepair.Scan(pc).Findings;
        Assert.Equal(2, findings.Count);
        Assert.All(findings, x => { Assert.Equal(RepairKind.BrokenShortcut, x.Kind); Assert.Contains("empty or damaged", x.Detail); Assert.DoesNotContain("program this starts is gone", x.Detail); });
    }
}
