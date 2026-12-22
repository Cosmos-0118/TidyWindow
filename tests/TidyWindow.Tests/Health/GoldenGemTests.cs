using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace TidyWindow.Tests;

internal static class Gems
{
    public static string? Fact(HealthSection section, string label) =>
        section.Groups.SelectMany(g => g.Facts).FirstOrDefault(f => f.Label == label)?.Value;

    public static string? Fact(HealthFactGroup group, string label) => group.Facts.FirstOrDefault(f => f.Label == label)?.Value;

    public static bool Has(HealthSection section, string label) => Fact(section, label) is not null;

    public const ulong Gb = 1024UL * 1024 * 1024, Mb = 1024UL * 1024;
}

[SupportedOSPlatform("windows")]
public sealed class SystemGemTests
{
    private static byte[] SystemWithSerial(string serial) =>
        SmbiosBuilder.Structure(1, 0x1B, d => { d[4] = 1; d[5] = 2; d[7] = 3; d[0x1A] = 4; }, "Dell Inc.", "XPS 15 9530", serial, "XPS");

    [Fact]
    public void TheSystemSerialNumberIsRead()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(SystemWithSerial("ABC1234")));
        Assert.Equal("ABC1234", data.SystemSerial);
        Assert.Equal("XPS 15 9530", data.SystemProduct);
        Assert.Equal("XPS", data.SystemFamily);
    }

    [Theory]
    [InlineData("To Be Filled By O.E.M.")]
    [InlineData("System Serial Number")]
    [InlineData("Default string")]
    [InlineData("0000000000")]
    [InlineData("None")]
    public void PlaceholderSerialsAreLeftOut(string serial) =>
        Assert.Equal("", SmbiosParser.Parse(SmbiosBuilder.Table(SystemWithSerial(serial))).SystemSerial);

    [Fact]
    public void ASystemStructureWithoutASerialGivesNone() =>
        Assert.Equal("", SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.System())).SystemSerial);

    [Fact]
    public void TheSerialNumberIsShownUnderThisPcInMonospace()
    {
        var card = HealthSections.System(SystemSummaryTests.Summary() with { SerialNumber = "ABC1234" });
        Assert.Equal("ABC1234", Gems.Fact(card.Groups.First(x => x.Title == "This PC"), "Serial number"));
        Assert.True(new HealthFact("Serial number", "x", true).IsCode);
        Assert.True(new HealthFact("Microcode", "x", true).IsCode);
        Assert.False(Gems.Has(HealthSections.System(SystemSummaryTests.Summary()), "Serial number"));
    }

    [Theory]
    [InlineData(0, ActivationState.Activated)]
    [InlineData(1, ActivationState.NotActivated)]
    [InlineData(2, ActivationState.Tampered)]
    [InlineData(3, ActivationState.Offline)]
    [InlineData(4, ActivationState.Unavailable)]
    [InlineData(-1, ActivationState.Unavailable)]
    public void ActivationIsMappedFromTheGenuineState(int state, ActivationState expected) => Assert.Equal(expected, SystemSummaryReader.ActivationFor(state));

    [Fact]
    public void ActivationIsSaidInPlainWordsAndOmittedWhenUnknown()
    {
        string? Text(ActivationState state) => Gems.Fact(HealthSections.System(SystemSummaryTests.Summary() with { Activation = state }), "Activation");
        Assert.Equal("Activated", Text(ActivationState.Activated));
        Assert.Equal("Not activated", Text(ActivationState.NotActivated));
        Assert.Equal("Tampered", Text(ActivationState.Tampered));
        Assert.Equal("Offline (could not verify)", Text(ActivationState.Offline));
        Assert.Null(Text(ActivationState.Unavailable));
    }

    [Fact]
    public void TheInstallDateIsSecondsSince1970InLocalTime()
    {
        const int seconds = 1_700_000_000;
        var expected = DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        Assert.Equal(expected, SystemSummaryReader.InstallDate(seconds));
        Assert.Equal(expected, SystemSummaryReader.InstallDate(unchecked((int)(uint)seconds)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(86_400)]
    [InlineData("not a number")]
    public void ANonsenseInstallDateIsLeftOut(object? value) => Assert.Equal("", SystemSummaryReader.InstallDate(value));

    [Fact]
    public void AnInstallDateInTheFutureIsLeftOut() => Assert.Equal("", SystemSummaryReader.InstallDate((int)DateTimeOffset.UtcNow.AddYears(3).ToUnixTimeSeconds()));

    [Fact]
    public void TheWindowsGroupShowsInstallDatePowerPlanAndFastStartup()
    {
        var card = HealthSections.System(SystemSummaryTests.Summary() with { InstalledOn = "4 Mar 2025", FastStartup = false, PowerPlan = "Balanced" });
        Assert.Equal("4 Mar 2025", Gems.Fact(card, "Installed"));
        Assert.Equal("Off", Gems.Fact(card, "Fast Startup"));
        Assert.Equal("Balanced", Gems.Fact(card, "Power plan"));
        Assert.Equal("", card.Note);
    }

    [Fact]
    public void FastStartupOnGetsACalmNoteAboutUptime()
    {
        var card = HealthSections.System(SystemSummaryTests.Summary() with { FastStartup = true });
        Assert.Equal("On", Gems.Fact(card, "Fast Startup"));
        Assert.Contains("Restart", card.Note);
        Assert.Contains("uptime", card.Note);
    }

    [Fact]
    public void UnknownFastStartupAndPowerPlanAreOmitted()
    {
        var card = HealthSections.System(SystemSummaryTests.Summary());
        Assert.False(Gems.Has(card, "Fast Startup"));
        Assert.False(Gems.Has(card, "Power plan"));
        Assert.False(Gems.Has(card, "Installed"));
        Assert.Equal("", card.Note);
    }

    [Fact]
    public void RestartPendingIsShownOnlyWhenTrue()
    {
        Assert.False(Gems.Has(HealthSections.System(SystemSummaryTests.Summary()), "Restart pending"));
        Assert.Equal("Yes (Windows Update)", Gems.Fact(HealthSections.System(SystemSummaryTests.Summary() with { RestartPending = true }), "Restart pending"));
    }

    [Theory]
    [InlineData(0x0u, false, false)]
    [InlineData(0x1u, false, false)]
    [InlineData(0x401u, true, false)]
    [InlineData(0x2u, false, true)]
    [InlineData(0x1403u, true, true)]
    public void MemoryIntegrityAndTestSigningComeFromTheCodeIntegrityOptions(uint options, bool memoryIntegrity, bool testSigning)
    {
        var (actualMemoryIntegrity, actualTestSigning) = SystemSummaryReader.CodeIntegrityFlags(options);
        Assert.Equal(memoryIntegrity, actualMemoryIntegrity);
        Assert.Equal(testSigning, actualTestSigning);
    }

    [Fact]
    public void MemoryIntegrityAndTestSigningAreShownUnderSecurity()
    {
        var on = HealthSections.System(SystemSummaryTests.Summary() with { MemoryIntegrity = true, TestSigning = true });
        Assert.Equal("On", Gems.Fact(on, "Memory integrity"));
        Assert.Equal("On", Gems.Fact(on, "Test signing"));
        var off = HealthSections.System(SystemSummaryTests.Summary() with { MemoryIntegrity = false });
        Assert.Equal("Off", Gems.Fact(off, "Memory integrity"));
        Assert.False(Gems.Has(off, "Test signing"));
        Assert.False(Gems.Has(HealthSections.System(SystemSummaryTests.Summary()), "Memory integrity"));
    }

    [Fact]
    public void NoneOfTheNewFieldsChangeTheSecurityVerdictOrChips()
    {
        var plain = SystemSummaryTests.Summary();
        var gems = plain with { MemoryIntegrity = false, TestSigning = true, RestartPending = true, FastStartup = true, Activation = ActivationState.NotActivated };
        Assert.True(gems.IsSecure);
        Assert.False(gems.NeedsAttention);
        Assert.Equal(HealthSections.Security(plain), HealthSections.Security(gems));
        var card = HealthSections.System(gems);
        Assert.Equal(HealthTone.Good, card.Tone);
        Assert.Equal("Secure", card.Status);
    }
}

[SupportedOSPlatform("windows")]
public sealed class CpuGemTests
{
    [Fact]
    public void AnAmdFourByteRevisionIsALittleEndianNumber() => Assert.Equal("0xB40403B", CpuInfoReader.ParseMicrocode([0x3B, 0x40, 0x40, 0x0B]));

    [Fact]
    public void AnIntelEightByteRevisionLivesInTheSecondHalf() =>
        Assert.Equal("0x12B", CpuInfoReader.ParseMicrocode([0, 0, 0, 0, 0x2B, 0x01, 0, 0]));

    [Fact]
    public void AnEightByteRevisionWithAnEmptySecondHalfUsesTheFirst() =>
        Assert.Equal("0xF4", CpuInfoReader.ParseMicrocode([0xF4, 0, 0, 0, 0, 0, 0, 0]));

    [Fact]
    public void ARevisionOfZeroOrAnOddLengthSaysNothing()
    {
        Assert.Equal("", CpuInfoReader.ParseMicrocode([0, 0, 0, 0]));
        Assert.Equal("", CpuInfoReader.ParseMicrocode(new byte[8]));
        Assert.Equal("", CpuInfoReader.ParseMicrocode([1, 2, 3]));
        Assert.Equal("", CpuInfoReader.ParseMicrocode([]));
        Assert.Equal("", CpuInfoReader.ParseMicrocode(new byte[16]));
    }

    [Fact]
    public void X86SetsAreStrongestFirstAndAvxIsNotRepeatedUnderAvx2()
    {
        Assert.Equal(["AVX-512", "AVX2", "FMA", "SSE4.2", "AES-NI"], CpuInfoReader.X86Names(true, true, true, true, true, true));
        Assert.Equal(["AVX", "SSE4.2"], CpuInfoReader.X86Names(false, false, true, false, true, false));
        Assert.Empty(CpuInfoReader.X86Names(false, false, false, false, false, false));
    }

    [Fact]
    public void ArmSetsAreNamedInOrder() =>
        Assert.Equal(["NEON", "AES", "SHA-256", "CRC32", "DotProd"], CpuInfoReader.ArmNames(true, true, true, true, true));

    private static CpuInfo Cpu(int packages = 1) =>
        new("Intel(R) Core(TM) i7-13700H", "GenuineIntel", "x64", new CpuTopology(14, 20, 6, 8, 0, 0, 0, packages), 2400, 5000, "", true)
        {
            InstructionSets = ["AVX2", "FMA", "AES-NI"],
            Microcode = "0x4121"
        };

    [Fact]
    public void TheCardShowsInstructionSetsAndMicrocode()
    {
        var card = HealthSections.Processor(Cpu());
        Assert.Equal("AVX2, FMA, AES-NI", Gems.Fact(card, "Instruction sets"));
        Assert.Equal("0x4121", Gems.Fact(card, "Microcode"));
        Assert.False(Gems.Has(card, "Sockets"));
    }

    [Fact]
    public void ACardWithoutThemOmitsThemAndDoesNotChangeTheTone()
    {
        var card = HealthSections.Processor(Cpu() with { InstructionSets = [], Microcode = "" });
        Assert.False(Gems.Has(card, "Instruction sets"));
        Assert.False(Gems.Has(card, "Microcode"));
        Assert.Equal(HealthTone.Neutral, card.Tone);
    }

    [Fact]
    public void SocketsAreShownOnlyForAMultiSocketMachine()
    {
        Assert.Equal("2", Gems.Fact(HealthSections.Processor(Cpu(2)), "Sockets"));
        Assert.False(Gems.Has(HealthSections.Processor(Cpu(1)), "Sockets"));
    }
}

public sealed class MemoryGemTests
{
    private static SmbiosModule Stick(ulong gb = 16, int rated = 6400, int configured = 4800, int millivolts = 0) =>
        new("DIMM", "BANK 0", gb * Gems.Gb, "DDR5", rated, configured, "SODIMM", "Samsung", "M425", millivolts);

    private static MemoryInfo Memory(ulong installedBytes, ulong usableBytes, ulong commitTotal = 0, ulong commitAvailable = 0, SmbiosData? smbios = null, SmbiosModule[]? sticks = null) =>
        MemoryInfo.Build(usableBytes, usableBytes / 2, 50, installedBytes / 1024, (smbios ?? SmbiosData.Empty) with { Modules = sticks ?? [], MemorySlotCount = 2 }, commitTotal, commitAvailable);

    private static byte[] MemArray(uint kilobytes, byte ecc, byte use = 3, ulong extended = 0) =>
        SmbiosBuilder.Structure(16, 0x17, d =>
        {
            d[5] = use; d[6] = ecc; SmbiosBuilder.U32(d, 7, kilobytes); SmbiosBuilder.U16(d, 0x0D, 2);
            BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(0x0F), extended);
        });

    [Fact]
    public void TheMaximumCapacityIsInKilobytes()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(MemArray(64 * 1024 * 1024, 3)));
        Assert.Equal(64 * Gems.Gb, data.MaxMemoryBytes);
        Assert.Equal("None", data.MemoryErrorCorrection);
    }

    [Fact]
    public void AMaximumOf0x80000000MeansTheExtendedEightByteField()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(MemArray(0x80000000, 6, extended: 4096 * Gems.Gb)));
        Assert.Equal(4096 * Gems.Gb, data.MaxMemoryBytes);
        Assert.Equal("Multi-bit ECC", data.MemoryErrorCorrection);
    }

    [Fact]
    public void MaximumCapacitiesAreSummedAcrossArraysButFlashAndCacheAreNotCounted()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(MemArray(32 * 1024 * 1024, 5), MemArray(32 * 1024 * 1024, 5), MemArray(8 * 1024 * 1024, 5, use: 5)));
        Assert.Equal(64 * Gems.Gb, data.MaxMemoryBytes);
        Assert.Equal("Single-bit ECC", data.MemoryErrorCorrection);
    }

    [Theory]
    [InlineData(3, "None")]
    [InlineData(4, "Parity")]
    [InlineData(5, "Single-bit ECC")]
    [InlineData(6, "Multi-bit ECC")]
    [InlineData(7, "CRC")]
    [InlineData(1, "")]
    [InlineData(2, "")]
    [InlineData(8, "")]
    public void ErrorCorrectionIsNamed(int code, string expected) => Assert.Equal(expected, SmbiosParser.ErrorCorrectionName(code));

    [Fact]
    public void AnOldShortMemoryArrayGivesNoMaximumAndDoesNotThrow()
    {
        var data = SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.Structure(16, 0x0F, d => d[5] = 3)));
        Assert.Equal(0UL, data.MaxMemoryBytes);
        Assert.Equal("", data.MemoryErrorCorrection);
    }

    [Fact]
    public void TheConfiguredVoltageIsReadFromTheMemoryDevice()
    {
        var stick = SmbiosBuilder.MemoryDevice(16384);
        SmbiosBuilder.U16(stick, 0x26, 1350);
        Assert.Equal(1350, Assert.Single(SmbiosParser.Parse(SmbiosBuilder.Table(stick)).Modules).VoltageMillivolts);
        Assert.Equal(0, Assert.Single(SmbiosParser.Parse(SmbiosBuilder.Table(SmbiosBuilder.MemoryDevice(16384))).Modules).VoltageMillivolts);
    }

    [Theory]
    [InlineData(1200, "1.2 V")]
    [InlineData(1350, "1.35 V")]
    [InlineData(1100, "1.1 V")]
    public void TheVoltageIsShownPerModule(int millivolts, string expected) =>
        Assert.Equal(expected, Gems.Fact(HealthSections.Memory(Memory(16 * Gems.Gb, 16 * Gems.Gb, sticks: [Stick(millivolts: millivolts)])), "Voltage"));

    [Theory]
    [InlineData(0)]
    [InlineData(5000)]
    [InlineData(65535)]
    public void ANonsenseVoltageIsLeftOut(int millivolts) =>
        Assert.Null(Gems.Fact(HealthSections.Memory(Memory(16 * Gems.Gb, 16 * Gems.Gb, sticks: [Stick(millivolts: millivolts)])), "Voltage"));

    [Fact]
    public void HardwareReservedMemoryIsShownFromSixtyFourMegabytes()
    {
        var reserved = Memory(32 * Gems.Gb, 32 * Gems.Gb - 512 * Gems.Mb);
        Assert.Equal(512 * Gems.Mb, reserved.HardwareReservedBytes);
        Assert.Equal("512 MB", Gems.Fact(HealthSections.Memory(reserved), "Hardware reserved"));

        var rounding = Memory(32 * Gems.Gb, 32 * Gems.Gb - 10 * Gems.Mb);
        Assert.Equal(10 * Gems.Mb, rounding.HardwareReservedBytes);
        Assert.Null(Gems.Fact(HealthSections.Memory(rounding), "Hardware reserved"));
        Assert.Equal(0UL, Memory(8 * Gems.Gb, 8 * Gems.Gb).HardwareReservedBytes);
    }

    [Fact]
    public void CommittedMemoryAndThePageFileComeFromTheCommitLimit()
    {
        var usable = 32 * Gems.Gb - 512 * Gems.Mb;
        var memory = Memory(32 * Gems.Gb, usable, commitTotal: usable + 8 * Gems.Gb, commitAvailable: usable + 8 * Gems.Gb - 20 * Gems.Gb);
        Assert.Equal(20 * Gems.Gb, memory.CommitUsedBytes);
        Assert.Equal(8 * Gems.Gb, memory.PageFileBytes);
        var card = HealthSections.Memory(memory);
        Assert.Equal("20 GB of 39.5 GB", Gems.Fact(card, "Committed"));
        Assert.Equal("8 GB", Gems.Fact(card, "Page file"));
    }

    [Fact]
    public void NoCommitFiguresMeansNoCommitFacts()
    {
        var card = HealthSections.Memory(Memory(16 * Gems.Gb, 16 * Gems.Gb));
        Assert.False(Gems.Has(card, "Committed"));
        Assert.False(Gems.Has(card, "Page file"));
    }

    [Fact]
    public void NoPageFileShowsCommittedButNotAZeroPageFile()
    {
        var card = HealthSections.Memory(Memory(16 * Gems.Gb, 16 * Gems.Gb, commitTotal: 16 * Gems.Gb, commitAvailable: 8 * Gems.Gb));
        Assert.Equal("8 GB of 16 GB", Gems.Fact(card, "Committed"));
        Assert.False(Gems.Has(card, "Page file"));
    }

    [Fact]
    public void MemoryBelowItsRatingSaysXmpOrExpoMayBeOff()
    {
        var memory = Memory(32 * Gems.Gb, 32 * Gems.Gb, sticks: [Stick(16, rated: 6400, configured: 4800), Stick(16, rated: 6400, configured: 4800)]);
        Assert.Equal(6400, memory.RatedMts);
        Assert.True(memory.IsBelowRatedSpeed);
        Assert.Equal("4800 MT/s (rated 6400 MT/s — XMP/EXPO may be off)", Gems.Fact(HealthSections.Memory(memory), "Configured speed"));
    }

    [Fact]
    public void MemoryAtItsRatingIsLeftPlainAndNeverWarns()
    {
        var memory = Memory(16 * Gems.Gb, 16 * Gems.Gb, sticks: [Stick(16, rated: 5600, configured: 5600)]);
        Assert.False(memory.IsBelowRatedSpeed);
        var card = HealthSections.Memory(memory);
        Assert.Equal("5600 MT/s", Gems.Fact(card, "Configured speed"));
        Assert.NotEqual(HealthTone.Warn, HealthSections.Memory(Memory(32 * Gems.Gb, 32 * Gems.Gb, sticks: [Stick()])).Tone);
    }

    [Fact]
    public void NoRatedSpeedMeansNoHint()
    {
        var memory = Memory(16 * Gems.Gb, 16 * Gems.Gb, sticks: [Stick(16, rated: 0, configured: 4800)]);
        Assert.Equal(0, memory.RatedMts);
        Assert.False(memory.IsBelowRatedSpeed);
    }

    [Fact]
    public void MaxSupportedAndErrorCorrectionAreShownWhenSensible()
    {
        var data = SmbiosData.Empty with { MaxMemoryBytes = 64 * Gems.Gb, MemoryErrorCorrection = "None" };
        var card = HealthSections.Memory(Memory(32 * Gems.Gb, 32 * Gems.Gb, smbios: data));
        Assert.Equal("64 GB", Gems.Fact(card, "Max supported"));
        Assert.Equal("None", Gems.Fact(card, "Error correction"));

        var smaller = HealthSections.Memory(Memory(64 * Gems.Gb, 64 * Gems.Gb, smbios: data with { MaxMemoryBytes = 32 * Gems.Gb }));
        Assert.False(Gems.Has(smaller, "Max supported"));
        Assert.False(Gems.Has(HealthSections.Memory(Memory(8 * Gems.Gb, 8 * Gems.Gb)), "Error correction"));
    }
}

