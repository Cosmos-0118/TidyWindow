using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Tests;

internal static class SampleSnapshots
{
    private const ulong Gb = 1024UL * 1024 * 1024;

    public static SystemSnapshot Full(DateTime? at = null)
    {
        var topology = new CpuTopology(14, 20, 6, 8, 1_200_000, 11_534_336, 25_165_824, 1);
        var sticks = new List<SmbiosModule>
        {
            new("DIMM A1", "BANK 0", 16 * Gb, "DDR5", 5600, 5600, "SODIMM", "Samsung", "M425"),
            new("DIMM B1", "BANK 1", 16 * Gb, "DDR5", 5600, 5600, "SODIMM", "Samsung", "M425")
        };
        var memory = MemoryInfo.Build(34_000_000_000, 19_000_000_000, 44, 32UL * 1024 * 1024, SmbiosData.Empty with { MemorySlotCount = 4, Modules = sticks });
        var gpu = new GpuInfo("NVIDIA GeForce RTX 4060", "NVIDIA", 8 * Gb, 16 * Gb, "31.0.15.5222", "12 Jun 2025", "NVIDIA");
        var storage = new StorageInfo([new("Samsung SSD 990 PRO 1TB", "4B2QJXD7", "NVMe", 1_000_204_886_016, true, true, false, 40, null)], [new("C:", "Windows", "NTFS", 476 * Gb, 182 * Gb)], "C:");
        var network = NetworkInfoReader.Build([new("Wi-Fi", "Intel Wi-Fi 6E AX211", "Wi-Fi", 866_700_000, ["192.168.1.42"], ["fe80::1 (this network only)"], ["192.168.1.1"], ["1.1.1.1"], "AA:BB:CC:DD:EE:FF", false)]);
        return new(at ?? new DateTime(2026, 12, 4, 10, 30, 0),
            SectionResult<SystemSummary>.Ok(SystemSummaryTests.Summary()),
            SectionResult<CpuInfo>.Ok(new("13th Gen Intel(R) Core(TM) i7-13700H", "GenuineIntel", "x64", topology, 2400, 5000, "U3E1", true)),
            SectionResult<MemoryInfo>.Ok(memory),
            SectionResult<GraphicsInfo>.Ok(new([gpu], [new("DELL U2723QE", 2560, 1440, 143.98, "DisplayPort")])),
            SectionResult<StorageInfo>.Ok(storage),
            SectionResult<NetworkInfo>.Ok(network));
    }
}

public sealed class HealthSectionTests
{
    [Fact]
    public void EveryCardHasAWordForItsState()
    {
        foreach (var section in HealthSections.Build(SampleSnapshots.Full()))
        {
            Assert.False(string.IsNullOrWhiteSpace(section.Status), section.Title);
            Assert.False(string.IsNullOrWhiteSpace(section.Summary), section.Title);
            Assert.False(string.IsNullOrWhiteSpace(section.Headline), section.Title);
            Assert.NotEmpty(section.Groups);
        }
    }

    [Fact]
    public void TheCardsComeInTheOrderTheyAreShown() =>
        Assert.Equal([HealthSectionId.System, HealthSectionId.Processor, HealthSectionId.Memory, HealthSectionId.Graphics, HealthSectionId.Storage, HealthSectionId.Network],
            HealthSections.Build(SampleSnapshots.Full()).Select(x => x.Id));

    [Fact]
    public void APartThatCouldNotBeReadIsUnavailableWithItsReasonAndTheRestStillShow()
    {
        var snapshot = SampleSnapshots.Full() with { Graphics = SectionResult<GraphicsInfo>.Fail("The graphics driver did not answer.") };
        var sections = HealthSections.Build(snapshot);
        var graphics = sections.Single(x => x.Id == HealthSectionId.Graphics);
        Assert.Equal("Unavailable", graphics.Status);
        Assert.Equal(HealthTone.Neutral, graphics.Tone);
        Assert.Contains("The graphics driver did not answer.", graphics.Subline);
        Assert.Empty(graphics.Groups);
        Assert.Equal("Normal", sections.Single(x => x.Id == HealthSectionId.Memory).Status);
    }

