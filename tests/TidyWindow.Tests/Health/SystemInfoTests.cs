using System.Buffers.Binary;
using System.Net.NetworkInformation;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Tests;

public sealed class HealthFormatTests
{
    [Theory]
    [InlineData(0UL, "0 bytes")]
    [InlineData(512UL * 1024 * 1024, "512 MB")]
    [InlineData(16UL * 1024 * 1024 * 1024, "16 GB")]
    [InlineData(34_100_000_000UL, "31.8 GB")]
    [InlineData(511_000_000_000UL, "476 GB")]
    [InlineData(2UL * 1024 * 1024 * 1024 * 1024, "2 TB")]
    [InlineData(2_000_000_000_000UL, "1.8 TB")]
    public void SizesAreSaidTheWayWindowsSaysThem(ulong bytes, string expected) => Assert.Equal(expected, HealthFormat.Bytes(bytes));

    [Theory]
    [InlineData(1_000_204_886_016UL, "1 TB")]
    [InlineData(512_110_190_592UL, "512 GB")]
    [InlineData(256_060_514_304UL, "256 GB")]
    [InlineData(2_000_398_934_016UL, "2 TB")]
    public void DriveSizesAreSaidTheWayTheMakerSaysThem(ulong bytes, string expected) => Assert.Equal(expected, HealthFormat.DriveSize(bytes));

