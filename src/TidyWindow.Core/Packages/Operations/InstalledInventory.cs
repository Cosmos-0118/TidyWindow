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
    string? CatalogId = null, string? StoreProductId = null, string? PackageFamilyName = null);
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
    internal static string NameKey(string name) => string.Concat(TrimGenericSuffix(name).Normalize(NormalizationForm.FormKC)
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
    public static (IReadOnlyList<InstalledApp> Apps, IReadOnlyList<string> Errors) Read(bool listedByWindows = false, bool upgradeCodes = false)
    {
        var apps = new List<InstalledApp>();
        var errors = new List<string>();
        var upgrades = upgradeCodes ? ReadUpgradeCodes() : null;
        // The current user's uninstall list is one list: Windows does not split it into a 64-bit and a 32-bit copy, so the 32-bit view of it shows the same entries again.
        var userSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                        var location = LocationOf(Text("InstallLocation"), icon);
                        var version = Text("DisplayVersion") ?? "";
                        // A program that registers no version still has one in its own file: better than "Unknown", and it is what an update check needs.
                        if (version.Length == 0) version = VersionFromFiles(icon, location, name) ?? "";
                        var update = new[] { Text("URLUpdateInfo"), Text("URLInfoAbout") }.FirstOrDefault(x => x is not null && Uri.TryCreate(x, UriKind.Absolute, out var u) && u.Scheme is "http" or "https");
                        string? upgrade = null;
                        if (productCode is not null && upgrades is not null) upgrades.TryGetValue(productCode.ToUpperInvariant(), out upgrade);
                        long size = 0;
                        if (app.GetValue("EstimatedSize") is int kb and > 0) size = kb;
                        apps.Add(new(null, null, name, version, Publisher: Text("Publisher"), InstallLocation: location, UninstallString: Text("UninstallString"),
                            QuietUninstallString: Text("QuietUninstallString"), DisplayIcon: icon, UpdateUrl: update, WindowsInstaller: windowsInstaller,
                            ProductCode: productCode, UpgradeCode: upgrade, EstimatedSizeKb: size, ArpId: $@"ARP\{scope}\{arch}\{key}"));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                    { errors.Add("Some Windows app entries could not be read."); }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            { errors.Add("Windows installed-app information could not be fully read."); }
        }
        return (apps, errors.Distinct().ToArray());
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

    /// <summary>
    /// Where the program is installed: the registered folder with its slashes made Windows ones (<c>C:/Riot Games/Riot Client</c>), or, when the entry names none, the folder of the program
    /// its icon points at, unless that is in Windows' own folders (where an icon file is a shared resource, not the app).
    /// </summary>
    internal static string? LocationOf(string? registered, string? icon, string? windowsFolder = null)
    {
        if (registered is { Length: > 0 })
        {
            var fixedUp = registered.Trim().Trim('"').Replace('/', '\\');
            return fixedUp.Length > 0 ? fixedUp : null;
        }
        if (IconExecutable(icon) is not { } exe || Path.GetDirectoryName(exe) is not { Length: > 3 } folder) return null;
        var windows = windowsFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var parent = Path.TrimEndingDirectorySeparator(windows);
        var inWindows = parent.Length > 3 && (folder.Equals(parent, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        return inWindows ? null : folder;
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
