using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// Asks Windows about a running program with the least access there is, so it works for programs that <c>Process.MainModule</c> cannot read: administrator programs, other users'
/// programs, services and packaged apps.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ProcessProbe
{
    private const uint QueryLimited = 0x1000, Terminate = 0x0001;
    private const int InsufficientBuffer = 122, SystemProcessIdInformation = 88;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessIdInformation { public IntPtr ProcessId; public UnicodeString ImageName; }

    /// <summary>The program's file, and the Store package it runs under (null when it is not packaged). Each is null when Windows does not say.</summary>
    public static (string? Path, string? Package) Where(int processId)
    {
        var handle = OpenProcess(QueryLimited, false, processId);
        if (handle == IntPtr.Zero) return (FileOf(processId), null);
        try
        {
            string? path = null, package = null;
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            if (QueryFullProcessImageName(handle, 0, buffer, ref size)) path = buffer.ToString();
            uint length = 0;
            if (GetPackageFullName(handle, ref length, null) == InsufficientBuffer && length is > 0 and < 1024)
            {
                var name = new StringBuilder((int)length);
                if (GetPackageFullName(handle, ref length, name) == 0) package = name.ToString();
            }
            return (path ?? FileOf(processId), package);
        }
        finally { CloseHandle(handle); }
    }

    /// <summary>
    /// A program's file as Windows' own process list knows it. Unlike opening the process it needs no access to the process, so it also works for the programs a standard account cannot
    /// open at all (most of what runs as SYSTEM, such as a service's helper programs). Null when Windows does not say.
    /// </summary>
    public static string? FileOf(int processId)
    {
        var capacity = 1024;
        var size = Marshal.SizeOf<ProcessIdInformation>();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var block = Marshal.AllocHGlobal(size + capacity);
            try
            {
                var request = new ProcessIdInformation { ProcessId = (IntPtr)processId, ImageName = new() { Length = 0, MaximumLength = (ushort)capacity, Buffer = block + size } };
                Marshal.StructureToPtr(request, block, false);
                var status = NtQuerySystemInformation(SystemProcessIdInformation, block, size, out _);
                var reply = Marshal.PtrToStructure<ProcessIdInformation>(block);
                if (status == 0) return reply.ImageName.Length == 0 ? null : ToDosPath(Marshal.PtrToStringUni(reply.ImageName.Buffer, reply.ImageName.Length / 2));
                // The name did not fit: Windows says how much room it needs.
                if (status != unchecked((int)0xC0000004) || reply.ImageName.MaximumLength <= capacity) return null;
                capacity = reply.ImageName.MaximumLength;
            }
            finally { Marshal.FreeHGlobal(block); }
        }
        return null;
    }

    private static readonly Lazy<Dictionary<string, string>> Devices = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new StringBuilder(1024);
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            var drive = letter + ":";
            if (QueryDosDevice(drive, buffer, buffer.Capacity) > 0) map[buffer.ToString().Split('\0')[0]] = drive;
        }
        return map;
    });

    /// <summary>Turns <c>\Device\HarddiskVolume3\Folder\App.exe</c> into <c>C:\Folder\App.exe</c>.</summary>
    internal static string? ToDosPath(string? ntPath)
    {
        if (ntPath is null || !ntPath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return ntPath;
        var split = ntPath.IndexOf('\\', 8);
        if (split < 0) return null;
        return Devices.Value.TryGetValue(ntPath[..split], out var drive) ? drive + ntPath[split..] : null;
    }

    /// <summary>
    /// Whether this process may end the program: Windows allows it only for programs of the same user and rights. A program in session 0 (a service) is never counted, even when
    /// TidyWindow itself runs as administrator, because a service is stopped, not ended.
    /// </summary>
    public static bool CanEnd(int processId)
    {
        if (!ProcessIdToSessionId((uint)processId, out var session) || session == 0) return false;
        var handle = OpenProcess(QueryLimited | Terminate, false, processId);
        if (handle == IntPtr.Zero) return false;
        CloseHandle(handle);
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFullName(IntPtr process, ref uint length, StringBuilder? name);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, IntPtr information, int length, out int returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int QueryDosDevice(string deviceName, StringBuilder target, int max);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
