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
        var (version, homepage) = ManifestInfo(Path.Combine(current, "manifest.json"));
        if (version is null)
        {
            // `current` is a junction Scoop makes; without it the newest version folder is the installed one.
            var folder = Directory.EnumerateDirectories(directory).Where(x => !Path.GetFileName(x).Equals("current", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
            if (folder is null) return null;
            current = folder;
            (version, homepage) = ManifestInfo(Path.Combine(folder, "manifest.json"));
            version ??= Path.GetFileName(folder);
        }
        var held = false;
        try
        {
            using var install = JsonDocument.Parse(File.ReadAllText(Path.Combine(current, "install.json")));
            held = install.RootElement.TryGetProperty("hold", out var hold) && hold.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* No install record: not held. */ }
        return new(ManagerKind.Scoop, name, name, version, Global: global, Held: held, InstallLocation: current, UpdateUrl: homepage);
    }

    /// <summary>What a manifest says: its version and its <c>homepage</c> (kept only when it is a web address).</summary>
    internal static (string? Version, string? Homepage) ManifestInfo(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text ? text : null;
            var homepage = root.TryGetProperty("homepage", out var h) && h.ValueKind == JsonValueKind.String ? WebAddress.Http(h.GetString()) : null;
            return (version, homepage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return (null, null); }
    }

    private static string? ManifestVersion(string path) => ManifestInfo(path).Version;

    /// <summary>Scoop's own list (<c>scoop list</c>, when its files cannot be read) with each app's folder and homepage added from where Scoop keeps them.</summary>
    internal static IReadOnlyList<ManagedPackage> WithDetails(string root, string? globalRoot, IReadOnlyList<ManagedPackage> apps) =>
        apps.Select(app =>
        {
            var folder = app.Global ? globalRoot : root;
            if (folder is null || !PackageOutputParser.IsSafeId(app.Id)) return app;
            var current = Path.Combine(folder, "apps", app.Id, "current");
            if (!Directory.Exists(current)) return app;
            return app with { InstallLocation = app.InstallLocation ?? current, UpdateUrl = app.UpdateUrl ?? ManifestInfo(Path.Combine(current, "manifest.json")).Homepage };
        }).ToArray();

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
                result.Add(new(ManagerKind.Chocolatey, package.Id, package.Id, package.Version, Source: "chocolatey", InstallLocation: ProgramFolder(directory), Publisher: package.Publisher, UpdateUrl: package.Website));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return result;
    }

    /// <summary>The folder a package's program is in: its <c>tools</c> folder (or the package folder itself) when an executable is directly in it. A package that only holds a <c>.nupkg</c> has no folder worth opening.</summary>
    private static string? ProgramFolder(string packageFolder)
    {
        try
        {
            var tools = Path.Combine(packageFolder, "tools");
            if (Directory.Exists(tools) && Directory.EnumerateFiles(tools, "*.exe", SearchOption.TopDirectoryOnly).Any()) return tools;
            return Directory.EnumerateFiles(packageFolder, "*.exe", SearchOption.TopDirectoryOnly).Any() ? packageFolder : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What a package's nuspec says: its id and version, the project's web address (<c>projectUrl</c>, else the docs, the source, or the package source) and who made it.</summary>
    internal sealed record NuspecInfo(string Id, string Version, string? Website, string? Publisher);

    internal static NuspecInfo? ReadNuspec(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersFromEntities = 1024 });
            string? id = null, version = null, project = null, docs = null, source = null, packageSource = null, authors = null, owners = null;
            var more = reader.Read();
            while (more)
            {
                // The fields are children of <metadata> (depth 2). Reading an element's text moves past it, so the reader is already on the next node and must not be advanced again.
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == 2)
                {
                    switch (reader.LocalName)
                    {
                        case "id" when id is null: id = reader.ReadElementContentAsString().Trim(); continue;
                        case "version" when version is null: version = reader.ReadElementContentAsString().Trim(); continue;
                        case "projectUrl" when project is null: project = reader.ReadElementContentAsString().Trim(); continue;
                        case "docsUrl" when docs is null: docs = reader.ReadElementContentAsString().Trim(); continue;
                        case "projectSourceUrl" when source is null: source = reader.ReadElementContentAsString().Trim(); continue;
                        case "packageSourceUrl" when packageSource is null: packageSource = reader.ReadElementContentAsString().Trim(); continue;
                        case "authors" when authors is null: authors = reader.ReadElementContentAsString().Trim(); continue;
                        case "owners" when owners is null: owners = reader.ReadElementContentAsString().Trim(); continue;
                    }
                }
                more = reader.Read();
            }
            if (id is not { Length: > 0 } || version is not { Length: > 0 } || !PackageOutputParser.IsSafeId(id)) return null;
            var website = new[] { project, docs, source, packageSource }.Select(WebAddress.Http).FirstOrDefault(x => x is not null);
            var publisher = authors is { Length: > 0 } ? authors : owners is { Length: > 0 } ? owners : null;
            return new(id, version, website, publisher);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) { return null; }
    }
}

/// <summary>Web addresses read from files and registries: only an absolute http or https one is ever kept, because the page opens it.</summary>
internal static class WebAddress
{
    public static string? Http(string? text) =>
        text is { Length: > 0 } && Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.OriginalString : null;
}
