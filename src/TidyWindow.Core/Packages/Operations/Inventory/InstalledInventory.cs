using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>One program Windows lists, or one a package manager reported. The fields after <paramref name="Copies"/> are only known for programs read from Windows' own uninstall list.</summary>
/// <param name="ArpId">The id WinGet gives a program it did not install: <c>ARP\Machine\X64\{key}</c>.</param>
public sealed record InstalledApp(ManagerKind? Manager, string? Id, string Name, string Version, string Source = "", IReadOnlyList<InstalledCopy>? Copies = null,
    string? Publisher = null, string? InstallLocation = null, string? UninstallString = null, string? QuietUninstallString = null, string? DisplayIcon = null,
    string? UpdateUrl = null, bool WindowsInstaller = false, string? ProductCode = null, string? UpgradeCode = null, long EstimatedSizeKb = 0, string? ArpId = null,
    string? CatalogId = null, string? StoreProductId = null, string? PackageFamilyName = null, DateOnly? InstalledOn = null);
public sealed record CoverageReport(int Total, int Listed, IReadOnlyList<string> Missing)
{
    public double Percent => Total == 0 ? 100 : 100.0 * Listed / Total;
}
public sealed record InventoryResult(ManagerKind Manager, IReadOnlyList<InstalledApp> Apps, string? Error = null);

public sealed partial class InstalledInventory
{
    private readonly Dictionary<string, InstalledApp> identities;
    private readonly Dictionary<string, InstalledApp> names;
    private readonly Dictionary<string, InstalledApp> aliases;
    public IReadOnlyList<string> Errors { get; }

    public InstalledInventory(IEnumerable<InstalledApp> apps, IEnumerable<string>? errors = null)
    {
        var records = apps.ToArray();
        identities = records.Where(x => x.Manager is not null && x.Id is not null)
            .DistinctBy(x => Identity(x.Manager!.Value, x.Id!)).ToDictionary(x => Identity(x.Manager!.Value, x.Id!));
        names = records.Where(x => NameKey(x.Name).Length > 0).DistinctBy(x => NameKey(x.Name)).ToDictionary(x => NameKey(x.Name));
        // A program WinGet's catalog was proven to know (Chrome installed by hand is Google.Chrome), a Store product id and a package family name are exact identities too.
        aliases = new(StringComparer.OrdinalIgnoreCase);
        foreach (var app in records)
            foreach (var alias in new[] { app.CatalogId, app.StoreProductId, app.PackageFamilyName })
                if (!string.IsNullOrWhiteSpace(alias)) aliases.TryAdd(alias.Trim(), app);
        Errors = errors?.ToArray() ?? [];
    }

    public InstalledApp? Find(Package package)
    {
        if (identities.TryGetValue(Identity(package.Manager, package.Id), out var exact)) return exact;
        // Only WinGet's own catalog and the Store are asked about by those ids; another manager's package of the same id is not the same program.
        if (package.Manager == ManagerKind.Winget && aliases.TryGetValue(package.Id, out var alias)) return alias;
        // Cross-source detection uses an exact normalized display name, never fuzzy similarity:
        // e.g. Google Chrome/googlechrome match; Git/GitHub and stable/preview stay distinct.
        return names.GetValueOrDefault(NameKey(package.Name));
    }

    /// <summary>What Windows reports as installed, with no package manager identities.</summary>
    public static InstalledInventory ReadWindows()
    {
        if (!OperatingSystem.IsWindows()) return new([]);
        var (apps, errors) = WindowsInstalledApps.Read();
        return new(apps, errors);
    }

