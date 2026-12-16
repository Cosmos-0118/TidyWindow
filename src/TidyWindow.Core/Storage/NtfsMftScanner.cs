using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace TidyWindow.Next.Core;

/// <summary>What the volume says about itself: the sizes everything else is laid out in, and where its file table starts. <paramref name="Serial"/> tells one volume from another.</summary>
internal readonly record struct NtfsVolume(int BytesPerSector, int BytesPerCluster, int BytesPerRecord, long MftStartLcn, long MftValidDataLength, long TotalClusters, long FreeClusters, long Serial = 0);

/// <summary>Reads bytes from the volume at an offset. Returns how many it read; fewer than asked means the end.</summary>
internal delegate int VolumeRead(long offset, Span<byte> destination);

/// <summary>
/// Asks the NTFS driver itself for one file record, with its check values already put back, whatever way the file table lies on the drive. False when it has no such record.
/// <paramref name="destination"/> is one record long.
/// </summary>
internal delegate bool RecordRead(long number, Span<byte> destination);

/// <summary>A buffer whose memory address is a multiple of 4096, which a read of the volume that skips the system cache requires of it.</summary>
internal sealed class AlignedBuffer
{
    public const int Alignment = 4096;
    private readonly byte[] array;
    private readonly int offset;

    public AlignedBuffer(int size)
    {
        // A pinned array does not move, so its address can be rounded up once and the slice stays aligned.
        array = GC.AllocateUninitializedArray<byte>(size + Alignment, pinned: true);
        offset = (int)((Alignment - (long)Marshal.UnsafeAddrOfPinnedArrayElement(array, 0) % Alignment) % Alignment);
        Size = size;
    }

    public int Size { get; }
    public Span<byte> Span => array.AsSpan(offset, Size);
}

/// <summary>What reading a file table leaves behind: every entry in a builder, ready to be added up, and how much was seen.</summary>
internal sealed record MftTable(SpaceTreeBuilder Builder, int Records, long Scanned, long Bytes);

/// <summary>
/// Sizes a whole NTFS drive in seconds by reading its file table ($MFT) straight off the volume instead of asking Windows about each folder, which is how Everything and
/// WizTree do it. Reading the volume needs administrator rights, so this runs in the elevated helper. It only reads: nothing is written to the drive, and the file table is
/// read as it is, in big sequential chunks that are handed to several threads to parse. Each file is counted once, however many names it has, and a compressed or sparse file
/// counts what it really takes on the drive. Only a file's main (unnamed) data counts; the small named streams NTFS keeps beside it (a download's origin mark, say) do not.
/// </summary>
public static class NtfsMftScanner
{
    /// <summary>How much of the file table is read at a time. A multiple of every record, sector and cluster size.</summary>
    public const int ChunkBytes = 4 * 1024 * 1024;

