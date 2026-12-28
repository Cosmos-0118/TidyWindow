using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>What an installer file says about itself.</summary>
public sealed record MsiPackageInfo(string ProductCode, string PackageCode, string Version, string Name);

public sealed record RunResult(int ExitCode, string Output);

/// <summary>The jobs that need the elevated helper for a Windows-wide program, apart from changing the registry.</summary>
public interface IElevatedOps
{
    /// <summary>
    /// Repairs one product from its own installer file with <c>msiexec /fvemus</c> (<c>/femus</c> when the file is the program's own saved copy), which puts a lost saved copy back
    /// and also replaces a file that was damaged without its version changing (<c>o</c> would skip it, answering 0 without restoring it).
    /// Refuses a file that is not that product's; with administrator rights, also one that is neither signed by the program's publisher nor in a place only administrators can write to.
    /// Cancelling ends Windows Installer and answers 1602; the marker it may leave behind is the caller's to check.
    /// </summary>
    RunResult Reinstall(string msiPath, MsiProduct product, CancellationToken cancellationToken = default);
    /// <summary>Stops the Windows Installer service, ending it by force if it does not stop. Nothing else is ever stopped.</summary>
    bool StopInstallerService();
    /// <summary>
    /// Puts a bundle's cached setup program back where its list entry says it is, from a downloaded copy that is signed by the program's publisher, names the program and is the very file the entry expects.
    /// A Windows-wide bundle's cache (C:\ProgramData\Package Cache) only administrators can write to, so this runs in the helper for those.
    /// The bundle's own <c>/repair</c> is not used: with its saved choices gone it installs the default parts (Python's documentation and test suite) as well.
    /// </summary>
    RunResult RestoreBundleCopy(string exePath, string programName, string publisher, string targetPath);
    /// <summary>Takes back a setup program <see cref="RestoreBundleCopy"/> put in the package cache (or an update file <see cref="RestorePatchCopy"/> put in C:\Windows\Installer), and the setup program's folder when that is empty. True once the file is gone.</summary>
    bool RemoveCopy(string path);
    /// <summary>
    /// Puts an update's saved file back where Windows Installer registered it (a <c>.msp</c> directly in C:\Windows\Installer), from a copy that carries the very patch code it registered.
    /// With <paramref name="requireSignature"/> the copy also has to have a valid digital signature; a file the person chose themselves does not. Never replaces a usable file.
    /// </summary>
    RunResult RestorePatchCopy(string mspPath, string patchCode, string targetPath);
    /// <summary>
    /// Puts a program's saved installer back where Windows Installer registered it (an <c>.msi</c> directly in C:\Windows\Installer, its <c>LocalPackage</c>), from a copy that is the very build it registered:
    /// the way FixMissingMSI restores it, for when <c>msiexec</c> cannot finish a repair. Never replaces a usable file. With administrator rights the place comes from Windows Installer's own record, and a file from a folder anyone could write to needs the publisher's signature.
    /// </summary>
    RunResult RestoreMsiCopy(string msiPath, MsiProduct product, string targetPath) => new(87, "Not supported.");
    /// <summary>Sets the Windows Installer service back to start on demand when something disabled it (every install then fails with error 1719). Nothing else is ever changed. True once it is no longer disabled.</summary>
    bool EnableInstallerService() => false;
    /// <summary>Ends one stuck Windows Installer process (<c>msiexec</c> in a signed-in user's session) that an ordinary account cannot end, such as one started with administrator rights. Any other process is refused.</summary>
    bool EndInstallerProcess(int id) => false;
    /// <summary>Has WinGet put one package on the PC for everyone, from the package's own id. Only WinGet as Windows keeps it, where ordinary accounts cannot change it, is run with administrator rights.</summary>
    RunResult InstallPackage(WingetMatch match, CancellationToken cancellationToken = default) => new(87, "Not supported.");
    /// <summary>
    /// Repairs a program from the installer WinGet has for it, which the helper downloads into its own folder: for an installer that is the very build that is installed but does not carry its publisher's signature,
    /// which one from an ordinary folder would need. 87 when there is no such installer to use.
    /// </summary>
    RunResult ReinstallFromWinget(WingetMatch match, MsiProduct product, CancellationToken cancellationToken = default) => new(87, "Not supported.");
    /// <summary>Runs Microsoft's own setup for the DirectX parts that older games need, downloaded from Microsoft and checked for Microsoft's signature.</summary>
    RunResult InstallDirectX(CancellationToken cancellationToken = default) => new(87, "Not supported.");
    /// <summary>Tells Windows that a Store-style app is damaged, without which Windows does not replace any of its files, or takes that back. Only an app that really has lost files is marked.</summary>
    RunResult MarkStoreApp(string fullName, bool damaged, CancellationToken cancellationToken = default) => new(87, "Not supported.");
    /// <summary>Puts pip back into a Python installed for everyone, from the copy that Python carries. The folder comes from Windows' own record of that Python, never from the request.</summary>
    RunResult RestorePip(string python, CancellationToken cancellationToken = default) => new(87, "Not supported.");
    /// <summary>Lets the helper delete its own copies, by token, once an undo that used them has finished completely. A copy stays usable until then, so a failed undo can be tried again.</summary>
    void ForgetCopies(IReadOnlyList<string> tokens) { }
}

/// <summary>Finding and checking the installer file a broken program needs. Reading only; nothing here changes the PC.</summary>
public interface IInstallerOps : IElevatedOps
{
    /// <summary>Installer files that could be this program's, from its own source list and the places Windows, installers and TidyWindow itself keep copies.</summary>
    IReadOnlyList<string> CandidatePackages(MsiProduct product);
    MsiPackageInfo? ReadPackage(string path);
    /// <summary>The package code Windows Installer registered for the product, as a GUID, or null when it has none.</summary>
    string? RegisteredPackageCode(MsiProduct product);
    /// <summary>The installer files (.msi and .exe) in a folder the person pointed at, and in the folders directly under it.</summary>
    IReadOnlyList<string> FilesIn(string folder);
    /// <summary>Unpacks every package out of a program's own setup program (a WiX Burn bundle, with <c>/layout</c>) and returns the .msi files. Only a setup program with a valid signature, from the program's publisher, that names the program is run.</summary>
    IReadOnlyList<string> ExpandBundle(string exePath, string folder, string programName, string publisher);
    /// <summary>Unpacks a .zip (WinGet sometimes downloads an installer inside one) into <paramref name="folder"/> and returns the .msi and .msp files in it. Nothing in it is run.</summary>
    IReadOnlyList<string> ExpandArchive(string zipPath, string folder);
    /// <summary>The update code ({GUID}) an .msp file carries, or null when it is not a readable update.</summary>
    string? ReadPatchCode(string path);
    /// <summary>.msp files that could be this update's, from the places bundles, Windows, WinGet and TidyWindow keep copies. Every one is checked against the patch code before it is used.</summary>
    IReadOnlyList<string> CandidatePatches(string patchCode);
    /// <summary>The .msp files in a folder the person pointed at, and in the folders directly under it.</summary>
    IReadOnlyList<string> PatchesIn(string folder);
}

