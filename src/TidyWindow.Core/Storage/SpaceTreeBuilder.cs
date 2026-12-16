using System.Buffers;

namespace TidyWindow.Next.Core;

/// <summary>
/// Collects what a scan finds, one entry per folder or file in flat arrays (a drive can hold millions of them), then boils it down to the few thousand nodes the Space Map shows.
/// Both scanners fill it the same way, so both give the same answer for the same files. Every size on a folder is the whole subtree's, whether or not the files below are kept:
/// pruning only decides what is listed, never what is counted. Not safe for two threads at once; a caller that fills it from several serialises its calls, or gives each thread
/// its own <see cref="Filler"/> over entries no other thread writes. <see cref="Build"/> only reads the entries, so it can be called again after entries were cleared or changed.
/// </summary>
internal sealed class SpaceTreeBuilder
{
    /// <summary>A folder smaller than this is only listed when it is one of its parent's biggest.</summary>
    public const long KeepFolderBytes = 512 * 1024;
    public const int KeepFoldersPerParent = 40;
    /// <summary>The longest ranked list of files. It is also what the "Largest files" view shows.</summary>
    public const int LargestFileCount = 250;
    /// <summary>A file this big is listed under its folder, up to <see cref="KeepFilesPerFolder"/> in a folder.</summary>
    public const long KeepFileBytes = 10L * 1024 * 1024;
    public const int KeepFilesPerFolder = 20;
    /// <summary>A file this big is always listed, up to <see cref="KeepHugeFilesPerFolder"/> in a folder.</summary>
    public const long KeepHugeFileBytes = 50L * 1024 * 1024;
    public const int KeepHugeFilesPerFolder = 100;

    private const byte Unused = 0, FolderKind = 1, FileKind = 2;
    private const int PageBits = 20, PageSize = 1 << PageBits;

    private byte[] kind;
    private int[] parent, nameAt;
    private byte[] nameLength;
    private long[] allocated, logical, modified;
    private readonly List<char[]> pages = [];
    private readonly object pageGate = new();
    private char[]? current;
    private int currentIndex, pageUsed = PageSize;
    private int highest = -1;
    private int entries;

    public SpaceTreeBuilder(int capacity)
    {
        capacity = Math.Max(capacity, 16);
        kind = new byte[capacity]; parent = new int[capacity]; nameAt = new int[capacity]; nameLength = new byte[capacity];
        allocated = new long[capacity]; logical = new long[capacity]; modified = new long[capacity];
    }

    public int Capacity => kind.Length;
    /// <summary>How many entries exist: declared and not cleared since.</summary>
    public int Entries => entries;

    /// <summary>Makes room for entry numbers below <paramref name="capacity"/>.</summary>
    public void Reserve(int capacity)
    {
        if (capacity <= kind.Length) return;
        var size = Math.Max(capacity, kind.Length * 2);
        Array.Resize(ref kind, size); Array.Resize(ref parent, size); Array.Resize(ref nameAt, size); Array.Resize(ref nameLength, size);
        Array.Resize(ref allocated, size); Array.Resize(ref logical, size); Array.Resize(ref modified, size);
    }

    public bool IsDeclared(int id) => (uint)id < (uint)kind.Length && kind[id] != Unused;

    public bool HasName(int id) => nameLength[id] != 0;

    /// <summary>Says that entry <paramref name="id"/> exists and whether it is a folder. A folder stays a folder if a later record calls it a file.</summary>
    public void Declare(int id, bool folder)
    {
        if (kind[id] == Unused) entries++;
        if (kind[id] != FolderKind) kind[id] = folder ? FolderKind : FileKind;
        if (id > highest) highest = id;
    }

    /// <summary>Forgets an entry completely (a deleted file) so it can be declared again as something else. Its parent link, name, sizes and time are dropped with it.</summary>
    public void Clear(int id)
    {
        if ((uint)id >= (uint)kind.Length || kind[id] == Unused) return;
        kind[id] = Unused; parent[id] = 0; nameLength[id] = 0; nameAt[id] = 0;
        allocated[id] = 0; logical[id] = 0; modified[id] = 0;
        entries--;
    }

    /// <summary>Gives the entry its name and where it lives, replacing any name it had. Names longer than 255 characters (Windows allows none) are cut.</summary>
    public void Name(int id, int parentId, ReadOnlySpan<char> name)
    {
        var length = Math.Min(name.Length, byte.MaxValue);
        if (nameLength[id] >= length && length > 0)
        {
            // A rename to something no longer than the old name reuses its room, so a file renamed again and again does not eat pages.
            name[..length].CopyTo(pages[nameAt[id] >> PageBits].AsSpan(nameAt[id] & (PageSize - 1)));
            nameLength[id] = (byte)length;
            parent[id] = parentId;
            return;
        }
        if (current is null || pageUsed + length > PageSize) { (currentIndex, current) = NewPage(); pageUsed = 0; }
        name[..length].CopyTo(current.AsSpan(pageUsed));
        nameAt[id] = (currentIndex << PageBits) | pageUsed;
        nameLength[id] = (byte)length;
        pageUsed += length;
        parent[id] = parentId;
    }

