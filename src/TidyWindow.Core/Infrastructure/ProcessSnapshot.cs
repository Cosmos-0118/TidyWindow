using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>One running process as Windows' own process list reports it, with nothing looked up about it.</summary>
/// <param name="CreateTime">When it started, as a Windows file time. Together with the id it names one process for good: an id alone is reused once a process ends.</param>
/// <param name="Name">The program's file name without <c>.exe</c> (the name <see cref="Process.ProcessName"/> gives).</param>
public sealed record ProcessEntry(int Pid, int ParentPid, int SessionId, long CreateTime, long WorkingSetBytes, string Name);

/// <summary>A process plus what it took a look at the process to learn: its file in canonical spelling and the Store package it runs for. Each is null when Windows does not say.</summary>
public sealed record ProcessRecord(int Pid, int ParentPid, int SessionId, long CreateTime, long WorkingSetBytes, string Name, string? Path, string? PackageFamily, string? PackageFullName);

/// <summary>
/// The whole process list in one system call (<c>NtQuerySystemInformation(SystemProcessInformation)</c>, about half a millisecond for hundreds of processes), read
/// through a reusable buffer and a struct layout whose field offsets Windows' own header decides, so it holds on x64, x86 and ARM64 without unsafe code.
/// </summary>
internal static class NtProcessSnapshotter
{
    private const int SystemProcessInformation = 5;
    private const uint InfoLengthMismatch = 0xC0000004, BufferTooSmall = 0xC0000023;

#pragma warning disable CS0649 // The fields are only read through their offsets.
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemProcessInfo
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;
        public long KernelTime;
        public ushort ImageNameLength;
        public ushort ImageNameMaxLength;
        public IntPtr ImageNameBuffer;
        public int BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
        public uint HandleCount;
        public uint SessionId;
        public UIntPtr UniqueProcessKey;
        public UIntPtr PeakVirtualSize;
        public UIntPtr VirtualSize;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
    }
#pragma warning restore CS0649

    private static readonly int NextOffset = Offset(nameof(SystemProcessInfo.NextEntryOffset)), CreateOffset = Offset(nameof(SystemProcessInfo.CreateTime)),
        NameLengthOffset = Offset(nameof(SystemProcessInfo.ImageNameLength)), NameBufferOffset = Offset(nameof(SystemProcessInfo.ImageNameBuffer)),
        PidOffset = Offset(nameof(SystemProcessInfo.UniqueProcessId)), ParentOffset = Offset(nameof(SystemProcessInfo.InheritedFromUniqueProcessId)),
        SessionOffset = Offset(nameof(SystemProcessInfo.SessionId)), WorkingSetOffset = Offset(nameof(SystemProcessInfo.WorkingSetSize));

    private static int Offset(string field) => (int)Marshal.OffsetOf<SystemProcessInfo>(field);

    private static readonly object Gate = new();
    private static IntPtr buffer;
    private static int capacity;

    /// <summary>Every process, or whatever <see cref="Process.GetProcesses()"/> can say where the system call is not available.</summary>
    public static List<ProcessEntry> Capture() => OperatingSystem.IsWindows() && TryCapture() is { } entries ? entries : Fallback();

    private static List<ProcessEntry>? TryCapture()
    {
        try
        {
            lock (Gate)
            {
                if (buffer == IntPtr.Zero) Grow(1 << 20);
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    var status = NtQuerySystemInformation(SystemProcessInformation, buffer, capacity, out var needed);
                    if (status == 0) return Parse();
                    if ((uint)status is not (InfoLengthMismatch or BufferTooSmall)) return null;
                    // The list grew between asking and reading, so leave room for a few more.
                    Grow(Math.Max(needed + (64 << 10), capacity * 2));
                }
                return null;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or OutOfMemoryException) { return null; }
    }

    private static void Grow(int size)
    {
        if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        buffer = IntPtr.Zero;
        buffer = Marshal.AllocHGlobal(size);
        capacity = size;
    }

    private static List<ProcessEntry> Parse()
    {
        var list = new List<ProcessEntry>(320);
        long at = 0;
        while (true)
        {
            var item = buffer + (nint)at;
            var next = (uint)Marshal.ReadInt32(item, NextOffset);
            var length = (ushort)Marshal.ReadInt16(item, NameLengthOffset);
            var nameBuffer = Marshal.ReadIntPtr(item, NameBufferOffset);
            var pid = (int)Marshal.ReadIntPtr(item, PidOffset).ToInt64();
            var name = length > 0 && nameBuffer != IntPtr.Zero ? Marshal.PtrToStringUni(nameBuffer, length / 2) ?? "" : pid == 0 ? "Idle" : "";
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            list.Add(new(pid, (int)Marshal.ReadIntPtr(item, ParentOffset).ToInt64(), Marshal.ReadInt32(item, SessionOffset), Marshal.ReadInt64(item, CreateOffset),
                Marshal.ReadIntPtr(item, WorkingSetOffset).ToInt64(), name));
            if (next == 0) break;
            at += next;
        }
        return list;
    }

    private static List<ProcessEntry> Fallback()
    {
        var list = new List<ProcessEntry>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    long created = 0;
                    try { created = process.StartTime.ToFileTime(); } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
                    list.Add(new(process.Id, 0, process.SessionId, created, process.WorkingSet64, process.ProcessName));
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { /* It ended while being read. */ }
            }
        }
        return list;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, IntPtr information, int length, out int returnLength);
}

