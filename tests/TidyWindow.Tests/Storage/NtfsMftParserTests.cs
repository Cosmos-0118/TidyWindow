using System.Buffers.Binary;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Builds NTFS file records byte by byte, the way a volume holds them, so the parser and the scanner can be tested without a drive or administrator rights.</summary>
internal sealed class MftRecord
{
    public const int Size = 1024;
    private const ushort Usn = 0x1234;
    private readonly byte[] bytes = new byte[Size];
    private int at = 0x38;

    public MftRecord(ushort flags = 1, long baseRecord = 0)
    {
        "FILE"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), 0x30);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), Size / 512 + 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x14), 0x38);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x16), flags);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x20), (ulong)baseRecord);
    }

    public static MftRecord Folder(string name, long parent) => new MftRecord(flags: 3).Name(name, parent);
    public static MftRecord File(string name, long parent) => new MftRecord().Name(name, parent);

    private Span<byte> Begin(uint type, int length, bool resident, string? stream = null)
    {
        var attribute = bytes.AsSpan(at, length);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute, type);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[4..], (uint)length);
        attribute[8] = (byte)(resident ? 0 : 1);
        if (stream is not null) { attribute[9] = (byte)stream.Length; BinaryPrimitives.WriteUInt16LittleEndian(attribute[0xA..], 0x18); Encoding.Unicode.GetBytes(stream).CopyTo(attribute[0x18..]); }
        at += length;
        return attribute;
    }

    public MftRecord Modified(long fileTime)
    {
        var attribute = Begin(0x10, 0x18 + 0x48, resident: true);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x10..], 0x48);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute[0x14..], 0x18);
        BinaryPrimitives.WriteInt64LittleEndian(attribute[(0x18 + 8)..], fileTime);
        return this;
    }

    public MftRecord Name(string name, long parent, byte space = 1)
    {
        var value = 0x42 + name.Length * 2;
        var attribute = Begin(0x30, (0x18 + value + 7) & ~7, resident: true);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x10..], (uint)value);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute[0x14..], 0x18);
        BinaryPrimitives.WriteUInt64LittleEndian(attribute[0x18..], (ulong)parent | (7UL << 48));
        attribute[0x18 + 0x40] = (byte)name.Length; attribute[0x18 + 0x41] = space;
        Encoding.Unicode.GetBytes(name).CopyTo(attribute[(0x18 + 0x42)..]);
        return this;
    }

    public MftRecord Resident(int length, string? stream = null)
    {
        var attribute = Begin(0x80, 0x20 + (stream?.Length ?? 0) * 2 + 8 & ~7, resident: true, stream);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x10..], (uint)length);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute[0x14..], (ushort)(0x18 + (stream?.Length ?? 0) * 2));
        return this;
    }

    /// <param name="compressed">The on-disk size field of a compressed or sparse stream; when given the header is the long form.</param>
    public MftRecord NonResident(long allocated, long real, long lowestVcn = 0, ushort flags = 0, long? compressed = null, byte[]? runs = null, ushort unit = 0, int? runsAt = null)
    {
        runs ??= [];
        var header = compressed is null ? 0x40 : 0x48;
        var attribute = Begin(0x80, (header + runs.Length + 1 + 7) & ~7, resident: false);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute[0xC..], flags);
        BinaryPrimitives.WriteInt64LittleEndian(attribute[0x10..], lowestVcn);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute[0x20..], (ushort)(runsAt ?? header));
        BinaryPrimitives.WriteUInt16LittleEndian(attribute[0x22..], unit);
        BinaryPrimitives.WriteInt64LittleEndian(attribute[0x28..], allocated);
        BinaryPrimitives.WriteInt64LittleEndian(attribute[0x30..], real);
        BinaryPrimitives.WriteInt64LittleEndian(attribute[0x38..], real);
        if (compressed is { } onDisk) BinaryPrimitives.WriteInt64LittleEndian(attribute[0x40..], onDisk);
        runs.CopyTo(attribute[header..]);
        return this;
    }

    /// <summary>An attribute list naming the records that hold the pieces of the unnamed data stream.</summary>
    public MftRecord DataIn(params long[] records)
    {
        var attribute = Begin(0x20, 0x18 + records.Length * 0x20, resident: true);
        BinaryPrimitives.WriteUInt32LittleEndian(attribute[0x10..], (uint)(records.Length * 0x20));
        BinaryPrimitives.WriteUInt16LittleEndian(attribute[0x14..], 0x18);
        for (var i = 0; i < records.Length; i++)
        {
            var entry = attribute[(0x18 + i * 0x20)..];
            BinaryPrimitives.WriteUInt32LittleEndian(entry, 0x80);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], 0x20);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[0x10..], (ulong)records[i] | (3UL << 48));
        }
        return this;
    }

    /// <summary>The bytes of an attribute list that names the records holding the pieces of the unnamed data stream, in the order given.</summary>
    public static byte[] ListOf(params long[] records)
    {
        var bytes = new byte[records.Length * 0x20];
        for (var i = 0; i < records.Length; i++)
        {
            var entry = bytes.AsSpan(i * 0x20);
            BinaryPrimitives.WriteUInt32LittleEndian(entry, 0x80);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], 0x20);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[0x10..], (ulong)records[i] | (3UL << 48));
        }
        return bytes;
    }

    /// <summary>An attribute list too big for the record, kept in clusters of its own: the record holds only how long it is and where.</summary>
    public MftRecord ListOutside(long length, byte[] runs)
    {
        var attribute = Begin(0x20, (0x40 + runs.Length + 1 + 7) & ~7, resident: false);
        BinaryPrimitives.WriteUInt16LittleEndian(attribute[0x20..], 0x40);
        BinaryPrimitives.WriteInt64LittleEndian(attribute[0x28..], (length + 4095) / 4096 * 4096);
        BinaryPrimitives.WriteInt64LittleEndian(attribute[0x30..], length);
        BinaryPrimitives.WriteInt64LittleEndian(attribute[0x38..], length);
        runs.CopyTo(attribute[0x40..]);
        return this;
    }

    /// <summary>The record as the volume stores it: an end marker, its used size, and the last two bytes of every 512 swapped for the check value.</summary>
    public byte[] Build(bool tear = false)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x18), (uint)(at + 8));
        var copy = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(0x30), Usn);
        for (var sector = 0; sector < Size / 512; sector++)
        {
            var end = (sector + 1) * 512 - 2;
            copy[0x30 + 2 * (sector + 1)] = copy[end]; copy[0x30 + 2 * (sector + 1) + 1] = copy[end + 1];
            BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(end), tear && sector == 1 ? (ushort)0xBEEF : Usn);
        }
        return copy;
    }
}