    /// <summary>How much of what Windows lists in Settings > Installed apps is also in <paramref name="listed"/>, matched by display name.</summary>
    public static CoverageReport Coverage(IEnumerable<InstalledApp> windows, IEnumerable<string> listed)
    {
        var keys = listed.Select(NameKey).Where(x => x.Length > 0).ToHashSet();
        var missing = new List<string>();
        var total = 0;
        foreach (var name in windows.Select(x => x.Name).DistinctBy(NameKey))
        {
            var key = NameKey(name);
            if (key.Length == 0) continue;
            total++;
            // "Visual Studio Code (User)" is the same program as "Visual Studio Code" installed for one user.
            if (!keys.Contains(key) && !keys.Any(x => x.Length >= 6 && key.StartsWith(x, StringComparison.Ordinal))) missing.Add(name);
        }
        return new(total, total - missing.Count, missing);
    }

    /// <summary>The programs Windows shows in Settings > Installed apps, for checking another list against.</summary>
    public static IReadOnlyList<InstalledApp> ReadListedByWindows() => OperatingSystem.IsWindows() ? WindowsInstalledApps.Read(listedByWindows: true).Apps : [];

    private static string Identity(ManagerKind manager, string id) => $"{manager}:{id.ToUpperInvariant()}";
    // Registry entries often add a generic trailing word the package name lacks ("MSYS2" vs "MSYS2 Installer").
    // Dropping only that word keeps the comparison exact: "Git" still does not match "GitHub".
    public static string NameKey(string name) => string.Concat(TrimGenericSuffix(name).Normalize(NormalizationForm.FormKC)
        .EnumerateRunes().Where(x => Rune.IsLetterOrDigit(x) || x.Value is '+' or '#').Select(x => Rune.ToUpperInvariant(x).ToString()));
    private static string TrimGenericSuffix(string name)
    {
        for (var i = 0; i < 2; i++)
        {
            var trimmed = GenericSuffix().Replace(name, "");
            if (trimmed == name) break;
            name = trimmed;
        }
        return name;
    }
    [GeneratedRegex(@"(?<=\S)[\s\-_]+(?:installer|setup)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericSuffix();
}

internal static partial class WindowsInstalledApps
{
    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$")]
    private static partial Regex Guid();
    [GeneratedRegex(@"^(?:Security Update|Update|Hotfix|Cumulative Update)\b.*\bKB\d{6,8}\b", RegexOptions.IgnoreCase)]
    private static partial Regex UpdateName();

    /// <param name="listedByWindows">Only what Windows shows in Settings: no hidden system components and no updates of other products.</param>
    /// <param name="upgradeCodes">Also read each Windows Installer program's upgrade code (a second registry pass), which ties it to WinGet's catalog when its product code changed.</param>
    [SupportedOSPlatform("windows")]
    /// <param name="metadata">What earlier runs learned about program files and Windows Installer products, so a file's version details are read from disk once and not on every launch. Null reads everything afresh.</param>
    public static (IReadOnlyList<InstalledApp> Apps, IReadOnlyList<string> Errors) Read(bool listedByWindows = false, bool upgradeCodes = false, LocalMetadataCache? metadata = null)
    {
        var apps = new List<InstalledApp>();
        // Programs that register no version are looked up in their own files after the list is read, all at once.
        var versionLookups = new List<(int Index, string? Icon, string? Location, string Name)>();
        var errors = new List<string>();
        // The Windows Installer's upgrade codes are a separate part of the registry: they are read while the program list is.
        var upgradesRead = upgradeCodes ? Task.Run(ReadUpgradeCodes) : null;
        // The current user's uninstall list is one list: Windows does not split it into a 64-bit and a 32-bit copy, so the 32-bit view of it shows the same entries again.
        var userSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hidden = new Dictionary<string, (string? InstallLocation, string? UpdateUrl)>(StringComparer.OrdinalIgnoreCase);
        var bundles = new List<(int Index, string BundleKey)>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in Environment.Is64BitOperatingSystem ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : new[] { RegistryView.Registry32 })
        {
            var scope = hive == RegistryHive.LocalMachine ? "Machine" : "User";
            // The native view is the machine's own architecture; the 32-bit view is where 32-bit installers write.
            var arch = view == RegistryView.Registry32 ? "X86" : System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "ARM64" : "X64";
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var key in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var app = uninstall.OpenSubKey(key);
                        if (app?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name)) continue;
                        // The hidden MSI entries are only read for what a bundle can inherit; they are never listed here unless Windows lists them.
                        if (Guid().IsMatch(key) && app.GetValue("SystemComponent")?.ToString() == "1")
                            hidden[key] = (Text("InstallLocation"), new[] { Text("URLUpdateInfo"), Text("URLInfoAbout"), Text("HelpLink") }.Select(WebAddress.Http).FirstOrDefault(x => x is not null));
                        if (listedByWindows && (!ListedByWindows(app) || UpdateName().IsMatch(name))) continue;
                        if (hive == RegistryHive.CurrentUser)
                        {
                            var identity = key + "\u0001" + name;
                            if (view == RegistryView.Registry32 && userSeen.Contains(identity)) continue;
                            userSeen.Add(identity);
                        }
                        string? Text(string value) => app.GetValue(value) as string is { Length: > 0 } s ? Environment.ExpandEnvironmentVariables(s.Trim()) : null;
                        var windowsInstaller = app.GetValue("WindowsInstaller")?.ToString() == "1";
                        var productCode = Guid().IsMatch(key) ? key : null;
                        var icon = Text("DisplayIcon");
                        var location = LocationOf(Text("InstallLocation"), icon, quietUninstall: Text("QuietUninstallString"), uninstall: Text("UninstallString"));
                        var version = Text("DisplayVersion") ?? "";
                        // A program that registers no version still has one in its own file: better than "Unknown", and it is what an update check needs.
                        if (version.Length == 0) versionLookups.Add((apps.Count, icon, location, name));
                        var update = new[] { Text("URLUpdateInfo"), Text("URLInfoAbout"), Text("HelpLink") }.Select(WebAddress.Http).FirstOrDefault(x => x is not null);
                        // A WiX bundle (Burn) keeps its setup in the Package Cache and installs its parts as hidden MSI entries: the parts are asked for what the bundle's entry lacks.
                        var bundleKey = Text("BundleProviderKey") ?? (Text("BundleCachePath") is not null && Guid().IsMatch(key) ? key : null);
                        if (bundleKey is not null) bundles.Add((apps.Count, bundleKey));
                        long size = 0;
                        if (app.GetValue("EstimatedSize") is int kb and > 0) size = kb;
                        apps.Add(new(null, null, name, version, Publisher: Text("Publisher"), InstallLocation: location, UninstallString: Text("UninstallString"),
                            QuietUninstallString: Text("QuietUninstallString"), DisplayIcon: icon, UpdateUrl: update, WindowsInstaller: windowsInstaller,
                            ProductCode: productCode, EstimatedSizeKb: size, ArpId: $@"ARP\{scope}\{arch}\{key}", InstalledOn: ReadDate(Text("InstallDate"))));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                    { errors.Add("Some Windows app entries could not be read."); }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            { errors.Add("Windows installed-app information could not be fully read."); }
        }
        // A program that registered no folder may still be a Windows Installer package: its own records know where its files went. Only those are asked.
        if (upgradesRead is not null)
        {
            var upgrades = upgradesRead.Result;
            for (var i = 0; i < apps.Count; i++)
                if (apps[i].ProductCode is { } code && upgrades.TryGetValue(code.ToUpperInvariant(), out var upgrade)) apps[i] = apps[i] with { UpgradeCode = upgrade };
        }
        ResolveVersions(apps, versionLookups, metadata);
        var children = InheritFromBundleChildren(apps, bundles, hidden, ReadBundleChildren);
        if (metadata is null) ResolveMsiLocations(apps, children, MsiInstallLocator.Find);
        else ResolveMsiLocations(apps, children, (code, name, version) => metadata.MsiLocation(code, version, () => MsiInstallLocator.Find(code, name)));
        metadata?.Save();
        return (apps, errors.Distinct().ToArray());
    }

