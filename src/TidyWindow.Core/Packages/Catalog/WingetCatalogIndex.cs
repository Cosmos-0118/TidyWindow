using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>What the PC knows about one installed program, for finding it in WinGet's catalog. Any field may be missing.</summary>
/// <param name="ProductCode">An MSI product code (<c>{GUID}</c>), the registry key name of a Windows Installer program.</param>
/// <param name="UpgradeCode">The MSI upgrade code, which stays the same across versions of one product.</param>
/// <param name="PackageFamilyName">A Store package's family name.</param>
/// <param name="RegistryKey">The name of the program's key in Windows' uninstall list (or its full id), which tells a launcher's game (<c>Steam App 730</c>) from a program of its own.</param>
/// <param name="InstallLocation">Where the program says it is installed, which with the publisher and <paramref name="UninstallString"/> tells GOG's and Battle.net's games from other programs (<see cref="LauncherGames"/>).</param>
public sealed record InstalledProgramRecord(string Name, string? Publisher = null, string? Version = null, string? ProductCode = null, string? UpgradeCode = null, string? PackageFamilyName = null, string? RegistryKey = null, string? InstallLocation = null, string? UninstallString = null);

/// <param name="Tier">How it was proven: <c>ProductCode</c>, <c>UpgradeCode</c>, <c>PackageFamily</c> (exact identifiers) or <c>NamePublisher</c> (exact normalized name and publisher).</param>
public sealed record CatalogMatch(string Id, string Name, string LatestVersion, string Tier);

/// <summary>
/// WinGet's own package index, read straight from the copy WinGet keeps on disk (a 9 MB SQLite file that any user may read), so a program WinGet failed to tie to a package
/// (it lists those as <c>ARP\Machine\X64\…</c> with no update) can still be identified in a few milliseconds, with no WinGet process and no network.
/// Matching is deliberately strict: an exact identifier (product code, upgrade code, package family), or an exact normalized name together with an agreeing publisher and exactly one
/// candidate left after channels (Beta, Canary, Nightly…) are excluded. When there is any doubt the answer is "no match": a wrong match would offer an update for the wrong program.
/// A missing file, an unreadable file or a different schema all mean "no match for anything", never an error.
/// </summary>
public sealed partial class WingetCatalogIndex : IDisposable
{
    private readonly SqliteDb? db;
    private readonly Dictionary<long, (string Id, string Name, string Latest)> packageCache = [];
    private readonly Dictionary<long, string[]> publisherCache = [];

    private WingetCatalogIndex(SqliteDb? db) => this.db = db;

    /// <summary>True when the index could be opened and has the layout this code understands.</summary>
    public bool IsAvailable => db is not null;

    /// <summary>An index with nothing in it: every lookup finds nothing.</summary>
    public static WingetCatalogIndex Empty { get; } = new(null);

    /// <summary>Opens the index file, or returns <see cref="Empty"/> when it is missing, unreadable, or not a version 2 index.</summary>
    public static WingetCatalogIndex Open(string? path)
    {
        if (path is null) return Empty;
        var db = SqliteDb.OpenImmutable(path);
        if (db is null) return Empty;
        // Only the layout verified against WinGet's version 2 index is trusted; anything else is not guessed at.
        var version = db.Query("SELECT value FROM metadata WHERE name = 'majorVersion'");
        if (version is not { Count: 1 } || version[0][0] != "2" || db.Query("SELECT id, name, latest_version FROM packages LIMIT 1") is null)
        { db.Dispose(); return Empty; }
        return new(db);
    }

