using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>What the volume says about itself: the sizes everything else is laid out in, and where its file table starts.</summary>
internal readonly record struct NtfsVolume(int BytesPerSector, int BytesPerCluster, int BytesPerRecord, long MftStartLcn, long MftValidDataLength, long TotalClusters, long FreeClusters);

/// <summary>Reads bytes from the volume at an offset. Returns how many it read; fewer than asked means the end.</summary>
internal delegate int VolumeRead(long offset, Span<byte> destination);

/// <summary>
/// Sizes a whole NTFS drive in seconds by reading its file table ($MFT) straight off the volume instead of asking Windows about each folder, which is how Everything and
/// WizTree do it. Reading the volume needs administrator rights, so this runs in the elevated helper. It only reads: nothing is written to the drive, and the file table is
/// read as it is, in big sequential chunks. Each file is counted once, however many names it has, and a compressed or sparse file counts what it really takes on the drive.
/// Only a file's main (unnamed) data counts; the small named streams NTFS keeps beside it (a download's origin mark, say) do not.
/// </summary>
public static class NtfsMftScanner
{
    /// <summary>How much of the file table is read at a time. A multiple of every record and cluster size.</summary>
    public const int ChunkBytes = 4 * 1024 * 1024;

    private const uint GenericRead = 0x80000000, ShareAll = 7, OpenExisting = 3, GetNtfsVolumeData = 0x00090064;

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumeDataBuffer
    {
        public long VolumeSerialNumber, NumberSectors, TotalClusters, FreeClusters, TotalReserved;
        public uint BytesPerSector, BytesPerCluster, BytesPerFileRecordSegment, ClustersPerFileRecordSegment;
        public long MftValidDataLength, MftStartLcn, Mft2StartLcn, MftZoneStart, MftZoneEnd;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, uint inputSize, out VolumeDataBuffer output, uint outputSize, out uint returned, IntPtr overlapped);

