using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// A file table the way a big, aged volume has it: in three pieces far apart, described by extension records that are themselves in the pieces (so the second can only be found
/// once the first has been read), named by an attribute list too big for the record and kept in clusters of its own.
/// </summary>
public sealed class NtfsFragmentedTableTests
{
    private const long Mb = 1024 * 1024;
    private const int Records = 24;

    /// <summary>The volume: 64 clusters of 4096, with the table's pieces at clusters 1-2, 10-11 and 20-21 and the attribute list at 30.</summary>
    private sealed class Image(int sector)
    {
        private readonly byte[] bytes = new byte[4096 * 64];
        private static readonly int[] Clusters = [1, 2, 10, 11, 20, 21];
        public int Reads, BulkReads;

        private readonly Dictionary<int, byte[]> asked = [];

        /// <summary>Puts a record in the table. <paramref name="good"/> is what the driver would say of it when the copy on the volume is damaged.</summary>
        public void Put(int number, byte[] record, byte[]? good = null)
        {
            record.CopyTo(bytes, Clusters[number / 4] * 4096 + number % 4 * MftRecord.Size);
            if (good is not null) asked[number] = good;
        }

        public void PutList(byte[] list) => list.CopyTo(bytes, 30 * 4096);

        public int Read(long offset, Span<byte> destination)
        {
            Reads++;
            return Copy(offset, destination);
        }

        public int ReadBulk(long offset, Span<byte> destination)
        {
            BulkReads++;
            return Copy(offset, destination);
        }

        private int Copy(long offset, Span<byte> destination)
        {
            // A real volume refuses anything that is not whole sectors at a sector offset.
            Assert.True(offset % sector == 0 && destination.Length % sector == 0, $"read of {destination.Length} at {offset} is not whole sectors of {sector}");
            if (offset >= bytes.Length) return 0;
            var count = (int)Math.Min(destination.Length, bytes.Length - offset);
            bytes.AsSpan((int)offset, count).CopyTo(destination);
            return count;
        }

        /// <summary>What the NTFS driver would answer for a record: the record found where it lies, with its check values put back.</summary>
        public bool Driver(long number, Span<byte> destination)
        {
            if (number >= Records) return false;
            var record = asked.TryGetValue((int)number, out var good) ? good : bytes.AsSpan(Clusters[number / 4] * 4096 + (int)(number % 4) * MftRecord.Size, MftRecord.Size).ToArray();
            record.CopyTo(destination);
            return NtfsMftParser.TryApplyFixup(destination);
        }
    }

    private static Image Build(int sector, bool tearTheTableRecords = false)
    {
        var image = new Image(sector);
        // Record 0 describes the first piece (clusters 1 and 2) and keeps its list of pieces in cluster 30: the entries come in an order that makes the third piece's record (9) unreadable
        // until the second's (2) has been read.
        image.PutList(MftRecord.ListOf(0, 9, 2));
        MftRecord Self() => new MftRecord().Name("$MFT", 5).ListOutside(0x60, [0x11, 0x01, 0x1E, 0x00]).NonResident(Records * MftRecord.Size, Records * MftRecord.Size, runs: [0x11, 0x02, 0x01, 0x00]);
        MftRecord Second() => new MftRecord().NonResident(2 * 4096, 2 * 4096, lowestVcn: 2, runs: [0x11, 0x02, 0x0A, 0x00]);
        MftRecord Third() => new MftRecord().NonResident(2 * 4096, 2 * 4096, lowestVcn: 4, runs: [0x11, 0x02, 0x14, 0x00]);
        image.Put(0, Self().Build(tearTheTableRecords), Self().Build());
        image.Put(2, Second().Build(tearTheTableRecords), Second().Build());
        image.Put(9, Third().Build(tearTheTableRecords), Third().Build());
        image.Put(3, MftRecord.File("near.bin", 6).NonResident(4096, 4096).Build());
        image.Put(5, MftRecord.Folder(".", 5).Build());
        image.Put(6, MftRecord.Folder("Users", 5).Build());
        image.Put(12, MftRecord.File("far.bin", 6).NonResident(100 * Mb, 100 * Mb).Build());
        image.Put(20, MftRecord.File("farther.bin", 6).NonResident(50 * Mb, 50 * Mb).Build());
        return image;
    }

    private static NtfsVolume Volume(int sector) => new(sector, 4096, MftRecord.Size, MftStartLcn: 1, MftValidDataLength: Records * MftRecord.Size, TotalClusters: 1_000_000, FreeClusters: 400_000);

