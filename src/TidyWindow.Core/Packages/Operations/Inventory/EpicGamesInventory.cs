using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>A game the Epic Games Launcher has installed. It has no uninstall entry anywhere: the launcher installs, updates and removes it.</summary>
public sealed record EpicGame(string AppName, string Name, string Version, string Folder)
{
    /// <summary>The id the Installed page gives it: stable for the same game, and in the shape <see cref="PackageOutputParser.IsWindowsId"/> accepts.</summary>
    public string Id => @"EPIC\" + PortableAppScanner.SafeName(AppName);
}

/// <summary>
/// The games the Epic Games Launcher installed, read from its own manifests: it writes one small JSON <c>.item</c> file per game into
/// <c>%ProgramData%\Epic\EpicGamesLauncher\Data\Manifests</c> and registers nothing in Windows' uninstall list. A read is a few small files (about a millisecond) and never throws:
/// a missing folder, an unreadable file or a file of another shape just contributes nothing. Unfinished installs, add-ons (DLC) and games whose folder is gone are left out.
/// </summary>
public sealed class EpicGamesInventory
{
    /// <summary>Where the launcher keeps its manifests. Replaceable in tests.</summary>
    public string ManifestFolder { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");

    /// <summary>Whether a game's folder exists. Replaceable in tests.</summary>
    public Func<string, bool> FolderExists { get; init; } = Directory.Exists;

    public IReadOnlyList<EpicGame> Read()
    {
        var games = new Dictionary<string, EpicGame>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(ManifestFolder)) return [];
            foreach (var file in Directory.EnumerateFiles(ManifestFolder, "*.item"))
            {
                if (Parse(file) is { } game) games.TryAdd(game.AppName, game);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Whatever was read before it stopped is still right. */ }
        return [.. games.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private EpicGame? Parse(string file)
    {
        try
        {
            // A manifest is a few kilobytes; one far larger is not one.
            if (new FileInfo(file).Length is 0 or > 1_000_000) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var appName = Text(root, "AppName");
            var name = Text(root, "DisplayName");
            var folder = Text(root, "InstallLocation");
            if (appName is null || name is null || folder is null) return null;
            if (Flag(root, "bIsIncompleteInstall")) return null;
            // An add-on (DLC) belongs to the game named by MainGameAppName; only the game itself is an app.
            if (Text(root, "MainGameAppName") is { } main && !main.Equals(appName, StringComparison.OrdinalIgnoreCase)) return null;
            folder = folder.Replace('/', '\\');
            if (!Path.IsPathFullyQualified(folder) || !FolderExists(folder)) return null;
            var game = new EpicGame(appName, name, Text(root, "AppVersionString") ?? "", folder);
            return PackageOutputParser.IsWindowsId(game.Id) ? game : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static string? Text(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    private static bool Flag(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}
