using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>How a drive is doing. Good is a clean health report, Attention is something its own report says to look at, Unknown is a drive that does not say.</summary>
public enum DriveGrade { Unknown, Good, Attention }

/// <summary>
/// The SMART health page of an NVMe drive (the NVM Express "SMART / Health Information" log, 512 bytes). Counts are saturated at what fits in 64 bits.
/// </summary>
/// <param name="CriticalWarning">Bit field: 0 spare space low, 1 temperature out of range, 2 reliability degraded, 3 read-only, 4 volatile memory backup failed.</param>
/// <param name="PercentageUsed">The drive's own estimate of its life used. It may pass 100 on a drive used beyond its rating.</param>
/// <param name="DataUnitsRead">In thousands of 512-byte blocks, as the NVMe standard counts.</param>
public sealed record NvmeHealth(byte CriticalWarning, int? TemperatureCelsius, int AvailableSpare, int AvailableSpareThreshold, int PercentageUsed,
    ulong DataUnitsRead, ulong DataUnitsWritten, ulong PowerCycles, ulong PowerOnHours, ulong UnsafeShutdowns, ulong MediaErrors)
{
    public const int WornFrom = 90, LogSize = 512;
    private const double BytesPerDataUnit = 512_000;

    /// <summary>What is left of the drive's rated life, 0 to 100.</summary>
    public int LifeRemaining => Math.Clamp(100 - PercentageUsed, 0, 100);

    public double TotalReadBytes => DataUnitsRead * BytesPerDataUnit;
    public double TotalWrittenBytes => DataUnitsWritten * BytesPerDataUnit;

    public bool NeedsAttention => CriticalWarning != 0 || PercentageUsed >= WornFrom || MediaErrors > 0;

    /// <summary>What the critical warning bits say, in words.</summary>
    public IReadOnlyList<string> Warnings
    {
        get
        {
            var list = new List<string>();
            if ((CriticalWarning & 0x01) != 0) list.Add("Spare space is running low");
            if ((CriticalWarning & 0x02) != 0) list.Add("Temperature is outside the safe range");
            if ((CriticalWarning & 0x04) != 0) list.Add("The drive says its reliability is reduced");
            if ((CriticalWarning & 0x08) != 0) list.Add("The drive has gone read-only");
            if ((CriticalWarning & 0x10) != 0) list.Add("The drive's backup memory failed");
            return list;
        }
    }

    /// <summary>Reads the 512-byte log. Null when it is too short to hold the fields.</summary>
    public static NvmeHealth? Parse(ReadOnlySpan<byte> log)
    {
        // The last field read, unsafe shutdowns and media errors, ends at byte 0xB0.
        if (log.Length < 0xB0) return null;
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        return new(log[0], kelvin > 273 ? kelvin - 273 : null, log[3], log[4], log[5],
            U128(log, 0x20), U128(log, 0x30), U128(log, 0x70), U128(log, 0x80), U128(log, 0x90), U128(log, 0xA0));
    }

    private static ulong U128(ReadOnlySpan<byte> log, int offset)
    {
        var low = BinaryPrimitives.ReadUInt64LittleEndian(log[offset..]);
        return BinaryPrimitives.ReadUInt64LittleEndian(log[(offset + 8)..]) != 0 ? ulong.MaxValue : low;
    }
}

/// <param name="Interface">"NVMe", "SATA", "USB" and so on. "" when not reported.</param>
/// <param name="IsSolidState">Null when the drive does not say.</param>
/// <param name="TemperatureCelsius">Null when the drive does not report one.</param>
/// <param name="Health">Null when the drive's health page could not be read without administrator permission.</param>
public sealed record PhysicalDrive(string Model, string Firmware, string Interface, ulong SizeBytes, bool? IsSolidState, bool? TrimEnabled, bool Removable, int? TemperatureCelsius, NvmeHealth? Health)
{
    public string Kind => IsSolidState switch { true => Interface == "NVMe" ? "NVMe SSD" : "SSD", false => "Hard disk", null => Interface == "NVMe" ? "NVMe SSD" : "Drive" };

    public DriveGrade Grade => Health is null ? DriveGrade.Unknown : Health.NeedsAttention ? DriveGrade.Attention : DriveGrade.Good;

    /// <summary>The drive's temperature, from its health page when it has one.</summary>
    public int? Temperature => Health?.TemperatureCelsius ?? TemperatureCelsius;

    /// <summary>The drive's serial number, cleaned of placeholders. "" when it does not say.</summary>
    public string SerialNumber { get; init; } = "";

    /// <summary>The temperature at which the drive says it is getting too warm. Null when it does not say.</summary>
    public int? WarningTemperatureCelsius { get; init; }

