namespace TidyWindow.Next.Core;

/// <summary>A catalog package's newest version, and the range of versions its installer writes into Windows' program list (<c>ARPVersion</c>), which can differ from it.</summary>
/// <param name="ArpMin">The lowest <c>DisplayVersion</c> the newest installer registers, or null when the manifest says nothing.</param>
/// <param name="ArpMax">The highest, or null.</param>
public sealed record CatalogLatest(string Id, string Latest, string? ArpMin, string? ArpMax)
{
    /// <summary>
    /// True when a program whose Windows entry says <paramref name="installedVersion"/> is older than this package's newest version, the way WinGet judges it. When the manifest gives a range, the program is
    /// compared with the range (an installer whose number in Windows' list differs from the package's version: Python Launcher 3.15.3 writes 3.15.3150.0), never with the package's own version:
    /// below the range is an update, inside or above it is not. Otherwise the plain version comparison decides.
    /// </summary>
    public bool IsUpdateFor(string installedVersion)
    {
        if (ArpMax is { Length: > 0 } max)
        {
            var low = ArpMin is { Length: > 0 } min && PackageVersionComparer.Compare(min, max) is <= 0 ? min : max;
            return PackageVersionComparer.IsNewer(installedVersion, low);
        }
        return PackageVersionComparer.IsNewer(installedVersion, Latest);
    }
}

public sealed partial class WingetCatalogIndex
{
    /// <summary>
    /// The newest version of each id with its Windows-list version range, matched without regard to case; an id that is not in the catalog, or an index that cannot be read, is simply missing.
    /// One query per three hundred ids, so the whole installed list costs a couple of milliseconds.
    /// </summary>
    public IReadOnlyDictionary<string, CatalogLatest> LookupLatest(IEnumerable<string> ids)
    {
        var result = new Dictionary<string, CatalogLatest>(StringComparer.OrdinalIgnoreCase);
        if (db is null) return result;
        var wanted = ids.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try
        {
            lock (packageCache)
                foreach (var chunk in wanted.Chunk(300))
                    foreach (var row in db.Query($"SELECT id, latest_version, arp_min_version, arp_max_version FROM packages WHERE id COLLATE NOCASE IN ({Holders(chunk.Length)})", chunk) ?? [])
                        if (row[0] is { Length: > 0 } id && row[1] is { Length: > 0 } latest)
                            result[id] = new(id, latest, row[2] is { Length: > 0 } min ? min : null, row[3] is { Length: > 0 } max ? max : null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or FormatException or ArgumentException) { return new Dictionary<string, CatalogLatest>(StringComparer.OrdinalIgnoreCase); }
        return result;
    }

    /// <summary>When the index was written (<c>lastwritetime</c> in its metadata, seconds since 1970), or 0 when it cannot be told. Of two copies of the index the larger is the fresher.</summary>
    public long Stamp
    {
        get
        {
            if (db?.Query("SELECT value FROM metadata WHERE name = 'lastwritetime'") is { Count: 1 } rows && long.TryParse(rows[0][0], out var stamp)) return stamp;
            return 0;
        }
    }

    /// <summary>The version-2 index that was written last, of WinGet's own and the one TidyWindow keeps from the CDN (see <see cref="WingetIndexSync"/>). Null when neither is usable.</summary>
    public static string? Fresher(string? wingetsOwn, string? ours)
    {
        long StampOf(string? path)
        {
            if (path is null || !File.Exists(path)) return -1;
            using var index = Open(path);
            return index.IsAvailable ? index.Stamp : -1;
        }
        var (a, b) = (StampOf(wingetsOwn), StampOf(ours));
        if (a < 0 && b < 0) return null;
        // Equal means the same index: WinGet's own is the one it keeps current and replaces itself.
        return b > a ? ours : wingetsOwn is not null && a >= 0 ? wingetsOwn : ours;
    }

    /// <summary>
    /// <see cref="Opener(IAppxInventory?, string?)"/>, preferring the index TidyWindow keeps itself when it is fresher than WinGet's: WinGet only refreshes its own when WinGet runs, and the page no longer runs it to list updates.
    /// </summary>
    public static Func<WingetCatalogIndex> Opener(IAppxInventory? appx, string? ownIndex, string? windowsApps = null)
    {
        if (ownIndex is null) return Opener(appx, windowsApps);
        string? path = null;
        var gate = new object();
        return () =>
        {
            lock (gate)
            {
                if (path is null || !File.Exists(path)) path = Locate(appx, windowsApps);
                return Open(Fresher(path, ownIndex));
            }
        };
    }
}
