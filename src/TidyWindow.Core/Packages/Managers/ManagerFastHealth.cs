using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>The Store packages Windows has registered for this account, read from the registry (a few milliseconds) rather than through the Store's package manager (about 200).</summary>
public static class WindowsPackageRegistry
{
    private const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    /// <summary>Every registered package's full name and the folder it is installed in, for those whose folder exists on disk. Empty when the registry cannot be read.</summary>
    public static IReadOnlyList<(string FullName, string Folder)> Enumerate()
    {
        if (!OperatingSystem.IsWindows()) return [];
        try { return EnumerateWindows(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { return []; }
    }

    [SupportedOSPlatform("windows")]
    private static List<(string, string)> EnumerateWindows()
    {
        var result = new List<(string, string)>();
        using var packages = Registry.CurrentUser.OpenSubKey(Packages);
        if (packages is null) return result;
        foreach (var name in packages.GetSubKeyNames())
        {
            using var package = packages.OpenSubKey(name);
            if (package?.GetValue("PackageRootFolder") is string { Length: > 0 } folder && Path.IsPathFullyQualified(folder) && Directory.Exists(folder)) result.Add((name, folder));
        }
        return result;
    }

    /// <summary>WinGet's package index (<c>Public\index.db</c> in the Microsoft.Winget.Source package), found without the Store's package manager. Null when it is not there.</summary>
    public static string? WingetIndex()
    {
        foreach (var (name, folder) in Enumerate())
        {
            if (!name.StartsWith("Microsoft.Winget.Source_", StringComparison.OrdinalIgnoreCase)) continue;
            var index = Path.Combine(folder, "Public", "index.db");
            if (File.Exists(index)) return index;
        }
        return null;
    }
}

/// <summary>
/// The package managers' health check without starting a single process, for a manager whose files on this PC can be seen and judged: WinGet's package, version and databases, Chocolatey's
/// folder and configuration, Scoop's script and checkout. A check starts WinGet, Chocolatey and PowerShell six times, and takes a second and a half; this takes a millisecond or two.
/// It only ever answers "ready". Anything doubtful (a group policy, a file that is missing or does not parse, a custom WinGet source, a path that is not the manager's real one) returns
/// <c>null</c> so that the caller asks the manager itself, which is what finds and classifies a broken installation.
/// </summary>
public sealed partial class ManagerFastHealth(string? versionCachePath = null)
{
    private sealed record VersionCacheFile(Dictionary<string, string>? Versions);

    private readonly Lock gate = new();
    private Dictionary<string, string>? versions;

    /// <summary>Reads one value of a group policy key, by full key path (<c>HKLM\SOFTWARE\…</c>) and name. Null when it is not set. Replaceable in tests.</summary>
    internal Func<string, string, object?> Policy { get; init; } = ReadPolicy;
    /// <summary>Whether a group policy key exists. Replaceable in tests.</summary>
    internal Func<string, bool> PolicyKeyExists { get; init; } = PolicyKey;
    /// <summary>The folder of the App Installer package, whose name carries the package's full name. Replaceable in tests.</summary>
    internal Func<string?> WingetPackageFolder { get; init; } = DefaultWingetPackageFolder;
    /// <summary>The path of WinGet's package index. Replaceable in tests.</summary>
    internal Func<string?> WingetIndex { get; init; } = WindowsPackageRegistry.WingetIndex;
    /// <summary>The folder WinGet keeps its installed-package database in (inside the App Installer package's local state). Replaceable in tests.</summary>
    internal string? WingetState { get; init; } = DefaultWingetState();
    /// <summary>Scoop's settings file, which names the branch it follows. Replaceable in tests.</summary>
    internal string? ScoopConfig { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "scoop", "config.json");

    /// <summary>The check for this PC: version answers kept in <paramref name="cacheFile"/> when given.</summary>
    public static ManagerFastHealth ForThisPc(string? cacheFile = null) => new(cacheFile);

    private static string? DefaultWingetPackageFolder()
    {
        var executable = OperatingSystem.IsWindows() ? ElevatedProgram.Winget() : null;
        return executable is null ? null : Path.GetDirectoryName(executable);
    }

    private static string? DefaultWingetState() =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } local
            ? Path.Combine(local, "Packages", "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", "LocalState") : null;

    private static object? ReadPolicy(string key, string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return ReadPolicyWindows(key, name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static object? ReadPolicyWindows(string key, string name)
    {
        using var hive = Open(key, out var sub);
        using var opened = hive?.OpenSubKey(sub);
        return opened?.GetValue(name);
    }

    private static bool PolicyKey(string key)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return PolicyKeyWindows(key); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { return true; }
    }

    [SupportedOSPlatform("windows")]
    private static bool PolicyKeyWindows(string key)
    {
        using var hive = Open(key, out var sub);
        using var opened = hive?.OpenSubKey(sub);
        return opened is not null;
    }

    [SupportedOSPlatform("windows")]
    private static RegistryKey? Open(string key, out string sub)
    {
        var split = key.IndexOf('\\');
        sub = key[(split + 1)..];
        var root = key[..split];
        return root.Equals("HKLM", StringComparison.OrdinalIgnoreCase) ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default)
            : root.Equals("HKCU", StringComparison.OrdinalIgnoreCase) ? RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default) : null;
    }