public sealed class GraphicsGemTests
{
    [Theory]
    [InlineData("32.0.15.6094", "WDDM 3.2")]
    [InlineData("31.0.101.5186", "WDDM 3.1")]
    [InlineData("30.0.14.7168", "WDDM 3.0")]
    [InlineData("27.20.100.9466", "WDDM 2.7")]
    [InlineData("26.20.12055.1000", "WDDM 2.6")]
    [InlineData("20.19.15.4963", "WDDM 2.0")]
    [InlineData("10.18.14.5067", "WDDM 1.3")]
    [InlineData("9.18.13.1234", "WDDM 1.2")]
    [InlineData("8.15.10.2125", "WDDM 1.1")]
    [InlineData("7.14.10.1234", "WDDM 1.0")]
    [InlineData("6.1.7600.16385", "")]
    [InlineData("33.0.1.1", "")]
    [InlineData("", "")]
    [InlineData("abc", "")]
    public void TheDriverVersionSaysTheDisplayDriverModel(string version, string expected) => Assert.Equal(expected, GraphicsInfoReader.WddmVersion(version));

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(0, null)]
    [InlineData(3, null)]
    public void GpuSchedulingIsOnOffOrUnknown(int mode, bool? expected) => Assert.Equal(expected, GraphicsInfoReader.HagsFrom(mode));

    [Fact]
    public void AMissingGpuSchedulingSettingIsUnknown()
    {
        Assert.Null(GraphicsInfoReader.HagsFrom(null));
        Assert.Null(GraphicsInfoReader.HagsFrom("2"));
    }

    [Theory]
    [InlineData(0u, "Not supported")]
    [InlineData(1u, "Supported (off)")]
    [InlineData(3u, "On")]
    [InlineData(2u, "On")]
    public void HdrIsSaidInWords(uint flags, string expected) => Assert.Equal(expected, GraphicsInfoReader.HdrText(flags));

    [Theory]
    [InlineData(8u, 8)]
    [InlineData(10u, 10)]
    [InlineData(0u, 0)]
    [InlineData(500u, 0)]
    public void ColourDepthIsLeftOutWhenNonsense(uint bits, int expected) => Assert.Equal(expected, GraphicsInfoReader.BitsFrom(bits));

    [Theory]
    [InlineData(96u, 100)]
    [InlineData(120u, 125)]
    [InlineData(144u, 150)]
    [InlineData(192u, 200)]
    [InlineData(0u, 0)]
    public void ScalingComesFromThePixelDensity(uint dpi, int expected) => Assert.Equal(expected, GraphicsInfoReader.ScaleFromDpi(dpi));

    [Fact]
    public void TheHighestRefreshRateIsFoundAtTheCurrentResolutionOnly()
    {
        (int, int, int)[] modes = [(2560, 1440, 60), (2560, 1440, 144), (1920, 1080, 240), (2560, 1440, 120), (2560, 1440, 1), (2560, 1440, 0)];
        Assert.Equal(144, GraphicsInfoReader.HighestRefresh(modes, 2560, 1440));
        Assert.Equal(240, GraphicsInfoReader.HighestRefresh(modes, 1920, 1080));
        Assert.Equal(0, GraphicsInfoReader.HighestRefresh(modes, 800, 600));
        Assert.Equal(0, GraphicsInfoReader.HighestRefresh([], 800, 600));
    }

    private static GpuInfo Gpu(string name, ulong dedicated, string driver) => new(name, "NVIDIA", dedicated, 0, driver, "12 Jun 2025", "NVIDIA");

    private static HealthSection Card(params DisplayInfo[] displays) =>
        HealthSections.Graphics(new GraphicsInfo([Gpu("Intel UHD", 128 * Gems.Mb, "31.0.101.5186"), Gpu("NVIDIA GeForce RTX 4060", 8 * Gems.Gb, "32.0.15.6094")], displays) { HardwareScheduling = true });

    [Fact]
    public void EachGpuShowsItsDriverModelAndOnlyThePrimaryShowsGpuScheduling()
    {
        var card = Card();
        var integrated = card.Groups.First(x => x.Title == "Graphics 1");
        var discrete = card.Groups.First(x => x.Title == "Graphics 2");
        Assert.Equal("WDDM 3.1", Gems.Fact(integrated, "Driver model"));
        Assert.Equal("WDDM 3.2", Gems.Fact(discrete, "Driver model"));
        Assert.Null(Gems.Fact(integrated, "GPU scheduling"));
        Assert.Equal("On", Gems.Fact(discrete, "GPU scheduling"));
    }

    [Fact]
    public void UnknownGpuSchedulingAndDriverModelAreOmitted()
    {
        var card = HealthSections.Graphics(new GraphicsInfo([new GpuInfo("Some GPU", "", 0, 0, "", "", "")], []));
        Assert.False(Gems.Has(card, "GPU scheduling"));
        Assert.False(Gems.Has(card, "Driver model"));
    }

    [Fact]
    public void ASixtyHertzScreenThatCanDoMoreSaysSo()
    {
        var card = Card(new DisplayInfo("DELL U2723QE", 2560, 1440, 60, "DisplayPort") { MaxRefreshHertz = 144 });
        Assert.Equal("60 Hz (supports up to 144 Hz)", Gems.Fact(card, "Refresh rate"));
    }

    [Theory]
    [InlineData(144, 144)]
    [InlineData(144, 150)]
    [InlineData(60, 60)]
    [InlineData(60, 69)]
    [InlineData(60, 0)]
    public void AScreenAlreadyNearItsMaximumSaysNothingExtra(double current, double max) =>
        Assert.Equal(HealthFormat.RefreshRate(current), Gems.Fact(Card(new DisplayInfo("Screen", 2560, 1440, current, "HDMI") { MaxRefreshHertz = max }), "Refresh rate"));

    [Fact]
    public void HdrColourDepthAndScaleAreShownPerDisplay()
    {
        var card = Card(new DisplayInfo("Screen", 2560, 1440, 144, "HDMI") { HdrStatus = "Supported (off)", BitsPerChannel = 10, ScalePercent = 125, IsPrimary = true });
        Assert.Equal("Supported (off)", Gems.Fact(card, "HDR"));
        Assert.Equal("10-bit", Gems.Fact(card, "Color depth"));
        Assert.Equal("125%", Gems.Fact(card, "Scale"));
    }

    [Fact]
    public void UnreadHdrDepthAndScaleAreOmitted()
    {
        var card = Card(new DisplayInfo("Screen", 2560, 1440, 144, "HDMI"));
        Assert.False(Gems.Has(card, "HDR"));
        Assert.False(Gems.Has(card, "Color depth"));
        Assert.False(Gems.Has(card, "Scale"));
    }

    [Fact]
    public void ThePrimaryDisplayIsLabelledOnlyWhenThereAreSeveral()
    {
        var first = new DisplayInfo("A", 1920, 1080, 60, "HDMI") { IsPrimary = true };
        var second = new DisplayInfo("B", 1920, 1080, 60, "HDMI");
        var several = Card(first, second);
        Assert.Contains(several.Groups, x => x.Title == "Display 1 (Primary)");
        Assert.Contains(several.Groups, x => x.Title == "Display 2");
        Assert.Contains(Card(first).Groups, x => x.Title == "Display");
    }
}