public sealed class NtfsMftParserTests
{
    private static MftRecordFacts Read(byte[] record, out bool ok, out List<char> name)
    {
        Assert.True(NtfsMftParser.TryApplyFixup(record));
        ok = NtfsMftParser.TryRead(record, out var facts);
        name = [.. facts.Name];
        return facts;
    }

    [Fact]
    public void FixupPutsBackTheBytesTheCheckValueReplaced()
    {
        var raw = MftRecord.File("a.txt", 5).Build();
        Assert.Equal(0x34, raw[510]);
        Assert.True(NtfsMftParser.TryApplyFixup(raw));
        Assert.Equal(0, raw[510]);
        Assert.Equal(0, raw[1022]);
    }

    [Fact]
    public void ATornOrForeignRecordIsRefused()
    {
        Assert.False(NtfsMftParser.TryApplyFixup(MftRecord.File("a.txt", 5).Build(tear: true)));
        var wrongSign = MftRecord.File("a.txt", 5).Build(); wrongSign[0] = (byte)'B';
        Assert.False(NtfsMftParser.TryApplyFixup(wrongSign));
        Assert.False(NtfsMftParser.TryApplyFixup(new byte[1024]));
        Assert.False(NtfsMftParser.TryApplyFixup(new byte[16]));
    }