    private static bool Zero(object? value) => value is int number ? number == 0 : value is string text && text.Trim() == "0";

    /// <summary>The manager's status and installed list when its files prove it ready, or null when the manager itself has to be asked.</summary>
    /// <param name="status">The status so far: the manager's definition and path, Ready.</param>
    /// <param name="wingetVersion">Asks WinGet for its version text (<c>winget --version</c>), used once per WinGet package and then remembered. Null text means it could not.</param>
    public async Task<(ManagerStatus Status, InventoryResult? Installed)?> TryAsync(ManagerKind kind, string path, ManagerStatus status, Func<CancellationToken, Task<string?>> wingetVersion, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
        try
        {
            return kind switch
            {
                ManagerKind.Winget => await WingetAsync(path, status, wingetVersion, token).ConfigureAwait(false),
                ManagerKind.Chocolatey => Chocolatey(path, status),
                _ => Scoop(path, status)
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or System.Security.SecurityException or ArgumentException or InvalidOperationException) { return null; }
    }

    // ── WinGet ─────────────────────────────────────────────────────────────────────────────────────────

    private async Task<(ManagerStatus, InventoryResult?)?> WingetAsync(string path, ManagerStatus status, Func<CancellationToken, Task<string?>> wingetVersion, CancellationToken token)
    {
        var folder = WingetPackageFolder();
        if (folder is null || !File.Exists(Path.Combine(folder, "winget.exe"))) return null;
        // Only WinGet itself: its own alias or its package's executable, never some other file passed under the name.
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        var full = Path.GetFullPath(path);
        if (!full.Equals(Path.GetFullPath(alias), StringComparison.OrdinalIgnoreCase) && !full.Equals(Path.GetFullPath(Path.Combine(folder, "winget.exe")), StringComparison.OrdinalIgnoreCase)) return null;
        if (WingetRestricted()) return null;
        var index = WingetIndex();
        if (index is null) return null;
        using (var catalog = WingetCatalogIndex.Open(index)) { if (!catalog.IsAvailable) return null; }
        if (WingetState is { } state && !InstalledDatabaseReadable(Path.Combine(state, "Microsoft.Winget.Source_8wekyb3d8bbwe", "installed.db"))) return null;

        // The package's full name changes with every WinGet update; the executable's size and time also catch a file replaced or damaged in place, which is then asked once more.
        var executable = new FileInfo(Path.Combine(folder, "winget.exe"));
        var packageName = $"{Path.GetFileName(folder.TrimEnd('\\', '/'))}|{executable.Length}|{executable.LastWriteTimeUtc.Ticks}";
        var known = Cached(packageName);
        if (known is null)
        {
            // The first look at this WinGet package asks it once; every later look, until it is updated, asks nothing.
            known = await wingetVersion(token).ConfigureAwait(false) is { } text ? VersionPattern().Match(PackageOutputParser.Clean(text)).Value : "";
            if (known.Length == 0) return null;
            Remember(packageName, known);
        }
        return (status with { Version = known, Detail = "Executable and installed-package inventory verified. Sources are checked when used." }, null);
    }

    private bool WingetRestricted()
    {
        const string Key = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\AppInstaller";
        if (Zero(Policy(Key, "EnableAppInstaller")) || Zero(Policy(Key, "EnableWinGet")) || Zero(Policy(Key, "EnableWindowsPackageManagerCommandLineInterfaces"))) return true;
        // A source an administrator added or restricted: only WinGet itself says whether it works.
        return PolicyKeyExists(Key + @"\AdditionalSources") || PolicyKeyExists(Key + @"\AllowedSources");
    }

    private static bool InstalledDatabaseReadable(string installed)
    {
        // A PC that never installed anything with WinGet has no installed-package database, which is not a fault.
        if (!File.Exists(installed)) return true;
        using var db = SqliteDb.OpenReadOnly(installed);
        return db?.Query("SELECT COUNT(*) FROM manifest") is { Count: 1 };
    }

    private string? Cached(string packageName)
    {
        lock (gate)
        {
            versions ??= DiskCache.Restore(DiskCache.Load<VersionCacheFile>(versionCachePath)?.Versions);
            return versions.TryGetValue(packageName, out var known) && known.Length > 0 ? known : null;
        }
    }

    private void Remember(string packageName, string version)
    {
        lock (gate)
        {
            versions ??= new(StringComparer.OrdinalIgnoreCase);
            // Only the current package is worth keeping: an older one is gone from the PC.
            versions.Clear();
            versions[packageName] = version;
            DiskCache.Save(versionCachePath, new VersionCacheFile(versions));
        }
    }

    // ── Chocolatey ─────────────────────────────────────────────────────────────────────────────────────

    private static (ManagerStatus, InventoryResult?)? Chocolatey(string path, ManagerStatus status)
    {
        var root = ChocolateyDisk.RootFor(path);
        if (root is null) return null;
        // bin\choco.exe is a shim with a version of its own; Chocolatey's own executable is the one in its folder.
        var own = Path.Combine(root, "choco.exe");
        if (!File.Exists(own)) return null;
        var number = VersionPattern().Match(FileVersionInfo.GetVersionInfo(own).ProductVersion ?? "").Value;
        if (number.Length == 0) return null;
        var configuration = Path.Combine(root, "config", "chocolatey.config");
        if (!ChocolateyConfigurationParses(configuration)) return null;
        if (ChocolateyDisk.ReadInstalled(root) is not { } installed) return null;
        var apps = installed.Select(x => new InstalledApp(ManagerKind.Chocolatey, x.Id, x.Name, x.Version, x.Source)).ToArray();
        return (status with { Version = number, Detail = "Executable and installed-package inventory verified. Sources are checked when used." }, new InventoryResult(ManagerKind.Chocolatey, apps));
    }

    internal static bool ChocolateyConfigurationParses(string configuration)
    {
        try
        {
            using var stream = File.OpenRead(configuration);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 1024 });
            // The whole file is read: a configuration cut off half way is damaged, whatever its first element says.
            string? root = null;
            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element) root ??= reader.LocalName;
            return root?.Equals("chocolatey", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) { return false; }
    }

    // ── Scoop ──────────────────────────────────────────────────────────────────────────────────────────

    private (ManagerStatus, InventoryResult?)? Scoop(string path, ManagerStatus status)
    {
        // Scoop's own script, in its folder (…\shims\scoop.ps1 or …\apps\scoop\current\bin\scoop.ps1).
        var root = ScoopDisk.RootFor(path);
        if (root is null && Path.GetDirectoryName(path) is { } bin && Path.GetFileName(bin).Equals("bin", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(bin) is { } current && Path.GetFileName(current).Equals("current", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(Path.GetDirectoryName(current)) is { } scoopApps && Path.GetFileName(scoopApps).Equals("apps", StringComparison.OrdinalIgnoreCase)) root = Path.GetDirectoryName(scoopApps);
        if (root is null || new FileInfo(path).Length == 0) return null;
        if (PowerShellScriptsBlocked()) return null;
        // On another branch Scoop reports a commit rather than a release: only Scoop itself says which.
        if (FollowsAnotherBranch()) return null;
        var number = ScoopChangelogVersion(Path.Combine(root, "apps", "scoop", "current", "CHANGELOG.md"));
        if (number is null) return null;
        if (ScoopDisk.ReadInstalled(root, ScoopDisk.GlobalRoot()) is not { } installed) return null;
        var apps = installed.Select(x => new InstalledApp(ManagerKind.Scoop, x.Id, x.Name, x.Version, x.Source)).ToArray();
        return (status with { Version = number, Detail = "Executable and installed-package inventory verified. Sources are checked when used." }, new InventoryResult(ManagerKind.Scoop, apps));
    }

    private bool PowerShellScriptsBlocked()
    {
        foreach (var hive in new[] { "HKLM", "HKCU" })
        {
            var key = hive + @"\SOFTWARE\Policies\Microsoft\Windows\PowerShell";
            if (Zero(Policy(key, "EnableScripts"))) return true;
            if (Policy(key, "ExecutionPolicy") is string { Length: > 0 } policy && policy.Trim() is "Restricted" or "AllSigned") return true;
        }
        return false;
    }

    private bool FollowsAnotherBranch()
    {
        if (ScoopConfig is null || !File.Exists(ScoopConfig)) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ScoopConfig));
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name.Equals("SCOOP_BRANCH", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.Equals(property.Value.GetString(), "master", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { return true; }
    }

    /// <summary>The release Scoop's changelog opens with (<c>## [v0.6.0](…) - 2026-09-30</c>), which is the version <c>scoop --version</c> prints on the default branch.</summary>
    internal static string? ScoopChangelogVersion(string changelog)
    {
        if (!File.Exists(changelog)) return null;
        foreach (var line in File.ReadLines(changelog).Take(200))
            if (ChangelogHeading().Match(line) is { Success: true } match) return match.Groups[1].Value;
        return null;
    }

    [GeneratedRegex(@"^\s*##\s*\[(v\d+(?:\.\d+)+)\]")]
    private static partial Regex ChangelogHeading();

    [GeneratedRegex(@"v?\d+\.\d+(?:\.[\w.-]+)*")]
    private static partial Regex VersionPattern();
}
