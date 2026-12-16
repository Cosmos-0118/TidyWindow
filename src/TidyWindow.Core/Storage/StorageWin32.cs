using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>
/// The Windows calls the Storage page makes, kept in one place. Folders are listed with no per-file handle, which is what makes a walk of a whole drive bearable: by asking the file system
/// for whole pages of entries at once (<c>NtQueryDirectoryFile</c>, which also says how much room each file takes), or with the older <c>FindFirstFileEx</c> where that is not possible.
/// </summary>
internal static class StorageWin32
{
    public const uint ReadOnlyAttribute = 0x1, HiddenAttribute = 0x2, SystemAttribute = 0x4, DirectoryAttribute = 0x10, SparseAttribute = 0x200, ReparseAttribute = 0x400,
        CompressedAttribute = 0x800, OfflineAttribute = 0x1000, RecallOnOpenAttribute = 0x40000, RecallOnDataAccessAttribute = 0x400000;
    private const int FindExInfoBasic = 1, FindExSearchNameMatch = 0, FindFirstExLargeFetch = 2;
    private const uint InvalidSize = 0xFFFFFFFF;
    public const int ErrorAccessDenied = 5;

    // UTF-16 code units, not char: a char inside a structure is marshalled as one ANSI byte unless the structure says otherwise, which would cut every name to its first letter.
    [InlineArray(260)] private struct LongName { private ushort first; }
    [InlineArray(14)] private struct ShortName { private ushort first; }

