using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TidyWindow.Next.Core;

/// <summary>The memory in this PC: how much is fitted, how much Windows can use and is using, and the sticks as the firmware describes them.</summary>
/// <param name="InstalledBytes">What is physically fitted. Windows can use a little less (the rest is reserved for hardware).</param>
/// <param name="LoadPercent">How much of the usable memory is in use, as Windows counts it.</param>
public sealed record MemoryInfo(ulong InstalledBytes, ulong UsableBytes, ulong AvailableBytes, int LoadPercent, int SlotCount, IReadOnlyList<SmbiosModule> Modules)
{
    public ulong UsedBytes => UsableBytes > AvailableBytes ? UsableBytes - AvailableBytes : 0;

    /// <summary>The most memory the board can hold, from the firmware. 0 when not reported.</summary>
    public ulong MaxSupportedBytes { get; init; }

    /// <summary>"None", "Single-bit ECC" and so on, from the firmware. "" when not reported.</summary>
    public string ErrorCorrection { get; init; } = "";

    /// <summary>The most Windows can promise to programs: memory plus the page file. 0 when not reported.</summary>
    public ulong CommitTotalBytes { get; init; }

    public ulong CommitAvailableBytes { get; init; }

    public ulong CommitUsedBytes => CommitTotalBytes > CommitAvailableBytes ? CommitTotalBytes - CommitAvailableBytes : 0;

    /// <summary>The page file's size: what is promisable beyond the memory Windows can use. 0 when there is none.</summary>
    public ulong PageFileBytes => CommitTotalBytes > UsableBytes ? CommitTotalBytes - UsableBytes : 0;

    /// <summary>The part of what is fitted that Windows cannot use because hardware has claimed it.</summary>
    public ulong HardwareReservedBytes => InstalledBytes > UsableBytes ? InstalledBytes - UsableBytes : 0;

    /// <summary>The speed the sticks are rated for, in MT/s: the slowest rating among them. 0 when not reported.</summary>
    public int RatedMts => Modules.Select(x => x.SpeedMts).Where(x => x > 0).DefaultIfEmpty(0).Min();

    /// <summary>The memory runs slower than its rating, which is what an XMP or EXPO profile left off looks like.</summary>
    public bool IsBelowRatedSpeed => ConfiguredMts > 0 && RatedMts > ConfiguredMts;

    /// <summary>"DDR5", or "" when the firmware does not say. Mixed sticks give the most common type.</summary>
    public string Type => Modules.Select(x => x.Type).Where(x => x.Length > 0).GroupBy(x => x).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault() ?? "";

    /// <summary>The speed the memory runs at, in MT/s: the slowest configured stick, which is what the others are held to. 0 when not reported.</summary>
    public int ConfiguredMts => Modules.Select(x => x.ConfiguredMts > 0 ? x.ConfiguredMts : x.SpeedMts).Where(x => x > 0).DefaultIfEmpty(0).Min();

    public bool IsHighUsage => LoadPercent >= HighUsageFrom;
    public const int HighUsageFrom = 85;

    /// <summary>"DDR5 · 5600 MT/s" with whichever part is known.</summary>
    public string TypeAndSpeed => HealthFormat.Join(Type, ConfiguredMts > 0 ? $"{ConfiguredMts} MT/s" : "");

    /// <summary>"2 of 4 slots", "" when the firmware did not say how many slots there are.</summary>
    public string SlotsText => SlotCount > 0 && Modules.Count > 0 ? L.Format("health.slots_used", ("used", Math.Min(Modules.Count, SlotCount)), ("slots", L.Plural("health.unit_slot", SlotCount))) : "";

    /// <summary>What Windows says the load is, or worked out from the usable and available memory when it says nothing sensible.</summary>
    internal static int LoadFor(uint loadPercent, ulong usable, ulong available) =>
        loadPercent is > 0 and <= 100 ? (int)loadPercent : usable > 0 ? HealthFormat.Whole((usable - Math.Min(usable, available)) * 100.0 / usable) : 0;

    /// <summary>
    /// This memory with the numbers that move (usable, available, load, commit) taken from a newer reading. What is fitted and how the sticks are described do not
    /// move, so they stay as they were and the firmware is never read again.
    /// </summary>
    public MemoryInfo WithLiveFrom(MemoryInfo live) => this with
    {
        UsableBytes = live.UsableBytes, AvailableBytes = live.AvailableBytes, LoadPercent = live.LoadPercent,
        CommitTotalBytes = live.CommitTotalBytes, CommitAvailableBytes = live.CommitAvailableBytes
    };

    /// <summary>The live numbers from one Windows reading, put onto <paramref name="current"/>.</summary>
    internal static MemoryInfo ApplyStatus(MemoryInfo current, ulong totalPhysical, ulong availablePhysical, uint loadPercent, ulong commitTotal, ulong commitAvailable)
    {
        var usable = totalPhysical > 0 ? totalPhysical : current.UsableBytes > 0 ? current.UsableBytes : current.InstalledBytes;
        return current with
        {
            UsableBytes = usable, AvailableBytes = Math.Min(availablePhysical, usable), LoadPercent = LoadFor(loadPercent, usable, availablePhysical),
            CommitTotalBytes = commitTotal, CommitAvailableBytes = Math.Min(commitAvailable, commitTotal)
        };
    }

    /// <summary>Puts the numbers from Windows and the firmware together. The installed total prefers what Windows counts, then the sticks, then what Windows can use.</summary>
    public static MemoryInfo Build(ulong totalPhysical, ulong availablePhysical, uint loadPercent, ulong installedKilobytes, SmbiosData smbios, ulong commitTotal = 0, ulong commitAvailable = 0)
    {
        var fromSticks = smbios.Modules.Aggregate(0UL, (sum, x) => sum + x.SizeBytes);
        var installed = installedKilobytes > 0 ? installedKilobytes * 1024 : fromSticks > 0 ? fromSticks : totalPhysical;
        var usable = totalPhysical > 0 ? totalPhysical : installed;
        var percent = LoadFor(loadPercent, usable, availablePhysical);
        return new(installed, usable, Math.Min(availablePhysical, usable), percent, smbios.MemorySlotCount, smbios.Modules)
        {
            MaxSupportedBytes = smbios.MaxMemoryBytes,
            ErrorCorrection = smbios.MemoryErrorCorrection,
            CommitTotalBytes = commitTotal,
            CommitAvailableBytes = Math.Min(commitAvailable, commitTotal)
        };
    }
}

[SupportedOSPlatform("windows")]
public static class MemoryInfoReader
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

    public static MemoryInfo Read(SmbiosData smbios)
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        ulong installed = 0;
        // Some PCs (virtual machines among them) cannot say; the sticks or the usable total stand in.
        try { if (!GetPhysicallyInstalledSystemMemory(out installed)) installed = 0; }
        catch (EntryPointNotFoundException) { installed = 0; }
        return MemoryInfo.Build(status.TotalPhys, status.AvailPhys, status.MemoryLoad, installed, smbios, status.TotalPageFile, status.AvailPageFile);
    }

    /// <summary>
    /// The memory numbers that move, from one <c>GlobalMemoryStatusEx</c> call (a few microseconds). Everything the firmware said, and what is fitted, is carried over
    /// from <paramref name="current"/> without asking again.
    /// </summary>
    public static MemoryInfo ReadLive(MemoryInfo current)
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return MemoryInfo.ApplyStatus(current, status.TotalPhys, status.AvailPhys, status.MemoryLoad, status.TotalPageFile, status.AvailPageFile);
    }
}
