namespace TidyWindow.Next.Core;

/// <summary>
/// Collects what a scan finds, one entry per folder or file in flat arrays (a drive can hold millions of them), then boils it down to the few thousand nodes the Space Map shows.
/// Both scanners fill it the same way, so both give the same answer for the same files. Every size on a folder is the whole subtree's, whether or not the files below are kept:
/// pruning only decides what is listed, never what is counted. Not safe for two threads at once; a caller that fills it from several serialises its calls.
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
    private int pageUsed = PageSize;
    private int highest = -1;

    public SpaceTreeBuilder(int capacity)
    {
        capacity = Math.Max(capacity, 16);
        kind = new byte[capacity]; parent = new int[capacity]; nameAt = new int[capacity]; nameLength = new byte[capacity];
        allocated = new long[capacity]; logical = new long[capacity]; modified = new long[capacity];
    }

    public int Capacity => kind.Length;
    public int Entries { get; private set; }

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
        if (kind[id] == Unused) Entries++;
        if (kind[id] != FolderKind) kind[id] = folder ? FolderKind : FileKind;
        if (id > highest) highest = id;
    }

    /// <summary>Gives the entry its name and where it lives. Names longer than 255 characters (Windows allows none) are cut.</summary>
    public void Name(int id, int parentId, ReadOnlySpan<char> name)
    {
        var length = Math.Min(name.Length, byte.MaxValue);
        if (pageUsed + length > PageSize) { pages.Add(new char[PageSize]); pageUsed = 0; }
        name[..length].CopyTo(pages[^1].AsSpan(pageUsed));
        nameAt[id] = ((pages.Count - 1) << PageBits) | pageUsed;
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

    /// <summary>Totals every folder, ranks the files and keeps only what is worth listing.</summary>
    /// <param name="rootId">The entry the scan started from. Entries whose parents do not lead to it (deleted folders, a damaged table) are left out.</param>
    /// <param name="rootPath">What the root is called, and the start of every path: "C:\" or a folder.</param>
    public SpaceScanResult Build(int rootId, string rootPath, string method, long volumeTotal, long volumeFree, TimeSpan elapsed, int accessDenied, CancellationToken cancellationToken)
    {
        if (!IsDeclared(rootId)) Declare(rootId, folder: true);
        var count = highest + 1;

        // Children of every folder, grouped in one array: count them, turn the counts into start offsets, then place each entry.
        var start = new int[count + 1];
        for (var id = 0; id < count; id++)
            if (kind[id] != Unused && id != rootId && IsFolder(parent[id])) start[parent[id]]++;
        var total = 0;
        for (var id = 0; id <= count; id++) { var here = start[id]; start[id] = total; total += here; }
        var children = new int[total];
        var next = (int[])start.Clone();
        for (var id = 0; id < count; id++)
            if (kind[id] != Unused && id != rootId && IsFolder(parent[id])) children[next[parent[id]]++] = id;

        // Top-down order, so a parent always comes before what is inside it; the sums below walk it backwards.
        var order = new int[count];
        var reached = 0;
        order[reached++] = rootId;
        for (var at = 0; at < reached; at++)
        {
            var id = order[at];
            if (kind[id] != FolderKind) continue;
            for (var child = start[id]; child < start[id + 1]; child++) order[reached++] = children[child];
            if ((at & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
        }

        var files = new int[count];
        var folders = new int[count];
        for (var at = reached - 1; at > 0; at--)
        {
            var id = order[at]; var up = parent[id];
            allocated[up] += allocated[id]; logical[up] += logical[id];
            if (kind[id] == FileKind) files[up]++;
            else { files[up] += files[id]; folders[up] += folders[id] + 1; }
            if ((at & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
        }

        // One pass over the files: what each kind adds up to, the biggest files on the drive, and the ones big enough to list under their folder.
        var categories = new long[Enum.GetValues<FileCategory>().Length];
        var largest = new PriorityQueue<int, long>();
        var big = new List<int>();
        for (var at = 1; at < reached; at++)
        {
            var id = order[at];
            if (kind[id] != FileKind) continue;
            var size = allocated[id];
            if (size <= 0) continue;
            categories[(int)StorageCategories.Classify(ExtensionOf(NameOf(id)))] += size;
            if (largest.Count < LargestFileCount) largest.Enqueue(id, size);
            else if (largest.TryPeek(out _, out var smallest) && size > smallest) largest.EnqueueDequeue(id, size);
            if (size >= KeepFileBytes) big.Add(id);
            if ((at & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
        }

        // What to list: a folder if it is not tiny or is among its parent's biggest, and the largest files inside the folders that are listed.
        var kept = new bool[count];
        kept[rootId] = true;
        var ranked = new List<int>();
        for (var at = 0; at < reached; at++)
        {
            var id = order[at];
            if (kind[id] != FolderKind || !kept[id]) continue;
            ranked.Clear();
            for (var child = start[id]; child < start[id + 1]; child++) if (kind[children[child]] == FolderKind) ranked.Add(children[child]);
            ranked.Sort((a, b) => allocated[a] != allocated[b] ? allocated[b].CompareTo(allocated[a]) : a.CompareTo(b));
            for (var rank = 0; rank < ranked.Count; rank++)
                if (rank < KeepFoldersPerParent || allocated[ranked[rank]] >= KeepFolderBytes) kept[ranked[rank]] = true;
        }
        big.Sort((a, b) => parent[a] != parent[b] ? parent[a].CompareTo(parent[b]) : allocated[a] != allocated[b] ? allocated[b].CompareTo(allocated[a]) : a.CompareTo(b));
        var keptFiles = new HashSet<int>();
        for (int i = 0, rank = 0; i < big.Count; i++)
        {
            rank = i > 0 && parent[big[i]] == parent[big[i - 1]] ? rank + 1 : 0;
            if (!kept[parent[big[i]]]) continue;
            if (rank < KeepFilesPerFolder || (allocated[big[i]] >= KeepHugeFileBytes && rank < KeepHugeFilesPerFolder)) keptFiles.Add(big[i]);
        }

        var nodes = new List<SpaceNode>();
        var numbers = new Dictionary<int, int>();
        for (var at = 0; at < reached; at++)
        {
            var id = order[at];
            var isFile = kind[id] == FileKind;
            if (isFile ? !keptFiles.Contains(id) : !kept[id]) continue;
            numbers[id] = nodes.Count;
            nodes.Add(new SpaceNode(nodes.Count, at == 0 ? -1 : numbers[parent[id]], at == 0 ? rootPath : new string(NameOf(id)), allocated[id], logical[id],
                isFile ? 0 : files[id], isFile ? 0 : folders[id], isFile, isFile ? ToTime(modified[id]) : null));
        }

        var biggest = new List<LargestFileItem>(largest.Count);
        while (largest.TryDequeue(out var id, out _))
        {
            var name = new string(NameOf(id));
            var folder = PathOf(parent[id], rootId, rootPath);
            biggest.Add(new LargestFileItem(Join(folder, name), name, folder, Path.GetExtension(name), StorageCategories.Classify(ExtensionOf(name)), allocated[id], logical[id], ToTime(modified[id])));
        }
        biggest.Reverse();

        var byCategory = new Dictionary<FileCategory, long>();
        foreach (var category in Enum.GetValues<FileCategory>()) if (categories[(int)category] > 0) byCategory[category] = categories[(int)category];
        return new SpaceScanResult(rootPath, method, volumeTotal, volumeFree, allocated[rootId], logical[rootId], files[rootId], folders[rootId], elapsed, nodes, biggest, byCategory, accessDenied);
    }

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
