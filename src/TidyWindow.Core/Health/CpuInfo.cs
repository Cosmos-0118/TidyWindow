using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>What <c>GetLogicalProcessorInformationEx</c> says about the processor: how many cores and threads, which are fast and which are efficient, and the caches.</summary>
/// <param name="PerformanceCores">Cores of the fastest class when the processor mixes two or more classes (Intel hybrid, some Arm). 0 when all cores are alike.</param>
/// <param name="EfficiencyCores">The cores of the lower classes. 0 when all cores are alike.</param>
/// <param name="L1Bytes">Total across all cores, the figure Task Manager shows. 0 when not reported.</param>
public sealed record CpuTopology(int Cores, int Threads, int PerformanceCores, int EfficiencyCores, ulong L1Bytes, ulong L2Bytes, ulong L3Bytes, int Packages)
{
    public bool IsHybrid => PerformanceCores > 0 && EfficiencyCores > 0;

    public static CpuTopology Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0);

    private const int RelationProcessorCore = 0, RelationCache = 2, RelationProcessorPackage = 3;

    /// <summary>Reads the buffer <c>GetLogicalProcessorInformationEx(RelationAll)</c> fills. Records are variable in length, each starting with its relationship and size.</summary>
    public static CpuTopology Parse(ReadOnlySpan<byte> buffer)
    {
        var coreClasses = new List<int>();
        var threads = 0;
        var packages = 0;
        ulong l1 = 0, l2 = 0, l3 = 0;
        // KAFFINITY is a pointer-sized mask, then a group number and 6 reserved bytes.
        var affinitySize = IntPtr.Size + 8;

        var position = 0;
        while (position + 8 <= buffer.Length)
        {
            var relationship = BinaryPrimitives.ReadInt32LittleEndian(buffer[position..]);
            var size = BinaryPrimitives.ReadInt32LittleEndian(buffer[(position + 4)..]);
            if (size < 8 || position + size > buffer.Length) break;
            var record = buffer.Slice(position, size);
            switch (relationship)
            {
                case RelationProcessorCore when record.Length >= 32:
                {
                    coreClasses.Add(record[9]);
                    var groups = BinaryPrimitives.ReadUInt16LittleEndian(record[30..]);
                    for (var i = 0; i < groups && 32 + (i + 1) * affinitySize <= record.Length; i++)
                    {
                        var mask = IntPtr.Size == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(record[(32 + i * affinitySize)..]) : BinaryPrimitives.ReadUInt32LittleEndian(record[(32 + i * affinitySize)..]);
                        threads += BitOperations.PopCount(mask);
                    }
                    break;
                }
                case RelationCache when record.Length >= 20:
                {
                    var level = record[8];
                    var cacheSize = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
                    // Type 3 is a trace cache, which is not memory a person would count.
                    if (BinaryPrimitives.ReadInt32LittleEndian(record[16..]) == 3) break;
                    if (level == 1) l1 += cacheSize;
                    else if (level == 2) l2 += cacheSize;
                    else if (level == 3) l3 += cacheSize;
                    break;
                }
                case RelationProcessorPackage:
                    packages++;
                    break;
            }
            position += size;
        }

        if (coreClasses.Count == 0) return Empty;
        // On Windows a higher efficiency class is the faster, hungrier core. One class only means the cores are all alike.
        var top = coreClasses.Max();
        var mixed = coreClasses.Distinct().Count() > 1;
        var performance = mixed ? coreClasses.Count(x => x == top) : 0;
        return new(coreClasses.Count, threads, performance, mixed ? coreClasses.Count - performance : 0, l1, l2, l3, packages);
    }
}

/// <param name="BaseMhz">What the registry calls the processor's clock (its rated base speed). 0 when not reported.</param>
/// <param name="MaxMhz">The firmware's maximum clock. 0 when not reported.</param>
/// <param name="Virtualization">Whether the firmware has hardware virtualization on. Null when Windows cannot say.</param>
public sealed record CpuInfo(string Name, string Vendor, string Architecture, CpuTopology Topology, int BaseMhz, int MaxMhz, string Socket, bool? Virtualization)
{
    public string ShortName => HealthFormat.ShortCpuName(Name);

    /// <summary>"14 cores (6P + 8E) · 20 threads", or "8 cores · 16 threads". "" when the counts are unknown.</summary>
    public string CoreSummary
    {
        get
        {
            if (Topology.Cores == 0) return "";
            var cores = HealthFormat.Plural(Topology.Cores, "core") + (Topology.IsHybrid ? $" ({Topology.PerformanceCores}P + {Topology.EfficiencyCores}E)" : "");
            return Topology.Threads > 0 ? $"{cores} · {HealthFormat.Plural(Topology.Threads, "thread")}" : cores;
        }
    }
}

[SupportedOSPlatform("windows")]
public static class CpuInfoReader
{
    private const int RelationAll = 0xFFFF, ErrorInsufficientBuffer = 122, ProcessorFeatureVirtualizationFirmware = 21;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, byte[]? buffer, ref int length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessorFeaturePresent(int feature);

    public static CpuInfo Read(SmbiosData smbios)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        var name = HealthFormat.Clean(key?.GetValue("ProcessorNameString") as string);
        var vendor = HealthFormat.Clean(key?.GetValue("VendorIdentifier") as string);
        var baseMhz = key?.GetValue("~MHz") is int mhz ? mhz : 0;
        var smbiosCpu = smbios.Processors.FirstOrDefault();
        if (name.Length == 0) name = "Processor";

        bool? virtualization = null;
        try { virtualization = IsProcessorFeaturePresent(ProcessorFeatureVirtualizationFirmware); }
        catch (EntryPointNotFoundException) { }

        return new(name, vendor, RuntimeInformation.OSArchitecture switch { Architecture.X64 => "x64", Architecture.Arm64 => "ARM64", Architecture.X86 => "x86", var other => other.ToString() },
            Topology(), baseMhz, smbiosCpu?.MaxMhz ?? 0, smbiosCpu?.Socket ?? "", virtualization);
    }

    private static CpuTopology Topology()
    {
        var length = 0;
        GetLogicalProcessorInformationEx(RelationAll, null, ref length);
        if (length <= 0 || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer) return CpuTopology.Empty;
        var buffer = new byte[length];
        return GetLogicalProcessorInformationEx(RelationAll, buffer, ref length) ? CpuTopology.Parse(buffer.AsSpan(0, length)) : CpuTopology.Empty;
    }
}
