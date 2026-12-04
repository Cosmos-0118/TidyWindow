using System.Buffers.Binary;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Tests;

public sealed class NvmeHealthTests
{
    private const ulong Gb = 1024UL * 1024 * 1024;

    /// <summary>The 512-byte SMART / Health Information log, field by field.</summary>
    private static byte[] Log(byte critical = 0, int kelvin = 310, byte spare = 100, byte threshold = 10, byte used = 3, ulong read = 0, ulong written = 0, ulong cycles = 0, ulong hours = 0, ulong unsafeShutdowns = 0, ulong mediaErrors = 0, ulong writtenHigh = 0)
    {
        var log = new byte[512];
        log[0] = critical;
        BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1), (ushort)kelvin);
        log[3] = spare; log[4] = threshold; log[5] = used;
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0x20), read);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0x30), written);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0x38), writtenHigh);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0x70), cycles);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0x80), hours);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0x90), unsafeShutdowns);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0xA0), mediaErrors);
        return log;
    }

    [Fact]
    public void ReadsEveryField()
    {
        var health = NvmeHealth.Parse(Log(critical: 0, kelvin: 311, spare: 98, threshold: 5, used: 7, read: 4_000_000, written: 2_000_000, cycles: 321, hours: 4321, unsafeShutdowns: 12, mediaErrors: 0))!;
        Assert.Equal(38, health.TemperatureCelsius);
        Assert.Equal(98, health.AvailableSpare);
        Assert.Equal(5, health.AvailableSpareThreshold);
        Assert.Equal(7, health.PercentageUsed);
        Assert.Equal(93, health.LifeRemaining);
        Assert.Equal(321UL, health.PowerCycles);
        Assert.Equal(4321UL, health.PowerOnHours);
        Assert.Equal(12UL, health.UnsafeShutdowns);
        Assert.Equal(0UL, health.MediaErrors);
        Assert.False(health.NeedsAttention);
        Assert.Empty(health.Warnings);
    }

    [Fact]
    public void KelvinBecomesCelsius()
    {
        Assert.Equal(27, NvmeHealth.Parse(Log(kelvin: 300))!.TemperatureCelsius);
        Assert.Equal(0, NvmeHealth.Parse(Log(kelvin: 273 + 0))!.TemperatureCelsius ?? 0);
    }

    [Fact]
    public void AZeroTemperatureIsNotReported() => Assert.Null(NvmeHealth.Parse(Log(kelvin: 0))!.TemperatureCelsius);

    [Fact]
    public void DataUnitsAreThousandsOfFiveHundredTwelveByteBlocks()
    {
        // 2,000,000 units of 512,000 bytes is 1.024 trillion bytes: a "1 TB" drive's worth, by the maker's count.
        var health = NvmeHealth.Parse(Log(written: 2_000_000, read: 1_000_000))!;
        Assert.Equal(1.024e12, health.TotalWrittenBytes, 3);
        Assert.Equal(5.12e11, health.TotalReadBytes, 3);
        Assert.Equal("1 TB", HealthFormat.DriveSize((ulong)health.TotalWrittenBytes));
    }

    [Fact]
    public void ACounterBeyondSixtyFourBitsIsSaturatedNotWrapped()
    {
        var health = NvmeHealth.Parse(Log(written: 5, writtenHigh: 1))!;
        Assert.Equal(ulong.MaxValue, health.DataUnitsWritten);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(40, 60)]
    [InlineData(100, 0)]
    [InlineData(150, 0)]
    [InlineData(255, 0)]
    public void LifeRemainingNeverGoesBelowZero(int used, int remaining) => Assert.Equal(remaining, NvmeHealth.Parse(Log(used: (byte)used))!.LifeRemaining);

    [Fact]
    public void EachCriticalWarningBitIsSaidInWords()
    {
        var health = NvmeHealth.Parse(Log(critical: 0b11111))!;
        Assert.Equal(5, health.Warnings.Count);
        Assert.Contains("Spare space is running low", health.Warnings);
        Assert.Contains("The drive has gone read-only", health.Warnings);
        Assert.True(health.NeedsAttention);
    }

    [Theory]
    [InlineData(0, 89, 0, false)]
    [InlineData(0, 90, 0, true)]
    [InlineData(0, 10, 1, true)]
    [InlineData(1, 10, 0, true)]
    [InlineData(0, 255, 0, true)]
    public void ADriveNeedsAttentionForAWarningWearOrMediaErrors(byte critical, byte used, ulong errors, bool attention) =>
        Assert.Equal(attention, NvmeHealth.Parse(Log(critical: critical, used: used, mediaErrors: errors))!.NeedsAttention);

    [Fact]
    public void ALogTooShortToHoldTheFieldsIsNothing()
    {
        Assert.Null(NvmeHealth.Parse([]));
        Assert.Null(NvmeHealth.Parse(new byte[0xAF]));
        Assert.NotNull(NvmeHealth.Parse(new byte[0xB0]));
    }

    private static PhysicalDrive Drive(NvmeHealth? health, string bus = "NVMe") => new("Samsung SSD 990 PRO 1TB", "4B2QJXD7", bus, 1_000_204_886_016, true, true, false, null, health);

    [Fact]
    public void DriveGradesFollowTheHealthReport()
    {
        Assert.Equal(DriveGrade.Unknown, Drive(null).Grade);
        Assert.Equal(DriveGrade.Good, Drive(NvmeHealth.Parse(Log())).Grade);
        Assert.Equal(DriveGrade.Attention, Drive(NvmeHealth.Parse(Log(mediaErrors: 2))).Grade);
    }

    [Fact]
    public void TheDriveKindIsInPlainWords()
    {
        Assert.Equal("NVMe SSD", Drive(null).Kind);
        Assert.Equal("SSD", (Drive(null, "SATA") with { IsSolidState = true }).Kind);
        Assert.Equal("Hard disk", (Drive(null, "SATA") with { IsSolidState = false }).Kind);
        Assert.Equal("Drive", (Drive(null, "USB") with { IsSolidState = null }).Kind);
    }
}