    [Fact]
    public void ARecordSaysWhatItIs()
    {
        var facts = Read(MftRecord.Folder("Users", 5).Build(), out var ok, out var name);
        Assert.True(ok);
        Assert.True(facts.InUse); Assert.True(facts.IsDirectory); Assert.True(facts.HasName);
        Assert.Equal("Users", new string([.. name]));
        // The parent is the low 48 bits of the reference; the sequence number above them is not part of the record number.
        Assert.Equal(5, facts.ParentRecord);
        Assert.Equal(0, facts.BaseRecord);
    }

    [Fact]
    public void ADeletedRecordIsNotInUse()
    {
        var facts = Read(new MftRecord(flags: 0).Name("old.bin", 5).Build(), out _, out _);
        Assert.False(facts.InUse);
    }

    [Theory]
    [InlineData(2, 1, "long name.txt")]
    [InlineData(1, 2, "long name.txt")]
    [InlineData(3, 2, "long name.txt")]
    [InlineData(2, 3, "long name.txt")]
    public void TheWindowsNameBeatsTheShortOneInEitherOrder(byte firstSpace, byte secondSpace, string longName)
    {
        var record = new MftRecord();
        // The long name has space 1 (Windows) or 3 (Windows and short); the short one 2 (DOS).
        record.Name(firstSpace is 2 ? "LONGNA~1.TXT" : longName, 5, firstSpace).Name(secondSpace is 2 ? "LONGNA~1.TXT" : longName, 5, secondSpace);
        var facts = Read(record.Build(), out _, out var name);
        Assert.Equal(longName, new string([.. name]));
    }

    [Fact]
    public void OnlyAShortNameIsBetterThanNone()
    {
        var facts = Read(new MftRecord().Name("SHORT~1.TXT", 5, 2).Build(), out _, out var name);
        Assert.True(facts.HasName);
        Assert.Equal("SHORT~1.TXT", new string([.. name]));
    }

    [Fact]
    public void AHardLinkIsOneFileInOnePlace()
    {
        var record = new MftRecord().Name("first.bin", 20).Name("second.bin", 30);
        var facts = Read(record.Build(), out _, out var name);
        Assert.Equal("first.bin", new string([.. name]));
        Assert.Equal(20, facts.ParentRecord);
    }

    [Fact]
    public void ResidentDataLivesInTheRecordAndTakesNoClusters()
    {
        var facts = Read(MftRecord.File("tiny.txt", 5).Resident(321).Build(), out _, out _);
        Assert.True(facts.HasData);
        Assert.Equal(321, facts.Logical);
        Assert.Equal(0, facts.Allocated);
    }

    [Fact]
    public void NonResidentDataGivesItsAllocatedAndRealSize()
    {
        var facts = Read(MftRecord.File("big.bin", 5).NonResident(allocated: 8192, real: 5000).Build(), out _, out _);
        Assert.Equal(8192, facts.Allocated);
        Assert.Equal(5000, facts.Logical);
    }

    [Theory]
    [InlineData((ushort)0x0001)]
    [InlineData((ushort)0x8000)]
    public void ACompressedOrSparseFileCountsWhatItReallyTakes(ushort flags)
    {
        var facts = Read(MftRecord.File("c.dat", 5).NonResident(allocated: 10_000_000, real: 10_000_000, flags: flags, compressed: 300_000).Build(), out _, out _);
        Assert.Equal(300_000, facts.Allocated);
        Assert.Equal(10_000_000, facts.Logical);
    }

    [Fact]
    public void ACompressionUnitAloneAlsoSaysTheSizeIsTheCompressedOne()
    {
        var facts = Read(MftRecord.File("c.dat", 5).NonResident(allocated: 1_000_000, real: 1_000_000, unit: 4, compressed: 123_000).Build(), out _, out _);
        Assert.Equal(123_000, facts.Allocated);
    }

    [Fact]
    public void AShortHeaderHasNoCompressedSizeToRead()
    {
        // The flag says compressed but the header ends before the field: the allocated size is all there is.
        var facts = Read(MftRecord.File("c.dat", 5).NonResident(allocated: 1_000_000, real: 900_000, flags: 0x0001).Build(), out _, out _);
        Assert.Equal(1_000_000, facts.Allocated);
    }

