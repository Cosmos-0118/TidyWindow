using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Tests;

[SupportedOSPlatform("windows")]
public sealed class CpuLoadTests
{
    [Fact]
    public void AnIdleProcessorIsZeroPercent() =>
        // Kernel time includes idle time: 100 ticks of kernel, all of it idle, and nothing in user mode.
        Assert.Equal(0, CpuLoadSampler.ComputePercent(0, 0, 0, 100, 100, 0));

    [Fact]
    public void ABusyProcessorIsOneHundredPercent() =>
        Assert.Equal(100, CpuLoadSampler.ComputePercent(0, 0, 0, 0, 60, 40));

    [Fact]
    public void KernelTimeIncludesIdleTimeSoOnlyTheRestIsBusy()
    {
        // Total 200 (100 kernel + 100 user), idle 50 of the kernel's: 150 busy.
        Assert.Equal(75, CpuLoadSampler.ComputePercent(0, 0, 0, 50, 100, 100));
        // The change since the earlier sample is what counts, not the totals.
        Assert.Equal(75, CpuLoadSampler.ComputePercent(1000, 5000, 3000, 1050, 5100, 3100));
    }

    [Theory]
    [InlineData(1UL, 3UL, 67)]   // 2 busy of 3 is 66.7%, rounded to 67
    [InlineData(2UL, 3UL, 33)]   // 1 busy of 3 is 33.3%, rounded to 33
    [InlineData(1UL, 8UL, 88)]   // 87.5 rounds away from the lower number
    public void ThePercentIsRoundedToAWholeNumber(ulong idle, ulong total, int expected) =>
        Assert.Equal(expected, CpuLoadSampler.ComputePercent(0, 0, 0, idle, total, 0));

    [Fact]
    public void NoTimePassingIsZeroNotADivisionByZero() =>
        Assert.Equal(0, CpuLoadSampler.ComputePercent(10, 20, 30, 10, 20, 30));

    [Fact]
    public void ACounterThatWentBackwardsIsZeroNotAHugeNumber()
    {
        Assert.Equal(0, CpuLoadSampler.ComputePercent(100, 500, 500, 100, 400, 600));
        Assert.Equal(0, CpuLoadSampler.ComputePercent(100, 500, 500, 50, 600, 600));
    }

