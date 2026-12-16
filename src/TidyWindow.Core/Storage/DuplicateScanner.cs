using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace TidyWindow.Next.Core;

public sealed record DuplicateOptions(IReadOnlyList<string> Folders, long MinBytes = DuplicateOptions.DefaultMinBytes, bool IncludeDeveloperFolders = false)
{
    public const long DefaultMinBytes = 1024 * 1024;
    /// <summary>The sizes the page offers: 64 KB, 1 MB, 10 MB and 100 MB.</summary>
    public static readonly IReadOnlyList<long> MinimumSizes = [64 * 1024, 1024 * 1024, 10L * 1024 * 1024, 100L * 1024 * 1024];
}

public sealed record DuplicateFile(string Path, long Length, DateTimeOffset Modified);

/// <summary>Files with exactly the same content. <see cref="WastedBytes"/> is what is spent on the copies beyond the first.</summary>
public sealed record DuplicateGroup(string Hash, long Length, IReadOnlyList<DuplicateFile> Files)
{
    public long WastedBytes => Length * Math.Max(0, Files.Count - 1);
    public string Name => System.IO.Path.GetFileName(Files[0].Path);
}

public sealed record DuplicateProgress(string Phase, long Done, long Total);

/// <param name="FilesChecked">Files that were big enough to be considered.</param>
/// <param name="Unreadable">Files that could not be read (open in another program, or gone) and so were left out.</param>
public sealed record DuplicateScanResult(IReadOnlyList<DuplicateGroup> Groups, long FilesChecked, int Unreadable, TimeSpan Elapsed)
{
    public long WastedBytes => Groups.Sum(x => x.WastedBytes);
}

/// <summary>
/// Places no duplicate search may look in or touch, however it is asked: the files Windows and the programs depend on, the Recycle Bin, and TidyWindow's own undo folder (which
/// would otherwise show every held file as a copy of its original). Checked when a folder is scanned and again before any file is moved.
/// </summary>
public static class DuplicatePathGuard
{
    private static readonly string[] ProtectedNames = ["$Recycle.Bin", "System Volume Information", "$WinREAgent", "Windows.old"];

    /// <param name="extraProtected">More folders to keep out, such as the undo folder.</param>
    public static bool IsProtected(string path, IEnumerable<string>? extraProtected = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
        // A drive's root is not a place to look for copies; the person picks a folder.
        if (full.Length <= 3) return true;
        foreach (var segment in full.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            if (ProtectedNames.Contains(segment, StringComparer.OrdinalIgnoreCase)) return true;
        var systemDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
        var roots = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Path.Combine(systemDrive, "Windows"), Path.Combine(systemDrive, "Program Files"), Path.Combine(systemDrive, "Program Files (x86)"), Path.Combine(systemDrive, "ProgramData")
        };
        if (extraProtected is not null) roots.AddRange(extraProtected);
        return roots.Any(root => root.Length > 0 && Inside(full, root));
    }

