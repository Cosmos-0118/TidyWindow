using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>The Windows calls the Storage page makes, kept in one place. Folders are listed with the fast <c>FindFirstFileEx</c> path and no per-file handle, which is what makes a walk of a whole drive bearable.</summary>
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
}
