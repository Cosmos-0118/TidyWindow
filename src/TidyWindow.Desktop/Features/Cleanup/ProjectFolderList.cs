using System.Collections.ObjectModel;
using System.Text.Json;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The folders the person added for their own code, kept between runs. Every folder is judged by <see cref="ProjectArtifactDiscovery"/> before it is added (and again when it is read back,
/// since a folder can be moved, deleted or become a protected one later), and a folder inside another one is never listed twice. No window types, so tests can run it.
/// </summary>
public sealed class ProjectFolderList(ProjectArtifactDiscovery discovery, string? filePath = null, Action<string>? saveFailed = null)
{
    public ObservableCollection<string> Folders { get; } = [];

    /// <summary>Reads the kept folders, skipping any that are not there any more or that no longer pass the checks.</summary>
    public void Load()
    {
        if (filePath is null || !File.Exists(filePath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<string[]>(File.ReadAllText(filePath)) ?? [];
            foreach (var folder in discovery.NormalizeRoots(saved.Where(x => !string.IsNullOrWhiteSpace(x)))) Folders.Add(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException) { /* An unreadable file just means no kept folders. */ }
    }

    /// <summary>
    /// Adds a folder. Null when it was added; otherwise a sentence saying why not. A folder that holds folders already listed replaces them, since scanning the outer one covers the inner ones,
    /// and the sentence says so (the folder is added all the same, <paramref name="added"/> tells which).
    /// </summary>
    public string? Add(string? picked, out bool added)
    {
        added = false;
        var check = discovery.ValidateProjectRoot(picked);
        if (!check.IsValid) return check.Reason;
        var folder = check.Path;
        if (Folders.Any(x => string.Equals(x, folder, StringComparison.OrdinalIgnoreCase))) return L.Get("cleanup.that_folder_is_already_in_the_list");
        if (Folders.FirstOrDefault(x => CleanupPaths.IsInside(folder, x)) is { } outer) return L.Format("cleanup.that_folder_is_already_covered_by", ("outer", outer));
        var inner = Folders.Where(x => CleanupPaths.IsInside(x, folder)).ToList();
        foreach (var x in inner) Folders.Remove(x);
        Folders.Add(folder);
        added = true;
        Save();
        return inner.Count == 0 ? null : inner.Count == 1 ? L.Format("cleanup.is_inside_that_folder_so_it_was_replaced", ("inner", inner[0])) : L.Plural("cleanup.folders_inside_that_folder_were_replaced", inner.Count);
    }

    /// <summary>Takes a folder off the list. Only the scanning stops: nothing on the disk is touched.</summary>
    public bool Remove(string path)
    {
        var found = Folders.FirstOrDefault(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
        if (found is null || !Folders.Remove(found)) return false;
        Save();
        return true;
    }

    /// <summary>Writes the folders to a temporary file and moves it into place, so a crash half-way never leaves a broken list.</summary>
    private void Save()
    {
        if (filePath is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var temporary = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(Folders.ToArray()));
            File.Move(temporary, filePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { saveFailed?.Invoke(ex.Message); }
    }
}
