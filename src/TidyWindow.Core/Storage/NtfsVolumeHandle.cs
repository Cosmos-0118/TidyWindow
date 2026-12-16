using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>Where a volume's change journal stands: which journal it is (a new one starts when it is deleted and made again), the oldest change it still holds, and where the next will go.</summary>
internal readonly record struct UsnJournal(long Id, long FirstUsn, long NextUsn);

/// <summary>An NTFS volume as the scan and the refresh see it, so both can be tried on one made by hand.</summary>
internal interface INtfsVolume : IDisposable
{
    NtfsVolume Volume { get; }
    /// <summary>Reads the volume at a sector-aligned offset and length.</summary>
    VolumeRead Read { get; }
    /// <summary>Reads big stretches without going through the system cache, or null when the volume cannot be read that way.</summary>
    VolumeRead? Bulk { get; }
    /// <summary>Asks for one file record by number, with its check values already back in place; null when the volume cannot be asked.</summary>
    RecordRead? Records { get; }
    /// <summary>The volume's change journal, or null when it has none (it was never turned on, or is being deleted).</summary>
    UsnJournal? QueryJournal();
    /// <summary>
    /// Collects the record numbers of every file the journal says changed from <paramref name="startUsn"/> on, until it is read to its end or more than <paramref name="limit"/> files
    /// are named. False when the journal no longer holds <paramref name="startUsn"/> (it wrapped round, or was deleted), so the changes are not known.
    /// </summary>
    bool ReadChanges(UsnJournal journal, long startUsn, int limit, HashSet<long> changed, out long nextUsn);
    /// <summary>The free space of the volume now, in clusters.</summary>
    long FreeClusters();
}

/// <summary>
/// A real NTFS volume opened for reading. One handle serves the control requests (the volume's facts, single records, the change journal) and ordinary reads; a second skips the
/// system cache for the file table's big sequential reads, which are never read twice and would only push everything else out of memory. Needs administrator rights.
/// </summary>
internal sealed class NtfsVolumeHandle : INtfsVolume
{
    private const uint GenericRead = 0x80000000, ShareAll = 7, OpenExisting = 3, SequentialScan = 0x08000000, NoBuffering = 0x20000000;
    private const uint GetNtfsVolumeData = 0x00090064, GetNtfsFileRecord = 0x00090068, QueryUsnJournal = 0x000900F4, ReadUsnJournal = 0x000900BB;
    private const int JournalBuffer = 64 * 1024;

