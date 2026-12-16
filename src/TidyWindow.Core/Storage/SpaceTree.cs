namespace TidyWindow.Next.Core;

/// <summary>
/// A finished scan laid out for walking: the children of a folder biggest first, the path of any node, the trail of folders from the root to it, and what kind of file
/// mostly fills a folder. Built once per scan; everything after is a lookup.
/// </summary>
public sealed class SpaceTree
{
    private readonly Dictionary<int, SpaceNode> byId;
    private readonly Dictionary<int, List<SpaceNode>> children = [];
    private readonly Dictionary<int, FileCategory> dominant = [];
    private readonly Dictionary<int, long> remainders = [];

    public SpaceTree(SpaceScanResult result)
    {
        Result = result;
        byId = result.Nodes.ToDictionary(x => x.Id);
        Root = result.Nodes.FirstOrDefault(x => x.ParentId < 0) ?? new SpaceNode(0, -1, result.TargetPath, 0, 0, 0, 0, false);
        foreach (var node in result.Nodes.Where(x => x.ParentId >= 0 && byId.ContainsKey(x.ParentId)))
        {
            if (!children.TryGetValue(node.ParentId, out var list)) children[node.ParentId] = list = [];
            list.Add(node);
        }
        foreach (var list in children.Values) list.Sort((a, b) => b.AllocatedBytes != a.AllocatedBytes ? b.AllocatedBytes.CompareTo(a.AllocatedBytes) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        // A folder is tinted by the kind of file that fills most of it: every listed file adds its size to each folder above it.
        var tally = new Dictionary<int, long[]>();
        foreach (var file in result.Nodes.Where(x => x.IsFile))
        {
            var category = (int)StorageCategories.Classify(Path.GetExtension(file.Name));
            for (var id = file.ParentId; byId.TryGetValue(id, out var up); id = up.ParentId)
            {
                if (!tally.TryGetValue(id, out var sums)) tally[id] = sums = new long[Enum.GetValues<FileCategory>().Length];
                sums[category] += file.AllocatedBytes;
            }
        }
        foreach (var (id, sums) in tally) dominant[id] = (FileCategory)Array.IndexOf(sums, sums.Max());

        // What no listed child accounts for, worked out once so asking for it while walking the map costs nothing.
        foreach (var node in result.Nodes)
        {
            long listed = 0;
            if (children.TryGetValue(node.Id, out var inside)) foreach (var child in inside) listed += child.AllocatedBytes;
            remainders[node.Id] = Math.Max(0, node.AllocatedBytes - listed);
        }
    }

    public SpaceScanResult Result { get; }
    public SpaceNode Root { get; }

    public SpaceNode? Find(int id) => byId.GetValueOrDefault(id);

    /// <summary>What is directly inside a folder, biggest first. Only what the scan kept: a folder's smaller files are in <see cref="Remainder"/>.</summary>
    public IReadOnlyList<SpaceNode> Children(int id) => children.TryGetValue(id, out var list) ? list : [];

    /// <summary>The bytes of a folder that none of its listed children account for: its smaller files and tiny folders.</summary>
    public long Remainder(int id) => remainders.GetValueOrDefault(id);

    /// <summary>
    /// What a node is tinted as: a file by its extension, a folder by what the scan found fills most of it. A map built by hand, or read from an older helper, has no such answer on its
    /// folders, and falls back to the kinds of the files it does list.
    /// </summary>
    public FileCategory CategoryOf(SpaceNode node) => node.IsFile ? StorageCategories.Classify(Path.GetExtension(node.Name))
        : node.DominantCategory != FileCategory.Other ? node.DominantCategory : dominant.GetValueOrDefault(node.Id, FileCategory.Other);

    /// <summary>The full path of a node.</summary>
    public string PathOf(int id)
    {
        var trail = TrailTo(id);
        var path = trail.Count > 0 ? trail[0].Name : Result.TargetPath;
        for (var i = 1; i < trail.Count; i++) path = SpaceTreeBuilder.Join(path, trail[i].Name);
        return path;
    }

    /// <summary>The folder of the map that a path names, or null when it is outside the scan or too small to have been kept.</summary>
    public SpaceNode? FindFolder(string path)
    {
        var root = PathOf(Root.Id).TrimEnd('\\');
        path = path.Trim().TrimEnd('\\');
        if (!IsInside(path, root)) return null;
        var node = Root;
        foreach (var part in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            node = Children(node.Id).FirstOrDefault(x => !x.IsFile && x.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
            if (node is null) return null;
        }
        return node;
    }

    /// <summary>The root and every folder down to the node, in order; the node itself is last.</summary>
    public IReadOnlyList<SpaceNode> TrailTo(int id)
    {
        var trail = new List<SpaceNode>();
        for (var node = Find(id); node is not null && trail.Count < 256; node = node.ParentId >= 0 ? Find(node.ParentId) : null) trail.Add(node);
        trail.Reverse();
        return trail;
    }

    /// <summary>True when <paramref name="path"/> is the folder or something inside it. Used to show only the largest files of the folder being looked at.</summary>
    public static bool IsInside(string path, string folder)
    {
        // Compared in place: this runs for every one of the drive's biggest files each time a folder is opened, so it must not build a string for each.
        var head = folder.AsSpan().TrimEnd('\\');
        if (path.Length < head.Length || !path.AsSpan(0, head.Length).Equals(head, StringComparison.OrdinalIgnoreCase)) return false;
        return path.Length == head.Length || path[head.Length] == '\\';
    }
}
