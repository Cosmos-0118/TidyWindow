using System.Text.Json;
using System.Text.Json.Serialization;

namespace TidyWindow.Next.Core;

/// <summary>
/// The installed-apps list as it was the last time it was read in full, kept on disk so the Installed page can show something the moment it opens
/// while the package managers (which take seconds, and much longer on a slow PC) are read again. It is only ever a first guess: nothing in it is
/// acted on, and a missing, damaged or out-of-date file is the same as no file.
/// </summary>
public sealed class InstalledSnapshot(string path)
{
    /// <summary>2 adds what the page learned from Windows itself: the verified catalog id, publisher, install folder, vendor update page and whether the version is unknown. 3 adds what the app's icon is found from: its registered icon and a Store app's family name. A file of any other format is read as no file.</summary>
    private const int Format = 3;
    private const long MaxBytes = 16_000_000;
    private static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };

    internal sealed record Stored(int Format, List<Entry> Apps);
    internal sealed record Entry(ManagerKind Manager, string Id, string Name, string Version, string? Available, bool Global, bool Held, string Note, string Source, string? StoreVersion = null, string? StoreProductId = null,
        string? CatalogId = null, string? Publisher = null, string? InstallLocation = null, string? UpdateUrl = null, bool VersionUnknown = false,
        string? ExternalVersion = null, string? ExternalReleaseUrl = null, PackageNoteKind NoteKind = PackageNoteKind.None,
        string? DisplayIcon = null, string? PackageFamilyName = null, long SizeKb = 0, DateOnly? InstalledOn = null);

    public IReadOnlyList<ManagedPackage> Load()
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxBytes) return [];
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path), Options);
            if (stored is null || stored.Format != Format || stored.Apps is null) return [];
            return stored.Apps
                .Where(x => Enum.IsDefined(x.Manager) && !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Name))
                .Select(x => new ManagedPackage(x.Manager, x.Id, x.Name, x.Version ?? "", x.Available, x.Global, x.Held, x.Note ?? "", x.Source ?? "", x.StoreVersion, StoreProductId: x.StoreProductId,
                    CatalogId: x.CatalogId, InstallLocation: x.InstallLocation, Publisher: x.Publisher, UpdateUrl: x.UpdateUrl, VersionUnknown: x.VersionUnknown,
                    ExternalVersion: x.ExternalVersion, ExternalReleaseUrl: x.ExternalReleaseUrl, NoteKind: Enum.IsDefined(x.NoteKind) ? x.NoteKind : PackageNoteKind.None, DisplayIcon: x.DisplayIcon, PackageFamilyName: x.PackageFamilyName,
                    SizeKb: Math.Max(0, x.SizeKb), InstalledOn: x.InstalledOn))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return []; }
    }

    /// <summary>Replaces the saved list. A failure to save is not worth interrupting anyone for: the next read will try again.</summary>
    public void Save(IEnumerable<ManagedPackage> packages)
    {
        try
        {
            var stored = new Stored(Format, packages.Select(x => new Entry(x.Manager, x.Id, x.Name, x.Version, x.AvailableVersion, x.Global, x.Held, x.Note, x.Source, x.StoreVersion, x.StoreProductId,
                x.CatalogId, x.Publisher, x.InstallLocation, x.UpdateUrl, x.VersionUnknown, x.ExternalVersion, x.ExternalReleaseUrl, x.NoteKind, x.DisplayIcon, x.PackageFamilyName, x.SizeKb, x.InstalledOn)).ToList());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(stored, Options));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }
}