    /// <summary>Sizes every folder and file of an NTFS drive.</summary>
    /// <param name="driveRoot">The drive, such as <c>C:\</c>.</param>
    /// <exception cref="UnauthorizedAccessException">The volume cannot be opened because the program is not running as administrator.</exception>
    /// <exception cref="IOException">The drive is not NTFS, or its file table could not be read.</exception>
    /// <exception cref="OperationCanceledException">The scan was cancelled.</exception>
    public static SpaceScanResult Scan(string driveRoot, IProgress<SpaceScanProgress>? progress, CancellationToken cancellationToken)
    {
        var letter = LetterOf(driveRoot);
        using var volume = NtfsVolumeHandle.Open(letter);
        return Scan($@"{letter}:\", volume.Volume, volume.Read, progress, cancellationToken, volume.Records, volume.Bulk);
    }

    /// <summary>The upper-case letter of a drive such as <c>c:\</c>.</summary>
    internal static char LetterOf(string driveRoot)
    {
        if (driveRoot is not { Length: >= 2 } || !char.IsAsciiLetter(driveRoot[0]) || driveRoot[1] != ':') throw new ArgumentException("That is not a drive.", nameof(driveRoot));
        return char.ToUpperInvariant(driveRoot[0]);
    }

    /// <summary>The scan itself, on any source of bytes laid out like an NTFS volume. Tests give it a small one made by hand.</summary>
    /// <param name="records">Fetches single records from the driver; null (a volume made by hand) reads them off the volume instead.</param>
    /// <param name="bulk">Reads the table's big chunks without going through the system cache; null reads them with <paramref name="read"/>.</param>
    internal static SpaceScanResult Scan(string root, NtfsVolume volume, VolumeRead read, IProgress<SpaceScanProgress>? progress, CancellationToken cancellationToken,
        RecordRead? records = null, VolumeRead? bulk = null)
    {
        var clock = Stopwatch.StartNew();
        var table = ReadTable(volume, read, bulk, records, progress, cancellationToken);
        progress?.Report(new SpaceScanProgress("Adding up folders", table.Scanned, table.Records, table.Bytes));
        return table.Builder.Build(NtfsMftParser.RootRecord, root, "mft", volume.TotalClusters * volume.BytesPerCluster, volume.FreeClusters * volume.BytesPerCluster, clock.Elapsed, 0, cancellationToken);
    }

    /// <summary>
    /// Reads the whole file table into a builder. A reader thread takes the table in big chunks along its pieces on the drive while several others parse the records of the chunks
    /// already read; each record number belongs to one chunk, so the threads write their own entries and need no lock. A record that extends another one is set aside and added
    /// to its file after all the file's own records are in.
    /// </summary>
    internal static MftTable ReadTable(NtfsVolume volume, VolumeRead read, VolumeRead? bulk, RecordRead? recordRead, IProgress<SpaceScanProgress>? progress, CancellationToken cancellationToken)
    {
        var sector = volume.BytesPerSector;
        if (volume.BytesPerRecord < 1024 || volume.BytesPerRecord > 65536 || volume.BytesPerCluster < 512 || ChunkBytes % volume.BytesPerRecord != 0 || ChunkBytes % volume.BytesPerCluster != 0
            || sector < 512 || (sector & (sector - 1)) != 0 || ChunkBytes % sector != 0 || volume.BytesPerCluster % sector != 0)
            throw new IOException("This drive's file table is laid out in a way the scan does not understand.");
        var record = volume.BytesPerRecord;
        var extents = FindFileTable(volume, read, recordRead);
        var table = new FileTable(extents, read, sector);
        var bulkTable = bulk is null ? table : new FileTable(extents, bulk, sector);
        var tableBytes = extents[^1].LogicalOffset + extents[^1].Length;
        var records = (int)Math.Min(Math.Max(volume.MftValidDataLength, tableBytes) / record, int.MaxValue - 1);
        var builder = new SpaceTreeBuilder(records);
        var total = records * (long)record;
        long scanned = 0, bytes = 0;
        var report = Stopwatch.StartNew();
        void Say() => progress?.Report(new SpaceScanProgress("Reading the file table", Interlocked.Read(ref scanned), records, Interlocked.Read(ref bytes)));

        var chunks = (int)Math.Min((total + ChunkBytes - 1) / ChunkBytes, int.MaxValue);
        var parsers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        // The buffers are what keeps the reader from running far ahead of the parsers: it waits for one to come back before reading the next chunk.
        var size = (int)Math.Min(ChunkBytes, (total + sector - 1) / sector * sector);
        var free = Channel.CreateUnbounded<AlignedBuffer>();
        for (var i = 0; i < Math.Min(parsers + 2, Math.Max(chunks, 1)); i++) free.Writer.TryWrite(new AlignedBuffer(size));
        var work = Channel.CreateBounded<Chunk>(new BoundedChannelOptions(4) { SingleWriter = true, SingleReader = false });
        var extensions = new List<Extension>();
        Exception? fault = null;
        using var pipeline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = pipeline.Token;

        var workers = Enumerable.Range(0, parsers).Select(_ => Task.Run(async () =>
        {
            var filler = new SpaceTreeBuilder.Filler(builder);
            var mine = new List<Extension>();
            try
            {
                await foreach (var chunk in work.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    try
                    {
                        var allocated = ParseChunk(chunk, record, builder.Capacity, filler, mine);
                        Interlocked.Add(ref scanned, chunk.Length / record);
                        Interlocked.Add(ref bytes, allocated);
                    }
                    finally { free.Writer.TryWrite(chunk.Buffer); }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Interlocked.CompareExchange(ref fault, ex, null); pipeline.Cancel(); }
            finally
            {
                filler.Finish();
                lock (extensions) extensions.AddRange(mine);
            }
        })).ToArray();

        try
        {
            Say();
            for (long offset = 0; offset < total; offset += ChunkBytes)
            {
                token.ThrowIfCancellationRequested();
                var want = (int)Math.Min(ChunkBytes, total - offset);
                var buffer = free.Reader.ReadAsync(token).AsTask().GetAwaiter().GetResult();
                // The read is a whole number of sectors; the table's pieces end on clusters, so a chunk that reaches the end of the table just comes back shorter.
                var got = Math.Min(bulkTable.Read(offset, buffer.Span[..Math.Min(buffer.Size, (want + sector - 1) / sector * sector)]), want);
                if (got < record) { free.Writer.TryWrite(buffer); break; }
                work.Writer.WriteAsync(new Chunk(buffer, got, offset / record), token).AsTask().GetAwaiter().GetResult();
                if (report.ElapsedMilliseconds >= 200) { report.Restart(); Say(); }
            }
        }
        catch (OperationCanceledException) when (fault is not null) { }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
        finally
        {
            work.Writer.TryComplete();
            Task.WaitAll(workers);
        }
        if (fault is not null) ExceptionDispatchInfo.Capture(fault).Throw();
        cancellationToken.ThrowIfCancellationRequested();

        // Pieces of files that live in other records are added once every file's own record is in; in record order, so the result does not depend on which thread was quicker.
        foreach (var extension in extensions.OrderBy(x => x.Number)) Add(builder, extension, ref bytes);
        return new MftTable(builder, records, scanned, bytes);
    }

    private sealed record Chunk(AlignedBuffer Buffer, int Length, long First);

    /// <summary>What an extension record says about the file it extends.</summary>
    private readonly record struct Extension(long Number, long Owner, bool HasName, long Parent, string Name, bool HasData, long Allocated, long Logical, long Modified);

    /// <summary>Parses the records of one chunk. Returns the bytes the files in it take.</summary>
    private static long ParseChunk(Chunk chunk, int recordSize, int capacity, SpaceTreeBuilder.Filler filler, List<Extension> extensions)
    {
        long allocated = 0;
        var span = chunk.Buffer.Span;
        for (var i = 0; i < chunk.Length / recordSize; i++)
        {
            var record = span.Slice(i * recordSize, recordSize);
            var number = chunk.First + i;
            if (!NtfsMftParser.TryApplyFixup(record) || !NtfsMftParser.TryRead(record, out var facts) || !facts.InUse) continue;
            if (facts.BaseRecord != 0)
            {
                extensions.Add(new Extension(number, facts.BaseRecord, facts.HasName, facts.ParentRecord, facts.HasName ? new string(facts.Name) : "", facts.HasData, facts.Allocated, facts.Logical, facts.Modified));
                continue;
            }
            if (number >= capacity) continue;
            filler.Put((int)number, facts.IsDirectory, facts.HasName && facts.ParentRecord < capacity, (int)facts.ParentRecord, facts.Name, facts.HasData, facts.Allocated, facts.Logical, facts.Modified);
            if (facts.HasData) allocated += facts.Allocated;
        }
        return allocated;
    }

    private static void Add(SpaceTreeBuilder builder, Extension extension, ref long bytes)
    {
        if (extension.Owner >= builder.Capacity) return;
        var id = (int)extension.Owner;
        builder.Declare(id, folder: false);
        if (extension.HasName && !builder.HasName(id) && extension.Parent < builder.Capacity) builder.Name(id, (int)extension.Parent, extension.Name);
        if (extension.HasData) { builder.Size(id, extension.Allocated, extension.Logical); bytes += extension.Allocated; }
        if (extension.Modified != 0) builder.Modified(id, extension.Modified);
    }

    /// <summary>
    /// Puts what one record of a file says into the tree, one record at a time: for a file whose entry is being rebuilt from the table as it is now. Records of deleted files, torn
    /// records and records of other things are skipped. A record that extends another one adds to that file; the file's own record is the one that says what it is.
    /// </summary>
    internal static void Apply(SpaceTreeBuilder builder, in MftRecordFacts facts, long number)
    {
        if (!facts.InUse) return;
        var owner = facts.BaseRecord == 0 ? number : facts.BaseRecord;
        if (owner >= builder.Capacity) return;
        var id = (int)owner;
        builder.Declare(id, facts.BaseRecord == 0 && facts.IsDirectory);
        if (facts.HasName && (facts.BaseRecord == 0 || !builder.HasName(id)) && facts.ParentRecord < builder.Capacity) builder.Name(id, (int)facts.ParentRecord, facts.Name);
        if (facts.HasData) builder.Size(id, facts.Allocated, facts.Logical);
        if (facts.Modified != 0) builder.Modified(id, facts.Modified);
    }

    /// <summary>
    /// $MFT describes itself in its own first record: the clusters it occupies. A table that has grown fragmented keeps the rest in extension records named by an attribute list
    /// (itself kept outside the record once it grows), and those are found through the clusters already known, round after round, until every record named has been read: the
    /// first records are always in the first piece, and one extension record can say where the next lies. On a real volume the driver is asked for each of those records, which
    /// does not depend on where they lie at all; the volume is read directly when it cannot say.
    /// </summary>
    internal static List<MftExtent> FindFileTable(NtfsVolume volume, VolumeRead read, RecordRead? recordRead)
    {
        const string Unreadable = "The drive's file table could not be read";
        const int MaxRecords = 4096;
        var record = volume.BytesPerRecord;
        var buffer = new byte[record];
        NtfsMftParser.ListLoader load = (runs, length) => LoadList(volume, read, runs, length);

        // Where the record is read from: the driver (check values already back in place), or the clusters of the volume, which are only good once their check values have been verified.
        bool Fetch(long number, FileTable? known, out string problem)
        {
            problem = "";
            if (recordRead is not null && recordRead(number, buffer) && NtfsMftParser.IsFileRecord(buffer)) return true;
            var got = known is null ? ReadAligned(read, volume.BytesPerSector, volume.MftStartLcn * volume.BytesPerCluster + number * record, buffer) : known.Read(number * record, buffer);
            if (got < record) { problem = "could not be read"; return false; }
            if (!NtfsMftParser.TryApplyFixup(buffer)) { problem = "is damaged"; return false; }
            return true;
        }

        if (!Fetch(0, null, out var why)) throw new IOException($"{Unreadable}: its first record {why}.");
        var parts = new List<DataRunPart>();
        var pending = new List<long>();
        if (!NtfsMftParser.TryCollectData(buffer, parts, pending, load)) throw new IOException($"{Unreadable}: the list of where its pieces are kept could not be read.");
        var seen = new HashSet<long> { 0 };
        pending = [.. pending.Where(seen.Add)];
        var known = new FileTable(NtfsMftParser.ToExtents(parts, volume.BytesPerCluster), read, volume.BytesPerSector);
        for (var round = 0; round < MaxRecords && pending.Count > 0; round++)
        {
            var progressed = false;
            foreach (var number in pending.ToArray())
            {
                if (!Fetch(number, known, out _)) continue;
                var more = new List<long>();
                if (!NtfsMftParser.TryCollectData(buffer, parts, more, load)) throw new IOException($"{Unreadable}: the list of pieces in record {number:N0} could not be read.");
                pending.Remove(number);
                foreach (var next in more) if (seen.Add(next)) pending.Add(next);
                known = new FileTable(NtfsMftParser.ToExtents(parts, volume.BytesPerCluster), read, volume.BytesPerSector);
                progressed = true;
            }
            // A record that lies in a piece not found yet is tried again once the others have said where it is; a round that finds nothing new will never get further.
            if (!progressed) break;
        }
        if (pending.Count > 0) throw new IOException($"{Unreadable}: one of its pieces (record {pending[0]:N0}) could not be read.");
        var extents = NtfsMftParser.ToExtents(parts, volume.BytesPerCluster);
        if (extents.Count == 0) throw new IOException($"{Unreadable}: no part of it could be found on the drive.");
        return extents;
    }

    /// <summary>The bytes of an attribute list that is stored in clusters of its own, cut to its real length. Null when they cannot all be read.</summary>
    internal static byte[]? LoadList(NtfsVolume volume, VolumeRead read, IReadOnlyList<DataRun> runs, long length)
    {
        var bytes = new byte[length];
        long at = 0;
        foreach (var run in runs)
        {
            if (at >= length) break;
            var take = Math.Min(run.Clusters * volume.BytesPerCluster, length - at);
            if (run.StartCluster >= 0 && ReadAligned(read, volume.BytesPerSector, run.StartCluster * volume.BytesPerCluster, bytes.AsSpan((int)at, (int)take)) < take) return null;
            at += take;
        }
        return at >= length ? bytes : null;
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

    /// <summary>
    /// Reads from any offset to any length by asking the volume for whole sectors (it accepts nothing else) and cutting out what was wanted. The drive's sectors can be bigger than a
    /// record (4096 against 1024), so a record is not always a read of its own.
    /// </summary>
    internal static int ReadAligned(VolumeRead read, int sector, long offset, Span<byte> destination)
    {
        var start = offset - offset % sector;
        var lead = (int)(offset - start);
        var length = (lead + destination.Length + sector - 1) / sector * sector;
        var scratch = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var have = Math.Min(ReadFully(read, start, scratch.AsSpan(0, length)) - lead, destination.Length);
            if (have <= 0) return 0;
            scratch.AsSpan(lead, have).CopyTo(destination);
            return have;
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }

    /// <summary>The file table as one stream of bytes, whatever order and pieces it lies on the drive in.</summary>
    private sealed class FileTable(IReadOnlyList<MftExtent> extents, VolumeRead source, int sector)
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
                var physical = extent.Value.PhysicalOffset + inside;
                var piece = destination.Slice(done, take);
                var got = physical % sector == 0 && take % sector == 0 ? ReadFully(source, physical, piece) : ReadAligned(source, sector, physical, piece);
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
