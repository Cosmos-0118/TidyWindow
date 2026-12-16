using System.Diagnostics;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class SpaceScanTests : IDisposable
{
    private const long Mb = 1024 * 1024;
    private readonly string root = Path.Combine(Path.GetTempPath(), "tidywindow-space-" + Guid.NewGuid().ToString("N"));

    public SpaceScanTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    // ---- The scan of a whole volume, on a small one made by hand ----

    private static (NtfsVolume Volume, VolumeRead Read) Volume(Action<MftImage> fill)
    {
        var image = new MftImage();
        fill(image);
        var volume = new NtfsVolume(512, 4096, MftRecord.Size, MftStartLcn: 1, MftValidDataLength: 16 * MftRecord.Size, TotalClusters: 1_000_000, FreeClusters: 400_000);
        return (volume, image.Read);
    }

    private sealed class MftImage
    {
        private readonly byte[] bytes = new byte[4096 * 5];
        public int Reads { get; private set; }

        /// <summary>Puts record number <paramref name="number"/> in the table, which starts at the second cluster.</summary>
        public void Put(int number, byte[] record) => record.CopyTo(bytes, 4096 + number * MftRecord.Size);

        public int Read(long offset, Span<byte> destination)
        {
            Reads++;
            if (offset >= bytes.Length) return 0;
            var count = (int)Math.Min(destination.Length, bytes.Length - offset);
            bytes.AsSpan((int)offset, count).CopyTo(destination);
            return count;
        }
    }

    private static void Table(MftImage image)
    {
        // $MFT describes itself: four clusters starting at cluster 1.
        image.Put(0, MftRecord.File("$MFT", 5).NonResident(16 * MftRecord.Size, 16 * MftRecord.Size, runs: [0x11, 0x04, 0x01, 0x00]).Build());
        image.Put(5, MftRecord.Folder(".", 5).Build());
        image.Put(6, MftRecord.Folder("Users", 5).Build());
        image.Put(7, MftRecord.File("big.iso", 6).NonResident(100 * Mb, 99 * Mb).Modified(133_000_000_000_000_000).Build());
        // The size of a.txt is in an extension record, which may come before or after.
        image.Put(8, MftRecord.File("a.txt", 6).Build());
        image.Put(9, new MftRecord(baseRecord: 8).NonResident(8192, 5000).Build());
        image.Put(10, new MftRecord(flags: 0).Name("ghost.bin", 6).NonResident(1L << 30, 1L << 30).Build());
        // Two names for one file: the short one is listed first and must lose. Compressed, so its size is the one on the drive.
        image.Put(11, new MftRecord().Name("BOTH~1.BIN", 6, 2).Name("both.bin", 6, 1).NonResident(Mb, Mb, flags: 0x0001, compressed: 300 * 1024).Build());
        image.Put(12, MftRecord.File("sparse.vhdx", 6).NonResident(10L << 30, 10L << 30, flags: 0x8000, compressed: 50 * Mb).Build());
        image.Put(13, MftRecord.Folder("Tiny", 5).Build());
        image.Put(14, MftRecord.File("t.txt", 13).Resident(10).Build());
        // A record whose write was cut short is not believed.
        image.Put(15, MftRecord.File("torn.bin", 6).NonResident(1L << 30, 1L << 30).Build(tear: true));
    }

    [Fact]
    public void AWholeVolumeIsSizedFromItsFileTable()
    {
        var (volume, read) = Volume(Table);
        var result = NtfsMftScanner.Scan(@"X:\", volume, read, null, CancellationToken.None);

        long expected = 16 * MftRecord.Size + 100 * Mb + 8192 + 300 * 1024 + 50 * Mb;
        Assert.Equal(expected, result.ScannedAllocatedBytes);
        Assert.Equal(6, result.TotalFiles);
        Assert.Equal(2, result.TotalFolders);
        Assert.Equal("mft", result.Method);
        Assert.Equal(1_000_000L * 4096, result.TotalVolumeBytes);
        Assert.Equal(400_000L * 4096, result.FreeVolumeBytes);
        Assert.Equal(@"X:\", result.TargetPath);
    }

    [Fact]
    public void EachFileIsCountedOnceAndInItsRightFolder()
    {
        var (volume, read) = Volume(Table);
        var result = NtfsMftScanner.Scan(@"X:\", volume, read, null, CancellationToken.None);
        var tree = new SpaceTree(result);

        var users = Assert.Single(result.Nodes, x => x.Name == "Users");
        Assert.Equal(100 * Mb + 8192 + 300 * 1024 + 50 * Mb, users.AllocatedBytes);
        Assert.Equal(4, users.FileCount);
        // The size that came from the extension record, the long name and the deleted file's absence.
        Assert.Contains(result.LargestFiles, x => x.Name == "a.txt" && x.AllocatedBytes == 8192 && x.LogicalBytes == 5000);
        Assert.Contains(result.LargestFiles, x => x.Name == "both.bin" && x.AllocatedBytes == 300 * 1024);
        Assert.DoesNotContain(result.LargestFiles, x => x.Name is "ghost.bin" or "torn.bin" or "BOTH~1.BIN");
        Assert.Equal(@"X:\Users\big.iso", result.LargestFiles[0].Path);
        Assert.Equal(@"X:\Users", result.LargestFiles[0].Folder);
        Assert.Equal(FileCategory.DiskImage, result.LargestFiles[0].Category);
        Assert.Equal(100 * Mb + 50 * Mb, result.CategoryBytes[FileCategory.DiskImage]);
        Assert.Equal(@"X:\Users\big.iso", tree.PathOf(result.Nodes.Single(x => x.Name == "big.iso").Id));
    }

    [Fact]
    public void ATypedPathFindsItsFolderInTheMapAndNothingOutsideIt()
    {
        var (volume, read) = Volume(Table);
        var tree = new SpaceTree(NtfsMftScanner.Scan(@"X:\", volume, read, null, CancellationToken.None));
        var users = tree.Children(tree.Root.Id).Single(x => x.Name == "Users");

        Assert.Equal(users.Id, tree.FindFolder(@"x:\users\")?.Id);
        Assert.Equal(tree.Root.Id, tree.FindFolder(@"X:\")?.Id);
        Assert.Null(tree.FindFolder(@"X:\Users\big.iso"));
        Assert.Null(tree.FindFolder(@"X:\Nowhere"));
        Assert.Null(tree.FindFolder(@"Y:\Users"));
    }

    [Fact]
    public void TheLargestFilesAreRankedAndTheBigOnesAreListedUnderTheirFolder()
    {
        var (volume, read) = Volume(Table);
        var result = NtfsMftScanner.Scan(@"X:\", volume, read, null, CancellationToken.None);
        Assert.Equal(result.LargestFiles.OrderByDescending(x => x.AllocatedBytes).Select(x => x.Name), result.LargestFiles.Select(x => x.Name));
        var tree = new SpaceTree(result);
        var users = tree.Children(tree.Root.Id).Single(x => x.Name == "Users");
        Assert.Equal(new[] { "big.iso", "sparse.vhdx" }, tree.Children(users.Id).Select(x => x.Name).ToArray());
        // What is not listed is still counted: the folder's own total is the whole truth.
        Assert.Equal(300 * 1024 + 8192, tree.Remainder(users.Id));
        Assert.Equal(new DateTimeOffset(DateTime.FromFileTimeUtc(133_000_000_000_000_000), TimeSpan.Zero), result.Nodes.Single(x => x.Name == "big.iso").Modified);
    }

    [Fact]
    public void AnUnreadableFileTableIsReportedNotGuessedAt()
    {
        var empty = new NtfsVolume(512, 4096, MftRecord.Size, 1, 16 * MftRecord.Size, 1000, 500);
        Assert.Throws<IOException>(() => NtfsMftScanner.Scan(@"X:\", empty, (_, _) => 0, null, CancellationToken.None));
        Assert.Throws<IOException>(() => NtfsMftScanner.Scan(@"X:\", empty with { BytesPerRecord = 100 }, (_, _) => 0, null, CancellationToken.None));
    }

    [Fact]
    public void AScanCanBeCancelledAndReportsHowItGoes()
    {
        var (volume, read) = Volume(Table);
        var seen = new List<SpaceScanProgress>();
        NtfsMftScanner.Scan(@"X:\", volume, read, new Collect(seen), CancellationToken.None);
        Assert.Contains(seen, x => x.Phase == "Reading the file table");
        Assert.Equal("Adding up folders", seen[^1].Phase);
        Assert.Equal(16, seen[^1].TotalRecords);

        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => NtfsMftScanner.Scan(@"X:\", volume, read, null, cancelled.Token));
    }

    private sealed class Collect(List<SpaceScanProgress> into) : IProgress<SpaceScanProgress> { public void Report(SpaceScanProgress value) => into.Add(value); }

    [Theory]
    [InlineData(@"?:\")]
    [InlineData("C")]
    [InlineData("")]
    [InlineData(@"\\.\C:")]
    public void ABadDriveNameIsRefusedBeforeAnythingIsOpened(string drive) => Assert.Throws<ArgumentException>(() => NtfsMftScanner.Scan(drive, null, CancellationToken.None));

    // ---- What a scan keeps ----

    private static SpaceTreeBuilder Builder(int capacity = 4096)
    {
        var builder = new SpaceTreeBuilder(capacity);
        builder.Declare(0, true);
        return builder;
    }

    private static int Add(SpaceTreeBuilder builder, int id, int parent, string name, bool folder, long size = 0)
    {
        builder.Declare(id, folder); builder.Name(id, parent, name); builder.Size(id, size, size);
        return id;
    }

    private static SpaceScanResult Build(SpaceTreeBuilder builder) => builder.Build(0, @"C:\", "walk", 0, 0, TimeSpan.Zero, 0, CancellationToken.None);

    [Fact]
    public void BuildingAgainGivesTheSameAnswerAndNothingIsCountedTwice()
    {
        var builder = Builder();
        Add(builder, 10, 0, "d", true); Add(builder, 11, 10, "a.bin", false, 3 * Mb); Add(builder, 12, 10, "b.bin", false, 2 * Mb);
        var first = Build(builder);
        var second = Build(builder);
        var third = Build(builder);
        Assert.Equal(5 * Mb, first.ScannedAllocatedBytes);
        Assert.Equal((first.ScannedAllocatedBytes, first.ScannedLogicalBytes, first.TotalFiles, first.TotalFolders), (third.ScannedAllocatedBytes, third.ScannedLogicalBytes, third.TotalFiles, third.TotalFolders));
        Assert.Equal(first.Nodes, second.Nodes);
        Assert.Equal(first.LargestFiles, third.LargestFiles);
        Assert.Equal(first.CategoryBytes, second.CategoryBytes);
        // Every entry still has the size it was given, not what was added up above it.
        Assert.Equal(3 * Mb, builder.AllocatedOf(11));
        Assert.Equal(0, builder.AllocatedOf(10));
    }

    [Fact]
    public void AnEntryThatIsClearedLeavesTheTotalsAndCanBeDeclaredAgainAsSomethingElse()
    {
        var builder = Builder();
        Add(builder, 10, 0, "d", true); Add(builder, 11, 10, "a.bin", false, 3 * Mb); Add(builder, 12, 10, "b.bin", false, 2 * Mb);
        Assert.Equal(4, builder.Entries);
        Assert.Equal(5 * Mb, Build(builder).ScannedAllocatedBytes);

        builder.Clear(11);
        builder.Clear(11);
        builder.Clear(9999);
        Assert.Equal(3, builder.Entries);
        var smaller = Build(builder);
        Assert.Equal(2 * Mb, smaller.ScannedAllocatedBytes);
        Assert.Equal(1, smaller.TotalFiles);

        // The number is reused by a folder, with a file in it: nothing of the old file is left over.
        Add(builder, 11, 10, "sub", true); Add(builder, 13, 11, "c.bin", false, Mb);
        var again = Build(builder);
        Assert.Equal(3 * Mb, again.ScannedAllocatedBytes);
        Assert.Equal(2, again.TotalFolders);
        Assert.Equal(2, again.TotalFiles);
        Assert.Equal(5, builder.Entries);
        Assert.DoesNotContain(again.LargestFiles, x => x.Name == "a.bin");
    }

    [Fact]
    public void ANameThatChangesIsReplacedWhateverItsLength()
    {
        var builder = Builder();
        Add(builder, 10, 0, "a-rather-long-name.bin", false, 5000);
        builder.Name(10, 0, "short.bin");
        Assert.Equal("short.bin", Assert.Single(Build(builder).LargestFiles).Name);
        builder.Name(10, 0, "a considerably longer name than before.bin");
        Assert.Equal("a considerably longer name than before.bin", Assert.Single(Build(builder).LargestFiles).Name);
        builder.Name(10, 0, "x.bin");
        Assert.Equal(@"C:\x.bin", Assert.Single(Build(builder).LargestFiles).Path);
    }

    [Fact]
    public void SeveralThreadsFillingTheirOwnEntriesGiveWhatOneThreadWould()
    {
        const int count = 200_000;
        var serial = Builder(count + 1);
        for (var i = 1; i < count; i++) { serial.Declare(i, i % 100 == 1); serial.Name(i, i % 100 == 1 ? 0 : i - (i - 1) % 100, $"n{i}.bin"); if (i % 100 != 1) serial.Size(i, i, i / 2); }

        var parallel = Builder(count + 1);
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, worker =>
        {
            var filler = new SpaceTreeBuilder.Filler(parallel);
            for (var i = 1 + worker; i < count; i += 8)
            {
                var folder = i % 100 == 1;
                filler.Put(i, folder, true, folder ? 0 : i - (i - 1) % 100, $"n{i}.bin", !folder, i, i / 2, 0);
            }
            filler.Finish();
        });

        Assert.Equal(serial.Entries, parallel.Entries);
        var expected = Build(serial); var actual = Build(parallel);
        Assert.Equal(expected.ScannedAllocatedBytes, actual.ScannedAllocatedBytes);
        Assert.Equal(expected.Nodes, actual.Nodes);
        Assert.Equal(expected.LargestFiles, actual.LargestFiles);
    }

    [Fact]
    public void TinyFoldersBeyondTheBiggestFortyAreLeftOutButStillCounted()
    {
        var builder = Builder();
        for (var i = 1; i <= 45; i++)
        {
            var folder = Add(builder, i * 10, 0, $"f{i:00}", true);
            Add(builder, i * 10 + 1, folder, "x.bin", false, i * 1000);
        }
        Add(builder, 900, 0, "bigfolder", true);
        Add(builder, 901, 900, "payload.bin", false, 5 * 1024 * 1024);
        var result = Build(builder);

        var listed = result.Nodes.Where(x => x.ParentId == 0 && !x.IsFile).ToList();
        // The biggest folder and the 39 next biggest; the other six are tiny and left out.
        Assert.Equal(40, listed.Count);
        Assert.Contains(listed, x => x.Name == "bigfolder");
        Assert.Contains(listed, x => x.Name == "f07");
        Assert.DoesNotContain(listed, x => x.Name is "f01" or "f06");
        Assert.Contains(listed, x => x.Name == "f45");
        Assert.Equal(Enumerable.Range(1, 45).Sum(x => (long)x * 1000) + 5 * 1024 * 1024, result.ScannedAllocatedBytes);
        Assert.Equal(46, result.TotalFolders);
        Assert.Equal(46, result.TotalFiles);
    }

    [Fact]
    public void AFolderOverHalfAMegabyteIsAlwaysListedWhateverItsRank()
    {
        var builder = Builder();
        for (var i = 1; i <= 60; i++)
        {
            Add(builder, 100 + i, 0, $"d{i}", true);
            Add(builder, 200 + i, 100 + i, "payload.bin", false, 600 * 1024);
        }
        var result = Build(builder);
        Assert.Equal(60, result.Nodes.Count(x => x.ParentId == 0 && !x.IsFile));
        Assert.Equal(60 * 600 * 1024L, result.ScannedAllocatedBytes);
    }

    [Fact]
    public void OnlyTheBiggestFilesOfAFolderAreListedButTheHugeOnesAlways()
    {
        var builder = Builder();
        var id = 10;
        for (var i = 0; i < 25; i++) Add(builder, id++, 0, $"m{i:00}.bin", false, 11 * Mb + i);
        Add(builder, id++, 0, "small.bin", false, 9 * Mb);
        for (var i = 0; i < 5; i++) Add(builder, id++, 0, $"huge{i}.bin", false, 60 * Mb + i);
        var result = Build(builder);

        var files = result.Nodes.Where(x => x.IsFile).ToList();
        // 30 files are 10 MB or more; the top 20 by size are listed, and every file of 50 MB or more is listed whatever its rank (all 5 huge ones are in the top 20 anyway).
        Assert.Equal(20, files.Count);
        Assert.All(Enumerable.Range(0, 5), i => Assert.Contains(files, x => x.Name == $"huge{i}.bin"));
        Assert.DoesNotContain(files, x => x.Name == "small.bin");
        Assert.Equal(25 * 11 * Mb + Enumerable.Range(0, 25).Sum() + 9 * Mb + 5 * 60 * Mb + 10, result.ScannedAllocatedBytes);
    }

    [Fact]
    public void ANodeWhoseParentsDoNotLeadToTheRootIsLeftOut()
    {
        var builder = Builder();
        Add(builder, 10, 0, "kept", true);
        Add(builder, 11, 10, "a.bin", false, 5000);
        // Two folders that are each other's parent, and a file whose folder was never there: nothing reaches them from the root.
        Add(builder, 20, 21, "loop-a", true); Add(builder, 21, 20, "loop-b", true);
        Add(builder, 22, 20, "lost.bin", false, 999_999);
        Add(builder, 23, 777, "orphan.bin", false, 999_999);
        var result = Build(builder);
        Assert.Equal(5000, result.ScannedAllocatedBytes);
        Assert.Equal(1, result.TotalFiles);
    }

    [Fact]
    public void AtMost250FilesAreRankedBiggestFirst()
    {
        var builder = Builder(2048);
        for (var i = 1; i <= 300; i++) Add(builder, 10 + i, 0, $"f{i:000}.dat", false, i * 4096L);
        var result = Build(builder);
        Assert.Equal(250, result.LargestFiles.Count);
        Assert.Equal("f300.dat", result.LargestFiles[0].Name);
        Assert.Equal("f051.dat", result.LargestFiles[^1].Name);
        Assert.Equal(@"C:\f300.dat", result.LargestFiles[0].Path);
    }

    [Fact]
    public void KindsOfFileAreTotalledByExtension()
    {
        var builder = Builder();
        Add(builder, 10, 0, "a.MP4", false, 500); Add(builder, 11, 0, "b.mkv", false, 300); Add(builder, 12, 0, "c.zip", false, 100); Add(builder, 13, 0, "noext", false, 7); Add(builder, 14, 0, ".hidden", false, 3);
        var result = Build(builder);
        Assert.Equal(800, result.CategoryBytes[FileCategory.Video]);
        Assert.Equal(100, result.CategoryBytes[FileCategory.Archive]);
        Assert.Equal(10, result.CategoryBytes[FileCategory.Other]);
    }

    [Theory]
    [InlineData("mp4", FileCategory.Video)]
    [InlineData(".ISO", FileCategory.DiskImage)]
    [InlineData("vhdx", FileCategory.DiskImage)]
    [InlineData("7z", FileCategory.Archive)]
    [InlineData("exe", FileCategory.App)]
    [InlineData("flac", FileCategory.Audio)]
    [InlineData("png", FileCategory.Image)]
    [InlineData("cs", FileCategory.Code)]
    [InlineData("docx", FileCategory.Document)]
    [InlineData("sys", FileCategory.System)]
    [InlineData("zzz", FileCategory.Other)]
    [InlineData("bin", FileCategory.Other)]
    [InlineData("ts", FileCategory.Code)]
    [InlineData("rlib", FileCategory.Code)]
    [InlineData("wasm", FileCategory.Code)]
    [InlineData("toml", FileCategory.Code)]
    [InlineData("whl", FileCategory.Archive)]
    [InlineData("pack", FileCategory.Archive)]
    [InlineData("tga", FileCategory.Image)]
    [InlineData("3gp", FileCategory.Video)]
    [InlineData("mid", FileCategory.Audio)]
    [InlineData("tex", FileCategory.Document)]
    [InlineData("", FileCategory.Other)]
    [InlineData("averyveryverylongextension", FileCategory.Other)]
    public void ExtensionsAreClassified(string extension, FileCategory expected) => Assert.Equal(expected, StorageCategories.Classify(extension));

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(5L * 1024 * 1024, "5 MB")]
    [InlineData(3L * 1024 * 1024 * 1024, "3 GB")]
    [InlineData(2L * 1024 * 1024 * 1024 * 1024, "2 TB")]
    public void SizesAreWrittenLikeTheRestOfTheApp(long bytes, string text) => Assert.Equal(text, StorageText.Size(bytes));

    // ---- The folder walk ----

    private static string Write(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    [Fact]
    public async Task AFolderIsWalkedAndEveryFileIsRoundedUpToWholeClusters()
    {
        var cluster = StorageWin32.ClusterBytes(root);
        Write(Path.Combine(root, "a.bin"), 5000); Write(Path.Combine(root, "sub", "b.bin"), 10_000); Write(Path.Combine(root, "sub", "deep", "c.bin"), 1);
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        var result = await DirectorySpaceScanner.ScanAsync(root, null, CancellationToken.None);

        long Round(long size) => (size + cluster - 1) / cluster * cluster;
        // A file of one byte lives inside its own record on an NTFS drive and takes no cluster at all; on any other file system it takes one.
        var tiny = result.ScannedAllocatedBytes - Round(5000) - Round(10_000);
        Assert.True(tiny == 0 || tiny == cluster, $"the 1-byte file took {tiny} bytes");
        Assert.Equal(15_001, result.ScannedLogicalBytes);
        Assert.Equal(3, result.TotalFiles);
        Assert.Equal(3, result.TotalFolders);
        Assert.Equal("walk", result.Method);
        Assert.Equal(root, result.TargetPath);
        var sub = Assert.Single(result.Nodes, x => x.Name == "sub");
        Assert.Equal(Round(10_000) + tiny, sub.AllocatedBytes);
        Assert.Equal(root, new SpaceTree(result).PathOf(new SpaceTree(result).Root.Id));
    }

    [Fact]
    public void AFolderIsListedInPagesWithTheRoomEachFileTakesAndAFileInsideItsOwnRecordTakesNone()
    {
        var cluster = StorageWin32.ClusterBytes(root);
        Write(Path.Combine(root, "tiny.txt"), 100); Write(Path.Combine(root, "mid.bin"), 5000); Write(Path.Combine(root, "sub", "x.bin"), 10);
        var seen = new Dictionary<string, (uint Attributes, long Allocated, long Logical)>();
        Assert.Equal(0, StorageWin32.ListSized(root, cluster, (name, attributes, allocated, logical, _) => seen[name.ToString()] = (attributes, allocated, logical)));

        Assert.Equal(new[] { "mid.bin", "sub", "tiny.txt" }, seen.Keys.Order().ToArray());
        Assert.Equal((5000L, (5000L + cluster - 1) / cluster * cluster), (seen["mid.bin"].Logical, seen["mid.bin"].Allocated));
        Assert.NotEqual(0u, seen["sub"].Attributes & StorageWin32.DirectoryAttribute);
        // On NTFS a hundred bytes live inside the file's own record and take no cluster; on another file system they take one.
        Assert.True(seen["tiny.txt"].Allocated == 0 || seen["tiny.txt"].Allocated == cluster, $"{seen["tiny.txt"].Allocated}");
        Assert.Equal(100, seen["tiny.txt"].Logical);
        Assert.Contains(StorageWin32.ListSized(Path.Combine(root, "nope"), cluster, (_, _, _, _, _) => { }), new[] { 2, 3 });
    }

    private static bool Junction(string link, string target)
    {
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        made!.StandardOutput.ReadToEnd();
        made.WaitForExit();
        return Directory.Exists(link);
    }

    [Fact]
    public async Task ALinkIsNotEnteredSoNothingIsCountedTwiceOrForever()
    {
        var target = Path.Combine(root, "real");
        Write(Path.Combine(target, "data.bin"), 20_000);
        var junction = Path.Combine(root, "link");
        Assert.True(Junction(junction, target), "the test could not make a junction");
        // A link back up the tree would make a walk that follows links go on for ever.
        Assert.True(Junction(Path.Combine(target, "back"), root), "the test could not make a junction");

        try
        {
            var result = await DirectorySpaceScanner.ScanAsync(root, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(1, result.TotalFiles);
            Assert.DoesNotContain(result.Nodes, x => x.Name is "link" or "back");
        }
        finally
        {
            // A junction is taken away by itself, before the folders it points into.
            Directory.Delete(Path.Combine(target, "back")); Directory.Delete(junction);
        }
    }

    [Fact]
    public async Task AFolderThatIsGoneIsReportedAndACancelStopsTheWalk()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => DirectorySpaceScanner.ScanAsync(Path.Combine(root, "nope"), null, CancellationToken.None));
        Write(Path.Combine(root, "a.bin"), 100);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DirectorySpaceScanner.ScanAsync(root, null, cancelled.Token));
    }

    [Fact]
    public async Task TheWalkReportsWhatItReads()
    {
        for (var i = 0; i < 20; i++) Write(Path.Combine(root, $"d{i}", "f.bin"), 10);
        var seen = new List<SpaceScanProgress>();
        await DirectorySpaceScanner.ScanAsync(root, new Collect(seen), CancellationToken.None);
        Assert.Equal("Adding up folders", seen[^1].Phase);
        Assert.Equal(40, seen[^1].RecordsScanned);
    }

    // ---- Walking a finished scan ----

    [Fact]
    public async Task ATreeGivesChildrenBiggestFirstAndATrailBackToTheRoot()
    {
        Write(Path.Combine(root, "small", "s.bin"), 100); Write(Path.Combine(root, "big", "inner", "b.bin"), 3_000_000);
        var tree = new SpaceTree(await DirectorySpaceScanner.ScanAsync(root, null, CancellationToken.None));
        Assert.Equal(new[] { "big", "small" }, tree.Children(tree.Root.Id).Select(x => x.Name).ToArray());
        var inner = tree.Result.Nodes.Single(x => x.Name == "inner");
        Assert.Equal(new[] { root, "big", "inner" }, tree.TrailTo(inner.Id).Select(x => x.Name).ToArray());
        Assert.Equal(Path.Combine(root, "big", "inner"), tree.PathOf(inner.Id));
        Assert.Equal(FileCategory.Other, tree.CategoryOf(inner));
        Assert.True(SpaceTree.IsInside(Path.Combine(root, "big", "inner", "b.bin"), Path.Combine(root, "big")));
        Assert.False(SpaceTree.IsInside(root + "-other", root));
    }

    [Fact]
    public void AFolderTakesTheColourOfWhatMostlyFillsIt()
    {
        var builder = Builder();
        Add(builder, 10, 0, "Movies", true);
        Add(builder, 11, 10, "a.mkv", false, 80 * Mb); Add(builder, 12, 10, "b.zip", false, 20 * Mb);
        var tree = new SpaceTree(Build(builder));
        var movies = tree.Children(tree.Root.Id).Single();
        Assert.Equal(FileCategory.Video, tree.CategoryOf(movies));
    }

    [Fact]
    public void AFolderOfSmallFilesIsTintedByWhatIsInItEvenThoughNoneOfThemIsListed()
    {
        var builder = Builder();
        Add(builder, 10, 0, "Developer", true); Add(builder, 11, 10, "app", true); Add(builder, 12, 10, "notes", true); Add(builder, 13, 10, "cache", true); Add(builder, 14, 10, "mixed", true);
        var id = 100;
        for (var i = 0; i < 30; i++) Add(builder, id++, 11, $"f{i}.rs", false, 200 * 1024);
        for (var i = 0; i < 30; i++) Add(builder, id++, 12, $"n{i}.md", false, 100 * 1024);
        // Mostly files nobody has a name for, with a sliver of code: it stays grey rather than passing for code.
        for (var i = 0; i < 40; i++) Add(builder, id++, 13, $"c{i}.bin", false, 200 * 1024);
        Add(builder, id++, 13, "tiny.rs", false, 100 * 1024);
        // A third known is enough to name it, even when the rest is unknown.
        for (var i = 0; i < 14; i++) Add(builder, id++, 14, $"m{i}.bin", false, 100 * 1024);
        for (var i = 0; i < 10; i++) Add(builder, id++, 14, $"m{i}.jpg", false, 60 * 1024);
        var result = Build(builder);
        var tree = new SpaceTree(result);

        Assert.DoesNotContain(result.Nodes, x => x.IsFile);
        Assert.Equal(FileCategory.Code, tree.CategoryOf(result.Nodes.Single(x => x.Name == "app")));
        Assert.Equal(FileCategory.Document, tree.CategoryOf(result.Nodes.Single(x => x.Name == "notes")));
        Assert.Equal(FileCategory.Other, tree.CategoryOf(result.Nodes.Single(x => x.Name == "cache")));
        Assert.Equal(FileCategory.Image, tree.CategoryOf(result.Nodes.Single(x => x.Name == "mixed")));
        // Everything below counts for the folders above: of what is known in Developer, code is the most, and that is half of it.
        Assert.Equal(FileCategory.Code, result.Nodes.Single(x => x.Name == "Developer").DominantCategory);
        Assert.Equal(FileCategory.Code, result.Nodes.Single(x => x.ParentId < 0).DominantCategory);
        // The answer rides in the node on the wire, and a node written without one still reads.
        var back = StorageNodeCodec.Decode(StorageNodeCodec.Encode(result.Nodes));
        Assert.Equal(result.Nodes, back);
        Assert.Equal(FileCategory.Code, back.Single(x => x.Name == "app").DominantCategory);
        Assert.Equal(FileCategory.Image, back.Single(x => x.Name == "mixed").DominantCategory);
    }

    [Fact]
    public void ACodeProjectsOwnFoldersAddUpToTheProjectsColour()
    {
        var builder = Builder();
        Add(builder, 10, 0, "project", true); Add(builder, 11, 10, "src", true); Add(builder, 12, 10, "target", true);
        for (var i = 0; i < 20; i++) Add(builder, 100 + i, 11, $"a{i}.cs", false, 100 * 1024);
        for (var i = 0; i < 20; i++) Add(builder, 200 + i, 12, $"b{i}.rlib", false, 400 * 1024);
        var tree = new SpaceTree(Build(builder));
        var project = tree.Children(tree.Root.Id).Single();
        Assert.Equal(FileCategory.Code, tree.CategoryOf(project));
        Assert.All(tree.Children(project.Id), x => Assert.Equal(FileCategory.Code, tree.CategoryOf(x)));
    }

    [Theory]
    [InlineData(FileCategory.Video)]
    [InlineData(FileCategory.Document)]
    [InlineData(FileCategory.System)]
    [InlineData(FileCategory.Other)]
    public void AFoldersKindSurvivesTheWire(FileCategory category)
    {
        var nodes = new[] { new SpaceNode(0, -1, @"C:\", 10, 10, 1, 1, false, null, category), new SpaceNode(1, 0, "a.mkv", 5, 5, 0, 0, true, DateTimeOffset.UnixEpoch, FileCategory.Other) };
        Assert.Equal(nodes, StorageNodeCodec.Decode(StorageNodeCodec.Encode(nodes)));
    }

    [Fact]
    public void EveryIconIsOnTheGridWithAbsoluteCommandsAndEveryKindOfFileHasOne()
    {
        Assert.All(StorageIconPaths.All.Values, data =>
        {
            Assert.StartsWith("M", data);
            Assert.Matches("^[MLHVACQZ0-9., -]+$", data);
            foreach (System.Text.RegularExpressions.Match number in System.Text.RegularExpressions.Regex.Matches(data, @"-?\d+(\.\d+)?"))
                Assert.InRange(double.Parse(number.Value, System.Globalization.CultureInfo.InvariantCulture), -1, 24);
        });
        foreach (var category in Enum.GetValues<FileCategory>())
            Assert.True(StorageIconPaths.TryGet(StorageIconPaths.ForCategory(category), out _), category.ToString());
        foreach (var scene in new[] { EmptyScene.Storage, EmptyScene.Layers, EmptyScene.Copy }) Assert.StartsWith("M", EmptySceneArt.PathOf(scene));
    }
}
