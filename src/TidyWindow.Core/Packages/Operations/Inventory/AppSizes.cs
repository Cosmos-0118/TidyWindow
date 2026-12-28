using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>
/// How much disk an app takes when its installer registered no size (Store apps, portable apps and many installers never do): the files in its own folder are added up.
/// A folder that is not clearly the app's own (a drive, Program Files, the user's folders, Windows, or one two apps share) is never measured, so a number shown is never
/// someone else's files. Answers are kept on disk, because adding up a large folder takes a while.
/// </summary>
/// <param name="path">The store's file. Null keeps everything in memory only, as in tests.</param>
public sealed class AppSizes(string? path = null)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(3);
    private const long MaxStoreBytes = 4_000_000;
    private ConcurrentDictionary<string, Entry>? known;

    internal sealed record Entry(long Kb, DateTimeOffset At);

    /// <summary>Replaceable in tests: the folders that hold many apps or the person's own files. Neither they nor anything that contains them is one app's folder.</summary>
    public IReadOnlyList<string> SharedFolders { get; init; } = DefaultSharedFolders();
    /// <summary>Replaceable in tests: nothing inside these is measured.</summary>
    public IReadOnlyList<string> SystemFolders { get; init; } = [Normal(Environment.GetFolderPath(Environment.SpecialFolder.Windows))];

    /// <param name="apps">Every app on the list, also those that have a size: their folders are left out of the ones around them.</param>
    /// <param name="wanted">Which of them to measure, by position.</param>
    /// <param name="found">Called once per measured app, with its position and size in KB, from a background thread.</param>
    public void Measure(IReadOnlyList<ManagedPackage> apps, Func<int, bool> wanted, Action<int, long> found, CancellationToken token = default)
    {
        var folders = apps.Select(FolderOf).ToArray();
        var users = folders.OfType<string>().GroupBy(x => x, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase);
        var store = Load();
        var jobs = Enumerable.Range(0, apps.Count).Where(i => wanted(i) && folders[i] is { } folder && users[folder] == 1).ToArray();
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, i =>
        {
            var folder = folders[i]!;
            var inside = users.Keys.Where(x => IsInside(x, folder)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var key = string.Join('|', [folder.ToUpperInvariant(), apps[i].Version, .. inside.Select(x => x.ToUpperInvariant())]);
            if (!store.TryGetValue(key, out var entry) || DateTimeOffset.UtcNow - entry.At > Fresh)
            {
                if (Sum(folder, inside, token) is not { } bytes) return;
                store[key] = entry = new(bytes == 0 ? 0 : Math.Max(1, bytes / 1024), DateTimeOffset.UtcNow);
            }
            if (entry.Kb > 0) found(i, entry.Kb);
        });
        Save(store);
    }

    /// <summary>The folder that is this app's own, or null when there is none that is safe to add up.</summary>
    internal string? FolderOf(ManagedPackage app)
    {
        // Chocolatey's lib folder holds the package file, not the program, so only a folder the package itself named counts.
        var location = app.Manager == ManagerKind.Chocolatey ? app.InstallLocation : InstalledHints.IconFor(app).InstallLocation;
        return Own(location) ?? Own(ProgramDirectory(app.DisplayIcon));
    }

    private static string? ProgramDirectory(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        var file = icon.Trim();
        var comma = file.LastIndexOf(',');
        if (comma > 0 && int.TryParse(file.AsSpan(comma + 1), out _)) file = file[..comma];
        file = file.Trim().Trim('"');
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(file) : null;
    }

    private string? Own(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            var full = Normal(Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"')));
            if (!Path.IsPathFullyQualified(full) || full.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            if (string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? ""), StringComparison.OrdinalIgnoreCase) || full.EndsWith(':')) return null;
            if (SystemFolders.Any(x => Same(x, full) || IsInside(full, x))) return null;
            if (SharedFolders.Any(x => Same(x, full) || IsInside(x, full))) return null;
            // Installers' cached setup files, and Steam's folder of all games, are not one app.
            if (full.Contains(@"\Package Cache", StringComparison.OrdinalIgnoreCase) || full.EndsWith(@"\steamapps\common", StringComparison.OrdinalIgnoreCase)) return null;
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static string Normal(string folder) => Path.TrimEndingDirectorySeparator(folder.Replace('/', '\\'));
    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
    private static bool IsInside(string child, string parent) => child.Length > parent.Length && child[parent.Length] == '\\' && child.StartsWith(parent, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> DefaultSharedFolders()
    {
        static string Of(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        var profile = Of(Environment.SpecialFolder.UserProfile);
        var local = Of(Environment.SpecialFolder.LocalApplicationData);
        var programs = Of(Environment.SpecialFolder.ProgramFiles);
        var programs32 = Of(Environment.SpecialFolder.ProgramFilesX86);
        string[] folders =
        [
            profile, local, Of(Environment.SpecialFolder.ApplicationData), Of(Environment.SpecialFolder.CommonApplicationData), programs, programs32,
            Of(Environment.SpecialFolder.CommonProgramFiles), Of(Environment.SpecialFolder.CommonProgramFilesX86), Of(Environment.SpecialFolder.DesktopDirectory), Of(Environment.SpecialFolder.MyDocuments),
            Path.Combine(profile, "Downloads"), Path.Combine(local, "Programs"), Path.Combine(programs, "WindowsApps"), Path.Combine(local, "Microsoft", "WinGet", "Packages"), Path.Combine(local, "Microsoft", "WinGet", "Links")
        ];
        return [.. folders.Where(x => x.Length > 0).Select(Normal)];
    }

    /// <summary>The bytes of the files under a folder, without following links and without the folders of other apps inside it. Null when the folder cannot be read at all.</summary>
    private static long? Sum(string folder, IReadOnlyList<string> leftOut, CancellationToken token)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var files = new FileSystemEnumerable<long>(folder, (ref FileSystemEntry entry) => entry.Length, options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (leftOut.Count == 0) return true;
                var full = entry.ToFullPath();
                return !leftOut.Any(x => Same(x, full));
            }
        };
        try
        {
            long total = 0;
            foreach (var length in files) { token.ThrowIfCancellationRequested(); total += length; }
            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private ConcurrentDictionary<string, Entry> Load()
    {
        if (known is not null) return known;
        try
        {
            if (path is not null && new FileInfo(path) is { Exists: true, Length: <= MaxStoreBytes }
                && JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllBytes(path)) is { } stored)
                return known = new(stored.Where(x => x.Value is not null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* A damaged store is an empty one. */ }
        return known = new();
    }

    private void Save(ConcurrentDictionary<string, Entry> store)
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var kept = store.Where(x => DateTimeOffset.UtcNow - x.Value.At <= Fresh).ToDictionary();
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(kept));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Measured again next time. */ }
    }
}