    /// <summary>The device path the drive was read through, so its temperature can be asked again alone. "" when not known.</summary>
    public string DevicePath { get; init; } = "";
}

/// <summary>Whether a volume is encrypted with BitLocker (or Device Encryption), as the Windows shell reports it. Unknown when it could not be asked.</summary>
public enum BitLockerState { Unknown, On, Off, Encrypting, Decrypting, Suspended, Locked }

public sealed record VolumeInfo(string Letter, string Label, string FileSystem, ulong TotalBytes, ulong FreeBytes)
{
    public ulong UsedBytes => TotalBytes > FreeBytes ? TotalBytes - FreeBytes : 0;
    public double UsedPercent => TotalBytes > 0 ? UsedBytes * 100.0 / TotalBytes : 0;
    public double FreePercent => TotalBytes > 0 ? FreeBytes * 100.0 / TotalBytes : 0;

    public BitLockerState BitLocker { get; init; }

    /// <summary>"BitLocker on", "Off", "Encrypting", "Decrypting", "BitLocker suspended" or "Locked". "" when unknown.</summary>
    public string EncryptionText => BitLocker switch
    {
        BitLockerState.On => "BitLocker on",
        BitLockerState.Off => "Off",
        BitLockerState.Encrypting => "Encrypting",
        BitLockerState.Decrypting => "Decrypting",
        BitLockerState.Suspended => "BitLocker suspended",
        BitLockerState.Locked => "Locked",
        _ => ""
    };

    public const double LowFreePercent = 10;
    public const ulong LowFreeBytes = 20UL * 1024 * 1024 * 1024;

    /// <summary>Under 10% free and under 20 GB free: room is short enough to slow Windows and its updates down. A big volume with 10% free still has room.</summary>
    public bool IsLowOnSpace => TotalBytes > 0 && FreePercent < LowFreePercent && FreeBytes < LowFreeBytes;
}

public sealed record StorageInfo(IReadOnlyList<PhysicalDrive> Drives, IReadOnlyList<VolumeInfo> Volumes, string SystemLetter)
{
    /// <summary>The drive Windows is on, else the first volume.</summary>
    public VolumeInfo? SystemVolume => Volumes.FirstOrDefault(x => string.Equals(x.Letter, SystemLetter, StringComparison.OrdinalIgnoreCase)) ?? Volumes.FirstOrDefault();

    private static string Counted(string kind, int count) => kind switch
    {
        "NVMe SSD" => count == 1 ? kind : "NVMe SSDs",
        "SSD" => count == 1 ? kind : "SSDs",
        "Hard disk" => count == 1 ? "hard disk" : "hard disks",
        _ => count == 1 ? "drive" : "drives"
    };

    public ulong TotalDriveBytes => Drives.Aggregate(0UL, (sum, x) => sum + x.SizeBytes);
    public ulong TotalVolumeBytes => Volumes.Aggregate(0UL, (sum, x) => sum + x.TotalBytes);

    public bool AnyDriveNeedsAttention => Drives.Any(x => x.Grade == DriveGrade.Attention);
    public bool AnyVolumeLow => Volumes.Any(x => x.IsLowOnSpace);
    public bool NeedsAttention => AnyDriveNeedsAttention || AnyVolumeLow;
    public bool AnyHealthReport => Drives.Any(x => x.Health is not null);

    /// <summary>
    /// This storage with the numbers that move (each volume's free space, each drive's temperature) taken from a newer reading of the same drives. Answers this very
    /// object when nothing differs.
    /// </summary>
    public StorageInfo WithLiveFrom(StorageInfo live)
    {
        var changed = false;
        var volumes = Volumes.Select(v =>
        {
            if (live.Volumes.FirstOrDefault(x => string.Equals(x.Letter, v.Letter, StringComparison.OrdinalIgnoreCase)) is not { } l || l.FreeBytes == v.FreeBytes) return v;
            changed = true;
            return v with { FreeBytes = l.FreeBytes };
        }).ToList();
        var drives = Drives.Select(d =>
        {
            if (d.DevicePath.Length == 0 || live.Drives.FirstOrDefault(x => x.DevicePath == d.DevicePath) is not { } l) return d;
            if (l.TemperatureCelsius == d.TemperatureCelsius && l.Health?.TemperatureCelsius == d.Health?.TemperatureCelsius) return d;
            changed = true;
            return d with { TemperatureCelsius = l.TemperatureCelsius, Health = d.Health is { } h ? h with { TemperatureCelsius = l.Health?.TemperatureCelsius } : null };
        }).ToList();
        return changed ? this with { Drives = drives, Volumes = volumes } : this;
    }