    private readonly SafeFileHandle handle;
    private readonly SafeFileHandle? bulkHandle;
    private readonly byte[] recordBuffer;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref byte input, uint inputSize, ref byte output, uint outputSize, out uint returned, IntPtr overlapped);

    private NtfsVolumeHandle(SafeFileHandle handle, SafeFileHandle? bulkHandle, NtfsVolume volume)
    {
        this.handle = handle; this.bulkHandle = bulkHandle; Volume = volume;
        recordBuffer = new byte[volume.BytesPerRecord + 16];
        Read = (offset, destination) => RandomAccess.Read(handle, destination, offset);
        if (bulkHandle is not null)
            Bulk = (offset, destination) =>
            {
                // A read that skips the cache is picky about its alignment; whatever it refuses is read the ordinary way.
                try { return RandomAccess.Read(bulkHandle, destination, offset); }
                catch (IOException) { return Read(offset, destination); }
            };
        Records = TryGetRecord;
    }

    /// <summary>Opens drive <paramref name="letter"/>.</summary>
    /// <exception cref="UnauthorizedAccessException">The program is not running as administrator.</exception>
    /// <exception cref="IOException">The drive could not be opened, or is not NTFS.</exception>
    public static NtfsVolumeHandle Open(char letter)
    {
        var path = $@"\\.\{letter}:";
        var handle = CreateFileW(path, GenericRead, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw error == 5 ? new UnauthorizedAccessException("Reading a drive's file table needs administrator permission.") : new IOException($"Drive {letter}: could not be opened (error {error}).");
        }
        SafeFileHandle? bulk = null;
        try
        {
            Span<byte> data = stackalloc byte[96];
            if (!DeviceIoControl(handle, GetNtfsVolumeData, ref data[0], 0, ref data[0], (uint)data.Length, out _, IntPtr.Zero)) throw new IOException($"Drive {letter}: is not an NTFS drive.");
            var volume = new NtfsVolume(BinaryPrimitives.ReadInt32LittleEndian(data[40..]), BinaryPrimitives.ReadInt32LittleEndian(data[44..]), BinaryPrimitives.ReadInt32LittleEndian(data[48..]),
                BinaryPrimitives.ReadInt64LittleEndian(data[64..]), BinaryPrimitives.ReadInt64LittleEndian(data[56..]), BinaryPrimitives.ReadInt64LittleEndian(data[16..]),
                BinaryPrimitives.ReadInt64LittleEndian(data[24..]), BinaryPrimitives.ReadInt64LittleEndian(data));
            bulk = CreateFileW(path, GenericRead, ShareAll, IntPtr.Zero, OpenExisting, NoBuffering | SequentialScan, IntPtr.Zero);
            if (bulk.IsInvalid) { bulk.Dispose(); bulk = CreateFileW(path, GenericRead, ShareAll, IntPtr.Zero, OpenExisting, SequentialScan, IntPtr.Zero); }
            if (bulk.IsInvalid) { bulk.Dispose(); bulk = null; }
            return new NtfsVolumeHandle(handle, bulk, volume);
        }
        catch
        {
            bulk?.Dispose();
            handle.Dispose();
            throw;
        }
    }

    public NtfsVolume Volume { get; }
    public VolumeRead Read { get; }
    public VolumeRead? Bulk { get; }
    public RecordRead? Records { get; }

    private bool Control(uint code, Span<byte> input, Span<byte> output, out int returned)
    {
        // A request with nothing to send still needs an address to send from.
        byte none = 0;
        var ok = DeviceIoControl(handle, code, ref (input.IsEmpty ? ref none : ref input[0]), (uint)input.Length, ref output[0], (uint)output.Length, out var count, IntPtr.Zero);
        returned = (int)count;
        return ok;
    }

    public UsnJournal? QueryJournal()
    {
        Span<byte> data = stackalloc byte[80];
        return Control(QueryUsnJournal, [], data, out var returned) && returned >= 32
            ? new UsnJournal(BinaryPrimitives.ReadInt64LittleEndian(data), BinaryPrimitives.ReadInt64LittleEndian(data[8..]), BinaryPrimitives.ReadInt64LittleEndian(data[16..])) : null;
    }

    public bool ReadChanges(UsnJournal journal, long startUsn, int limit, HashSet<long> changed, out long nextUsn)
    {
        var output = new byte[JournalBuffer];
        Span<byte> input = stackalloc byte[40];
        var from = startUsn;
        while (true)
        {
            // READ_USN_JOURNAL_DATA_V0: where to start, every reason, not only closes, no waiting, and the journal the caller believes it is reading.
            input.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(input, from);
            BinaryPrimitives.WriteUInt32LittleEndian(input[8..], 0xFFFFFFFF);
            BinaryPrimitives.WriteInt64LittleEndian(input[32..], journal.Id);
            if (!Control(ReadUsnJournal, input, output, out var returned)) { nextUsn = from; return false; }
            if (returned < 8) break;
            var next = BinaryPrimitives.ReadInt64LittleEndian(output);
            for (var at = 8; at + 60 <= returned;)
            {
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(at));
                if (length < 60 || at + length > returned) break;
                if (BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(at + 4)) == 2) changed.Add((long)(BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(at + 8)) & (ulong)NtfsMftParser.RecordNumberMask));
                at += length;
            }
            if (next == from) break;
            from = next;
            if (changed.Count > limit) break;
        }
        nextUsn = from;
        return true;
    }

    public long FreeClusters()
    {
        Span<byte> data = stackalloc byte[96];
        return Control(GetNtfsVolumeData, [], data, out _) ? BinaryPrimitives.ReadInt64LittleEndian(data[24..]) : -1;
    }

    /// <summary>FSCTL_GET_NTFS_FILE_RECORD: the driver gives the record asked for, or the nearest one below it that is in use, so only an answer for the same number counts.</summary>
    private bool TryGetRecord(long number, Span<byte> destination)
    {
        Span<byte> input = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(input, number);
        if (!Control(GetNtfsFileRecord, input, recordBuffer, out var returned) || returned < 12) return false;
        var answered = BinaryPrimitives.ReadInt64LittleEndian(recordBuffer) & NtfsMftParser.RecordNumberMask;
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(recordBuffer.AsSpan(8));
        if (answered != number || length < 0x30 || length > returned - 12 || length > destination.Length) return false;
        recordBuffer.AsSpan(12, length).CopyTo(destination);
        // FSCTL_GET_NTFS_FILE_RECORD reads through the NTFS driver cache, which has already reverted the USA fixup; applying fixup again could corrupt bytes that happen to equal the USN.
        return true;
    }

    public void Dispose()
    {
        bulkHandle?.Dispose();
        handle.Dispose();
    }
}