    /// <summary>WIN32_FIND_DATAW. Its times are two 32-bit halves each, as Windows lays them out; a 64-bit field would be padded and push everything after it out of place.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FindData
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, SizeHigh, SizeLow, Reserved0, Reserved1;
        public LongName Name;
        public ShortName Short;
    }

    /// <summary>BY_HANDLE_FILE_INFORMATION: what identifies a file on its volume, whatever its names.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    /// <summary>IO_STATUS_BLOCK: how an NT call ended.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status; public nint Information; }

    private sealed class FindHandle : SafeHandleMinusOneIsInvalid
    {
        public FindHandle() : base(true) { }
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern FindHandle FindFirstFileExW(string name, int level, out FindData data, int search, IntPtr filter, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextFileW(FindHandle find, out FindData data);
    [DllImport("kernel32.dll")]
    private static extern bool FindClose(IntPtr find);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryDirectoryFile(SafeFileHandle directory, IntPtr signal, IntPtr routine, IntPtr context, out IoStatus status, ref byte information, uint length, int informationClass, byte single, IntPtr pattern, byte restart);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInformation information);

    /// <summary>One entry of a folder, as <see cref="List"/> hands it over. The name is only good during the call.</summary>
    public delegate void EntryHandler(ReadOnlySpan<char> name, uint attributes, long size, long written);

    /// <summary>
    /// Lists a folder without opening its files. Returns 0 when it was listed, or the Windows error number (5 is access denied, 2 and 3 mean it is gone).
    /// A path near the old length limit is given the extended prefix.
    /// </summary>
    public static int List(string directory, EntryHandler handler)
    {
        var pattern = CleanupIo.Extended(SpaceTreeBuilder.Join(directory, "*"));
        using var find = FindFirstFileExW(pattern, FindExInfoBasic, out var data, FindExSearchNameMatch, IntPtr.Zero, FindFirstExLargeFetch);
        if (find.IsInvalid) return Marshal.GetLastWin32Error();
        do
        {
            ReadOnlySpan<char> name = MemoryMarshal.Cast<ushort, char>((ReadOnlySpan<ushort>)data.Name);
            name = name[..Math.Max(name.IndexOf('\0'), 0)];
            if (name is "." or ".." or "") continue;
            handler(name, data.Attributes, ((long)data.SizeHigh << 32) | data.SizeLow, ((long)data.WrittenHigh << 32) | data.WrittenLow);
        }
        while (FindNextFileW(find, out data));
        return 0;
    }

    /// <summary>One entry of a folder with the room it takes on the drive. The name is only good during the call.</summary>
    public delegate void SizedEntryHandler(ReadOnlySpan<char> name, uint attributes, long allocated, long logical, long written);

    private const uint ListDirectory = 0x1, BackupSemantics = 0x02000000;
    private const int DirectoryInformation = 1, ListBuffer = 128 * 1024;
    private const int StatusNoSuchFile = unchecked((int)0xC000000F), StatusNoMoreFiles = unchecked((int)0x80000006);

    /// <summary>
    /// Lists a folder the way it is read fastest: a few pages of entries (128 KB each) instead of one call per entry, and the room each file takes straight from the folder's own index, so
    /// no file is asked about one by one. A file smaller than about 700 bytes lives inside its record on an NTFS drive and takes no clusters at all, which this reports as the 0 it is.
    /// Only a compressed or sparse file is asked about separately, because the index does not know what it shrank to. A file only held in the cloud takes nothing. On a file system that
    /// cannot be listed this way, the folder is listed the older way and the room worked out in whole clusters of <paramref name="cluster"/> bytes.
    /// Returns 0 when it was listed, or the Windows error number (5 is access denied, 2 and 3 mean it is gone).
    /// </summary>
    public static int ListSized(string directory, int cluster, SizedEntryHandler handler)
    {
        var path = directory.StartsWith(@"\\", StringComparison.Ordinal) ? directory : @"\\?\" + directory;
        using var folder = CreateFileW(path, ListDirectory, 7, IntPtr.Zero, 3, BackupSemantics, IntPtr.Zero);
        if (!folder.IsInvalid)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(ListBuffer);
            try
            {
                for (var restart = (byte)1; ; restart = 0)
                {
                    var status = NtQueryDirectoryFile(folder, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out _, ref buffer[0], ListBuffer, DirectoryInformation, 0, IntPtr.Zero, restart);
                    if (status is StatusNoMoreFiles or StatusNoSuchFile) return 0;
                    if (status < 0)
                    {
                        // Nothing was listed yet and this file system does not do it: the older way does.
                        if (restart == 1 && Unsupported(status)) break;
                        return (int)RtlNtStatusToDosError(status);
                    }
                    for (var at = 0; ;)
                    {
                        var entry = buffer.AsSpan(at);
                        var next = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry);
                        var attributes = BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]);
                        var name = MemoryMarshal.Cast<byte, char>(entry.Slice(64, (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[60..])));
                        if (name is not ("." or ".." or ""))
                        {
                            var logical = BinaryPrimitives.ReadInt64LittleEndian(entry[40..]);
                            var allocated = BinaryPrimitives.ReadInt64LittleEndian(entry[48..]);
                            if ((attributes & DirectoryAttribute) == 0)
                            {
                                if ((attributes & (OfflineAttribute | RecallOnOpenAttribute | RecallOnDataAccessAttribute)) != 0) allocated = 0;
                                else if ((attributes & (SparseAttribute | CompressedAttribute)) != 0) allocated = SizeOnDisk(SpaceTreeBuilder.Join(directory, name.ToString())) ?? allocated;
                                // The index rounds a file that lives inside its own record up to 8 bytes; it takes no cluster, which is what the file table says too.
                                else if (allocated < cluster) allocated = 0;
                            }
                            handler(name, attributes, Math.Max(allocated, 0), logical, BinaryPrimitives.ReadInt64LittleEndian(entry[24..]));
                        }
                        if (next == 0) break;
                        at += next;
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        return List(directory, (name, attributes, size, written) =>
        {
            var allocated = 0L;
            if ((attributes & DirectoryAttribute) == 0 && (attributes & (OfflineAttribute | RecallOnOpenAttribute | RecallOnDataAccessAttribute)) == 0)
            {
                var physical = (attributes & (SparseAttribute | CompressedAttribute)) != 0 ? SizeOnDisk(SpaceTreeBuilder.Join(directory, name.ToString())) ?? size : size;
                allocated = physical <= 0 ? 0 : (physical + cluster - 1) / cluster * cluster;
            }
            handler(name, attributes, allocated, size, written);
        });
    }

    private static bool Unsupported(int status) => status is unchecked((int)0xC0000002) or unchecked((int)0xC0000003) or unchecked((int)0xC000000D) or unchecked((int)0xC0000010) or unchecked((int)0xC00000BB);

    /// <summary>What a compressed or sparse file really takes on the drive. Null when Windows will not say (the file is in use or gone).</summary>
    public static long? SizeOnDisk(string path)
    {
        var low = GetCompressedFileSizeW(CleanupIo.Extended(path), out var high);
        if (low == InvalidSize && Marshal.GetLastWin32Error() != 0) return null;
        return ((long)high << 32) | low;
    }

    /// <summary>The bytes in a cluster of the drive a path is on; 4 KB when it cannot be asked.</summary>
    public static int ClusterBytes(string path)
    {
        var root = Path.GetPathRoot(path);
        return root is { Length: > 0 } && GetDiskFreeSpaceW(root, out var sectors, out var bytes, out _, out _) && sectors * (long)bytes is > 0 and <= 1 << 26 ? (int)(sectors * bytes) : 4096;
    }

    /// <summary>The identity of an open file: the drive's serial number and the file's index on it. Two names of one file (hard links) share it, and no two files do.</summary>
    public static (uint Volume, ulong Index, uint Links)? Identity(SafeFileHandle file) =>
        GetFileInformationByHandle(file, out var information) ? (information.VolumeSerial, ((ulong)information.IndexHigh << 32) | information.IndexLow, information.Links) : null;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string root, IntPtr volumeName, uint volumeNameSize, out uint serial, out uint maxComponent, out uint flags, IntPtr fileSystemName, uint fileSystemNameSize);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref byte input, uint inputSize, ref byte output, uint outputSize, out uint returned, IntPtr overlapped);

    /// <summary>One entry of a folder with what a duplicate search needs: size, both times, and the file's index on its volume (0 when the listing cannot say).</summary>
    public delegate void IdEntryHandler(ReadOnlySpan<char> name, uint attributes, long size, long written, long changed, long fileId);

    private const int FileDirectoryInformationClass = 1, FileIdFullDirectoryInformationClass = 38;

    /// <summary>
    /// Lists a folder the way <see cref="ListSized"/> does (whole pages of entries, no handle per file) and hands over each file's size, last-write and change time, and its index on the
    /// volume, so that two names of one file can be told apart from two copies without opening anything. A file system that cannot give the index is listed without it (0), and one that
    /// cannot be listed this way at all is listed with <c>FindFirstFileEx</c> (the change time is then the write time). Returns 0 when it was listed, or the Windows error number.
    /// </summary>
    public static int ListWithIds(string directory, IdEntryHandler handler)
    {
        var path = directory.StartsWith(@"\\", StringComparison.Ordinal) ? directory : @"\\?\" + directory;
        using var folder = CreateFileW(path, ListDirectory, 7, IntPtr.Zero, 3, BackupSemantics, IntPtr.Zero);
        if (!folder.IsInvalid)
        {
            var error = ListNt(folder, withIds: true, handler, out var unsupported);
            if (!unsupported) return error;
            error = ListNt(folder, withIds: false, handler, out unsupported);
            if (!unsupported) return error;
        }
        return List(directory, (name, attributes, size, written) => handler(name, attributes, size, written, written, 0));
    }

    /// <summary>
    /// Reads a folder's pages with one information class: 38 (name, sizes, times and file index) or 1 (the same without the index). <paramref name="unsupported"/> is set when the
    /// file system refused the class before anything was listed, so that the caller can try the next way.
    /// </summary>
    private static int ListNt(SafeFileHandle folder, bool withIds, IdEntryHandler handler, out bool unsupported)
    {
        unsupported = false;
        var informationClass = withIds ? FileIdFullDirectoryInformationClass : FileDirectoryInformationClass;
        var nameAt = withIds ? 80 : 64;
        var buffer = ArrayPool<byte>.Shared.Rent(ListBuffer);
        try
        {
            for (var restart = (byte)1; ; restart = 0)
            {
                var status = NtQueryDirectoryFile(folder, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out _, ref buffer[0], ListBuffer, informationClass, 0, IntPtr.Zero, restart);
                if (status is StatusNoMoreFiles or StatusNoSuchFile) return 0;
                if (status < 0)
                {
                    if (restart == 1 && Unsupported(status)) { unsupported = true; return 0; }
                    return (int)RtlNtStatusToDosError(status);
                }
                for (var at = 0; ;)
                {
                    var entry = buffer.AsSpan(at);
                    var next = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry);
                    var nameLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[60..]);
                    var name = MemoryMarshal.Cast<byte, char>(entry.Slice(nameAt, nameLength));
                    if (name is not ("." or ".." or ""))
                    {
                        var written = BinaryPrimitives.ReadInt64LittleEndian(entry[24..]);
                        handler(name, BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]), BinaryPrimitives.ReadInt64LittleEndian(entry[40..]), written,
                            BinaryPrimitives.ReadInt64LittleEndian(entry[32..]), withIds ? BinaryPrimitives.ReadInt64LittleEndian(entry[72..]) : 0);
                    }
                    if (next == 0) break;
                    at += next;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static readonly ConcurrentDictionary<string, uint> VolumeSerials = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool?> SolidState = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The serial number of the volume a path is on (the same number <see cref="Identity"/> reports for its files), 0 when Windows will not say. Asked once per drive.</summary>
    public static uint VolumeSerial(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return 0;
        return VolumeSerials.GetOrAdd(root, static drive =>
        {
            var asked = drive.EndsWith('\\') ? drive : drive + '\\';
            return GetVolumeInformationW(asked, IntPtr.Zero, 0, out var serial, out _, out _, IntPtr.Zero, 0) ? serial : 0;
        });
    }

    /// <summary>
    /// Whether the drive a path is on has no seek penalty (a flash drive: true) or does (a spinning disk: false). Null when it cannot be told, such as on a network share, which callers should
    /// treat as fast. Needs no elevation. Asked once per drive.
    /// </summary>
    public static bool? IsSsd(string path)
    {
        var root = Path.GetPathRoot(path);
        if (root is not { Length: >= 2 } || root[1] != ':' || !char.IsAsciiLetter(root[0])) return null;
        return SolidState.GetOrAdd(root, static drive => QuerySeekPenalty(drive[0]));
    }

    private static bool? QuerySeekPenalty(char letter)
    {
        const uint QueryProperty = 0x002d1400, SeekPenaltyProperty = 7, StandardQuery = 0;
        using var device = CreateFileW(@"\\.\" + letter + ":", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (device.IsInvalid) return null;
        // STORAGE_PROPERTY_QUERY (property id, query type, one spare byte, padded to 12) in; DEVICE_SEEK_PENALTY_DESCRIPTOR (version, size, a BOOLEAN, padded to 12) out.
        Span<byte> query = stackalloc byte[12];
        Span<byte> answer = stackalloc byte[12];
        query.Clear();
        answer.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(query, SeekPenaltyProperty);
        BinaryPrimitives.WriteUInt32LittleEndian(query[4..], StandardQuery);
        if (!DeviceIoControl(device, QueryProperty, ref MemoryMarshal.GetReference(query), 12, ref MemoryMarshal.GetReference(answer), 12, out var returned, IntPtr.Zero) || returned < 9) return null;
        return answer[8] == 0;
    }
}