    [Fact]
    public void ThePcSummaryHasTheDeviceWindowsUptimeAndTheGlanceableNumbers()
    {
        var summary = HealthSections.Summary(SampleSnapshots.Full());
        Assert.Equal("Dell XPS 15 9530", summary.DeviceName);
        Assert.Equal("WORKSTATION", summary.ComputerName);
        Assert.Equal("Windows 11 Pro · 24H2 · Build 26100.4349 · 64-bit", summary.OsLine);
        Assert.Equal("Up 2 days, 4 hours", summary.UptimeText);
        Assert.Equal([HealthSectionId.Processor, HealthSectionId.Memory, HealthSectionId.Graphics, HealthSectionId.Storage], summary.Specs.Select(x => x.Id));
        Assert.Equal(["13th Gen Intel Core i7-13700H", "32 GB DDR5", "NVIDIA GeForce RTX 4060", "1 TB"], summary.Specs.Select(x => x.Value));
        Assert.Equal(["14 cores, 20 threads", "5600 MT/s", "8 GB VRAM", "NVMe SSD"], summary.Specs.Select(x => x.Note));
        Assert.Equal([("Windows", "Windows 11 Pro"), ("Version", "24H2"), ("Build", "26100.4349"), ("Uptime", "2 days, 4 hours")], summary.About.Select(x => (x.Label, x.Value)));
        Assert.True(summary.About.Single(x => x.Label == "Build").IsCode);
    }

    [Fact]
    public void TheHeaderAlwaysHasFourNumbersAndSaysWhenOneIsMissing()
    {
        var summary = HealthSections.Summary(SampleSnapshots.Full() with { Graphics = SectionResult<GraphicsInfo>.Fail("no") });
        Assert.Equal(4, summary.Specs.Count);
        Assert.Equal("Not reported", summary.Specs[2].Value);
        Assert.Equal("", summary.Specs[2].Note);
    }

    [Fact]
    public void TheHeaderShowsEachSecurityFeatureWithItsState()
    {
        var on = HealthSections.Summary(SampleSnapshots.Full());
        Assert.Equal([("UEFI", HealthTone.Good), ("Secure Boot", HealthTone.Good), ("TPM 2.0", HealthTone.Good)], on.Security.Select(x => (x.Text, x.Tone)));
        Assert.True(on.IsPortable);

        var off = HealthSections.Security(SystemSummaryTests.Summary(boot: "Legacy BIOS", secure: SecureBootState.Disabled, tpm: TpmState.NotFound));
        Assert.Equal([("Legacy BIOS", HealthTone.Warn), ("Secure Boot off", HealthTone.Warn), ("No TPM", HealthTone.Warn)], off.Select(x => (x.Text, x.Tone)));

        // Not reported is not a problem: it stays neutral.
        var unknown = HealthSections.Security(SystemSummaryTests.Summary(boot: "", secure: SecureBootState.Unavailable, tpm: TpmState.Unavailable));
        Assert.All(unknown, x => Assert.Equal(HealthTone.Neutral, x.Tone));
    }

    [Fact]
    public void ADesktopChassisIsNotPortable() =>
        Assert.False(HealthSections.Summary(SampleSnapshots.Full() with { System = SectionResult<SystemSummary>.Ok(SystemSummaryTests.Summary() with { Chassis = "Desktop" }) }).IsPortable);

