using System.Buffers.Binary;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Tests;

/// <summary>Builds the firmware tables Windows hands over, byte by byte, so the parser is tested without any particular PC.</summary>
internal static class SmbiosBuilder
{
    /// <summary>One structure: its formatted part (type, length, handle, then whatever <paramref name="fill"/> writes), then its strings, then the two nulls that end it.</summary>
    public static byte[] Structure(byte type, int length, Action<byte[]>? fill = null, params string[] strings)
    {
        var data = new byte[length];
        data[0] = type;
        data[1] = (byte)length;
        fill?.Invoke(data);
        var all = new List<byte>(data);
        if (strings.Length == 0) all.AddRange([0, 0]);
        else
        {
            foreach (var text in strings) { all.AddRange(Encoding.ASCII.GetBytes(text)); all.Add(0); }
            all.Add(0);
        }
        return [.. all];
    }

    public static void U16(byte[] data, int offset, int value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), (ushort)value);
    public static void U32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);

    public static byte[] Table(params byte[][] structures) => [.. structures.SelectMany(x => x), .. Structure(127, 4)];

    /// <summary>The 8-byte header GetSystemFirmwareTable puts in front: call method, version, DMI revision, and the table's length.</summary>
    public static byte[] Raw(byte[] table)
    {
        var raw = new byte[8 + table.Length];
        raw[1] = 3;
        U32(raw, 4, (uint)table.Length);
        table.CopyTo(raw, 8);
        return raw;
    }

    public static byte[] Bios(string vendor = "American Megatrends", string version = "F.40", string date = "03/14/2024") =>
        Structure(0, 0x18, d => { d[4] = 1; d[5] = 2; d[8] = 3; }, vendor, version, date);

    public static byte[] System(string maker = "Dell Inc.", string product = "XPS 15 9530", string family = "XPS") =>
        Structure(1, 0x1B, d => { d[4] = 1; d[5] = 2; d[0x1A] = 3; }, maker, product, family);

    public static byte[] Board(string maker = "Dell Inc.", string product = "0KRC4W") => Structure(2, 0x08, d => { d[4] = 1; d[5] = 2; }, maker, product);

    public static byte[] Chassis(byte type) => Structure(3, 0x09, d => d[5] = type, "Dell Inc.");

    public static byte[] MemoryArray(int devices, byte use = 3) => Structure(16, 0x17, d => { d[5] = use; U16(d, 0x0D, devices); });

    /// <param name="size">The raw Size word: 0 empty, 0xFFFF unknown, 0x7FFF for the extended size.</param>
    public static byte[] MemoryDevice(int size, byte type = 0x1A, int speed = 3200, int configured = 3200, byte form = 9, string slot = "DIMM A1", string bank = "BANK 0",
        string maker = "Samsung", string part = "M471A4G43AB1", uint extendedSize = 0, uint extendedSpeed = 0, uint extendedConfigured = 0) =>
        Structure(17, 0x5C, d =>
        {
            U16(d, 0x0C, size); d[0x0E] = form; d[0x10] = 1; d[0x11] = 2; d[0x12] = type; U16(d, 0x15, speed); d[0x17] = 3; d[0x1A] = 4; U16(d, 0x20, configured);
            U32(d, 0x1C, extendedSize); U32(d, 0x54, extendedSpeed); U32(d, 0x58, extendedConfigured);
        }, slot, bank, maker, part);

    public static byte[] Processor(string socket = "U3E1", int max = 4900, int current = 2400, byte status = 0x41) =>
        Structure(4, 0x30, d => { d[4] = 1; U16(d, 0x14, max); U16(d, 0x16, current); d[0x18] = status; }, socket);
}

