using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <param name="DedicatedBytes">Memory on the card itself. 0 for graphics that share the PC's memory, or when not reported.</param>
/// <param name="SharedBytes">The part of the PC's memory the graphics can borrow. 0 when not reported.</param>
public sealed record GpuInfo(string Name, string Vendor, ulong DedicatedBytes, ulong SharedBytes, string DriverVersion, string DriverDate, string DriverProvider)
{
    /// <summary>"8 GB VRAM", or "Shares system memory" for built-in graphics, or "" when nothing is reported.</summary>
    public string MemoryText => DedicatedBytes >= MinimumDedicated ? HealthFormat.Bytes(DedicatedBytes) + " VRAM" : SharedBytes > 0 ? "Shares system memory" : "";

    /// <summary>Below this a "dedicated" figure is the small slice built-in graphics reserve, not a graphics card's memory.</summary>
    public const ulong MinimumDedicated = 512UL * 1024 * 1024;
}

/// <param name="RefreshHertz">0 when not reported.</param>
public sealed record DisplayInfo(string Name, int Width, int Height, double RefreshHertz, string Connection)
{
    /// <summary>"2560 × 1440 at 144 Hz", or whatever part is known.</summary>
    public string Mode => Width > 0 && Height > 0 ? HealthFormat.Resolution(Width, Height) + (RefreshHertz > 0 ? " at " + HealthFormat.RefreshRate(RefreshHertz) : "") : HealthFormat.RefreshRate(RefreshHertz);
}

public sealed record GraphicsInfo(IReadOnlyList<GpuInfo> Gpus, IReadOnlyList<DisplayInfo> Displays)
{
    /// <summary>The graphics card that does the work: the one with the most memory of its own, else the first.</summary>
    public GpuInfo? Primary => Gpus.OrderByDescending(x => x.DedicatedBytes >= GpuInfo.MinimumDedicated ? x.DedicatedBytes : 0).FirstOrDefault();
}

