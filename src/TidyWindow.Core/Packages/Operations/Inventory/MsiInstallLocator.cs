using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Where a Windows Installer (MSI) package put its files, asked of the Installer itself, for programs whose uninstall entry names no folder (Everything, GitHub CLI, Python Launcher, IIS Express).
/// The package's registered <c>InstallLocation</c> is tried first; then the key path of each component of its cached database (<c>LocalPackage</c>) is looked up with <c>MsiGetComponentPath</c>,
/// which is a few calls to the Installer instead of a walk through the tens of thousands of component keys in the registry. Everything here is best effort: a missing or damaged package,
/// or a PC without the Installer, gives null and never throws.
/// </summary>
internal static partial class MsiInstallLocator
{
    private const uint ErrorMoreData = 234;
    private const int InstallStateLocal = 3;
    private const int MaxComponents = 200;
    private const int MaxRows = 2000;

    [DllImport("msi.dll", EntryPoint = "MsiGetProductInfoW", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfo(string product, string property, StringBuilder? value, ref uint length);
    [DllImport("msi.dll", EntryPoint = "MsiEnumProductsExW", CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumProductsEx(string productCode, string? userSid, uint context, uint index, StringBuilder installedCode, out uint installedContext, IntPtr sid, IntPtr sidLength);

    /// <summary>
    /// Whether Windows Installer has the product installed for the whole PC (true) or for this account (false); null when it does not know it, or has it both ways. The product's entry in Windows' list does not say: a package that
    /// supports both can put a per-user installation's entry under the PC-wide key.
    /// </summary>
    internal static bool? IsPerMachine(string productCode)
    {
        try
        {
            var (user, machine) = (false, false);
            // 7 is every context: managed and unmanaged per-user (1, 2) and per-machine (4).
            for (uint i = 0; i < 8 && MsiEnumProductsEx(productCode, null, 7, i, new StringBuilder(39), out var context, IntPtr.Zero, IntPtr.Zero) == 0; i++) { if (context == 4) machine = true; else user = true; }
            return user == machine ? null : machine;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [DllImport("msi.dll", EntryPoint = "MsiOpenDatabaseW", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out IntPtr database);
    [DllImport("msi.dll", EntryPoint = "MsiDatabaseOpenViewW", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(IntPtr database, string query, out IntPtr view);
    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(IntPtr view, IntPtr record);
    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(IntPtr view, out IntPtr record);
    [DllImport("msi.dll", EntryPoint = "MsiRecordGetStringW", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetString(IntPtr record, uint field, StringBuilder? value, ref uint length);
    [DllImport("msi.dll", EntryPoint = "MsiGetComponentPathW", CharSet = CharSet.Unicode)]
    private static extern int MsiGetComponentPath(string product, string component, StringBuilder? path, ref uint length);
    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(IntPtr handle);

    private delegate uint TextGetter(StringBuilder buffer, ref uint length);

    private static string? ReadText(TextGetter get)
    {
        var buffer = new StringBuilder(512);
        var length = (uint)buffer.Capacity;
        var result = get(buffer, ref length);
        if (result == ErrorMoreData)
        {
            buffer = new StringBuilder((int)length + 1);
            length = (uint)buffer.Capacity;
            result = get(buffer, ref length);
        }
        return result == 0 && buffer.Length > 0 ? buffer.ToString() : null;
    }

    /// <summary>The folder the package <paramref name="productCode"/> (<c>{GUID}</c>) installed <paramref name="displayName"/> into, or null when it cannot be told.</summary>
    [SupportedOSPlatform("windows")]
    public static string? Find(string productCode, string displayName)
    {
        try
        {
            if (ReadText((StringBuilder b, ref uint l) => MsiGetProductInfo(productCode, "InstallLocation", b, ref l)) is { } registered
                && registered.Trim().Trim('"') is { Length: > 0 } folder && !WindowsInstalledApps.IsExcludedInstallFolder(folder) && Directory.Exists(folder))
                return Path.TrimEndingDirectorySeparator(folder);
            if (ReadText((StringBuilder b, ref uint l) => MsiGetProductInfo(productCode, "LocalPackage", b, ref l)) is not { } package || !File.Exists(package)) return null;
            return PickBestInstallFolder(ComponentPaths(productCode, package), displayName);
        }
        catch (Exception ex) when (IsDefensive(ex)) { return null; }
    }

    private static bool IsDefensive(Exception ex) =>
        ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or MarshalDirectiveException or ExternalException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException;

    /// <summary>The installed key path of each component of the package, read from its cached database. Handles are always closed.</summary>
    [SupportedOSPlatform("windows")]
    private static List<string> ComponentPaths(string productCode, string package)
    {
        var paths = new List<string>();
        IntPtr database = IntPtr.Zero, view = IntPtr.Zero;
        try
        {
            // MSIDBOPEN_READONLY is a null persist argument.
            if (MsiOpenDatabase(package, IntPtr.Zero, out database) != 0) return paths;
            if (MsiDatabaseOpenView(database, "SELECT ComponentId FROM Component WHERE ComponentId IS NOT NULL", out view) != 0) return paths;
            if (MsiViewExecute(view, IntPtr.Zero) != 0) return paths;
            var rows = 0;
            while (rows++ < MaxRows && paths.Count < MaxComponents && MsiViewFetch(view, out var record) == 0)
            {
                try
                {
                    if (ReadText((StringBuilder b, ref uint l) => MsiRecordGetString(record, 1, b, ref l)) is not { } componentId) continue;
                    var buffer = new StringBuilder(1024);
                    var length = (uint)buffer.Capacity;
                    // Registry key paths ("02:\Software\...") also report InstallStateLocal; only real drive paths count toward MaxComponents.
                    if (MsiGetComponentPath(productCode, componentId, buffer, ref length) == InstallStateLocal && buffer.Length >= 3 && buffer[1] == ':' && buffer[2] == '\\')
                        paths.Add(buffer.ToString());
                }
                finally { MsiCloseHandle(record); }
            }
        }
        finally
        {
            if (view != IntPtr.Zero) MsiCloseHandle(view);
            if (database != IntPtr.Zero) MsiCloseHandle(database);
        }
        return paths;
    }

    private static readonly HashSet<string> ArchitectureFolders = new(StringComparer.OrdinalIgnoreCase)
    { "x64", "x86", "arm64", "arm", "amd64", "i386", "win32", "win64", "neutral", "resources", "locales", "localization", "lang", "languages" };

    [GeneratedRegex(@"^[a-z]{2,3}-[A-Za-z0-9]{2,8}(-[A-Za-z0-9]{2,8})?$")]
    private static partial Regex LocaleFolder();

    private static bool IsVariantFolder(string name) => ArchitectureFolders.Contains(name) || LocaleFolder().IsMatch(name);

    /// <summary>
    /// The folder that is the program's own among the key paths of a package's components: the files' folders, without the Windows and shared ones, with a program's architecture and language
    /// subfolders (<c>x64</c>, <c>en-us</c>) taken as the folder above them, and the one that holds the program (a real, non-helper .exe, named like the app) chosen first.
    /// </summary>
    /// <param name="componentPaths">Key paths: files (<c>C:\Program Files\App\app.exe</c>) or folders (ending in a backslash). Registry key paths are ignored.</param>
    /// <param name="directoryExists">Replaceable in tests.</param>
    internal static string? PickBestInstallFolder(IEnumerable<string> componentPaths, string displayName, Func<string, bool>? directoryExists = null)
    {
        directoryExists ??= Directory.Exists;
        var found = new Dictionary<string, (bool Program, bool Helper, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in componentPaths)
        {
            var path = raw.Trim().Trim('"').Replace('/', '\\');
            if (path.Length == 0 || !Path.IsPathFullyQualified(path)) continue;
            var isFolder = path.EndsWith('\\');
            var folder = isFolder ? path.TrimEnd('\\') : Path.GetDirectoryName(path);
            var file = isFolder ? null : Path.GetFileName(path);
            if (string.IsNullOrEmpty(folder) || WindowsInstalledApps.IsExcludedInstallFolder(folder)) continue;
            // The folders a program only shares by architecture or language are one program folder.
            while (Path.GetFileName(folder) is { Length: > 0 } leaf && IsVariantFolder(leaf) && Path.GetDirectoryName(folder) is { Length: > 3 } parent && !WindowsInstalledApps.IsExcludedInstallFolder(parent))
                folder = parent;
            var isExe = file is not null && file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            var helper = isExe && AppBinaryClassifier.IsAuxiliaryExecutable(file!);
            found.TryGetValue(folder, out var seen);
            found[folder] = (seen.Program || (isExe && !helper), seen.Helper || helper, seen.Count + 1);
        }
        var nameKey = InstalledInventory.NameKey(displayName);
        string? best = null;
        var bestScore = int.MinValue;
        foreach (var (folder, info) in found)
        {
            if (!directoryExists(folder)) continue;
            var score = Math.Min(info.Count, 20);
            if (info.Program) score += 100; else if (info.Helper) score += 20;
            if (nameKey.Length >= 3 && folder.Split('\\').TakeLast(2).Select(InstalledInventory.NameKey).Any(x => x.Length >= 3 && (x.Contains(nameKey) || nameKey.Contains(x)))) score += 40;
            if (IsSharedFolder(folder)) score -= 200;
            if (score > bestScore || (score == bestScore && best is not null && folder.Length < best.Length)) { best = folder; bestScore = score; }
        }
        return best;
    }

    /// <summary>Folders many programs share: Common Files, and the Windows Kits catalogs. They are an answer only when nothing better is.</summary>
    private static bool IsSharedFolder(string folder) =>
        folder.Contains(@"\Common Files", StringComparison.OrdinalIgnoreCase) || (folder.Contains(@"\Windows Kits\", StringComparison.OrdinalIgnoreCase) && folder.Contains(@"\Catalogs", StringComparison.OrdinalIgnoreCase));
}
