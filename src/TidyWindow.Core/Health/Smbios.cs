using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>One memory stick (or soldered memory) as the firmware describes it. Slots with nothing in them are not listed.</summary>
/// <param name="SpeedMts">The speed the module is rated for, in megatransfers a second. 0 when not reported.</param>
/// <param name="ConfiguredMts">The speed it runs at now. 0 when not reported.</param>
/// <param name="VoltageMillivolts">The voltage the module is configured for, in millivolts. 0 when not reported.</param>
public sealed record SmbiosModule(string Slot, string Bank, ulong SizeBytes, string Type, int SpeedMts, int ConfiguredMts, string FormFactor, string Manufacturer, string PartNumber, int VoltageMillivolts = 0);

/// <param name="MaxMhz">The fastest clock the firmware says the processor can run at. 0 when not reported.</param>
public sealed record SmbiosProcessor(string Socket, int MaxMhz, int CurrentMhz);

/// <summary>What the firmware (SMBIOS) says about the PC. Every text is already cleaned of the placeholders makers leave behind; "" means nothing useful was said.</summary>
public sealed record SmbiosData(
    string BiosVendor, string BiosVersion, string BiosDate,
    string SystemManufacturer, string SystemProduct, string SystemFamily,
    string BoardManufacturer, string BoardProduct,
    string Chassis,
    IReadOnlyList<SmbiosProcessor> Processors,
    int MemorySlotCount,
    IReadOnlyList<SmbiosModule> Modules,
    string SystemSerial = "", ulong MaxMemoryBytes = 0, string MemoryErrorCorrection = "")
{
    public static SmbiosData Empty { get; } = new("", "", "", "", "", "", "", "", "", [], 0, []);

    public bool IsEmpty => this == Empty || (BiosVendor.Length == 0 && SystemProduct.Length == 0 && BoardProduct.Length == 0 && Modules.Count == 0 && Processors.Count == 0);
}