    /// <summary>Sizes every folder and file of an NTFS drive.</summary>
    /// <param name="driveRoot">The drive, such as <c>C:\</c>.</param>
    /// <exception cref="UnauthorizedAccessException">The volume cannot be opened because the program is not running as administrator.</exception>
    /// <exception cref="IOException">The drive is not NTFS, or its file table could not be read.</exception>
    /// <exception cref="OperationCanceledException">The scan was cancelled.</exception>
    public static SpaceScanResult Scan(string driveRoot, IProgress<SpaceScanProgress>? progress, CancellationToken cancellationToken)
    {
        if (driveRoot is not { Length: >= 2 } || !char.IsAsciiLetter(driveRoot[0]) || driveRoot[1] != ':') throw new ArgumentException("That is not a drive.", nameof(driveRoot));
        var letter = char.ToUpperInvariant(driveRoot[0]);
        using var handle = CreateFileW($@"\\.\{letter}:", GenericRead, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            throw error == 5 ? new UnauthorizedAccessException("Reading a drive's file table needs administrator permission.") : new IOException($"Drive {letter}: could not be opened (error {error}).");
        }
        if (!DeviceIoControl(handle, GetNtfsVolumeData, IntPtr.Zero, 0, out var data, (uint)Marshal.SizeOf<VolumeDataBuffer>(), out _, IntPtr.Zero))
            throw new IOException($"Drive {letter}: is not an NTFS drive.");
        var volume = new NtfsVolume((int)data.BytesPerSector, (int)data.BytesPerCluster, (int)data.BytesPerFileRecordSegment, data.MftStartLcn, data.MftValidDataLength, data.TotalClusters, data.FreeClusters);
        return Scan($@"{letter}:\", volume, (offset, destination) => RandomAccess.Read(handle, destination, offset), progress, cancellationToken);
    }

    /// <summary>The scan itself, on any source of bytes laid out like an NTFS volume. Tests give it a small one made by hand.</summary>
    internal static SpaceScanResult Scan(string root, NtfsVolume volume, VolumeRead read, IProgress<SpaceScanProgress>? progress, CancellationToken cancellationToken)
    {
        if (volume.BytesPerRecord < 1024 || volume.BytesPerRecord > 65536 || volume.BytesPerCluster < 512 || ChunkBytes % volume.BytesPerRecord != 0 || ChunkBytes % volume.BytesPerCluster != 0)
            throw new IOException("This drive's file table is laid out in a way the scan does not understand.");
        var clock = Stopwatch.StartNew();
        var extents = FindFileTable(volume, read);
        var table = new FileTable(extents, read);
        var records = (int)Math.Min(volume.MftValidDataLength / volume.BytesPerRecord, int.MaxValue - 1);
        var builder = new SpaceTreeBuilder(records);
        long scanned = 0, bytes = 0;
        var report = Stopwatch.StartNew();
        void Say(string phase) => progress?.Report(new SpaceScanProgress(phase, scanned, records, bytes));

        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            Say("Reading the file table");
            for (long offset = 0; offset < records * (long)volume.BytesPerRecord; offset += ChunkBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var want = (int)Math.Min(ChunkBytes, records * (long)volume.BytesPerRecord - offset);
                var got = table.Read(offset, buffer.AsSpan(0, want));
                if (got < volume.BytesPerRecord) break;
                for (var at = 0; at + volume.BytesPerRecord <= got; at += volume.BytesPerRecord)
                {
                    Apply(builder, buffer.AsSpan(at, volume.BytesPerRecord), (offset + at) / volume.BytesPerRecord, ref bytes);
                    scanned++;
                }
                if (report.ElapsedMilliseconds >= 200) { report.Restart(); Say("Reading the file table"); }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        Say("Adding up folders");
        return builder.Build(NtfsMftParser.RootRecord, root, "mft", volume.TotalClusters * volume.BytesPerCluster, volume.FreeClusters * volume.BytesPerCluster, clock.Elapsed, 0, cancellationToken);
    }

    /// <summary>
    /// $MFT describes itself in its own first record: the clusters it occupies. A table that has grown fragmented keeps the rest in extension records named by an attribute list,
    /// and those are found through the clusters already known (the first records are always in the first piece).
    /// </summary>
    private static List<MftExtent> FindFileTable(NtfsVolume volume, VolumeRead read)
    {
        const string Unreadable = "The drive's file table could not be read.";
        var first = new byte[volume.BytesPerRecord];
        if (ReadFully(read, volume.MftStartLcn * volume.BytesPerCluster, first) < first.Length || !NtfsMftParser.TryApplyFixup(first)) throw new IOException(Unreadable);
        var parts = new List<DataRunPart>();
        var others = new List<long>();
        if (!NtfsMftParser.TryCollectData(first, parts, others)) throw new IOException(Unreadable);
        var known = new FileTable(NtfsMftParser.ToExtents(parts, volume.BytesPerCluster), read);
        var extra = new byte[volume.BytesPerRecord];
        foreach (var number in others.Where(x => x != 0))
        {
            if (known.Read(number * volume.BytesPerRecord, extra) < extra.Length || !NtfsMftParser.TryApplyFixup(extra) || !NtfsMftParser.TryCollectData(extra, parts, []))
                throw new IOException(Unreadable);
        }
        var extents = NtfsMftParser.ToExtents(parts, volume.BytesPerCluster);
        if (extents.Count == 0) throw new IOException(Unreadable);
        return extents;
    }

    /// <summary>Puts what one record says into the tree. Records of deleted files, torn records and records of other things are skipped.</summary>
    private static void Apply(SpaceTreeBuilder builder, Span<byte> record, long number, ref long bytes)
    {
        if (!NtfsMftParser.TryApplyFixup(record) || !NtfsMftParser.TryRead(record, out var facts) || !facts.InUse) return;
        // A record that extends another one adds to that file; the file's own record is the one that says what it is.
        var owner = facts.BaseRecord == 0 ? number : facts.BaseRecord;
        if (owner >= builder.Capacity) return;
        var id = (int)owner;
        builder.Declare(id, facts.BaseRecord == 0 && facts.IsDirectory);
        if (facts.HasName && (facts.BaseRecord == 0 || !builder.HasName(id)) && facts.ParentRecord < builder.Capacity) builder.Name(id, (int)facts.ParentRecord, facts.Name);
        if (facts.HasData) { builder.Size(id, facts.Allocated, facts.Logical); bytes += facts.Allocated; }
        if (facts.Modified != 0) builder.Modified(id, facts.Modified);
    }

    private static int ReadFully(VolumeRead read, long offset, Span<byte> destination)
    {
        var done = 0;
        while (done < destination.Length)
        {
            var got = read(offset + done, destination[done..]);
            if (got <= 0) break;
            done += got;
        }
        return done;
    }

    /// <summary>The file table as one stream of bytes, whatever order and pieces it lies on the drive in.</summary>
    private sealed class FileTable(IReadOnlyList<MftExtent> extents, VolumeRead source)
    {
        /// <summary>Reads from a position in the table. Returns fewer bytes than asked only at its end.</summary>
        public int Read(long offset, Span<byte> destination)
        {
            var done = 0;
            while (done < destination.Length)
            {
                var extent = Find(offset + done);
                if (extent is null) break;
                var inside = offset + done - extent.Value.LogicalOffset;
                var take = (int)Math.Min(destination.Length - done, extent.Value.Length - inside);
                var got = ReadFully(source, extent.Value.PhysicalOffset + inside, destination.Slice(done, take));
                done += got;
                if (got < take) break;
            }
            return done;
        }

        private MftExtent? Find(long offset)
        {
            int low = 0, high = extents.Count - 1;
            while (low <= high)
            {
                var middle = (low + high) / 2;
                var extent = extents[middle];
                if (offset < extent.LogicalOffset) high = middle - 1;
                else if (offset >= extent.LogicalOffset + extent.Length) low = middle + 1;
                else return extent;
            }
            return null;
        }
    }
}