    [Theory]
    [InlineData(0, "less than a minute")]
    [InlineData(59, "less than a minute")]
    [InlineData(60, "1 minute")]
    [InlineData(45 * 60, "45 minutes")]
    [InlineData(3 * 3600 + 5 * 60, "3 hours, 5 minutes")]
    [InlineData(3600, "1 hour")]
    [InlineData(2 * 86400 + 4 * 3600 + 30 * 60, "2 days, 4 hours")]
    [InlineData(86400, "1 day")]
    [InlineData(86400 + 3600, "1 day, 1 hour")]
    public void UptimeIsTheTwoLargestUnits(int seconds, string expected) => Assert.Equal(expected, HealthFormat.Uptime(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData(0, "")]
    [InlineData(-1, "")]
    [InlineData(100_000_000, "100 Mbps")]
    [InlineData(866_700_000, "867 Mbps")]
    [InlineData(1_000_000_000, "1 Gbps")]
    [InlineData(2_500_000_000, "2.5 Gbps")]
    [InlineData(10_000_000_000, "10 Gbps")]
    [InlineData(64_000, "64 Kbps")]
    [InlineData(18_446_744_073_709_551_615d, "")]
    public void LinkSpeedIsMbpsOrGbps(double bits, string expected) => Assert.Equal(expected, HealthFormat.LinkSpeed(bits));

    [Theory]
    [InlineData(59.94, "60 Hz")]
    [InlineData(143.98, "144 Hz")]
    [InlineData(165.0, "165 Hz")]
    [InlineData(0, "")]
    public void RefreshRatesAreRoundedToWholeHertz(double hertz, string expected) => Assert.Equal(expected, HealthFormat.RefreshRate(hertz));

    [Theory]
    [InlineData(0, "")]
    [InlineData(800, "800 MHz")]
    [InlineData(2400, "2.4 GHz")]
    [InlineData(3600, "3.6 GHz")]
    [InlineData(4975, "4.98 GHz")]
    public void ClocksAreMhzOrGhzAndNeverZero(double mhz, string expected) => Assert.Equal(expected, HealthFormat.Clock(mhz));

    [Fact]
    public void ResolutionUsesTheTimesSign() => Assert.Equal("2560 × 1440", HealthFormat.Resolution(2560, 1440));

    [Fact]
    public void AMacAddressHasColons() => Assert.Equal("AA:BB:0C:0D:EE:FF", HealthFormat.Mac([0xAA, 0xBB, 0x0C, 0x0D, 0xEE, 0xFF]));

    [Theory]
    [InlineData("Windows 10 Pro", 26100, "Windows 11 Pro")]
    [InlineData("Windows 10 Home", 22000, "Windows 11 Home")]
    [InlineData("Windows 10 Pro", 21999, "Windows 10 Pro")]
    [InlineData("Windows 10 Pro", 19045, "Windows 10 Pro")]
    [InlineData("Windows 11 Pro", 26100, "Windows 11 Pro")]
    [InlineData("", 26100, "")]
    public void WindowsTenIsCalledWindowsElevenFromBuild22000(string product, int build, string expected) => Assert.Equal(expected, HealthFormat.NormalizeWindowsName(product, build));

    [Theory]
    [InlineData("To Be Filled By O.E.M.")]
    [InlineData("to be filled by o.e.m.")]
    [InlineData("Default string")]
    [InlineData("System manufacturer")]
    [InlineData("System Product Name")]
    [InlineData("None")]
    [InlineData("Unknown")]
    [InlineData("00000000")]
    [InlineData("0")]
    [InlineData("N/A")]
    [InlineData("FFFFFFFF")]
    [InlineData("   ")]
    [InlineData(null)]
    public void PlaceholdersAreNothing(string? text) => Assert.Equal("", HealthFormat.Clean(text));

    [Fact]
    public void RealTextKeepsItsWordsAndLosesStraySpaces() => Assert.Equal("Micro-Star International Co., Ltd.", HealthFormat.Clean("  Micro-Star  International\tCo., Ltd.\0 "));

    [Theory]
    [InlineData("13th Gen Intel(R) Core(TM) i7-13700H", "13th Gen Intel Core i7-13700H")]
    [InlineData("Intel(R) Core(TM) i5-8250U CPU @ 1.60GHz", "Intel Core i5-8250U")]
    [InlineData("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics", "AMD Ryzen 7 7840HS w/ Radeon 780M Graphics")]
    [InlineData("Snapdragon(R) X Elite - X1E78100 - Qualcomm(R) Oryon(TM) CPU", "Snapdragon X Elite - X1E78100 - Qualcomm Oryon")]
    public void ProcessorNamesLoseTheTrademarkNoise(string name, string expected) => Assert.Equal(expected, HealthFormat.ShortCpuName(name));
}

public sealed class CpuTopologyTests
{
    // GetLogicalProcessorInformationEx records on a 64-bit PC: relationship, size, then the relationship's own fields.
    private static byte[] Core(byte efficiencyClass, ulong mask)
    {
        var record = new byte[48];
        BinaryPrimitives.WriteInt32LittleEndian(record, 0);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), record.Length);
        record[9] = efficiencyClass;
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(30), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(32), mask);
        return record;
    }

    private static byte[] Cache(byte level, uint size, int type = 0)
    {
        var record = new byte[56];
        BinaryPrimitives.WriteInt32LittleEndian(record, 2);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), record.Length);
        record[8] = level;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(12), size);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(16), type);
        return record;
    }

    private static byte[] Package()
    {
        var record = new byte[48];
        BinaryPrimitives.WriteInt32LittleEndian(record, 3);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), record.Length);
        return record;
    }

    private static byte[] Join(IEnumerable<byte[]> records) => records.SelectMany(x => x).ToArray();

    [Fact]
    public void AHybridProcessorHasPerformanceAndEfficiencyCores()
    {
        // 6 fast cores with two threads each, 8 efficient cores with one.
        var records = Enumerable.Range(0, 6).Select(i => Core(1, 0b11UL << (i * 2))).Concat(Enumerable.Range(0, 8).Select(i => Core(0, 1UL << (12 + i))));
        var topology = CpuTopology.Parse(Join(records));
        Assert.Equal(14, topology.Cores);
        Assert.Equal(20, topology.Threads);
        Assert.Equal(6, topology.PerformanceCores);
        Assert.Equal(8, topology.EfficiencyCores);
        Assert.True(topology.IsHybrid);
        Assert.Equal("14 cores (6P + 8E) · 20 threads", new CpuInfo("x", "", "x64", topology, 0, 0, "", null).CoreSummary);
    }

    [Fact]
    public void ThreeClassesCountTheHighestAsPerformance()
    {
        var topology = CpuTopology.Parse(Join([Core(2, 0b11), Core(1, 0b100), Core(1, 0b1000), Core(0, 0b10000)]));
        Assert.Equal(1, topology.PerformanceCores);
        Assert.Equal(3, topology.EfficiencyCores);
    }

    [Fact]
    public void CoresOfOneClassAreNotSplit()
    {
        var topology = CpuTopology.Parse(Join(Enumerable.Range(0, 8).Select(i => Core(0, 0b11UL << (i * 2)))));
        Assert.False(topology.IsHybrid);
        Assert.Equal(0, topology.PerformanceCores);
        Assert.Equal(0, topology.EfficiencyCores);
        Assert.Equal("8 cores · 16 threads", new CpuInfo("x", "", "x64", topology, 0, 0, "", null).CoreSummary);
    }

    [Fact]
    public void CachesAreAddedUpPerLevelAndTraceCachesAreLeftOut()
    {
        var topology = CpuTopology.Parse(Join([Core(0, 1), Cache(1, 32768), Cache(1, 49152), Cache(2, 1_310_720), Cache(3, 25_165_824), Cache(1, 99999, type: 3), Package()]));
        Assert.Equal(32768UL + 49152, topology.L1Bytes);
        Assert.Equal(1_310_720UL, topology.L2Bytes);
        Assert.Equal(25_165_824UL, topology.L3Bytes);
        Assert.Equal(1, topology.Packages);
    }

    [Fact]
    public void ARecordWithAWrongSizeStopsTheParse()
    {
        var broken = Core(0, 1);
        BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(4), 4000);
        Assert.Equal(CpuTopology.Empty, CpuTopology.Parse(Join([broken])));
        Assert.Equal(CpuTopology.Empty, CpuTopology.Parse([]));
        Assert.Equal(CpuTopology.Empty, CpuTopology.Parse(new byte[7]));
    }

    [Fact]
    public void ABufferCutAnywhereNeverThrows()
    {
        var buffer = Join([Core(1, 0b11), Core(0, 0b100), Cache(1, 32768), Package()]);
        for (var length = 0; length <= buffer.Length; length++) CpuTopology.Parse(buffer.AsSpan(0, length));
    }
}