[SupportedOSPlatform("windows")]
public sealed class StorageGemTests
{
    private static byte[] TemperatureData(short celsius, short warning, ushort sensors = 1)
    {
        var data = new byte[64];
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(10), warning);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), sensors);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(26), celsius);
        return data;
    }

    [Fact]
    public void TheTemperatureAndItsWarningThresholdAreRead() => Assert.Equal((45, 70), StorageInfoReader.ParseTemperature(TemperatureData(45, 70)));

    [Fact]
    public void ANonsenseWarningThresholdIsLeftOutButTheTemperatureStays()
    {
        Assert.Equal((45, (int?)null), StorageInfoReader.ParseTemperature(TemperatureData(45, 0)));
        Assert.Equal((45, (int?)null), StorageInfoReader.ParseTemperature(TemperatureData(45, 300)));
    }

    [Fact]
    public void NoSensorsOrAShortAnswerGivesNothing()
    {
        Assert.Equal(((int?)null, (int?)null), StorageInfoReader.ParseTemperature(TemperatureData(45, 70, sensors: 0)));
        Assert.Equal(((int?)null, (int?)null), StorageInfoReader.ParseTemperature(new byte[20]));
    }

    private static PhysicalDrive Drive(int? temperature = 41, int? warning = null, string serial = "S6B2NJ0W123456X") =>
        new("Samsung SSD 990 PRO 1TB", "4B2QJXD7", "NVMe", 1_000_204_886_016, true, true, false, temperature, null) { SerialNumber = serial, WarningTemperatureCelsius = warning };

    private static HealthSection Card(PhysicalDrive drive, params VolumeInfo[] volumes) => HealthSections.Storage(new StorageInfo([drive], volumes, "C:"));

    [Fact]
    public void TheDriveSerialNumberIsShownInMonospace()
    {
        var card = Card(Drive());
        Assert.Equal("S6B2NJ0W123456X", Gems.Fact(card, "Serial number"));
        Assert.True(card.Groups[0].Facts.First(x => x.Label == "Serial number").IsCode);
        Assert.False(Gems.Has(Card(Drive(serial: "")), "Serial number"));
    }

    [Theory]
    [InlineData("6479_A7A4_4AC0_1531.", "6479_A7A4_4AC0_1531")]
    [InlineData("  S6B2NJ0W123456X  ", "S6B2NJ0W123456X")]
    [InlineData("0000000000", "")]
    [InlineData("", "")]
    [InlineData(".", "")]
    public void DriveSerialsAreTidied(string raw, string expected) => Assert.Equal(expected, StorageInfoReader.CleanSerial(raw));

    [Fact]
    public void ADriveAtItsWarningTemperatureSaysSoCalmly()
    {
        Assert.Equal("72 °C (at warning threshold 70 °C)", Gems.Fact(Card(Drive(72, 70)), "Temperature"));
        Assert.Equal("70 °C (at warning threshold 70 °C)", Gems.Fact(Card(Drive(70, 70)), "Temperature"));
    }

    [Fact]
    public void ACoolDriveOrOneWithoutAThresholdIsLeftPlain()
    {
        Assert.Equal("41 °C", Gems.Fact(Card(Drive(41, 70)), "Temperature"));
        Assert.Equal("90 °C", Gems.Fact(Card(Drive(90, null)), "Temperature"));
        Assert.Null(Gems.Fact(Card(Drive(null, 70)), "Temperature"));
    }

    [Fact]
    public void AWarmDriveDoesNotChangeTheCardTone() =>
        Assert.NotEqual(HealthTone.Warn, Card(Drive(95, 70), new VolumeInfo("C:", "Windows", "NTFS", 500 * Gems.Gb, 300 * Gems.Gb)).Tone);

    [Theory]
    [InlineData(1, BitLockerState.On)]
    [InlineData(2, BitLockerState.Off)]
    [InlineData(3, BitLockerState.Encrypting)]
    [InlineData(4, BitLockerState.Decrypting)]
    [InlineData(5, BitLockerState.Suspended)]
    [InlineData(6, BitLockerState.Locked)]
    [InlineData(0, BitLockerState.Unknown)]
    [InlineData(7, BitLockerState.Unknown)]
    [InlineData(-1, BitLockerState.Unknown)]
    public void TheShellsStatusIsMappedToAState(int status, BitLockerState expected) => Assert.Equal(expected, StorageInfoReader.BitLockerFrom(status));

    [Theory]
    [InlineData(BitLockerState.On, "BitLocker on")]
    [InlineData(BitLockerState.Off, "Off")]
    [InlineData(BitLockerState.Encrypting, "Encrypting")]
    [InlineData(BitLockerState.Decrypting, "Decrypting")]
    [InlineData(BitLockerState.Suspended, "BitLocker suspended")]
    [InlineData(BitLockerState.Locked, "Locked")]
    public void EachEncryptionStateIsShownOnItsVolume(BitLockerState state, string expected)
    {
        var card = Card(Drive(), new VolumeInfo("C:", "Windows", "NTFS", 500 * Gems.Gb, 300 * Gems.Gb) { BitLocker = state });
        Assert.Equal(expected, Gems.Fact(card.Groups.Last(), "Encryption"));
    }

    [Fact]
    public void AnUnknownEncryptionStateIsOmitted()
    {
        var volume = new VolumeInfo("C:", "Windows", "NTFS", 500 * Gems.Gb, 300 * Gems.Gb);
        Assert.Equal(BitLockerState.Unknown, volume.BitLocker);
        Assert.False(Gems.Has(Card(Drive(), volume), "Encryption"));
    }
}

