using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>
/// Remembers the apps TidyWindow uninstalled recently, so a later sweep can look for what each left behind. Kept 30 days, at most 50, one per app and install folder.
/// Written as one JSON file, replaced whole through a temporary file so a crash never leaves half of it.
/// </summary>
public sealed class RecentUninstallStore(string path, Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    public const int Limit = 50;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object gate = new();

    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.Now))();

    /// <summary>One entry per app: the same name in the same folder is the same app, whatever its version.</summary>
    public static string KeyOf(UninstalledAppFingerprint app) =>
        LeftoverMatcher.Compact(app.Name) + "|" + (LeftoverSafety.Norm(app.InstallLocation) ?? app.InstallLocation.Trim().TrimEnd('\\')).ToLowerInvariant();

    /// <summary>The apps still within the retention, newest first.</summary>
    public IReadOnlyList<UninstalledAppFingerprint> Recent()
    {
        lock (gate) return Prune(Read());
    }

    /// <summary>Adds an app (replacing an older record of the same one) and drops what is too old or beyond the limit.</summary>
    public void Add(UninstalledAppFingerprint app)
    {
        if (string.IsNullOrWhiteSpace(app.Name)) return;
        lock (gate)
        {
            var key = KeyOf(app);
            var all = Read().Where(x => KeyOf(x) != key).Append(app).ToList();
            Write(Prune(all));
        }
    }

    public void Remove(string id)
    {
        lock (gate) Write(Read().Where(x => x.Id != id).ToList());
    }

    public void Clear()
    {
        lock (gate) Write([]);
    }

    private List<UninstalledAppFingerprint> Prune(IEnumerable<UninstalledAppFingerprint> all)
    {
        var cutoff = Now - Retention;
        return [.. all.Where(x => x.UninstalledAt >= cutoff).OrderByDescending(x => x.UninstalledAt).DistinctBy(KeyOf).Take(Limit)];
    }

    private List<UninstalledAppFingerprint> Read()
    {
        try
        {
            if (!File.Exists(path)) return [];
            return JsonSerializer.Deserialize<List<UninstalledAppFingerprint>>(File.ReadAllText(path), Json)?.Where(x => x is not null && !string.IsNullOrWhiteSpace(x.Name)).ToList() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private void Write(List<UninstalledAppFingerprint> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(all, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Kept for this run only: the sweep still works, it just is not remembered. */ }
    }

    /// <summary>
    /// What an uninstall is about to remove, read before it runs: the package's own details, the list entry that matches it, and the program names in its folder.
    /// Null when there is nothing to recognise it by.
    /// </summary>
    public static UninstalledAppFingerprint? CaptureFingerprint(ManagedPackage? package, IInstallSystem system, DateTimeOffset? now = null)
    {
        if (package is null || string.IsNullOrWhiteSpace(package.Name)) return null;
        UninstallEntry? entry = null;
        try
        {
            var code = LeftoverMatcher.GuidOf(package.ProductCode ?? "");
            var name = LeftoverMatcher.Compact(package.Name);
            var entries = system.Entries().Where(x => !x.IsUpdate).ToList();
            entry = entries.FirstOrDefault(x => code.Length > 0 && LeftoverMatcher.GuidOf(x.KeyName) == code)
                ?? entries.FirstOrDefault(x => package.Id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase) && package.Id.EndsWith(x.KeyName, StringComparison.OrdinalIgnoreCase))
                ?? entries.FirstOrDefault(x => name.Length >= 4 && LeftoverMatcher.Compact(x.Name) == name && (string.IsNullOrEmpty(package.Publisher) || LeftoverMatcher.PublisherCompact(x.Publisher) == LeftoverMatcher.PublisherCompact(package.Publisher)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }

        var location = FirstOf(package.InstallLocation, entry?.InstallLocation);
        var executables = new List<string>();
        var norm = LeftoverSafety.Norm(system.Expand(location));
        if (norm is not null)
        {
            try
            {
                if (system.FolderExists(norm))
                    foreach (var file in Directory.EnumerateFiles(norm, "*.exe", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Take(40))
                        executables.Add(Path.GetFileNameWithoutExtension(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        var stamp = now ?? DateTimeOffset.Now;
        var publisher = FirstOf(package.Publisher, entry?.Publisher);
        var productCode = FirstOf(package.ProductCode, entry is { WindowsInstaller: true } ? entry.KeyName : "");
        return new("uninstall:" + Guid.NewGuid().ToString("N")[..12], package.Name, publisher, location, productCode, entry?.Key ?? "", FirstOf(package.DisplayIcon, entry?.DisplayIcon),
            FirstOf(package.UninstallString, entry?.UninstallString), package.Id, [.. executables.Distinct(StringComparer.OrdinalIgnoreCase)], stamp);
    }

    private static string FirstOf(params string?[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim() ?? "";
}
