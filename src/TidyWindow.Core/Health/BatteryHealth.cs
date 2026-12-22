using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>How worn a battery is. Good is 80% of its original capacity or more, Fair 60 to 79%, Worn below that.</summary>
public enum BatteryGrade { Unknown, Good, Fair, Worn }

/// <summary>
/// What one battery says about itself. Capacities are in milliwatt-hours, unless <paramref name="Relative"/> is set: then the battery counts in its own
/// units, the ratio between the two is still right, and the numbers must not be shown as mWh.
/// </summary>
/// <param name="DesignCapacity">What the battery held when it was new. 0 when the battery does not say.</param>
/// <param name="FullChargeCapacity">What it holds now when charged full. 0 when the battery does not say.</param>
/// <param name="CycleCount">Full charge cycles it has been through. Null when the battery does not count them.</param>
public sealed record BatteryReading(string Name, string Manufacturer, string Chemistry, long DesignCapacity, long FullChargeCapacity, int? CycleCount, bool Relative)
{
    public const double GoodFrom = 80, FairFrom = 60;

    /// <summary>Full charge as a share of design capacity, capped at 100 (a new battery can report slightly more than it was built for). Null when it cannot be worked out.</summary>
    public double? HealthPercent => DesignCapacity > 0 && FullChargeCapacity > 0 ? Math.Min(100, (double)FullChargeCapacity / DesignCapacity * 100) : null;

    public BatteryGrade Grade => GradeFor(HealthPercent);

    /// <summary>What the battery is doing now: "Charging", "Discharging", "Plugged in" or "Critical". "" when it does not say.</summary>
    public string PowerStateText { get; init; } = "";

    /// <summary><see cref="PowerStateText"/> in the language on screen.</summary>
    public string PowerStateLabel => PowerStateText switch
    {
        "Charging" => L.Get("health.power.charging"),
        "Discharging" => L.Get("health.power.discharging"),
        "Plugged in" => L.Get("health.power.plugged_in"),
        "Critical" => L.Get("health.power.critical"),
        var other => other
    };

    /// <summary>How much charge is in the battery now, in the same units as the capacities. Null when it does not say.</summary>
    public long? CurrentCapacity { get; init; }

    /// <summary>The power going in (positive) or out (negative) in milliwatts. Null when the battery does not say.</summary>
    public int? RateMilliwatts { get; init; }

    public int? VoltageMillivolts { get; init; }

    /// <summary>When the battery was made, as "4 Mar 2023". "" when it does not say.</summary>
    public string ManufactureDate { get; init; } = "";

    /// <summary>The charge as a share of what it holds when full, capped at 100. Null when either is not known.</summary>
    public double? ChargePercent => CurrentCapacity is > 0 && FullChargeCapacity > 0 ? Math.Min(100, (double)CurrentCapacity.Value / FullChargeCapacity * 100) : null;

    /// <summary>"+42.5 W (charging)" or "-11.4 W (discharging)". "" when there is no rate, or the battery counts in its own units, which are not watts.</summary>
    public string PowerRateText => RateMilliwatts is { } rate && rate != 0 && !Relative
        ? rate > 0
            ? L.Format("health.power.rate_charging", ("rate", "+" + Math.Abs(rate / 1000.0).ToString("0.0", L.Culture)))
            : L.Format("health.power.rate_discharging", ("rate", "-" + Math.Abs(rate / 1000.0).ToString("0.0", L.Culture)))
        : "";

    /// <summary>"11.8 V". "" when the battery does not say.</summary>
    public string VoltageText => VoltageMillivolts is > 0 ? (VoltageMillivolts.Value / 1000.0).ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + " V" : "";

    /// <summary>What has been lost to wear, as a share of the original capacity. Null when the health cannot be worked out.</summary>
    public double? WearPercent => HealthPercent is { } health ? 100 - health : null;

    /// <summary>Capacity lost to wear, in the same units as the capacities. Never negative.</summary>
    public long? WornCapacity => HealthPercent is null ? null : Math.Max(0, DesignCapacity - FullChargeCapacity);

    public static BatteryGrade GradeFor(double? percent) => percent switch
    {
        null => BatteryGrade.Unknown,
        >= GoodFrom => BatteryGrade.Good,
        >= FairFrom => BatteryGrade.Fair,
        _ => BatteryGrade.Worn
    };

