using System.Runtime.Versioning;
using System.Security.Cryptography;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>What a sweep may change (the folder and registry rules), what a sweep does to a throwaway registry and folders, and the list of recently removed apps.</summary>
[SupportedOSPlatform("windows")]
public sealed class LeftoverSweepRulesTests : IDisposable
{
    private readonly RepairSandbox sandbox = new();
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-sweep-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { sandbox.Dispose(); try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static readonly Dictionary<string, string> Env = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SystemRoot"] = @"C:\Windows", ["ProgramData"] = @"C:\ProgramData", ["LOCALAPPDATA"] = @"C:\Users\me\AppData\Local", ["APPDATA"] = @"C:\Users\me\AppData\Roaming", ["SystemDrive"] = "C:",
        ["ProgramFiles"] = @"C:\Program Files", ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["ProgramW6432"] = @"C:\Program Files", ["USERPROFILE"] = @"C:\Users\me"
    };

    // ---- Which folders ----

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Roaming\Foo", FolderKind.AppDataFolder)]
    [InlineData(@"C:\Users\me\AppData\Roaming\Acme\Foo", FolderKind.AppDataFolder)]
    [InlineData(@"C:\Users\me\AppData\Local\Foo", FolderKind.AppDataFolder)]
    [InlineData(@"C:\Users\me\AppData\Local\Acme\Foo", FolderKind.AppDataFolder)]
    [InlineData(@"C:\Users\me\AppData\LocalLow\Foo", FolderKind.AppDataFolder)]
    [InlineData(@"C:\Users\me\AppData\LocalLow\Acme\Foo", FolderKind.AppDataFolder)]
    [InlineData(@"C:\ProgramData\Foo", FolderKind.AppDataFolder)]
    [InlineData(@"C:\ProgramData\Acme\Foo", FolderKind.AppDataFolder)]
    // Everything that is shared, or Windows', stays out of reach at either level.
    [InlineData(@"C:\Users\me\AppData\Roaming\Microsoft", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Roaming\Microsoft\Foo", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Roaming\Windows", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\Packages", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\Packages\Contoso.App_abc", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\Temp", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\Temp\foo", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\TidyWindow.Next", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\TidyWindow.Next\RepairBackups", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\Programs", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\NuGet", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Roaming\npm", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Roaming\npm-cache", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\CrashDumps", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\D3DSCache", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\Windows", FolderKind.None)]
    [InlineData(@"C:\ProgramData\Package Cache", FolderKind.None)]
    [InlineData(@"C:\ProgramData\Package Cache\NotAGuid", FolderKind.None)]
    [InlineData(@"C:\ProgramData\Microsoft\Foo", FolderKind.None)]
    [InlineData(@"C:\ProgramData\USOShared", FolderKind.None)]
    [InlineData(@"C:\ProgramData\TidyWindow.Next", FolderKind.None)]
    [InlineData(@"C:\ProgramData\Acme\TidyWindow", FolderKind.None)]
    // The roots themselves, anything deeper than the vendor level, and other drives.
    [InlineData(@"C:\Users\me\AppData\Roaming", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Local", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\LocalLow", FolderKind.None)]
    [InlineData(@"C:\ProgramData", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Roaming\Acme\Foo\Deep", FolderKind.None)]
    [InlineData(@"C:\Users\me\AppData\Roaming\..\Roaming\Microsoft", FolderKind.None)]
    [InlineData(@"D:\AppData\Roaming\Foo", FolderKind.None)]
    [InlineData(@"C:\Users\other\AppData\Roaming\Foo", FolderKind.None)]
    // The old rules are as they were.
    [InlineData(@"C:\Program Files\Ghost App", FolderKind.ProgramFolder)]
    [InlineData(@"C:\ProgramData\Package Cache\{34E4C3B0-353E-4E04-88B1-EF41B1219C86}v3.13.9", FolderKind.InstallerCache)]
    [InlineData(@"C:\Config.Msi", FolderKind.RollbackFolder)]
    public void AProgramsDataFolderMayBeSetAsideAndNothingSharedMayBe(string path, FolderKind expected) =>
        Assert.Equal(expected, RepairFolders.Classify(path, name => Env.GetValueOrDefault(name)));

    [Fact]
    public void FoldersInAProfileAreChangedByTheAccountAndFoldersInProgramDataNeedTheHelper()
    {
        Assert.False(RepairFolders.IsMachine(@"C:\Users\me\AppData\Roaming\Foo", name => Env.GetValueOrDefault(name)));
        Assert.False(RepairFolders.IsMachine(@"C:\Users\me\AppData\LocalLow\Acme\Foo", name => Env.GetValueOrDefault(name)));
        Assert.True(RepairFolders.IsMachine(@"C:\ProgramData\Foo", name => Env.GetValueOrDefault(name)));
        Assert.True(RepairFolders.IsMachine(@"C:\Program Files\Foo", name => Env.GetValueOrDefault(name)));
    }

    [Fact]
    public void TheUsersEditorTakesAProfileFolderAndTheHelpersTakesProgramData()
    {
        var roaming = Environment.GetEnvironmentVariable("APPDATA")!;
        var programData = Environment.GetEnvironmentVariable("ProgramData")!;
        var user = FileFolderEditor.User();
        var helper = FileFolderEditor.Machine();
        Assert.True(user.Allows(Path.Combine(roaming, "TwNever")));
        Assert.True(user.Allows(Path.Combine(roaming, "Acme", "TwNever")));
        Assert.False(user.Allows(Path.Combine(roaming, "Microsoft")));
        Assert.False(user.Allows(Path.Combine(programData, "TwNever")));
        Assert.True(helper.Allows(Path.Combine(programData, "TwNever")));
        Assert.False(helper.Allows(Path.Combine(roaming, "TwNever")));
        Assert.False(helper.Allows(Path.Combine(programData, "Package Cache", "NotAGuid")));
        Assert.False(helper.Allows(Path.Combine(programData, "Microsoft")));
    }

    // ---- Which registry keys and values ----

    [Theory]
    [InlineData(@"HKCU\SOFTWARE\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Acme\Foo")]
    [InlineData(@"HKCU\SOFTWARE\WOW6432Node\Foo")]
    [InlineData(@"HKCU\SOFTWARE\WOW6432Node\Acme\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\Acme\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\WOW6432Node\Acme\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{GUID}")]
    public void AProgramsOwnKeysMayBeRemovedByTheUser(string path) => Assert.True(RegistryRepair.User.IsAllowed(path), path);

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Acme\Foo")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Foo")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Acme\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{GUID}")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Rollback")]
    public void AProgramsOwnKeysMayBeRemovedByTheHelper(string path) => Assert.True(RegistryRepair.Machine.IsAllowed(path), path);

    [Theory]
    [InlineData(@"HKCU\SOFTWARE")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKCU\SOFTWARE\Classes\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Policies\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Windows\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Windows NT\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Clients\Foo")]
    [InlineData(@"HKCU\SOFTWARE\RegisteredApplications")]
    [InlineData(@"HKCU\SOFTWARE\WOW6432Node")]
    [InlineData(@"HKCU\SOFTWARE\ODBC\Foo")]
    [InlineData(@"HKCU\SOFTWARE\AppDataLow\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Intel\Foo")]
    [InlineData(@"HKCU\SOFTWARE\AMD\Foo")]
    [InlineData(@"HKCU\SOFTWARE\TidyWindow.Next")]
    [InlineData(@"HKCU\SOFTWARE\TidyWindow.Next\Settings")]
    [InlineData(@"HKCU\SOFTWARE\Acme\Foo\Deep")]
    [InlineData(@"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\Microsoft\Foo")]
    [InlineData(@"HKCU\SOFTWARE\Foo\..\Microsoft")]
    [InlineData(@"HKCU\Environment")]
    [InlineData(@"HKU\.DEFAULT\SOFTWARE\Foo")]
    public void NothingWindowsOrADriverOwnsMayBeRemovedByTheUser(string path) => Assert.False(RegistryRepair.User.IsAllowed(path), path);

    [Theory]
    [InlineData(@"HKLM\SOFTWARE")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKLM\SOFTWARE\Policies\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft\Windows")]
    [InlineData(@"HKLM\SOFTWARE\NVIDIA Corporation")]
    [InlineData(@"HKLM\SOFTWARE\NVIDIA Corporation\Global")]
    [InlineData(@"HKLM\SOFTWARE\Khronos\Vulkan")]
    [InlineData(@"HKLM\SOFTWARE\Intel\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Clients\Mail")]
    [InlineData(@"HKLM\SOFTWARE\RegisteredApplications")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Foo")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Classes")]
    [InlineData(@"HKLM\SOFTWARE\TidyWindow.Next")]
    [InlineData(@"HKLM\SOFTWARE\Acme\Foo\Deep")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Foo")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer")]
    public void NothingWindowsOrADriverOwnsMayBeRemovedByTheHelper(string path) => Assert.False(RegistryRepair.Machine.IsAllowed(path), path);

    [Fact]
    public void TheWindowsKeysOfRepairsStayExactlyAsNarrowAsTheyWere()
    {
        Assert.False(RegistryRepair.Machine.IsAllowed(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer"));
        Assert.False(RegistryRepair.Machine.IsAllowed(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData"));
        Assert.False(RegistryRepair.Machine.IsAllowed(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"));
        Assert.False(RegistryRepair.Machine.IsAllowed(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Foo"));
    }

    [Theory]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Foo")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "Foo Bar")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store", @"C:\Program Files\Foo\foo.exe")]
    public void AStartupOrCompatibilityEntryMayBeRemovedByTheUser(string key, string name) => Assert.True(RegistryRepair.User.IsValueRemovable(key, name));

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Foo")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "Foo")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "Foo")]
    public void AStartupEntryMayBeRemovedByTheHelper(string key, string name) => Assert.True(RegistryRepair.Machine.IsValueRemovable(key, name));

    [Theory]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\Sub", "Foo")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Run", "Foo")]
    [InlineData(@"HKCU\SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Run", "Foo")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\..\Policies", "Foo")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store", "x")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell")]
    public void NoOtherValueMayBeRemoved(string key, string name)
    {
        Assert.False(RegistryRepair.User.IsValueRemovable(key, name), key);
        Assert.False(RegistryRepair.Machine.IsValueRemovable(key, name), key);
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(@"HKCU\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store")]
    public void AStartupOrCompatibilityValueCanOnlyBeTakenOutNeverWritten(string key)
    {
        sandbox.Put(key, ("Existing", "x"));
        var repair = sandbox.Elevated();
        Assert.False(repair.IsValueAllowed(key, "Evil"));
        Assert.Throws<InvalidOperationException>(() => repair.SetText(key, "Evil", @"C:\evil.exe"));
        Assert.Throws<InvalidOperationException>(() => repair.RemoveMultiStringItem(key, "Evil", "x"));
        Assert.False(sandbox.HasValue(key, "Evil"));
        // Taking one out copies it first, and the copy puts it back without the list having to be on the key list.
        var copy = repair.DeleteValue(key, "Existing")!;
        Assert.True(copy.ValuesOnly);
        Assert.True(repair.CanRestore(copy));
        Assert.True(sandbox.Has(key));
        repair.Restore(copy);
        Assert.True(sandbox.HasValue(key, "Existing"));
        // A copy that names a value of another list is refused.
        Assert.False(repair.CanRestore(copy with { Path = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer" }));
    }

    [Fact]
    public void TheHelperMayDoWhatBothListsAllow()
    {
        var elevated = RegistryRepair.Elevated(RepairSandbox.Sid);
        Assert.True(elevated.IsAllowed(@"HKLM\SOFTWARE\Acme\Foo"));
        Assert.True(elevated.IsAllowed(@"HKCU\SOFTWARE\Acme\Foo"));
        Assert.True(elevated.IsAllowed($@"HKU\{RepairSandbox.Sid}\SOFTWARE\Acme\Foo"));
        Assert.False(elevated.IsAllowed(@"HKU\S-1-5-21-9-9-9-9\SOFTWARE\Acme\Foo"));
        Assert.False(elevated.IsAllowed(@"HKLM\SOFTWARE\Microsoft\Foo"));
        Assert.True(elevated.IsValueRemovable(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Foo"));
        Assert.True(elevated.IsValueRemovable($@"HKU\{RepairSandbox.Sid}\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Foo"));
        // A startup list's value can be taken out and put back, never written: no helper may start a program at every sign-in.
        Assert.False(elevated.IsValueAllowed(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Foo"));
        Assert.False(elevated.IsValueAllowed($@"HKU\{RepairSandbox.Sid}\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Foo"));
    }

    // ---- Sweeping ----

    private static string UserData => Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA")!, "TwSweep");
    private const string Run = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    private static LeftoverFinding F(LeftoverKind kind, LeftoverArea area, string path, string? value = null, long size = 0, bool admin = false) =>
        new(Guid.NewGuid().ToString("N")[..10], "Foo Tool", kind, area, path, value, size, 0, null, LeftoverConfidence.High, 8, [new(8, "test")], admin, true);

    private RepairService Service(HashSet<string> folders, HashSet<string> links, int[]? unlocks = null, MemoryFolders? user = null, MemoryFolders? machine = null, RepairHistory? history = null) =>
        new(new FakePc(), sandbox.User(), sandbox.Elevated(), _ => { if (unlocks is not null) unlocks[0]++; return Task.CompletedTask; }, () => { }, history ?? new RepairHistory(Path.Combine(folder, "history")),
            userLinks: new MemoryLinks(links), machineLinks: new MemoryLinks(links), userFolders: user ?? new MemoryFolders(folders), machineFolders: machine ?? new MemoryFolders(folders));

    private (LeftoverFinding[] Findings, HashSet<string> Folders, HashSet<string> Links) Setup()
    {
        var userFolder = Path.Combine(UserData, "Roaming Foo");
        var machineFolder = @"C:\ProgramData\TwSweep\Foo";
        var link = Path.Combine(folder, "Menu", "Foo Tool.lnk");
        sandbox.Put(@"HKCU\SOFTWARE\Acme\Foo Tool", ("Theme", "dark"));
        sandbox.Put(@"HKCU\SOFTWARE\Acme\Foo Tool\Sub", ("Deep", "yes"));
        sandbox.Put(@"HKLM\SOFTWARE\WOW6432Node\FooTool", ("InstallDir", @"C:\Gone"));
        sandbox.Put(Run, ("FooTool", @"C:\Gone\foo.exe"), ("Keep", @"C:\Keep\keep.exe"));
        var findings = new[]
        {
            F(LeftoverKind.Folder, LeftoverArea.AppDataRoaming, userFolder, size: 300_000_000),
            F(LeftoverKind.Folder, LeftoverArea.ProgramData, machineFolder, size: 112_000_000, admin: true),
            F(LeftoverKind.Shortcut, LeftoverArea.Shortcuts, link),
            F(LeftoverKind.RegistryKey, LeftoverArea.RegistrySoftware, @"HKCU\SOFTWARE\Acme\Foo Tool"),
            F(LeftoverKind.RegistryKey, LeftoverArea.RegistrySoftware, @"HKLM\SOFTWARE\WOW6432Node\FooTool", admin: true),
            F(LeftoverKind.RegistryValue, LeftoverArea.RegistryStartup, Run, "FooTool")
        };
        return (findings, [userFolder, machineFolder], [link]);
    }

    [Fact]
    public async Task ASweepSetsFoldersAndShortcutsAsideBacksUpKeysAndSaysSo()
    {
        var (findings, folders, links) = Setup();
        var unlocks = new[] { 0 };
        var service = Service(folders, links, unlocks);
        var before = sandbox.Dump();

        var outcome = await service.SweepLeftoversAsync(findings, "Swept leftovers of Foo Tool");

        Assert.Equal(6, outcome.Fixed);
        Assert.Empty(outcome.Problems);
        Assert.Empty(folders);
        Assert.Empty(links);
        Assert.Equal(1, unlocks[0]);
        Assert.Equal($"Set 2 folders aside to Quarantine ({StorageText.Size(412_000_000)}), moved 1 shortcut to Quarantine and backed up 2 registry keys and 1 startup or compatibility entry to Undo.", outcome.Summary);
        Assert.False(sandbox.Has(@"HKCU\SOFTWARE\Acme\Foo Tool"));
        Assert.False(sandbox.Has(@"HKLM\SOFTWARE\WOW6432Node\FooTool"));
        Assert.False(sandbox.HasValue(Run, "FooTool"));
        // The rest of the shared list stays, and so does the list.
        Assert.True(sandbox.HasValue(Run, "Keep"));
        Assert.Equal(6, outcome.Results!.Count);

        // Everything swept is in the two tabs: folders and the shortcut in Quarantine, the keys in the saved repair.
        var quarantine = service.Quarantine();
        Assert.Equal(2, quarantine.Count(x => x.Kind == QuarantineKind.Folder));
        Assert.Single(quarantine, x => x.Kind == QuarantineKind.Shortcut);
        Assert.Equal(3, outcome.Batch!.Keys.Count);
        Assert.Single(outcome.Batch.Keys, x => x.ValuesOnly);
        Assert.NotNull(outcome.Batch.Keys.First(x => !x.ValuesOnly).Sddl);

        // One undo puts all of it back.
        var undone = await service.UndoAsync(outcome.Batch);
        Assert.True(undone.Complete, string.Join("; ", undone.Problems));
        Assert.Equal(2, folders.Count);
        Assert.Single(links);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public async Task AFolderKeptFromQuarantineComesBackAndOneRemovedIsDeletedForGood()
    {
        var (findings, folders, links) = Setup();
        var user = new MemoryFolders(folders);
        var history = new RepairHistory(Path.Combine(folder, "history"));
        var service = Service(folders, links, user: user, machine: user, history: history);
        var outcome = await service.SweepLeftoversAsync(findings, "Swept");
        var items = service.Quarantine();
        var first = items.First(x => x.Kind == QuarantineKind.Folder && x.Original.Contains("Roaming Foo"));
        var second = items.First(x => x.Kind == QuarantineKind.Folder && x.Original.Contains("ProgramData"));

        Assert.Equal(1, (await service.ResolveAsync([first], keep: true)).Done);
        Assert.Contains(first.Original, folders);
        Assert.Equal(1, (await service.ResolveAsync([second], keep: false)).Done);
        Assert.Contains(second.Original, user.Discarded);
        Assert.DoesNotContain(second.Original, folders);

        // What was kept or removed has left the saved repair; the registry part is still there to undo.
        var batch = service.Quarantine();
        Assert.DoesNotContain(batch, x => x.Kind == QuarantineKind.Folder);
        var undone = await service.UndoAsync(history.All().Single(x => x.Id == outcome.Batch!.Id));
        Assert.True(undone.Complete, string.Join("; ", undone.Problems));
        Assert.True(sandbox.Has(@"HKCU\SOFTWARE\Acme\Foo Tool"));
    }

    [Fact]
    public async Task OneLeftoverThatCannotBeSweptIsReportedAndTheRestAreStillSweptAndKeptForUndo()
    {
        var (findings, folders, links) = Setup();
        var user = new MemoryFolders(folders) { FailAside = path => path.Contains("Roaming Foo") };
        var service = Service(folders, links, user: user, machine: new MemoryFolders(folders));
        var before = sandbox.Dump();

        var outcome = await service.SweepLeftoversAsync(findings, "Swept");

        Assert.Equal(5, outcome.Fixed);
        Assert.Single(outcome.Problems);
        Assert.Contains("Windows said no", outcome.Problems[0]);
        Assert.Contains(findings[0].Path, folders);
        Assert.Contains(outcome.Results!, x => x.Status == RepairStatus.NotFixed);
        Assert.NotNull(outcome.Batch);
        Assert.DoesNotContain(@"Roaming Foo", outcome.Summary!);

        var undone = await service.UndoAsync(outcome.Batch);
        Assert.True(undone.Complete, string.Join("; ", undone.Problems));
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public async Task APartialUndoOfASweepIsRolledBackSoNothingIsHalfPutBack()
    {
        var (findings, folders, links) = Setup();
        var machine = new MemoryFolders(folders);
        var service = Service(folders, links, machine: machine);
        var outcome = await service.SweepLeftoversAsync(findings, "Swept");
        machine.FailPutBack = path => path.Contains("ProgramData");
        var afterSweep = sandbox.Dump();

        var undone = await service.UndoAsync(outcome.Batch!);

        Assert.False(undone.Complete);
        Assert.Empty(folders);
        RepairSandbox.AssertSame(afterSweep, sandbox.Dump());
        Assert.Contains(service.Quarantine(), x => x.Kind == QuarantineKind.Folder);
    }

    [Fact]
    public async Task TheAdministratorPromptIsOnlyAskedForWhenSomethingSweptNeedsIt()
    {
        sandbox.Put(@"HKCU\SOFTWARE\Acme\Foo Tool", ("Theme", "dark"));
        var unlocks = new[] { 0 };
        var service = Service([], [], unlocks);
        var outcome = await service.SweepLeftoversAsync([F(LeftoverKind.RegistryKey, LeftoverArea.RegistrySoftware, @"HKCU\SOFTWARE\Acme\Foo Tool")], "Swept");
        Assert.Equal(0, unlocks[0]);
        Assert.Equal(1, outcome.Fixed);
        Assert.Equal("Backed up 1 registry key to Undo.", outcome.Summary);
    }

    [Fact]
    public async Task TheLastValueOfAStartupListIsRemovedWithoutRemovingTheListAndUndoPutsItBack()
    {
        sandbox.Put(Run, ("FooTool", @"C:\Gone\foo.exe"));
        var service = Service([], []);
        var before = sandbox.Dump();
        var outcome = await service.SweepLeftoversAsync([F(LeftoverKind.RegistryValue, LeftoverArea.RegistryStartup, Run, "FooTool")], "Swept");
        Assert.Equal(1, outcome.Fixed);
        Assert.False(sandbox.HasValue(Run, "FooTool"));
        Assert.True(sandbox.Has(Run));
        Assert.True((await service.UndoAsync(outcome.Batch!)).Complete);
        RepairSandbox.AssertSame(before, sandbox.Dump());
    }

    [Fact]
    public async Task AKeyThatIsNotOnTheListIsRefusedWhateverTheFindingSays()
    {
        sandbox.Put(@"HKLM\SOFTWARE\Microsoft\Foo", ("A", "1"));
        sandbox.Put(@"HKCU\SOFTWARE\Policies\Foo", ("A", "1"));
        var service = Service([], []);
        var outcome = await service.SweepLeftoversAsync([F(LeftoverKind.RegistryKey, LeftoverArea.RegistrySoftware, @"HKLM\SOFTWARE\Microsoft\Foo", admin: true), F(LeftoverKind.RegistryKey, LeftoverArea.RegistrySoftware, @"HKCU\SOFTWARE\Policies\Foo")], "Swept");
        Assert.Equal(0, outcome.Fixed);
        Assert.Equal(2, outcome.Problems.Count);
        Assert.True(sandbox.Has(@"HKLM\SOFTWARE\Microsoft\Foo"));
        Assert.True(sandbox.Has(@"HKCU\SOFTWARE\Policies\Foo"));
        Assert.Null(outcome.Batch);
    }

    private static string Hash(string root) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Concat(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(x => Path.GetRelativePath(root, x) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(x))))))));

    [Fact]
    public async Task RealFoldersMoveToQuarantineAndComeBackByteForByteOrAreDeletedForGood()
    {
        var allowed = Path.Combine(folder, "Data");
        var keep = Path.Combine(allowed, "Keep Me");
        var drop = Path.Combine(allowed, "Drop Me");
        foreach (var path in new[] { keep, drop })
        {
            Directory.CreateDirectory(Path.Combine(path, "deep", "er"));
            File.WriteAllBytes(Path.Combine(path, "a.bin"), [1, 2, 3, 250, 0, 7]);
            File.WriteAllText(Path.Combine(path, "deep", "er", "b.txt"), "hello " + path);
        }
        var hash = Hash(keep);
        var editor = new FileFolderEditor(path => ShortcutPlaces.Under(path, allowed));
        var history = new RepairHistory(Path.Combine(folder, "TidyWindow.Next", "RepairBackups"));
        var service = new RepairService(new FakePc(), sandbox.User(), sandbox.Elevated(), _ => Task.CompletedTask, () => { }, history, userFolders: editor, machineFolders: editor);

        var outcome = await service.SweepLeftoversAsync([F(LeftoverKind.Folder, LeftoverArea.AppDataRoaming, keep), F(LeftoverKind.Folder, LeftoverArea.AppDataRoaming, drop)], "Swept");

        Assert.Equal(2, outcome.Fixed);
        Assert.False(Directory.Exists(keep));
        Assert.False(Directory.Exists(drop));
        var items = service.Quarantine();
        Assert.Equal(2, items.Count);
        Assert.All(items, x => Assert.True(Directory.Exists(x.Folder!.Stored)));

        Assert.Equal(1, (await service.ResolveAsync([items.Single(x => x.Original == keep)], keep: true)).Done);
        Assert.Equal(hash, Hash(keep));
        var gone = items.Single(x => x.Original == drop);
        Assert.Equal(1, (await service.ResolveAsync([gone], keep: false)).Done);
        Assert.False(Directory.Exists(gone.Folder!.Stored));
        Assert.False(Directory.Exists(drop));
    }

    [Fact]
    public async Task ASweepThatIsStoppedBeforeItChangesAnythingSaysNothingWasChanged()
    {
        sandbox.Put(@"HKCU\SOFTWARE\Acme\Foo Tool", ("Theme", "dark"));
        var service = Service([], []);
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.SweepLeftoversAsync([F(LeftoverKind.RegistryKey, LeftoverArea.RegistrySoftware, @"HKCU\SOFTWARE\Acme\Foo Tool")], "Swept", source.Token));
        Assert.True(sandbox.Has(@"HKCU\SOFTWARE\Acme\Foo Tool"));
    }

    // ---- Recently removed apps ----

    private static UninstalledAppFingerprint App(string name, string location, DateTimeOffset at) => new("id-" + name + location.Length, name, "Acme", location, "", "", "", "", "", [], at);

    [Fact]
    public void RemovedAppsAreKeptBetweenRunsNewestFirstAndOneAppIsKeptOnce()
    {
        var path = Path.Combine(folder, "recent.json");
        var now = DateTimeOffset.Now;
        var store = new RecentUninstallStore(path, () => now);
        store.Add(App("Foo Tool 1.0", @"C:\Program Files\Foo", now.AddDays(-3)));
        store.Add(App("Bar", @"C:\Program Files\Bar", now.AddDays(-1)));
        store.Add(App("Foo Tool 2.0 (64-bit)", @"C:\Program Files\Foo", now.AddDays(-2)));
        var again = new RecentUninstallStore(path, () => now).Recent();
        Assert.Equal(["Bar", "Foo Tool 2.0 (64-bit)"], again.Select(x => x.Name));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public void AppsRemovedMoreThanThirtyDaysAgoAreForgottenAndAtMostFiftyAreKept()
    {
        var now = DateTimeOffset.Now;
        var store = new RecentUninstallStore(Path.Combine(folder, "recent.json"), () => now);
        store.Add(App("Old", @"C:\Old", now.AddDays(-31)));
        store.Add(App("Fresh", @"C:\Fresh", now.AddDays(-29)));
        Assert.Equal(["Fresh"], store.Recent().Select(x => x.Name));
        for (var i = 0; i < 60; i++) store.Add(App("Application " + new string((char)('a' + i % 26), 3 + i / 26), @"C:\Apps\A" + i, now.AddMinutes(-i)));
        var kept = store.Recent();
        Assert.Equal(RecentUninstallStore.Limit, kept.Count);
        Assert.Equal(kept.OrderByDescending(x => x.UninstalledAt).Select(x => x.Id), kept.Select(x => x.Id));
    }

    [Fact]
    public void AnAppCanBeForgottenAndAnUnreadableFileIsAnEmptyList()
    {
        var path = Path.Combine(folder, "recent.json");
        var now = DateTimeOffset.Now;
        var store = new RecentUninstallStore(path, () => now);
        var app = App("Foo", @"C:\Foo", now);
        store.Add(app);
        store.Remove(app.Id);
        Assert.Empty(store.Recent());
        store.Add(app);
        store.Clear();
        Assert.Empty(store.Recent());
        Directory.CreateDirectory(folder);
        File.WriteAllText(path, "{ not json");
        Assert.Empty(store.Recent());
        store.Add(app);
        Assert.Single(store.Recent());
    }

    [Fact]
    public void WhatAnUninstallIsAboutToRemoveIsCapturedFromThePackageAndItsListEntry()
    {
        var program = Path.Combine(folder, "Program Files", "Foo");
        Directory.CreateDirectory(Path.Combine(program, "bin"));
        File.WriteAllText(Path.Combine(program, "foo.exe"), "x");
        File.WriteAllText(Path.Combine(program, "FooHelper.exe"), "x");
        File.WriteAllText(Path.Combine(program, "lib.dll"), "x");
        File.WriteAllText(Path.Combine(program, "bin", "nested.exe"), "x");
        const string code = "{11111111-2222-3333-4444-555555555555}";
        var pc = new FakePc();
        pc.Folders.Add(program);
        pc.Programs.Add(new($@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{code}", "Foo", "1.0", "Acme Inc.", "MsiExec.exe /X" + code, "", program, @"C:\icons\foo.ico", true, false, false, false));
        var package = new ManagedPackage(ManagerKind.Winget, @"ARP\Machine\X64\" + code, "Foo", "1.0");

        var captured = RecentUninstallStore.CaptureFingerprint(package, pc, DateTimeOffset.Now)!;

        Assert.Equal("Foo", captured.Name);
        Assert.Equal("Acme Inc.", captured.Publisher);
        Assert.Equal(program, captured.InstallLocation);
        Assert.Equal(code, captured.ProductCode);
        Assert.EndsWith(code, captured.UninstallKey);
        Assert.Equal(@"C:\icons\foo.ico", captured.DisplayIcon);
        Assert.Equal(@"ARP\Machine\X64\" + code, captured.PackageId);
        Assert.Equal(["foo", "FooHelper"], captured.ExecutableNames.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Null(RecentUninstallStore.CaptureFingerprint(null, pc));
    }
}
