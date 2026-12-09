using System.Text.Json;
using System.Xml;

namespace TidyWindow.Next.Core;

/// <summary>
/// Scoop's installed apps and their updates, read from its own files instead of by starting PowerShell and Scoop (a second or more): each app has an <c>install.json</c> (its bucket and
/// whether it is held) and a <c>manifest.json</c> (its version) under <c>apps\&lt;name&gt;\current</c>, and each bucket keeps the latest manifest of every app. This also works where
/// PowerShell's execution policy would refuse Scoop's scripts. Every method returns null when the files are not there or cannot be read, and the caller asks Scoop's command line.
/// </summary>
public static class ScoopDisk
{
    /// <summary>All-users Scoop apps live here unless <c>SCOOP_GLOBAL</c> says otherwise.</summary>
    public static string GlobalRoot() => Environment.GetEnvironmentVariable("SCOOP_GLOBAL") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "scoop");

    /// <summary>Scoop's folder from where its executable is (the <c>shims</c> folder sits inside it). Null when that cannot be told, and Scoop is then asked.</summary>
    public static string? RootFor(string? executable) =>
        Path.GetDirectoryName(executable) is { } shims && Path.GetFileName(shims).Equals("shims", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(shims) is { } root
        && Directory.Exists(Path.Combine(root, "apps")) ? root : null;

    /// <summary>The installed apps of <paramref name="root"/> (and of <paramref name="globalRoot"/> as all-users apps), or null when there is no readable <c>apps</c> folder at all.</summary>
    public static IReadOnlyList<ManagedPackage>? ReadInstalled(string root, string? globalRoot = null)
    {
        var result = new List<ManagedPackage>();
        var readable = false;
        foreach (var (folder, global) in new[] { (root, false), (globalRoot, true) })
        {
            if (folder is null) continue;
            var apps = Path.Combine(folder, "apps");
            if (!Directory.Exists(apps)) continue;
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(apps))
                {
                    var name = Path.GetFileName(directory);
                    // Scoop keeps itself in apps\scoop; it is not one of the apps `scoop list` shows.
                    if (name.Equals("scoop", StringComparison.OrdinalIgnoreCase) || !PackageOutputParser.IsSafeId(name)) continue;
                    if (ReadApp(directory, name, global) is { } app) result.Add(app);
                }
                readable = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { if (!global) return null; }
        }
        return readable ? result : null;
    }

    private static ManagedPackage? ReadApp(string directory, string name, bool global)
    {
        var current = Path.Combine(directory, "current");
        var version = ManifestVersion(Path.Combine(current, "manifest.json"));
        if (version is null)
        {
            // `current` is a junction Scoop makes; without it the newest version folder is the installed one.
            var folder = Directory.EnumerateDirectories(directory).Where(x => !Path.GetFileName(x).Equals("current", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
            if (folder is null) return null;
            current = folder;
            version = ManifestVersion(Path.Combine(folder, "manifest.json")) ?? Path.GetFileName(folder);
        }
        var held = false;
        try
        {
            using var install = JsonDocument.Parse(File.ReadAllText(Path.Combine(current, "install.json")));
            held = install.RootElement.TryGetProperty("hold", out var hold) && hold.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* No install record: not held. */ }
        return new(ManagerKind.Scoop, name, name, version, Global: global, Held: held);
    }

    private static string? ManifestVersion(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String && version.GetString() is { Length: > 0 } text ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// <paramref name="installed"/> with the update each one has, judged from the buckets on disk (what <c>scoop status --local</c> also uses). An app installed from a URL or a file has no
    /// bucket and is left alone. A version that cannot be compared as numbers counts as an update only when it is different.
    /// </summary>
    public static IReadOnlyList<ManagedPackage> WithUpdates(string root, string? globalRoot, IReadOnlyList<ManagedPackage> installed)
    {
        return installed.Select(app =>
        {
            var folder = app.Global ? globalRoot : root;
            if (folder is null || BucketOf(folder, app.Id) is not { } bucket) return app;
            foreach (var manifest in new[] { Path.Combine(root, "buckets", bucket, "bucket", app.Id + ".json"), Path.Combine(root, "buckets", bucket, app.Id + ".json") })
            {
                if (!File.Exists(manifest) || ManifestVersion(manifest) is not { } latest) continue;
                return IsUpdate(app.Version, latest) ? app with { AvailableVersion = latest } : app;
            }
            return app;
        }).ToArray();
    }

    /// <summary>The bucket an installed app came from (<c>main</c>), or null when it was installed from a URL or a file.</summary>
    internal static string? BucketOf(string folder, string name)
    {
        try
        {
            using var install = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "apps", name, "current", "install.json")));
            return install.RootElement.TryGetProperty("bucket", out var bucket) && bucket.ValueKind == JsonValueKind.String && bucket.GetString() is { Length: > 0 } text
                && !text.Contains("..") && text.IndexOfAny(['\\', '/', ':']) < 0 ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static bool IsUpdate(string installed, string latest)
    {
        if (installed.Equals(latest, StringComparison.OrdinalIgnoreCase) || latest.Equals("nightly", StringComparison.OrdinalIgnoreCase) || latest.Equals("latest", StringComparison.OrdinalIgnoreCase)) return false;
        return PackageVersionComparer.Compare(installed, latest) is { } order ? order < 0 : true;
    }
}

/// <summary>
/// Chocolatey's installed packages, read from <c>lib\&lt;package&gt;\&lt;package&gt;.nuspec</c> (about 10 ms) instead of starting <c>choco list</c>, so the list can be shown at once
/// while <c>choco outdated</c> runs for the updates. Null when <c>lib</c> cannot be read, and the caller then asks <c>choco list</c>.
/// </summary>
public static class ChocolateyDisk
{
    public static string? Root() => Environment.GetEnvironmentVariable("ChocolateyInstall") is { Length: > 0 } custom && Directory.Exists(Path.Combine(custom, "lib")) ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey") is var common && Directory.Exists(Path.Combine(common, "lib")) ? common : null;

    /// <summary>Chocolatey's folder from where its executable is: the one holding the <c>bin</c> folder the executable is in. Null when that cannot be told.</summary>
    public static string? RootFor(string? executable) =>
        Path.GetDirectoryName(executable) is { } bin && Path.GetFileName(bin).Equals("bin", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(bin) is { } root
        && Directory.Exists(Path.Combine(root, "lib")) ? root : null;

    public static IReadOnlyList<ManagedPackage>? ReadInstalled(string root)
    {
        var lib = Path.Combine(root, "lib");
        if (!Directory.Exists(lib)) return null;
        var result = new List<ManagedPackage>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(lib))
            {
                var nuspec = Directory.EnumerateFiles(directory, "*.nuspec", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (nuspec is null || ReadNuspec(nuspec) is not { } package) continue;
                result.Add(new(ManagerKind.Chocolatey, package.Id, package.Id, package.Version, Source: "chocolatey"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return result;
    }

    internal static (string Id, string Version)? ReadNuspec(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersFromEntities = 1024 });
            string? id = null, version = null;
            var more = reader.Read();
            while (more && (id is null || version is null))
            {
                // Reading an element's text moves past it, so the reader is already on the next node and must not be advanced again.
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "id" && id is null) { id = reader.ReadElementContentAsString().Trim(); continue; }
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "version" && version is null) { version = reader.ReadElementContentAsString().Trim(); continue; }
                more = reader.Read();
            }
            return id is { Length: > 0 } && version is { Length: > 0 } && PackageOutputParser.IsSafeId(id) ? (id, version) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) { return null; }
    }
}
