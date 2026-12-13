using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Finds the apps the catalog does not know about. Windows keeps a list of every app it installs for new accounts; whatever on that list is not described by a catalog item,
/// not something Windows needs, not something a catalog item keeps on purpose and not a framework is offered as an item of its own: "Pre-installed", careful, never suggested.
/// Only apps that Windows stages for new accounts are found this way, so an app somebody installed themselves is never offered.
/// </summary>
public static partial class DebloatDiscovery
{
    public const string Prefix = "discovered:";
    public const string Source = "Discovered on this PC";

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordBreak();
    [GeneratedRegex(@"^[0-9A-Za-z]{6,}$")]
    private static partial Regex Plain();

    public static string IdFor(string packageName) => Prefix + packageName;

    /// <summary>The package a "discovered:" id stands for. False for any other id, and for a name that is not a plain package name.</summary>
    public static bool TryParsePackageName(string? id, out string packageName)
    {
        packageName = "";
        if (id is null || !id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var name = id[Prefix.Length..];
        if (!DebloatGuard.IsToken(name)) return false;
        packageName = name;
        return true;
    }

    /// <summary>A name a person can read, from a package name: Microsoft.BingNews becomes Bing News. A maker's code (AD2F1837) or Microsoft's own prefix is left off; any other maker's name stays.</summary>
    public static string FriendlyName(string packageName)
    {
        var parts = packageName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1 && (parts[0].StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || IsCode(parts[0]))) parts = parts[1..];
        var text = string.Join(' ', parts.Select(x => WordBreak().Replace(x, " ")));
        text = text.Replace('-', ' ').Replace('_', ' ').Trim();
        return text.Length == 0 ? packageName : text;
    }

    // A publisher id such as AD2F1837 or 7EE7776C: letters and digits with at least one digit, no lower case words in it.
    private static bool IsCode(string text) => Plain().IsMatch(text) && text.Any(char.IsAsciiDigit) && !text.Any(char.IsAsciiLetterLower);

    /// <summary>The item for one app found on this PC. <paramref name="displayName"/> is the name the app shows, when Windows gave one.</summary>
    public static DebloatItem Synthesize(string packageName, string? displayName = null)
    {
        var shown = displayName is { Length: > 0 } && !displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? displayName : FriendlyName(packageName);
        var microsoft = packageName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) || packageName.StartsWith("MicrosoftCorporationII.", StringComparison.OrdinalIgnoreCase) || packageName.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase);
        return new()
        {
            Id = IdFor(packageName),
            Name = shown,
            Group = microsoft ? DebloatGroup.Microsoft : DebloatGroup.Manufacturer,
            Topic = "Pre-installed",
            Summary = $"An app that Windows installs for every new account on this PC ({packageName}). TidyWindow has no notes on it.",
            Effect = "It is removed for every account on this PC and Windows is told not to install it again for new accounts. TidyWindow cannot say what depends on it, so remove it only if you know you do not use it. Putting it back lets Windows have it again; it then comes back from the Microsoft Store if you install it there.",
            Risk = DebloatRisk.Careful,
            Recommended = false,
            Dynamic = true,
            Packages = [packageName],
            Sources = [Source]
        };
    }

    /// <summary>The item for something TidyWindow removed after finding it, so it can still be put back in a later session. Null for anything that is not such a record, or whose package the guard protects.</summary>
    public static DebloatItem? ForSaved(DebloatRemoved removed) =>
        TryParsePackageName(removed.Id, out var name) && !DebloatGuard.IsProtected(name) ? Synthesize(name, removed.Name) : null;

    /// <summary>
    /// The packages Windows stages for new accounts that no catalog item speaks for. Grouped by package name, so an app staged under two versions is one item.
    /// What is installed of it (if anything) rides along, so the removal can unlock and remove it too.
    /// </summary>
    internal static IReadOnlyList<DebloatEntry> Find(IDebloatSystem system, IReadOnlyList<DebloatItem> catalog, IReadOnlyList<AppxFact> installed, IReadOnlyList<ProvisionedFact> provisioned)
    {
        var groups = new Dictionary<string, List<ProvisionedFact>>(StringComparer.OrdinalIgnoreCase);
        foreach (var staged in provisioned)
        {
            var name = staged.DisplayName;
            if (!DebloatGuard.IsToken(name) || DebloatGuard.IsProtected(name) || DebloatGuard.IsCatalogExcepted(catalog, name) || catalog.Any(x => DebloatGuard.Covers(x, name, false))) continue;
            if (installed.Any(x => x.Framework && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            if (!groups.TryGetValue(name, out var list)) groups[name] = list = [];
            list.Add(staged);
        }
        if (groups.Count == 0) return [];

        var known = system.DisplayNamesFor([.. groups.Keys]);
        var entries = new List<DebloatEntry>();
        foreach (var (name, staged) in groups)
        {
            var packages = installed.Where(x => !x.Framework && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var shown = known.TryGetValue(name, out var found) ? found : packages.Select(x => x.DisplayName).FirstOrDefault(x => x.Length > 0);
            entries.Add(new(Synthesize(name, shown), packages, staged, null));
        }
        return entries;
    }
}
