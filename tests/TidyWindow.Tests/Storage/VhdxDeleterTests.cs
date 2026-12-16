using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class VhdxDeleterTests : IDisposable
{
    private const string Local = @"C:\Users\x\AppData\Local";
    private const string Guid1 = "{11111111-2222-3333-4444-555555555555}";
    private readonly string scripts = Path.Combine(Path.GetTempPath(), "tidywindow-deleter-" + Guid.NewGuid().ToString("N"));

    public VhdxDeleterTests() => Directory.CreateDirectory(scripts);
    public void Dispose() { try { Directory.Delete(scripts, true); } catch (IOException) { } }

    /// <summary>A PC that is only a few sets and lists: which files and folders there are, what is locked, what WSL's registration holds, and every command that was run.</summary>
    private sealed class Rig
    {
        public readonly HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase), Locked = new(StringComparer.OrdinalIgnoreCase), Dirs = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Calls = [], Steps = [], RemovedFolders = [], DeletedKeys = [];
        public List<VhdxDiscovery.Distribution> Registry = [];
        public string? Default;
        public bool DefaultDeleted, DockerRunning, DeleteDoesNothing;
        public int ElevatedCalls;
        /// <summary>The disk wsl.exe removes when it unregisters successfully, like the real one.</summary>
        public string? RegisteredDisk;
        public bool UnregisterRemovesRegistration;
        public Func<string[], int> ExitCode = _ => 0;
        public Func<string, Task> OnElevated = _ => Task.CompletedTask;

        public string AddDisk(string path)
        {
            Files.Add(path);
            Dirs.Add(Path.GetDirectoryName(path)!);
            return path;
        }

        public bool ElevatedRemoves = true;

        public VhdxDeleter Deleter => new(new VhdxDeleter.Seams
        {
            Run = (file, arguments, _, _) =>
            {
                var args = arguments.ToArray();
                Calls.Add(Path.GetFileName(file) + " " + string.Join(' ', args));
                var code = ExitCode(args);
                if (code == 0 && args is ["--unregister", var name])
                {
                    if (RegisteredDisk is not null) Files.Remove(RegisteredDisk);
                    if (UnregisterRemovesRegistration) Registry.RemoveAll(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                }
                return Task.FromResult<StorageProcess.Outcome?>(new StorageProcess.Outcome(code, ""));
            },
            FileExists = Files.Contains,
            CanOpenAlone = path => !Locked.Contains(path),
            SizeOnDisk = _ => 5000,
            DeleteFile = path =>
            {
                if (Locked.Contains(path)) throw new IOException("The process cannot access the file.");
                if (!DeleteDoesNothing) Files.Remove(path);
            },
            DirectoryExists = Dirs.Contains,
            HasEntries = dir => Files.Any(x => x.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase)),
            DeleteEmptyDirectory = dir => { RemovedFolders.Add(dir); Dirs.Remove(dir); },
            IsDockerRunning = () => DockerRunning,
            LocalAppData = Local,
            ReadRegistry = () => [.. Registry],
            DeleteRegistryKey = key => { DeletedKeys.Add(key); return true; },
            ReadDefaultDistribution = () => Default,
            DeleteDefaultDistribution = () => DefaultDeleted = true,
            TerminateWait = TimeSpan.FromMilliseconds(40), UnlockWait = TimeSpan.FromMilliseconds(40), PollEvery = TimeSpan.FromMilliseconds(5),
        });

        public Task<VhdxDeleteResult> Delete(VhdxDeleteRequest request, CancellationToken token = default) =>
            Deleter.DeleteAsync(request, async (path, say, _) =>
            {
                ElevatedCalls++;
                say?.Invoke("(elevated) " + path);
                await OnElevated(path);
                if (ElevatedRemoves) { Files.Remove(path); Locked.Remove(path); }
            }, Steps.Add, token);
    }

    private static string WslDisk(string guid = Guid1) => $@"{Local}\wsl\{guid}\ext4.vhdx";

    private static VhdxDiscovery.Distribution Registered(string name, string key, string disk) => new(name, @"\\?\" + Path.GetDirectoryName(disk), 2, null, key);

    // ---- A WSL distribution ----

    [Fact]
    public async Task AWslDistributionIsStoppedUnregisteredCleanedAndItsEmptyFolderRemoved()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(WslDisk());
        rig.RegisteredDisk = disk;
        // A leftover registration (WSL kept it) that is also the default.
        rig.Registry = [Registered("Ubuntu", Guid1, disk), Registered("Debian", "{other}", @$"{Local}\wsl\{{other}}\ext4.vhdx")];
        rig.Default = Guid1.ToLowerInvariant();

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Wsl, "Ubuntu"));

        Assert.Equal(["wsl.exe --terminate Ubuntu", "wsl.exe --unregister Ubuntu"], rig.Calls.ToArray());
        Assert.Equal(5000, result.FreedBytes);
        Assert.True(result.UnregisteredWsl);
        Assert.True(result.CleanedRegistry);
        Assert.True(result.RemovedEmptyFolder);
        Assert.False(result.DetachedVhd);
        Assert.Equal([Guid1], rig.DeletedKeys.ToArray());
        Assert.True(rig.DefaultDeleted);
        Assert.Equal([Path.GetDirectoryName(disk)!], rig.RemovedFolders.ToArray());
        Assert.Equal(0, rig.ElevatedCalls);
        Assert.DoesNotContain(disk, rig.Files);
        Assert.Equal(["Stopping Ubuntu", "Unregistering Ubuntu from WSL", "Cleaning WSL registration records"], rig.Steps.ToArray());
        Assert.Contains("Unregistered from WSL", result.Detail);
        Assert.Contains("cleaned up its folder", result.Detail);
    }

    [Fact]
    public async Task ARegistrationWslAlreadyRemovedIsNotCleanedAgainAndNoStepIsAnnouncedForIt()
    {
        var rig = new Rig { UnregisterRemovesRegistration = true };
        var disk = rig.AddDisk(WslDisk());
        rig.RegisteredDisk = disk;
        rig.Registry = [Registered("Ubuntu", Guid1, disk)];
        rig.Default = Guid1;

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Wsl, "Ubuntu"));

        Assert.False(result.CleanedRegistry);
        Assert.Empty(rig.DeletedKeys);
        Assert.False(rig.DefaultDeleted);
        Assert.DoesNotContain("Cleaning WSL registration records", rig.Steps);
    }

    [Fact]
    public async Task AnotherDistributionBeingTheDefaultIsLeftAlone()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(WslDisk());
        rig.RegisteredDisk = disk;
        rig.Registry = [Registered("Ubuntu", Guid1, disk)];
        rig.Default = "{someone-else}";

        await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Wsl, "Ubuntu"));

        Assert.Equal([Guid1], rig.DeletedKeys.ToArray());
        Assert.False(rig.DefaultDeleted);
    }

    [Fact]
    public async Task WhenUnregisteringFailsWslIsShutDownAndItIsTriedOnceMore()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(WslDisk());
        rig.RegisteredDisk = disk;
        var unregisters = 0;
        rig.ExitCode = args => args is ["--unregister", _] && ++unregisters == 1 ? 1 : 0;

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Wsl, "Ubuntu"));

        Assert.Equal(["wsl.exe --terminate Ubuntu", "wsl.exe --unregister Ubuntu", "wsl.exe --shutdown", "wsl.exe --unregister Ubuntu"], rig.Calls.ToArray());
        Assert.True(result.UnregisteredWsl);
        Assert.Contains("Stopping WSL so nothing holds the disk", rig.Steps);
        Assert.Equal(0, rig.ElevatedCalls);
    }

    [Fact]
    public async Task WhenTheDiskIsLeftBehindAndHeldTheAdministratorHelperDetachesAndRemovesIt()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(WslDisk());
        // wsl.exe says yes but Windows keeps the file: it is still open (attached as a drive, say).
        rig.Locked.Add(disk);

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Wsl, "Ubuntu"));

        Assert.Equal(1, rig.ElevatedCalls);
        Assert.True(result.DetachedVhd);
        Assert.DoesNotContain(disk, rig.Files);
        // WSL was shut down once before giving up on opening it, and only then was permission asked for.
        Assert.Equal(["wsl.exe --terminate Ubuntu", "wsl.exe --unregister Ubuntu", "wsl.exe --shutdown"], rig.Calls.Take(3).ToArray());
        Assert.Contains("Detaching and removing the virtual disk", rig.Steps);
        Assert.Equal("Unregistered from WSL, detached and removed the virtual disk and cleaned up its folder.", result.Detail);
    }

    [Fact]
    public async Task ADeleteThatIsRefusedAfterTheFileLookedFreeIsAlsoHandedToTheHelper()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(@"D:\vms\mine.vhdx");
        // Free to open, but the delete itself is refused: the file is open with delete sharing off for a moment.
        var deleter = new VhdxDeleter(new VhdxDeleter.Seams
        {
            Run = (_, _, _, _) => Task.FromResult<StorageProcess.Outcome?>(new StorageProcess.Outcome(0, "")),
            FileExists = rig.Files.Contains, CanOpenAlone = _ => true, SizeOnDisk = _ => 1,
            DeleteFile = _ => throw new UnauthorizedAccessException(),
            DirectoryExists = _ => false, HasEntries = _ => false, DeleteEmptyDirectory = _ => { }, IsDockerRunning = () => false, LocalAppData = Local,
            ReadRegistry = () => [], DeleteRegistryKey = _ => true, ReadDefaultDistribution = () => null, DeleteDefaultDistribution = () => { },
            TerminateWait = TimeSpan.Zero, UnlockWait = TimeSpan.Zero, PollEvery = TimeSpan.FromMilliseconds(1),
        });
        var elevated = 0;
        var result = await deleter.DeleteAsync(new VhdxDeleteRequest(disk, VhdxKind.Custom), (path, _, _) => { elevated++; rig.Files.Remove(path); return Task.CompletedTask; }, null, CancellationToken.None);
        Assert.Equal(1, elevated);
        Assert.True(result.DetachedVhd);
    }

    // ---- Docker Desktop ----

    [Fact]
    public async Task ARunningDockerDesktopIsAskedToQuitAndNothingIsRunOrRemoved()
    {
        var rig = new Rig { DockerRunning = true };
        var disk = rig.AddDisk($@"{Local}\Docker\wsl\data\ext4.vhdx");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Docker, "docker-desktop-data")));

        Assert.Equal("Docker Desktop is running and may hold this disk. Quit Docker Desktop from the system tray, then try again.", error.Message);
        Assert.Empty(rig.Calls);
        Assert.Empty(rig.Steps);
        Assert.Equal(0, rig.ElevatedCalls);
        Assert.Contains(disk, rig.Files);
    }

    [Fact]
    public async Task AStoppedDockerDesktopDiskIsUnregisteredByItsDistributionAndRemovedWithItsFolder()
    {
        var rig = new Rig();
        var disk = rig.AddDisk($@"{Local}\Docker\wsl\data\ext4.vhdx");
        rig.RegisteredDisk = disk;

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Docker, "docker-desktop-data"));

        Assert.Equal(["wsl.exe --terminate docker-desktop-data", "wsl.exe --unregister docker-desktop-data"], rig.Calls.ToArray());
        Assert.True(result.UnregisteredWsl);
        Assert.True(result.RemovedEmptyFolder);
        Assert.Equal([$@"{Local}\Docker\wsl\data"], rig.RemovedFolders.ToArray());
    }

    [Fact]
    public async Task ADockerDiskThatIsNotADistributionIsJustRemoved()
    {
        var rig = new Rig();
        var disk = rig.AddDisk($@"{Local}\Docker\wsl\disk\docker_data.vhdx");

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Docker));

        Assert.Empty(rig.Calls);
        Assert.False(result.UnregisteredWsl);
        Assert.True(result.RemovedEmptyFolder);
        Assert.Equal("Removed the virtual disk and cleaned up its folder.", result.Detail);
    }

    // ---- A disk added by hand ----

    [Fact]
    public async Task AFreeCustomDiskIsDeletedDirectlyWithoutWslOrPermission()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(@"D:\vms\data.vhdx");

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Custom));

        Assert.Empty(rig.Calls);
        Assert.Equal(0, rig.ElevatedCalls);
        Assert.DoesNotContain(disk, rig.Files);
        Assert.False(result.UnregisteredWsl);
        Assert.False(result.DetachedVhd);
        // D:\vms is the person's own folder, empty or not.
        Assert.False(result.RemovedEmptyFolder);
        Assert.Empty(rig.RemovedFolders);
        Assert.Equal("Removed the virtual disk.", result.Detail);
    }

    [Fact]
    public async Task AMountedCustomDiskIsDetachedAndRemovedByTheHelperWithoutStoppingWsl()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(@"D:\vms\mounted.vhdx");
        rig.Locked.Add(disk);

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Custom));

        Assert.Equal(1, rig.ElevatedCalls);
        Assert.True(result.DetachedVhd);
        Assert.Empty(rig.Calls);
        Assert.Equal(["Detaching and removing the virtual disk"], rig.Steps.Where(x => !x.StartsWith("(elevated)")).ToArray());
    }

    [Fact]
    public async Task AnOrphanedRegistrationThatPointsAtACustomDiskIsCleanedToo()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(@"D:\wsl\imported\ext4.vhdx");
        rig.Registry = [Registered("Imported", "{orphan}", disk), Registered("Other", "{other}", @"D:\wsl\other\ext4.vhdx")];
        rig.Default = "{orphan}";

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Custom));

        Assert.True(result.CleanedRegistry);
        Assert.Equal(["{orphan}"], rig.DeletedKeys.ToArray());
        Assert.True(rig.DefaultDeleted);
        Assert.Empty(rig.Calls);
        Assert.Equal("Cleaned its WSL registration and removed the virtual disk.", result.Detail);
    }

    // ---- The folder is only removed when it is theirs and empty ----

    [Theory]
    [InlineData($@"{Local}\wsl\{Guid1}", true)]
    [InlineData($@"{Local}\wsl\{Guid1}\nested", true)]
    [InlineData($@"{Local}\Docker\wsl\data", true)]
    [InlineData($@"{Local}\Docker\wsl\disk\", true)]
    [InlineData($@"{Local}\wsl", false)]
    [InlineData($@"{Local}\wsl\", false)]
    [InlineData($@"{Local}\Docker\wsl", false)]
    [InlineData($@"{Local}\Docker", false)]
    [InlineData(Local, false)]
    [InlineData($@"{Local}\wslx\a", false)]
    [InlineData($@"{Local}\Docker\wslx\a", false)]
    [InlineData($@"{Local}\wsl\..\Other\a", false)]
    [InlineData($@"{Local}\Packages\CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc\LocalState", false)]
    [InlineData(@"C:\Users\x", false)]
    [InlineData(@"C:\", false)]
    [InlineData(@"D:\vms", false)]
    [InlineData("", false)]
    public void OnlyAFolderInsideWslsOrDockersOwnFoldersCanBeRemoved(string folder, bool expected) => Assert.Equal(expected, VhdxDeleter.IsManagedFolder(folder, Local));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative")]
    public void WithoutALocalAppDataNoFolderIsEverRemoved(string? localAppData) => Assert.False(VhdxDeleter.IsManagedFolder($@"{Local}\wsl\{Guid1}", localAppData));

    [Fact]
    public async Task AFolderWithAnythingElseInItStaysAndSoDoesAnyoneElsesFolder()
    {
        var rig = new Rig();
        var disk = rig.AddDisk(WslDisk());
        rig.RegisteredDisk = disk;
        rig.Files.Add(Path.Combine(Path.GetDirectoryName(disk)!, "notes.txt"));

        var result = await rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Wsl, "Ubuntu"));

        Assert.False(result.RemovedEmptyFolder);
        Assert.Empty(rig.RemovedFolders);
        Assert.Contains(Path.Combine(Path.GetDirectoryName(disk)!, "notes.txt"), rig.Files);
    }

    // ---- Refusals and checking the result ----

    [Theory]
    [InlineData(@"C:\x\a;b.vhdx", null)]
    [InlineData(@"C:\x\a""b.vhdx", null)]
    [InlineData(@"C:\x\%TEMP%.vhdx", null)]
    [InlineData(@"\\server\share\a.vhdx", null)]
    [InlineData(@"relative.vhdx", null)]
    [InlineData(@"C:\x\notes.txt", null)]
    [InlineData(@"C:\x\a.vhd", null)]
    [InlineData(@"C:\x\gone.vhdx", "Ubuntu")]
    [InlineData(@"C:\x\ok.vhdx", "a;b")]
    [InlineData(@"C:\x\ok.vhdx", "-d")]
    [InlineData(@"C:\x\ok.vhdx", "Ubuntu 22")]
    public async Task APathOrNameThatIsNotSafeIsRefusedBeforeAnythingIsRunOrRemoved(string path, string? distro)
    {
        var rig = new Rig();
        rig.Files.UnionWith([@"C:\x\a;b.vhdx", @"C:\x\a""b.vhdx", @"C:\x\%TEMP%.vhdx", @"\\server\share\a.vhdx", "relative.vhdx", @"C:\x\notes.txt", @"C:\x\a.vhd", @"C:\x\ok.vhdx"]);
        var before = rig.Files.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Delete(new VhdxDeleteRequest(path, VhdxKind.Wsl, distro)));

        Assert.Empty(rig.Calls);
        Assert.Empty(rig.Steps);
        Assert.Equal(0, rig.ElevatedCalls);
        Assert.Equal(before, rig.Files.Count);
        Assert.Empty(rig.DeletedKeys);
    }

    [Fact]
    public async Task ADiskThatIsStillThereAtTheEndIsAnErrorAndNotASuccess()
    {
        var rig = new Rig { DeleteDoesNothing = true };
        var disk = rig.AddDisk(@"D:\vms\stubborn.vhdx");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Custom)));

        Assert.Equal("The virtual disk file could not be removed. Make sure nothing is using it and try again.", error.Message);
        Assert.Empty(rig.RemovedFolders);
    }

    [Fact]
    public async Task DecliningThePermissionPromptStopsTheDeleteAndLeavesTheDisk()
    {
        var rig = new Rig { OnElevated = _ => throw new OperationCanceledException() };
        var disk = rig.AddDisk(@"D:\vms\mounted.vhdx");
        rig.Locked.Add(disk);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Delete(new VhdxDeleteRequest(disk, VhdxKind.Custom)));

        Assert.Contains(disk, rig.Files);
        Assert.Empty(rig.RemovedFolders);
    }

    // ---- The administrator half ----

    private VhdxElevatedDeleter Elevated(List<string> calls, Func<string, bool>? unlocked = null, Func<string, bool>? exists = null, Action<string>? delete = null, List<byte[]>? scriptBytes = null, List<string>? scriptText = null) =>
        new((file, arguments, _, _) =>
        {
            calls.Add(Path.GetFileName(file) + " " + string.Join(' ', arguments.Take(1)));
            var script = arguments[1];
            scriptBytes?.Add(File.ReadAllBytes(script));
            scriptText?.Add(File.ReadAllText(script));
            return Task.FromResult<StorageProcess.Outcome?>(new StorageProcess.Outcome(1, "The virtual disk is not attached."));
        }, unlocked ?? (_ => true), exists ?? File.Exists, delete ?? VhdxFiles.Delete, scripts, TimeSpan.FromMilliseconds(400));

    private string Disk(string name = "held.vhdx") { var path = Path.Combine(scripts, name); File.WriteAllText(path, "x"); return path; }

    [Fact]
    public async Task TheHelperDetachesWithATemporaryUtf16ScriptThatIsGoneAfterwardsAndDeletesTheFile()
    {
        var disk = Disk();
        var calls = new List<string>(); var bytes = new List<byte[]>(); var text = new List<string>(); var steps = new List<string>();

        // diskpart reports a failure for a disk that was never attached; that must not stop the delete.
        await Elevated(calls, scriptBytes: bytes, scriptText: text).DeleteAsync(disk, steps.Add, CancellationToken.None);

        Assert.Equal(["diskpart.exe /s"], calls.ToArray());
        Assert.Equal([0xFF, 0xFE], bytes[0].Take(2).Select(x => (int)x).ToArray());
        Assert.Equal($"select vdisk file=\"{disk}\"\r\ndetach vdisk\r\nexit\r\n", text[0]);
        Assert.Equal(VhdxElevatedDeleter.DetachScript(disk), text[0]);
        Assert.Empty(Directory.GetFiles(scripts, "tidywindow-delete-*"));
        Assert.False(File.Exists(disk));
        Assert.Equal(["Detaching virtual disk", "Removing virtual disk file"], steps.ToArray());
    }

    [Fact]
    public async Task TheHelperWaitsForWindowsToLetGoOfTheFile()
    {
        var disk = Disk();
        var asked = 0;
        await Elevated([], unlocked: _ => ++asked > 1).DeleteAsync(disk, null, CancellationToken.None);
        Assert.True(asked > 1);
        Assert.False(File.Exists(disk));
    }

    [Fact]
    public async Task AReadOnlyDiskIsStillDeleted()
    {
        var disk = Disk();
        File.SetAttributes(disk, FileAttributes.ReadOnly);
        await Elevated([]).DeleteAsync(disk, null, CancellationToken.None);
        Assert.False(File.Exists(disk));
    }

    [Fact]
    public async Task ADiskThatStaysHeldIsReportedAndKeptAndTheScriptIsStillCleanedUp()
    {
        var disk = Disk();
        var calls = new List<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Elevated(calls, unlocked: _ => false).DeleteAsync(disk, null, CancellationToken.None));
        Assert.Equal("The virtual disk is still in use. Close any virtual machine, Docker Desktop, or WSL session using it and try again.", error.Message);
        Assert.True(File.Exists(disk));
        Assert.Empty(Directory.GetFiles(scripts, "tidywindow-delete-*"));
    }

    [Fact]
    public async Task AFileThatCannotBeDeletedOrIsStillThereIsAnError()
    {
        var disk = Disk();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Elevated([], delete: _ => throw new UnauthorizedAccessException("Access denied.")).DeleteAsync(disk, null, CancellationToken.None));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Elevated([], delete: _ => { }).DeleteAsync(disk, null, CancellationToken.None));
        Assert.Contains("could not be removed", error.Message);
        Assert.True(File.Exists(disk));
    }

    [Theory]
    [InlineData("a;b.vhdx")]
    [InlineData("notes.txt")]
    [InlineData("gone.vhdx")]
    public async Task TheHelperChecksThePathItselfAndRunsNothingForABadOne(string name)
    {
        var calls = new List<string>();
        File.WriteAllText(Path.Combine(scripts, "notes.txt"), "x");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Elevated(calls).DeleteAsync(Path.Combine(scripts, name), null, CancellationToken.None));
        Assert.Empty(calls);
        Assert.True(File.Exists(Path.Combine(scripts, "notes.txt")));
    }
}