    [Fact]
    public void EveryCardHasABigNumberAndColumnsOfWhatIsBehindIt()
    {
        var sections = HealthSections.Build(SampleSnapshots.Full()).ToDictionary(x => x.Id);
        static (string, string)[] Stats(HealthSection s) => s.Stats.Select(x => (x.Label, x.Value)).ToArray();
        Assert.Equal("Windows 11 Pro", sections[HealthSectionId.System].Metric);
        Assert.Equal([("Boot mode", "UEFI"), ("Secure Boot", "On"), ("TPM", "2.0")], Stats(sections[HealthSectionId.System]));
        Assert.Equal("13th Gen Intel Core i7-13700H", sections[HealthSectionId.Processor].Metric);
        Assert.Equal([("Cores", "14 (6P + 8E)"), ("Threads", "20"), ("Base clock", "2.4 GHz")], Stats(sections[HealthSectionId.Processor]));
        Assert.Equal("32 GB DDR5", sections[HealthSectionId.Memory].Metric);
        Assert.Equal("In use", sections[HealthSectionId.Memory].Stats[0].Label);
        Assert.EndsWith("(44%)", sections[HealthSectionId.Memory].Stats[0].Value);
        Assert.Equal([("Speed", "5600 MT/s"), ("Slots", "2 of 4")], Stats(sections[HealthSectionId.Memory])[1..]);
        Assert.Equal("NVIDIA GeForce RTX 4060", sections[HealthSectionId.Graphics].Metric);
        Assert.Equal([("Video memory", "8 GB"), ("Resolution", "2560 × 1440"), ("Refresh rate", "144 Hz")], Stats(sections[HealthSectionId.Graphics]));
        Assert.Equal("1 TB NVMe SSD", sections[HealthSectionId.Storage].Metric);
        Assert.Equal([("Free on C:", "182 GB"), ("Used", "62%")], Stats(sections[HealthSectionId.Storage]));
        Assert.Equal("Wi-Fi", sections[HealthSectionId.Network].Metric);
        Assert.Equal([("Link speed", "867 Mbps"), ("IPv4", "192.168.1.42"), ("Gateway", "192.168.1.1")], Stats(sections[HealthSectionId.Network]));
        Assert.True(sections[HealthSectionId.Network].Stats[1].IsCode);
        // Columns, not run-on lines: no stat or big number strings parts together with dots.
        Assert.All(sections.Values, s => Assert.DoesNotContain(" · ", s.Metric + string.Concat(s.Stats.Select(x => x.Value))));
    }

    [Fact]
    public void BuiltInGraphicsLeadWithTheirNameInsteadOfVideoMemory()
    {
        var graphics = HealthSections.Graphics(new([new("Intel Iris Xe Graphics", "Intel", 128UL * 1024 * 1024, 16UL * 1024 * 1024 * 1024, "", "", "")], []));
        Assert.Equal("Intel Iris Xe Graphics", graphics.Metric);
        Assert.Equal(("Video memory", "Shared"), (graphics.Stats[0].Label, graphics.Stats[0].Value));
    }

    [Fact]
    public void StorageSaysHowHealthyTheDrivesAreWhenTheyReportIt()
    {
        var log = new byte[512];
        log[5] = 2; // 2% of rated life used
        var health = NvmeHealth.Parse(log)!;
        var storage = new StorageInfo([new("A", "", "NVMe", 1_000_204_886_016, true, true, false, null, health), new("B", "", "NVMe", 1_000_204_886_016, true, true, false, null, null)],
            [new("C:", "", "NTFS", 100UL << 30, 50UL << 30)], "C:");
        var section = HealthSections.Storage(storage);
        Assert.Equal("2 TB", section.Metric);
        Assert.Equal([("Free on C:", "50 GB"), ("Drive health", "98%"), ("Drives", "2 × NVMe SSD")], section.Stats.Select(x => (x.Label, x.Value)));
    }

    [Fact]
    public void APartThatCouldNotBeReadSaysSoInItsBigNumber()
    {
        Assert.Equal("Unavailable", HealthSections.Unavailable(HealthSectionId.Network, "x").Metric);
        Assert.Equal("Offline", HealthSections.Network(new([])).Metric);
    }

    [Fact]
    public void CodesAreMarkedForAMonospaceFace()
    {
        var system = HealthSections.Build(SampleSnapshots.Full()).Single(x => x.Id == HealthSectionId.System);
        var facts = system.Groups.SelectMany(x => x.Facts).ToDictionary(x => x.Label);
        Assert.True(facts["Build"].IsCode);
        Assert.True(facts["BIOS version"].IsCode);
        Assert.False(facts["Edition"].IsCode);
        Assert.True(new HealthFact("MAC address", "AA:BB", true).IsCode);
    }

