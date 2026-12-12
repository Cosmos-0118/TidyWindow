using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>
/// The one way the update pipeline's optional caches reach the disk: a small JSON file, written atomically (a temporary file, then a move) and read back only when it is a sensible size.
/// A missing, damaged or oversized file is an empty cache, never an error, and a failed write is dropped: a cache only ever saves time. Callers hold a null path in tests, which keeps them isolated.
/// </summary>
internal static class DiskCache
{
    /// <summary>A cache file larger than this is not one of ours and is ignored.</summary>
    public const long MaxBytes = 16L * 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false, PropertyNameCaseInsensitive = true };

    public static T? Load<T>(string? path) where T : class
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > MaxBytes) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    public static void Save<T>(string? path, T value) where T : class
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string? temporary = null;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
            if (bytes.Length > MaxBytes) return;
            var folder = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
            temporary = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        finally
        {
            if (temporary is not null) { try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
    }

    /// <summary>A dictionary read back from JSON compares keys without regard to case again, as the live ones do.</summary>
    public static Dictionary<string, TValue> Restore<TValue>(Dictionary<string, TValue>? read) => read is null ? new(StringComparer.OrdinalIgnoreCase) : new(read, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Where the update pipeline's optional caches live on this PC: one folder under the app's data folder, so deleting it only costs speed.</summary>
public static class PackageCaches
{
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "cache");

    public static string File(string name) => Path.Combine(Folder, name);
}
