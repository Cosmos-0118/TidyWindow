using System.IO.Compression;

namespace TidyWindow.Next.Core;

/// <summary>
/// Puts a new version of a portable app over the old one. The files it replaces are moved aside first and moved back if anything at all goes wrong, so the app is always either the old version or the new one. Files the new version does not
/// bring (the person's data beside the program) are not touched, and a settings file they edited is kept as it is.
/// </summary>
internal static class PortableReplacer
{
    private const long MaxExpandedBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxEntries = 50_000;

    private static readonly HashSet<string> Settings = new(StringComparer.OrdinalIgnoreCase) { ".ini", ".cfg", ".conf", ".config", ".json", ".toml", ".yaml", ".yml", ".xml", ".txt", ".db", ".sqlite", ".sqlite3", ".dat" };

    /// <summary>Unpacks an archive into an empty folder. Every entry has to land inside it, and the archive may not grow without end. Returns why it was refused, or null.</summary>
    public static string? Extract(string zip, string folder, CancellationToken token)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        try
        {
            using var archive = ZipFile.OpenRead(zip);
            if (archive.Entries.Count > MaxEntries) return "the archive holds more files than TidyWindow allows";
            long total = 0;
            var buffer = new byte[128 * 1024];
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                // A colon would name a drive or an alternate stream of another file.
                if (entry.FullName.Contains(':')) return "the archive names a file outside its own folder";
                var target = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return "the archive names a file outside its own folder";
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var source = entry.Open();
                using var destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                int read;
                // The size is counted as it is written: what the archive says about itself is not believed.
                while ((read = source.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if ((total += read) > MaxExpandedBytes) return "the archive unpacks to more than TidyWindow allows";
                    destination.Write(buffer, 0, read);
                }
            }
            return null;
        }
        catch (InvalidDataException) { return "the archive is damaged"; }
    }

    /// <summary>The folder of an unpacked archive that holds the app's program: the shallowest one, when there is only one at that depth.</summary>
    public static string? FindRoot(string unpacked, string programName)
    {
        var found = Directory.EnumerateFiles(unpacked, programName, new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(x => (Folder: Path.GetDirectoryName(x)!, Depth: x.Count(c => c == Path.DirectorySeparatorChar))).ToArray();
        if (found.Length == 0) return null;
        var depth = found.Min(x => x.Depth);
        return found.Count(x => x.Depth == depth) == 1 ? found.Single(x => x.Depth == depth).Folder : null;
    }

    /// <summary>Whether the person (or the app on their behalf) changed a settings file since it was put there: unpacking keeps the date the file was made, so a later one is an edit.</summary>
    private static bool IsEditedSetting(string file)
    {
        if (!Settings.Contains(Path.GetExtension(file))) return false;
        // The .NET host's own files describe the program, not the person's choices.
        if (file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) return false;
        var info = new FileInfo(file);
        return info.LastWriteTimeUtc > info.CreationTimeUtc.AddSeconds(5);
    }

    /// <param name="backup">An empty folder on the same drive as <paramref name="target"/>, so files are moved, not copied.</param>
    /// <returns>The edited settings files that were kept.</returns>
    /// <exception cref="IOException">Something could not be replaced. Everything already done was undone first.</exception>
    public static IReadOnlyList<string> Replace(string source, string target, string backup)
    {
        var moved = new List<(string Original, string Saved)>(); var added = new List<string>(); var folders = new List<string>(); var kept = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToArray())
            {
                var relative = Path.GetRelativePath(source, file);
                var destination = Path.Combine(target, relative);
                if (File.Exists(destination))
                {
                    if (IsEditedSetting(destination)) { kept.Add(relative); continue; }
                    var saved = Path.Combine(backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    File.Move(destination, saved);
                    moved.Add((destination, saved));
                }
                for (var parent = Path.GetDirectoryName(destination)!; !Directory.Exists(parent); parent = Path.GetDirectoryName(parent)!) folders.Add(parent);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                added.Add(destination);
                File.Copy(file, destination);
            }
            return kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var stuck = new List<string>();
            foreach (var file in added) Undo(() => File.Delete(file), file);
            foreach (var (original, saved) in Enumerable.Reverse(moved)) Undo(() => File.Move(saved, original, overwrite: true), original);
            foreach (var folder in folders.OrderByDescending(x => x.Length)) Undo(() => Directory.Delete(folder), null);
            throw new PortableReplaceException(ex.Message.Trim(), stuck.Count > 0 ? backup : null, ex);

            void Undo(Action step, string? file)
            {
                try { step(); }
                catch (Exception undo) when (undo is IOException or UnauthorizedAccessException) { if (file is not null) stuck.Add(file); }
            }
        }
    }
}

/// <summary>The new version could not be put in place. <paramref name="backup"/> is null when everything was put back, else the folder that still holds old files.</summary>
internal sealed class PortableReplaceException(string message, string? backup, Exception inner) : IOException(message, inner)
{
    public string? Backup => backup;
}
