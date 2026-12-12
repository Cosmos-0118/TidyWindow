using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TidyWindow.Next.Core;

/// <summary>How WinGet is set to download installers (<c>network.downloader</c> in its settings file).</summary>
public enum WingetDownloaderMode
{
    /// <summary>Nothing is set, so WinGet uses its own default, which is Delivery Optimization.</summary>
    Default,
    /// <summary>WinGet downloads straight over the internet connection with WinINet, as a browser does.</summary>
    WinInet,
    /// <summary>WinGet hands downloads to Windows' Delivery Optimization service, which throttles them in the background.</summary>
    DeliveryOptimization
}

/// <summary>
/// Reads and changes WinGet's own download setting. Left alone, WinGet downloads through Windows' Delivery Optimization service, which is built to stay out of the way
/// and on many PCs delivers a tenth of what the same connection gives a browser. WinGet can instead download directly with WinINet (<c>network.downloader = "wininet"</c>);
/// installers are still checked against the catalog's SHA-256, so only the speed changes. A person who has chosen <c>"do"</c> themselves is never overridden, and a settings
/// file that cannot be read or written is left alone: this must never be the reason a package operation fails.
/// </summary>
public static class WingetDownloaderSettings
{
    private const string Packaged = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
    private const string NewFile = """{"$schema":"https://aka.ms/winget-settings.schema.json","network":{"downloader":"wininet"}}""";
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// WinGet's settings file: the App Installer's own folder when it exists (the packaged WinGet that ships with Windows), otherwise the unpackaged location.
    /// <paramref name="localAppData"/> is replaceable in tests.
    /// </summary>
    public static string DefaultPath(string? localAppData = null)
    {
        var root = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var packaged = Path.Combine(root, "Packages", Packaged, "LocalState");
        return Directory.Exists(packaged) ? Path.Combine(packaged, "settings.json") : Path.Combine(root, "Microsoft", "WinGet", "Settings", "settings.json");
    }

    /// <summary>What the settings file says. A missing, unset, unreadable or unrecognised setting is <see cref="WingetDownloaderMode.Default"/>.</summary>
    public static WingetDownloaderMode ReadMode(string? settingsPath = null)
    {
        try
        {
            var path = settingsPath ?? DefaultPath();
            if (!File.Exists(path)) return WingetDownloaderMode.Default;
            using var document = JsonDocument.Parse(File.ReadAllText(path), Lenient);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("network", out var network) || network.ValueKind != JsonValueKind.Object
                || !network.TryGetProperty("downloader", out var value) || value.ValueKind != JsonValueKind.String) return WingetDownloaderMode.Default;
            return value.GetString()?.Trim().ToLowerInvariant() switch
            {
                "wininet" => WingetDownloaderMode.WinInet,
                "do" => WingetDownloaderMode.DeliveryOptimization,
                _ => WingetDownloaderMode.Default
            };
        }
        catch (Exception ex) when (IsFileProblem(ex)) { return WingetDownloaderMode.Default; }
    }

    /// <summary>
    /// Makes WinGet download with WinINet unless the person has chosen otherwise: a file that sets nothing (or does not exist) is changed, every other setting in it is kept, and an explicit
    /// <c>"do"</c> is respected. Returns whether WinINet is in use afterwards; never throws.
    /// </summary>
    public static bool EnsureFastDownloader(string? settingsPath = null) => Apply(settingsPath, "wininet", keepExplicitChoice: true);

    /// <summary>Sets the downloader to WinINet (<paramref name="useWinInet"/>) or to Delivery Optimization, keeping every other setting. Returns whether the file now holds that choice; never throws.</summary>
    public static bool SetDownloader(bool useWinInet, string? settingsPath = null) => Apply(settingsPath, useWinInet ? "wininet" : "do", keepExplicitChoice: false);

    private static bool Apply(string? settingsPath, string wanted, bool keepExplicitChoice)
    {
        try
        {
            var path = settingsPath ?? DefaultPath();
            var text = File.Exists(path) ? File.ReadAllText(path) : null;
            if (string.IsNullOrWhiteSpace(text))
            {
                // A new file is written exactly as WinGet's own documentation shows it.
                return Write(path, wanted == "wininet" ? NewFile : NewFile.Replace("wininet", wanted, StringComparison.Ordinal));
            }
            if (JsonNode.Parse(text, documentOptions: Lenient) is not JsonObject root) return false;
            JsonObject network;
            switch (root["network"])
            {
                case null: network = new JsonObject(); break;
                case JsonObject existing: network = existing; break;
                default: return false; // Something else lives there; it is not this app's to replace.
            }
            var current = network["downloader"] is JsonValue value && value.TryGetValue<string>(out var name) ? name.Trim().ToLowerInvariant() : "";
            if (current == wanted) return true;
            if (keepExplicitChoice && current is not ("" or "default")) return false;
            network["downloader"] = wanted;
            root["network"] = network;
            // The comment lines WinGet's default file starts with are kept; comments elsewhere cannot be carried through a rewrite.
            var header = string.Concat(text.Split('\n').TakeWhile(x => x.TrimStart().StartsWith("//", StringComparison.Ordinal)).Select(x => x.TrimEnd('\r') + "\n"));
            return Write(path, header + root.ToJsonString(Pretty) + "\n");
        }
        catch (Exception ex) when (IsFileProblem(ex)) { return false; }
    }

    /// <summary>Writes beside the target and then swaps it in, so WinGet never reads half a file.</summary>
    private static bool Write(string path, string text)
    {
        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder)) return false;
        var temporary = Path.Combine(folder, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            try { File.Delete(temporary); } catch (Exception cleanup) when (IsFileProblem(cleanup)) { }
            return false;
        }
    }

    private static bool IsFileProblem(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException;
}