public sealed class StorageCardTests
{
    private const ulong Gb = 1024UL * 1024 * 1024;

    private static PhysicalDrive Nvme(NvmeHealth? health, ulong size = 1_000_204_886_016) => new("Samsung SSD 990 PRO 1TB", "4B2QJXD7", "NVMe", size, true, true, false, 41, health);

    private static NvmeHealth Clean() => NvmeHealth.Parse(NvmeLog())!;

    private static byte[] NvmeLog(byte used = 3, ulong errors = 0)
    {
        var log = new byte[512];
        BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1), 311);
        log[3] = 100; log[4] = 10; log[5] = used;
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0x30), 1_000_000);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0x80), 5000);
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(0xA0), errors);
        return log;
    }

    private static VolumeInfo Volume(string letter, ulong total, ulong free) => new(letter, "Windows", "NTFS", total, free);

    [Fact]
    public void TheCardSaysTheDrivesAndTheSystemVolumesRoom()
    {
        var card = HealthSections.Storage(new([Nvme(Clean())], [Volume("C:", 476 * Gb, 182 * Gb)], "C:"));
        Assert.Equal("1 NVMe SSD · 1 TB · C: 182 GB free of 476 GB", card.Summary);
        Assert.Equal("Good", card.Status);
        Assert.Equal(HealthTone.Good, card.Tone);
        Assert.Equal(61.8, card.BarPercent!.Value, 1);
        Assert.EndsWith("used", card.BarLabel);
    }

    [Fact]
    public void ADriveWithMediaErrorsNeedsAttention()
    {
        var card = HealthSections.Storage(new([Nvme(NvmeHealth.Parse(NvmeLog(errors: 3)))], [Volume("C:", 476 * Gb, 182 * Gb)], "C:"));
        Assert.Equal("Attention", card.Status);
        Assert.Equal(HealthTone.Warn, card.Tone);
        Assert.Contains("3 media errors", card.Subline);
    }

    [Fact]
    public void ADriveNearTheEndOfItsLifeNeedsAttention()
    {
        var card = HealthSections.Storage(new([Nvme(NvmeHealth.Parse(NvmeLog(used: 92)))], [Volume("C:", 476 * Gb, 182 * Gb)], "C:"));
        Assert.Equal("Attention", card.Status);
        Assert.Contains("92% of its rated life", card.Subline);
    }

    [Fact]
    public void ANearlyFullVolumeSaysLowSpace()
    {
        var card = HealthSections.Storage(new([Nvme(Clean())], [Volume("C:", 476 * Gb, 30 * Gb), Volume("D:", 200 * Gb, 8 * Gb)], "C:"));
        Assert.Equal("Low space", card.Status);
        Assert.Equal(HealthTone.Warn, card.Tone);
        Assert.StartsWith("D:", card.Headline);
        Assert.Contains(card.Groups.Single(x => x.Title.StartsWith("D:")).Facts, x => x.Label == "Space" && x.Value == "Low space");
    }

    [Theory]
    [InlineData(100, 5, true)]
    [InlineData(100, 9, true)]
    [InlineData(100, 10, false)]
    [InlineData(1000, 50, false)]
    [InlineData(1000, 15, true)]
    [InlineData(1000, 21, false)]
    public void LowSpaceIsUnderTenPercentAndUnderTwentyGigabytes(ulong totalGb, ulong freeGb, bool low) =>
        Assert.Equal(low, Volume("C:", totalGb * Gb, freeGb * Gb).IsLowOnSpace);

    [Fact]
    public void WithoutAHealthReportOnlyTheSpecsAreShownAndTheReasonIsCalm()
    {
        var card = HealthSections.Storage(new([Nvme(null)], [Volume("C:", 476 * Gb, 182 * Gb)], "C:"));
        Assert.Equal("Info", card.Status);
        Assert.Equal(HealthTone.Neutral, card.Tone);
        var facts = card.Groups[0].Facts;
        Assert.Contains(facts, x => x.Label == "Health report" && x.Value == "Detailed SMART health isn't exposed without administrator permission");
        Assert.Contains(facts, x => x.Label == "Capacity" && x.Value == "1 TB");
        Assert.Contains(facts, x => x.Label == "Temperature" && x.Value == "41 °C");
        Assert.DoesNotContain(facts, x => x.Label == "Life remaining");
    }

    [Fact]
    public void ACleanReportShowsLifeWearAndTotals()
    {
        var facts = HealthSections.Storage(new([Nvme(Clean())], [Volume("C:", 476 * Gb, 182 * Gb)], "C:")).Groups[0].Facts;
        Assert.Contains(facts, x => x.Label == "Life remaining" && x.Value == "97%");
        Assert.Contains(facts, x => x.Label == "Spare capacity" && x.Value == "100%");
        Assert.Contains(facts, x => x.Label == "Total written" && x.Value == "512 GB");
        Assert.Contains(facts, x => x.Label == "Powered on" && x.Value.StartsWith("5,000 hours"));
        Assert.Contains(facts, x => x.Label == "Warnings" && x.Value == "None");
    }

    [Fact]
    public void NoDrivesStillShowsTheVolumes()
    {
        var card = HealthSections.Storage(new([], [Volume("C:", 476 * Gb, 182 * Gb)], "C:"));
        Assert.Equal("C: 182 GB free of 476 GB", card.Summary);
        Assert.Equal("Info", card.Status);
    }

    [Fact]
    public void NothingAtAllIsSaidPlainly()
    {
        var card = HealthSections.Storage(new([], [], "C:"));
        Assert.Equal("Windows did not report a drive.", card.Summary);
        Assert.Null(card.BarPercent);
    }

    [Fact]
    public void TheSystemVolumeIsTheOneWindowsIsOn()
    {
        var info = new StorageInfo([], [Volume("D:", 1000 * Gb, 500 * Gb), Volume("C:", 476 * Gb, 182 * Gb)], "C:");
        Assert.Equal("C:", info.SystemVolume?.Letter);
    }

    [Fact]
    public void DrivesOfOneKindAreCountedTogether()
    {
        var info = new StorageInfo([Nvme(Clean(), 1_000_204_886_016), Nvme(Clean(), 512_110_190_592), (Nvme(null) with { IsSolidState = false, Interface = "SATA" })], [], "C:");
        Assert.Equal("2 NVMe SSDs + 1 hard disk · 2.5 TB", info.DrivesText);
    }
}