    public void Size(int id, long allocatedBytes, long logicalBytes) { allocated[id] = allocatedBytes; logical[id] = logicalBytes; }

    /// <summary>When the entry was last written, as a FILETIME.</summary>
    public void Modified(int id, long fileTime) => modified[id] = fileTime;

    public long AllocatedOf(int id) => allocated[id];

    private ReadOnlySpan<char> NameOf(int id) => nameLength[id] == 0 ? default : pages[nameAt[id] >> PageBits].AsSpan(nameAt[id] & (PageSize - 1), nameLength[id]);

    internal static ReadOnlySpan<char> ExtensionOf(ReadOnlySpan<char> name)
    {
        var dot = name.LastIndexOf('.');
        return dot <= 0 || dot == name.Length - 1 ? default : name[(dot + 1)..];
    }

    // ---- Filling from several threads ----

    /// <summary>
    /// One thread's way of filling entries no other thread touches: every entry is written by exactly one filler, and the names go to pages of the filler's own, so nothing is locked
    /// but the handing out of a new page. <see cref="Finish"/> adds what it did to the builder; call it once, from any thread, after the filler is done.
    /// </summary>
    public sealed class Filler(SpaceTreeBuilder builder)
    {
        private char[]? page;
        private int pageIndex, used, count, top = -1;

        /// <summary>Writes a whole entry. <paramref name="id"/> must be below <see cref="Capacity"/> and written by this filler only.</summary>
        public void Put(int id, bool folder, bool hasName, int parentId, ReadOnlySpan<char> name, bool hasData, long allocatedBytes, long logicalBytes, long fileTime)
        {
            var b = builder;
            if (b.kind[id] == Unused) count++;
            b.kind[id] = folder ? FolderKind : FileKind;
            if (id > top) top = id;
            if (hasName)
            {
                var length = Math.Min(name.Length, byte.MaxValue);
                if (page is null || used + length > PageSize) { (pageIndex, page) = b.NewPage(); used = 0; }
                name[..length].CopyTo(page.AsSpan(used));
                b.nameAt[id] = (pageIndex << PageBits) | used;
                b.nameLength[id] = (byte)length;
                used += length;
                b.parent[id] = parentId;
            }
            if (hasData) { b.allocated[id] = allocatedBytes; b.logical[id] = logicalBytes; }
            if (fileTime != 0) b.modified[id] = fileTime;
        }

        public void Finish()
        {
            Interlocked.Add(ref builder.entries, count);
            int seen;
            while ((seen = Volatile.Read(ref builder.highest)) < top && Interlocked.CompareExchange(ref builder.highest, top, seen) != seen) { }
            count = 0; top = -1;
        }
    }

    private (int Index, char[] Page) NewPage()
    {
        var page = new char[PageSize];
        lock (pageGate) { pages.Add(page); return (pages.Count - 1, page); }
    }

    // ---- Boiling it down ----