public sealed class BatteryGemTests
{
    private static BatteryReading Reading(bool relative = false) => new("DELL 0HD5T", "Samsung", "Lithium-ion", 50_000, 45_000, 200, relative);

    [Theory]
    [InlineData(0x04u, "Charging")]
    [InlineData(0x05u, "Charging")]
    [InlineData(0x02u, "Discharging")]
    [InlineData(0x0Au, "Critical")]
    [InlineData(0x01u, "Plugged in")]
    [InlineData(0x00u, "")]
    public void ThePowerStateIsSaidInWords(uint state, string expected) => Assert.Equal(expected, WindowsBatteryReader.PowerStateName(state));

    [Theory]
    [InlineData(42_500, 0x04u, 42_500)]
    [InlineData(-42_500, 0x04u, 42_500)]
    [InlineData(-11_400, 0x02u, -11_400)]
    [InlineData(11_400, 0x02u, -11_400)]
    [InlineData(0, 0x01u, 0)]
    public void TheStateDecidesWhichWayThePowerFlows(int rate, uint state, int expected) => Assert.Equal(expected, WindowsBatteryReader.NormalizeRate(rate, state));

    [Fact]
    public void RateTextShowsWattsWithOneDecimalAndTheDirection()
    {
        Assert.Equal("+42.5 W (charging)", (Reading() with { RateMilliwatts = 42_500 }).PowerRateText);
        Assert.Equal("-11.4 W (discharging)", (Reading() with { RateMilliwatts = -11_400 }).PowerRateText);
    }