    /// <summary>"1 NVMe SSD · 1 TB". Drives of one kind are counted together.</summary>
    public string DrivesText
    {
        get
        {
            if (Drives.Count == 0) return "";
            var kinds = Drives.GroupBy(x => x.Kind).Select(x => $"{x.Count()} {Counted(x.Key, x.Count())}");
            var total = TotalDriveBytes > 0 ? HealthFormat.DriveSize(TotalDriveBytes) : "";
            return HealthFormat.Join(string.Join(" + ", kinds), total);
        }
    }
}

/// <summary>
/// Reads the physical drives with the storage driver's own questions (the ones that need no administrator permission) and the volumes with <see cref="DriveInfo"/>.
/// Nothing is written to a drive.
/// </summary>
[SupportedOSPlatform("windows")]
public static class StorageInfoReader
{
    // GUID_DEVINTERFACE_DISK
    private static readonly Guid DiskInterface = new(0x53f56307, 0xb6bf, 0x11d0, 0x94, 0xf2, 0x00, 0xa0, 0xc9, 0x1e, 0xfb, 0x8b);

    private const uint DigcfPresent = 0x2, DigcfDeviceInterface = 0x10;
    private const uint ShareRead = 1, ShareWrite = 2, OpenExisting = 3;
    private const uint IoctlStorageQueryProperty = 0x002D1400, IoctlDiskGetLengthInfo = 0x0007405C, IoctlDiskGetDriveGeometryEx = 0x000700A0;
    private const int StorageDeviceProperty = 0, SeekPenaltyProperty = 7, TrimProperty = 8, TemperatureProperty = 52, AdapterProtocolProperty = 49, DeviceProtocolProperty = 50;
    private const int BusUsb = 7, BusVirtual = 14, BusFileBackedVirtual = 15, BusNvme = 17;
    private const int ErrorNoMoreItems = 259, ErrorInsufficientBuffer = 122;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid FormatId; public uint PropertyId; }

    // IShellItem2 (ShObjIdl_core.h). A COM call finds its function by position, so every method before GetInt32 is listed in order:
    // IUnknown, then IShellItem's five, then IShellItem2's own up to GetInt32.
    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        [PreserveSig] int BindToHandler(); [PreserveSig] int GetParent(); [PreserveSig] int GetDisplayName(); [PreserveSig] int GetAttributes(); [PreserveSig] int Compare();
        [PreserveSig] int GetPropertyStore(); [PreserveSig] int GetPropertyStoreWithCreateObject(); [PreserveSig] int GetPropertyStoreForKeys(); [PreserveSig] int GetPropertyDescriptionList();
        [PreserveSig] int Update(); [PreserveSig] int GetProperty(); [PreserveSig] int GetCLSID(); [PreserveSig] int GetFileTime();
        [PreserveSig] int GetInt32(ref PropertyKey key, out int value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem2 item);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    private static extern int PSGetPropertyKeyFromName(string name, out PropertyKey key);

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid classGuid, uint index, ref InterfaceData data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceData data, IntPtr detail, int size, out int required, IntPtr info);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    // Access 0: the drive is asked questions about itself, never read from or written to.
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    public static StorageInfo Read()
    {
        var drives = new List<PhysicalDrive>();
        try
        {
            foreach (var path in DiskPaths())
            {
                try { if (ReadDrive(path) is { } drive) drives.Add(drive); }
                // One drive that will not answer must not hide the others.
                catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Win32Exception) { }
        drives = [.. drives.OrderBy(x => x.Removable).ThenByDescending(x => x.SizeBytes)];

        var volumes = new List<VolumeInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                volumes.Add(new(drive.Name.TrimEnd('\\', '/'), HealthFormat.Clean(drive.VolumeLabel), drive.DriveFormat, (ulong)drive.TotalSize, (ulong)drive.AvailableFreeSpace) { BitLocker = BitLockerOf(drive.Name) });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var system = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', '/') ?? "C:";
        return new(drives, volumes, system);
    }

    /// <summary>What the shell's "BitLocker protection" property of a drive says. It is the same one Explorer reads for the lock on a drive's icon, and needs no administrator permission.</summary>
    private static BitLockerState BitLockerOf(string root)
    {
        IShellItem2? item = null;
        try
        {
            var iid = typeof(IShellItem2).GUID;
            if (SHCreateItemFromParsingName(root, IntPtr.Zero, ref iid, out item) < 0 || item is null) return BitLockerState.Unknown;
            if (PSGetPropertyKeyFromName("System.Volume.BitLockerProtection", out var key) < 0) return BitLockerState.Unknown;
            return item.GetInt32(ref key, out var status) >= 0 ? BitLockerFrom(status) : BitLockerState.Unknown;
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException or ArgumentException or SEHException or NotSupportedException) { return BitLockerState.Unknown; }
        finally { if (item is not null) Marshal.ReleaseComObject(item); }
    }

    internal static BitLockerState BitLockerFrom(int status) => status switch
    {
        1 => BitLockerState.On,
        2 => BitLockerState.Off,
        3 => BitLockerState.Encrypting,
        4 => BitLockerState.Decrypting,
        5 => BitLockerState.Suspended,
        6 => BitLockerState.Locked,
        _ => BitLockerState.Unknown
    };

    private static List<string> DiskPaths()
    {
        var paths = new List<string>();
        var guid = DiskInterface;
        var set = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == InvalidHandle || set == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref data))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorNoMoreItems) break;
                    throw new Win32Exception(error);
                }
                SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out var needed, IntPtr.Zero);
                if (needed <= 4 || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer) continue;
                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, buffer, needed, out _, IntPtr.Zero)) continue;
                    if (Marshal.PtrToStringUni(buffer + 4) is { Length: > 0 } path) paths.Add(path);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return paths;
    }

    private static PhysicalDrive? ReadDrive(string path)
    {
        using var device = CreateFileW(path, 0, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (device.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());

        var descriptor = Query(device, StorageDeviceProperty, 1024);
        if (descriptor is null || descriptor.Length < 36) return null;
        var bus = BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(28));
        // Virtual disks (a mounted disk image, a Storage Spaces disk) are not hardware.
        if (bus is BusVirtual or BusFileBackedVirtual or 16) return null;

        var vendor = AsciiAt(descriptor, 12);
        var product = AsciiAt(descriptor, 16);
        var firmware = AsciiAt(descriptor, 20);
        var model = HealthFormat.Clean(vendor.Length > 0 && !product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) && vendor != "ATA" ? $"{vendor} {product}" : product);
        var removable = descriptor[10] != 0;

        bool? solidState = bus == BusNvme ? true : null;
        if (Query(device, SeekPenaltyProperty, 64) is { Length: >= 9 } seek) solidState = seek[8] == 0;
        bool? trim = Query(device, TrimProperty, 64) is { Length: >= 9 } trimData ? trimData[8] != 0 : null;

        var (celsius, warning) = Temperature(device);
        return new(model.Length > 0 ? model : "Drive", HealthFormat.Clean(firmware), BusName(bus), Length(device), solidState, trim, removable || bus == BusUsb, celsius,
            bus == BusNvme ? NvmeLog(device) : null)
        {
            SerialNumber = CleanSerial(AsciiAt(descriptor, 24)),
            WarningTemperatureCelsius = warning,
            DevicePath = path
        };
    }

    /// <summary>
    /// The numbers that move, asked again alone: each volume's free space from <see cref="DriveInfo"/>, and the temperature of each drive that gave one before, with the
    /// one temperature question. No drive is listed again, no health log is read, and BitLocker is not asked. What is not answered keeps its old value.
    /// </summary>
    public static StorageInfo ReadLive(StorageInfo current)
    {
        var volumes = current.Volumes.Select(v =>
        {
            try { return v with { FreeBytes = (ulong)new DriveInfo(v.Letter).AvailableFreeSpace }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return v; }
        }).ToList();
        var drives = current.Drives.Select(d => d.DevicePath.Length > 0 && d.Temperature is not null ? WithTemperature(d) : d).ToList();
        return current with { Drives = drives, Volumes = volumes };
    }

    private static PhysicalDrive WithTemperature(PhysicalDrive drive)
    {
        try
        {
            using var device = CreateFileW(drive.DevicePath, 0, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (device.IsInvalid || Temperature(device).Celsius is not { } celsius) return drive;
            return drive with { TemperatureCelsius = celsius, Health = drive.Health is { } h ? h with { TemperatureCelsius = celsius } : null };
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { return drive; }
    }

    /// <summary>NVMe drives give their serial in groups with a full stop on the end ("6479_A7A4_4AC0_1531."); the stop is not part of it.</summary>
    internal static string CleanSerial(string raw) => HealthFormat.Clean(raw.Trim().TrimEnd('.'));

    private static string AsciiAt(byte[] buffer, int offsetField)
    {
        var offset = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offsetField));
        if (offset <= 0 || offset >= buffer.Length) return "";
        var end = Array.IndexOf(buffer, (byte)0, offset);
        return Encoding.ASCII.GetString(buffer, offset, (end < 0 ? buffer.Length : end) - offset).Trim();
    }

    /// <summary>A standard storage property of the drive (device descriptor, seek penalty, trim, temperature), or null when the drive does not answer.</summary>
    private static byte[]? Query(SafeFileHandle device, int property, int size)
    {
        // STORAGE_PROPERTY_QUERY: the property, the kind of query (0 = standard) and one byte of extra parameters, padded to 12.
        var query = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(query, property);
        var output = new byte[size];
        if (!DeviceIoControl(device, IoctlStorageQueryProperty, query, query.Length, output, output.Length, out var returned, IntPtr.Zero) || returned < 8) return null;
        return output.AsSpan(0, returned).ToArray();
    }

    private static ulong Length(SafeFileHandle device)
    {
        // The exact length needs read access to the drive, which only an administrator has. The geometry answers the same question for any handle.
        var output = new byte[8];
        if (DeviceIoControl(device, IoctlDiskGetLengthInfo, null, 0, output, output.Length, out var returned, IntPtr.Zero) && returned == 8)
            return BinaryPrimitives.ReadUInt64LittleEndian(output);
        // DISK_GEOMETRY_EX: a 24-byte geometry, then the size of the disk.
        var geometry = new byte[64];
        return DeviceIoControl(device, IoctlDiskGetDriveGeometryEx, null, 0, geometry, geometry.Length, out returned, IntPtr.Zero) && returned >= 32
            ? BinaryPrimitives.ReadUInt64LittleEndian(geometry.AsSpan(24)) : 0;
    }

    private static (int? Celsius, int? Warning) Temperature(SafeFileHandle device) =>
        Query(device, TemperatureProperty, 256) is { } data ? ParseTemperature(data) : (null, null);

    /// <summary>
    /// STORAGE_TEMPERATURE_DATA_DESCRIPTOR: a version and size, the critical and warning temperatures (SHORTs at bytes 8 and 10), the sensor count (a WORD at 12),
    /// then 24 bytes in all before 16 bytes for each sensor; the first sensor's temperature is a SHORT at byte 2 of that.
    /// </summary>
    internal static (int? Celsius, int? Warning) ParseTemperature(ReadOnlySpan<byte> data)
    {
        if (data.Length < 40 || BinaryPrimitives.ReadUInt16LittleEndian(data[12..]) == 0) return (null, null);
        var celsius = BinaryPrimitives.ReadInt16LittleEndian(data[26..]);
        var warning = BinaryPrimitives.ReadInt16LittleEndian(data[10..]);
        return (celsius is > 0 and < 150 ? celsius : null, warning is > 0 and < 150 ? warning : null);
    }

    private const int ProtocolDataSize = 40;

    /// <summary>The NVMe SMART / health log. The adapter-level question is tried first, then the device-level one. Null when neither is allowed without administrator permission.</summary>
    private static NvmeHealth? NvmeLog(SafeFileHandle device)
    {
        foreach (var property in new[] { AdapterProtocolProperty, DeviceProtocolProperty })
        {
            // STORAGE_PROPERTY_QUERY (8 bytes) + STORAGE_PROTOCOL_SPECIFIC_DATA (40): protocol 3 = NVMe, data type 2 = log page, request value 2 = health log.
            var input = new byte[8 + ProtocolDataSize + NvmeHealth.LogSize];
            BinaryPrimitives.WriteInt32LittleEndian(input, property);
            BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(8), 3);
            BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(12), 2);
            BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(16), 2);
            // The adapter-level request names no particular namespace.
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(20), property == AdapterProtocolProperty ? 0xFFFFFFFF : 0);
            BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(24), ProtocolDataSize);
            BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(28), NvmeHealth.LogSize);

            var output = new byte[input.Length];
            if (!DeviceIoControl(device, IoctlStorageQueryProperty, input, input.Length, output, output.Length, out var returned, IntPtr.Zero) || returned < 8 + ProtocolDataSize) continue;
            // STORAGE_PROTOCOL_DATA_DESCRIPTOR: version and size, the protocol data (which says where its payload starts and how long it is), then the payload.
            var offset = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8 + 16));
            var length = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8 + 20));
            if (offset < 0 || length <= 0 || 8 + offset + length > returned) continue;
            if (NvmeHealth.Parse(output.AsSpan(8 + offset, length)) is { } health) return health;
        }
        return null;
    }

    internal static string BusName(int bus) => bus switch
    {
        1 => "SCSI",
        2 or 3 => "ATA",
        7 => "USB",
        8 => "RAID",
        10 => "SAS",
        11 => "SATA",
        12 => "SD card",
        13 => "MMC",
        17 => "NVMe",
        19 => "UFS",
        _ => ""
    };
}
