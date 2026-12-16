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

        void Visit(int folder, string directory, Batch batch)
        {
            // What a folder holds is gathered in the worker's own buffers, so a file costs no allocation; only a folder that is still to be entered gets a string.
            batch.Clear();
            var error = StorageWin32.ListSized(directory, cluster, (name, attributes, allocated, logical, written) =>
            {
                if ((attributes & StorageWin32.DirectoryAttribute) != 0)
                {
                    // A junction or link is somewhere else's folder: entering it would count that folder twice, or never end.
                    if ((attributes & StorageWin32.ReparseAttribute) == 0) batch.Add(name, true, 0, 0, written);
                    return;
                }
                batch.Add(name, false, allocated, logical, written);
            });
            if (error == StorageWin32.ErrorAccessDenied) Interlocked.Increment(ref denied);
            if (batch.Count == 0) return;

            // Numbers are handed out and the tree filled under one lock, a whole folder at a time, so workers rarely wait on each other.
            int first;
            long size = 0;
            var subfolders = 0;
            lock (gate)
            {
                builder.Reserve(next + batch.Count);
                first = next;
                for (var i = 0; i < batch.Count; i++)
                {
                    var id = next++;
                    var entry = batch.Entries[i];
                    builder.Declare(id, entry.Folder);
                    builder.Name(id, folder, batch.NameOf(i));
                    builder.Size(id, entry.Allocated, entry.Logical);
                    builder.Modified(id, entry.Written);
                    size += entry.Allocated;
                    if (entry.Folder) subfolders++;
                }
            }
            Interlocked.Add(ref entries, batch.Count);
            Interlocked.Add(ref bytes, size);
            // Counted before they are queued: the last worker must not close the queue while this folder's own subfolders are still on their way in.
            Interlocked.Add(ref pending, subfolders);
            for (var i = 0; i < batch.Count; i++)
                if (batch.Entries[i].Folder) work.Writer.TryWrite((first + i, SpaceTreeBuilder.Join(directory, new string(batch.NameOf(i)))));
        }

        var workers = Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount, 2, 8)).Select(_ => Task.Run(async () =>
        {
            var batch = new Batch();
            await foreach (var (id, directory) in work.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    Visit(id, directory, batch);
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

    /// <summary>One entry of a folder as a worker gathers it: its name is in the batch's character buffer.</summary>
    private struct Entry
    {
        public int Start, Length;
        public bool Folder;
        public long Allocated, Logical, Written;
    }

    /// <summary>
    /// What one folder holds, gathered in buffers a worker keeps and reuses for every folder it reads: names go into one character array and the rest into an array of entries, so reading
    /// a folder of a thousand files allocates nothing.
    /// </summary>
    private sealed class Batch
    {
        private char[] chars = new char[4096];
        private int used;

        public Entry[] Entries { get; private set; } = new Entry[128];
        public int Count { get; private set; }

        public void Clear() { Count = 0; used = 0; }

        public void Add(ReadOnlySpan<char> name, bool folder, long allocated, long logical, long written)
        {
            if (Count == Entries.Length) { var bigger = new Entry[Entries.Length * 2]; Entries.CopyTo(bigger, 0); Entries = bigger; }
            if (used + name.Length > chars.Length) Array.Resize(ref chars, Math.Max(chars.Length * 2, used + name.Length));
            name.CopyTo(chars.AsSpan(used));
            Entries[Count++] = new Entry { Start = used, Length = name.Length, Folder = folder, Allocated = allocated, Logical = logical, Written = written };
            used += name.Length;
        }

        public ReadOnlySpan<char> NameOf(int index) => chars.AsSpan(Entries[index].Start, Entries[index].Length);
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