    private static bool Inside(string path, string folder)
    {
        folder = folder.TrimEnd('\\');
        return path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + '\\', StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Finds files that are exactly the same, cheaply. Hashing every file would read the whole drive, so each step throws away what cannot be a copy before the next, dearer, step:
/// (1) list the folders and keep only files of a size shared with another file; (1.5) drop names of the same file (hard links), which are one file and not a copy;
/// (2) compare the first and last 8 KB of what is left; (3) read in full, with SHA-256, only the files whose start, end and size all agree. Files open elsewhere, hidden or
/// system files, links, and files that exist only in the cloud (reading one would download it) are never looked at.
/// </summary>
public sealed class DuplicateScanner(IEnumerable<string>? extraProtected = null)
{
    private const int EdgeBytes = 8 * 1024, ReadBytes = 256 * 1024, Parallelism = 4;
    private readonly string[] protectedFolders = (extraProtected ?? []).ToArray();

    /// <summary>The personal folders the page offers first: Downloads, Documents, Pictures, Videos, Music and Desktop, wherever Windows keeps them. Only those that exist.</summary>
    public static IReadOnlyList<string> DefaultFolders() =>
        new[] { "DOWNLOADS", "DOCUMENTS", "PICTURES", "VIDEOS", "MUSIC", "DESKTOP" }.Select(CleanupNative.Variable).OfType<string>().Where(Directory.Exists).ToList();

    public async Task<DuplicateScanResult> ScanAsync(DuplicateOptions options, IProgress<DuplicateProgress>? progress, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var unreadable = 0;

        progress?.Report(new DuplicateProgress("Looking through folders", 0, 0));
        var sameSize = Walk(options, progress, cancellationToken, out var checkedFiles);
        var candidates = sameSize.Values.SelectMany(x => x).ToList();

        // Steps 1.5 and 2 in one visit to each file: who the file is on its drive, and what its first and last 8 KB hold.
        var starts = new ConcurrentBag<(DuplicateFile File, string Identity, string Edge)>();
        long compared = 0;
        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken }, (file, _) =>
        {
            var seen = Edge(file);
            if (seen is null) Interlocked.Increment(ref unreadable); else starts.Add((file, seen.Value.Identity, seen.Value.Edge));
            var done = Interlocked.Increment(ref compared);
            if (done % 64 == 0) progress?.Report(new DuplicateProgress("Comparing file starts", done, candidates.Count));
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        var pending = new List<List<DuplicateFile>>();
        foreach (var bucket in starts.GroupBy(x => (x.File.Length, x.Edge)))
        {
            // Names of one file are one file: only the one with the shortest path is kept, and it is not its own copy.
            var files = bucket.GroupBy(x => x.Identity).Select(x => x.OrderBy(y => y.File.Path.Length).ThenBy(y => y.File.Path, StringComparer.OrdinalIgnoreCase).First().File).ToList();
            if (files.Count >= 2) pending.Add(files);
        }

        var hashed = new ConcurrentBag<(DuplicateFile File, string Hash)>();
        var total = pending.Sum(x => x.Count);
        long read = 0;
        await Parallel.ForEachAsync(pending.SelectMany(x => x), new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken }, (file, token) =>
        {
            var hash = HashFile(file, token);
            if (hash is null) Interlocked.Increment(ref unreadable); else hashed.Add((file, hash));
            progress?.Report(new DuplicateProgress("Reading files in full", Interlocked.Increment(ref read), total));
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        var groups = hashed.GroupBy(x => (x.File.Length, x.Hash)).Where(x => x.Count() >= 2)
            .Select(x => new DuplicateGroup(x.Key.Hash, x.Key.Length, x.Select(y => y.File).OrderBy(y => y.Path, StringComparer.OrdinalIgnoreCase).ToList()))
            .OrderByDescending(x => x.WastedBytes).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new DuplicateScanResult(groups, checkedFiles, unreadable, clock.Elapsed);
    }

    /// <summary>Step 1: the files worth comparing, keeping only those whose size another file shares.</summary>
    private Dictionary<long, List<DuplicateFile>> Walk(DuplicateOptions options, IProgress<DuplicateProgress>? progress, CancellationToken cancellationToken, out long considered)
    {
        const uint Skipped = StorageWin32.ReparseAttribute | StorageWin32.HiddenAttribute | StorageWin32.SystemAttribute | StorageWin32.OfflineAttribute | StorageWin32.RecallOnOpenAttribute | StorageWin32.RecallOnDataAccessAttribute;
        var bySize = new Dictionary<long, List<DuplicateFile>>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long count = 0;
        var folders = new Stack<string>(options.Folders.Select(x => x.TrimEnd('\\')).Where(x => Directory.Exists(x) && !DuplicatePathGuard.IsProtected(x, protectedFolders)).Reverse());
        while (folders.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = folders.Pop();
            StorageWin32.List(folder, (name, attributes, size, written) =>
            {
                if ((attributes & StorageWin32.DirectoryAttribute) != 0)
                {
                    if ((attributes & (StorageWin32.ReparseAttribute | StorageWin32.HiddenAttribute | StorageWin32.SystemAttribute)) != 0) return;
                    if (!options.IncludeDeveloperFolders && (name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))) return;
                    var path = SpaceTreeBuilder.Join(folder, name.ToString());
                    if (!DuplicatePathGuard.IsProtected(path, protectedFolders)) folders.Push(path);
                    return;
                }
                if ((attributes & Skipped) != 0 || size < Math.Max(options.MinBytes, 1)) return;
                var file = SpaceTreeBuilder.Join(folder, name.ToString());
                // Two chosen folders can overlap (a custom folder inside Pictures): a file is only listed once.
                if (!seenPaths.Add(file)) return;
                count++;
                if (!bySize.TryGetValue(size, out var list)) bySize[size] = list = [];
                list.Add(new DuplicateFile(file, size, SpaceTreeBuilder.ToTime(written)));
            });
            if (count % 256 == 0) progress?.Report(new DuplicateProgress("Looking through folders", count, 0));
        }
        considered = count;
        return bySize.Where(x => x.Value.Count >= 2).ToDictionary(x => x.Key, x => x.Value);
    }

    /// <summary>The file's identity on its drive and a fingerprint of its first and last 8 KB. Null when it cannot be opened, or is not the size it was.</summary>
    private static (string Identity, string Edge)? Edge(DuplicateFile file)
    {
        try
        {
            using var handle = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None);
            if (RandomAccess.GetLength(handle) != file.Length || StorageWin32.Identity(handle) is not { } identity) return null;
            var edges = new byte[EdgeBytes * 2];
            var first = RandomAccess.Read(handle, edges.AsSpan(0, EdgeBytes), 0);
            var last = RandomAccess.Read(handle, edges.AsSpan(EdgeBytes), Math.Max(0, file.Length - EdgeBytes));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(edges, 0, first);
            hash.AppendData(edges, EdgeBytes, last);
            return ($"{identity.Volume:x}:{identity.Index:x}", Convert.ToHexString(hash.GetHashAndReset()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Step 3: SHA-256 of the whole file, read once from start to end. Null when the file cannot be read to the end as it was.</summary>
    private static string? HashFile(DuplicateFile file, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBytes);
        try
        {
            using var handle = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
            if (RandomAccess.GetLength(handle) != file.Length) return null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long offset = 0;
            while (offset < file.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var got = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(ReadBytes, file.Length - offset)), offset);
                if (got <= 0) return null;
                hash.AppendData(buffer, 0, got);
                offset += got;
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