    /// <summary>The same as one battery: all of them added together, for a PC with more than one. Null when there are none or none can be compared.</summary>
    public static double? CombinedPercent(IReadOnlyList<BatteryReading> readings)
    {
        var usable = readings.Where(x => x.HealthPercent is not null && !x.Relative).ToList();
        // Batteries counting in their own units cannot be added to others, so they are only averaged when nothing else is there.
        if (usable.Count == 0) usable = readings.Where(x => x.HealthPercent is not null).ToList();
        if (usable.Count == 0) return null;
        var design = usable.Sum(x => (double)x.DesignCapacity);
        var full = usable.Sum(x => (double)x.FullChargeCapacity);
        return design > 0 ? Math.Min(100, full / design * 100) : null;
    }
}

/// <summary>Reads the batteries in this PC. Reading never changes anything.</summary>
public interface IBatteryReader
{
    /// <summary>One reading for each battery that answers. Empty when the PC has none. Throws when there are batteries but none could be read.</summary>
    IReadOnlyList<BatteryReading> Read();
}

/// <summary>A battery reader that can also say what each battery is doing now, without asking again for what never changes (capacities, chemistry, maker).</summary>
public interface ILiveBatteryReader : IBatteryReader
{
    /// <summary>
    /// <paramref name="current"/> with the power state, charge, rate and voltage brought up to date, in the same order. Null when that cannot be done (no earlier read, or
    /// the batteries are not the ones that were read), in which case a full <see cref="IBatteryReader.Read"/> is the way to find out.
    /// </summary>
    IReadOnlyList<BatteryReading>? ReadLiveStatus(IReadOnlyList<BatteryReading> current);
}

/// <summary>
/// Asks each battery's driver for its design and full-charge capacity, the same numbers <c>powercfg /batteryreport</c> prints. It starts no program,
/// writes no file and needs no administrator permission.
/// </summary>
public sealed class WindowsBatteryReader : ILiveBatteryReader
{
    private readonly object gate = new();
    // The device path of each reading from the last Read, in the same order, so a live update asks each battery by its path and nothing else.
    private string[] readPaths = [];

    // GUID_DEVCLASS_BATTERY, which is also the interface the battery drivers register.
    private static readonly Guid BatteryInterface = new(0x72631e54, 0x78a4, 0x11d0, 0xbc, 0xf7, 0x00, 0xaa, 0x00, 0xb7, 0xb3, 0x2a);

    private const uint DigcfPresent = 0x2, DigcfDeviceInterface = 0x10;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, ShareRead = 1, ShareWrite = 2, OpenExisting = 3;
    private const uint IoctlQueryTag = 0x294040, IoctlQueryInformation = 0x294044, IoctlQueryStatus = 0x29404C;
    private const int LevelInformation = 0, LevelDeviceName = 4, LevelManufactureDate = 5, LevelManufactureName = 6;
    private const uint StatePowerOnline = 0x1, StateDischarging = 0x2, StateCharging = 0x4, StateCritical = 0x8;
    private const int UnknownRate = int.MinValue;
    private const uint CapacityRelative = 0x40000000, Unknown = 0xFFFFFFFF;
    private static readonly IntPtr InvalidHandle = new(-1);
    private const int ErrorNoMoreItems = 259, ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryInformation { public uint Tag; public int Level; public uint AtRate; }