    [Fact]
    public void AFileWithoutTheFlagsIgnoresTheFieldAfterTheRealSize()
    {
        var facts = Read(MftRecord.File("p.dat", 5).NonResident(allocated: 1_000_000, real: 900_000, compressed: 5).Build(), out _, out _);
        Assert.Equal(1_000_000, facts.Allocated);
    }

    [Fact]
    public void OnlyTheFirstPieceOfAStreamCarriesItsSize()
    {
        var facts = Read(MftRecord.File("part.bin", 5).NonResident(allocated: 4096, real: 4096, lowestVcn: 12).Build(), out _, out _);
        Assert.False(facts.HasData);
    }

    [Fact]
    public void ANamedStreamIsNotTheFile()
    {
        var facts = Read(MftRecord.File("down.zip", 5).Resident(26, stream: "Zone.Identifier").NonResident(4096, 4000).Build(), out _, out _);
        Assert.Equal(4096, facts.Allocated);
        Assert.Equal(4000, facts.Logical);
    }

    [Fact]
    public void AnExtensionRecordNamesItsBaseByTheLow48Bits()
    {
        var facts = Read(new MftRecord(baseRecord: 0x0005_0000_0000_0042).NonResident(8192, 8000).Build(), out _, out _);
        Assert.Equal(0x42, facts.BaseRecord);
        Assert.True(facts.HasData);
    }

    [Fact]
    public void TheWriteTimeComesFromTheStandardInformation()
    {
        var facts = Read(MftRecord.File("t.txt", 5).Modified(133_000_000_000_000_000).Build(), out _, out _);
        Assert.Equal(133_000_000_000_000_000, facts.Modified);
    }

    [Fact]
    public void AbsurdSizesCountAsNothing()
    {
        var facts = Read(MftRecord.File("x.bin", 5).NonResident(allocated: -5, real: long.MaxValue).Build(), out _, out _);
        Assert.Equal(0, facts.Allocated);
        Assert.Equal(0, facts.Logical);
    }

    [Fact]
    public void RunsAreDecodedWithTheirSignedSteps()
    {
        // 4 clusters at 0x20, then 2 clusters 8 back (cluster 0x18), then a 3-cluster hole, then 1 cluster 0x100 forward.
        byte[] runs = [0x11, 0x04, 0x20, 0x11, 0x02, 0xF8, 0x01, 0x03, 0x21, 0x01, 0x00, 0x01, 0x00];
        Assert.True(NtfsMftParser.TryDecodeRuns(runs, out var decoded));
        Assert.Equal(new[] { new DataRun(0x20, 4), new DataRun(0x18, 2), new DataRun(-1, 3), new DataRun(0x118, 1) }, decoded.ToArray());
    }

    [Fact]
    public void ADamagedRunListIsRefused()
    {
        Assert.False(NtfsMftParser.TryDecodeRuns([0x11, 0x04], out _));
        Assert.False(NtfsMftParser.TryDecodeRuns([0x11, 0x00, 0x05, 0x00], out _));
        Assert.False(NtfsMftParser.TryDecodeRuns([0x11, 0x04, 0x80, 0x00], out _));
        Assert.False(NtfsMftParser.TryDecodeRuns([0x91, 0x04, 0x00, 0x00], out _));
    }

    [Fact]
    public void ThePiecesOfAStreamLieEndToEndAndHolesTakeNoPlace()
    {
        var parts = new[]
        {
            new DataRunPart(0, [new DataRun(100, 2), new DataRun(-1, 1), new DataRun(300, 1)]),
            new DataRunPart(4, [new DataRun(500, 2)]),
        };
        var extents = NtfsMftParser.ToExtents(parts.Reverse(), 4096);
        Assert.Equal(new[] { new MftExtent(0, 100 * 4096, 2 * 4096), new MftExtent(3 * 4096, 300 * 4096, 4096), new MftExtent(4 * 4096, 500 * 4096, 2 * 4096) }, extents.ToArray());
    }

