using System.Runtime.Versioning;

namespace TidyWindow.Next.Core;

/// <summary>One part of the snapshot: what was read, or why it could not be. One part failing never hides the others.</summary>
public sealed record SectionResult<T>(T? Value, string? Error) where T : class
{
    public static SectionResult<T> Ok(T value) => new(value, null);
    public static SectionResult<T> Fail(string error) => new(null, error);

    public bool IsOk => Value is not null;
}

/// <summary>Everything the Health page knows about this PC at one moment, apart from the battery, which has its own check.</summary>
public sealed record SystemSnapshot(
    DateTime TakenAt,
    SectionResult<SystemSummary> System,
    SectionResult<CpuInfo> Cpu,
    SectionResult<MemoryInfo> Memory,
    SectionResult<GraphicsInfo> Graphics,
    SectionResult<StorageInfo> Storage,
    SectionResult<NetworkInfo> Network);

/// <summary>Reads the whole PC. Reading never changes anything.</summary>
public interface ISystemInfoReader
{
    /// <summary>Always answers: a part that cannot be read says so in its own result. Throws <see cref="OperationCanceledException"/> when cancelled.</summary>
    SystemSnapshot Read(DateTime now, CancellationToken cancel);
}

/// <summary>Reads this PC with Windows' own interfaces: no WMI, no driver, no administrator permission and no program started.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSystemInfoReader : ISystemInfoReader
{
    public SystemSnapshot Read(DateTime now, CancellationToken cancel)
    {
        // The firmware tables are read once and shared by the parts that use them.
        cancel.ThrowIfCancellationRequested();
        var smbios = SmbiosParser.ReadSystem();
        return new(now,
            Section(() => SystemSummaryReader.Read(smbios), cancel),
            Section(() => CpuInfoReader.Read(smbios), cancel),
            Section(() => MemoryInfoReader.Read(smbios), cancel),
            Section(GraphicsInfoReader.Read, cancel),
            Section(StorageInfoReader.Read, cancel),
            Section(NetworkInfoReader.Read, cancel));
    }

    private static SectionResult<T> Section<T>(Func<T> read, CancellationToken cancel) where T : class
    {
        cancel.ThrowIfCancellationRequested();
        try { return SectionResult<T>.Ok(read()); }
        // A probe that fails is reported as "Unavailable" for its own card, with the reason, instead of failing the page.
        catch (Exception ex) when (ex is not OperationCanceledException) { return SectionResult<T>.Fail(ex.Message); }
    }
}