    // BATTERY_INFORMATION: Technology and Reserved are one byte each, and Chemistry is four characters, so the three fields after Capabilities are read as bytes.
    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryInformation
    {
        public uint Capabilities;
        public byte Technology, Reserved0, Reserved1, Reserved2;
        public byte Chemistry0, Chemistry1, Chemistry2, Chemistry3;
        public uint DesignedCapacity, FullChargedCapacity, DefaultAlert1, DefaultAlert2, CriticalBias, CycleCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaitStatus { public uint BatteryTag, Timeout, PowerState, LowCapacity, HighCapacity; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryStatus { public uint PowerState, Capacity, Voltage; public int Rate; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref WaitStatus input, int inputSize, out BatteryStatus output, int outputSize, out int returned, IntPtr overlapped);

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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref uint input, int inputSize, out uint output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref QueryInformation input, int inputSize, out BatteryInformation output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref QueryInformation input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    public IReadOnlyList<BatteryReading> Read()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var paths = Paths();
        var readings = new List<BatteryReading>();
        var used = new List<string>();
        Exception? lastFailure = null;
        foreach (var path in paths)
        {
            try { if (ReadOne(path) is { } reading) { readings.Add(reading); used.Add(path); } }
            // One battery that will not answer must not hide the others.
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { lastFailure = ex; }
        }
        lock (gate) readPaths = [.. used];
        if (readings.Count == 0 && lastFailure is not null) throw new InvalidOperationException("Windows would not let TidyWindow read the battery. " + lastFailure.Message, lastFailure);
        return readings;
    }

    /// <summary>One tag question and one status question for each battery that was read, by the path it was read through. No device list, and nothing that never changes.</summary>
    public IReadOnlyList<BatteryReading>? ReadLiveStatus(IReadOnlyList<BatteryReading> current)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string[] paths;
        lock (gate) paths = readPaths;
        if (paths.Length == 0 || paths.Length != current.Count) return null;
        var next = new BatteryReading[current.Count];
        for (var i = 0; i < paths.Length; i++)
        {
            try { next[i] = ReadStatusOne(paths[i], current[i]) ?? current[i]; }
            // A battery that does not answer this time keeps what it said last time.
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { next[i] = current[i]; }
        }
        return next;
    }

    private static BatteryReading? ReadStatusOne(string path, BatteryReading current)
    {
        using var device = OpenDevice(path);
        uint wait = 0;
        if (!DeviceIoControl(device, IoctlQueryTag, ref wait, sizeof(uint), out var tag, sizeof(uint), out _, IntPtr.Zero) || tag == 0) return null;
        var statusWait = new WaitStatus { BatteryTag = tag };
        if (!DeviceIoControl(device, IoctlQueryStatus, ref statusWait, Marshal.SizeOf<WaitStatus>(), out var status, Marshal.SizeOf<BatteryStatus>(), out _, IntPtr.Zero)) return null;
        return WithStatus(current, status.PowerState, status.Capacity, status.Voltage, status.Rate);
    }

    /// <summary>The reading with what the battery is doing now put in, and everything about the battery itself (capacities, chemistry, maker, date) left as it was.</summary>
    internal static BatteryReading WithStatus(BatteryReading reading, uint powerState, uint capacity, uint voltage, int rate) => reading with
    {
        PowerStateText = PowerStateName(powerState),
        CurrentCapacity = capacity == Unknown ? null : capacity,
        RateMilliwatts = rate == UnknownRate ? null : NormalizeRate(rate, powerState),
        VoltageMillivolts = voltage is 0 or Unknown ? null : (int)Math.Min(voltage, int.MaxValue)
    };

    /// <summary>The device path of each battery Windows has right now. A desktop has none.</summary>
    private static List<string> Paths()
    {
        var paths = new List<string>();
        var guid = BatteryInterface;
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
                // The first call only says how much room the path needs.
                SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out var needed, IntPtr.Zero);
                if (needed <= 4 || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer) continue;
                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    // The size field is the size of the fixed part: a 4-byte count and one character, padded to 8 in a 64-bit process.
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

    private static BatteryReading? ReadOne(string path)
    {
        using var device = OpenDevice(path);
        return ReadFrom(device);
    }