public sealed class MemoryInfoTests
{
    private static SmbiosModule Stick(ulong gb, string type = "DDR5", int speed = 5600, int configured = 5600) =>
        new("DIMM", "BANK 0", gb * 1024 * 1024 * 1024, type, speed, configured, "SODIMM", "Samsung", "M425");

    private static SmbiosData Firmware(int slots, params SmbiosModule[] modules) =>
        SmbiosData.Empty with { MemorySlotCount = slots, Modules = modules };

    [Fact]
    public void InstalledMemoryPrefersWhatWindowsCounts()
    {
        var memory = MemoryInfo.Build(34_000_000_000, 17_000_000_000, 50, 32UL * 1024 * 1024, Firmware(4, Stick(16), Stick(8)));
        Assert.Equal(32UL * 1024 * 1024 * 1024, memory.InstalledBytes);
        Assert.Equal(34_000_000_000UL, memory.UsableBytes);
        Assert.Equal(17_000_000_000UL, memory.UsedBytes);
        Assert.Equal(50, memory.LoadPercent);
    }

    [Fact]
    public void WithoutWindowsCountTheSticksAreAdded() =>
        Assert.Equal(24UL * 1024 * 1024 * 1024, MemoryInfo.Build(25_000_000_000, 10_000_000_000, 60, 0, Firmware(2, Stick(16), Stick(8))).InstalledBytes);

    [Fact]
    public void WithNeitherTheUsableTotalStandsIn() =>
        Assert.Equal(8_000_000_000UL, MemoryInfo.Build(8_000_000_000, 4_000_000_000, 50, 0, SmbiosData.Empty).InstalledBytes);

