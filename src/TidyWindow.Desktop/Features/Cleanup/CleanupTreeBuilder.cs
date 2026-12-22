using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum TreeKind { Folder, File, RecycleBin, Info }

/// <summary>One line of a cleanup row's folder tree. <paramref name="FullPath"/> is the real location (what Explorer opens) even when <paramref name="Label"/> is shortened.</summary>
public sealed record TreeEntry(string Label, string FullPath, TreeKind Kind, long Bytes, int Files, IReadOnlyList<TreeEntry> Children);

/// <summary>
/// Turns what a scan measured into the folder tree shown under a row. Many roots (a browser's profiles, every Electron app) are grouped
/// under their shared parent folders, folders with a single way through are merged into one line, and sizes add up. Pure data, no UI.
/// </summary>
public static class CleanupTreeBuilder
{
    /// <summary>Folders shown as a %variable%, so a long path starts with something readable.</summary>
    public static IReadOnlyList<(string Path, string Token)> Prefixes(Func<string, string?> variable)
    {
        var list = new List<(string, string)>();
        foreach (var name in new[] { "LOCALAPPDATA", "APPDATA", "USERPROFILE", "PROGRAMDATA", "WINDIR", "ProgramFiles(x86)", "ProgramFiles" })
            if (variable(name) is { Length: > 0 } value && Path.IsPathRooted(value)) list.Add((Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)), $"%{name.ToUpperInvariant()}%"));
        return list;
    }

    /// <summary>The tree for one finding, including the Windows tools and special places that have no ordinary folder.</summary>
    public static IReadOnlyList<TreeEntry> For(CleanupFinding finding, Func<string, string?> variable)
    {
        switch (finding.Rule.Action)
        {
            case CleanupAction.RecycleBin:
                return [new TreeEntry(L.Get("cleanup.open_recycle_bin"), "shell:RecycleBinFolder", TreeKind.RecycleBin, finding.Bytes, finding.Files, [])];
            case CleanupAction.Hibernation:
                var drive = variable("SYSTEMDRIVE") is { Length: > 0 } system ? system : "C:";
                var file = Path.Combine(drive + Path.DirectorySeparatorChar, "hiberfil.sys");
                return [new TreeEntry(file, file, TreeKind.File, finding.Bytes, finding.Files, [])];
            case CleanupAction.ComponentStore:
                return [Info(L.Get("cleanup.windows_runs_dism_online_cleanup_image"))];
            case CleanupAction.DiskCleanup:
                return finding.Rule.Handlers.Select(handler => Info(L.Get("cleanup.disk_cleanup") + handler)).ToArray();
            default:
                var locations = finding.Locations ?? finding.Roots.Select(root => new CleanupLocation(root, 0, 0)).ToArray();
                return Build(locations, Prefixes(variable));
        }
    }

    private static TreeEntry Info(string text) => new(text, "", TreeKind.Info, 0, 0, []);

    /// <summary>Groups the locations by shared parent folders. A folder with one way through and nothing of its own is merged with what is below it.</summary>
    public static IReadOnlyList<TreeEntry> Build(IReadOnlyList<CleanupLocation> locations, IReadOnlyList<(string Path, string Token)> prefixes)
    {
        var top = new Node("", "");
        foreach (var location in locations)
        {
            var node = top;
            foreach (var (name, real) in Segments(location.Path, prefixes))
            {
                if (!node.Children.TryGetValue(name, out var next)) node.Children[name] = next = new Node(name, real);
                node = next;
            }
            node.Own = location;
        }
        return Sorted(top.Children.Values.Select(Convert));
    }

    private sealed class Node(string name, string real)
    {
        public string Name { get; } = name;
        public string Real { get; } = real;
        public CleanupLocation? Own;
        public Dictionary<string, Node> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static List<(string Name, string Real)> Segments(string path, IReadOnlyList<(string Path, string Token)> prefixes)
    {
        var full = Path.TrimEndingDirectorySeparator(path);
        var match = prefixes.Where(x => full.Equals(x.Path, StringComparison.OrdinalIgnoreCase) || CleanupPaths.IsInside(full, x.Path)).OrderByDescending(x => x.Path.Length).Cast<(string Path, string Token)?>().FirstOrDefault();
        var list = new List<(string, string)>();
        string rest;
        if (match is { } found) { list.Add((found.Token, found.Path)); rest = full[found.Path.Length..]; }
        else { var root = Path.GetPathRoot(full) ?? ""; list.Add((root, root)); rest = full[root.Length..]; }
        var real = list[0].Item2;
        foreach (var segment in rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            real = Path.Combine(real, segment);
            list.Add((segment, real));
        }
        return list;
    }

    private static TreeEntry Convert(Node node)
    {
        var label = node.Name;
        while (node.Own is null && node.Children.Count == 1)
        {
            node = node.Children.Values.Single();
            label = label.EndsWith(Path.DirectorySeparatorChar) ? label + node.Name : label + Path.DirectorySeparatorChar + node.Name;
        }
        var children = new List<TreeEntry>();
        if (node.Own?.Children is { } folders) children.AddRange(folders.Select(folder => Folder(folder)));
        children.AddRange(node.Children.Values.Select(Convert));
        var sorted = Sorted(children);
        // A folder's own measurement already covers everything under it; only a pure grouping folder adds up its parts.
        var bytes = node.Own?.Bytes ?? sorted.Sum(x => x.Bytes);
        var files = node.Own?.Files ?? sorted.Sum(x => x.Files);
        return new TreeEntry(label, node.Real, TreeKind.Folder, bytes, files, sorted);
    }

    private static TreeEntry Folder(CleanupLocation location) =>
        new(Path.GetFileName(Path.TrimEndingDirectorySeparator(location.Path)), location.Path, TreeKind.Folder, location.Bytes, location.Files,
            Sorted((location.Children ?? []).Select(Folder)));

    private static TreeEntry[] Sorted(IEnumerable<TreeEntry> entries) =>
        entries.OrderByDescending(x => x.Bytes).ThenBy(x => x.Label, StringComparer.OrdinalIgnoreCase).ToArray();
}