    [Fact]
    public void EveryPartHasAnIcon()
    {
        foreach (var id in Enum.GetValues<HealthSectionId>()) Assert.True(TidyWindow.Next.Desktop.HealthIconPaths.All.ContainsKey(id.ToString()), id.ToString());
        foreach (var kind in new[] { "Laptop", "Desktop", "Refresh", "Copy", "Check", "ChevronRight", "ArrowLeft", "Info", "Warning", "Clock", "Pulse" })
            Assert.True(TidyWindow.Next.Desktop.HealthIconPaths.All.ContainsKey(kind), kind);
        // Path mini-language only: commands, numbers, commas and spaces. Every figure starts with a move.
        Assert.All(TidyWindow.Next.Desktop.HealthIconPaths.All.Values, data =>
        {
            Assert.StartsWith("M", data);
            Assert.Matches(@"^[MLHVCAZ0-9., -]+$", data);
        });
    }

    [Fact]
    public void ThePcSummarySurvivesAFailedSystemPart()
    {
        var summary = HealthSections.Summary(SampleSnapshots.Full() with { System = SectionResult<SystemSummary>.Fail("no") });
        Assert.Equal("This PC", summary.DeviceName);
        Assert.Equal("", summary.OsLine);
    }

    [Fact]
    public void ThePendingCardsSayNotChecked()
    {
        var pending = HealthSections.Pending(HealthSectionId.Memory);
        Assert.Equal("Not checked", pending.Status);
        Assert.Equal(HealthTone.Neutral, pending.Tone);
    }
}

public sealed class SystemSummaryFormatterTests
{
    private static readonly string[] Junk = ["To Be Filled", "Default string", "0 MHz", "0 GB", "0 MT/s", "0 Hz", "N/A", "Unknown", "None"];

    [Fact]
    public void TheReportIsStructuredPlainText()
    {
        var report = SystemSummaryFormatter.Report(SampleSnapshots.Full(), null);
        var lines = report.Split(Environment.NewLine);
        Assert.Equal("TidyWindow system specifications", lines[0]);
        Assert.Equal("Read 2026-12-04 10:30", lines[1]);
        Assert.Equal("Dell XPS 15 9530 (WORKSTATION)", lines[3]);
        Assert.Contains("SYSTEM & SECURITY (Secure)", lines);
        Assert.Contains("PROCESSOR (Info)", lines);
        Assert.Contains("MEMORY (Normal)", lines);
        Assert.Contains("GRAPHICS & DISPLAYS (Info)", lines);
        Assert.Contains("STORAGE & DRIVE HEALTH (Info)", lines);
        Assert.Contains("NETWORK (Connected)", lines);
        Assert.Contains(lines, x => x.TrimStart().StartsWith("Secure Boot:") && x.EndsWith("On"));
        Assert.Contains(lines, x => x.TrimStart().StartsWith("Physical cores:") && x.EndsWith("14 (6 performance + 8 efficiency)"));
        Assert.EndsWith(Environment.NewLine, report);
    }

    [Fact]
    public void TheBatteryIsInTheReportOnlyWhenThereIsOne()
    {
        var battery = new BatteryReading("BAT0", "SMP", "Lithium-ion", 50_000, 42_100, 212, false);
        var with = SystemSummaryFormatter.Report(SampleSnapshots.Full(), [battery]);
        Assert.Contains("BATTERY (Good)", with);
        Assert.Contains("42,100 mWh", with);
        Assert.True(with.IndexOf("BATTERY", StringComparison.Ordinal) < with.IndexOf("NETWORK", StringComparison.Ordinal));
        Assert.DoesNotContain("BATTERY", SystemSummaryFormatter.Report(SampleSnapshots.Full(), null));
        Assert.DoesNotContain("BATTERY", SystemSummaryFormatter.Report(SampleSnapshots.Full(), []));
    }