    [Fact]
    public void NoRateAZeroRateOrARelativeBatteryGivesNoRateText()
    {
        Assert.Equal("", Reading().PowerRateText);
        Assert.Equal("", (Reading() with { RateMilliwatts = 0 }).PowerRateText);
        Assert.Equal("", (Reading(relative: true) with { RateMilliwatts = 5000 }).PowerRateText);
    }

    [Fact]
    public void VoltageIsSaidInVolts()
    {
        Assert.Equal("11.8 V", (Reading() with { VoltageMillivolts = 11_800 }).VoltageText);
        Assert.Equal("", (Reading() with { VoltageMillivolts = 0 }).VoltageText);
        Assert.Equal("", Reading().VoltageText);
    }

    [Fact]
    public void ChargeIsAShareOfFullCapacityAndNeverOverOneHundred()
    {
        Assert.Equal(50, (Reading() with { CurrentCapacity = 22_500 }).ChargePercent);
        Assert.Equal(100, (Reading() with { CurrentCapacity = 46_000 }).ChargePercent);
        Assert.Null(Reading().ChargePercent);
        Assert.Null((Reading() with { CurrentCapacity = 0 }).ChargePercent);
        Assert.Null(new BatteryReading("", "", "", 50_000, 0, null, false) { CurrentCapacity = 100 }.ChargePercent);
    }