    /// <summary>
    /// A WiX bundle's entry names no folder or website of its own (its setup is in the Package Cache): what its hidden MSI parts registered is used instead, and their product codes are kept
    /// so the Windows Installer can still be asked. <paramref name="readChildren"/> maps bundle keys to the product codes of the packages the bundle installed, and is only called when a bundle lacks something.
    /// </summary>
    /// <returns>For each bundle's entry (by position in <paramref name="apps"/>), its parts' product codes.</returns>
    internal static Dictionary<int, List<string>> InheritFromBundleChildren(List<InstalledApp> apps, IReadOnlyList<(int Index, string BundleKey)> bundles,
        IReadOnlyDictionary<string, (string? InstallLocation, string? UpdateUrl)> hidden, Func<IReadOnlyCollection<string>, IReadOnlyDictionary<string, List<string>>> readChildren)
    {
        var result = new Dictionary<int, List<string>>();
        var needy = bundles.Where(x => apps[x.Index].InstallLocation is null || apps[x.Index].UpdateUrl is null).ToList();
        if (needy.Count == 0) return result;
        var map = readChildren(needy.Select(x => x.BundleKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        foreach (var (index, bundleKey) in needy)
        {
            if (!map.TryGetValue(bundleKey, out var codes) || codes.Count == 0) continue;
            var app = apps[index];
            var location = app.InstallLocation;
            var url = app.UpdateUrl;
            foreach (var code in codes)
            {
                if (!hidden.TryGetValue(code, out var child)) continue;
                if (location is null && LocationOf(child.InstallLocation, null) is { } folder) location = folder;
                url ??= child.UpdateUrl;
            }
            apps[index] = app with { InstallLocation = location, UpdateUrl = url };
            result[index] = codes;
        }
        return result;
    }

    /// <summary>The programs that registered no version are given the one in their own files, looked up side by side.</summary>
    private static void ResolveVersions(List<InstalledApp> apps, IReadOnlyList<(int Index, string? Icon, string? Location, string Name)> lookups, LocalMetadataCache? metadata)
    {
        if (lookups.Count == 0) return;
        var found = new string?[lookups.Count];
        Func<string, string?>? versionOf = metadata is null ? null : metadata.VersionOf;
        try { Parallel.For(0, lookups.Count, i => found[i] = VersionFromFiles(lookups[i].Icon, lookups[i].Location, lookups[i].Name, versionOf)); }
        catch (AggregateException) { /* A lookup that fails leaves that program without a version, as before. */ }
        for (var i = 0; i < lookups.Count; i++)
            if (found[i] is { Length: > 0 } version) apps[lookups[i].Index] = apps[lookups[i].Index] with { Version = version };
    }

    /// <summary>The Windows Installer packages (and a bundle's parts) of entries that still have no folder are asked where their files went.</summary>
    /// <param name="locate">Product code and display name to a folder. Replaceable in tests.</param>
    internal static void ResolveMsiLocations(List<InstalledApp> apps, IReadOnlyDictionary<int, List<string>> children, Func<string, string, string?> locate) =>
        ResolveMsiLocations(apps, children, (code, name, _) => locate(code, name));

    /// <param name="locate">Product code, display name and display version to a folder.</param>
    internal static void ResolveMsiLocations(List<InstalledApp> apps, IReadOnlyDictionary<int, List<string>> children, Func<string, string, string, string?> locate)
    {
        for (var i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            if (app.InstallLocation is not null) continue;
            var codes = new List<string>();
            if (app.WindowsInstaller && app.ProductCode is { Length: > 0 } own) codes.Add(own);
            if (children.TryGetValue(i, out var parts)) codes.AddRange(parts);
            foreach (var code in codes)
            {
                if (locate(code, app.Name, app.Version) is not { } folder) continue;
                apps[i] = app with { InstallLocation = folder };
                break;
            }
        }
    }

    /// <summary>For each bundle key, the product codes of the packages the bundle installed: Windows' dependency records list a bundle as a dependent of each package it brought. Read once, for all bundles.</summary>
    [SupportedOSPlatform("windows")]
    private static Dictionary<string, List<string>> ReadBundleChildren(IReadOnlyCollection<string> bundleKeys)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, path) in new[] { (RegistryHive.LocalMachine, @"SOFTWARE\Classes\Installer\Dependencies"), (RegistryHive.CurrentUser, @"SOFTWARE\Installer\Dependencies") })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var dependencies = root.OpenSubKey(path);
                if (dependencies is null) continue;
                foreach (var name in dependencies.GetSubKeyNames())
                {
                    using var dependency = dependencies.OpenSubKey(name);
                    using var dependents = dependency?.OpenSubKey("Dependents");
                    if (dependency is null || dependents is null) continue;
                    var registered = dependents.GetSubKeyNames();
                    var prefix = name.Split(',', '_')[0].Trim();
                    var child = Guid().IsMatch(prefix) ? prefix : dependency.GetValue("") as string is { } text && Guid().IsMatch(text.Trim()) ? text.Trim() : null;
                    if (child is null) continue;
                    foreach (var bundle in bundleKeys)
                    {
                        if (child.Equals(bundle, StringComparison.OrdinalIgnoreCase) || !registered.Contains(bundle, StringComparer.OrdinalIgnoreCase)) continue;
                        if (!map.TryGetValue(bundle, out var list)) map[bundle] = list = [];
                        if (!list.Contains(child, StringComparer.OrdinalIgnoreCase)) list.Add(child);
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { /* No dependency records from this hive. */ }
        }
        return map;
    }