    [Fact]
    public void TheLoadIsWorkedOutWhenWindowsReportsNone() =>
        Assert.Equal(25, MemoryInfo.Build(8_000_000_000, 6_000_000_000, 0, 0, SmbiosData.Empty).LoadPercent);

    [Fact]
    public void TypeSpeedAndSlotsAreSummedUpForTheCard()
    {
        var memory = MemoryInfo.Build(32_000_000_000, 16_000_000_000, 50, 32UL * 1024 * 1024, Firmware(4, Stick(16), Stick(16)));
        var card = HealthSections.Memory(memory);
        Assert.Equal("32 GB DDR5 · 5600 MT/s · 2 of 4 slots", card.Summary);
        Assert.Equal("Normal", card.Status);
        Assert.Equal(HealthTone.Good, card.Tone);
        Assert.Equal(50, card.BarPercent);
    }

    [Fact]
    public void EightyFivePercentIsHighUsage()
    {
        Assert.Equal("Normal", HealthSections.Memory(MemoryInfo.Build(8_000_000_000, 1_300_000_000, 84, 0, SmbiosData.Empty)).Status);
        var high = HealthSections.Memory(MemoryInfo.Build(8_000_000_000, 1_000_000_000, 85, 0, SmbiosData.Empty));
        Assert.Equal("High usage", high.Status);
        Assert.Equal(HealthTone.Warn, high.Tone);
    }

    [Fact]
    public void TheSlowestStickSetsTheSpeed() =>
        Assert.Equal(4800, MemoryInfo.Build(16_000_000_000, 8_000_000_000, 50, 0, Firmware(2, Stick(8, configured: 5600), Stick(8, configured: 4800))).ConfiguredMts);

    [Fact]
    public void EveryStickGetsItsOwnBlockOfFacts()
    {
        var card = HealthSections.Memory(MemoryInfo.Build(16_000_000_000, 8_000_000_000, 50, 0, Firmware(2, Stick(8), Stick(8, speed: 6400))));
        Assert.Equal(3, card.Groups.Count);
        Assert.Contains(card.Groups[2].Facts, x => x.Label == "Speed" && x.Value == "5600 MT/s (rated 6400 MT/s)");
        Assert.Contains(card.Groups[1].Facts, x => x.Label == "Manufacturer" && x.Value == "Samsung");
    }
}

public sealed class GraphicsInfoTests
{
    [Fact]
    public void TheDriverIsFoundByItsPciIds()
    {
        var drivers = new List<GraphicsInfoReader.DriverKey>
        {
            new("Intel(R) UHD Graphics", @"PCI\VEN_8086&DEV_46A6&SUBSYS_0A101028", "31.0.101.1", "1 Jan 2024", "Intel Corporation"),
            new("NVIDIA GeForce RTX 4060", @"PCI\VEN_10DE&DEV_2882&SUBSYS_0A101028", "31.0.15.5222", "12 Jun 2025", "NVIDIA")
        };
        Assert.Equal("31.0.15.5222", GraphicsInfoReader.MatchDriver(drivers, 0x10DE, 0x2882, "anything")?.Version);
        Assert.Equal("31.0.101.1", GraphicsInfoReader.MatchDriver(drivers, 0x8086, 0x46A6, "")?.Version);
    }

    [Fact]
    public void TheDriverFallsBackToItsDescription()
    {
        var drivers = new List<GraphicsInfoReader.DriverKey> { new("Radeon(TM) Graphics", "", "32.0.1", "", "AMD") };
        Assert.Equal("32.0.1", GraphicsInfoReader.MatchDriver(drivers, 0x1002, 0x1681, "Radeon(TM) Graphics")?.Version);
        Assert.Null(GraphicsInfoReader.MatchDriver(drivers, 0x1002, 0x1681, "Something else"));
    }

    [Theory]
    [InlineData("6-12-2025", "12 Jun 2025")]
    [InlineData("12-31-2024", "31 Dec 2024")]
    [InlineData("garbage", "")]
    [InlineData(null, "")]
    public void DriverDatesAreMonthDayYear(string? text, string expected) => Assert.Equal(expected, GraphicsInfoReader.DriverDate(text));