    [Fact]
    public void OnePartCopiesAsTheSameBlockTheFullReportHas()
    {
        var processor = HealthSections.Build(SampleSnapshots.Full()).Single(x => x.Id == HealthSectionId.Processor);
        var block = SystemSummaryFormatter.Section(processor);
        Assert.StartsWith("PROCESSOR (Info)" + Environment.NewLine, block);
        Assert.Contains("Physical cores:", block);
        Assert.EndsWith(Environment.NewLine, block);
        Assert.Contains(block.TrimEnd(), SystemSummaryFormatter.Report(SampleSnapshots.Full(), null));
    }

    [Fact]
    public void AnUnreadablePartIsMarkedUnavailableInTheReport()
    {
        var report = SystemSummaryFormatter.Report(SampleSnapshots.Full() with { Network = SectionResult<NetworkInfo>.Fail("denied") }, null);
        Assert.Contains("NETWORK (Unavailable)", report);
    }

    [Fact]
    public void NoPlaceholderOrZeroGarbageReachesTheReport()
    {
        var empty = SmbiosData.Empty;
        var bare = new SystemSnapshot(DateTime.Now,
            SectionResult<SystemSummary>.Ok(SystemSummaryTests.Summary(maker: "", model: "") with { Family = "", BoardManufacturer = "", BoardProduct = "", Chassis = "", BiosVendor = "", BiosVersion = "", BiosDate = "" }),
            SectionResult<CpuInfo>.Ok(new("Some CPU", "", "x64", CpuTopology.Empty, 0, 0, "", null)),
            SectionResult<MemoryInfo>.Ok(MemoryInfo.Build(0, 0, 0, 0, empty)),
            SectionResult<GraphicsInfo>.Ok(new([new("Basic adapter", "", 0, 0, "", "", "")], [new("Display", 0, 0, 0, "")])),
            SectionResult<StorageInfo>.Ok(new([], [], "C:")),
            SectionResult<NetworkInfo>.Ok(new([])));
        var report = SystemSummaryFormatter.Report(bare, null);
        foreach (var junk in Junk) Assert.DoesNotContain(junk, report);
    }
}

public sealed class HealthPageStateTests
{
    private sealed class FakeReader(Func<SystemSnapshot>? answer = null) : ISystemInfoReader
    {
        public int Reads;
        public TaskCompletionSource? Gate;

        public SystemSnapshot Read(DateTime now, CancellationToken cancel)
        {
            Interlocked.Increment(ref Reads);
            Gate?.Task.Wait(cancel);
            cancel.ThrowIfCancellationRequested();
            return (answer ?? (() => SampleSnapshots.Full(now)))();
        }
    }

    [Fact]
    public void ItStartsNotCheckedWithAPendingCardForEachPart()
    {
        var state = new HealthPageState(new FakeReader());
        Assert.Equal(HealthLoad.NotLoaded, state.Load);
        Assert.Equal(6, state.Sections.Count);
        Assert.All(state.Sections, x => Assert.Equal("Not checked", x.Status));
        Assert.Null(state.Summary);
        Assert.Null(state.CopyText(null));
    }

    [Fact]
    public async Task TheFirstOpenReadsOnceAndLaterOpensDoNot()
    {
        var reader = new FakeReader();
        var state = new HealthPageState(reader);
        await state.EnsureLoadedAsync();
        await state.EnsureLoadedAsync();
        Assert.Equal(1, reader.Reads);
        Assert.Equal(HealthLoad.Loaded, state.Load);
        Assert.Equal("Normal", state.Section(HealthSectionId.Memory)!.Status);
        Assert.Equal("Dell XPS 15 9530", state.Summary!.DeviceName);
    }

    [Fact]
    public async Task RefreshReadsAgainAndTellsTheScreenAtEachStep()
    {
        var reader = new FakeReader();
        var state = new HealthPageState(reader);
        var seen = new List<HealthLoad>();
        state.Changed += () => seen.Add(state.Load);
        await state.EnsureLoadedAsync();
        await state.RefreshAsync();
        Assert.Equal(2, reader.Reads);
        Assert.Equal([HealthLoad.Loading, HealthLoad.Loaded, HealthLoad.Loading, HealthLoad.Loaded], seen);
    }

