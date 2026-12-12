using System.Collections.Concurrent;
using System.Diagnostics;

namespace TidyWindow.Next.Core;

/// <summary>What a program file says about itself (its version details), as the inventory reads it.</summary>
public sealed record FileDetails(string? ProductVersion, string? FileVersion, string? FileDescription, string? OriginalFilename, string? ProductName = null, string? CompanyName = null);

/// <summary>
/// What the inventory learns about the PC's files and installers that does not change until the file does, remembered between runs: a program file's version details (keyed by its path, size and
/// last-write time, so a changed file is read again), and where a Windows Installer product's files went (keyed by its product code and display version). Reading a file's version details can take
/// a hundred milliseconds for one unlucky binary, and the answer, even "no version at all", is the same every launch. A missing, damaged or oversized store is an empty one.
/// </summary>
/// <param name="path">The store's file. Null keeps everything in memory only, as in tests.</param>
public sealed class LocalMetadataCache(string? path = null)
{
    internal sealed record FileEntry(long Length, long Ticks, string? ProductVersion, string? FileVersion, string? FileDescription, string? OriginalFilename, string? ProductName = null, string? CompanyName = null);
    internal sealed record MsiEntry(DateTimeOffset At, string? Folder);
    internal sealed record MetadataFile(Dictionary<string, FileEntry>? Files, Dictionary<string, MsiEntry>? Msi);

    /// <summary>The most entries kept on disk; the ones used this run are always kept.</summary>
    private const int MaxEntries = 4000;
    /// <summary>"Not found" for a Windows Installer product is asked again after this long, in case a repair put its files back.</summary>
    private static readonly TimeSpan NoneFor = TimeSpan.FromDays(7);

    private readonly ConcurrentDictionary<string, FileEntry> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MsiEntry> msi = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> touched = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock gate = new();
    private bool loaded, dirty;

    /// <summary>The file's version details, from the store when the file is unchanged, else read from it (and stored, a file with no details at all included). Null when the file cannot be read.</summary>
    public FileDetails? Details(string file)
    {
        Load();
        FileInfo info;
        try
        {
            info = new FileInfo(file);
            if (!info.Exists) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        var key = Path.GetFullPath(file);
        var length = info.Length;
        var ticks = info.LastWriteTimeUtc.Ticks;
        touched[key] = 0;
        if (files.TryGetValue(key, out var hit) && hit.Length == length && hit.Ticks == ticks) return new(hit.ProductVersion, hit.FileVersion, hit.FileDescription, hit.OriginalFilename, hit.ProductName, hit.CompanyName);
        try
        {
            var read = FileVersionInfo.GetVersionInfo(file);
            var details = new FileDetails(read.ProductVersion, read.FileVersion, read.FileDescription, read.OriginalFilename, read.ProductName, read.CompanyName);
            files[key] = new(length, ticks, details.ProductVersion, details.FileVersion, details.FileDescription, details.OriginalFilename, details.ProductName, details.CompanyName);
            dirty = true;
            return details;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The version of a program file (see <see cref="AppBinaryClassifier.VersionOf(string)"/>), read through <see cref="Details"/>.</summary>
    public string? VersionOf(string file) => Details(file) is { } details ? AppBinaryClassifier.Prefer(AppBinaryClassifier.CleanVersion(details.ProductVersion), AppBinaryClassifier.CleanVersion(details.FileVersion)) : null;

    /// <summary>Where a Windows Installer product's files went, from the store, else asked of <paramref name="find"/> (and stored, "not found" included for a week).</summary>
    public string? MsiLocation(string productCode, string displayVersion, Func<string?> find)
    {
        Load();
        var key = productCode.ToUpperInvariant() + "|" + displayVersion;
        touched[key] = 0;
        if (msi.TryGetValue(key, out var hit) && (hit.Folder is not null && Directory.Exists(hit.Folder) || hit.Folder is null && DateTimeOffset.UtcNow - hit.At < NoneFor)) return hit.Folder;
        var folder = find();
        msi[key] = new(DateTimeOffset.UtcNow, folder);
        dirty = true;
        return folder;
    }

    /// <summary>Writes what changed to the store. Safe to call after every read; nothing is written when nothing changed.</summary>
    public void Save()
    {
        MetadataFile file;
        lock (gate)
        {
            if (path is null || !dirty) return;
            dirty = false;
            var keptFiles = files.OrderByDescending(x => touched.ContainsKey(x.Key)).Take(MaxEntries).ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            var keptMsi = msi.OrderByDescending(x => touched.ContainsKey(x.Key)).Take(MaxEntries).ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            file = new(keptFiles, keptMsi);
        }
        DiskCache.Save(path, file);
    }

    private void Load()
    {
        lock (gate)
        {
            if (loaded) return;
            loaded = true;
            if (path is null || DiskCache.Load<MetadataFile>(path) is not { } file) return;
            foreach (var (key, entry) in file.Files ?? []) files.TryAdd(key, entry);
            foreach (var (key, entry) in file.Msi ?? []) msi.TryAdd(key, entry);
        }
    }
}