    [Theory]
    [InlineData(4, 3, 2023, "4 Mar 2023")]
    [InlineData(31, 12, 2100, "31 Dec 2100")]
    [InlineData(0, 3, 2023, "")]
    [InlineData(4, 0, 2023, "")]
    [InlineData(4, 13, 2023, "")]
    [InlineData(32, 3, 2023, "")]
    [InlineData(30, 2, 2023, "")]
    [InlineData(4, 3, 1999, "")]
    [InlineData(4, 3, 2101, "")]
    [InlineData(0, 0, 0, "")]
    public void TheManufactureDateIsValidatedAndFormatted(byte day, byte month, ushort year, string expected) =>
        Assert.Equal(expected, WindowsBatteryReader.ManufactureDateText(day, month, year));

    [Fact]
    public void TheOriginalSevenArgumentConstructorStillWorksAndHasNoLiveFacts()
    {
        var reading = Reading();
        Assert.Equal("", reading.PowerStateText);
        Assert.Null(reading.CurrentCapacity);
        Assert.Null(reading.RateMilliwatts);
        Assert.Null(reading.VoltageMillivolts);
        Assert.Equal("", reading.ManufactureDate);
        var card = HealthSections.Battery([reading]);
        foreach (var label in new[] { "Status", "Charge", "Power", "Voltage", "Manufactured" }) Assert.False(Gems.Has(card, label));
    }

    [Fact]
    public void TheBatterySectionShowsWhatTheBatterySays()
    {
        var reading = Reading() with { PowerStateText = "Charging", CurrentCapacity = 22_500, RateMilliwatts = 42_500, VoltageMillivolts = 11_800, ManufactureDate = "4 Mar 2023" };
        var card = HealthSections.Battery([reading]);
        Assert.Equal("Charging", Gems.Fact(card, "Status"));
        Assert.Equal("50%", Gems.Fact(card, "Charge"));
        Assert.Equal("+42.5 W (charging)", Gems.Fact(card, "Power"));
        Assert.Equal("11.8 V", Gems.Fact(card, "Voltage"));
        Assert.Equal("4 Mar 2023", Gems.Fact(card, "Manufactured"));
    }
}

public sealed class NetworkGemTests
{
    [Theory]
    [InlineData(100, "100% (Excellent)")]
    [InlineData(88, "88% (Excellent)")]
    [InlineData(80, "80% (Excellent)")]
    [InlineData(79, "79% (Good)")]
    [InlineData(60, "60% (Good)")]
    [InlineData(59, "59% (Fair)")]
    [InlineData(40, "40% (Fair)")]
    [InlineData(39, "39% (Weak)")]
    [InlineData(1, "1% (Weak)")]
    [InlineData(0, "")]
    public void SignalIsSaidInWords(int percent, string expected) => Assert.Equal(expected, new WifiInfo("Home", percent, "", "", 0, "").SignalText);

    [Fact]
    public void TheBandAndChannelAreJoined()
    {
        Assert.Equal("5 GHz (Channel 149)", new WifiInfo("Home", 80, "Wi-Fi 6", "5 GHz", 149, "").BandText);
        Assert.Equal("5 GHz", new WifiInfo("Home", 80, "Wi-Fi 6", "5 GHz", 0, "").BandText);
        Assert.Equal("", new WifiInfo("Home", 80, "Wi-Fi 6", "", 0, "").BandText);
    }

    [Theory]
    [InlineData(2_412_000u, "2.4 GHz", 1)]
    [InlineData(2_437_000u, "2.4 GHz", 6)]
    [InlineData(2_484_000u, "2.4 GHz", 14)]
    [InlineData(5_180_000u, "5 GHz", 36)]
    [InlineData(5_745_000u, "5 GHz", 149)]
    [InlineData(5_955_000u, "6 GHz", 1)]
    [InlineData(6_415_000u, "6 GHz", 93)]
    [InlineData(0u, "", 0)]
    [InlineData(900_000u, "", 0)]
    public void TheFrequencyIsTheBandAndChannel(uint kilohertz, string band, int channel)
    {
        Assert.Equal(band, WifiReader.BandName(kilohertz));
        Assert.Equal(channel, WifiReader.ChannelOf(kilohertz));
    }

    [Theory]
    [InlineData(4u, "5 GHz", "802.11a")]
    [InlineData(5u, "2.4 GHz", "802.11b")]
    [InlineData(6u, "2.4 GHz", "802.11g")]
    [InlineData(7u, "5 GHz", "Wi-Fi 4")]
    [InlineData(8u, "5 GHz", "Wi-Fi 5")]
    [InlineData(10u, "5 GHz", "Wi-Fi 6")]
    [InlineData(10u, "2.4 GHz", "Wi-Fi 6")]
    [InlineData(10u, "", "Wi-Fi 6")]
    [InlineData(10u, "6 GHz", "Wi-Fi 6E")]
    [InlineData(11u, "6 GHz", "Wi-Fi 7")]
    [InlineData(0u, "5 GHz", "")]
    public void ThePhyTypeIsTheWifiGeneration(uint phy, string band, string expected) => Assert.Equal(expected, WifiReader.StandardName(phy, band));

    [Theory]
    [InlineData(1u, "Open")]
    [InlineData(2u, "Shared")]
    [InlineData(3u, "WPA-Enterprise")]
    [InlineData(4u, "WPA-Personal")]
    [InlineData(6u, "WPA2-Enterprise")]
    [InlineData(7u, "WPA2-Personal")]
    [InlineData(8u, "WPA3-Enterprise 192-bit")]
    [InlineData(9u, "WPA3-Personal")]
    [InlineData(10u, "OWE")]
    [InlineData(11u, "WPA3-Enterprise")]
    [InlineData(5u, "")]
    [InlineData(99u, "")]
    public void TheAuthenticationAlgorithmIsTheSecurityName(uint algorithm, string expected) => Assert.Equal(expected, WifiReader.AuthName(algorithm));

    private static readonly byte[] Bssid = [0xAA, 0xBB, 0xCC, 0x11, 0x22, 0x33];