/// <summary>Windows' answer to "which file is this process", needing no access to the process at all, and the device-name table that turns its answer into a drive letter.</summary>
internal static class NtProcessInfo
{
    private const int SystemProcessIdInformation = 88;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessIdInformation { public IntPtr ProcessId; public UnicodeString ImageName; }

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

    private static readonly object DeviceGate = new();
    private static Dictionary<string, string>? devices;
    private static long devicesRead;

    private static Dictionary<string, string> ReadDevices()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new StringBuilder(1024);
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            var drive = letter + ":";
            if (QueryDosDevice(drive, buffer, buffer.Capacity) > 0) map[buffer.ToString().Split('\0')[0]] = drive;
        }
        return map;
    }

    /// <summary>
    /// Turns <c>\Device\HarddiskVolume3\Folder\App.exe</c> into <c>C:\Folder\App.exe</c>. A drive that was mounted after the table was read (a USB stick, a virtual disk) is not in
    /// it, so an unknown device name reads the table again, at most every few seconds.
    /// </summary>
    internal static string? ToDosPath(string? ntPath)
    {
        if (ntPath is null || !ntPath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return ntPath;
        var split = ntPath.IndexOf('\\', 8);
        if (split < 0) return null;
        var device = ntPath[..split];
        lock (DeviceGate)
        {
            if (devices is null) { devices = ReadDevices(); devicesRead = Environment.TickCount64; }
            if (!devices.ContainsKey(device) && Environment.TickCount64 - devicesRead > 2000) { devices = ReadDevices(); devicesRead = Environment.TickCount64; }
            return devices.TryGetValue(device, out var drive) ? drive + ntPath[split..] : null;
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, IntPtr information, int length, out int returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int QueryDosDevice(string deviceName, StringBuilder target, int max);
}

/// <summary>
/// What it takes opening a process to learn (its file and its Store package), remembered per process: <c>(id, start time)</c> names one process for good, so a
/// process that is still running is never opened a second time, and an entry goes when its process does.
/// </summary>
internal sealed class ProcessImageCache
{
    private const uint QueryLimited = 0x1000;
    private const int PackageNameLength = 256;

    internal readonly record struct Image(string? Path, string? Family, string? FullName);

    private readonly object gate = new();
    private readonly Dictionary<(int, long), Image> cache = [];

    public static ProcessImageCache Shared { get; } = new();

    /// <summary>How many processes were opened, and how many fell back to the system's own process list, since this cache was made. Tests read these to prove a warm refresh opens nothing.</summary>
    public int Opens { get; private set; }
    public int Fallbacks { get; private set; }

    public Image Get(ProcessEntry entry)
    {
        var key = (entry.Pid, entry.CreateTime);
        lock (gate) if (cache.TryGetValue(key, out var known)) return known;
        var found = Resolve(entry);
        lock (gate) cache[key] = found;
        return found;
    }

    /// <summary>Forgets the processes that are not in the list any more.</summary>
    public void Prune(IReadOnlyList<ProcessEntry> alive)
    {
        lock (gate)
        {
            if (cache.Count <= alive.Count) return;
            var keep = new HashSet<(int, long)>(alive.Count);
            foreach (var entry in alive) keep.Add((entry.Pid, entry.CreateTime));
            foreach (var key in cache.Keys.Where(x => !keep.Contains(x)).ToList()) cache.Remove(key);
        }
    }

    private Image Resolve(ProcessEntry entry)
    {
        // The idle process and the system process are not programs and have no file.
        if (entry.Pid <= 4 || !OperatingSystem.IsWindows()) return default;
        string? path = null, family = null, fullName = null;
        try
        {
            var handle = OpenProcess(QueryLimited, false, entry.Pid);
            lock (gate) Opens++;
            if (handle != IntPtr.Zero)
            {
                try
                {
                    var name = new StringBuilder(1024);
                    var size = name.Capacity;
                    if (QueryFullProcessImageNameW(handle, 0, name, ref size)) path = name.ToString();
                    family = PackageText(handle, true);
                    fullName = PackageText(handle, false);
                }
                finally { CloseHandle(handle); }
            }
            // Most services and protected programs cannot be opened by this user, but Windows still says which file they are.
            if (path is null)
            {
                path = NtProcessInfo.FileOf(entry.Pid);
                lock (gate) Fallbacks++;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return new(path is null ? null : CanonicalPath.Normalize(path) is { Length: > 0 } canonical ? canonical : null, family, fullName);
    }

    private static string? PackageText(IntPtr handle, bool family)
    {
        var length = (uint)PackageNameLength;
        var text = new StringBuilder(PackageNameLength);
        var result = family ? GetPackageFamilyName(handle, ref length, text) : GetPackageFullName(handle, ref length, text);
        return result == 0 && text.Length > 0 ? text.ToString() : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(IntPtr process, ref uint length, StringBuilder? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFullName(IntPtr process, ref uint length, StringBuilder? name);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>
/// Every running process at one moment, indexed for the questions the app asks: is a program of this name running, is this exact file running, is this Store app running.
/// Read it with <see cref="Capture"/>; a refresh costs about a millisecond because only processes that are new since the last read are ever opened.
/// </summary>
public sealed class ProcessSnapshot
{
    // Windows' own hosts carry the package of the app they serve even while that app is closed or suspended, so they are not evidence that the app runs.
    private static readonly HashSet<string> BrokerNames = new(StringComparer.OrdinalIgnoreCase) { "RuntimeBroker", "backgroundTaskHost", "ApplicationFrameHost", "svchost", "dllhost" };

    private readonly Lazy<HashSet<string>> names, paths, families;
    private readonly Dictionary<int, HashSet<string>> sessionNames = [];
    private readonly Lock sessionGate = new();

    private ProcessSnapshot(IReadOnlyList<ProcessRecord> processes, ulong fingerprint, string windows)
    {
        Processes = processes;
        Fingerprint = fingerprint;
        names = new(() => new(processes.Select(x => x.Name), StringComparer.OrdinalIgnoreCase));
        paths = new(() => new(processes.Where(x => x.Path is not null).Select(x => x.Path!), StringComparer.OrdinalIgnoreCase));
        families = new(() => new(processes.Where(x => x.PackageFamily is not null && !BrokerNames.Contains(x.Name) && !InWindows(x.Path, windows)).Select(x => x.PackageFamily!), StringComparer.OrdinalIgnoreCase));
    }

    public IReadOnlyList<ProcessRecord> Processes { get; }

    /// <summary>A fingerprint of which processes exist (their ids and start times, in any order). Two snapshots with the same one hold the same processes.</summary>
    public ulong Fingerprint { get; }

    /// <summary>Program names without <c>.exe</c>, ignoring case.</summary>
    public IReadOnlySet<string> Names => names.Value;

    /// <summary>The files that are running, in <see cref="CanonicalPath"/> spelling.</summary>
    public IReadOnlySet<string> CanonicalPaths => paths.Value;

    /// <summary>The Store packages that really have an app running: Windows' own hosts and brokers are not counted for the app they serve.</summary>
    public IReadOnlySet<string> ActivePackageFamilies => families.Value;

    /// <summary>The program names running in one Windows session.</summary>
    public IReadOnlySet<string> NamesInSession(int sessionId)
    {
        lock (sessionGate)
        {
            if (!sessionNames.TryGetValue(sessionId, out var found))
                sessionNames[sessionId] = found = new(Processes.Where(x => x.SessionId == sessionId).Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
            return found;
        }
    }

    /// <summary>True when no process started or ended between the two snapshots.</summary>
    public bool SameProcessesAs(ProcessSnapshot other) => Fingerprint == other.Fingerprint && Processes.Count == other.Processes.Count;

    /// <summary>The ids of the processes running any of these programs (names without <c>.exe</c>).</summary>
    public IEnumerable<int> PidsOf(IReadOnlyCollection<string> programNames) =>
        programNames.Count == 0 ? [] : Processes.Where(x => programNames.Contains(x.Name, StringComparer.OrdinalIgnoreCase)).Select(x => x.Pid);

    /// <summary>The ids of the processes running one of these exact files.</summary>
    public IEnumerable<int> PidsOfPaths(IReadOnlySet<string> files) => files.Count == 0 ? [] : Processes.Where(x => x.Path is not null && files.Contains(x.Path)).Select(x => x.Pid);

    private static bool InWindows(string? path, string windows) => path is not null && windows.Length > 0 && path.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads every process, opening only the ones not seen before.</summary>
    public static ProcessSnapshot Capture() => From(NtProcessSnapshotter.Capture(), ProcessImageCache.Shared);

    /// <summary>A program's name the way snapshots spell it: without <c>.exe</c>.</summary>
    public static string ProgramName(string imageName) => imageName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? imageName[..^4] : imageName;

    /// <summary>The program names running right now, without opening a single process.</summary>
    public static HashSet<string> CaptureNames()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in NtProcessSnapshotter.Capture()) found.Add(entry.Name);
        return found;
    }

    /// <summary>The program names running in one session, without opening a single process.</summary>
    public static HashSet<string> CaptureNamesInSession(int sessionId)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in NtProcessSnapshotter.Capture()) if (entry.SessionId == sessionId) found.Add(entry.Name);
        return found;
    }

    /// <summary>Whether this exact file is running. Only processes of that program's name are looked into, so asking about one item costs next to nothing.</summary>
    public static bool IsPathRunning(string path)
    {
        var canonical = CanonicalPath.Normalize(path);
        var name = Path.GetFileNameWithoutExtension(canonical);
        if (name.Length == 0) return false;
        foreach (var entry in NtProcessSnapshotter.Capture())
            if (string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase) && string.Equals(ProcessImageCache.Shared.Get(entry).Path, canonical, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>A fingerprint of which processes exist, without looking anything up about them.</summary>
    internal static ulong FingerprintOf(IReadOnlyList<ProcessEntry> entries)
    {
        ulong sum = 0;
        foreach (var entry in entries) sum += Mix((ulong)entry.Pid * 0x9E3779B97F4A7C15UL ^ (ulong)entry.CreateTime);
        return sum;
    }

    private static ulong Mix(ulong value)
    {
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
        return value ^ (value >> 31);
    }

    /// <summary>Builds a snapshot from a process list, taking what is known about each process from the cache (and opening the ones it has not met).</summary>
    internal static ProcessSnapshot From(IReadOnlyList<ProcessEntry> entries, ProcessImageCache cache)
    {
        var records = new List<ProcessRecord>(entries.Count);
        foreach (var entry in entries)
        {
            var image = cache.Get(entry);
            records.Add(new(entry.Pid, entry.ParentPid, entry.SessionId, entry.CreateTime, entry.WorkingSetBytes, entry.Name, image.Path, image.Family, image.FullName));
        }
        cache.Prune(entries);
        return new(records, FingerprintOf(entries), OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : "");
    }

    /// <summary>A snapshot built from records someone already holds. Used by tests to describe a PC.</summary>
    internal static ProcessSnapshot Of(IReadOnlyList<ProcessRecord> records) =>
        new(records, FingerprintOf([.. records.Select(x => new ProcessEntry(x.Pid, x.ParentPid, x.SessionId, x.CreateTime, x.WorkingSetBytes, x.Name))]), @"C:\Windows");
}