    [Fact]
    public void MoreIdleTimeThanTotalNeverGivesANegativePercent() =>
        Assert.Equal(0, CpuLoadSampler.ComputePercent(0, 0, 0, 500, 100, 0));

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheFirstSampleOnlySetsTheBaselineAndSaysNothing()
    {
        var sampler = new CpuLoadSampler();
        Assert.Null(sampler.Advance(100, 1000, 500));
        Assert.Equal(75, sampler.Advance(150, 1100, 600));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ASampleWithNoTickBetweenKeepsTheBaseline()
    {
        var sampler = new CpuLoadSampler();
        sampler.Advance(0, 0, 0);
        Assert.Null(sampler.Advance(0, 0, 0));
        // The baseline is still the first one, so the next real sample covers the whole span.
        Assert.Equal(50, sampler.Advance(100, 200, 0));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ResetStartsAMeasurementAgain()
    {
        var sampler = new CpuLoadSampler();
        sampler.Advance(0, 0, 0);
        sampler.Advance(10, 100, 0);
        sampler.Reset();
        Assert.Null(sampler.Advance(10, 100, 0));
    }
}

[SupportedOSPlatform("windows")]
public sealed class LiveMemoryTests
{
    private static MemoryInfo Known() => SampleSnapshots.Full().Memory.Value!;

    [Fact]
    public void LiveNumbersReplaceTheMovingOnesAndKeepEverythingTheFirmwareSaid()
    {
        var before = Known() with { MaxSupportedBytes = 64UL * Gems.Gb, ErrorCorrection = "None" };
        var after = MemoryInfo.ApplyStatus(before, 34_000_000_000, 9_000_000_000, 74, 50_000_000_000, 20_000_000_000);

        Assert.Equal(74, after.LoadPercent);
        Assert.Equal(9_000_000_000UL, after.AvailableBytes);
        Assert.Equal(34_000_000_000UL, after.UsableBytes);
        Assert.Equal(50_000_000_000UL, after.CommitTotalBytes);
        Assert.Equal(20_000_000_000UL, after.CommitAvailableBytes);

        Assert.Equal(before.InstalledBytes, after.InstalledBytes);
        Assert.Equal(before.SlotCount, after.SlotCount);
        Assert.Same(before.Modules, after.Modules);
        Assert.Equal(64UL * Gems.Gb, after.MaxSupportedBytes);
        Assert.Equal("None", after.ErrorCorrection);
        Assert.Equal("DDR5", after.Type);
    }

    [Fact]
    public void AvailableMemoryNeverExceedsWhatIsUsable()
    {
        var after = MemoryInfo.ApplyStatus(Known(), 16_000_000_000, 99_000_000_000, 0, 20_000_000_000, 90_000_000_000);
        Assert.Equal(after.UsableBytes, after.AvailableBytes);
        Assert.Equal(after.CommitTotalBytes, after.CommitAvailableBytes);
        Assert.Equal(0, after.LoadPercent);
    }

    [Fact]
    public void ALoadWindowsDoesNotSayIsWorkedOutFromTheNumbers()
    {
        var after = MemoryInfo.ApplyStatus(Known(), 10_000, 2_500, 0, 0, 0);
        Assert.Equal(75, after.LoadPercent);
    }

    [Fact]
    public void ApplyingTheSameLiveNumbersChangesNothing()
    {
        var snapshot = SampleSnapshots.Full();
        Assert.Same(snapshot, snapshot.WithMemory(snapshot.Memory.Value! with { }));
    }

    [Fact]
    public void ALiveMemoryNumberReachesTheMemoryCardAndNoOtherPart()
    {
        var snapshot = SampleSnapshots.Full();
        var live = MemoryInfo.ApplyStatus(snapshot.Memory.Value!, 34_000_000_000, 5_000_000_000, 85, 0, 0);
        var patched = snapshot.WithMemory(live);
        Assert.Equal("High usage", HealthSections.Memory(patched.Memory.Value!).Status);
        Assert.Same(snapshot.Cpu, patched.Cpu);
        Assert.Same(snapshot.Storage, patched.Storage);
        Assert.Same(snapshot.Network, patched.Network);
    }

    [Fact]
    public void TheMemoryRowInTheListSaysHowMuchIsInUse()
    {
        var memory = HealthSections.Memory(SampleSnapshots.Full().Memory.Value!);
        Assert.StartsWith("32 GB DDR5 · ", memory.ListLine);
        Assert.Contains(" in use (44%)", memory.ListLine);
        // The big number does not change, so every earlier assertion about the card still holds.
        Assert.Equal("32 GB DDR5", memory.Metric);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ReadingLiveOnThisPcWorksWithoutAdministratorPermissionAndKeepsTheSticks()
    {
        var before = Known();
        var live = MemoryInfoReader.ReadLive(before);
        Assert.True(live.UsableBytes > 0);
        Assert.InRange(live.LoadPercent, 1, 100);
        Assert.True(live.AvailableBytes <= live.UsableBytes);
        Assert.Equal(before.InstalledBytes, live.InstalledBytes);
        Assert.Same(before.Modules, live.Modules);
    }
}

[SupportedOSPlatform("windows")]
public sealed class LiveBatteryTests
{
    private static BatteryReading Static() =>
        new("Primary", "SMP", "Lithium-ion", 50_000, 45_000, 120, false) { ManufactureDate = "4 Mar 2023", PowerStateText = "Plugged in", CurrentCapacity = 45_000 };

    [Fact]
    public void ALiveStatusUpdatesWhatMovesAndKeepsWhatTheBatteryIs()
    {
        var after = WindowsBatteryReader.WithStatus(Static(), 0x1 | 0x4, 30_000, 12_300, 42_500);

        Assert.Equal("Charging", after.PowerStateText);
        Assert.Equal(30_000, after.CurrentCapacity);
        Assert.Equal(42_500, after.RateMilliwatts);
        Assert.Equal(12_300, after.VoltageMillivolts);
        Assert.Equal("+42.5 W (charging)", after.PowerRateText);

        Assert.Equal("Primary", after.Name);
        Assert.Equal("SMP", after.Manufacturer);
        Assert.Equal("Lithium-ion", after.Chemistry);
        Assert.Equal(50_000, after.DesignCapacity);
        Assert.Equal(45_000, after.FullChargeCapacity);
        Assert.Equal(120, after.CycleCount);
        Assert.Equal("4 Mar 2023", after.ManufactureDate);
        Assert.Equal(90, Math.Round(after.HealthPercent!.Value));
    }

    [Fact]
    public void ADriverThatGivesOnlyTheSizeOfThePowerIsReadAsDischargingWhenItSaysSo()
    {
        var after = WindowsBatteryReader.WithStatus(Static(), 0x2, 20_000, 11_800, 11_400);
        Assert.Equal("Discharging", after.PowerStateText);
        Assert.Equal(-11_400, after.RateMilliwatts);
        Assert.Equal("-11.4 W (discharging)", after.PowerRateText);
    }

    [Fact]
    public void WhatTheBatteryDoesNotSayStaysUnsaid()
    {
        var after = WindowsBatteryReader.WithStatus(Static(), 0x1, uint.MaxValue, 0, int.MinValue);
        Assert.Equal("Plugged in", after.PowerStateText);
        Assert.Null(after.CurrentCapacity);
        Assert.Null(after.RateMilliwatts);
        Assert.Null(after.VoltageMillivolts);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AskingForALiveStatusBeforeAnythingWasReadIsAnAnswerOfNull() =>
        Assert.Null(new WindowsBatteryReader().ReadLiveStatus([Static()]));

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ALiveStatusOnThisPcKeepsEveryStaticValueOfEachBattery()
    {
        var reader = new WindowsBatteryReader();
        var first = reader.Read();
        var live = reader.ReadLiveStatus(first);
        if (first.Count == 0) { Assert.Null(live); return; }

        Assert.NotNull(live);
        Assert.Equal(first.Count, live.Count);
        for (var i = 0; i < first.Count; i++)
        {
            Assert.Equal(first[i].DesignCapacity, live[i].DesignCapacity);
            Assert.Equal(first[i].FullChargeCapacity, live[i].FullChargeCapacity);
            Assert.Equal(first[i].Chemistry, live[i].Chemistry);
            Assert.Equal(first[i].Manufacturer, live[i].Manufacturer);
            Assert.Equal(first[i].ManufactureDate, live[i].ManufactureDate);
            Assert.Equal(first[i].CycleCount, live[i].CycleCount);
        }
    }
}

[SupportedOSPlatform("windows")]
public sealed class LiveNetworkTests
{
    [Fact]
    public void BytesBetweenTwoLooksBecomeBitsPerSecond()
    {
        Assert.Equal(8000, NetworkLiveSampler.BitsPerSecond(1000, 3000, 2));
        Assert.Equal(0, NetworkLiveSampler.BitsPerSecond(5000, 5000, 1.5));
        Assert.Equal(16_000_000, NetworkLiveSampler.BitsPerSecond(0, 1_000_000, 0.5));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void NoTimeOrNegativeTimeIsNoRate(double seconds) =>
        Assert.Null(NetworkLiveSampler.BitsPerSecond(10, 1000, seconds));

    [Fact]
    public void ACounterThatWentBackwardsIsNoRateSoNoSpikeIsShown() =>
        Assert.Null(NetworkLiveSampler.BitsPerSecond(1_000_000, 10, 2));

    [Theory]
    [InlineData(0, "Idle")]
    [InlineData(999, "Idle")]
    [InlineData(1000, "1 Kbps")]
    [InlineData(480_000, "480 Kbps")]
    [InlineData(999_700, "1.0 Mbps")]
    [InlineData(14_200_000, "14.2 Mbps")]
    [InlineData(1_800_000, "1.8 Mbps")]
    [InlineData(1_250_000_000, "1.25 Gbps")]
    public void SpeedsAreSaidTheWayPeopleReadThem(double bits, string expected) => Assert.Equal(expected, HealthFormat.Throughput(bits));

    private static SystemSnapshot WithWifi(int signal)
    {
        var adapter = new NetworkAdapterInfo("Wi-Fi", "Intel Wi-Fi 6E AX211", "Wi-Fi", 866_700_000, ["192.168.1.42"], [], ["192.168.1.1"], ["1.1.1.1"], "AA:BB:CC:DD:EE:FF", false)
        {
            Wifi = new("Home", signal, "Wi-Fi 6", "5 GHz", 36, "WPA2-Personal"),
            Id = "{11111111-2222-3333-4444-555555555555}"
        };
        return SampleSnapshots.Full() with { Network = SectionResult<NetworkInfo>.Ok(NetworkInfoReader.Build([adapter])) };
    }

    [Fact]
    public void TheNetworkCardHasNoSpeedsUntilTheyAreMeasured()
    {
        var facts = HealthSections.Network(SampleSnapshots.Full().Network.Value!).Groups.SelectMany(x => x.Facts).Select(x => x.Label).ToList();
        Assert.DoesNotContain("Download", facts);
        Assert.DoesNotContain("Upload", facts);
    }

    [Fact]
    public void ALiveReadingPutsDownloadAndUploadUnderTheLinkSpeedAndTheSignalIsRefreshed()
    {
        var patched = WithWifi(50).WithNetwork(new("{11111111-2222-3333-4444-555555555555}", 14_200_000, 1_800_000, 88));
        var card = HealthSections.Network(patched.Network.Value!);
        Assert.Equal("14.2 Mbps", Gems.Fact(card, "Download"));
        Assert.Equal("1.8 Mbps", Gems.Fact(card, "Upload"));
        Assert.Equal("88% (Excellent)", Gems.Fact(card, "Signal"));
        var labels = card.Groups[0].Facts.Select(x => x.Label).ToList();
        Assert.Equal(labels.IndexOf("Link speed") + 1, labels.IndexOf("Download"));
        // Nothing about the adapter itself moved.
        Assert.Equal("867 Mbps", Gems.Fact(card, "Link speed"));
        Assert.Equal("Home", Gems.Fact(card, "Wi-Fi network"));
    }

    [Fact]
    public void AReadingForAnotherAdapterIsIgnored()
    {
        var snapshot = WithWifi(50);
        Assert.Same(snapshot, snapshot.WithNetwork(new("{99999999-9999-9999-9999-999999999999}", 1e6, 1e6, 10)));
    }

    [Fact]
    public void TheSameReadingTwiceChangesNothing()
    {
        var once = WithWifi(50).WithNetwork(new("{11111111-2222-3333-4444-555555555555}", 14_200_000, 1_800_000, 50));
        Assert.Same(once, once.WithNetwork(new("{11111111-2222-3333-4444-555555555555}", 14_200_000, 1_800_000, 50)));
    }

    [Fact]
    public void ASampleThatCouldNotMeasureYetKeepsTheSpeedsAlreadyShown()
    {
        var once = WithWifi(50).WithNetwork(new("{11111111-2222-3333-4444-555555555555}", 14_200_000, 1_800_000, null));
        var again = once.WithNetwork(new("{11111111-2222-3333-4444-555555555555}", null, null, 70));
        var adapter = again.Network.Value!.Primary!;
        Assert.Equal(14_200_000, adapter.DownloadBitsPerSecond);
        Assert.Equal(70, adapter.Wifi!.SignalPercent);
    }

    [Fact]
    public void TakingTheSpeedsOffLeavesTheRestOfTheCard()
    {
        var measured = WithWifi(50).WithNetwork(new("{11111111-2222-3333-4444-555555555555}", 1e6, 1e6, null));
        var cleared = measured.WithoutNetworkThroughput();
        Assert.False(Gems.Has(HealthSections.Network(cleared.Network.Value!), "Download"));
        Assert.Equal("867 Mbps", Gems.Fact(HealthSections.Network(cleared.Network.Value!), "Link speed"));
        Assert.Same(cleared, cleared.WithoutNetworkThroughput());
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheSignalIsReadFromTheConnectionAttributesAlone()
    {
        var connection = new byte[604];
        BitConverter.TryWriteBytes(connection.AsSpan(0, 4), 1);
        BitConverter.TryWriteBytes(connection.AsSpan(576, 4), 77u);
        Assert.Equal(77, WifiReader.SignalOf(connection));
        BitConverter.TryWriteBytes(connection.AsSpan(576, 4), 250u);
        Assert.Equal(100, WifiReader.SignalOf(connection));
        BitConverter.TryWriteBytes(connection.AsSpan(0, 4), 0);
        Assert.Null(WifiReader.SignalOf(connection));
        Assert.Null(WifiReader.SignalOf(new byte[10]));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheInterfaceTableAgreesWithWhatDotNetSays()
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => x.OperationalStatus == OperationalStatus.Up && x.NetworkInterfaceType != NetworkInterfaceType.Loopback && x.GetIPStatistics().BytesReceived > 0);
        if (adapter is null) return;

        // The counters only ever go up, so what the interface table says must lie between two looks taken by .NET around it.
        var before = adapter.GetIPStatistics();
        var found = NetworkLiveSampler.ReadOctets(adapter.Id, out var received, out var sent);
        var after = adapter.GetIPStatistics();
        Assert.True(found);
        Assert.InRange(received, (ulong)before.BytesReceived, (ulong)after.BytesReceived);
        Assert.InRange(sent, (ulong)before.BytesSent, (ulong)after.BytesSent);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void MeasuringTheMainConnectionOnThisPcRunsCleanly()
    {
        var primary = NetworkInfoReader.Read().Primary;
        if (primary is null) return;
        Assert.NotEqual("", primary.Id);

        var sampler = new NetworkLiveSampler();
        // The first sample only sets the baseline.
        Assert.Null(sampler.Sample(primary.Id, primary.Kind == "Wi-Fi"));
        Thread.Sleep(300);
        var reading = sampler.Sample(primary.Id, primary.Kind == "Wi-Fi");
        Assert.NotNull(reading);
        Assert.True(reading.DownloadBitsPerSecond >= 0);
        Assert.True(reading.UploadBitsPerSecond >= 0);
        if (primary.Kind != "Wi-Fi") Assert.Null(reading.SignalPercent);
    }
}

[SupportedOSPlatform("windows")]
public sealed class LiveStorageTests
{
    private static StorageInfo Sample(ulong free, int? celsius, string path = @"\\?\disk#1") =>
        new([new("Samsung SSD 990 PRO 1TB", "4B2QJXD7", "NVMe", 1_000_204_886_016, true, true, false, celsius, null) { DevicePath = path }],
            [new("C:", "Windows", "NTFS", 476 * Gems.Gb, free)], "C:");

    [Fact]
    public void LiveFreeSpaceAndTemperatureReplaceTheOldOnes()
    {
        var before = Sample(182 * Gems.Gb, 40);
        var after = before.WithLiveFrom(Sample(150 * Gems.Gb, 47));
        Assert.Equal(150 * Gems.Gb, after.Volumes[0].FreeBytes);
        Assert.Equal(47, after.Drives[0].Temperature);
        // What was read once stays.
        Assert.Equal("Windows", after.Volumes[0].Label);
        Assert.Equal(476 * Gems.Gb, after.Volumes[0].TotalBytes);
        Assert.Equal("4B2QJXD7", after.Drives[0].Firmware);
    }

    [Fact]
    public void NothingNewAnswersTheSameObject()
    {
        var before = Sample(182 * Gems.Gb, 40);
        Assert.Same(before, before.WithLiveFrom(Sample(182 * Gems.Gb, 40)));
    }

    [Fact]
    public void ADriveWithoutAPathIsNotMatchedToAnother()
    {
        var before = Sample(182 * Gems.Gb, 40, "");
        Assert.Same(before, before.WithLiveFrom(Sample(182 * Gems.Gb, 55, "")));
    }

    [Fact]
    public void TheStorageCardShowsTheNewNumbersInPlaceOfTheOldWithTheSameFacts()
    {
        var snapshot = SampleSnapshots.Full() with { Storage = SectionResult<StorageInfo>.Ok(Sample(182 * Gems.Gb, 40)) };
        var patched = snapshot.WithStorage(Sample(100 * Gems.Gb, 52));
        var before = HealthSections.Storage(snapshot.Storage.Value!);
        var after = HealthSections.Storage(patched.Storage.Value!);
        Assert.Equal("40 °C", Gems.Fact(before, "Temperature"));
        Assert.Equal("52 °C", Gems.Fact(after, "Temperature"));
        Assert.NotEqual(Gems.Fact(before, "Free"), Gems.Fact(after, "Free"));
        Assert.Equal(before.Groups.Select(x => x.Facts.Select(f => f.Label)), after.Groups.Select(x => x.Facts.Select(f => f.Label)));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ReadingLiveOnThisPcKeepsTheDrivesAndVolumesAndNeedsNoAdministratorPermission()
    {
        var first = StorageInfoReader.Read();
        var live = StorageInfoReader.ReadLive(first);
        Assert.Equal(first.Volumes.Select(x => x.Letter), live.Volumes.Select(x => x.Letter));
        Assert.Equal(first.Volumes.Select(x => x.TotalBytes), live.Volumes.Select(x => x.TotalBytes));
        Assert.Equal(first.Drives.Select(x => x.Model), live.Drives.Select(x => x.Model));
        Assert.Equal(first.Drives.Select(x => x.SerialNumber), live.Drives.Select(x => x.SerialNumber));
        Assert.Equal(first.Volumes.Select(x => x.BitLocker), live.Volumes.Select(x => x.BitLocker));
    }
}

[SupportedOSPlatform("windows")]
public sealed class LiveCardTests
{
    [Fact]
    public void AProcessorThatWasNeverSampledSaysNothingAboutUsage()
    {
        var card = HealthSections.Processor(SampleSnapshots.Full().Cpu.Value!);
        Assert.False(Gems.Has(card, "Utilization"));
        Assert.Null(card.Groups[0].BarPercent);
        Assert.Equal("", card.ListLine);
        Assert.Equal(HealthTone.Neutral, card.Tone);
        Assert.Equal("Info", card.Status);
    }

    [Fact]
    public void AProcessorWithAUsageShowsABarAndAUtilizationRowRightAfterTheModel()
    {
        var cpu = SampleSnapshots.Full().Cpu.Value! with { UsagePercent = 12 };
        var card = HealthSections.Processor(cpu);
        var group = card.Groups[0];
        Assert.Equal(12, group.BarPercent);
        Assert.Equal("12% in use", group.BarLabel);
        Assert.Equal("12%", Gems.Fact(card, "Utilization"));
        Assert.Equal(["Model", "Utilization"], group.Facts.Take(2).Select(x => x.Label));
        Assert.Equal("13th Gen Intel Core i7-13700H · 12% in use", card.ListLine);
        // Everything the card said before still holds.
        var plain = HealthSections.Processor(SampleSnapshots.Full().Cpu.Value!);
        Assert.Equal(plain.Metric, card.Metric);
        Assert.Equal(plain.Status, card.Status);
        Assert.Equal(plain.Tone, card.Tone);
        Assert.Equal(plain.Stats.Select(x => x.Value), card.Stats.Select(x => x.Value));
    }

    [Fact]
    public void AZeroUsageIsShownAsZeroOnceItHasBeenMeasured() =>
        Assert.Equal("0%", Gems.Fact(HealthSections.Processor(SampleSnapshots.Full().Cpu.Value! with { UsagePercent = 0 }), "Utilization"));

    [Fact]
    public void TheCpuUsagePatchChangesOnlyTheProcessorPart()
    {
        var snapshot = SampleSnapshots.Full();
        var patched = snapshot.WithCpuUsage(40);
        Assert.Equal(40, patched.Cpu.Value!.UsagePercent);
        Assert.Same(snapshot.Memory, patched.Memory);
        Assert.Same(patched, patched.WithCpuUsage(40));
    }

    [Fact]
    public void UptimeChangesOnlyWhenItsWordsWould()
    {
        var snapshot = SampleSnapshots.Full();
        var uptime = snapshot.System.Value!.Uptime;
        // 52 hours says "2 days, 4 hours": thirty seconds later says the same.
        Assert.Same(snapshot, snapshot.WithUptime(uptime + TimeSpan.FromSeconds(30)));
        Assert.Same(snapshot, snapshot.WithUptime(uptime + TimeSpan.FromMinutes(20)));
        var moved = snapshot.WithUptime(uptime + TimeSpan.FromHours(1));
        Assert.NotSame(snapshot, moved);
        Assert.Contains("2 days, 5 hours", HealthSections.Summary(moved).UptimeText);
    }

    [Fact]
    public void TheListLineOfAMemoryCardAndOfAProcessorCardAreWhatTheOverviewShows()
    {
        var snapshot = SampleSnapshots.Full().WithCpuUsage(7);
        var sections = HealthSections.Build(snapshot);
        Assert.Contains("7% in use", sections.Single(x => x.Id == HealthSectionId.Processor).ListLine);
        Assert.Contains("in use", sections.Single(x => x.Id == HealthSectionId.Memory).ListLine);
        Assert.Equal("", sections.Single(x => x.Id == HealthSectionId.Graphics).ListLine);
    }

    [Fact]
    public void TwoCardsThatLookTheSameAreTheSameContentAndOneThatMovedIsNot()
    {
        var snapshot = SampleSnapshots.Full();
        var a = HealthSections.Memory(snapshot.Memory.Value!);
        var b = HealthSections.Memory(snapshot.Memory.Value! with { });
        Assert.True(HealthSections.SameContent(a, b));
        Assert.False(HealthSections.SameContent(a, HealthSections.Memory(MemoryInfo.ApplyStatus(snapshot.Memory.Value!, 34_000_000_000, 1_000_000_000, 97, 0, 0))));
    }
}

[SupportedOSPlatform("windows")]
public sealed class LivePageStateTests
{
    private sealed class FakeReader : ISystemInfoReader
    {
        public TaskCompletionSource? Gate;

        public SystemSnapshot Read(DateTime now, CancellationToken cancel)
        {
            Gate?.Task.Wait(cancel);
            return SampleSnapshots.Full(now);
        }
    }

    private static async Task<HealthPageState> Loaded()
    {
        var state = new HealthPageState(new FakeReader());
        await state.EnsureLoadedAsync();
        return state;
    }

    [Fact]
    public void ALivePatchBeforeTheFirstReadIsIgnored()
    {
        var state = new HealthPageState(new FakeReader());
        var raised = 0;
        state.LiveChanged += () => raised++;
        Assert.False(state.ApplyLive(s => s.WithCpuUsage(10)));
        Assert.Null(state.Snapshot);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task ALivePatchRebuildsOnlyTheCardItChangedAndTellsTheScreenOnce()
    {
        var state = await Loaded();
        var before = state.Sections;
        var full = 0;
        var live = 0;
        state.Changed += () => full++;
        state.LiveChanged += () => live++;
        var takenAt = state.Snapshot!.TakenAt;

        Assert.True(state.ApplyLive(s => s.WithCpuUsage(33)));

        Assert.Equal(1, live);
        Assert.Equal(0, full);
        Assert.Equal("33%", Gems.Fact(state.Section(HealthSectionId.Processor)!, "Utilization"));
        foreach (var section in before.Where(x => x.Id != HealthSectionId.Processor))
            Assert.Same(section, state.Section(section.Id));
        Assert.Equal(takenAt, state.Snapshot!.TakenAt);
        Assert.Equal(HealthLoad.Loaded, state.Load);
    }

    [Fact]
    public async Task AValueThatIsTheSameAsBeforeRaisesNothing()
    {
        var state = await Loaded();
        state.ApplyLive(s => s.WithCpuUsage(33));
        var live = 0;
        state.LiveChanged += () => live++;
        Assert.False(state.ApplyLive(s => s.WithCpuUsage(33)));
        Assert.False(state.ApplyLive(s => s));
        Assert.Equal(0, live);
    }

    [Fact]
    public async Task TheMemoryCardMovesWithTheMemoryAndNothingElseDoes()
    {
        var state = await Loaded();
        var processor = state.Section(HealthSectionId.Processor);
        var storage = state.Section(HealthSectionId.Storage);
        var live = MemoryInfo.ApplyStatus(state.Snapshot!.Memory.Value!, 34_000_000_000, 4_000_000_000, 88, 0, 0);
        Assert.True(state.ApplyLive(s => s.WithMemory(live)));
        Assert.Equal("High usage", state.Section(HealthSectionId.Memory)!.Status);
        Assert.Same(processor, state.Section(HealthSectionId.Processor));
        Assert.Same(storage, state.Section(HealthSectionId.Storage));
    }

    [Fact]
    public async Task UptimeMovesTheSystemCardAndTheHeaderOnlyWhenTheMinuteTextChanges()
    {
        var state = await Loaded();
        var uptime = state.Snapshot!.System.Value!.Uptime;
        var live = 0;
        state.LiveChanged += () => live++;
        var header = state.Summary;

        Assert.False(state.ApplyLive(s => s.WithUptime(uptime + TimeSpan.FromSeconds(40))));
        Assert.Equal(0, live);
        Assert.Same(header, state.Summary);

        Assert.True(state.ApplyLive(s => s.WithUptime(uptime + TimeSpan.FromHours(1))));
        Assert.Equal(1, live);
        Assert.NotSame(header, state.Summary);
        Assert.Contains("2 days, 5 hours", state.Summary!.UptimeText);
        Assert.Equal("2 days, 5 hours", Gems.Fact(state.Section(HealthSectionId.System)!, "Uptime"));
    }

    [Fact]
    public async Task ALivePatchIsIgnoredWhileAFullReadIsRunning()
    {
        var reader = new FakeReader();
        var state = new HealthPageState(reader);
        await state.EnsureLoadedAsync();
        reader.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = state.RefreshAsync();
        Assert.True(state.IsBusy);

        Assert.False(state.ApplyLive(s => s.WithCpuUsage(90)));
        Assert.Null(state.Snapshot!.Cpu.Value!.UsagePercent);

        reader.Gate.SetResult();
        await refresh;
        Assert.False(state.IsBusy);
        // A full read starts from what was read, not from a live number that landed before it.
        Assert.Null(state.Snapshot!.Cpu.Value!.UsagePercent);
    }

    [Fact]
    public async Task TheConnectionsSpeedsAreTakenOffWhenItsDetailsClose()
    {
        var state = await Loaded();
        Assert.True(state.OpenSection(HealthSectionId.Network));
        Assert.True(state.ApplyLive(s => s.WithNetwork(new("", 5_000_000, 1_000_000, null))));
        Assert.Equal("5.0 Mbps", Gems.Fact(state.Section(HealthSectionId.Network)!, "Download"));

        state.Back();

        Assert.False(Gems.Has(state.Section(HealthSectionId.Network)!, "Download"));
        Assert.False(Gems.Has(state.Section(HealthSectionId.Network)!, "Upload"));
    }

    [Fact]
    public async Task OpeningAnotherCardsDetailsAlsoTakesTheSpeedsOff()
    {
        var state = await Loaded();
        state.OpenSection(HealthSectionId.Network);
        state.ApplyLive(s => s.WithNetwork(new("", 5_000_000, 1_000_000, null)));
        state.OpenSection(HealthSectionId.Memory);
        Assert.False(Gems.Has(state.Section(HealthSectionId.Network)!, "Download"));
    }

    [Fact]
    public async Task ALivePatchDoesNotTouchWhichCardIsOpen()
    {
        var state = await Loaded();
        state.OpenSection(HealthSectionId.Processor);
        state.ApplyLive(s => s.WithCpuUsage(12));
        Assert.Equal(HealthSectionId.Processor, state.Open);
    }

    [Fact]
    public async Task ACopyTakenAfterALivePatchHasTheLiveNumber()
    {
        var state = await Loaded();
        state.ApplyLive(s => s.WithCpuUsage(61));
        Assert.Contains("61%", state.CopyText(null));
    }

    [Fact]
    public void CpuMemoryAndNetworkSamplersRunCleanlyOnThisPcWithoutAdministratorPermission()
    {
        var cpu = new CpuLoadSampler();
        Assert.Null(cpu.Sample());
        Thread.Sleep(250);
        var percent = cpu.Sample();
        Assert.True(percent is null or >= 0 and <= 100);

        var memory = MemoryInfoReader.ReadLive(SampleSnapshots.Full().Memory.Value!);
        Assert.True(memory.UsableBytes > 0);

        var network = new NetworkLiveSampler();
        var primary = NetworkInfoReader.Read().Primary;
        if (primary is { Id.Length: > 0 }) Assert.True(network.Prime(primary.Id));
        network.Reset();
    }
}