    private static byte[] Connection(uint state = 1, string ssid = "Home Net", uint phy = 10, uint signal = 88, uint auth = 9)
    {
        var data = new byte[604];
        BinaryPrimitives.WriteUInt32LittleEndian(data, state);
        var name = Encoding.UTF8.GetBytes(ssid);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(520), (uint)name.Length);
        name.CopyTo(data, 524);
        Bssid.CopyTo(data, 560);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(568), phy);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(576), signal);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(596), auth);
        return data;
    }

    private static byte[] BssList(params (byte[] Bssid, uint Khz)[] entries)
    {
        var data = new byte[8 + entries.Length * 360];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            entries[i].Bssid.CopyTo(data, 8 + i * 360 + 40);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8 + i * 360 + 92), entries[i].Khz);
        }
        return data;
    }

    [Fact]
    public void AConnectionAndItsAccessPointGiveTheWholePicture()
    {
        var list = BssList(([1, 2, 3, 4, 5, 6], 2_412_000), (Bssid, 5_745_000));
        var wifi = WifiReader.ParseConnection(Connection(), list);
        Assert.NotNull(wifi);
        Assert.Equal("Home Net", wifi.Ssid);
        Assert.Equal(88, wifi.SignalPercent);
        Assert.Equal("Wi-Fi 6", wifi.Standard);
        Assert.Equal("5 GHz", wifi.Band);
        Assert.Equal(149, wifi.Channel);
        Assert.Equal("WPA3-Personal", wifi.Security);
        Assert.Equal("5 GHz (Channel 149)", wifi.BandText);
    }

    [Fact]
    public void WifiSixOnTheSixGigahertzBandIsWifiSixE()
    {
        var wifi = WifiReader.ParseConnection(Connection(phy: 10), BssList((Bssid, 5_955_000)));
        Assert.Equal("Wi-Fi 6E", wifi!.Standard);
        Assert.Equal("6 GHz", wifi.Band);
        Assert.Equal(1, wifi.Channel);
    }

    [Fact]
    public void AnAccessPointNotInTheListStillGivesTheNameSignalAndSecurity()
    {
        var wifi = WifiReader.ParseConnection(Connection(), BssList(([9, 9, 9, 9, 9, 9], 2_412_000)));
        Assert.Equal("", wifi!.Band);
        Assert.Equal(0, wifi.Channel);
        Assert.Equal("Wi-Fi 6", wifi.Standard);
        Assert.Equal("Home Net", wifi.Ssid);
        Assert.Equal(88, wifi.SignalPercent);
        Assert.NotNull(WifiReader.ParseConnection(Connection(), []));
    }

    [Fact]
    public void ADisconnectedOrShortAnswerGivesNoWifi()
    {
        Assert.Null(WifiReader.ParseConnection(Connection(state: 0), []));
        Assert.Null(WifiReader.ParseConnection(new byte[100], []));
        Assert.Null(WifiReader.ParseConnection([], []));
    }

    [Fact]
    public void ASignalOverOneHundredAndALongNameAreCapped()
    {
        var data = Connection(signal: 5000);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(520), 9999);
        var wifi = WifiReader.ParseConnection(data, [])!;
        Assert.Equal(100, wifi.SignalPercent);
        Assert.True(wifi.Ssid.Length <= 32);
    }

    [Fact]
    public void ABssListCutShortNeverThrows()
    {
        var list = BssList((Bssid, 5_745_000));
        for (var cut = 0; cut < list.Length; cut += 37) _ = WifiReader.ParseConnection(Connection(), list.AsSpan(0, cut));
    }

    [Fact]
    public void WifiForAnAdapterThatDoesNotExistIsNothing() => Assert.Null(WifiReader.Read(Guid.NewGuid()));

    [Theory]
    [InlineData("Tailscale", "Tailscale Tunnel")]
    [InlineData("WireGuard Tunnel", "WireGuard Tunnel")]
    [InlineData("NordLynx", "NordLynx Tunnel")]
    [InlineData("Ethernet 3", "TAP-Windows Adapter V9")]
    [InlineData("Ethernet 4", "Wintun Userspace Tunnel")]
    [InlineData("Ethernet 5", "OpenVPN Data Channel Offload")]
    [InlineData("ZeroTier One [abc]", "ZeroTier Virtual Port")]
    [InlineData("Ethernet 6", "Cisco AnyConnect Secure Mobility Client Virtual Miniport Adapter")]
    [InlineData("Ethernet 7", "PANGP Virtual Ethernet Adapter Secure GlobalProtect")]
    [InlineData("ProtonVPN", "ProtonVPN Tunnel")]
    [InlineData("Mullvad", "Mullvad Tunnel")]
    [InlineData("VPN - Work", "WAN Miniport (IKEv2)")]
    public void AdaptersThatLookLikeVpnsAreNamed(string name, string description) => Assert.Equal([name], NetworkInfoReader.VpnNames([(name, description)]));

    [Theory]
    [InlineData("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter")]
    [InlineData("vEthernet (WSL (Hyper-V firewall))", "Hyper-V Virtual Ethernet Adapter #2")]
    [InlineData("vEthernet (docker-nat)", "Hyper-V Virtual Ethernet Adapter #3")]
    [InlineData("VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter for VMnet8")]
    [InlineData("VirtualBox Host-Only Network", "VirtualBox Host-Only Ethernet Adapter")]
    [InlineData("Bluetooth Network Connection", "Bluetooth Device (Personal Area Network)")]
    [InlineData("Ethernet", "Realtek PCIe GbE Family Controller")]
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6E AX211 160MHz")]
    public void SwitchesAndRealHardwareAreNotVpns(string name, string description) => Assert.Empty(NetworkInfoReader.VpnNames([(name, description)]));

    [Fact]
    public void VpnNamesAreDistinctAndKeepTheirOrder() =>
        Assert.Equal(["WireGuard", "Tailscale"], NetworkInfoReader.VpnNames([("WireGuard", "WireGuard Tunnel"), ("Ethernet", "Realtek"), ("Tailscale", "Tailscale Tunnel"), ("WireGuard", "WireGuard Tunnel")]));

    private static NetworkAdapterInfo Adapter(string name, bool virtualAdapter = false, bool? dhcp = null, WifiInfo? wifi = null) =>
        new(name, name + " adapter", wifi is null ? "Ethernet" : "Wi-Fi", 1_000_000_000, ["192.168.1.42"], [], ["192.168.1.1"], ["1.1.1.1"], "AA:BB:CC:DD:EE:FF", virtualAdapter) { DhcpEnabled = dhcp, Wifi = wifi };

    [Fact]
    public void BuildKeepsFilteringAdaptersExactlyAsBeforeAndCarriesTheVpns()
    {
        var real = Adapter("Ethernet");
        var vpn = Adapter("Tailscale", virtualAdapter: true);
        var info = NetworkInfoReader.Build([real, vpn], ["Tailscale"]);
        Assert.Equal([real], info.Adapters);
        Assert.Equal(["Tailscale"], info.ActiveVpns);
        Assert.Equal([vpn], NetworkInfoReader.Build([vpn]).Adapters);
        Assert.Empty(NetworkInfoReader.Build([real]).ActiveVpns);
    }

    [Fact]
    public void ActiveVpnsAreShownOnlyWhenThereAreSome()
    {
        var connected = HealthSections.Network(NetworkInfoReader.Build([Adapter("Ethernet")], ["Tailscale", "WireGuard"]));
        Assert.Equal("Tailscale, WireGuard", Gems.Fact(connected, "Active VPN"));
        Assert.False(Gems.Has(HealthSections.Network(NetworkInfoReader.Build([Adapter("Ethernet")])), "Active VPN"));
        Assert.Equal(HealthTone.Good, connected.Tone);
    }

    [Fact]
    public void TheIpAssignmentIsAutomaticStaticOrOmitted()
    {
        Assert.Equal("Automatic (DHCP)", Gems.Fact(HealthSections.Network(NetworkInfoReader.Build([Adapter("Ethernet", dhcp: true)])), "IP assignment"));
        Assert.Equal("Static", Gems.Fact(HealthSections.Network(NetworkInfoReader.Build([Adapter("Ethernet", dhcp: false)])), "IP assignment"));
        Assert.False(Gems.Has(HealthSections.Network(NetworkInfoReader.Build([Adapter("Ethernet")])), "IP assignment"));
    }

    [Fact]
    public void TheWifiFactsAreShownOnAWifiAdapterOnly()
    {
        var wifi = new WifiInfo("Home Net", 88, "Wi-Fi 6", "5 GHz", 149, "WPA3-Personal");
        var card = HealthSections.Network(NetworkInfoReader.Build([Adapter("Wi-Fi", wifi: wifi)]));
        Assert.Equal("Home Net", Gems.Fact(card, "Wi-Fi network"));
        Assert.Equal("88% (Excellent)", Gems.Fact(card, "Signal"));
        Assert.Equal("Wi-Fi 6", Gems.Fact(card, "Wi-Fi standard"));
        Assert.Equal("5 GHz (Channel 149)", Gems.Fact(card, "Band"));
        Assert.Equal("WPA3-Personal", Gems.Fact(card, "Security"));

        var plain = HealthSections.Network(NetworkInfoReader.Build([Adapter("Ethernet")]));
        foreach (var label in new[] { "Wi-Fi network", "Signal", "Wi-Fi standard", "Band", "Security" }) Assert.False(Gems.Has(plain, label));
    }
}