    /// <summary>Totals every folder, ranks the files and keeps only what is worth listing. Reads the entries and changes none, so it can be asked again after they change.</summary>
    /// <param name="rootId">The entry the scan started from. Entries whose parents do not lead to it (deleted folders, a damaged table) are left out.</param>
    /// <param name="rootPath">What the root is called, and the start of every path: "C:\" or a folder.</param>
    public SpaceScanResult Build(int rootId, string rootPath, string method, long volumeTotal, long volumeFree, TimeSpan elapsed, int accessDenied, CancellationToken cancellationToken)
    {
        if (!IsDeclared(rootId)) Declare(rootId, folder: true);
        var count = highest + 1;
        int[]? start = null, children = null, next = null, order = null, files = null, folders = null, folderIndex = null;
        long[]? sumAllocated = null, sumLogical = null, folderKinds = null;
        bool[]? kept = null;
        try
        {
            // Children of every folder, grouped in one array: count them, turn the counts into start offsets, then place each entry.
            start = Take<int>(count + 1);
            for (var id = 0; id < count; id++)
                if (kind[id] != Unused && id != rootId && IsFolder(parent[id])) start[parent[id]]++;
            var total = 0;
            for (var id = 0; id <= count; id++) { var here = start[id]; start[id] = total; total += here; }
            children = Take<int>(total, clear: false);
            next = Take<int>(count + 1, clear: false);
            start.AsSpan(0, count + 1).CopyTo(next);
            for (var id = 0; id < count; id++)
                if (kind[id] != Unused && id != rootId && IsFolder(parent[id])) children[next[parent[id]]++] = id;

            // Top-down order, so a parent always comes before what is inside it; the sums below walk it backwards.
            order = Take<int>(count, clear: false);
            var reached = 0;
            order[reached++] = rootId;
            for (var at = 0; at < reached; at++)
            {
                var id = order[at];
                if (kind[id] != FolderKind) continue;
                for (var child = start[id]; child < start[id + 1]; child++) order[reached++] = children[child];
                if ((at & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            }

            // A folder's total is its own size plus everything below it. The sums live in arrays of their own, so the entries keep the size each one was given.
            sumAllocated = Take<long>(count, clear: false); sumLogical = Take<long>(count, clear: false);
            allocated.AsSpan(0, count).CopyTo(sumAllocated); logical.AsSpan(0, count).CopyTo(sumLogical);
            files = Take<int>(count); folders = Take<int>(count);

            // What kind of file fills each folder, over every file below it and not only the ones that get listed. Folders get dense numbers so the tallies stay a small flat
            // array (a few megabytes for a hundred thousand folders) that the same bottom-up walk fills: a file adds to its folder, a folder adds its tally to its parent.
            folderIndex = Take<int>(count, clear: false);
            var folderCount = 0;
            for (var at = 0; at < reached; at++) if (kind[order[at]] == FolderKind) folderIndex[order[at]] = folderCount++;
            folderKinds = Take<long>(folderCount * CategoryCount);
            var categories = new long[CategoryCount];

            for (var at = reached - 1; at > 0; at--)
            {
                var id = order[at]; var up = parent[id];
                sumAllocated[up] += sumAllocated[id]; sumLogical[up] += sumLogical[id];
                if (kind[id] == FileKind)
                {
                    files[up]++;
                    var size = sumAllocated[id];
                    if (size > 0)
                    {
                        var category = (int)StorageCategories.Classify(ExtensionOf(NameOf(id)));
                        categories[category] += size;
                        if (kind[up] == FolderKind) folderKinds[folderIndex[up] * CategoryCount + category] += size;
                    }
                }
                else
                {
                    files[up] += files[id]; folders[up] += folders[id] + 1;
                    if (kind[up] == FolderKind)
                    {
                        var from = folderKinds.AsSpan(folderIndex[id] * CategoryCount, CategoryCount);
                        var into = folderKinds.AsSpan(folderIndex[up] * CategoryCount, CategoryCount);
                        for (var c = 0; c < CategoryCount; c++) into[c] += from[c];
                    }
                }
                if ((at & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            }

            // One pass over the files: the biggest files on the drive, and the ones big enough to list under their folder.
            var largest = new PriorityQueue<int, long>();
            var big = new List<int>();
            for (var at = 1; at < reached; at++)
            {
                var id = order[at];
                if (kind[id] != FileKind) continue;
                var size = sumAllocated[id];
                if (size <= 0) continue;
                if (largest.Count < LargestFileCount) largest.Enqueue(id, size);
                else if (largest.TryPeek(out _, out var smallest) && size > smallest) largest.EnqueueDequeue(id, size);
                if (size >= KeepFileBytes) big.Add(id);
                if ((at & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            }

            // What to list: a folder if it is not tiny or is among its parent's biggest, and the largest files inside the folders that are listed.
            kept = Take<bool>(count);
            kept[rootId] = true;
            var ranked = new List<int>();
            long[] sums = sumAllocated;
            for (var at = 0; at < reached; at++)
            {
                var id = order[at];
                if (kind[id] != FolderKind || !kept[id]) continue;
                ranked.Clear();
                for (var child = start[id]; child < start[id + 1]; child++) if (kind[children[child]] == FolderKind) ranked.Add(children[child]);
                ranked.Sort((a, b) => sums[a] != sums[b] ? sums[b].CompareTo(sums[a]) : a.CompareTo(b));
                for (var rank = 0; rank < ranked.Count; rank++)
                    if (rank < KeepFoldersPerParent || sums[ranked[rank]] >= KeepFolderBytes) kept[ranked[rank]] = true;
            }
            big.Sort((a, b) => parent[a] != parent[b] ? parent[a].CompareTo(parent[b]) : sums[a] != sums[b] ? sums[b].CompareTo(sums[a]) : a.CompareTo(b));
            var keptFiles = new HashSet<int>();
            for (int i = 0, rank = 0; i < big.Count; i++)
            {
                rank = i > 0 && parent[big[i]] == parent[big[i - 1]] ? rank + 1 : 0;
                if (!kept[parent[big[i]]]) continue;
                if (rank < KeepFilesPerFolder || (sums[big[i]] >= KeepHugeFileBytes && rank < KeepHugeFilesPerFolder)) keptFiles.Add(big[i]);
            }

            var nodes = new List<SpaceNode>();
            var numbers = new Dictionary<int, int>();
            for (var at = 0; at < reached; at++)
            {
                var id = order[at];
                var isFile = kind[id] == FileKind;
                if (isFile ? !keptFiles.Contains(id) : !kept[id]) continue;
                numbers[id] = nodes.Count;
                nodes.Add(new SpaceNode(nodes.Count, at == 0 ? -1 : numbers[parent[id]], at == 0 ? rootPath : new string(NameOf(id)), sumAllocated[id], sumLogical[id],
                    isFile ? 0 : files[id], isFile ? 0 : folders[id], isFile, isFile ? ToTime(modified[id]) : null,
                    isFile ? FileCategory.Other : DominantOf(folderKinds.AsSpan(folderIndex[id] * CategoryCount, CategoryCount), sumAllocated[id])));
            }

            var biggest = new List<LargestFileItem>(largest.Count);
            while (largest.TryDequeue(out var id, out _))
            {
                var name = new string(NameOf(id));
                var folder = PathOf(parent[id], rootId, rootPath);
                biggest.Add(new LargestFileItem(Join(folder, name), name, folder, Path.GetExtension(name), StorageCategories.Classify(ExtensionOf(name)), sumAllocated[id], sumLogical[id], ToTime(modified[id])));
            }
            biggest.Reverse();

            var byCategory = new Dictionary<FileCategory, long>();
            foreach (var category in Enum.GetValues<FileCategory>()) if (categories[(int)category] > 0) byCategory[category] = categories[(int)category];
            return new SpaceScanResult(rootPath, method, volumeTotal, volumeFree, sumAllocated[rootId], sumLogical[rootId], files[rootId], folders[rootId], elapsed, nodes, biggest, byCategory, accessDenied);
        }
        finally
        {
            Give(start); Give(children); Give(next); Give(order); Give(files); Give(folders); Give(folderIndex); Give(sumAllocated); Give(sumLogical); Give(folderKinds); Give(kept);
        }
    }

    private static readonly int CategoryCount = Enum.GetValues<FileCategory>().Length;

    /// <summary>
    /// The kind that fills most of a folder, judged only among the kinds that are recognised, and only when those make up at least a quarter of the folder. A project full of build
    /// output nobody has a name for is still a code folder; a folder that is mostly unrecognised stays <see cref="FileCategory.Other"/> instead of passing for the little it has.
    /// </summary>
    internal static FileCategory DominantOf(ReadOnlySpan<long> bytesByCategory, long folderBytes)
    {
        long known = 0, best = 0;
        var pick = FileCategory.Other;
        for (var c = 0; c < bytesByCategory.Length; c++)
        {
            if (c == (int)FileCategory.Other) continue;
            known += bytesByCategory[c];
            if (bytesByCategory[c] > best) { best = bytesByCategory[c]; pick = (FileCategory)c; }
        }
        return pick != FileCategory.Other && known > 0 && known >= (folderBytes + 3) / 4 ? pick : FileCategory.Other;
    }

    // The work arrays of a build are big on a whole drive and built again for every refresh, so they are borrowed instead of allocated; a borrowed array can be longer than asked.
    private static T[] Take<T>(int length, bool clear = true)
    {
        var array = ArrayPool<T>.Shared.Rent(length);
        if (clear) Array.Clear(array, 0, length);
        return array;
    }

    private static void Give<T>(T[]? array) { if (array is not null) ArrayPool<T>.Shared.Return(array); }

    private bool IsFolder(int id) => (uint)id < (uint)kind.Length && kind[id] == FolderKind;

    private string PathOf(int folder, int rootId, string rootPath)
    {
        // Walks up to the root; a loop in a damaged table ends at the depth limit instead of hanging.
        var names = new List<string>();
        for (var id = folder; id != rootId && IsFolder(id) && names.Count < 512; id = parent[id]) names.Add(new string(NameOf(id)));
        var path = rootPath;
        for (var i = names.Count - 1; i >= 0; i--) path = Join(path, names[i]);
        return path;
    }

    internal static string Join(string folder, string name) => folder.EndsWith('\\') ? folder + name : folder + '\\' + name;

    internal static DateTimeOffset ToTime(long fileTime) => fileTime is > 0 and < 2650467743999999999L ? new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime), TimeSpan.Zero) : DateTimeOffset.UnixEpoch;
}