    /// <summary>
    /// Where WinGet keeps the index: <c>Microsoft.Winget.Source_*\Public\index.db</c> inside its Store package. The package folder is found through the installed-package list
    /// (the WindowsApps folder cannot be listed without administrator rights), or by scanning <paramref name="windowsApps"/> as a last resort.
    /// </summary>
    public static string? Locate(IAppxInventory? appx, string? windowsApps = null)
    {
        IReadOnlyList<AppxPackageInfo>? packages = null;
        try { packages = appx?.Read(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Fall through to the folder scan. */ }
        return Locate(packages, windowsApps);
    }

    /// <summary>The same, from a list of installed Store packages already read, so the list is not read twice.</summary>
    public static string? Locate(IReadOnlyList<AppxPackageInfo>? packages, string? windowsApps = null)
    {
        if (packages?.FirstOrDefault(x => x.Name.Equals("Microsoft.Winget.Source", StringComparison.OrdinalIgnoreCase)) is { InstallLocation: { Length: > 0 } where }
            && Path.Combine(where, "Public", "index.db") is var viaPackage && File.Exists(viaPackage)) return viaPackage;
        try
        {
            var root = windowsApps ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            return Directory.Exists(root)
                ? Directory.EnumerateDirectories(root, "Microsoft.Winget.Source_*").Select(x => Path.Combine(x, "Public", "index.db")).Where(File.Exists)
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The catalog package this program is, or null when it cannot be proven.</summary>
    public CatalogMatch? Correlate(InstalledProgramRecord record) => CorrelateMany([record])[0];

    /// <summary>
    /// <see cref="Correlate"/> for many programs at once, in the order given. The index has no SQL indexes and over a hundred thousand product codes, so asking one program at a time
    /// scans them again and again (about 20 ms each); here each table is scanned once for every key of every program, and the answers are worked out in memory.
    /// </summary>
    public IReadOnlyList<CatalogMatch?> CorrelateMany(IReadOnlyList<InstalledProgramRecord> records)
    {
        var results = new CatalogMatch?[records.Count];
        if (db is null || records.Count == 0) return results;
        try
        {
            lock (packageCache)
            {
                var found = Load(records);
                // A game a launcher installs (Steam, Riot, Ubisoft, GOG, Battle.net) is never tied to a catalog package: sharing a name with one is no proof it is that program.
                for (var i = 0; i < records.Count; i++) results[i] = LauncherGames.UpdatedBy(records[i].RegistryKey, records[i].Publisher, records[i].InstallLocation, records[i].UninstallString) is null ? CorrelateCore(records[i], found) : null;
            }
        }
        // Whatever goes wrong inside a read of a file WinGet owns means "no answer".
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or FormatException or ArgumentException) { return new CatalogMatch?[records.Count]; }
        return results;
    }

    /// <summary>Key (lower case) → the catalog packages that have it, for each kind of key the programs have.</summary>
    private sealed record Found(Dictionary<string, List<long>> ProductCodes, Dictionary<string, List<long>> UpgradeCodes, Dictionary<string, List<long>> Families, Dictionary<string, List<long>> Names);

    private Found Load(IReadOnlyList<InstalledProgramRecord> records)
    {
        var found = new Found(
            Fetch("productcodes2", "productcode", records.Select(x => x.ProductCode), nocase: true),
            Fetch("upgradecodes2", "upgradecode", records.Select(x => x.UpgradeCode), nocase: true),
            Fetch("pfns2", "pfn", records.Select(x => x.PackageFamilyName), nocase: true),
            // The catalog normalizes "MSYS2 Installer" while Windows lists "MSYS2", so the name is also asked for with "installer" appended.
            Fetch("norm_names2", "norm_name", records.SelectMany(x => NormalizeName(x.Name) is { Length: >= 2 } n ? new[] { n, n + "installer" } : []), nocase: false));
        var wanted = found.ProductCodes.Values.Concat(found.UpgradeCodes.Values).Concat(found.Families.Values).Concat(found.Names.Values).SelectMany(x => x).Where(x => !packageCache.ContainsKey(x)).Distinct().ToArray();
        foreach (var chunk in wanted.Chunk(300))
        {
            var holders = Holders(chunk.Length);
            var args = chunk.Select(x => x.ToString()).ToArray();
            foreach (var row in db!.Query($"SELECT rowid, id, name, latest_version FROM packages WHERE rowid IN ({holders})", args) ?? [])
                if (row[1] is { Length: > 0 } id) packageCache[long.Parse(row[0]!)] = (id, row[2] ?? id, row[3] ?? "");
            var publishers = chunk.ToDictionary(x => x, _ => new List<string>());
            foreach (var row in db.Query($"SELECT package, norm_publisher FROM norm_publishers2 WHERE package IN ({holders})", args) ?? [])
                if (row[1] is { Length: > 0 } publisher) publishers[long.Parse(row[0]!)].Add(publisher);
            foreach (var (rowid, list) in publishers) publisherCache[rowid] = [.. list];
        }
        return found;
    }

    private static string Holders(int count) => string.Join(',', Enumerable.Range(1, count).Select(x => "?" + x));

    private Dictionary<string, List<long>> Fetch(string table, string column, IEnumerable<string?> keys, bool nocase)
    {
        var result = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        var wanted = keys.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var chunk in wanted.Chunk(300))
            foreach (var row in db!.Query($"SELECT {column}, package FROM {table} WHERE {column}{(nocase ? " COLLATE NOCASE" : "")} IN ({Holders(chunk.Length)})", chunk) ?? [])
            {
                if (row[0] is not { } key || !long.TryParse(row[1], out var package)) continue;
                if (!result.TryGetValue(key, out var list)) result[key] = list = [];
                if (!list.Contains(package)) list.Add(package);
            }
        return result;
    }

    private CatalogMatch? CorrelateCore(InstalledProgramRecord record, Found found)
    {
        var name = NormalizeName(record.Name);
        var publisher = record.Publisher;
        // Tier 1: identifiers. One package is accepted at once; several are only narrowed by the same name-and-publisher test as tier 2.
        foreach (var (table, key, tier) in new[] { (found.ProductCodes, record.ProductCode, "ProductCode"), (found.UpgradeCodes, record.UpgradeCode, "UpgradeCode"), (found.Families, record.PackageFamilyName, "PackageFamily") })
        {
            if (string.IsNullOrWhiteSpace(key) || !table.TryGetValue(key.Trim(), out var candidates)) continue;
            // A package family name belongs to one publisher's signature: nothing else can have it. A product or upgrade code is only as unique as the installer author made it, and forks of
            // one program (VS Code's) often keep the original's: the program must also look like the package, by publisher or by name, or the code alone does not prove it.
            if (candidates.Count == 1 && packageCache.TryGetValue(candidates[0], out var only) && (tier == "PackageFamily" || LooksLike(record, candidates[0], only))) return new(only.Id, only.Name, only.Latest, tier);
            if (Narrow(candidates, record, name, publisher) is { } one) return new(one.Id, one.Name, one.Latest, tier);
        }
        // Tier 2: exact normalized name and agreeing publisher.
        if (name.Length < 2 || string.IsNullOrWhiteSpace(publisher)) return null;
        var named = new List<long>();
        foreach (var key in new[] { name, name + "installer" })
            if (found.Names.TryGetValue(key, out var rows)) named.AddRange(rows.Where(x => !named.Contains(x)));
        return named.Count > 0 && Narrow(named, record, name, publisher) is { } hit ? new(hit.Id, hit.Name, hit.Latest, "NamePublisher") : null;
    }

    /// <summary>Whether the installed program's publisher agrees with the package's, or one name contains the other (at least four letters): "Visual Studio Code (User)" and "Microsoft Visual Studio Code".</summary>
    private bool LooksLike(InstalledProgramRecord record, long rowid, (string Id, string Name, string Latest) package)
    {
        if (!string.IsNullOrWhiteSpace(record.Publisher) && (publisherCache.GetValueOrDefault(rowid) ?? []).Any(p => PublishersAgree(record.Publisher, p))) return true;
        var mine = NormalizeName(record.Name);
        foreach (var theirs in new[] { NormalizeName(package.Name), NormalizeName(package.Id[(package.Id.LastIndexOf('.') + 1)..]) })
            if (mine.Length >= 2 && mine == theirs || mine.Length >= 3 && theirs.Length >= 3 && (mine.StartsWith(theirs, StringComparison.Ordinal) || theirs.StartsWith(mine, StringComparison.Ordinal))
                || mine.Length >= 4 && theirs.Length >= 4 && (mine.Contains(theirs, StringComparison.Ordinal) || theirs.Contains(mine, StringComparison.Ordinal))) return true;
        return false;
    }

    // What follows a package id when it is only another build of the same program (Discord.Discord.x86, Google.Chrome.EXE).
    private static readonly string[] Variants = ["x86", "x64", "arm64", "arm", "exe", "msi", "msix", "appx", "portable", "user", "machine", "inno", "nullsoft", "wix", "burn"];

    /// <summary>Of these catalog packages, the one that agrees with the program on publisher and release channel, or null unless there is exactly one.</summary>
    private (string Id, string Name, string Latest)? Narrow(IReadOnlyList<long> candidates, InstalledProgramRecord record, string normalizedName, string? publisher)
    {
        var kept = new List<(string Id, string Name, string Latest)>();
        foreach (var rowid in candidates)
        {
            if (!packageCache.TryGetValue(rowid, out var package)) continue;
            if (ChannelMismatch(package.Id, record.Name)) continue;
            // No publisher to compare: it is not proven, so it does not match (a name alone is not an identity).
            if (string.IsNullOrWhiteSpace(publisher) || !(publisherCache.GetValueOrDefault(rowid) ?? []).Any(catalog => PublishersAgree(publisher, catalog))) continue;
            kept.Add(package);
        }
        if (kept.Count == 1) return kept[0];
        // Several remain (Vendor.App and Vendor.AppInstaller…): the one whose own name is the program's name exactly, if only one is.
        var exact = kept.Where(x => NormalizeName(x.Name) == normalizedName).ToArray();
        if (exact.Length == 1) return exact[0];
        // The same program published once per architecture (Discord.Discord, Discord.Discord.x86, Discord.Discord.arm64): the plain one, when every other is only a build of it.
        var pool = exact.Length > 1 ? exact : kept.ToArray();
        var basic = pool.Where(b => pool.All(o => o.Id == b.Id || o.Id.StartsWith(b.Id + ".", StringComparison.OrdinalIgnoreCase) && o.Id[(b.Id.Length + 1)..].Split('.').All(t => Variants.Contains(t, StringComparer.OrdinalIgnoreCase)))).ToArray();
        return basic.Length == 1 ? basic[0] : null;
    }

    // Anything but the plain release is a different program from the stable one, unless the installed program itself says it is on that channel.
    private static readonly string[] Channels = ["beta", "canary", "dev", "development", "nightly", "preview", "insiders", "insider", "alpha", "ptb", "rc", "unstable", "experimental", "test", "testing", "snapshot", "eap", "rolling", "next"];

    /// <summary>A pre-release channel package (<c>Google.Chrome.Beta</c>) is a different program from the stable one, unless the installed program itself says it is on that channel.</summary>
    internal static bool ChannelMismatch(string packageId, string installedName)
    {
        var words = Regex.Split(installedName.ToLowerInvariant(), @"[^\p{L}\p{N}]+");
        return packageId.Split('.').Any(segment => Channels.Contains(segment, StringComparer.OrdinalIgnoreCase) && !words.Contains(segment.ToLowerInvariant()));
    }

    // WinGet's own name normalization removes these company forms from a publisher before lowercasing.
    private static readonly string[] CompanyForms = ["inc", "llc", "ltd", "corp", "corporation", "co", "gmbh", "limited", "company", "ag", "sa", "bv", "plc", "pty", "incorporated"];

    /// <summary>A publisher the way WinGet's <c>norm_publishers2</c> holds it: lowercase letters and digits, company forms (Inc., LLC, GmbH…) dropped.</summary>
    internal static string NormalizePublisher(string publisher)
    {
        var words = Regex.Split(publisher.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(x => x.Length > 0 && !CompanyForms.Contains(x));
        return string.Concat(words);
    }

    /// <summary>The publisher agrees when the normalized forms are equal, one begins with the other (at least four characters), or a whole word of the installed publisher is in the catalog's.</summary>
    internal static bool PublishersAgree(string installedPublisher, string catalogNormalized)
    {
        var mine = NormalizePublisher(installedPublisher);
        if (mine.Length == 0 || catalogNormalized.Length == 0) return false;
        if (mine == catalogNormalized) return true;
        var shorter = mine.Length <= catalogNormalized.Length ? mine : catalogNormalized;
        var longer = shorter == mine ? catalogNormalized : mine;
        if (shorter.Length >= 4 && longer.StartsWith(shorter, StringComparison.Ordinal)) return true;
        return Regex.Split(installedPublisher.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
            .Any(word => word.Length >= 4 && !CompanyForms.Contains(word) && word is not ("the" or "software" or "technologies" or "foundation" or "developers") && catalogNormalized.Contains(word, StringComparison.Ordinal));
    }

    [GeneratedRegex(@"[\s\-_]*[\(\[]?\b(?:x64|x86|amd64|arm64|64[\s-]?bit|32[\s-]?bit|user|machine|per[\s-]?user|for\s+(?:all\s+|the\s+current\s+|current\s+)?users?)\b[\)\]]?", RegexOptions.IgnoreCase)]
    private static partial Regex ArchitectureTag();
    [GeneratedRegex(@"[\s\-_]+v?\d+(?:\.\d+)+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingVersion();
    [GeneratedRegex(@"(?<=\S)[\s\-_]+(?:installer|setup)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericSuffix();

    /// <summary>
    /// A display name the way WinGet's <c>norm_names2</c> holds it: without the generic words Windows programs add (Installer, Setup), without architecture tags ((x64), (64-bit), (User)),
    /// without a trailing version number (Foo 2.3.0), and as lowercase letters and digits only.
    /// </summary>
    internal static string NormalizeName(string name)
    {
        var text = name.Normalize(NormalizationForm.FormKC);
        for (var i = 0; i < 3; i++)
        {
            var before = text;
            text = GenericSuffix().Replace(TrailingVersion().Replace(ArchitectureTag().Replace(text, ""), ""), "");
            if (text == before) break;
        }
        return string.Concat(text.EnumerateRunes().Where(x => Rune.IsLetterOrDigit(x) || x.Value is '+' or '#').Select(x => Rune.ToLowerInvariant(x).ToString()));
    }

    /// <summary>
    /// The catalog's own spelling of each id (WinGet ids are matched case-insensitively, but the community manifests are stored under the exact one) and its newest version, for the ids the catalog has.
    /// The result is keyed case-insensitively by the id asked for; an id that is not in the catalog, or an index that cannot be read, is simply missing.
    /// </summary>
    public IReadOnlyDictionary<string, (string Id, string LatestVersion)> LookupLatestVersions(IEnumerable<string> ids)
    {
        var result = new Dictionary<string, (string Id, string LatestVersion)>(StringComparer.OrdinalIgnoreCase);
        if (db is null) return result;
        var wanted = ids.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try
        {
            lock (packageCache)
                foreach (var chunk in wanted.Chunk(300))
                    foreach (var row in db.Query($"SELECT id, latest_version FROM packages WHERE id COLLATE NOCASE IN ({Holders(chunk.Length)})", chunk) ?? [])
                        if (row[0] is { Length: > 0 } id && row[1] is { Length: > 0 } version) result[id] = (id, version);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or FormatException or ArgumentException) { return new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase); }
        return result;
    }
    public void Dispose() => db?.Dispose();
}
