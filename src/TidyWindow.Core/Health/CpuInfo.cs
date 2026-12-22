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
    /// <summary>The instruction sets the processor offers, strongest first: "AVX2", "FMA", "AES-NI". Empty when none are known.</summary>
    public IReadOnlyList<string> InstructionSets { get; init; } = [];

    /// <summary>The microcode revision the processor is running, as "0xB40403B". "" when Windows does not say.</summary>
    public string Microcode { get; init; } = "";

    /// <summary>How busy the processor is right now, 0 to 100, from the live sampler. Null until two samples have been taken, and for a snapshot that was never sampled.</summary>
    public int? UsagePercent { get; init; }

    public string ShortName => HealthFormat.ShortCpuName(Name);

    /// <summary>"14 cores (6P + 8E) · 20 threads", or "8 cores · 16 threads". "" when the counts are unknown.</summary>
    public string CoreSummary
    {
        get
        {
            if (Topology.Cores == 0) return "";
            var cores = L.Plural("health.unit_core", Topology.Cores) + (Topology.IsHybrid ? $" ({Topology.PerformanceCores}P + {Topology.EfficiencyCores}E)" : "");
            return Topology.Threads > 0 ? $"{cores} · {L.Plural("health.unit_thread", Topology.Threads)}" : cores;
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
            Topology(), baseMhz, smbiosCpu?.MaxMhz ?? 0, smbiosCpu?.Socket ?? "", virtualization)
        {
            InstructionSets = InstructionSetNames(),
            Microcode = key?.GetValue("Update Revision") is byte[] revision ? ParseMicrocode(revision) : ""
        };
    }

    /// <summary>The processor's microcode revision from the registry's "Update Revision": 4 bytes are the revision itself (AMD), 8 bytes hold it in the second half (Intel) or the first. "" when it is 0 or of another length.</summary>
    internal static string ParseMicrocode(ReadOnlySpan<byte> bytes)
    {
        uint value;
        if (bytes.Length == 4) value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        else if (bytes.Length == 8)
        {
            var first = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            var second = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
            value = second != 0 ? second : first;
        }
        else return "";
        return value == 0 ? "" : $"0x{value:X}";
    }

    /// <summary>What this machine's .NET runtime says the processor supports. No extra calls: the runtime has already asked.</summary>
    internal static IReadOnlyList<string> InstructionSetNames()
    {
        if (System.Runtime.Intrinsics.X86.X86Base.IsSupported)
            return X86Names(System.Runtime.Intrinsics.X86.Avx512F.IsSupported, System.Runtime.Intrinsics.X86.Avx2.IsSupported, System.Runtime.Intrinsics.X86.Avx.IsSupported,
                System.Runtime.Intrinsics.X86.Fma.IsSupported, System.Runtime.Intrinsics.X86.Sse42.IsSupported, System.Runtime.Intrinsics.X86.Aes.IsSupported);
        if (System.Runtime.Intrinsics.Arm.ArmBase.IsSupported)
            return ArmNames(System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported, System.Runtime.Intrinsics.Arm.Aes.IsSupported, System.Runtime.Intrinsics.Arm.Sha256.IsSupported,
                System.Runtime.Intrinsics.Arm.Crc32.IsSupported, System.Runtime.Intrinsics.Arm.Dp.IsSupported);
        return [];
    }

    /// <summary>AVX is left out when AVX2 is there: every processor with the second has the first, and saying both is noise.</summary>
    internal static IReadOnlyList<string> X86Names(bool avx512, bool avx2, bool avx, bool fma, bool sse42, bool aes)
    {
        var names = new List<string>();
        if (avx512) names.Add("AVX-512");
        if (avx2) names.Add("AVX2");
        else if (avx) names.Add("AVX");
        if (fma) names.Add("FMA");
        if (sse42) names.Add("SSE4.2");
        if (aes) names.Add("AES-NI");
        return names;
    }

    internal static IReadOnlyList<string> ArmNames(bool neon, bool aes, bool sha256, bool crc32, bool dotProd)
    {
        var names = new List<string>();
        if (neon) names.Add("NEON");
        if (aes) names.Add("AES");
        if (sha256) names.Add("SHA-256");
        if (crc32) names.Add("CRC32");
        if (dotProd) names.Add("DotProd");
        return names;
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
