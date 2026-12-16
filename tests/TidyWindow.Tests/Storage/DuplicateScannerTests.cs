using System.Runtime.InteropServices;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class DuplicateScannerTests : IDisposable
{
    private const int Kb = 1024;
    private readonly string root = Path.Combine(Path.GetTempPath(), "tidywindow-dup-" + Guid.NewGuid().ToString("N"));
    private readonly CleanupQuarantine undo;

    public DuplicateScannerTests()
    {
        Directory.CreateDirectory(root);
        undo = new CleanupQuarantine(Path.Combine(Path.GetTempPath(), "tidywindow-undo-" + Guid.NewGuid().ToString("N")));
    }

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch (IOException) { }
        try { Directory.Delete(undo.Folder, true); } catch (IOException) { }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    /// <summary>Writes a file of <paramref name="size"/> bytes where every byte is derived from <paramref name="seed"/>; <paramref name="flipAt"/> changes one byte.</summary>
    private string Write(string relative, int size, byte seed = 1, int flipAt = -1)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[i] = (byte)(seed + i % 251);
        if (flipAt >= 0) bytes[flipAt] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static DuplicateOptions Options(string folder, long min = 64 * Kb, bool developer = false) => new([folder], min, developer);

    private Task<DuplicateScanResult> Scan(DuplicateOptions options, IProgress<DuplicateProgress>? progress = null) =>
        new DuplicateScanner([undo.Folder]).ScanAsync(options, progress, CancellationToken.None);

    [Fact]
    public async Task IdenticalFilesAreOneGroupAndTheWasteIsTheExtraCopies()
    {
        Write("a/movie.bin", 200 * Kb); Write("b/movie-copy.bin", 200 * Kb); Write("c/again.bin", 200 * Kb);
        Write("a/other.bin", 200 * Kb, seed: 9);
        var result = await Scan(Options(root));
        var group = Assert.Single(result.Groups);
        Assert.Equal(3, group.Files.Count);
        Assert.Equal(200 * Kb, group.Length);
        Assert.Equal(400 * Kb, group.WastedBytes);
        Assert.Equal(400 * Kb, result.WastedBytes);
        Assert.Equal(4, result.FilesChecked);
        Assert.Equal(0, result.Unreadable);
    }

    [Fact]
    public async Task FilesOfTheSameSizeThatDifferAnywhereAreNotDuplicates()
    {
        Write("x/start.bin", 300 * Kb, flipAt: 10);
        Write("x/plain.bin", 300 * Kb);
        // Same size, same start and same end, different only in the middle: the quick look agrees, the full read does not.
        Write("x/middle.bin", 300 * Kb, flipAt: 150 * Kb);
        Write("x/end.bin", 300 * Kb, flipAt: 300 * Kb - 5);
        var result = await Scan(Options(root));
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task TwoNamesOfOneFileAreNotCopiesOfEachOther()
    {
        var original = Write("h/original.bin", 100 * Kb);
        Assert.True(CreateHardLinkW(Path.Combine(root, "h", "link.bin"), original, IntPtr.Zero));
        Assert.Empty((await Scan(Options(root))).Groups);

        // A real copy next to the two names is still found, and the two names count as one file.
        Write("h/real-copy.bin", 100 * Kb);
        var group = Assert.Single((await Scan(Options(root))).Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.Equal(100 * Kb, group.WastedBytes);
    }

    [Fact]
    public async Task SmallFilesEmptyFilesAndHiddenOnesAreNotLookedAt()
    {
        Write("a/small1.bin", 10 * Kb); Write("a/small2.bin", 10 * Kb);
        File.WriteAllBytes(Path.Combine(root, "a", "empty1"), []); File.WriteAllBytes(Path.Combine(root, "a", "empty2"), []);
        var hiddenA = Write("a/hidden1.bin", 200 * Kb); var hiddenB = Write("a/hidden2.bin", 200 * Kb);
        File.SetAttributes(hiddenA, FileAttributes.Hidden); File.SetAttributes(hiddenB, FileAttributes.Hidden);
        var system = Write("a/sys.bin", 200 * Kb); File.SetAttributes(system, FileAttributes.System);
        Write("a/shown.bin", 200 * Kb);
        var result = await Scan(Options(root));
        Assert.Empty(result.Groups);
        Assert.Equal(1, result.FilesChecked);
    }

    [Fact]
    public async Task TheSmallestSizeIsTheOneAsked()
    {
        Write("a/m1.bin", 100 * Kb); Write("a/m2.bin", 100 * Kb);
        Assert.Single((await Scan(Options(root, min: 64 * Kb))).Groups);
        Assert.Empty((await Scan(Options(root, min: 1024 * Kb))).Groups);
        Assert.Equal(new[] { 64 * 1024L, 1024 * 1024L, 10L * 1024 * 1024, 100L * 1024 * 1024 }, DuplicateOptions.MinimumSizes.ToArray());
        Assert.Equal(1024 * 1024, DuplicateOptions.DefaultMinBytes);
    }

    [Fact]
    public async Task DeveloperFoldersAreSkippedUnlessAskedFor()
    {
        Write("proj/node_modules/pkg/a.bin", 100 * Kb); Write("proj/node_modules/pkg2/a.bin", 100 * Kb);
        Write("proj/.git/objects/x", 100 * Kb, seed: 7); Write("proj/.git/objects/y", 100 * Kb, seed: 7);
        Assert.Empty((await Scan(Options(root))).Groups);
        Assert.Equal(2, (await Scan(Options(root, developer: true))).Groups.Count);
    }

    [Fact]
    public async Task OverlappingFoldersDoNotCountAFileTwice()
    {
        Write("p/one.bin", 100 * Kb); Write("p/two.bin", 100 * Kb);
        var result = await new DuplicateScanner().ScanAsync(new DuplicateOptions([root, Path.Combine(root, "p")], 64 * Kb), null, CancellationToken.None);
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
    }

    [Fact]
    public async Task TheUndoFolderIsNeverSearchedSoHeldFilesAreNotCopiesOfTheirOriginals()
    {
        var folder = Path.Combine(undo.Folder, "20260101-000000-abcd");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "held.bin"), new byte[200 * Kb]);
        File.WriteAllBytes(Path.Combine(root, "original.bin"), new byte[200 * Kb]);
        var result = await new DuplicateScanner([undo.Folder]).ScanAsync(new DuplicateOptions([root, undo.Folder], 64 * Kb), null, CancellationToken.None);
        Assert.Empty(result.Groups);
        Assert.Equal(1, result.FilesChecked);
    }

    [Fact]
    public async Task GroupsComeBiggestWasteFirst()
    {
        Write("a/small1.bin", 70 * Kb, seed: 2); Write("a/small2.bin", 70 * Kb, seed: 2);
        Write("a/big1.bin", 500 * Kb, seed: 3); Write("a/big2.bin", 500 * Kb, seed: 3); Write("a/big3.bin", 500 * Kb, seed: 3);
        var result = await Scan(Options(root));
        Assert.Equal(new[] { 1000L * Kb, 70L * Kb }, result.Groups.Select(x => x.WastedBytes).ToArray());
    }

    [Fact]
    public async Task ASearchReportsHowItGoesAndCanBeStopped()
    {
        for (var i = 0; i < 6; i++) Write($"r/f{i}.bin", 100 * Kb);
        var phases = new List<string>();
        await Scan(Options(root), new Phases(phases));
        Assert.Contains("Looking through folders", phases);
        Assert.Contains("Reading files in full", phases);

        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DuplicateScanner().ScanAsync(Options(root), null, cancelled.Token));
    }

    private sealed class Phases(List<string> phases) : IProgress<DuplicateProgress> { public void Report(DuplicateProgress value) { lock (phases) phases.Add(value.Phase); } }

    [Fact]
    public async Task AFileOpenElsewhereForWritingStillCountsButOneThatCannotBeReadIsLeftOut()
    {
        var a = Write("o/a.bin", 100 * Kb); Write("o/b.bin", 100 * Kb);
        using var writer = new FileStream(a, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.Single((await Scan(Options(root))).Groups);
    }

    // ---- What may never be searched or touched ----

    [Fact]
    public void SystemPlacesAndTheUndoFolderAreProtected()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.True(DuplicatePathGuard.IsProtected(windows));
        Assert.True(DuplicatePathGuard.IsProtected(Path.Combine(windows, "System32", "drivers", "etc")));
        Assert.True(DuplicatePathGuard.IsProtected(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        Assert.True(DuplicatePathGuard.IsProtected(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "App", "a.dll")));
        Assert.True(DuplicatePathGuard.IsProtected(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)));
        Assert.True(DuplicatePathGuard.IsProtected(@"D:\$Recycle.Bin\S-1-5-21\x"));
        Assert.True(DuplicatePathGuard.IsProtected(@"D:\System Volume Information\x"));
        Assert.True(DuplicatePathGuard.IsProtected(Path.Combine(undo.Folder, "batch", "a.bin"), [undo.Folder]));
        Assert.True(DuplicatePathGuard.IsProtected(@"C:\"));
        Assert.True(DuplicatePathGuard.IsProtected(""));
    }

    [Fact]
    public void OrdinaryPlacesAreNotProtectedAndANameThatOnlyStartsTheSameIsNot()
    {
        Assert.False(DuplicatePathGuard.IsProtected(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")));
        Assert.False(DuplicatePathGuard.IsProtected(@"D:\Photos\2024"));
        Assert.False(DuplicatePathGuard.IsProtected(@"C:\Windows-backup\x"));
        Assert.False(DuplicatePathGuard.IsProtected(Path.Combine(undo.Folder + "-other", "a.bin"), [undo.Folder]));
    }

    // ---- Choosing which copy stays ----

    private static DuplicateGroup Group(params (string Path, int Days)[] files) =>
        new("h", 100, files.Select(x => new DuplicateFile(x.Path, 100, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(x.Days))).ToList());

    [Fact]
    public void TheKeepRulesPickOneCopyAndAlwaysLeaveOne()
    {
        var group = Group((@"C:\a\file.bin", 5), (@"C:\b\f.bin", 1), (@"C:\c\much-longer\file.bin", 9));
        Assert.Equal(@"C:\b\f.bin", DuplicateSelection.Keeper(group, DuplicateKeep.Oldest).Path);
        Assert.Equal(@"C:\c\much-longer\file.bin", DuplicateSelection.Keeper(group, DuplicateKeep.Newest).Path);
        Assert.Equal(@"C:\b\f.bin", DuplicateSelection.Keeper(group, DuplicateKeep.ShortestPath).Path);
        foreach (var rule in Enum.GetValues<DuplicateKeep>())
        {
            var extras = DuplicateSelection.Extras(group, rule);
            Assert.Equal(2, extras.Count);
            Assert.DoesNotContain(DuplicateSelection.Keeper(group, rule), extras);
        }
    }

    [Fact]
    public void TiesGoToTheShorterPathThenTheName()
    {
        var group = Group((@"C:\zz\a.bin", 3), (@"C:\a\a.bin", 3), (@"C:\a\longer-name.bin", 3));
        Assert.Equal(@"C:\a\a.bin", DuplicateSelection.Keeper(group, DuplicateKeep.Oldest).Path);
        Assert.Equal(@"C:\a\a.bin", DuplicateSelection.Keeper(group, DuplicateKeep.Newest).Path);
        Assert.Equal(@"C:\a\a.bin", DuplicateSelection.Keeper(group, DuplicateKeep.ShortestPath).Path);
    }

    // ---- Moving copies to the undo folder ----

    private static HashSet<string> Set(params string[] paths) => new(paths, StringComparer.OrdinalIgnoreCase);

    private DuplicateGroup Found(params string[] paths) =>
        new("h", new FileInfo(paths[0]).Length, paths.Select(x => new DuplicateFile(x, new FileInfo(x).Length, new DateTimeOffset(File.GetLastWriteTimeUtc(x), TimeSpan.Zero))).ToList());

    [Fact]
    public void ChosenCopiesGoToTheUndoFolderAndComeBackWhereTheyWere()
    {
        var a = Write("q/a.bin", 100 * Kb); var b = Write("q/b.bin", 100 * Kb); var c = Write("r/c.bin", 100 * Kb);
        var result = new DuplicateQuarantiner(undo).Hold([Found(a, b, c)], Set(b, c), allowWholeGroups: false, CancellationToken.None);

        Assert.Equal(2, result.Held);
        Assert.Equal(200 * Kb, result.HeldBytes);
        Assert.True(File.Exists(a)); Assert.False(File.Exists(b)); Assert.False(File.Exists(c));
        var batch = Assert.Single(undo.List());
        Assert.Equal("duplicates", batch.Source);
        Assert.Equal(result.BatchId, batch.Id);
        Assert.Equal(2, batch.Files);

        var restored = undo.Restore(batch.Id);
        Assert.Equal(2, restored.Restored);
        Assert.True(File.Exists(b)); Assert.True(File.Exists(c));
        Assert.Empty(undo.List());
    }

    [Fact]
    public void AGroupIsNeverEmptiedWithoutBeingToldTo()
    {
        var a = Write("q/a.bin", 100 * Kb); var b = Write("q/b.bin", 100 * Kb);
        var group = Found(a, b);
        var refused = new DuplicateQuarantiner(undo).Hold([group], Set(a, b), allowWholeGroups: false, CancellationToken.None);
        Assert.Equal(0, refused.Held); Assert.Equal(2, refused.Refused);
        Assert.True(File.Exists(a)); Assert.True(File.Exists(b));
        Assert.Null(refused.BatchId);
        Assert.Empty(undo.List());

        var allowed = new DuplicateQuarantiner(undo).Hold([group], Set(a, b), allowWholeGroups: true, CancellationToken.None);
        Assert.Equal(2, allowed.Held);
        Assert.False(File.Exists(a)); Assert.False(File.Exists(b));
    }

    [Fact]
    public void TheCopyThatWasToStayIsMissingSoNothingIsMoved()
    {
        var a = Write("q/a.bin", 100 * Kb); var b = Write("q/b.bin", 100 * Kb);
        var group = Found(a, b);
        File.Delete(a);
        var result = new DuplicateQuarantiner(undo).Hold([group], Set(b), allowWholeGroups: false, CancellationToken.None);
        Assert.Equal(0, result.Held);
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void AFileChangedSinceTheSearchIsLeftAlone()
    {
        var a = Write("q/a.bin", 100 * Kb); var b = Write("q/b.bin", 100 * Kb);
        var group = Found(a, b);
        File.AppendAllText(b, "edited after the search");
        var result = new DuplicateQuarantiner(undo).Hold([group], Set(b), allowWholeGroups: false, CancellationToken.None);
        Assert.Equal(1, result.Changed);
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void ASystemFileIsNeverMovedWhateverTheListSays()
    {
        var windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "kernel32.dll");
        var mine = Write("q/a.bin", 100 * Kb);
        var forged = new DuplicateGroup("h", new FileInfo(windows).Length, [new DuplicateFile(windows, new FileInfo(windows).Length, DateTimeOffset.Now), new DuplicateFile(mine, new FileInfo(windows).Length, DateTimeOffset.Now)]);
        var result = new DuplicateQuarantiner(undo).Hold([forged], Set(windows), allowWholeGroups: false, CancellationToken.None);
        Assert.Equal(1, result.Refused);
        Assert.True(File.Exists(windows));
    }

    [Fact]
    public void ABigFileFromTheLargestListGoesTheSameWay()
    {
        var path = Write("q/big.bin", 300 * Kb);
        var info = new FileInfo(path);
        var result = new DuplicateQuarantiner(undo).HoldFile(new DuplicateFile(path, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        Assert.Equal(1, result.Held);
        Assert.False(File.Exists(path));
        Assert.Equal("storage", Assert.Single(undo.List()).Source);
        Assert.Equal(1, undo.Restore(result.BatchId!).Restored);
        Assert.True(File.Exists(path));
    }

    // ---- The undo folder itself ----

    [Fact]
    public void BatchesFromEachSourceAreKeptApartAndOldOnesStillWork()
    {
        var cleanup = undo.Begin();
        var file = Write("q/c.bin", 10);
        cleanup.Hold("rule", 0, root, file, 10); cleanup.Commit();
        var duplicates = undo.Begin("duplicates");
        var other = Write("q/d.bin", 10);
        duplicates.Hold("duplicates", 0, root, other, 10); duplicates.Commit();

        Assert.Equal(cleanup.Id, undo.Latest()!.Id);
        Assert.Equal(duplicates.Id, undo.Latest("duplicates")!.Id);
        Assert.Null(undo.Latest("storage"));
        Assert.Equal(2, undo.List().Count);
    }

    [Fact]
    public void AManifestFromBeforeSourcesExistedStillReads()
    {
        var folder = Path.Combine(undo.Folder, "20240101-000000-0123456789ab");
        Directory.CreateDirectory(folder);
        var stored = Path.Combine(folder, "held.bin");
        File.WriteAllText(stored, "x");
        File.WriteAllText(Path.Combine(folder, "manifest.json"), $"{{\"Created\":\"2024-01-01T00:00:00+00:00\",\"Entries\":[{{\"Original\":{System.Text.Json.JsonSerializer.Serialize(Path.Combine(root, "back.bin"))},\"Stored\":{System.Text.Json.JsonSerializer.Serialize(stored)},\"Length\":1}}]}}");
        var batch = Assert.Single(undo.List());
        Assert.Null(batch.Source);
        Assert.Equal(1, undo.Restore(batch.Id).Restored);
    }

    [Fact]
    public void ABatchCanBeDeletedAtOnceButOnlyByItsOwnName()
    {
        var a = Write("q/a.bin", 100 * Kb); var b = Write("q/b.bin", 100 * Kb);
        var result = new DuplicateQuarantiner(undo).Hold([Found(a, b)], Set(b), allowWholeGroups: false, CancellationToken.None);
        var outside = Path.Combine(root, "keep-me"); Directory.CreateDirectory(outside);

        Assert.False(undo.DeleteBatch(".."));
        Assert.False(undo.DeleteBatch(@"..\" + Path.GetFileName(outside)));
        Assert.False(undo.DeleteBatch(""));
        Assert.False(undo.DeleteBatch("not-a-batch"));
        Assert.True(Directory.Exists(outside));

        Assert.True(undo.DeleteBatch(result.BatchId!));
        Assert.Empty(undo.List());
        Assert.False(File.Exists(b));
    }
}