    [Fact]
    public async Task ASecondRefreshWhileOneRunsIsIgnored()
    {
        var reader = new FakeReader { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var state = new HealthPageState(reader);
        var first = state.RefreshAsync();
        Assert.True(state.IsBusy);
        await state.RefreshAsync();
        reader.Gate.SetResult();
        await first;
        Assert.Equal(1, reader.Reads);
        Assert.False(state.IsBusy);
    }

    [Fact]
    public async Task CancellingGoesBackToWhatWasThereBefore()
    {
        var reader = new FakeReader { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var state = new HealthPageState(reader);
        using var cancel = new CancellationTokenSource();
        var pending = state.RefreshAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(HealthLoad.NotLoaded, state.Load);

        reader.Gate = null;
        await state.RefreshAsync();
        Assert.Equal(HealthLoad.Loaded, state.Load);
    }

    [Fact]
    public async Task AReaderThatThrowsLeavesTheLastGoodAnswerAndSaysWhy()
    {
        var fail = false;
        var state = new HealthPageState(new FakeReader(() => fail ? throw new InvalidOperationException("The firmware table was unreadable.") : SampleSnapshots.Full()));
        await state.RefreshAsync();
        fail = true;
        await state.RefreshAsync();
        Assert.Equal(HealthLoad.Loaded, state.Load);
        Assert.Contains("The firmware table was unreadable.", state.Failure);
        Assert.Equal("Normal", state.Section(HealthSectionId.Memory)!.Status);

        fail = false;
        await state.RefreshAsync();
        Assert.Null(state.Failure);
    }

    [Fact]
    public async Task AFirstReadThatThrowsLeavesThePageNotChecked()
    {
        var state = new HealthPageState(new FakeReader(() => throw new InvalidOperationException("no")));
        await state.EnsureLoadedAsync();
        Assert.Equal(HealthLoad.NotLoaded, state.Load);
        Assert.NotNull(state.Failure);
    }

    [Fact]
    public async Task DetailsOpenOnlyOnceReadAndBackReturnsToTheList()
    {
        var state = new HealthPageState(new FakeReader());
        Assert.False(state.OpenSection(HealthSectionId.Memory));
        Assert.Null(state.Open);
        await state.EnsureLoadedAsync();
        Assert.True(state.OpenSection(HealthSectionId.Memory));
        Assert.Equal(HealthSectionId.Memory, state.Open);
        state.Back();
        Assert.Null(state.Open);
    }

    [Fact]
    public void TheBatteryOpensWhenItsOwnCheckSaysThereIsSomethingToShow()
    {
        var state = new HealthPageState(new FakeReader());
        Assert.False(state.OpenSection(HealthSectionId.Battery, available: false));
        Assert.True(state.OpenSection(HealthSectionId.Battery, available: true));
        Assert.Equal(HealthSectionId.Battery, state.Open);
    }

    [Fact]
    public async Task CopyTextHasTheSpecsAndTheBatteryOnceRead()
    {
        var state = new HealthPageState(new FakeReader());
        await state.RefreshAsync();
        var text = state.CopyText([new BatteryReading("BAT0", "SMP", "Lithium-ion", 50_000, 42_100, 212, false)])!;
        Assert.Contains("MEMORY (Normal)", text);
        Assert.Contains("BATTERY (Good)", text);
    }
}

/// <summary>Reads this PC with the real readers: nothing is changed, no administrator permission is needed, and each part must answer or fail cleanly.</summary>
[SupportedOSPlatform("windows")]
public sealed class SystemInfoLiveTests
{
    [Fact]
    public void TheFirmwareTablesAreReadOrEmpty()
    {
        var smbios = SmbiosParser.ReadSystem();
        foreach (var module in smbios.Modules) Assert.True(module.SizeBytes > 0);
        Assert.All(smbios.Processors, x => Assert.True(x.MaxMhz >= 0));
    }

    [Fact]
    public void TheSystemSummaryHasWindowsAndAComputerName()
    {
        var summary = SystemSummaryReader.Read(SmbiosParser.ReadSystem());
        Assert.False(string.IsNullOrWhiteSpace(summary.ComputerName));
        Assert.StartsWith("Windows", summary.ProductName);
        Assert.True(summary.Build >= 10240);
        if (summary.Build >= 22000) Assert.DoesNotContain("Windows 10", summary.ProductName);
        Assert.True(summary.Uptime > TimeSpan.Zero);
        Assert.False(string.IsNullOrWhiteSpace(summary.DeviceName));
    }

    [Fact]
    public void TheProcessorHasCoresAndNoZeroClock()
    {
        var cpu = CpuInfoReader.Read(SmbiosParser.ReadSystem());
        Assert.False(string.IsNullOrWhiteSpace(cpu.Name));
        Assert.True(cpu.Topology.Cores > 0);
        Assert.True(cpu.Topology.Threads >= cpu.Topology.Cores);
        Assert.True(cpu.Topology.Threads <= Environment.ProcessorCount * 4);
        Assert.DoesNotContain("0 MHz", HealthSections.Processor(cpu).Summary);
    }

    [Fact]
    public void TheMemoryAddsUp()
    {
        var memory = MemoryInfoReader.Read(SmbiosParser.ReadSystem());
        Assert.True(memory.InstalledBytes > 0);
        Assert.True(memory.UsableBytes > 0 && memory.UsableBytes <= memory.InstalledBytes + 1024UL * 1024 * 1024);
        Assert.InRange(memory.LoadPercent, 0, 100);
        Assert.True(memory.AvailableBytes <= memory.UsableBytes);
    }

    [Fact]
    public void TheGraphicsReadOrAreEmpty()
    {
        var graphics = GraphicsInfoReader.Read();
        foreach (var gpu in graphics.Gpus) Assert.False(string.IsNullOrWhiteSpace(gpu.Name));
        foreach (var display in graphics.Displays) Assert.True(display.Width >= 0 && display.RefreshHertz is >= 0 and < 1000);
    }

    [Fact]
    public void TheStorageReadsDrivesAndVolumesWithoutAdministrator()
    {
        var storage = StorageInfoReader.Read();
        Assert.NotEmpty(storage.Volumes);
        foreach (var volume in storage.Volumes) Assert.True(volume.FreeBytes <= volume.TotalBytes);
        foreach (var drive in storage.Drives)
        {
            Assert.False(string.IsNullOrWhiteSpace(drive.Model));
            if (drive.Health is { } health) Assert.InRange(health.LifeRemaining, 0, 100);
        }
    }

    [Fact]
    public void TheNetworkReadsWithoutThrowing()
    {
        foreach (var adapter in NetworkInfoReader.Read().Adapters) Assert.False(string.IsNullOrWhiteSpace(adapter.Name));
    }

    [Fact]
    public void TheWholeSnapshotReadsAndMakesACleanReport()
    {
        var snapshot = new WindowsSystemInfoReader().Read(DateTime.Now, CancellationToken.None);
        Assert.True(snapshot.System.IsOk, snapshot.System.Error);
        Assert.True(snapshot.Cpu.IsOk, snapshot.Cpu.Error);
        Assert.True(snapshot.Memory.IsOk, snapshot.Memory.Error);
        var report = SystemSummaryFormatter.Report(snapshot, null);
        foreach (var junk in new[] { "To Be Filled", "Default string", " 0 MHz", " 0 GB", "System Product Name" }) Assert.DoesNotContain(junk, report);
        Assert.Equal(6, HealthSections.Build(snapshot).Count);
    }

    [Fact]
    public void ACancelledReadStops() =>
        Assert.Throws<OperationCanceledException>(() => new WindowsSystemInfoReader().Read(DateTime.Now, new CancellationToken(true)));
}