    [Theory]
    [InlineData(0x10DE, "NVIDIA")]
    [InlineData(0x1002, "AMD")]
    [InlineData(0x8086, "Intel")]
    [InlineData(0x5143, "Qualcomm")]
    [InlineData(0x1414, "Microsoft")]
    [InlineData(0x1234, "")]
    public void VendorsAreNamed(uint id, string expected) => Assert.Equal(expected, GraphicsInfoReader.VendorName(id));

    [Fact]
    public void TheCardWithTheMostMemoryIsThePrimary()
    {
        var integrated = new GpuInfo("Intel UHD Graphics", "Intel", 128UL * 1024 * 1024, 8UL * 1024 * 1024 * 1024, "", "", "");
        var discrete = new GpuInfo("NVIDIA GeForce RTX 4060", "NVIDIA", 8UL * 1024 * 1024 * 1024, 8UL * 1024 * 1024 * 1024, "31.0", "12 Jun 2025", "NVIDIA");
        var graphics = new GraphicsInfo([integrated, discrete], [new("DELL U2723QE", 2560, 1440, 143.98, "DisplayPort")]);
        Assert.Equal("NVIDIA GeForce RTX 4060", graphics.Primary?.Name);
        var card = HealthSections.Graphics(graphics);
        Assert.Equal("NVIDIA GeForce RTX 4060 · 8 GB VRAM · 1 display · 2560 × 1440 at 144 Hz · +1 more graphics adapter", card.Summary);
        Assert.Equal(3, card.Groups.Count);
    }

    [Fact]
    public void BuiltInGraphicsDoNotClaimAFewHundredMegabytesOfVideoMemory()
    {
        var gpu = new GpuInfo("Intel UHD Graphics", "Intel", 128UL * 1024 * 1024, 8UL * 1024 * 1024 * 1024, "", "", "");
        Assert.Equal("Shares system memory", gpu.MemoryText);
        Assert.DoesNotContain(HealthSections.Graphics(new([gpu], [])).Groups[0].Facts, x => x.Label == "Video memory");
    }

    [Theory]
    [InlineData(5, "HDMI")]
    [InlineData(10, "DisplayPort")]
    [InlineData(11, "Built-in")]
    [InlineData(int.MinValue, "Built-in")]
    [InlineData(18, "USB-C (DisplayPort)")]
    [InlineData(99, "")]
    public void ConnectionsAreNamed(int technology, string expected) => Assert.Equal(expected, GraphicsInfoReader.ConnectionName(technology));

    [Fact]
    public void NoZeroHertzOrZeroSizeIsEverShown()
    {
        var display = new DisplayInfo("Display", 0, 0, 0, "");
        Assert.Equal("", display.Mode);
        var card = HealthSections.Graphics(new([], [display]));
        Assert.DoesNotContain("0 Hz", card.Summary);
        Assert.DoesNotContain(card.Groups[0].Facts, x => x.Label is "Resolution" or "Refresh rate");
    }
}

public sealed class NetworkInfoTests
{
    private static NetworkAdapterInfo Adapter(string name, string kind, long speed, string ip, bool gateway = true, bool virtualAdapter = false) =>
        new(name, name + " adapter", kind, speed, [ip], [], gateway ? ["192.168.1.1"] : [], ["1.1.1.1"], "AA:BB:CC:DD:EE:FF", virtualAdapter);

    [Fact]
    public void TheCardSaysWhichConnectionIsInUse()
    {
        var card = HealthSections.Network(NetworkInfoReader.Build([Adapter("Wi-Fi", "Wi-Fi", 866_700_000, "192.168.1.42")]));
        Assert.Equal("Wi-Fi · 867 Mbps · 192.168.1.42", card.Summary);
        Assert.Equal("Connected", card.Status);
        Assert.Equal("Connected over Wi-Fi", card.Headline);
    }