/// <summary>
/// Reads the SMBIOS tables Windows keeps from the firmware (the same ones <c>wmic</c> and Task Manager read), without WMI and without a driver.
/// Offsets are from the DMTF SMBIOS reference specification, version 3.x.
/// </summary>
public static class SmbiosParser
{
    private const uint RawSmbios = 0x52534D42; // 'RSMB'

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint signature, uint tableId, byte[]? buffer, uint size);

    /// <summary>The firmware tables of this PC. Empty when Windows will not hand them over.</summary>
    public static SmbiosData ReadSystem()
    {
        if (!OperatingSystem.IsWindows()) return SmbiosData.Empty;
        try
        {
            var size = GetSystemFirmwareTable(RawSmbios, 0, null, 0);
            if (size == 0 || size > 16 * 1024 * 1024) return SmbiosData.Empty;
            var buffer = new byte[size];
            var written = GetSystemFirmwareTable(RawSmbios, 0, buffer, size);
            return written == 0 ? SmbiosData.Empty : ParseRaw(buffer.AsSpan(0, (int)Math.Min(written, size)));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException or OverflowException) { return SmbiosData.Empty; }
    }

    /// <summary>Parses what <c>GetSystemFirmwareTable('RSMB')</c> returns: an 8-byte header (the table's length is the DWORD at offset 4), then the tables.</summary>
    public static SmbiosData ParseRaw(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 8) return SmbiosData.Empty;
        var declared = BinaryPrimitives.ReadUInt32LittleEndian(raw[4..]);
        var length = (int)Math.Min(declared, (uint)(raw.Length - 8));
        return Parse(raw.Slice(8, length));
    }

    /// <summary>Parses the structure table itself. A table cut short, or one that lies about its sizes, gives what could be read before the damage.</summary>
    public static SmbiosData Parse(ReadOnlySpan<byte> table)
    {
        string biosVendor = "", biosVersion = "", biosDate = "", sysMaker = "", sysProduct = "", sysFamily = "", boardMaker = "", boardProduct = "", chassis = "", sysSerial = "", ecc = "";
        ulong maxMemory = 0;
        var processors = new List<SmbiosProcessor>();
        var modules = new List<SmbiosModule>();
        var arraySlots = 0;
        var memoryDevices = 0;

        var position = 0;
        while (position + 4 <= table.Length)
        {
            var type = table[position];
            var length = table[position + 1];
            // A structure shorter than its own header, or running past the end, means the rest cannot be trusted.
            if (length < 4 || position + length > table.Length) break;
            var formatted = table.Slice(position, length);

            var stringsStart = position + length;
            var end = stringsStart;
            while (end + 1 < table.Length && (table[end] != 0 || table[end + 1] != 0)) end++;
            var terminated = end + 1 < table.Length;
            var strings = table[stringsStart..(terminated ? end : table.Length)];
            var next = terminated ? end + 2 : table.Length;

            switch (type)
            {
                case 0 when biosVendor.Length == 0:
                    biosVendor = Text(strings, U8(formatted, 4));
                    biosVersion = Text(strings, U8(formatted, 5));
                    biosDate = Text(strings, U8(formatted, 8));
                    break;
                case 1 when sysProduct.Length == 0 && sysMaker.Length == 0:
                    sysMaker = Text(strings, U8(formatted, 4));
                    sysProduct = Text(strings, U8(formatted, 5));
                    sysFamily = Text(strings, U8(formatted, 0x1A));
                    sysSerial = Text(strings, U8(formatted, 0x07));
                    break;
                case 2 when boardProduct.Length == 0 && boardMaker.Length == 0:
                    boardMaker = Text(strings, U8(formatted, 4));
                    boardProduct = Text(strings, U8(formatted, 5));
                    break;
                case 3 when chassis.Length == 0:
                    chassis = ChassisName((byte)(U8(formatted, 5) & 0x7F));
                    break;
                case 4:
                    // Bit 6 of the status says the socket has a processor in it. A short structure does not say, so it is taken as populated.
                    if (length < 0x19 || (formatted[0x18] & 0x40) != 0)
                        processors.Add(new(Text(strings, U8(formatted, 4)), U16(formatted, 0x14), U16(formatted, 0x16)));
                    break;
                case 16:
                    // Use 4 to 7 are video, flash, non-volatile and cache memory, not the memory in the slots.
                    if (U8(formatted, 5) is < 4 or > 7)
                    {
                        arraySlots += U16(formatted, 0x0D);
                        if (ecc.Length == 0) ecc = ErrorCorrectionName(U8(formatted, 0x06));
                        maxMemory += MaximumCapacity(formatted);
                    }
                    break;
                case 17:
                    memoryDevices++;
                    if (Module(formatted, strings) is { } module) modules.Add(module);
                    break;
            }
            if (type == 127) break;
            position = next;
        }

        return new(biosVendor, biosVersion, biosDate, sysMaker, sysProduct, sysFamily, boardMaker, boardProduct, chassis, processors, Math.Max(arraySlots, memoryDevices), modules, sysSerial, maxMemory, ecc);
    }

    /// <summary>The most memory the array can hold: a size in kilobytes, or 0x80000000 to say the real (8-byte) size is further along.</summary>
    private static ulong MaximumCapacity(ReadOnlySpan<byte> f)
    {
        var kilobytes = U32(f, 0x07);
        if (kilobytes == 0x80000000) return f.Length >= 0x17 ? BinaryPrimitives.ReadUInt64LittleEndian(f[0x0F..]) : 0;
        return (ulong)kilobytes * 1024;
    }

    internal static string ErrorCorrectionName(int code) => code switch
    {
        3 => "None",
        4 => "Parity",
        5 => "Single-bit ECC",
        6 => "Multi-bit ECC",
        7 => "CRC",
        _ => ""
    };

    private static SmbiosModule? Module(ReadOnlySpan<byte> f, ReadOnlySpan<byte> strings)
    {
        var raw = U16(f, 0x0C);
        // 0: nothing in the slot. 0xFFFF: the firmware does not know. Neither is a module to show.
        if (raw is 0 or 0xFFFF) return null;
        ulong size;
        if (raw == 0x7FFF) size = (U32(f, 0x1C) & 0x7FFFFFFFUL) * 1024 * 1024;
        else size = (raw & 0x8000) != 0 ? (ulong)(raw & 0x7FFF) * 1024 : (ulong)raw * 1024 * 1024;
        if (size == 0) return null;

        var speed = U16(f, 0x15);
        var configured = U16(f, 0x20);
        var speedMts = speed == 0xFFFF ? Clamp(U32(f, 0x54)) : speed;
        var configuredMts = configured == 0xFFFF ? Clamp(U32(f, 0x58)) : configured;
        return new(Text(strings, U8(f, 0x10)), Text(strings, U8(f, 0x11)), size, MemoryTypeName(U8(f, 0x12)), speedMts, configuredMts,
            FormFactorName(U8(f, 0x0E)), Text(strings, U8(f, 0x17)), Text(strings, U8(f, 0x1A)), U16(f, 0x26));
    }

    private static int Clamp(uint value) => (int)Math.Min(value, int.MaxValue);

    // ---- Reading a structure safely: a field past the end of a short structure is simply 0 ----

    private static byte U8(ReadOnlySpan<byte> f, int offset) => offset < f.Length ? f[offset] : (byte)0;
    private static int U16(ReadOnlySpan<byte> f, int offset) => offset + 2 <= f.Length ? BinaryPrimitives.ReadUInt16LittleEndian(f[offset..]) : 0;
    private static uint U32(ReadOnlySpan<byte> f, int offset) => offset + 4 <= f.Length ? BinaryPrimitives.ReadUInt32LittleEndian(f[offset..]) : 0;

    /// <summary>One of the structure's strings, by its 1-based number. "" for number 0, a number with no string, or a placeholder.</summary>
    private static string Text(ReadOnlySpan<byte> strings, int number)
    {
        if (number <= 0) return "";
        var index = 0;
        var start = 0;
        for (var i = 0; i < strings.Length; i++)
        {
            if (strings[i] != 0) continue;
            index++;
            if (index == number) return HealthFormat.Clean(Encoding.Latin1.GetString(strings[start..i]));
            start = i + 1;
        }
        // The last string may have lost its terminator when the table was cut short.
        return index + 1 == number && start < strings.Length ? HealthFormat.Clean(Encoding.Latin1.GetString(strings[start..])) : "";
    }

    internal static string MemoryTypeName(int code) => code switch
    {
        0x12 => "DDR",
        0x13 => "DDR",
        0x14 => "DDR2",
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x20 => "HBM",
        0x21 => "HBM2",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        0x24 => "HBM3",
        _ => ""
    };

    internal static string FormFactorName(int code) => code switch
    {
        0x09 => "DIMM",
        0x0D => "SODIMM",
        0x0C => "RIMM",
        0x0E => "SRIMM",
        0x0F => "FB-DIMM",
        0x03 => "SIMM",
        // Memory soldered to the board: a row of chips, a chip or a bare die.
        0x05 or 0x0B or 0x10 => "Soldered",
        _ => ""
    };

    /// <summary>The kind of case the firmware says the PC is in, in plain words. "" when it only says "other" or "unknown".</summary>
    internal static string ChassisName(int code) => code switch
    {
        0x03 or 0x04 or 0x05 or 0x06 or 0x07 or 0x0F or 0x10 or 0x18 => "Desktop",
        0x08 or 0x09 or 0x0A or 0x0E => "Laptop",
        0x0B => "Handheld",
        0x0D => "All-in-one",
        0x1E => "Tablet",
        0x1F or 0x20 => "2-in-1 laptop",
        0x23 or 0x24 => "Mini PC",
        0x21 or 0x22 => "Embedded PC",
        0x11 or 0x17 or 0x19 or 0x1C or 0x1D or 0x1A or 0x1B or 0x16 => "Server",
        0x0C => "Docking station",
        _ => ""
    };
}