/// <summary>The new readers against this PC. Nothing is changed, no administrator permission is needed, and each must answer or say nothing.</summary>
[SupportedOSPlatform("windows")]
public sealed class GoldenGemLiveTests(ITestOutputHelper output)
{
    [Fact]
    public void TheSystemReadsTheNewFieldsWithoutAdministrator()
    {
        var smbios = SmbiosParser.ReadSystem();
        var summary = SystemSummaryReader.Read(smbios);
        output.WriteLine($"serial='{summary.SerialNumber}' activation={summary.Activation} installed='{summary.InstalledOn}' restartPending={summary.RestartPending} " +
            $"fastStartup={summary.FastStartup} powerPlan='{summary.PowerPlan}' memoryIntegrity={summary.MemoryIntegrity} testSigning={summary.TestSigning}");
        Assert.Equal(smbios.SystemSerial, summary.SerialNumber);
        if (summary.InstalledOn.Length > 0) Assert.True(DateTime.TryParseExact(summary.InstalledOn, "d MMM yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year >= 2000);
        Assert.False(summary.PowerPlan.StartsWith("@", StringComparison.Ordinal), "the plan's name must be a name, not a resource reference");
        Assert.False(summary.PowerPlan.Contains('\0'));
    }

    [Fact]
    public void ThePowerPlanIsAnActualName() => Assert.NotEqual("", SystemSummaryReader.Read(SmbiosParser.ReadSystem()).PowerPlan);

    [Fact]
    public void TheCodeIntegrityQueryAnswersForAStandardUser() => Assert.NotNull(SystemSummaryReader.Read(SmbiosParser.ReadSystem()).MemoryIntegrity);

    [Fact]
    public void TheProcessorReportsItsInstructionSetsAndMicrocode()
    {
        var cpu = CpuInfoReader.Read(SmbiosParser.ReadSystem());
        output.WriteLine($"sets=[{string.Join(", ", cpu.InstructionSets)}] microcode='{cpu.Microcode}' packages={cpu.Topology.Packages}");
        if (System.Runtime.Intrinsics.X86.X86Base.IsSupported) Assert.Contains("SSE4.2", cpu.InstructionSets);
        Assert.All(cpu.InstructionSets, x => Assert.False(string.IsNullOrWhiteSpace(x)));
        if (cpu.Microcode.Length > 0) Assert.StartsWith("0x", cpu.Microcode);
    }

    [Fact]
    public void TheMemoryReadsItsCommitAndFirmwareLimits()
    {
        var memory = MemoryInfoReader.Read(SmbiosParser.ReadSystem());
        output.WriteLine($"installed={HealthFormat.Bytes(memory.InstalledBytes)} reserved={HealthFormat.Bytes(memory.HardwareReservedBytes)} commit={HealthFormat.Bytes(memory.CommitUsedBytes)}/{HealthFormat.Bytes(memory.CommitTotalBytes)} " +
            $"pageFile={HealthFormat.Bytes(memory.PageFileBytes)} max={HealthFormat.Bytes(memory.MaxSupportedBytes)} ecc='{memory.ErrorCorrection}' rated={memory.RatedMts} configured={memory.ConfiguredMts}");
        Assert.True(memory.CommitTotalBytes > 0);
        Assert.True(memory.CommitUsedBytes <= memory.CommitTotalBytes);
        Assert.All(memory.Modules, x => Assert.InRange(x.VoltageMillivolts, 0, 65535));
    }

    [Fact]
    public void TheGraphicsAndDisplaysReadTheNewFields()
    {
        var graphics = GraphicsInfoReader.Read();
        output.WriteLine($"hags={graphics.HardwareScheduling}");
        foreach (var gpu in graphics.Gpus) output.WriteLine($"gpu {gpu.Name} {gpu.DriverVersion} -> '{gpu.DriverModel}'");
        foreach (var d in graphics.Displays)
        {
            output.WriteLine($"display {d.Name} {d.Width}x{d.Height}@{d.RefreshHertz:0.##} max={d.MaxRefreshHertz} hdr='{d.HdrStatus}' bits={d.BitsPerChannel} scale={d.ScalePercent}% primary={d.IsPrimary}");
            Assert.True(d.MaxRefreshHertz is 0 or >= 1);
            Assert.InRange(d.ScalePercent, 0, 600);
            Assert.InRange(d.BitsPerChannel, 0, 16);
            Assert.Contains(d.HdrStatus, new[] { "", "On", "Supported (off)", "Not supported" });
        }
        if (graphics.Displays.Count > 0) Assert.Contains(graphics.Displays, x => x.IsPrimary);
    }

    [Fact]
    public void TheStorageReadsSerialsThresholdsAndEncryption()
    {
        var storage = StorageInfoReader.Read();
        foreach (var d in storage.Drives) output.WriteLine($"drive {d.Model} serial='{d.SerialNumber}' temp={d.Temperature} warn={d.WarningTemperatureCelsius}");
        foreach (var v in storage.Volumes) output.WriteLine($"volume {v.Letter} bitlocker={v.BitLocker}");
        Assert.NotEmpty(storage.Volumes);
        Assert.All(storage.Drives, d => Assert.True(d.WarningTemperatureCelsius is null or (> 0 and < 150)));
    }

    [Fact]
    public void TheBatteryReadsItsLiveStatusOrFindsNone()
    {
        foreach (var r in new WindowsBatteryReader().Read())
        {
            output.WriteLine($"battery state='{r.PowerStateText}' current={r.CurrentCapacity} charge={r.ChargePercent:0.#} rate='{r.PowerRateText}' voltage='{r.VoltageText}' made='{r.ManufactureDate}'");
            if (r.ChargePercent is { } charge) Assert.InRange(charge, 0, 100);
            if (r.VoltageMillivolts is { } mv) Assert.InRange(mv, 1, 100_000);
        }
    }

    [Fact]
    public void TheNetworkReadsWifiDhcpAndVpns()
    {
        var network = NetworkInfoReader.Read();
        output.WriteLine($"vpns=[{string.Join(", ", network.ActiveVpns)}]");
        foreach (var a in network.Adapters)
            output.WriteLine($"{a.Name} [{a.Kind}] dhcp={a.DhcpEnabled} wifi={(a.Wifi is { } w ? $"{w.Ssid} {w.SignalText} {w.Standard} {w.BandText} {w.Security}" : "none")}");
        Assert.All(network.Adapters.Where(x => x.Wifi is not null), a => Assert.Equal("Wi-Fi", a.Kind));
    }
}
