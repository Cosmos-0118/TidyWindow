using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TidyWindow.Next.Core;

/// <summary>A run of clusters of a non-resident attribute. <see cref="StartCluster"/> is -1 for a hole, which takes no space on the drive.</summary>
internal readonly record struct DataRun(long StartCluster, long Clusters);

/// <summary>The runs one record holds of an attribute, from virtual cluster <paramref name="StartVcn"/> on. A big, fragmented file keeps the rest in other records.</summary>
internal readonly record struct DataRunPart(long StartVcn, IReadOnlyList<DataRun> Runs);

/// <summary>Where a stretch of a file lives on the volume, in bytes.</summary>
internal readonly record struct MftExtent(long LogicalOffset, long PhysicalOffset, long Length);

/// <summary>
/// What one file record says about the file it describes: what the scan needs and nothing more. The name points into the record it was read from, so it is only good until
/// that record's buffer is reused.
/// </summary>
internal ref struct MftRecordFacts
{
    public bool InUse, IsDirectory, HasName, HasData;
    /// <summary>The record number of the file this record is an extension of, or 0 when this is the file's own (base) record.</summary>
    public long BaseRecord;
    public long ParentRecord;
    /// <summary>The last time the file was written, as a FILETIME. 0 when the record has none.</summary>
    public long Modified;
    /// <summary>Bytes the file takes on the drive, and its length in bytes, from its unnamed data stream. Resident data lives in the record itself and takes no clusters.</summary>
    public long Allocated, Logical;
    public ReadOnlySpan<char> Name;
    internal int NameRank;
}

/// <summary>
/// Reads NTFS file records ($MFT entries) from raw bytes, with no volume and no permissions involved, so every rule here can be tested on records made by hand. See
/// "NTFS Documentation" (Richard Russon, Yuval Fledel) for the layout. The numbers below are byte offsets inside the record or the attribute.
/// </summary>
internal static class NtfsMftParser
{
    /// <summary>The update sequence stride. NTFS protects every 512 bytes of a record, whatever the drive's sector size.</summary>
    public const int SectorStride = 512;
    public const long RecordNumberMask = 0x0000_FFFF_FFFF_FFFF;
    public const int RootRecord = 5;

    private const uint EndOfAttributes = 0xFFFF_FFFF, StandardInformation = 0x10, AttributeList = 0x20, FileName = 0x30, Data = 0x80;
    private const ushort InUseFlag = 0x0001, DirectoryFlag = 0x0002, CompressedFlag = 0x0001, SparseFlag = 0x8000;