public sealed class SmbiosParserTests
{
    [Fact]
    public void ReadsBiosSystemBoardAndChassis()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.Bios(), SmbiosBuilder.System(), SmbiosBuilder.Board(), SmbiosBuilder.Chassis(0x0A)));
        Assert.Equal("American Megatrends", data.BiosVendor);
        Assert.Equal("F.40", data.BiosVersion);
        Assert.Equal("03/14/2024", data.BiosDate);
        Assert.Equal("Dell Inc.", data.SystemManufacturer);
        Assert.Equal("XPS 15 9530", data.SystemProduct);
        Assert.Equal("XPS", data.SystemFamily);
        Assert.Equal("0KRC4W", data.BoardProduct);
        Assert.Equal("Laptop", data.Chassis);
    }

    [Theory]
    [InlineData(0x03, "Desktop")]
    [InlineData(0x07, "Desktop")]
    [InlineData(0x08, "Laptop")]
    [InlineData(0x09, "Laptop")]
    [InlineData(0x0D, "All-in-one")]
    [InlineData(0x1E, "Tablet")]
    [InlineData(0x1F, "2-in-1 laptop")]
    [InlineData(0x23, "Mini PC")]
    [InlineData(0x17, "Server")]
    [InlineData(0x01, "")]
    [InlineData(0x02, "")]
    public void ChassisTypesAreSaidInPlainWords(int code, string expected) => Assert.Equal(expected, SmbiosParser.ChassisName(code));

    [Fact]
    public void ChassisLockBitIsIgnored() =>
        Assert.Equal("Laptop", SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.Chassis(0x89))).Chassis);

    [Fact]
    public void PlaceholdersMakersLeaveBehindAreLeftOut()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(
            SmbiosBuilder.System("To Be Filled By O.E.M.", "System Product Name", "Default string"),
            SmbiosBuilder.Board("System manufacturer", "None"),
            SmbiosBuilder.Bios("Unknown", "00000000", "N/A")));
        Assert.Equal("", data.SystemManufacturer);
        Assert.Equal("", data.SystemProduct);
        Assert.Equal("", data.SystemFamily);
        Assert.Equal("", data.BoardManufacturer);
        Assert.Equal("", data.BoardProduct);
        Assert.Equal("", data.BiosVendor);
        Assert.Equal("", data.BiosVersion);
        Assert.Equal("", data.BiosDate);
    }

    [Fact]
    public void ReadsADdr4Stick()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.MemoryArray(4), SmbiosBuilder.MemoryDevice(16384)));
        var module = Assert.Single(data.Modules);
        Assert.Equal(16UL * 1024 * 1024 * 1024, module.SizeBytes);
        Assert.Equal("DDR4", module.Type);
        Assert.Equal(3200, module.SpeedMts);
        Assert.Equal(3200, module.ConfiguredMts);
        Assert.Equal("DIMM", module.FormFactor);
        Assert.Equal("DIMM A1", module.Slot);
        Assert.Equal("BANK 0", module.Bank);
        Assert.Equal("Samsung", module.Manufacturer);
        Assert.Equal("M471A4G43AB1", module.PartNumber);
        Assert.Equal(4, data.MemorySlotCount);
    }

    [Fact]
    public void ReadsADdr5SodimmWithTheExtendedSizeAndSpeed()
    {
        // 0x7FFF says "the size is in the extended field", and 0xFFFF in both speeds says the same for them.
        var stick = SmbiosBuilder.MemoryDevice(0x7FFF, type: 0x22, speed: 0xFFFF, configured: 0xFFFF, form: 0x0D, extendedSize: 65536, extendedSpeed: 6400, extendedConfigured: 5600);
        var module = Assert.Single(SmbiosParser.Parse(SmbiosBuilder.Table(stick)).Modules);
        Assert.Equal(64UL * 1024 * 1024 * 1024, module.SizeBytes);
        Assert.Equal("DDR5", module.Type);
        Assert.Equal(6400, module.SpeedMts);
        Assert.Equal(5600, module.ConfiguredMts);
        Assert.Equal("SODIMM", module.FormFactor);
    }

    [Theory]
    [InlineData(0x1A, "DDR4")]
    [InlineData(0x18, "DDR3")]
    [InlineData(0x22, "DDR5")]
    [InlineData(0x1D, "LPDDR3")]
    [InlineData(0x1E, "LPDDR4")]
    [InlineData(0x23, "LPDDR5")]
    [InlineData(0x02, "")]
    public void MemoryTypesAreNamed(int code, string expected) => Assert.Equal(expected, SmbiosParser.MemoryTypeName(code));

    [Fact]
    public void ASizeWithBitFifteenSetIsInKilobytes()
    {
        var module = Assert.Single(SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.MemoryDevice(0x8000 | 512))).Modules);
        Assert.Equal(512UL * 1024, module.SizeBytes);
    }

    [Fact]
    public void SolderedMemoryIsSaidSoldered() =>
        Assert.Equal("Soldered", Assert.Single(SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.MemoryDevice(8192, type: 0x23, form: 0x0B))).Modules).FormFactor);

    [Fact]
    public void EmptyAndUnknownSlotsAreNotModulesButStillCountAsSlots()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(
            SmbiosBuilder.MemoryArray(4), SmbiosBuilder.MemoryDevice(8192), SmbiosBuilder.MemoryDevice(0, slot: "DIMM A2"), SmbiosBuilder.MemoryDevice(0xFFFF, slot: "DIMM B1"), SmbiosBuilder.MemoryDevice(0, slot: "DIMM B2")));
        Assert.Single(data.Modules);
        Assert.Equal(4, data.MemorySlotCount);
    }

    [Fact]
    public void WithoutAMemoryArrayTheSlotsAreCountedFromTheDevices() =>
        Assert.Equal(3, SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.MemoryDevice(8192), SmbiosBuilder.MemoryDevice(0), SmbiosBuilder.MemoryDevice(0))).MemorySlotCount);

    [Fact]
    public void FlashAndCacheMemoryArraysAreNotSlots() =>
        Assert.Equal(0, SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.MemoryArray(1, use: 5), SmbiosBuilder.MemoryArray(2, use: 7))).MemorySlotCount);

    [Fact]
    public void ReadsAPopulatedProcessorAndSkipsAnEmptySocket()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.Processor(), SmbiosBuilder.Processor(socket: "U3E2", status: 0x00)));
        var cpu = Assert.Single(data.Processors);
        Assert.Equal("U3E1", cpu.Socket);
        Assert.Equal(4900, cpu.MaxMhz);
        Assert.Equal(2400, cpu.CurrentMhz);
    }

    [Fact]
    public void TheRawFirmwareTableHeaderIsSkipped()
    {
        var raw = SmbiosBuilder.Raw(SmbiosBuilder.Table(SmbiosBuilder.System()));
        Assert.Equal("XPS 15 9530", SmbiosParser.ParseRaw(raw).SystemProduct);
    }

    [Fact]
    public void ALengthLargerThanTheBufferIsCutToTheBuffer()
    {
        var raw = SmbiosBuilder.Raw(SmbiosBuilder.Table(SmbiosBuilder.System()));
        SmbiosBuilder.U32(raw, 4, 0x7FFFFFFF);
        Assert.Equal("XPS 15 9530", SmbiosParser.ParseRaw(raw).SystemProduct);
    }

    [Fact]
    public void NothingGivesEmptyData()
    {
        Assert.True(SmbiosParser.ParseRaw([]).IsEmpty);
        Assert.True(SmbiosParser.ParseRaw(new byte[5]).IsEmpty);
        Assert.True(SmbiosParser.Parse([]).IsEmpty);
    }

    [Fact]
    public void ATableCutAtAnyPointNeverThrows()
    {
        var table = SmbiosBuilder.Table(SmbiosBuilder.Bios(), SmbiosBuilder.System(), SmbiosBuilder.Board(), SmbiosBuilder.Chassis(9), SmbiosBuilder.Processor(),
            SmbiosBuilder.MemoryArray(2), SmbiosBuilder.MemoryDevice(0x7FFF, extendedSize: 32768), SmbiosBuilder.MemoryDevice(0));
        for (var length = 0; length <= table.Length; length++) SmbiosParser.Parse(table.AsSpan(0, length));
    }

    [Fact]
    public void AStringRunningToTheEndOfATruncatedTableIsStillRead()
    {
        // The table ends in the middle of the strings: no terminating nulls at all.
        var table = SmbiosBuilder.System();
        var cut = table[..^2];
        Assert.Equal("XPS 15 9530", SmbiosParser.Parse(cut).SystemProduct);
    }

    [Fact]
    public void AStringNumberPastTheStringsGivesNothing()
    {
        var table = SmbiosBuilder.Structure(1, 0x1B, d => { d[4] = 1; d[5] = 9; d[0x1A] = 0; }, "Dell Inc.");
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(table));
        Assert.Equal("Dell Inc.", data.SystemManufacturer);
        Assert.Equal("", data.SystemProduct);
    }

    [Fact]
    public void AStructureShorterThanItsHeaderStopsTheParse()
    {
        var bad = new byte[] { 1, 2, 0, 0, 0, 0 };
        Assert.True(SmbiosParser.Parse(bad).IsEmpty);
    }

    [Fact]
    public void AShortMemoryDeviceDoesNotReadPastItsEnd()
    {
        // A version 2.x device is 0x15 bytes: no configured speed, no extended fields. Those read as "not reported", not as junk.
        var shortDevice = SmbiosBuilder.Structure(17, 0x15, d => { SmbiosBuilder.U16(d, 0x0C, 8192); d[0x12] = 0x1A; SmbiosBuilder.U16(d, 0x10, 0); }, "A1");
        var module = Assert.Single(SmbiosParser.Parse(SmbiosBuilder.Table(shortDevice)).Modules);
        Assert.Equal(0, module.ConfiguredMts);
        Assert.Equal(0, module.SpeedMts);
    }
}