/// <summary>Reads the graphics adapters (DXGI), their drivers (the display class in the registry) and the connected displays (the display configuration API). Nothing is changed.</summary>
public static class GraphicsInfoReader
{
    private const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow; public int LuidHigh;
        public uint Flags;
    }

    // Only the methods this reads are used, but each interface lists every method before them, in order: that is how a COM call finds its function.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiFactory1
    {
        [PreserveSig] int SetPrivateData(); [PreserveSig] int SetPrivateDataInterface(); [PreserveSig] int GetPrivateData(); [PreserveSig] int GetParent();
        [PreserveSig] int EnumAdapters(); [PreserveSig] int MakeWindowAssociation(); [PreserveSig] int GetWindowAssociation(); [PreserveSig] int CreateSwapChain(); [PreserveSig] int CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, [MarshalAs(UnmanagedType.Interface)] out IDxgiAdapter1 adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiAdapter1
    {
        [PreserveSig] int SetPrivateData(); [PreserveSig] int SetPrivateDataInterface(); [PreserveSig] int GetPrivateData(); [PreserveSig] int GetParent();
        [PreserveSig] int EnumOutputs(); [PreserveSig] int GetDesc(); [PreserveSig] int CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out AdapterDesc1 desc);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDxgiFactory1 factory);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] pathInfo, ref uint modes, byte[] modeInfo, IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(byte[] request);

    [SupportedOSPlatform("windows")]
    public static GraphicsInfo Read()
    {
        var gpus = new List<GpuInfo>();
        try { gpus.AddRange(Adapters()); }
        // A PC without DXGI (a very old or stripped Windows) simply has no list; the displays below can still be read.
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException or InvalidCastException) { }
        return new(gpus, Displays());
    }

    // ---- Graphics adapters ----

    [SupportedOSPlatform("windows")]
    private static List<GpuInfo> Adapters()
    {
        var all = new List<(AdapterDesc1 Desc, bool Software)>();
        var iid = typeof(IDxgiFactory1).GUID;
        if (CreateDXGIFactory1(ref iid, out var factory) < 0) return [];
        try
        {
            for (uint index = 0; factory.EnumAdapters1(index, out var adapter) >= 0; index++)
            {
                try
                {
                    if (adapter.GetDesc1(out var desc) >= 0) all.Add((desc, (desc.Flags & 2) != 0));
                }
                finally { Marshal.ReleaseComObject(adapter); }
            }
        }
        finally { Marshal.ReleaseComObject(factory); }

        // The software adapter ("Microsoft Basic Render Driver") is not hardware; it only counts when nothing else is there.
        var hardware = all.Where(x => !x.Software).ToList();
        var chosen = hardware.Count > 0 ? hardware : all;
        var drivers = DriverKeys();
        return chosen.Select(x => Describe(x.Desc, drivers)).ToList();
    }

    private static GpuInfo Describe(AdapterDesc1 desc, IReadOnlyList<DriverKey> drivers)
    {
        var name = HealthFormat.Clean(desc.Description);
        var driver = MatchDriver(drivers, desc.VendorId, desc.DeviceId, name);
        return new(name.Length > 0 ? name : "Graphics adapter", VendorName(desc.VendorId), (ulong)desc.DedicatedVideoMemory, (ulong)desc.SharedSystemMemory,
            driver?.Version ?? "", driver?.Date ?? "", driver?.Provider ?? "");
    }

    internal static string VendorName(uint id) => id switch
    {
        0x10DE => "NVIDIA",
        0x1002 or 0x1022 => "AMD",
        0x8086 => "Intel",
        0x5143 or 0x4D4F => "Qualcomm",
        0x1414 => "Microsoft",
        _ => ""
    };

    /// <summary>One display adapter's driver, as the registry keeps it under the display class.</summary>
    internal sealed record DriverKey(string Description, string MatchingId, string Version, string Date, string Provider);

    [SupportedOSPlatform("windows")]
    private static List<DriverKey> DriverKeys()
    {
        var found = new List<DriverKey>();
        using var root = Registry.LocalMachine.OpenSubKey(DisplayClass);
        if (root is null) return found;
        foreach (var name in root.GetSubKeyNames())
        {
            // The class also holds "Configuration" and "Properties"; only the numbered keys are adapters.
            if (name.Length != 4 || !name.All(char.IsAsciiDigit)) continue;
            try
            {
                using var key = root.OpenSubKey(name);
                if (key is null) continue;
                found.Add(new(key.GetValue("DriverDesc") as string ?? "", key.GetValue("MatchingDeviceId") as string ?? "", key.GetValue("DriverVersion") as string ?? "",
                    DriverDate(key.GetValue("DriverDate") as string), key.GetValue("ProviderName") as string ?? ""));
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return found;
    }

    /// <summary>The driver for an adapter: its PCI vendor and device ids match the registry's id, or else its description matches the adapter's name.</summary>
    internal static DriverKey? MatchDriver(IReadOnlyList<DriverKey> drivers, uint vendorId, uint deviceId, string name)
    {
        var id = $"ven_{vendorId:x4}&dev_{deviceId:x4}";
        return drivers.FirstOrDefault(x => x.MatchingId.Contains(id, StringComparison.OrdinalIgnoreCase))
            ?? (name.Length > 0 ? drivers.FirstOrDefault(x => string.Equals(x.Description, name, StringComparison.OrdinalIgnoreCase)) : null);
    }

    /// <summary>The registry keeps a driver's date as "6-12-2025" (month, day, year). It is shown as "12 Jun 2025".</summary>
    internal static string DriverDate(string? text) =>
        DateTime.TryParseExact(text?.Trim(), ["M-d-yyyy", "M/d/yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "";

    // ---- Displays ----

    private const uint QdcOnlyActivePaths = 2;
    private const int PathSize = 72, ModeSize = 64, TargetNameSize = 420;
    private const int ModeSource = 1, ModeTarget = 2;

    private static List<DisplayInfo> Displays()
    {
        var displays = new List<DisplayInfo>();
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0 || pathCount == 0) return displays;
            var paths = new byte[pathCount * PathSize];
            var modes = new byte[modeCount * ModeSize];
            if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0) return displays;

            for (var i = 0; i < pathCount; i++)
            {
                var path = paths.AsSpan(i * PathSize, PathSize);
                // DISPLAYCONFIG_PATH_INFO: the source (what Windows draws) is the first 20 bytes, the target (the screen) the next 48.
                long sourceAdapter = BinaryPrimitives.ReadInt64LittleEndian(path[0..]);
                var sourceId = BinaryPrimitives.ReadUInt32LittleEndian(path[8..]);
                long targetAdapter = BinaryPrimitives.ReadInt64LittleEndian(path[20..]);
                var targetId = BinaryPrimitives.ReadUInt32LittleEndian(path[28..]);
                var technology = BinaryPrimitives.ReadInt32LittleEndian(path[36..]);
                var rate = Rational(BinaryPrimitives.ReadUInt32LittleEndian(path[48..]), BinaryPrimitives.ReadUInt32LittleEndian(path[52..]));

                int width = 0, height = 0;
                var modeCountUsed = Math.Min(modeCount, (uint)(modes.Length / ModeSize));
                for (var m = 0; m < modeCountUsed; m++)
                {
                    var mode = modes.AsSpan(m * ModeSize, ModeSize);
                    var kind = BinaryPrimitives.ReadInt32LittleEndian(mode);
                    var id = BinaryPrimitives.ReadUInt32LittleEndian(mode[4..]);
                    var adapter = BinaryPrimitives.ReadInt64LittleEndian(mode[8..]);
                    if (kind == ModeSource && id == sourceId && adapter == sourceAdapter)
                    {
                        width = (int)BinaryPrimitives.ReadUInt32LittleEndian(mode[16..]);
                        height = (int)BinaryPrimitives.ReadUInt32LittleEndian(mode[20..]);
                    }
                    else if (kind == ModeTarget && id == targetId && adapter == targetAdapter)
                    {
                        // The signal's own vertical sync is the truest refresh rate; the path's is the fallback.
                        var sync = Rational(BinaryPrimitives.ReadUInt32LittleEndian(mode[32..]), BinaryPrimitives.ReadUInt32LittleEndian(mode[36..]));
                        if (sync > 0) rate = sync;
                    }
                }
                displays.Add(new(MonitorName(targetAdapter, targetId), width, height, rate, ConnectionName(technology)));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException or OverflowException) { }
        return displays;
    }

    private static double Rational(uint numerator, uint denominator) => denominator == 0 ? 0 : (double)numerator / denominator;

    private static string MonitorName(long adapter, uint targetId)
    {
        // DISPLAYCONFIG_TARGET_DEVICE_NAME: a 20-byte header (type 2 = target name, size, adapter, id), then the name as 64 characters from byte 36.
        var request = new byte[TargetNameSize];
        BinaryPrimitives.WriteInt32LittleEndian(request, 2);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), TargetNameSize);
        BinaryPrimitives.WriteInt64LittleEndian(request.AsSpan(8), adapter);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16), targetId);
        if (DisplayConfigGetDeviceInfo(request) != 0) return "Display";
        var name = HealthFormat.Clean(Encoding.Unicode.GetString(request, 36, 128).TrimEnd('\0'));
        return name.Length > 0 ? name : "Display";
    }

    internal static string ConnectionName(int technology) => technology switch
    {
        int.MinValue or 6 or 11 or 13 => "Built-in",
        5 => "HDMI",
        4 => "DVI",
        0 => "VGA",
        10 => "DisplayPort",
        18 => "USB-C (DisplayPort)",
        15 => "Wireless",
        16 or 17 => "Indirect (USB or virtual)",
        _ => ""
    };
}