    /// <summary>
    /// Puts back the two bytes NTFS swapped for a check value at the end of every 512 bytes, and confirms none was torn by a write that stopped halfway. Call once per record.
    /// False when this is not a file record, or when it is damaged: such a record is skipped, never guessed at.
    /// </summary>
    public static bool TryApplyFixup(Span<byte> record)
    {
        if (record.Length < 0x30 || !record[..4].SequenceEqual("FILE"u8)) return false;
        int offset = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]), count = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        var sectors = count - 1;
        if (sectors < 1 || sectors * SectorStride > record.Length || offset < 0x2A || offset + count * 2 > record.Length) return false;
        for (var sector = 0; sector < sectors; sector++)
        {
            var end = (sector + 1) * SectorStride - 2;
            if (record[end] != record[offset] || record[end + 1] != record[offset + 1]) return false;
            record[end] = record[offset + 2 * (sector + 1)];
            record[end + 1] = record[offset + 2 * (sector + 1) + 1];
        }
        return true;
    }

    /// <summary>Reads the facts of a record whose fixup has been applied. False when it is not a well-formed file record.</summary>
    public static bool TryRead(ReadOnlySpan<byte> record, out MftRecordFacts facts)
    {
        facts = default;
        if (record.Length < 0x30 || !record[..4].SequenceEqual("FILE"u8)) return false;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(record[0x16..]);
        facts.InUse = (flags & InUseFlag) != 0;
        facts.IsDirectory = (flags & DirectoryFlag) != 0;
        facts.BaseRecord = (long)(BinaryPrimitives.ReadUInt64LittleEndian(record[0x20..]) & (ulong)RecordNumberMask);
        var used = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(record[0x18..]), (uint)record.Length);
        var gotData = false;
        for (int at = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]); at + 0x18 <= used;)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record[at..]);
            if (type == EndOfAttributes) break;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(record[(at + 4)..]);
            if (length < 0x18 || length > used - at) break;
            var attribute = record.Slice(at, (int)length);
            at += (int)length;
            var resident = attribute[8] == 0;
            switch (type)
            {
                case StandardInformation when resident && TryValue(attribute, out var info) && info.Length >= 16:
                    facts.Modified = BinaryPrimitives.ReadInt64LittleEndian(info[8..]);
                    break;
                case FileName when resident && TryValue(attribute, out var value):
                    ReadName(value, ref facts);
                    break;
                case Data when attribute[9] == 0 && !gotData:
                    gotData = ReadData(attribute, resident, ref facts);
                    break;
            }
        }
        return true;
    }

    private static bool TryValue(ReadOnlySpan<byte> attribute, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (attribute.Length < 0x18) return false;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(attribute[0x10..]);
        var offset = BinaryPrimitives.ReadUInt16LittleEndian(attribute[0x14..]);
        if (offset > attribute.Length || length > attribute.Length - offset) return false;
        value = attribute.Slice(offset, (int)length);
        return true;
    }

    /// <summary>
    /// A file can have several names (a long one, a short 8.3 one, a hard link in another folder). The long Windows name wins over a POSIX one, which wins over the short one,
    /// and the first of equals stays, so a file is counted once, in one folder.
    /// </summary>
    private static void ReadName(ReadOnlySpan<byte> value, ref MftRecordFacts facts)
    {
        if (value.Length < 0x42) return;
        int length = value[0x40], space = value[0x41];
        if (length == 0 || 0x42 + length * 2 > value.Length) return;
        var rank = space switch { 1 or 3 => 3, 0 => 2, _ => 1 };
        if (facts.HasName && rank <= facts.NameRank) return;
        facts.HasName = true;
        facts.NameRank = rank;
        facts.ParentRecord = (long)(BinaryPrimitives.ReadUInt64LittleEndian(value) & (ulong)RecordNumberMask);
        facts.Name = MemoryMarshal.Cast<byte, char>(value.Slice(0x42, length * 2));
    }

    /// <summary>
    /// The unnamed data stream is the file's content. A compressed or sparse stream keeps its true size on the drive in the field after the real size, which is only there
    /// when the header is long enough to have it. Only the stream's first piece (starting at cluster 0) carries the sizes; a later piece is somebody's continuation.
    /// </summary>
    private static bool ReadData(ReadOnlySpan<byte> attribute, bool resident, ref MftRecordFacts facts)
    {
        if (resident)
        {
            if (attribute.Length < 0x18) return false;
            facts.HasData = true;
            facts.Logical = Clamp(BinaryPrimitives.ReadUInt32LittleEndian(attribute[0x10..]));
            return true;
        }
        if (attribute.Length < 0x40 || BinaryPrimitives.ReadInt64LittleEndian(attribute[0x10..]) != 0) return false;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(attribute[0x0C..]);
        var runsAt = BinaryPrimitives.ReadUInt16LittleEndian(attribute[0x20..]);
        var unit = BinaryPrimitives.ReadUInt16LittleEndian(attribute[0x22..]);
        var allocated = BinaryPrimitives.ReadInt64LittleEndian(attribute[0x28..]);
        var real = BinaryPrimitives.ReadInt64LittleEndian(attribute[0x30..]);
        if ((flags & (CompressedFlag | SparseFlag)) != 0 || unit > 0)
            if (runsAt >= 0x48 && attribute.Length >= 0x48) allocated = BinaryPrimitives.ReadInt64LittleEndian(attribute[0x40..]);
        facts.HasData = true;
        facts.Allocated = Clamp(allocated);
        facts.Logical = Clamp(real);
        return true;
    }

    // Sizes come from a disk that may be damaged: a negative or absurd one counts as nothing instead of ruining every total.
    private static long Clamp(long size) => size is < 0 or > (1L << 50) ? 0 : size;

    /// <summary>Decodes the compact run list of a non-resident attribute: each run is a length and a signed step from the previous run's start. False when it is malformed.</summary>
    public static bool TryDecodeRuns(ReadOnlySpan<byte> data, out List<DataRun> runs)
    {
        runs = [];
        long cluster = 0;
        for (var at = 0; at < data.Length && data[at] != 0;)
        {
            int lengthSize = data[at] & 0xF, offsetSize = data[at] >> 4;
            at++;
            if (lengthSize is 0 or > 8 || offsetSize > 8 || at + lengthSize + offsetSize > data.Length) return false;
            long clusters = 0;
            for (var i = 0; i < lengthSize; i++) clusters |= (long)data[at + i] << (8 * i);
            at += lengthSize;
            if (clusters <= 0) return false;
            if (offsetSize == 0) runs.Add(new DataRun(-1, clusters));
            else
            {
                long step = 0;
                for (var i = 0; i < offsetSize; i++) step |= (long)data[at + i] << (8 * i);
                if (offsetSize < 8 && (data[at + offsetSize - 1] & 0x80) != 0) step |= -1L << (8 * offsetSize);
                cluster += step;
                if (cluster < 0) return false;
                runs.Add(new DataRun(cluster, clusters));
            }
            at += offsetSize;
        }
        return true;
    }

    /// <summary>
    /// For $MFT itself: collects every piece of its unnamed data stream held in this record, and the records its attribute list says hold the rest. False when the list cannot be
    /// read (it is stored outside the record), in which case the table cannot be followed to its end.
    /// </summary>
    public static bool TryCollectData(ReadOnlySpan<byte> record, List<DataRunPart> parts, List<long> otherRecords)
    {
        if (record.Length < 0x30) return false;
        var used = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(record[0x18..]), (uint)record.Length);
        for (int at = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]); at + 0x18 <= used;)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record[at..]);
            if (type == EndOfAttributes) break;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(record[(at + 4)..]);
            if (length < 0x18 || length > used - at) break;
            var attribute = record.Slice(at, (int)length);
            at += (int)length;
            if (type == Data && attribute[8] != 0 && attribute[9] == 0 && attribute.Length >= 0x40)
            {
                var runsAt = BinaryPrimitives.ReadUInt16LittleEndian(attribute[0x20..]);
                if (runsAt < 0x40 || runsAt > attribute.Length || !TryDecodeRuns(attribute[runsAt..], out var runs)) return false;
                parts.Add(new DataRunPart(BinaryPrimitives.ReadInt64LittleEndian(attribute[0x10..]), runs));
            }
            else if (type == AttributeList)
            {
                if (attribute[8] != 0 || !TryValue(attribute, out var list)) return false;
                for (var entry = 0; entry + 0x1A <= list.Length;)
                {
                    var size = BinaryPrimitives.ReadUInt16LittleEndian(list[(entry + 4)..]);
                    if (size < 0x1A) break;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(list[entry..]) == Data && list[entry + 6] == 0)
                    {
                        var number = (long)(BinaryPrimitives.ReadUInt64LittleEndian(list[(entry + 0x10)..]) & (ulong)RecordNumberMask);
                        if (!otherRecords.Contains(number)) otherRecords.Add(number);
                    }
                    entry += size;
                }
            }
        }
        return true;
    }

    /// <summary>Lays the pieces of a stream end to end, by their first cluster, and says where each stretch is on the volume. Holes take no place on the drive but still count towards the offsets.</summary>
    public static List<MftExtent> ToExtents(IEnumerable<DataRunPart> parts, int bytesPerCluster)
    {
        var extents = new List<MftExtent>();
        var seen = new HashSet<long>();
        foreach (var part in parts.OrderBy(x => x.StartVcn))
        {
            if (!seen.Add(part.StartVcn)) continue;
            var logical = part.StartVcn * bytesPerCluster;
            foreach (var run in part.Runs)
            {
                var length = run.Clusters * bytesPerCluster;
                if (run.StartCluster >= 0) extents.Add(new MftExtent(logical, run.StartCluster * bytesPerCluster, length));
                logical += length;
            }
        }
        return extents;
    }
}
