namespace TidyWindow.Next.Core;

/// <summary>
/// The Store (MSIX) apps installed for this user, without asking Windows' package manager about the ones already known. The packages Windows has registered are listed from the registry (a few
/// milliseconds); what a package is called, who made it and what version it is never changes for a given package full name, so it is remembered between runs (in the display language it was read in, as
/// the name is translated). Only a package never seen before (an app installed or updated since) is asked of the package manager. Frameworks, resource packages and bundles are remembered as
/// "not an app" so they are never asked again. When the registry cannot be read, the package manager is asked for everything, as it always was.
/// </summary>
/// <param name="registered">The registered packages' full names and folders (<see cref="WindowsPackageRegistry.Enumerate"/>). An empty list means it could not be read.</param>
/// <param name="readNamed">Asks the package manager about these full names: for each, whether it is not an app, or its details, or null when it has no such package for this user.</param>
/// <param name="readAll">Asks the package manager for every package.</param>
/// <param name="cachePath">Where what was learned is kept. Null keeps it in memory only, as in tests.</param>
/// <param name="culture">The display language the names are read in.</param>
public sealed class CachedAppxInventory(Func<IReadOnlyList<(string FullName, string Folder)>> registered, Func<IReadOnlyList<string>, IReadOnlyList<AppxLookup?>> readNamed,
    Func<IReadOnlyList<AppxPackageInfo>> readAll, string? cachePath = null, string? culture = null) : IAppxInventory
{
    internal sealed record AppxEntry(bool Skip, string? Name, string? DisplayName, string? Publisher, string? FamilyName, string? FullName, string? Version, bool StoreSigned, bool SystemSigned, string? InstallLocation);
    internal sealed record AppxCacheFile(string? Culture, Dictionary<string, AppxEntry>? Packages);

    private readonly Lock gate = new();
    private readonly string language = culture ?? System.Globalization.CultureInfo.CurrentUICulture.Name;
    private Dictionary<string, AppxEntry>? known;

    public IReadOnlyList<AppxPackageInfo> Read()
    {
        var packages = registered();
        if (packages.Count == 0) return readAll();
        lock (gate)
        {
            known ??= Restore();
            var missing = packages.Select(x => x.FullName).Where(x => !known.ContainsKey(x)).ToArray();
            var changed = false;
            if (missing.Length > 0)
            {
                var answers = readNamed(missing);
                for (var i = 0; i < missing.Length; i++)
                {
                    // Not registered for this user after all (or unreadable just now): not remembered, so it is asked about again.
                    if (i >= answers.Count || answers[i] is not { } answer) continue;
                    known[missing[i]] = answer.Info is { } info
                        ? new(false, info.Name, info.DisplayName, info.Publisher, info.FamilyName, info.FullName, info.Version, info.StoreSigned, info.SystemSigned, info.InstallLocation)
                        : new(true, null, null, null, null, null, null, false, false, null);
                    changed = true;
                }
            }
            var current = packages.Select(x => x.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A package that is gone from the PC is forgotten.
            foreach (var gone in known.Keys.Where(x => !current.Contains(x)).ToArray()) { known.Remove(gone); changed = true; }
            if (changed) DiskCache.Save(cachePath, new AppxCacheFile(language, known));
            var result = new List<AppxPackageInfo>(packages.Count);
            foreach (var (fullName, _) in packages)
                if (known.TryGetValue(fullName, out var entry) && !entry.Skip && entry.Name is not null && entry.FullName is not null)
                    result.Add(new(entry.Name, entry.DisplayName ?? entry.Name, entry.Publisher ?? "", entry.FamilyName ?? "", entry.FullName, entry.Version ?? "", entry.StoreSigned, entry.SystemSigned, entry.InstallLocation));
            return result;
        }
    }

    private Dictionary<string, AppxEntry> Restore()
    {
        // The names were read in another display language: they are read again in this one.
        if (DiskCache.Load<AppxCacheFile>(cachePath) is not { } file || !string.Equals(file.Culture, language, StringComparison.OrdinalIgnoreCase)) return new(StringComparer.OrdinalIgnoreCase);
        return DiskCache.Restore(file.Packages);
    }
}

/// <summary>What the package manager says about one package: the details of an app, or <c>null</c> info for a package that is not an app (a framework, a resource package, a bundle).</summary>
public sealed record AppxLookup(AppxPackageInfo? Info);