    [Fact]
    public void AListKeptOutsideTheRecordIsReadThroughTheLoaderOrNotAtAll()
    {
        byte[] runs = [0x11, 0x04, 0x01, 0x00];
        var record = new MftRecord().ListOutside(0x60, [0x11, 0x01, 0x1E, 0x00]).NonResident(16384, 16384, runs: runs).Build();
        Assert.True(NtfsMftParser.TryApplyFixup(record));

        // Nobody to read it: the table cannot be followed to its end, which is said and not guessed at.
        Assert.False(NtfsMftParser.TryCollectData(record, [], []));
        IReadOnlyList<DataRun>? asked = null; long askedLength = 0;
        var parts = new List<DataRunPart>(); var others = new List<long>();
        Assert.True(NtfsMftParser.TryCollectData(record, parts, others, (list, length) => { asked = list; askedLength = length; return MftRecord.ListOf(0, 31, 30); }));
        Assert.Equal(new[] { new DataRun(0x1E, 1) }, asked!.ToArray());
        Assert.Equal(0x60, askedLength);
        Assert.Equal(new long[] { 0, 31, 30 }, others.ToArray());
        Assert.Single(parts);
        // A loader that cannot read it, or that hands back too little, fails the same way.
        Assert.False(NtfsMftParser.TryCollectData(record, [], [], (_, _) => null));
        Assert.False(NtfsMftParser.TryCollectData(record, [], [], (_, _) => new byte[8]));
    }

    [Fact]
    public void AFilesListNamesEveryOtherRecordItsNameTimesAndDataAreIn()
    {
        var record = new MftRecord().DataIn(7, 40, 41, 40).NonResident(8192, 8000).Build();
        Assert.True(NtfsMftParser.TryApplyFixup(record));
        var others = new List<long>();
        Assert.True(NtfsMftParser.TryCollectListed(record, 7, others));
        Assert.Equal(new long[] { 40, 41 }, others.ToArray());

        // A file with no list has no other records, and a list that cannot be read is not the same as no list.
        var plain = MftRecord.File("a.txt", 5).Build();
        Assert.True(NtfsMftParser.TryApplyFixup(plain));
        Assert.True(NtfsMftParser.TryCollectListed(plain, 8, others = []));
        Assert.Empty(others);
        var outside = new MftRecord().ListOutside(0x40, [0x11, 0x01, 0x1E, 0x00]).Build();
        Assert.True(NtfsMftParser.TryApplyFixup(outside));
        Assert.False(NtfsMftParser.TryCollectListed(outside, 9, []));
    }

    [Fact]
    public void ARecordTheDriverHandedOverIsRecognisedWithoutItsCheckValues()
    {
        var raw = MftRecord.File("a.txt", 5).Build();
        var handed = (byte[])raw.Clone();
        Assert.True(NtfsMftParser.TryApplyFixup(handed));
        // Once the check values are back, a second fixup refuses the record, which is why a record from the driver is only looked at.
        Assert.False(NtfsMftParser.TryApplyFixup(handed));
        Assert.True(NtfsMftParser.IsFileRecord(handed));
        Assert.True(NtfsMftParser.TryRead(handed, out var facts));
        Assert.True(facts.InUse);
        var wrong = (byte[])handed.Clone(); wrong[0] = (byte)'X';
        Assert.False(NtfsMftParser.IsFileRecord(wrong));
        Assert.False(NtfsMftParser.IsFileRecord(new byte[1024]));
        Assert.False(NtfsMftParser.IsFileRecord(new byte[20]));
        var lying = (byte[])handed.Clone(); BinaryPrimitives.WriteUInt32LittleEndian(lying.AsSpan(0x18), 5000);
        Assert.False(NtfsMftParser.IsFileRecord(lying));
    }

    [Fact]
    public void TheTableDescribesItselfAndNamesTheRecordsThatHoldTheRest()
    {
        byte[] runs = [0x11, 0x04, 0x01, 0x00];
        var record = new MftRecord().DataIn(0, 30, 31, 30).NonResident(16384, 16384, runs: runs).Build();
        Assert.True(NtfsMftParser.TryApplyFixup(record));
        var parts = new List<DataRunPart>(); var others = new List<long>();
        Assert.True(NtfsMftParser.TryCollectData(record, parts, others));
        Assert.Equal(new[] { new DataRun(1, 4) }, Assert.Single(parts).Runs.ToArray());
        Assert.Equal(new long[] { 0, 30, 31 }, others.ToArray());
    }
}
