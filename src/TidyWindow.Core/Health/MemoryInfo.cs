using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TidyWindow.Next.Core;

/// <summary>The memory in this PC: how much is fitted, how much Windows can use and is using, and the sticks as the firmware describes them.</summary>
/// <param name="InstalledBytes">What is physically fitted. Windows can use a little less (the rest is reserved for hardware).</param>
/// <param name="LoadPercent">How much of the usable memory is in use, as Windows counts it.</param>
public sealed record MemoryInfo(ulong InstalledBytes, ulong UsableBytes, ulong AvailableBytes, int LoadPercent, int SlotCount, IReadOnlyList<SmbiosModule> Modules)
{
    public ulong UsedBytes => UsableBytes > AvailableBytes ? UsableBytes - AvailableBytes : 0;

    /// <summary>"DDR5", or "" when the firmware does not say. Mixed sticks give the most common type.</summary>
    public string Type => Modules.Select(x => x.Type).Where(x => x.Length > 0).GroupBy(x => x).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault() ?? "";

    /// <summary>The speed the memory runs at, in MT/s: the slowest configured stick, which is what the others are held to. 0 when not reported.</summary>
    public int ConfiguredMts => Modules.Select(x => x.ConfiguredMts > 0 ? x.ConfiguredMts : x.SpeedMts).Where(x => x > 0).DefaultIfEmpty(0).Min();

    public bool IsHighUsage => LoadPercent >= HighUsageFrom;
    public const int HighUsageFrom = 85;

    /// <summary>"DDR5 · 5600 MT/s" with whichever part is known.</summary>
    public string TypeAndSpeed => HealthFormat.Join(Type, ConfiguredMts > 0 ? $"{ConfiguredMts} MT/s" : "");

    /// <summary>"2 of 4 slots", "" when the firmware did not say how many slots there are.</summary>
    public string SlotsText => SlotCount > 0 && Modules.Count > 0 ? $"{Math.Min(Modules.Count, SlotCount)} of {HealthFormat.Plural(SlotCount, "slot")}" : "";

    /// <summary>Puts the numbers from Windows and the firmware together. The installed total prefers what Windows counts, then the sticks, then what Windows can use.</summary>
    public static MemoryInfo Build(ulong totalPhysical, ulong availablePhysical, uint loadPercent, ulong installedKilobytes, SmbiosData smbios)
    {
        var fromSticks = smbios.Modules.Aggregate(0UL, (sum, x) => sum + x.SizeBytes);
        var installed = installedKilobytes > 0 ? installedKilobytes * 1024 : fromSticks > 0 ? fromSticks : totalPhysical;
        var usable = totalPhysical > 0 ? totalPhysical : installed;
        var percent = loadPercent is > 0 and <= 100 ? (int)loadPercent : usable > 0 ? HealthFormat.Whole((usable - Math.Min(usable, availablePhysical)) * 100.0 / usable) : 0;
        return new(installed, usable, Math.Min(availablePhysical, usable), percent, smbios.MemorySlotCount, smbios.Modules);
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
        return MemoryInfo.Build(status.TotalPhys, status.AvailPhys, status.MemoryLoad, installed, smbios);
    }
}