    // SystemComponent is a DWORD for most installers but a string for some, so it is read as text.
    [SupportedOSPlatform("windows")]
    private static bool ListedByWindows(RegistryKey app) =>
        !(app.GetValue("SystemComponent")?.ToString() is { Length: > 0 } hidden && hidden != "0") &&
        app.GetValue("ParentKeyName") is null && app.GetValue("ParentDisplayName") is null &&
        !(app.GetValue("ReleaseType") as string is "Update" or "Hotfix" or "Security Update" or "Update Rollup" or "ServicePack");

    /// <summary>The program's executable named by a <c>DisplayIcon</c> value (<c>"C:\App\app.exe",0</c>), or null when it names no existing .exe.</summary>
    internal static string? IconExecutable(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        var path = icon.Trim().Trim('"');
        var comma = path.LastIndexOf(',');
        if (comma > 1 && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma].Trim('"');
        path = path.Replace('/', '\\');
        try { return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    /// <summary>Programs that only run another program: the folder of one of these says nothing about the app that asked for it.</summary>
    private static readonly HashSet<string> GenericRunners = new(StringComparer.OrdinalIgnoreCase)
    { "msiexec.exe", "rundll32.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "explorer.exe" };

    private static string? NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        var text = folder.Trim().Trim('"').Replace('/', '\\');
        return text.Length > 3 ? Path.TrimEndingDirectorySeparator(text) : text;
    }

    private static bool SameFolder(string folder, string? other) => NormalizeFolder(other) is { Length: > 0 } o && folder.Equals(o, StringComparison.OrdinalIgnoreCase);

    private static bool InsideFolder(string folder, string? parent) =>
        NormalizeFolder(parent) is { Length: > 3 } p && (folder.Equals(p, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A folder that is never "where the app is installed": a drive's root, Windows' own folders, an installer's cache (<c>Package Cache</c>, where a WiX bundle keeps its setup), the temporary folders,
    /// and the folders that hold every app (<c>Program Files</c>, <c>ProgramData</c>, the user's profile, <c>AppData</c>, <c>Local\Programs</c>) but are not one. Each folder defaults to the PC's own.
    /// </summary>
    internal static bool IsExcludedInstallFolder(string folder, string? windowsFolder = null, string? programDataFolder = null, string? localAppDataFolder = null, string? tempFolder = null,
        string? userProfileFolder = null, string? programFilesFolder = null, string? programFilesX86Folder = null, string? appDataFolder = null)
    {
        if (NormalizeFolder(folder) is not { } path) return true;
        try
        {
            if (path.Length <= 3 || (Path.GetPathRoot(path) is { } root && SameFolder(path, root))) return true;
            windowsFolder ??= Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            programDataFolder ??= Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            localAppDataFolder ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            userProfileFolder ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            programFilesFolder ??= Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            programFilesX86Folder ??= Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            appDataFolder ??= Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string?[] temporary = tempFolder is not null ? [tempFolder] : [Path.GetTempPath(), Environment.GetEnvironmentVariable("TEMP"), Environment.GetEnvironmentVariable("TMP")];
            if (InsideFolder(path, windowsFolder)) return true;
            if (programDataFolder.Length > 0 && InsideFolder(path, Path.Combine(programDataFolder, "Package Cache"))) return true;
            if (localAppDataFolder.Length > 0 && InsideFolder(path, Path.Combine(localAppDataFolder, "Package Cache"))) return true;
            if (temporary.Any(x => InsideFolder(path, x))) return true;
            return SameFolder(path, programFilesFolder) || SameFolder(path, programFilesX86Folder) || SameFolder(path, programDataFolder) || SameFolder(path, userProfileFolder)
                || SameFolder(path, localAppDataFolder) || (localAppDataFolder.Length > 0 && SameFolder(path, Path.Combine(localAppDataFolder, "Programs"))) || SameFolder(path, appDataFolder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return true; }
    }

    /// <summary>The existing file a <c>DisplayIcon</c> value (<c>"C:\App\app.exe",0</c>) names when it is a program, an icon or a library, or null.</summary>
    internal static string? IconFile(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        var path = icon.Trim().Trim('"');
        var comma = path.LastIndexOf(',');
        if (comma > 1 && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma].Trim('"');
        path = path.Replace('/', '\\');
        var known = path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        try { return known && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    /// <summary>The program an uninstall command runs (<c>"C:\App\unins000.exe" /S</c>), or null when it names none or only a program that runs others (<c>msiexec</c>, <c>cmd</c>).</summary>
    internal static string? UninstallExecutable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var text = command.Trim();
        string path;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            if (end < 2) return null;
            path = text[1..end];
        }
        else
        {
            var match = UnquotedExecutable().Match(text);
            if (!match.Success) return null;
            path = match.Groups[1].Value;
        }
        path = path.Trim().Replace('/', '\\');
        try
        {
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(path) || GenericRunners.Contains(Path.GetFileName(path))) return null;
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    [GeneratedRegex(@"^(.+?\.exe)(?:\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex UnquotedExecutable();

    /// <summary>
    /// Where the program is installed: the registered folder with its slashes made Windows ones (<c>C:/Riot Games/Riot Client</c>), or, when the entry names none, the folder of the file its icon
    /// points at, or of the program its uninstall command runs. A folder that is never an app's own (Windows' folders, an installer's cache, a temporary folder, <c>Program Files</c> itself) is skipped.
    /// </summary>
    internal static string? LocationOf(string? registered, string? icon, string? windowsFolder = null, string? quietUninstall = null, string? uninstall = null, string? tempFolder = null)
    {
        bool Excluded(string folder) => IsExcludedInstallFolder(folder, windowsFolder, tempFolder: tempFolder);
        if (NormalizeFolder(registered) is { } fixedUp && !Excluded(fixedUp)) return fixedUp;
        if (IconFile(icon) is { } file && Path.GetDirectoryName(file) is { Length: > 0 } iconFolder && !Excluded(iconFolder)) return iconFolder;
        foreach (var command in new[] { quietUninstall, uninstall })
            if (UninstallExecutable(command) is { } program && Path.GetDirectoryName(program) is { Length: > 0 } folder && !Excluded(folder)) return folder;
        return null;
    }

    /// <summary>
    /// The version of the program, read from its own file, or null. A registry entry's <c>DisplayIcon</c> is often the app's installer or updater (Roblox: <c>RobloxPlayerInstaller.exe</c>,
    /// whose version is the installer's), so a helper is never read: the install folder (and a Squirrel app's <c>app-*</c> folder) is searched for the real program instead, the one named like
    /// <paramref name="displayName"/> first. The icon's file is the last resort, and then only if it is not a setup or installer program. Reads small file headers, and only for entries with no version.
    /// </summary>
    /// <param name="versionOf">Reads a program file's version. Replaceable in tests.</param>
    internal static string? VersionFromFiles(string? icon, string? location, string? displayName = null, Func<string, string?>? versionOf = null)
    {
        versionOf ??= AppBinaryClassifier.VersionOf;
        try
        {
            var iconExe = IconExecutable(icon);
            if (iconExe is not null && !AppBinaryClassifier.IsAuxiliaryExecutable(iconExe) && versionOf(iconExe) is { } direct) return direct;
            var folders = new List<string>();
            if (location is not null && Path.IsPathFullyQualified(location)) folders.Add(location);
            if (iconExe is not null && Path.GetDirectoryName(iconExe) is { } iconFolder && !folders.Contains(iconFolder, StringComparer.OrdinalIgnoreCase)) folders.Add(iconFolder);
            foreach (var folder in folders)
                if (AppBinaryClassifier.FindApplication(folder, displayName) is { } program && versionOf(program) is { } found) return found;
            // Nothing but helpers: an updater's or bootstrapper's own version is better than none, an installer's is not the app's.
            return iconExe is not null && !AppBinaryClassifier.IsInstallerStub(iconExe) ? versionOf(iconExe) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The day an installer wrote as <c>InstallDate</c> (<c>20261228</c>). Any other shape is some installer's own idea of a date and is not guessed at.</summary>
    internal static DateOnly? ReadDate(string? text) =>
        DateOnly.TryParseExact(text, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) && day.Year is > 1995 and < 2100 ? day : null;

    /// <summary>The upgrade code Windows Installer keeps for one installed product code, or null.</summary>
    [SupportedOSPlatform("windows")]
    internal static string? UpgradeCodeOf(string productCode) => ReadUpgradeCodes().GetValueOrDefault(productCode.ToUpperInvariant());

    /// <summary>Product code (braced GUID, upper case) → upgrade code, from the Windows Installer's own records, which keep both in a scrambled form.</summary>
    [SupportedOSPlatform("windows")]
    private static Dictionary<string, string> ReadUpgradeCodes()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, path) in new[] { (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UpgradeCodes"), (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Installer\UpgradeCodes") })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var codes = root.OpenSubKey(path);
                if (codes is null) continue;
                foreach (var packedUpgrade in codes.GetSubKeyNames())
                {
                    if (UnpackGuid(packedUpgrade) is not { } upgrade) continue;
                    using var products = codes.OpenSubKey(packedUpgrade);
                    foreach (var packedProduct in products?.GetValueNames() ?? [])
                        if (UnpackGuid(packedProduct) is { } product) map[product] = upgrade;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { /* No upgrade codes from this hive. */ }
        }
        return map;
    }

    /// <summary>The Windows Installer stores a GUID with the digits of each part reversed and each pair of the last eight bytes swapped; this undoes it. Null when the text is not that shape.</summary>
    internal static string? UnpackGuid(string packed)
    {
        if (packed.Length != 32 || !packed.All(Uri.IsHexDigit)) return null;
        static string Reverse(string text) => new(text.Reverse().ToArray());
        var swapped = new StringBuilder();
        for (var i = 16; i < 32; i += 2) swapped.Append(packed[i + 1]).Append(packed[i]);
        var hex = Reverse(packed[..8]) + Reverse(packed[8..12]) + Reverse(packed[12..16]) + swapped;
        return $"{{{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}}}".ToUpperInvariant();
    }
}
