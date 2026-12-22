using Microsoft.UI.Xaml;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>One visible line of a row's folder tree. The tree is a flat list, so each line carries its depth as an indent.</summary>
public sealed class CleanupTreeNode : ObservableState
{
    /// <summary>A folder with thousands of subfolders (the temp folder) would make the list slow, so only the largest are listed until asked.</summary>
    public const int ChildCap = 15;

    private readonly TreeEntry? entry;
    private readonly int depth;
    private readonly Action changed;
    private readonly CleanupTreeNode? owner;
    private List<CleanupTreeNode>? children;
    private bool expanded, showAll;

    public CleanupTreeNode(TreeEntry entry, int depth, Action changed)
    {
        this.entry = entry; this.depth = depth; this.changed = changed;
        expanded = depth == 0 && entry.Children.Count > 0;
    }

    /// <summary>The "Show all N folders" line of <paramref name="parent"/>.</summary>
    private CleanupTreeNode(CleanupTreeNode parent, int hidden, Action changed)
    {
        owner = parent; depth = parent.depth + 1; this.changed = changed; More = hidden;
    }

    /// <summary>On a "Show all" line: how many folders its parent has in all.</summary>
    public int More { get; }
    public bool IsMore => owner is not null;
    public TreeKind Kind => entry?.Kind ?? TreeKind.Info;
    public string Label => entry?.Label ?? L.Plural("cleanup.show_all_folders", More, ("count", More.ToString("N0", L.Culture)));
    public string FullPath => entry?.FullPath ?? "";
    public string SizeText => entry is { Bytes: > 0 } ? ByteSize.Format(entry.Bytes) : "";
    public string FilesText => entry is { Files: > 0 } ? (L.Plural("cleanup.files", entry.Files, ("count", entry.Files.ToString("N0", L.Culture)))) : "";
    public Thickness Indent => new(depth * 18, 0, 0, 0);
    public bool HasChildren => entry is { Children.Count: > 0 };
    public string Glyph => Kind switch { TreeKind.File => "", TreeKind.RecycleBin => "", TreeKind.Info => "", _ => "" };
    public string Chevron => expanded ? "" : "";
    public Visibility ChevronVisibility => HasChildren ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IconVisibility => IsMore ? Visibility.Collapsed : Visibility.Visible;
    public Visibility FolderIconVisibility => !IsMore && Kind != TreeKind.Info ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InfoIconVisibility => !IsMore && Kind == TreeKind.Info ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OpenVisibility => !IsMore && Kind != TreeKind.Info ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MoreVisibility => IsMore ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NormalVisibility => IsMore ? Visibility.Collapsed : Visibility.Visible;
    public string AutomationName => IsMore ? Label : Kind == TreeKind.Info ? Label : L.Format("cleanup.open_in_file_explorer", ("label", Label));

    public void ToggleExpanded()
    {
        if (!HasChildren) return;
        expanded = !expanded;
        Changed(nameof(Chevron));
        changed();
    }

    /// <summary>Called on a "Show all" line: lists every folder of its parent.</summary>
    public void ShowAll()
    {
        if (owner is null) return;
        owner.showAll = true;
        changed();
    }

    /// <summary>This line and, while it is open, everything below it.</summary>
    public IEnumerable<CleanupTreeNode> Visible()
    {
        yield return this;
        if (!expanded || entry is null) yield break;
        children ??= entry.Children.Select(x => new CleanupTreeNode(x, depth + 1, changed)).ToList();
        var shown = showAll ? children.Count : Math.Min(children.Count, ChildCap);
        for (var i = 0; i < shown; i++)
            foreach (var node in children[i].Visible()) yield return node;
        if (shown < children.Count) yield return new CleanupTreeNode(this, children.Count, changed);
    }
}
