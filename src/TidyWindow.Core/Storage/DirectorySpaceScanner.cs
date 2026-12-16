using System.Diagnostics;
using System.Threading.Channels;

namespace TidyWindow.Next.Core;

/// <summary>
/// Sizes a folder (or a whole drive) by walking it, folder by folder, the way Windows itself would. It needs no administrator rights and works on any file system, so it is
/// what runs for a folder the person picked, for a drive that is not NTFS, and for an NTFS drive when permission for the faster file-table scan was declined. Folders that are
/// junctions or symbolic links are not entered, so a link back up the tree cannot loop and a link out of the tree is not counted twice. Folders that cannot be opened are
/// counted and skipped. A walk lists folders in parallel, a few at a time: more than that only makes a spinning disk seek.
/// </summary>
public static class DirectorySpaceScanner
{
    public static async Task<SpaceScanResult> ScanAsync(string path, IProgress<SpaceScanProgress>? progress, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(path);
        if (root.Length > 3) root = root.TrimEnd('\\');
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("That folder is not there any more.");
        var clock = Stopwatch.StartNew();
        var cluster = StorageWin32.ClusterBytes(root);
        var builder = new SpaceTreeBuilder(1 << 16);
        builder.Declare(0, folder: true);
        var next = 1;
        long entries = 0, bytes = 0;
        var denied = 0;
        var pending = 1;
        var reported = Stopwatch.StartNew();
        var gate = new object();
        var work = Channel.CreateUnbounded<(int Id, string Path)>();
        work.Writer.TryWrite((0, root));

        void Say() => progress?.Report(new SpaceScanProgress("Reading folders", Interlocked.Read(ref entries), 0, Interlocked.Read(ref bytes)));

        void Visit(int folder, string directory)
        {
            var found = new List<(string Name, bool Folder, long Allocated, long Logical, long Written)>();
            var error = StorageWin32.List(directory, (name, attributes, size, written) =>
            {
                if ((attributes & StorageWin32.DirectoryAttribute) != 0)
                {
                    // A junction or link is somewhere else's folder: entering it would count that folder twice, or never end.
                    if ((attributes & StorageWin32.ReparseAttribute) == 0) found.Add((name.ToString(), true, 0, 0, written));
                    return;
                }
                found.Add((name.ToString(), false, AllocatedSize(directory, name, attributes, size, cluster), size, written));
            });
            if (error == StorageWin32.ErrorAccessDenied) Interlocked.Increment(ref denied);
            if (found.Count == 0) return;

            // Numbers are handed out and the tree filled under one lock, a whole folder at a time, so workers rarely wait on each other.
            var subfolders = new List<(int, string)>();
            lock (gate)
            {
                builder.Reserve(next + found.Count);
                foreach (var entry in found)
                {
                    var id = next++;
                    builder.Declare(id, entry.Folder);
                    builder.Name(id, folder, entry.Name);
                    builder.Size(id, entry.Allocated, entry.Logical);
                    builder.Modified(id, entry.Written);
                    if (entry.Folder) subfolders.Add((id, SpaceTreeBuilder.Join(directory, entry.Name)));
                }
            }
            Interlocked.Add(ref entries, found.Count);
            Interlocked.Add(ref bytes, found.Sum(x => x.Allocated));
            Interlocked.Add(ref pending, subfolders.Count);
            foreach (var subfolder in subfolders) work.Writer.TryWrite(subfolder);
        }

        var workers = Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount, 2, 8)).Select(_ => Task.Run(async () =>
        {
            await foreach (var (id, directory) in work.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    Visit(id, directory);
                    if (reported.ElapsedMilliseconds >= 200) { reported.Restart(); Say(); }
                }
                finally { if (Interlocked.Decrement(ref pending) == 0) work.Writer.TryComplete(); }
            }
        }, cancellationToken)).ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);

        progress?.Report(new SpaceScanProgress("Adding up folders", entries, 0, bytes));
        var (total, free) = Volume(root);
        return builder.Build(0, root, "walk", total, free, clock.Elapsed, denied, cancellationToken);
    }

    /// <summary>
    /// Whole clusters, as the drive allocates them: a 1-byte file takes a cluster. A compressed or sparse file takes what it really does, and a file that is only a placeholder for
    /// something in the cloud takes nothing, so OneDrive's "files on demand" are not counted as space on this drive.
    /// </summary>
    private static long AllocatedSize(string directory, ReadOnlySpan<char> name, uint attributes, long size, int cluster)
    {
        if ((attributes & (StorageWin32.OfflineAttribute | StorageWin32.RecallOnOpenAttribute | StorageWin32.RecallOnDataAccessAttribute)) != 0) return 0;
        var physical = size;
        if ((attributes & (StorageWin32.SparseAttribute | StorageWin32.CompressedAttribute)) != 0)
            physical = StorageWin32.SizeOnDisk(SpaceTreeBuilder.Join(directory, name.ToString())) ?? size;
        return physical <= 0 ? 0 : (physical + cluster - 1) / cluster * cluster;
    }

    private static (long Total, long Free) Volume(string root)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(root)!);
            return (drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return (0, 0); }
    }
}
