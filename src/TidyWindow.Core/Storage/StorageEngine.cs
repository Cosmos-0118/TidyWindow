namespace TidyWindow.Next.Core;

/// <summary>A finished size scan, and a quiet note when it was not done the way the person would expect (the fast way was not possible).</summary>
public sealed record SpaceScanOutcome(SpaceScanResult Result, string? Note);

/// <summary>Everything the Storage page asks of the system, in one place the page's tests can replace.</summary>
public interface IStorageEngine
{
    IReadOnlyList<DriveSummary> Drives();
    Task<SpaceScanOutcome> ScanAsync(string path, IProgress<SpaceScanProgress> progress, CancellationToken cancellationToken);
    Task<IReadOnlyList<VhdxDisk>> DisksAsync(IEnumerable<string> custom, CancellationToken cancellationToken);
    Task<VhdxCompactResult> CompactAsync(VhdxCompactRequest request, IProgress<string> steps);
    Task<DuplicateScanResult> FindDuplicatesAsync(DuplicateOptions options, IProgress<DuplicateProgress> progress, CancellationToken cancellationToken);
}

/// <summary>
/// The real thing. A whole NTFS drive is sized by the administrator helper in seconds; when permission is declined, or the helper cannot run, it is walked folder by folder
/// instead, which takes longer but needs nothing, and the outcome carries a short note saying so. A folder, or a drive that is not NTFS, is always walked.
/// </summary>
/// <param name="isNtfsDrive">Says whether a path is the root of a local NTFS drive. Replaceable in tests, which must not read a whole real drive.</param>
public sealed class StorageEngine(StorageSession session, IEnumerable<string>? protectedFolders = null, Func<string, bool>? isNtfsDrive = null) : IStorageEngine
{
    private readonly DuplicateScanner duplicates = new(protectedFolders);
    private readonly Func<string, bool> isNtfs = isNtfsDrive ?? IsNtfsDrive;

    public IReadOnlyList<DriveSummary> Drives() => StorageDrives.Fixed();

    public async Task<SpaceScanOutcome> ScanAsync(string path, IProgress<SpaceScanProgress> progress, CancellationToken cancellationToken)
    {
        string? note = null;
        if (isNtfs(path))
        {
            try
            {
                await session.OpenAsync(cancellationToken).ConfigureAwait(false);
                return new SpaceScanOutcome(await session.ScanDriveAsync(path, progress, cancellationToken).ConfigureAwait(false), null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { note = "Permission was declined, so folders were read one by one."; }
            catch (UnauthorizedAccessException) { note = "Without administrator permission, folders were read one by one."; }
            catch (IOException ex) when (!cancellationToken.IsCancellationRequested) { note = $"The fast scan could not run ({ex.Message.TrimEnd('.')}), so folders were read one by one."; }
        }
        return new SpaceScanOutcome(await DirectorySpaceScanner.ScanAsync(path, progress, cancellationToken).ConfigureAwait(false), note);
    }

    public Task<IReadOnlyList<VhdxDisk>> DisksAsync(IEnumerable<string> custom, CancellationToken cancellationToken) => VhdxInspector.DiscoverAsync(custom, cancellationToken);

    public async Task<VhdxCompactResult> CompactAsync(VhdxCompactRequest request, IProgress<string> steps)
    {
        await session.OpenAsync().ConfigureAwait(false);
        return await session.CompactAsync(request, steps).ConfigureAwait(false);
    }

    public Task<DuplicateScanResult> FindDuplicatesAsync(DuplicateOptions options, IProgress<DuplicateProgress> progress, CancellationToken cancellationToken) =>
        duplicates.ScanAsync(options, progress, cancellationToken);

    /// <summary>True for the root of a local NTFS drive ("C:\"), the one thing the fast scan can read.</summary>
    private static bool IsNtfsDrive(string path)
    {
        var root = Path.GetPathRoot(path);
        return root is { Length: 3 } && string.Equals(root, path.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase)
            && StorageDrives.Fixed().Any(x => string.Equals(x.Root, root, StringComparison.OrdinalIgnoreCase) && x.IsNtfs);
    }
}