    private const long Expected = Records * MftRecord.Size + 4096 + 100 * Mb + 50 * Mb;

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void ATableInThreePiecesWithAListOutsideItsRecordIsReadToTheEnd(int sector)
    {
        var image = Build(sector);
        var result = NtfsMftScanner.Scan(@"X:\", Volume(sector), image.Read, null, CancellationToken.None);
        Assert.Equal(Expected, result.ScannedAllocatedBytes);
        Assert.Equal(4, result.TotalFiles);
        Assert.Contains(result.LargestFiles, x => x.Path == @"X:\Users\far.bin");
        Assert.Contains(result.LargestFiles, x => x.Path == @"X:\Users\farther.bin");
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void TheDriverIsAskedForTheRecordsAndItsCheckValuesAreNotAppliedAgain(int sector)
    {
        // The table's own records are damaged on the volume, so only the driver's answers can describe the table; and they come with their check values already in place.
        var image = Build(sector, tearTheTableRecords: true);
        Assert.Throws<IOException>(() => NtfsMftScanner.Scan(@"X:\", Volume(sector), image.Read, null, CancellationToken.None));

        var result = NtfsMftScanner.Scan(@"X:\", Volume(sector), image.Read, null, CancellationToken.None, image.Driver);
        // Record 0 ($MFT's own entry) and the two extension records are torn where the scan reads them, so they count for nothing; every file in the three pieces is found.
        Assert.Equal(4096 + 100 * Mb + 50 * Mb, result.ScannedAllocatedBytes);
        Assert.Equal(3, result.TotalFiles);
    }

    [Fact]
    public void ADriverThatHasNoAnswerLeavesTheVolumeToBeReadDirectly()
    {
        var image = Build(512);
        var result = NtfsMftScanner.Scan(@"X:\", Volume(512), image.Read, null, CancellationToken.None, (_, _) => false);
        Assert.Equal(Expected, result.ScannedAllocatedBytes);
    }

    [Fact]
    public void TheBigReadsGoThroughTheBulkReaderAndTheSmallOnesDoNot()
    {
        var image = Build(512);
        var result = NtfsMftScanner.Scan(@"X:\", Volume(512), image.Read, null, CancellationToken.None, bulk: image.ReadBulk);
        Assert.Equal(Expected, result.ScannedAllocatedBytes);
        Assert.True(image.BulkReads >= 3, "the table is in three pieces");
        Assert.True(image.Reads > 0, "the first records are read the ordinary way");
    }

    [Fact]
    public void APieceNobodyCanFindIsNamedInTheError()
    {
        var image = Build(512);
        // The second piece's record is gone: the third piece's record lies in it, so it can never be read.
        image.Put(2, new MftRecord(flags: 0).Build());
        var error = Assert.Throws<IOException>(() => NtfsMftScanner.Scan(@"X:\", Volume(512), image.Read, null, CancellationToken.None));
        Assert.Contains("file table could not be read", error.Message);
        Assert.Contains("record", error.Message);
    }

    [Fact]
    public void EachWayTheTableCanFailSaysWhichOne()
    {
        var volume = Volume(512);
        Assert.Contains("first record could not be read", Assert.Throws<IOException>(() => NtfsMftScanner.Scan(@"X:\", volume, (_, _) => 0, null, CancellationToken.None)).Message);

        var damaged = Build(512, tearTheTableRecords: true);
        Assert.Contains("first record is damaged", Assert.Throws<IOException>(() => NtfsMftScanner.Scan(@"X:\", volume, damaged.Read, null, CancellationToken.None)).Message);

        // A list that points nowhere readable.
        var nolist = new Image(512);
        nolist.Put(0, new MftRecord().ListOutside(0x60, [0x11, 0x01, 0x7F, 0x00]).NonResident(Records * MftRecord.Size, Records * MftRecord.Size, runs: [0x11, 0x02, 0x01, 0x00]).Build());
        Assert.Contains("list", Assert.Throws<IOException>(() => NtfsMftScanner.Scan(@"X:\", volume, nolist.Read, null, CancellationToken.None)).Message);

        // A first record that says nothing of where the table is.
        var empty = new Image(512);
        empty.Put(0, MftRecord.File("$MFT", 5).Build());
        Assert.Contains("no part of it", Assert.Throws<IOException>(() => NtfsMftScanner.Scan(@"X:\", volume, empty.Read, null, CancellationToken.None)).Message);
    }

    [Fact]
    public void AScanOfFiftyThousandRecordsIsTheSameWhicheverThreadReadWhat()
    {
        // Enough records for a dozen chunks and every parser thread, made of files in folders; the answer must be exact, every time.
        const int count = 50_000, cluster = 4096;
        var image = new byte[cluster + count * MftRecord.Size];
        void Put(int number, byte[] record) => record.CopyTo(image, cluster + number * MftRecord.Size);
        var clusters = count * MftRecord.Size / cluster;
        Put(0, MftRecord.File("$MFT", 5).NonResident(count * MftRecord.Size, count * MftRecord.Size, runs: [0x12, (byte)(clusters & 0xFF), (byte)(clusters >> 8), 0x01, 0x00]).Build());
        Put(5, MftRecord.Folder(".", 5).Build());
        long expected = count * MftRecord.Size;
        var folders = Enumerable.Range(6, count - 6).Count(i => i % 50 == 6);
        for (var i = 6; i < count; i++)
        {
            if (i % 50 == 6) { Put(i, MftRecord.Folder($"d{i}", 5).Build()); continue; }
            // Each file is in the latest folder before it.
            Put(i, MftRecord.File($"f{i}.bin", i - (i - 6) % 50).NonResident(8192, 8000).Build());
            expected += 8192;
        }
        int Read(long offset, Span<byte> destination)
        {
            if (offset >= image.Length) return 0;
            var take = (int)Math.Min(destination.Length, image.Length - offset);
            image.AsSpan((int)offset, take).CopyTo(destination);
            return take;
        }
        var volume = new NtfsVolume(512, cluster, MftRecord.Size, MftStartLcn: 1, MftValidDataLength: count * MftRecord.Size, TotalClusters: 1_000_000, FreeClusters: 1000);

        SpaceScanResult? first = null;
        for (var run = 0; run < 3; run++)
        {
            var result = NtfsMftScanner.Scan(@"X:\", volume, Read, null, CancellationToken.None);
            Assert.Equal(expected, result.ScannedAllocatedBytes);
            Assert.Equal(count - 6 - folders + 1, result.TotalFiles);
            first ??= result;
            Assert.Equal(first.Nodes.Select(x => (x.Name, x.AllocatedBytes, x.FileCount)), result.Nodes.Select(x => (x.Name, x.AllocatedBytes, x.FileCount)));
        }
    }
}