    [Fact]
    public void NoAdapterIsSaidPlainly()
    {
        var card = HealthSections.Network(NetworkInfoReader.Build([]));
        Assert.Equal("No active network connection.", card.Summary);
        Assert.Equal("Offline", card.Status);
        Assert.Empty(card.Groups);
    }

    [Fact]
    public void VirtualAdaptersAreLeftOutWhenRealOnesAreThere()
    {
        var info = NetworkInfoReader.Build([Adapter("vEthernet (WSL)", "Ethernet", 10_000_000_000, "172.20.0.1", false, true), Adapter("Ethernet", "Ethernet", 1_000_000_000, "192.168.1.5")]);
        Assert.Equal("Ethernet", Assert.Single(info.Adapters).Name);
    }

    [Fact]
    public void AVirtualMachinesOnlyAdapterIsKept() =>
        Assert.Single(NetworkInfoReader.Build([Adapter("Ethernet 2", "Ethernet", 10_000_000_000, "10.0.2.15", true, true)]).Adapters);

    [Fact]
    public void TheAdapterWithAGatewayIsThePrimary()
    {
        var info = NetworkInfoReader.Build([Adapter("Ethernet", "Ethernet", 1_000_000_000, "10.0.0.5", gateway: false), Adapter("Wi-Fi", "Wi-Fi", 300_000_000, "192.168.1.42")]);
        Assert.Equal("Wi-Fi", info.Primary?.Name);
        Assert.Equal("+1 more", HealthSections.Network(info).Summary.Split(" · ").Last());
    }

    [Theory]
    [InlineData("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", true)]
    [InlineData("Ethernet", "Intel(R) Ethernet Connection I219-V", false)]
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6E AX211 160MHz", false)]
    [InlineData("Ethernet 3", "TAP-Windows Adapter V9", true)]
    [InlineData("Tailscale", "Tailscale Tunnel", true)]
    [InlineData("Bluetooth Network Connection", "Bluetooth Device (Personal Area Network)", true)]
    public void VirtualAdaptersAreRecognised(string name, string description, bool expected) => Assert.Equal(expected, NetworkInfoReader.IsVirtualAdapter(name, description));

    [Theory]
    [InlineData(NetworkInterfaceType.Wireless80211, "Wi-Fi")]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet")]
    [InlineData(NetworkInterfaceType.GigabitEthernet, "Ethernet")]
    [InlineData(NetworkInterfaceType.Wwanpp, "Mobile broadband")]
    [InlineData(NetworkInterfaceType.Ppp, "Other")]
    public void AdapterKindsAreNamed(NetworkInterfaceType type, string expected) => Assert.Equal(expected, NetworkInfoReader.KindOf(type));
}

public sealed class SystemSummaryTests
{
    internal static SystemSummary Summary(
        string product = "Windows 11 Pro", int build = 26100, string maker = "Dell Inc.", string model = "XPS 15 9530", string boot = "UEFI",
        SecureBootState secure = SecureBootState.Enabled, TpmState tpm = TpmState.Version20) =>
        new(product, "Professional", "24H2", build, 4349, "64-bit", "WORKSTATION", TimeSpan.FromHours(52), maker, model, "XPS", "Dell Inc.", "0KRC4W", "Laptop",
            "Dell Inc.", "1.12.0", "03/14/2024", boot, secure, tpm);

    [Fact]
    public void TheDeviceIsItsMakerAndModelWithoutTheMakerRepeated()
    {
        Assert.Equal("Dell XPS 15 9530", Summary().DeviceName);
        Assert.Equal("Dell XPS 15 9530", Summary(model: "Dell XPS 15 9530").DeviceName);
    }

    [Fact]
    public void TheDeviceFallsBackToTheMotherboardThenTheComputerName()
    {
        Assert.Equal("Dell 0KRC4W", Summary(maker: "", model: "").DeviceName);
        Assert.Equal("WORKSTATION", (Summary(maker: "", model: "") with { BoardManufacturer = "", BoardProduct = "" }).DeviceName);
    }

