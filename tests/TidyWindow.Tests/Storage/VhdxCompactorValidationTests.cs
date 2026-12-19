using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class VhdxCompactorValidationTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-compact-" + Guid.NewGuid().ToString("N"));

    public VhdxCompactorValidationTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private static string? Check(string? path) => VhdxPathValidator.Validate(path, _ => true);

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Docker\wsl\data\ext4.vhdx")]
    [InlineData(@"D:\wsl\My Distro\disk.VHDX")]
    [InlineData(@"E:\a-b_c.d\ext4.vhdx")]
    public void APlainFullPathToADiskIsAccepted(string path) => Assert.Null(Check(path));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"ext4.vhdx")]
    [InlineData(@"..\ext4.vhdx")]
    [InlineData(@"\\server\share\ext4.vhdx")]
    [InlineData(@"\\?\C:\x\ext4.vhdx")]
    [InlineData(@"C:\x\ext4.vhd")]
    [InlineData(@"C:\x\ext4.txt")]
    [InlineData(@"C:\x\ext4")]
    public void AnythingThatIsNotAFullLocalPathToAVhdxIsRefused(string? path) => Assert.NotNull(Check(path));

    [Theory]
    [InlineData("C:\\x\\a\".vhdx")]
    [InlineData("C:\\x\\a;b.vhdx")]
    [InlineData("C:\\x\\a\nb.vhdx")]
    [InlineData("C:\\x\\a\rb.vhdx")]
    [InlineData("C:\\x\\a\0b.vhdx")]
    [InlineData("C:\\x\\a\tb.vhdx")]
    [InlineData("C:\\x\\a>b.vhdx")]
    [InlineData("C:\\x\\a<b.vhdx")]
    [InlineData("C:\\x\\a|b.vhdx")]
    [InlineData("C:\\x\\a&b.vhdx")]
    [InlineData("C:\\x\\a%b%.vhdx")]
    [InlineData("C:\\x\\a^b.vhdx")]
    [InlineData("C:\\x\\a`b.vhdx")]
    public void ACharacterAScriptCouldReadAsSomethingElseIsRefused(string path) => Assert.NotNull(Check(path));

    [Fact]
    public void ADiskThatIsNotThereIsRefused()
    {
        Assert.NotNull(VhdxPathValidator.Validate(Path.Combine(folder, "missing.vhdx")));
        var real = Path.Combine(folder, "real.vhdx");
        File.WriteAllText(real, "x");
        Assert.Null(VhdxPathValidator.Validate(real));
    }

    [Theory]
    [InlineData("Ubuntu", true)]
    [InlineData("Ubuntu-22.04", true)]
    [InlineData("docker-desktop_data", true)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    [InlineData("a;b", false)]
    [InlineData("-d", false)]
    [InlineData("x\"y", false)]
    [InlineData("a\nb", false)]
    public void ADistributionNameIsAPlainName(string name, bool fine) => Assert.Equal(fine, VhdxPathValidator.ValidateDistro(name) is null);

    [Fact]
    public void NoDistributionIsFine() => Assert.Null(VhdxPathValidator.ValidateDistro(null));

    [Fact]
    public void TheScriptSelectsAttachesReadOnlyCompactsAndDetaches()
    {
        Assert.Equal("select vdisk file=\"C:\\x\\ext4.vhdx\"\r\nattach vdisk readonly\r\ncompact vdisk\r\ndetach vdisk\r\nexit\r\n", VhdxCompactor.DiskpartScript(@"C:\x\ext4.vhdx", attachReadOnly: true));
        Assert.Equal("select vdisk file=\"C:\\x\\ext4.vhdx\"\r\ncompact vdisk\r\nexit\r\n", VhdxCompactor.DiskpartScript(@"C:\x\ext4.vhdx", attachReadOnly: false));
    }

    // ---- The steps, in order, with the programs they would run replaced by a recorder ----

    private sealed class Recorder
    {
        public readonly List<string> Calls = [];
        public readonly List<string> Scripts = [];
        public readonly List<string> Said = [];
        public Func<string, int> Exit = _ => 0;
        public long Size = 10_000;
        public int LockedPolls;

        public Task<StorageProcess.Outcome?> Run(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken token)
        {
            var name = Path.GetFileName(file);
            var line = name + " " + string.Join(' ', arguments);
            Calls.Add(line);
            if (name == "diskpart.exe") Scripts.Add(File.ReadAllText(arguments[1]));
            var code = Exit(line);
            // A successful compaction is what makes the file smaller.
            if (name == "diskpart.exe" && code == 0 && Scripts[^1].Contains("compact vdisk")) Size = 4_000;
            return Task.FromResult<StorageProcess.Outcome?>(new StorageProcess.Outcome(code, ""));
        }
    }

    // The limit is wall-clock time, so a test that expects the disk to be freed must not race it: on a loaded CI runner
    // two 250 ms waits once took longer than 5 s. A generous default makes success depend only on the poll count; the
    // test that expects the lock to hold passes its own short limit.
    private VhdxCompactor Compactor(Recorder recorder, TimeSpan? unlockLimit = null) =>
        new(recorder.Run, _ => recorder.LockedPolls-- <= 0, _ => recorder.Size, folder, unlockLimit ?? TimeSpan.FromMinutes(2));

    private string Disk()
    {
        var path = Path.Combine(folder, "ext4.vhdx");
        File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public async Task TheStepsRunInTheSafeOrderAndTheDiskGetsSmaller()
    {
        var recorder = new Recorder();
        var path = Disk();
        var result = await Compactor(recorder).CompactAsync(new VhdxCompactRequest(path, "Ubuntu"), recorder.Said.Add, CancellationToken.None);

        Assert.Equal(3, recorder.Calls.Count);
        Assert.Equal("wsl.exe -d Ubuntu -u root -- fstrim -a", recorder.Calls[0]);
        Assert.Equal("wsl.exe --shutdown", recorder.Calls[1]);
        Assert.StartsWith("diskpart.exe /s ", recorder.Calls[2]);
        Assert.Contains($"select vdisk file=\"{path}\"", recorder.Scripts[0]);
        Assert.Contains("attach vdisk readonly", recorder.Scripts[0]);
        Assert.Equal(10_000, result.BeforeBytes);
        Assert.Equal(4_000, result.AfterBytes);
        Assert.Equal(6_000, result.ReclaimedBytes);
        Assert.True(result.Trimmed);
        Assert.Equal(3, recorder.Said.Count);
        // The script is not left behind for anyone to read or reuse.
        Assert.Empty(Directory.GetFiles(folder, "tidywindow-*.txt"));
    }

    [Fact]
    public async Task ATrimThatCannotRunIsTriedAgainAndThenGivenUpOnWithoutStoppingTheCompaction()
    {
        var recorder = new Recorder { Exit = line => line.Contains("fstrim") ? 1 : 0 };
        var result = await Compactor(recorder).CompactAsync(new VhdxCompactRequest(Disk(), "Ubuntu"), null, CancellationToken.None);
        Assert.Equal("wsl.exe -d Ubuntu -u root -- fstrim /", recorder.Calls[1]);
        Assert.False(result.Trimmed);
        Assert.Equal(6_000, result.ReclaimedBytes);
    }

    [Fact]
    public async Task WithoutADistributionOrWhenAskedNotToNothingIsTrimmed()
    {
        var withoutName = new Recorder();
        Assert.False((await Compactor(withoutName).CompactAsync(new VhdxCompactRequest(Disk(), null), null, CancellationToken.None)).Trimmed);
        Assert.DoesNotContain(withoutName.Calls, x => x.Contains("fstrim"));

        var declined = new Recorder();
        await Compactor(declined).CompactAsync(new VhdxCompactRequest(Disk(), "Ubuntu", Trim: false), null, CancellationToken.None);
        Assert.DoesNotContain(declined.Calls, x => x.Contains("fstrim"));
    }

    [Fact]
    public async Task IfAttachingReadOnlyFailsTheDiskIsCompactedWithoutIt()
    {
        var recorder = new Recorder();
        recorder.Exit = line => line.StartsWith("diskpart") && recorder.Scripts.Count == 1 ? 1 : 0;
        var result = await Compactor(recorder).CompactAsync(new VhdxCompactRequest(Disk(), null), null, CancellationToken.None);
        Assert.Equal(2, recorder.Scripts.Count);
        Assert.Contains("attach vdisk readonly", recorder.Scripts[0]);
        Assert.DoesNotContain("attach", recorder.Scripts[1]);
        Assert.Equal(6_000, result.ReclaimedBytes);
    }

    [Fact]
    public async Task IfBothWaysFailTheDiskIsLetGoOfAndTheErrorIsPlain()
    {
        var recorder = new Recorder { Exit = line => line.StartsWith("diskpart") ? 1 : 0 };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Compactor(recorder).CompactAsync(new VhdxCompactRequest(Disk(), null), null, CancellationToken.None));
        Assert.Contains("could not compact", error.Message);
        // The last thing run is the one that detaches, so a half-done attempt cannot leave the disk locked.
        Assert.Equal(3, recorder.Scripts.Count);
        Assert.Equal("detach vdisk", recorder.Scripts[^1].Split("\r\n")[1]);
        Assert.Empty(Directory.GetFiles(folder, "tidywindow-*.txt"));
    }

    [Fact]
    public async Task ADiskThatStaysLockedIsNotTouched()
    {
        var recorder = new Recorder { LockedPolls = int.MaxValue };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Compactor(recorder, TimeSpan.FromMilliseconds(300)).CompactAsync(new VhdxCompactRequest(Disk(), null), null, CancellationToken.None));
        Assert.Contains("still in use", error.Message);
        Assert.DoesNotContain(recorder.Calls, x => x.StartsWith("diskpart"));
    }

    [Fact]
    public async Task ADiskThatIsFreedAfterAMomentIsWaitedFor()
    {
        var recorder = new Recorder { LockedPolls = 2 };
        await Compactor(recorder).CompactAsync(new VhdxCompactRequest(Disk(), null), null, CancellationToken.None);
        Assert.Contains(recorder.Calls, x => x.StartsWith("diskpart"));
    }

    [Fact]
    public async Task ARefusedRequestRunsNothing()
    {
        var recorder = new Recorder();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Compactor(recorder).CompactAsync(new VhdxCompactRequest(@"C:\x\a;b.vhdx"), null, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Compactor(recorder).CompactAsync(new VhdxCompactRequest(Disk(), "a;b"), null, CancellationToken.None));
        Assert.Empty(recorder.Calls);
    }

    [Fact]
    public async Task ADiskThatDidNotShrinkReportsNothingReclaimed()
    {
        var recorder = new Recorder { Exit = _ => 0 };
        var compactor = new VhdxCompactor(recorder.Run, _ => true, _ => 5_000, folder, TimeSpan.FromSeconds(1));
        Assert.Equal(0, (await compactor.CompactAsync(new VhdxCompactRequest(Disk()), null, CancellationToken.None)).ReclaimedBytes);
    }
}