    private static SafeFileHandle OpenDevice(string path)
    {
        // The questions below only read, so read access is asked for first. Some drivers want the write right as well, even to be read.
        var device = CreateFileW(path, GenericRead, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (device.IsInvalid)
        {
            device.Dispose();
            device = CreateFileW(path, GenericRead | GenericWrite, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (device.IsInvalid) { var error = Marshal.GetLastWin32Error(); device.Dispose(); throw new Win32Exception(error); }
        }
        return device;
    }

    private static BatteryReading? ReadFrom(SafeFileHandle device)
    {

        uint wait = 0;
        // A battery slot with no battery in it has no tag; that is not a failure.
        if (!DeviceIoControl(device, IoctlQueryTag, ref wait, sizeof(uint), out var tag, sizeof(uint), out _, IntPtr.Zero) || tag == 0) return null;

        var query = new QueryInformation { Tag = tag, Level = LevelInformation };
        if (!DeviceIoControl(device, IoctlQueryInformation, ref query, Marshal.SizeOf<QueryInformation>(), out var info, Marshal.SizeOf<BatteryInformation>(), out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var chemistry = new string(new[] { (char)info.Chemistry0, (char)info.Chemistry1, (char)info.Chemistry2, (char)info.Chemistry3 }).Trim('\0', ' ');
        var reading = new BatteryReading(
            Text(device, tag, LevelDeviceName), Text(device, tag, LevelManufactureName), ChemistryName(chemistry),
            info.DesignedCapacity == Unknown ? 0 : info.DesignedCapacity,
            info.FullChargedCapacity == Unknown ? 0 : info.FullChargedCapacity,
            info.CycleCount is 0 or Unknown ? null : (int)Math.Min(info.CycleCount, int.MaxValue),
            (info.Capabilities & CapacityRelative) != 0)
        {
            ManufactureDate = ManufactureDate(device, tag)
        };

        // What the battery is doing right now is a bonus: a battery that will not say still has its health.
        var statusWait = new WaitStatus { BatteryTag = tag };
        if (!DeviceIoControl(device, IoctlQueryStatus, ref statusWait, Marshal.SizeOf<WaitStatus>(), out var status, Marshal.SizeOf<BatteryStatus>(), out _, IntPtr.Zero)) return reading;
        return WithStatus(reading, status.PowerState, status.Capacity, status.Voltage, status.Rate);
    }

    private static string ManufactureDate(SafeFileHandle device, uint tag)
    {
        var query = new QueryInformation { Tag = tag, Level = LevelManufactureDate };
        var buffer = new byte[4];
        // BATTERY_MANUFACTURE_DATE: a day, a month and a two-byte year.
        if (!DeviceIoControl(device, IoctlQueryInformation, ref query, Marshal.SizeOf<QueryInformation>(), buffer, buffer.Length, out var returned, IntPtr.Zero) || returned < 4) return "";
        return ManufactureDateText(buffer[0], buffer[1], System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(2)));
    }

    /// <summary>"4 Mar 2023", or "" when the battery's date is not one (many batteries answer with zeros).</summary>
    internal static string ManufactureDateText(byte day, byte month, ushort year)
    {
        if (year is < 2000 or > 2100 || month is < 1 or > 12 || day is < 1 or > 31) return "";
        return day <= DateTime.DaysInMonth(year, month) ? new DateTime(year, month, day).ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture) : "";
    }

    /// <summary>"Charging", "Discharging", "Plugged in" or "Critical". A battery on mains power with nothing to do says only that it is plugged in.</summary>
    internal static string PowerStateName(uint state)
    {
        if ((state & StateCharging) != 0) return "Charging";
        if ((state & StateDischarging) != 0) return (state & StateCritical) != 0 ? "Critical" : "Discharging";
        if ((state & StateCritical) != 0) return "Critical";
        return (state & StatePowerOnline) != 0 ? "Plugged in" : "";
    }

    /// <summary>Windows counts power going in as positive and going out as negative, but some drivers give the size only. The state says which way it is going.</summary>
    internal static int NormalizeRate(int rate, uint state)
    {
        var size = rate == int.MinValue ? 0 : Math.Abs(rate);
        if ((state & StateCharging) != 0) return size;
        if ((state & StateDischarging) != 0) return -size;
        return rate;
    }

    private static string Text(SafeFileHandle device, uint tag, int level)
    {
        var query = new QueryInformation { Tag = tag, Level = level };
        var buffer = new byte[256];
        // Not every battery has a name or a maker, and a refusal here is only a missing detail.
        if (!DeviceIoControl(device, IoctlQueryInformation, ref query, Marshal.SizeOf<QueryInformation>(), buffer, buffer.Length, out var returned, IntPtr.Zero) || returned < 2) return "";
        return System.Text.Encoding.Unicode.GetString(buffer, 0, returned).TrimEnd('\0').Trim();
    }

    /// <summary>The four-letter code a battery reports, in words.</summary>
    internal static string ChemistryName(string code) => code.ToUpperInvariant() switch
    {
        "LION" or "LI-I" => "Lithium-ion",
        "LIP" or "LIPO" or "LI-P" => "Lithium polymer",
        "PBAC" => "Lead acid",
        "NICD" => "Nickel-cadmium",
        "NIMH" => "Nickel-metal hydride",
        "NIZN" => "Nickel-zinc",
        "RAM" => "Rechargeable alkaline",
        "" => "",
        _ => code
    };
}