/// <param name="vault">In the administrator helper: where it notes the setup programs it put in the package cache, and stages installer files before running them. The app's own instance has none.</param>
/// <param name="cacheRoots">The only folders a setup program is put into or taken out of: the Windows-wide Package Cache and the account's own. The app's instance takes this account's; the helper is told the account it was started for.</param>
/// <param name="elevated">Running with administrator rights: an installer file is then run only from a copy in a folder only administrators can write to, and only when it is trusted.</param>
[SupportedOSPlatform("windows")]
/// <param name="patchRecord">What Windows Installer records about an update that lost its file, by patch code. Windows Installer's own records unless a test supplies its own.</param>
/// <param name="savedRecord">The saved installer (<c>LocalPackage</c>) Windows Installer records for a product. Windows Installer's own records unless a test supplies its own.</param>
/// <param name="packageCode">The package code Windows Installer registered for a product. Windows Installer's own records unless a test supplies its own.</param>
/// <param name="installerFolder">Where Windows Installer keeps the saved installer of each program: C:\Windows\Installer unless a test supplies its own.</param>
public sealed partial class WindowsInstallerOps(RepairVault? vault = null, IReadOnlyList<string>? cacheRoots = null, bool elevated = false, Func<string, (string File, string Publisher)?>? patchRecord = null, Func<MsiProduct, string?>? savedRecord = null,
    Func<MsiProduct, string?>? packageCode = null, string? installerFolder = null) : IInstallerOps
{
    private readonly IReadOnlyList<string> cacheRoots = cacheRoots ?? DefaultCacheRoots();
    private readonly Func<string, (string File, string Publisher)?> patchRecords = patchRecord ?? ReadPatchRecord;
    private readonly Func<MsiProduct, string?> savedRecords = savedRecord ?? ReadSavedRecord;
    private readonly Func<MsiProduct, string?>? packageCodes = packageCode;
    private readonly string installerFolder = installerFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer");

    /// <summary>The Windows-wide Package Cache and this account's own.</summary>
    public static IReadOnlyList<string> DefaultCacheRoots() =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Package Cache"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Package Cache")
    ];

    /// <summary>
    /// The Package Cache folders the helper may change for the account it was started for: the Windows-wide one and the one in that account's profile, found through
    /// Windows' own list of profiles (which only administrators can change), not through anything the account itself could point elsewhere.
    /// </summary>
    public static IReadOnlyList<string> CacheRootsFor(string userSid)
    {
        var roots = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Package Cache") };
        try
        {
            using var profile = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{userSid}");
            if (userSid.StartsWith("S-1-", StringComparison.Ordinal) && !userSid.Contains('\\') && profile?.GetValue("ProfileImagePath") is string { Length: > 0 } home && Path.IsPathFullyQualified(home))
                roots.Add(Path.Combine(home, "AppData", "Local", "Package Cache"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException) { }
        return roots;
    }

    private const string InstallerKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer";

    /// <summary>Where Windows Installer keeps a product's source list, by context: the signed-in user's, the machine's, or an administrator's for this user (Managed).</summary>
    private static (RegistryKey Hive, string Path) ProductKey(MsiProduct product, string packed) => product.Context switch
    {
        "User" => (Registry.CurrentUser, $@"SOFTWARE\Microsoft\Installer\Products\{packed}"),
        "Managed" => (Registry.LocalMachine, $@"{InstallerKey}\Managed\{product.Sid}\Installer\Products\{packed}"),
        _ => (Registry.LocalMachine, $@"SOFTWARE\Classes\Installer\Products\{packed}")
    };

    public IReadOnlyList<string> CandidatePackages(MsiProduct product)
    {
        var found = new List<string>();
        var packed = InstallRepair.Pack(product.Code);
        var folders = new List<string>();
        var names = new List<string>();
        var (list, path) = ProductKey(product, packed);
        try
        {
            using var source = list.OpenSubKey(path + @"\SourceList");
            if (source is not null)
            {
                if (source.GetValue("PackageName") is string name && name.Length > 0) names.Add(name);
                // LastUsedSource reads like "n;1;C:\folder\"; the folder is what comes after the second semicolon.
                if (source.GetValue("LastUsedSource") is string last && last.Split(';', 3) is { Length: 3 } parts) folders.Add(parts[2]);
                foreach (var kind in new[] { "Net", "URL", "Media" })
                {
                    using var sub = source.OpenSubKey(kind);
                    foreach (var value in sub?.GetValueNames() ?? []) if (sub!.GetValue(value) is string folder && kind != "Media") folders.Add(folder);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }

        // The folder the program was installed from outlives its source list.
        try
        {
            var sid = product.Context == "Machine" || product.Sid.Length == 0 ? "S-1-5-18" : product.Sid;
            using var properties = Registry.LocalMachine.OpenSubKey($@"{InstallerKey}\UserData\{sid}\Products\{packed}\InstallProperties");
            if (properties?.GetValue("InstallSource") is string { Length: > 0 } installSource) folders.Add(installSource);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }

        foreach (var root in BurnCacheRoots())
            folders.AddRange(Safe(() => Directory.EnumerateDirectories(root, product.Code + "v*")));
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        // Patched products keep their original installer under the patch cache.
        var patchCache = Path.Combine(windows, "Installer", "$PatchCache$", "Managed");
        foreach (var owner in Safe(() => Directory.EnumerateDirectories(patchCache)))
            folders.AddRange(Safe(() => Directory.EnumerateDirectories(Path.Combine(owner, packed))));

        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var name in names) if (SafeExists(Path.Combine(folder, name))) found.Add(Path.Combine(folder, name));
            found.AddRange(Safe(() => Directory.EnumerateFiles(folder, "*.msi")));
        }

        // Copies already on this PC that the program's own records know nothing about: what TidyWindow's Cleanup set aside (kept for 14 days), and what WinGet and Scoop downloaded.
        // Only installer packages are taken from these; every one is checked against the program before it is used.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var root in new[] { Path.Combine(local, "TidyWindow.Next", "Undo"), Path.Combine(Path.GetTempPath(), "WinGet"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "cache") })
            found.AddRange(Packages(root));
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> Packages(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return [];
            return Directory.EnumerateFiles(root, "*.msi", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true }).Take(300).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    private const string BurnPolicyKey = @"SOFTWARE\Policies\WiX\Burn";

    /// <summary>The folders Burn (WiX bundles, Visual Studio, the .NET SDK) caches its packages in: the two standard ones, and the one a policy moved the cache to.</summary>
    internal static IReadOnlyList<string> BurnCacheRoots() => BurnCacheRoots(BurnPolicyRoot());

    internal static IReadOnlyList<string> BurnCacheRoots(string? policy)
    {
        var roots = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Package Cache"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Package Cache")
        };
        // Burn 3.9 and later put its cache folders straight under the policy's folder, and some builds under a "Package Cache" folder inside it.
        if (!string.IsNullOrWhiteSpace(policy))
        {
            var root = Environment.ExpandEnvironmentVariables(policy.Trim()).TrimEnd('\\');
            if (Path.IsPathFullyQualified(root))
            {
                roots.Add(root);
                roots.Add(Path.Combine(root, "Package Cache"));
            }
        }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? BurnPolicyRoot()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(BurnPolicyKey);
            return key?.GetValue("PackageCache") as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    private static IEnumerable<string> Safe(Func<IEnumerable<string>> read)
    {
        try { return read().ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    private static bool SafeExists(string path) { try { return File.Exists(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; } }

    public string? RegisteredPackageCode(MsiProduct product)
    {
        if (packageCodes is not null) return packageCodes(product);
        var (hive, path) = ProductKey(product, InstallRepair.Pack(product.Code));
        try
        {
            using var key = hive.OpenSubKey(path);
            return key?.GetValue("PackageCode") is string { Length: 32 } code ? InstallRepair.Unpack(code) : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException) { return null; }
    }

    /// <summary>The file name Windows Installer registered in the product's SourceList (such as <c>EpicInstaller-20.3.3.msi</c>), which SecureRepair checks when repairing from source.</summary>
    public string? RegisteredPackageName(MsiProduct product)
    {
        var (hive, path) = ProductKey(product, InstallRepair.Pack(product.Code));
        try
        {
            using var source = hive.OpenSubKey(path + @"\SourceList");
            if (source?.GetValue("PackageName") is string name && IsSafeMsiFileName(name)) return name;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException) { }
        return null;
    }

    private static bool IsSafeMsiFileName(string name) =>
        name.Length > 0
        && name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>
    /// Whether an MSI database carries all of its cabinet streams inside itself (<c>#cab</c> in the <c>Media</c> table, present in <c>_Streams</c>).
    /// Windows Installer 5.0+ keeps embedded cabinets inside the cached <c>LocalPackage</c>, so staging <c>LocalPackage</c> under its registered <c>PackageName</c>
    /// satisfies source resolution without needing the deleted original download folder or a network fetch.
    /// </summary>
    internal static bool HasEmbeddedCabinets(string path)
    {
        if (MsiOpenDatabase(path, IntPtr.Zero, out var database) != 0) return false;
        try
        {
            var cabinets = ColumnValues(database, "SELECT `Cabinet` FROM `Media`").Where(x => x.Length > 0).ToList();
            if (cabinets.Count == 0 || cabinets.Any(x => x[0] != '#')) return false;
            var streams = ColumnValues(database, "SELECT `Name` FROM `_Streams`").ToHashSet(StringComparer.OrdinalIgnoreCase);
            return cabinets.All(x => streams.Contains(x[1..]));
        }
        finally { MsiCloseHandle(database); }
    }

    /// <summary>
    /// Whether the package is one that cannot be repaired with <c>o</c> (older only) at all: products with .NET GAC assemblies (<c>MsiAssembly</c>)
    /// or an authored <c>REINSTALLMODE</c> containing <c>e</c>/<c>a</c> (such as IIS 10.0 Express) skip <c>AssemblyCopy</c> under <c>o</c> while still unpublishing the assembly.
    /// A repair now always uses <c>e</c>, which those packages need and every other one is fine with; this says which packages <c>o</c> would have broken.
    /// </summary>
    internal static bool NeedsEqualReinstall(string path)
    {
        if (MsiOpenDatabase(path, IntPtr.Zero, out var database) != 0) return false;
        try
        {
            if (Property(database, "REINSTALLMODE") is { } mode && (mode.Contains('a', StringComparison.OrdinalIgnoreCase) || mode.Contains('e', StringComparison.OrdinalIgnoreCase)))
                return true;
            return ColumnValues(database, "SELECT `File_` FROM `MsiAssembly`").Count > 0;
        }
        finally { MsiCloseHandle(database); }
    }

    private static List<string> ColumnValues(IntPtr database, string query)
    {
        var values = new List<string>();
        if (MsiDatabaseOpenView(database, query, out var view) != 0) return values;
        try
        {
            if (MsiViewExecute(view, IntPtr.Zero) != 0) return values;
            while (MsiViewFetch(view, out var record) == 0)
            {
                try { if (RecordString(record, 1, 256) is { } value) values.Add(value); }
                finally { MsiCloseHandle(record); }
            }
        }
        finally { MsiCloseHandle(view); }
        return values;
    }

    public MsiPackageInfo? ReadPackage(string path)
    {
        if (MsiOpenDatabase(path, IntPtr.Zero, out var database) != 0) return null;
        try
        {
            var product = Property(database, "ProductCode");
            if (product is null) return null;
            var package = "";
            if (MsiGetSummaryInformation(database, null, 0, out var summary) == 0)
            {
                try
                {
                    var text = new StringBuilder(64); uint length = 64; uint type = 0; int number = 0; long time = 0;
                    var read = MsiSummaryInfoGetProperty(summary, 9, ref type, ref number, ref time, text, ref length);
                    // A longer value (a package code followed by more text) is asked for again with room for it.
                    if (read == MoreData) { text = new StringBuilder((int)length + 1); length++; read = MsiSummaryInfoGetProperty(summary, 9, ref type, ref number, ref time, text, ref length); }
                    if (read == 0) package = text.ToString();
                }
                finally { MsiCloseHandle(summary); }
            }
            return new(product, package, Property(database, "ProductVersion") ?? "", Property(database, "ProductName") ?? "");
        }
        finally { MsiCloseHandle(database); }
    }

    private static string? Property(IntPtr database, string name)
    {
        if (MsiDatabaseOpenView(database, $"SELECT `Value` FROM `Property` WHERE `Property`='{name}'", out var view) != 0) return null;
        try
        {
            if (MsiViewExecute(view, IntPtr.Zero) != 0 || MsiViewFetch(view, out var record) != 0) return null;
            try { return RecordString(record, 1, 256); }
            finally { MsiCloseHandle(record); }
        }
        finally { MsiCloseHandle(view); }
    }

    private const uint MoreData = 234;

    /// <summary>A string field of a record, asked for again with room for it when it is longer than the first buffer (error 234).</summary>
    private static string? RecordString(IntPtr record, uint field, int size)
    {
        var value = new StringBuilder(size); var length = (uint)size;
        var result = MsiRecordGetString(record, field, value, ref length);
        if (result == MoreData) { value = new StringBuilder((int)length + 1); length++; result = MsiRecordGetString(record, field, value, ref length); }
        return result == 0 ? value.ToString() : null;
    }

    public string? ReadPatchCode(string path) => PackageHealth.ReadPatchCode(path);

    public IReadOnlyList<string> CandidatePatches(string patchCode)
    {
        var found = new List<string>();
        // A bundle keeps the updates it applied next to its other packages; Windows keeps every update's own saved file under a name of its own choosing.
        foreach (var root in BurnCacheRoots()) found.AddRange(Updates(root, 4));
        found.AddRange(Safe(() => Directory.EnumerateFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer"), "*.msp")));
        foreach (var root in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Undo"), Path.Combine(Path.GetTempPath(), "WinGet"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "cache") })
            found.AddRange(Updates(root, 4));
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> Updates(string root, int depth)
    {
        try
        {
            if (!Directory.Exists(root)) return [];
            return Directory.EnumerateFiles(root, "*.msp", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = depth, IgnoreInaccessible = true }).Take(300).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    public IReadOnlyList<string> PatchesIn(string folder)
    {
        var found = new List<string>();
        foreach (var directory in new[] { folder }.Concat(Safe(() => Directory.EnumerateDirectories(folder))))
            found.AddRange(Safe(() => Directory.EnumerateFiles(directory, "*.msp")));
        return found.Take(400).ToList();
    }

    public IReadOnlyList<string> ExpandArchive(string zipPath, string folder)
    {
        try
        {
            using (var archive = System.IO.Compression.ZipFile.OpenRead(zipPath))
            {
                // A download is a few installers; an archive of thousands of files or many gigabytes is not one, and is not unpacked.
                if (archive.Entries.Count > 2000 || archive.Entries.Sum(x => x.Length) > 4L * 1024 * 1024 * 1024) return [];
            }
            Directory.CreateDirectory(folder);
            System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, folder);
            return Safe(() => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(x => Path.GetExtension(x).ToLowerInvariant() is ".msi" or ".msp")).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException) { return []; }
    }

    public RunResult RestorePatchCopy(string mspPath, string patchCode, string targetPath)
    {
        if (InstallerCachePatch(targetPath) is not { } target) return new(87, "That is not a place Windows keeps an update's saved file.");
        if (!string.Equals(Path.GetExtension(mspPath), ".msp", StringComparison.OrdinalIgnoreCase) || !File.Exists(mspPath)) return new(87, "That is not an update file.");
        // With administrator rights, the place a file goes and whose it is come from Windows Installer's own record of the update that lost its file. The request only names a candidate.
        var publisher = "";
        if (elevated)
        {
            if (patchRecords(patchCode) is not { } record || !string.Equals(Path.GetFullPath(record.File), target, StringComparison.OrdinalIgnoreCase))
                return new(87, "Windows Installer has no update waiting for a file at that place.");
            publisher = record.Publisher;
        }
        // Windows Installer applies this file with full rights the next time the program is repaired or updated, and its patch code proves nothing: anyone can write one into a file.
        // So a file from anywhere an ordinary program could have written it needs its publisher's signature, even in a folder the person chose.
        var guarded = elevated && !InstallerTrust.InProtectedPlace(mspPath);
        if (guarded && InstallerTrust.SignatureProblem(mspPath, publisher) is { } unsigned) return new(87, $"That update file {unsigned}, so it is not used with administrator rights.");
        if (!string.Equals(PackageHealth.ReadPatchCode(mspPath), patchCode, StringComparison.OrdinalIgnoreCase)) return new(87, "That update file is not the update Windows Installer registered.");
        // A usable file is never replaced: it is the one Windows Installer already trusts.
        if (File.Exists(target) && !PackageHealth.PatchDamaged(target, patchCode)) return new(183, "A usable file is already there.");
        var staged = target + ".tidywindow-new";
        try
        {
            File.Copy(mspPath, staged, true);
            // The copy sits in a folder only administrators can write to now, so nobody can swap it between these checks and the move below.
            if (!string.Equals(PackageHealth.ReadPatchCode(staged), patchCode, StringComparison.OrdinalIgnoreCase)) { DeleteStaged(staged); return new(87, "That update file is not the update Windows Installer registered."); }
            if (guarded && InstallerTrust.SignatureProblem(staged, publisher) is { } problem) { DeleteStaged(staged); return new(87, $"That update file {problem}, so it is not used with administrator rights."); }
            // Windows keeps its saved update files read-only, so a damaged one has to be made writable before it can be replaced, and the new one gets the same mark.
            if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
            File.Move(staged, target, true);
            File.SetAttributes(target, FileAttributes.ReadOnly | FileAttributes.Archive);
            // Noted so an Undo can take out this file, and only a file the helper itself put there.
            vault?.MarkStaged(target);
            return new(0, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteStaged(staged);
            return new(5, ex.Message);
        }
    }

    public RunResult RestoreMsiCopy(string msiPath, MsiProduct product, string targetPath)
    {
        if (InstallerCacheMsi(targetPath) is not { } target) return new(87, "That is not a place Windows keeps a program's saved installer.");
        if (!string.Equals(Path.GetExtension(msiPath), ".msi", StringComparison.OrdinalIgnoreCase) || !File.Exists(msiPath)) return new(87, "That is not an installer file.");
        // With administrator rights, where the file goes comes from Windows Installer's own record of the program's saved installer. The request only names a candidate and a place.
        if (elevated && (savedRecords(product) is not { Length: > 0 } recorded || !SamePath(recorded, target)))
            return new(87, "Windows Installer has no saved installer for that program waiting at that place.");
        var guarded = elevated && !InstallerTrust.InProtectedPlace(msiPath);
        if (guarded)
        {
            if (HasExternalCabinets(msiPath)) return new(87, "That installer file keeps its files in separate cabinet files beside it, in a folder anyone could change, so it is not used with administrator rights.");
            if (InstallerTrust.SignatureProblem(msiPath, product.Publisher) is { } unsigned) return new(87, $"That installer file {unsigned}, so it is not used with administrator rights.");
        }
        var registered = RegisteredPackageCode(product);
        if (!IsThisBuild(ReadPackage(msiPath), product, registered, out var why)) return new(87, why);
        // A usable file is never replaced: it is the one Windows Installer already trusts.
        if (File.Exists(target) && !PackageHealth.InstallerDamaged(target, product.Code, registered)) return new(183, "A usable file is already there.");
        var staged = target + ".tidywindow-new";
        try
        {
            File.Copy(msiPath, staged, true);
            // The copy sits in a folder only administrators can write to now, so nobody can swap it between these checks and the move below.
            if (!IsThisBuild(ReadPackage(staged), product, registered, out var again)) { DeleteStaged(staged); return new(87, again); }
            if (PackageHealth.InstallerDamaged(staged, product.Code, registered)) { DeleteStaged(staged); return new(87, "That installer file is damaged."); }
            if (guarded && InstallerTrust.SignatureProblem(staged, product.Publisher) is { } problem) { DeleteStaged(staged); return new(87, $"That installer file {problem}, so it is not used with administrator rights."); }
            // A damaged file that Windows or an earlier repair left read-only has to be made writable before it can be replaced.
            if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
            File.SetAttributes(staged, FileAttributes.Archive);
            File.Move(staged, target, true);
            // Noted so an Undo can take out this file, and only a file the helper itself put there.
            vault?.MarkStaged(target);
            return new(0, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteStaged(staged);
            return new(5, ex.Message);
        }
    }

    private static bool IsThisBuild(MsiPackageInfo? info, MsiProduct product, string? registered, out string why)
    {
        why = "";
        if (info is null || !string.Equals(info.ProductCode, product.Code, StringComparison.OrdinalIgnoreCase)) { why = "That installer file is for a different program."; return false; }
        // Windows Installer may have no package code for it; when it has one, the file has to be the very same build.
        if (registered is not null && info.PackageCode.Length > 0 && !string.Equals(registered, info.PackageCode.Trim(), StringComparison.OrdinalIgnoreCase)) { why = "That installer file is a different build of the program."; return false; }
        return true;
    }

    private static bool SamePath(string left, string right)
    {
        try { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>The <c>LocalPackage</c> Windows Installer's own records (which only administrators can change) name for a product: the machine's record, and the one for the account the product is installed for.</summary>
    private static string? ReadSavedRecord(MsiProduct product)
    {
        string packed;
        try { packed = InstallRepair.Pack(product.Code); } catch (ArgumentException) { return null; }
        var sids = new List<string> { MachineSid };
        if (product.Sid.StartsWith("S-1-", StringComparison.Ordinal) && !product.Sid.Contains('\\')) sids.Add(product.Sid);
        foreach (var sid in sids)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"{InstallerKey}\UserData\{sid}\Products\{packed}\InstallProperties");
                if (key?.GetValue("LocalPackage") is string { Length: > 0 } file) return file;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return null;
    }

    private const string MachineSid = "S-1-5-18";

    /// <summary>
    /// What Windows Installer's own records (which only administrators can change) say about an update that has lost its saved file: where the file belongs and who publishes a program
    /// that wears it. Null when there is no such update, which is also the answer for a patch code nobody registered.
    /// </summary>
    private static (string File, string Publisher)? ReadPatchRecord(string patchCode)
    {
        string packed;
        try { packed = InstallRepair.Pack(patchCode); } catch (ArgumentException) { return null; }
        var system = new WindowsInstallSystem();
        if (system.DeadPatches().FirstOrDefault(x => string.Equals(x.Patch, packed, StringComparison.OrdinalIgnoreCase)) is not { } dead) return null;
        var wearers = dead.Keys.Select(x => x.Split('\\')).Select(parts => Array.FindIndex(parts, part => part.Equals("Products", StringComparison.OrdinalIgnoreCase)) is var at and >= 0 && at + 1 < parts.Length ? parts[at + 1] : "")
            .Where(x => x.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var publisher = system.Products().FirstOrDefault(x => wearers.Contains(InstallRepair.Pack(x.Code)) && x.Publisher.Length > 0)?.Publisher ?? "";
        return (dead.File, publisher);
    }

    /// <summary>Removes a half-placed copy. A copy of a read-only file is read-only too, and could not be deleted otherwise.</summary>
    private static void DeleteStaged(string staged)
    {
        try
        {
            if (!File.Exists(staged)) return;
            File.SetAttributes(staged, FileAttributes.Normal);
            File.Delete(staged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The full path of an update file directly inside C:\Windows\Installer, or null for anything else. Resolving the path first keeps "..\" from walking out of it.</summary>
    internal static string? InstallerCachePatch(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer");
            return full.EndsWith(".msp", StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetDirectoryName(full), cache, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>The full path of a saved installer directly inside C:\Windows\Installer, or null for anything else: a path that resolves elsewhere, or one that goes through a link.</summary>
    internal string? InstallerCacheMsi(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var cache = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installerFolder));
            if (!full.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || !string.Equals(Path.GetDirectoryName(full), cache, StringComparison.OrdinalIgnoreCase)) return null;
            var folder = new DirectoryInfo(cache);
            if (folder.Exists && (folder.LinkTarget is not null || (folder.Attributes & FileAttributes.ReparsePoint) != 0)) return null;
            var file = new FileInfo(full);
            return file.Exists && (file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0) ? null : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyList<string> FilesIn(string folder)
    {
        var found = new List<string>();
        foreach (var directory in new[] { folder }.Concat(Safe(() => Directory.EnumerateDirectories(folder))))
            found.AddRange(Safe(() => Directory.EnumerateFiles(directory)).Where(x => Path.GetExtension(x).ToLowerInvariant() is ".msi" or ".exe"));
        return found.Take(400).ToList();
    }

    public IReadOnlyList<string> ExpandBundle(string exePath, string folder, string programName, string publisher)
    {
        // A setup program installs several parts with names of their own, so its details only have to carry the program's first word; its signer has to be the program's publisher.
        if (InstallerTrust.Problem(exePath, programName, publisher, wholeName: false) is not null) return [];
        Directory.CreateDirectory(folder);
        var result = RunSetup(exePath, TimeSpan.FromMinutes(10), false, "/layout", folder, "/quiet");
        return result.ExitCode == 0 ? Safe(() => Directory.EnumerateFiles(folder, "*.msi", SearchOption.AllDirectories)).ToList() : [];
    }

    public RunResult RestoreBundleCopy(string exePath, string programName, string publisher, string targetPath)
    {
        if (CachePath(targetPath) is not { } target) return new(87, "That is not a place Windows keeps a setup program.");
        // The whole name of the bundle has to be in the setup program's own details: this file will be run with administrator rights by Windows' own repair and uninstall of the bundle.
        if (InstallerTrust.Problem(exePath, programName, publisher, wholeName: true) is { } problem) return new(87, $"That setup program {problem}.");
        string original;
        try { original = FileVersionInfo.GetVersionInfo(exePath).OriginalFilename ?? ""; }
        catch (IOException) { return new(2, "The downloaded setup program could not be read."); }
        // Bundles are often built with a generic name inside (Setup.exe) and downloaded under the name the entry expects, so either one is enough.
        var wanted = Path.GetFileName(target);
        if (!string.Equals(original, wanted, StringComparison.OrdinalIgnoreCase) && !string.Equals(Path.GetFileName(exePath), wanted, StringComparison.OrdinalIgnoreCase))
            return new(87, $"That setup program is {(original.Length > 0 ? original : Path.GetFileName(exePath))}, not {wanted}.");
        var staged = target + ".tidywindow-new";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(exePath, staged, true);
            // The copy now sits in a folder only administrators can write to (for a Windows-wide bundle), so nobody can swap it between this check and the move below.
            if (InstallerTrust.Problem(staged, programName, publisher, wholeName: true) is { } again) { File.Delete(staged); return new(87, $"That setup program {again}."); }
            // The helper notes what it put there before it is there, so a copy it did not make is never one it takes out.
            vault?.MarkStaged(target);
            // A setup program that is there but empty or damaged is replaced; one a program or an earlier repair left read-only has to be made writable first.
            if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
            File.Move(staged, target, true);
            return new(0, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(staged); } catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
            return new(5, ex.Message);
        }
    }

    public bool RemoveCopy(string path)
    {
        if ((CachePath(path) ?? InstallerCachePatch(path) ?? InstallerCacheMsi(path)) is not { } target) return false;
        // The helper takes out only the files it put in; the app's own instance reaches only what this account may change.
        if (vault is not null && !vault.WasStaged(target)) return false;
        try
        {
            // An update file Windows or TidyWindow saved is read-only.
            if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
            File.Delete(target);
            var folder = Path.GetDirectoryName(target);
            if (InstallerCachePatch(target) is null && InstallerCacheMsi(target) is null && folder is not null && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            if (File.Exists(target)) return false;
            vault?.Unstage(target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The full path of a setup program inside one of the Package Cache folders this instance may change, or null for anything else: a path that resolves elsewhere
    /// ("..\" is resolved first), a folder merely named "Package Cache" somewhere else, or a path that goes through a link to somewhere else.
    /// </summary>
    internal string? CachePath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(full).Length <= 4) return null;
            var root = cacheRoots.Select(x => Path.TrimEndingDirectorySeparator(Path.GetFullPath(x))).FirstOrDefault(x => full.StartsWith(x + "\\", StringComparison.OrdinalIgnoreCase));
            return root is not null && !CrossesLink(full, root) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Whether the file, or any folder from the cache root down to it, is a link (a junction, a symbolic link, a mount point) that would carry a change somewhere else.</summary>
    private static bool CrossesLink(string full, string root)
    {
        var file = new FileInfo(full);
        if (file.Exists && (file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0)) return true;
        for (var folder = Path.GetDirectoryName(full); folder is not null && folder.Length >= root.Length; folder = Path.GetDirectoryName(folder))
        {
            var info = new DirectoryInfo(folder);
            if (info.Exists && (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)) return true;
            if (string.Equals(Path.TrimEndingDirectorySeparator(folder), root, StringComparison.OrdinalIgnoreCase)) break;
        }
        return false;
    }

    private static RunResult RunSetup(string exePath, TimeSpan timeout, bool shell, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(exePath) { UseShellExecute = shell, CreateNoWindow = !shell, WorkingDirectory = Path.GetDirectoryName(exePath) ?? "" };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            // Counted, but never tied to this process's job: a setup program half way through its work must be let finish if the app goes.
            using var lease = ChildProcesses.Begin();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("The setup program could not be started.");
            if (!process.WaitForExit(timeout)) { try { process.Kill(true); } catch (InvalidOperationException) { } return new(1460, "The setup program did not finish in time."); }
            return new(process.ExitCode, "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return new(1223, ex.Message); }
    }

    /// <summary>Repairing from the program's own saved copy: reinstall every file that is missing, or the same version or older (not only older), from that cache.</summary>
    internal const string SavedCopyFlags = "/femus";
    /// <summary>Repairing from another copy of the installer, which also re-caches it as the saved copy ("v").</summary>
    internal const string SourceFlags = "/fvemus";

    public RunResult Reinstall(string msiPath, MsiProduct product, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(Path.GetExtension(msiPath), ".msi", StringComparison.OrdinalIgnoreCase) || !File.Exists(msiPath)) return new(87, "That is not an installer file.");
        string full;
        try { full = Path.GetFullPath(msiPath); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return new(87, "That is not an installer file."); }
        // With administrator rights, a file is run only when nobody but an administrator could have put it where it is, or when it is signed by the program's publisher;
        // one in a folder the ordinary account can write to is copied into the helper's own folder and checked there before Windows Installer sees it (see RunStagedMsiExec).
        var guarded = elevated && !InstallerTrust.InProtectedPlace(full);
        if (guarded)
        {
            if (HasExternalCabinets(full)) return new(87, "That installer file keeps its files in separate cabinet files beside it, in a folder anyone could change, so it is not used with administrator rights.");
            if (InstallerTrust.SignatureProblem(full, product.Publisher) is { } problem) return new(87, $"That installer file {problem}, so it is not used with administrator rights.");
        }
        var info = ReadPackage(full);
        if (info is null || !string.Equals(info.ProductCode, product.Code, StringComparison.OrdinalIgnoreCase)) return new(87, "That installer file is for a different program.");
        // Windows Installer may have no package code for it; when it has one, the file has to be the very same build.
        if (RegisteredPackageCode(product) is { } registered && info.PackageCode.Length > 0 && !string.Equals(registered, info.PackageCode, StringComparison.OrdinalIgnoreCase))
            return new(87, "That installer file is a different build of the program.");

        ClearStaleRollbackFolders();

        // "v" runs from the original source and re-caches the package, which is what puts a lost saved copy back. The program's own saved copy is already the cache, and with "v"
        // Windows Installer insists on the original source (error 1706) that is usually gone, so a repair from the saved copy tries "/femus" first.
        // "e" (a file that is missing or an equal or older version) and not "o" (older only): a file damaged without its version header changing is answered with 0 under "o" and never put back,
        // and the .NET assemblies in the GAC are skipped under it as well. If that fails and the cached MSI carries its own embedded cabinets (#cab),
        // staging it under its registered PackageName lets "/fvemus" repair self-contained.
        var saved = !string.IsNullOrWhiteSpace(product.LocalPackage) && string.Equals(full, Path.GetFullPath(product.LocalPackage), StringComparison.OrdinalIgnoreCase);
        if (saved && !guarded)
        {
            var first = RunMsiExec(SavedCopyFlags, full, "/qn", cancellationToken);
            if (first.ExitCode is 0 or 3010 or 1641 or 1602 or 1601 || !HasEmbeddedCabinets(full))
                return first;
        }

        return RunStagedMsiExec(SourceFlags, full, product, guarded, cancellationToken);
    }

    /// <summary>One entry of a Windows Installer package's own <c>Property</c> table (<c>UpgradeCode</c>), or null when it cannot be read or has none.</summary>
    internal static string? ReadProperty(string path, string name)
    {
        if (MsiOpenDatabase(path, IntPtr.Zero, out var database) != 0) return null;
        try { return Property(database, name); }
        finally { MsiCloseHandle(database); }
    }

    /// <summary>Whether the MSI names cabinet files that sit beside it rather than inside it; what those hold is never checked by a signature on the MSI.</summary>
    internal static bool HasExternalCabinets(string path)
    {
        if (MsiOpenDatabase(path, IntPtr.Zero, out var database) != 0) return false;
        try { return ColumnValues(database, "SELECT `Cabinet` FROM `Media`").Any(x => x.Length > 0 && x[0] != '#'); }
        finally { MsiCloseHandle(database); }
    }

    private static RunResult RunMsiExec(string flags, string msiPath, string ui, CancellationToken cancellationToken, params string[] properties) =>
        Retrying(() => RunMsiExecOnce(flags, msiPath, ui, cancellationToken, properties), wait => cancellationToken.WaitHandle.WaitOne(wait));

    internal const string ServiceCrashed = "Windows Installer's own service stopped while it was working on this program.";

    /// <summary>Whether the install server wrote to the log before it went away: 1601 then means it crashed, not that it could not be reached.</summary>
    private static bool ServerWasRunning(string log)
    {
        try { return MsiLogDiagnosis.Decode(File.ReadAllBytes(log)).Contains("MSI (s)", StringComparison.Ordinal); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Runs Windows Installer again, a few times and a little later each time, when it never got to start: 1601 (its service could not be reached) and 1618 (another install is running). Nothing was changed in
    /// either case. A service that crashed on this very package (<see cref="ServiceCrashed"/>) would only crash again. <paramref name="stopped"/> waits, and answers whether the repair was stopped meanwhile.
    /// </summary>
    internal static RunResult Retrying(Func<RunResult> run, Func<TimeSpan, bool> stopped)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = run();
            if (result.ExitCode is not (1601 or 1618) || attempt == 4 || result.Output.Contains(ServiceCrashed, StringComparison.Ordinal)) return result;
            if (stopped(TimeSpan.FromSeconds(attempt * 2))) return new(1602, "The repair was stopped before Windows Installer finished.\n" + result.Output);
        }
    }

    private static RunResult RunMsiExecOnce(string flags, string msiPath, string ui, CancellationToken cancellationToken, string[] properties)
    {
        var log = Path.Combine(Path.GetTempPath(), "TidyWindow-repair-" + Guid.NewGuid().ToString("N")[..8] + ".log");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { flags, msiPath, ui, "/norestart", "/l*v", log }) start.ArgumentList.Add(argument);
        foreach (var prop in properties) start.ArgumentList.Add(prop);
        // Counted, but never tied to this process's job: a repair that is ended half way is rolled back at best, so it is let finish if the app goes.
        using var lease = ChildProcesses.Begin();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows Installer could not be started.");
        // Windows Installer does the work in its service and unwinds it when its client goes; ending the client and everything it started is how a stop is asked for.
        using var stop = cancellationToken.Register(() => End(process));
        if (!process.WaitForExit(TimeSpan.FromMinutes(20))) { End(process); return new(1460, "Windows Installer did not finish in 20 minutes.\nLog: " + log); }
        if (cancellationToken.IsCancellationRequested) return new(1602, "The repair was stopped before Windows Installer finished.\nLog: " + log);
        var result = new RunResult(process.ExitCode, "Log: " + log);
        if (result.ExitCode == 1601 && ServerWasRunning(log)) return new(1601, result.Output + "\n" + ServiceCrashed);
        if (result.ExitCode is not (0 or 3010 or 1641) && properties.Length == 0 && FailedOnRollbackFolder(log))
        {
            ClearStaleRollbackFolders();
            return RunMsiExec(flags, msiPath, ui, cancellationToken, "DISABLEROLLBACK=1");
        }
        // msiexec's own exit code is the client's. When the install server finished and reconfigured the product without rolling anything back, the repair worked.
        if (result.ExitCode == 1603 && ServerFinishedCleanly(log) is { } code)
            return new(code, result.Output + "\nWindows Installer's exit code said 1603, but its log shows the repair finished and the program was reconfigured without error.");
        // A custom action (a program the package runs itself) can fail with no window and work with one: run it once more with the progress bar showing, which asks nothing.
        // A repair that failed for want of the original installer is never run with a window: Windows would put up "browse for the installer" and wait for an answer. "-" keeps every other question away.
        if (result.ExitCode == 1603 && ui == "/qn" && CustomActionFailed(log))
        {
            var again = RunMsiExec(flags, msiPath, "/qb-", cancellationToken, properties);
            return new(again.ExitCode, again.Output + "\nIt failed with 1603 when run without a window, so it was run again with Windows Installer's progress bar showing.");
        }
        return result;
    }

    /// <summary>Whether the log shows a step the package runs itself (a custom action) failing: error 1721 to 1724, or an action that "returned actual error code".</summary>
    internal static bool CustomActionFailed(string logPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(logPath);
            var text = bytes.Length > 1 && (bytes[1] == 0 || (bytes[0] == 0xFF && bytes[1] == 0xFE)) ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
            return CustomActionError().IsMatch(text) && !SourceMissing().IsMatch(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:Error |Note: 1: )172[1-4]\b|returned actual error code \d+\b(?! but will be translated to success)")]
    private static partial System.Text.RegularExpressions.Regex CustomActionError();

    [System.Text.RegularExpressions.GeneratedRegex(@"Error 1706\b|SOURCEMGMT: Failed to resolve source")]
    private static partial System.Text.RegularExpressions.Regex SourceMissing();

    /// <summary>
    /// When the install server (<c>MSI (s)</c>) finished with 0 or 3010 and logged "reconfiguration success or error status: 0" with nothing rolled back, that code; otherwise null.
    /// The client (<c>MSI (c)</c>) can still report 1603 afterwards, for instance when the cached package was replaced and the old one is only deleted at the next restart.
    /// </summary>
    internal static int? ServerFinishedCleanly(string logPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(logPath);
            var text = bytes.Length > 1 && (bytes[1] == 0 || (bytes[0] == 0xFF && bytes[1] == 0xFE)) ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
            if (text.Contains("Error in rollback", StringComparison.Ordinal)) return null;
            if (!text.Contains("reconfiguration success or error status: 0", StringComparison.OrdinalIgnoreCase)) return null;
            var server = System.Text.RegularExpressions.Regex.Matches(text, @"MSI \(s\) [^\r\n]*MainEngineThread is returning (\d+)");
            if (server.Count == 0) return null;
            var last = int.Parse(server[^1].Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            return last is 0 or 3010 ? last : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException) { return null; }
    }

    internal static bool FailedOnRollbackFolder(string logPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(logPath);
            var text = bytes.Length > 1 && (bytes[1] == 0 || (bytes[0] == 0xFF && bytes[1] == 0xFE)) ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
            return text.Contains("Backup folder is created by user", StringComparison.Ordinal) && text.Contains("Error in rollback skipped", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>
    /// Runs <c>msiexec</c> with <c>v</c> against a copy staged under the product's registered <c>PackageName</c> when the file is in <c>C:\Windows\Installer</c>
    /// or has a different name on disk (such as a WinGet download), so Windows Installer's SecureRepair (<c>Error 1316</c>) and custom actions see the exact filename expected.
    /// </summary>
    /// <param name="guarded">The file lies where the ordinary account can write: it is always staged, into the helper's own folder, and the staged copy is checked again before it runs.</param>
    private RunResult RunStagedMsiExec(string flags, string msiPath, MsiProduct product, bool guarded, CancellationToken cancellationToken)
    {
        var full = Path.GetFullPath(msiPath);
        var wanted = RegisteredPackageName(product);
        var installerCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer").TrimEnd('\\') + "\\";
        var inCache = full.StartsWith(installerCache, StringComparison.OrdinalIgnoreCase);
        var needsRename = wanted is not null && !string.Equals(Path.GetFileName(full), wanted, StringComparison.OrdinalIgnoreCase);
        if (!inCache && !needsRename && !guarded) return RunMsiExec(flags, full, "/qn", cancellationToken);

        var stageDir = Path.Combine(guarded && vault is not null ? vault.Stage : Path.GetTempPath(), "TidyWindow-stage-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(stageDir);
            var staged = Path.Combine(stageDir, wanted ?? Path.GetFileName(full));
            File.Copy(full, staged, true);
            if (guarded)
            {
                // The copy now sits where only administrators can write, so what was checked is what runs.
                if (InstallerTrust.SignatureProblem(staged, product.Publisher) is { } problem) return new(87, $"That installer file {problem}, so it is not used with administrator rights.");
                if (ReadPackage(staged) is not { } copy || !string.Equals(copy.ProductCode, product.Code, StringComparison.OrdinalIgnoreCase)) return new(87, "That installer file is for a different program.");
            }
            else if (!inCache && Path.GetDirectoryName(full) is { Length: > 0 } sourceDir)
            {
                foreach (var cab in Safe(() => Directory.EnumerateFiles(sourceDir, "*.cab")))
                {
                    var destCab = Path.Combine(stageDir, Path.GetFileName(cab));
                    if (!CreateHardLink(destCab, cab, IntPtr.Zero)) File.Copy(cab, destCab, true);
                }
            }
            return RunMsiExec(flags, staged, "/qn", cancellationToken);
        }
        finally
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Removes an orphaned <c>C:\Config.Msi</c> (or <c>C:\Windows\Installer\Config.Msi</c>) left behind with locked permissions when no install is active.
    /// When <c>C:\Config.Msi</c> pre-exists with broken ACLs, <c>msi.dll</c> logs <c>Backup folder is created by user</c> / <c>Note: 1: 2265 ... -2147287035</c>
    /// and rolls back any repair that backs up files at the end of <c>InstallFinalize</c> with exit code 1603.
    /// </summary>
    internal static void ClearStaleRollbackFolders()
    {
        if (IsInstallerBusy()) return;
        try
        {
            using var inProgress = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\InProgress");
            if (inProgress is not null) return;
            // Saved rollback information that Windows Installer still lists is what an interrupted install would be undone from: the Repair scan never offers to remove it, and neither does this.
            using var rollback = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Rollback");
            if (rollback is not null) return;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return; }

        var drive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\', '/') + @"\";
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var folder in new[] { Path.Combine(drive, "Config.Msi"), Path.Combine(windows, "Installer", "Config.Msi") })
        {
            if (!Directory.Exists(folder)) continue;
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(folder, false);
                    continue;
                }
                // A tree with a link in it is left for the person: deleting through it could reach somewhere else.
                if (HoldsLink(folder)) continue;
                File.SetAttributes(folder, FileAttributes.Normal);
                Directory.Delete(folder, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (!Directory.Exists(folder)) continue;

            UnlockRollbackFolder(folder);
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) { Directory.Delete(folder, false); continue; }
                if (HoldsLink(folder)) continue;
                Directory.Delete(folder, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Whether the folder, or anything under it, is a link to somewhere else. Nothing is followed to find out, and a folder that cannot be looked into counts as holding one.</summary>
    internal static bool HoldsLink(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            return info.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
                .Any(x => x.LinkTarget is not null || (x.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return true; }
    }

    private static void End(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }

    internal static void UnlockRollbackFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        // Anyone can make a folder at the root of the drive. Ownership and permissions are only ever changed below one that is a plain tree: a link anywhere
        // in it would carry the change to wherever the link points.
        if (HoldsLink(folder)) return;
        if (OperatingSystem.IsWindows()) RegistryNative.EnablePrivileges();
        Run("takeown.exe", "/F", folder, "/A");
        Run("icacls.exe", folder, "/grant", "*S-1-5-32-544:F", "*S-1-5-18:F", "/C", "/Q");
        Run("takeown.exe", "/F", folder, "/A", "/R", "/D", "Y");
        Run("icacls.exe", folder, "/setowner", "*S-1-5-32-544", "/T", "/C", "/Q");
        Run("icacls.exe", folder, "/grant", "*S-1-5-32-544:F", "*S-1-5-18:F", "/T", "/C", "/Q");
        try
        {
            var info = new DirectoryInfo(folder);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return;
            info.Attributes = FileAttributes.Normal;
            foreach (var entry in info.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                try { entry.Attributes = FileAttributes.Normal; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsInstallerBusy()
    {
        try
        {
            if (Mutex.TryOpenExisting(@"Global\_MSIExecute", out var mutex)) { mutex.Dispose(); return true; }
        }
        catch (UnauthorizedAccessException) { return true; }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or IOException) { }
        return InstallTransactionActive();
    }

    /// <summary>Where Windows Installer keeps what a multi-package install (a bundle, Windows Update) has done so far, for as long as the transaction lasts.</summary>
    internal static string TransactionFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer", "inprogressinstallinfo.ipi");

    /// <summary>
    /// Whether a multi-package install is between its packages, which the installer's mutex does not show: the transaction's file is held open (a sharing or lock violation),
    /// or was written in the last ten minutes. An older one is a crash's leftover, which must not keep repairs away for good.
    /// </summary>
    internal static bool InstallTransactionActive(string? path = null, DateTime? utcNow = null)
    {
        path ??= TransactionFile;
        try
        {
            if (!File.Exists(path)) return false;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.ReadByte();
            }
            // ERROR_SHARING_VIOLATION (0x80070020) and ERROR_LOCK_VIOLATION (0x80070021).
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33) { return true; }
            return (utcNow ?? DateTime.UtcNow) - File.GetLastWriteTimeUtc(path) < TimeSpan.FromMinutes(10);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public bool StopInstallerService()
    {
        Run("sc.exe", "stop", "msiserver");
        for (var i = 0; i < 20; i++)
        {
            var state = ServiceState();
            if (state is "STOPPED") return true;
            Thread.Sleep(1000);
        }
        // A service stuck stopping is ended by force, only ever this one, only when it is its own process.
        Run("taskkill.exe", "/F", "/FI", "SERVICES eq msiserver");
        Thread.Sleep(1500);
        return ServiceState() is "STOPPED";
    }

    public bool EnableInstallerService()
    {
        // Only this one service, only to start on demand (what Windows ships it as); nothing in the request chooses either.
        if (ServiceStart() is 4) Run("sc.exe", "config", "msiserver", "start=", "demand");
        return ServiceStart() is 2 or 3;
    }

    /// <summary>The Windows Installer service's start type (2 automatic, 3 on demand, 4 disabled), or null when it cannot be read.</summary>
    public static int? ServiceStart()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\msiserver");
            return key?.GetValue("Start") is int start ? start : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    public bool EndInstallerProcess(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            // The id could have been reused since the scan, and the copy in session 0 is the Windows Installer service itself, which StopInstallerService handles and this never ends.
            if (!string.Equals(process.ProcessName, "msiexec", StringComparison.OrdinalIgnoreCase) || process.SessionId == 0) return false;
            process.Kill();
            return process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>START_PENDING, STOP_PENDING, RUNNING, STOPPED, or null when it cannot be read.</summary>
    public static string? ServiceState()
    {
        var output = Run("sc.exe", "query", "msiserver");
        foreach (var state in new[] { "START_PENDING", "STOP_PENDING", "CONTINUE_PENDING", "PAUSE_PENDING", "RUNNING", "STOPPED" })
            if (output.Contains(state, StringComparison.Ordinal)) return state;
        return null;
    }

    private static string Run(string file, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null) return "";
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit(30000);
            return text;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return ""; }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out IntPtr database);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(IntPtr database, string query, out IntPtr view);

    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(IntPtr view, IntPtr record);

    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(IntPtr view, out IntPtr record);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetString(IntPtr record, uint field, StringBuilder value, ref uint length);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetSummaryInformation(IntPtr database, string? path, uint updates, out IntPtr summary);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiSummaryInfoGetProperty(IntPtr summary, uint property, ref uint type, ref int number, ref long time, StringBuilder text, ref uint length);

    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
