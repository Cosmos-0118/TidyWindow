using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>Which sources a search asks. The Microsoft Store is WinGet's second source (<c>msstore</c>), so it is a choice of its own here and not another <see cref="ManagerKind"/>.</summary>
public enum SearchScope { All, WinGet, MicrosoftStore, Chocolatey, Scoop }

/// <summary>The rules behind the Install page's source box and ticks that do not need a window to be tested.</summary>
public static class SearchScopes
{
    /// <summary>The scope the source box's selected position stands for (the order of its items).</summary>
    public static SearchScope FromIndex(int index) => Enum.IsDefined(typeof(SearchScope), index) ? (SearchScope)index : SearchScope.All;
    public static bool IncludesWinget(this SearchScope scope) => scope is SearchScope.All or SearchScope.WinGet;
    public static bool IncludesStore(this SearchScope scope) => scope is SearchScope.All or SearchScope.MicrosoftStore;
    public static bool Includes(this SearchScope scope, ManagerKind kind) => scope == SearchScope.All || kind switch
    {
        ManagerKind.Winget => scope is SearchScope.WinGet or SearchScope.MicrosoftStore,
        ManagerKind.Chocolatey => scope == SearchScope.Chocolatey,
        _ => scope == SearchScope.Scoop
    };
}

/// <summary>One category button above the starter list. <see cref="Category"/> is null for "All".</summary>
public sealed class CategoryChip(string? category, string label) : ObservableState
{
    public string? Category { get; } = category;
    public string Label { get; } = label;
    private bool isActive = category is null;
    public bool IsActive { get => isActive; set => Set(ref isActive, value); }
    public string Name => $"Show {Label} apps";
}

/// <summary>
/// The apps ticked for "Install selected", in the order they were ticked. It outlives the list: an app ticked in one search stays ticked when the next search shows something else,
/// and is counted as hidden until it is shown again, so one batch can be gathered from the essentials and from several searches.
/// </summary>
public sealed class InstallSelection
{
    private readonly Dictionary<string, Package> items = [];
    private readonly List<string> order = [];

    public int Count => items.Count;
    public bool Contains(string key) => items.ContainsKey(key);

    public void Set(Package package, bool selected)
    {
        if (selected) { if (items.TryAdd(package.Key, package)) order.Add(package.Key); else items[package.Key] = package; }
        else if (items.Remove(package.Key)) order.Remove(package.Key);
    }

    public void Clear() { items.Clear(); order.Clear(); }

    /// <summary>How many ticked apps are not among <paramref name="shownKeys"/>.</summary>
    public int Hidden(IEnumerable<string> shownKeys)
    {
        var shown = shownKeys.ToHashSet();
        return items.Keys.Count(x => !shown.Contains(x));
    }

    /// <summary>Unticks whatever <paramref name="done"/> says no longer needs installing (it is installed now). Returns how many left.</summary>
    public int Prune(Func<Package, bool> done)
    {
        var gone = items.Values.Where(done).Select(x => x.Key).ToArray();
        foreach (var key in gone) { items.Remove(key); order.Remove(key); }
        return gone.Length;
    }

    /// <summary>The ticked apps that <paramref name="blocked"/> does not rule out (already installed, already queued), in the order they were ticked.</summary>
    public IReadOnlyList<Package> Installable(Func<Package, bool> blocked) => [.. order.Select(x => items[x]).Where(x => !blocked(x))];

    /// <summary>The state of a "select all" tick: all, none (false) or some (null) of the <paramref name="selectable"/> rows are ticked. With nothing to tick it is unticked.</summary>
    public static bool? TickState(int selectable, int ticked) => selectable == 0 || ticked == 0 ? false : ticked == selectable ? true : null;
}
