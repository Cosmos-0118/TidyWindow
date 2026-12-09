using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Searching WinGet's own package index on disk: the same answer <c>winget search --source winget</c> gives, in a few milliseconds instead of one to three seconds, with no WinGet process
/// (and so no wait on WinGet's command-line lock). The index has no text indexes, but 17 thousand short rows are scanned in a couple of milliseconds.
/// </summary>
public sealed partial class WingetCatalogIndex
{
    /// <summary>How many candidate rows are fetched before ranking narrows them to the answer.</summary>
    private const int CandidateLimit = 240;

    /// <summary>
    /// The WinGet packages that match <paramref name="query"/>: by exact id, name or moniker; by the start or any part of an id, name or moniker; by a command the package installs
    /// (<c>7z</c>, <c>git</c>); by its normalized name (<c>7zip</c> finds "7-Zip"); by every word of a longer query; and by tag. They are ranked together by <see cref="PackageRanker"/>, with an exact id, name
    /// or moniker always first. An index that cannot be read at all answers nothing (<see cref="IsAvailable"/> says so); one whose tables are not what is expected throws <see cref="InvalidOperationException"/>,
    /// so a caller can ask WinGet's command line instead.
    /// </summary>
    public IReadOnlyList<Package> Search(string query, int limit = 60)
    {
        query = query.Trim();
        if (db is null || query.Length == 0 || limit <= 0) return [];
        var candidates = new Dictionary<long, Candidate>();

        void Add(IEnumerable<string?[]> rows, int tier, int cap, bool hint = false)
        {
            var taken = 0;
            foreach (var row in rows)
            {
                if (taken >= cap || candidates.Count >= CandidateLimit) return;
                if (!long.TryParse(row[0], out var rowid)) continue;
                if (!candidates.TryGetValue(rowid, out var found)) { candidates[rowid] = found = new(tier); taken++; }
                if (hint && row.Length > 1 && row[1] is { Length: > 0 } text) found.Hints.Add(text);
            }
        }

        var like = EscapeLike(query);
        // Exact: the id, the name or the moniker is what was typed.
        Add(Required(@"SELECT rowid FROM packages WHERE id = ?1 COLLATE NOCASE OR moniker = ?1 COLLATE NOCASE OR name = ?1 COLLATE NOCASE LIMIT 30", query), 0, 30);
        // A command the package installs (git, 7z, code).
        Add(Optional(@"SELECT m.package, c.command FROM commands2 c JOIN commands2_map m ON m.command = c.rowid WHERE c.command = ?1 COLLATE NOCASE LIMIT 30", query), 1, 30, hint: true);
        Add(Required(@"SELECT rowid FROM packages WHERE id LIKE ?1 ESCAPE '\' OR name LIKE ?1 ESCAPE '\' OR moniker LIKE ?1 ESCAPE '\' ORDER BY length(name) LIMIT 100", like + "%"), 2, 100);
        Add(Required(@"SELECT rowid FROM packages WHERE id LIKE ?1 ESCAPE '\' OR name LIKE ?1 ESCAPE '\' OR moniker LIKE ?1 ESCAPE '\' ORDER BY length(name) LIMIT 100", "%" + like + "%"), 3, 100);
        var normalized = NormalizeName(query);
        if (normalized.Length >= 2)
            Add(Optional(@"SELECT package FROM norm_names2 WHERE norm_name LIKE ?1 LIMIT 60", "%" + normalized + "%"), 3, 60);
        var words = Regex.Split(query.ToLowerInvariant(), @"[^\p{L}\p{N}+#]+").Where(x => x.Length > 0).Distinct().Take(4).ToArray();
        if (words.Length > 1)
            Add(Required("SELECT rowid FROM packages WHERE " + string.Join(" AND ", words.Select((_, i) => $@"(id || ' ' || name || ' ' || ifnull(moniker, '')) LIKE ?{i + 1} ESCAPE '\'")) + " ORDER BY length(name) LIMIT 100",
                [.. words.Select(x => "%" + EscapeLike(x) + "%")]), 3, 100);
        // Tags are the weakest signal: they only add what the name did not find.
        Add(Optional(@"SELECT m.package FROM tags2 t JOIN tags2_map m ON m.tag = t.rowid WHERE t.tag = ?1 COLLATE NOCASE LIMIT 60", query), 4, 60);
        if (candidates.Count == 0) return [];

        var packages = new List<Package>(candidates.Count);
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in candidates.Keys.Chunk(300))
            foreach (var row in Required($"SELECT rowid, id, name, latest_version, moniker FROM packages WHERE rowid IN ({Holders(chunk.Length)})", [.. chunk.Select(x => x.ToString())]))
            {
                if (!long.TryParse(row[0], out var rowid) || row[1] is not { } id || !PackageOutputParser.IsSafeId(id)) continue;
                var candidate = candidates[rowid];
                var hint = string.Join(' ', new[] { row[4] }.Concat(candidate.Hints).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase));
                packages.Add(new Package(ManagerKind.Winget, id, row[2] is { Length: > 0 } name ? name : id, row[3] ?? "", "winget") { Hint = hint });
                if (candidate.Tier == 0) exact.Add(id);
            }

        var ranked = PackageRanker.Rank(packages, query);
        // What was typed exactly is the answer whatever the ranking makes of the words around it.
        return [.. ranked.Where(x => exact.Contains(x.Id)).Concat(ranked.Where(x => !exact.Contains(x.Id))).Take(limit)];
    }

    private sealed class Candidate(int tier)
    {
        public int Tier { get; } = tier;
        public HashSet<string> Hints { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A query on a table every version 2 index has. One that fails means the index is not what was expected.</summary>
    private List<string?[]> Required(string sql, params string[] parameters) =>
        db!.Query(sql, parameters) ?? throw new InvalidOperationException("WinGet's package index could not be searched.");

    /// <summary>A query on a table that only helps ranking: when it is missing there is just less to find.</summary>
    private List<string?[]> Optional(string sql, params string[] parameters) => db!.Query(sql, parameters) ?? [];

    private static string EscapeLike(string text) => text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    /// <summary>
    /// Opens WinGet's index for one read at a time: the path is found once (it needs the list of Store apps, which takes a moment) and found again only when the file is gone, because WinGet
    /// replaces its source package when it updates. The file is never held open between reads.
    /// </summary>
    public static Func<WingetCatalogIndex> Opener(IAppxInventory? appx, string? windowsApps = null)
    {
        string? path = null;
        var gate = new object();
        return () =>
        {
            lock (gate)
            {
                if (path is null || !File.Exists(path)) path = Locate(appx, windowsApps);
                return Open(path);
            }
        };
    }
}