    [Fact]
    public void TheWindowsLineHasTheEditionVersionBuildAndBits() =>
        Assert.Equal("Windows 11 Pro · 24H2 · Build 26100.4349 · 64-bit", Summary().OsLine);

    [Fact]
    public void UptimeIsPrefixedWithUp() => Assert.Equal("Up 2 days, 4 hours", Summary().UptimeText);

    [Fact]
    public void UefiSecureBootAndTpmTwoMakeItSecure()
    {
        var card = HealthSections.System(Summary());
        Assert.Equal("Secure", card.Status);
        Assert.Equal(HealthTone.Good, card.Tone);
    }

    [Fact]
    public void SomethingKnownToBeOffSaysCheckSecurityInWords()
    {
        var card = HealthSections.System(Summary(secure: SecureBootState.Disabled, tpm: TpmState.NotFound));
        Assert.Equal("Check security", card.Status);
        Assert.Equal(HealthTone.Warn, card.Tone);
        Assert.Contains("Secure Boot", card.Subline);
        Assert.Contains("a TPM", card.Subline);
    }

    [Fact]
    public void SomethingNotReportedIsOnlyInfo()
    {
        var card = HealthSections.System(Summary(secure: SecureBootState.Unavailable, tpm: TpmState.Unavailable));
        Assert.Equal("Info", card.Status);
        Assert.Equal(HealthTone.Neutral, card.Tone);
        Assert.Contains(card.Groups.Single(x => x.Title == "Security").Facts, x => x.Label == "TPM" && x.Value == "Not reported");
    }

    [Fact]
    public void LegacyBiosIsFlaggedAndSaysSecureBootIsNotAvailable()
    {
        var summary = Summary(boot: "Legacy BIOS", secure: SecureBootState.Unavailable);
        Assert.Equal("Check security", HealthSections.System(summary).Status);
        Assert.Equal("Not available with Legacy BIOS", summary.SecureBootText);
    }

    [Fact]
    public void FactsWithNothingToSayAreLeftOutRatherThanShownAsEmpty()
    {
        var card = HealthSections.System(Summary(maker: "", model: "") with { Family = "", BoardManufacturer = "", BoardProduct = "", Chassis = "", BiosVendor = "", BiosVersion = "", BiosDate = "" });
        Assert.DoesNotContain(card.Groups, x => x.Title == "This PC");
        Assert.All(card.Groups.SelectMany(x => x.Facts), x => Assert.False(string.IsNullOrWhiteSpace(x.Value)));
    }
}

public sealed class CpuCardTests
{
    [Fact]
    public void TheCardSaysTheNameCoresAndClock()
    {
        var topology = new CpuTopology(8, 16, 0, 0, 640 * 1024, 8UL * 1024 * 1024, 16UL * 1024 * 1024, 1);
        var card = HealthSections.Processor(new("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics", "AuthenticAMD", "x64", topology, 3800, 5100, "FP7", true));
        Assert.Equal("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics · 8 cores · 16 threads · 3.8 GHz", card.Summary);
        Assert.Contains(card.Groups[0].Facts, x => x.Label == "L3 cache" && x.Value == "16 MB");
        Assert.Contains(card.Groups[0].Facts, x => x.Label == "Max clock" && x.Value == "5.1 GHz");
        Assert.Contains(card.Groups[0].Facts, x => x.Label == "Virtualization" && x.Value == "On in the firmware");
    }

    [Fact]
    public void AZeroClockOrCacheIsNeverShown()
    {
        var card = HealthSections.Processor(new("Some CPU", "", "x64", CpuTopology.Empty, 0, 0, "", null));
        Assert.DoesNotContain("0 MHz", card.Summary);
        Assert.DoesNotContain(card.Groups[0].Facts, x => x.Label is "Base clock" or "Max clock" or "L1 cache" or "L2 cache" or "L3 cache" or "Physical cores");
        Assert.Contains(card.Groups[0].Facts, x => x.Label == "Virtualization" && x.Value == "Not reported");
    }
}
