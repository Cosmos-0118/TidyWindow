using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>The real PC: the installed-programs list in the registry, Windows Installer's own database, and the processes that run installs.</summary>
/// <param name="genuineFiles">Where to keep the list of program files that were read in full and found to be what their maker signed, so the next run need not read them again; null keeps none.</param>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsInstallSystem(string? genuineFiles = null) : IInstallSystem
{
    private const string Installer = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer";
    private const string MachineSid = "S-1-5-18";
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Wow64Uninstall = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly string[] UpdateTypes = ["Update", "Hotfix", "Security Update", "Update Rollup", "Service Pack"];

    public IReadOnlyList<UninstallEntry> Entries()
    {
        var entries = new List<UninstallEntry>();
        foreach (var (hive, prefix) in new[] { (RegistryHive.LocalMachine, "HKLM"), (RegistryHive.CurrentUser, "HKCU") })
        foreach (var path in new[] { Uninstall, Wow64Uninstall })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var list = root.OpenSubKey(path);
                if (list is null) continue;
                foreach (var name in list.GetSubKeyNames())
                {
                    try
                    {
                        using var key = list.OpenSubKey(name);
                        if (key is null) continue;
                        var parent = Text(key, "ParentKeyName");
                        entries.Add(new($@"{prefix}\{path}\{name}", Text(key, "DisplayName"), Text(key, "DisplayVersion"), Text(key, "Publisher"),
                            Text(key, "UninstallString"), Text(key, "QuietUninstallString"), Text(key, "InstallLocation"), Text(key, "DisplayIcon"),
                            Flag(key, "WindowsInstaller"), Flag(key, "SystemComponent"), Flag(key, "NoRemove"),
                            parent.Length > 0 || Array.Exists(UpdateTypes, x => string.Equals(x, Text(key, "ReleaseType"), StringComparison.OrdinalIgnoreCase)), Text(key, "BundleProviderKey"), Text(key, "InstallSource"),
                            Text(key, "WinGetPackageIdentifier"), string.Equals(Text(key, "WinGetInstallerType"), "portable", StringComparison.OrdinalIgnoreCase)));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return entries;
    }

    private static string Text(RegistryKey key, string name) => key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
    private static bool Flag(RegistryKey key, string name)
    {
        try { return Convert.ToInt32(key.GetValue(name) ?? 0) == 1; }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException) { return false; }
    }

    public IReadOnlyList<MsiProduct> Products()
    {
        var products = new List<MsiProduct>();
        var code = new StringBuilder(40);
        var sid = new StringBuilder(256);
        for (uint index = 0; ; index++)
        {
            uint sidLength = (uint)sid.Capacity;
            code.Clear(); sid.Clear();
            var result = MsiEnumProductsEx(null, null, AllContexts, index, code, out var context, sid, ref sidLength);
            if (result == NoMoreItems) break;
            if (result != 0) continue;
            var product = code.ToString();
            products.Add(new(product, context == MachineContext ? "Machine" : context == UserContext ? "User" : "Managed", sid.ToString(), Info(product, sid.ToString(), context, "ProductName") ?? "", Info(product, sid.ToString(), context, "LocalPackage"), Info(product, sid.ToString(), context, "Publisher") ?? ""));
        }
        return products;
    }

    private static string? Info(string product, string sid, int context, string property)
    {
        uint length = 1024;
        var value = new StringBuilder((int)length);
        var result = MsiGetProductInfoEx(product, context == MachineContext ? null : sid, context, property, value, ref length);
        if (result == MoreData) { value = new StringBuilder((int)length + 1); length++; result = MsiGetProductInfoEx(product, context == MachineContext ? null : sid, context, property, value, ref length); }
        return result == 0 ? value.ToString() : null;
    }

    public int ProductState(string code) => MsiQueryProductState(code);

    // The package code Windows Installer registered is checked too: a saved copy that is another build of the same program (or an installer copied over it) is as useless to a repair as an empty one.
    public bool SavedCopyDamaged(MsiProduct product) =>
        !string.IsNullOrWhiteSpace(product.LocalPackage) && FileExists(product.LocalPackage) && PackageHealth.InstallerDamaged(product.LocalPackage, product.Code, new WindowsInstallerOps().RegisteredPackageCode(product));

    public bool UninstallerDamaged(string path)
    {
        try
        {
            var extension = Path.GetExtension(path);
            if (BinaryFiles.Contains(extension, StringComparer.OrdinalIgnoreCase)) return ProgramBinary.Read(path).Damaged;
            // A link is never judged by its bytes.
            return extension.Equals(".msi", StringComparison.OrdinalIgnoreCase) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && PackageHealth.BadShape(path);
        }
        // A file that cannot be read right now (in use, no permission, gone) is not called damaged: calling a working program broken is worse than missing a broken one.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public bool InnoDataDamaged(string path)
    {
        try { return new FileInfo(path) is { Exists: true, Length: < 64 }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public bool InstallerServiceDisabled() => WindowsInstallerOps.ServiceStart() is 4;

    public bool RefusesWithoutVisualStudio(MsiProduct product) =>
        !string.IsNullOrWhiteSpace(product.LocalPackage) && FileExists(product.LocalPackage) && PackageHealth.RefusesWithoutVisualStudio(product.LocalPackage);

    /// <summary>Product keys Windows Installer has, that its own list of products does not include: the half of a record that an interrupted repair leaves.</summary>
    public IReadOnlyList<MsiProduct> Ghosts()
    {
        var known = new HashSet<string>(Products().Select(x => InstallRepair.Pack(x.Code)), StringComparer.OrdinalIgnoreCase);
        var me = CurrentSid();
        var found = new Dictionary<string, MsiProduct>(StringComparer.OrdinalIgnoreCase);

        void Add(string packed, string context, string sid, string name)
        {
            if (!PackedCode().IsMatch(packed) || known.Contains(packed) || found.ContainsKey(packed)) return;
            found[packed] = new(InstallRepair.Unpack(packed), context, sid, name, null);
        }

        // Only this account's own records and the machine's are looked at: another user's programs are not listed by Windows Installer without administrator rights,
        // so they would all look half-registered.
        var places = new List<(RegistryKey Hive, string Products, string? Features, string Context, string Sid)>
        {
            (Registry.LocalMachine, @"SOFTWARE\Classes\Installer\Products", @"SOFTWARE\Classes\Installer\Features", "Machine", ""),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Installer\Products", @"SOFTWARE\Microsoft\Installer\Features", "User", me),
            (Registry.CurrentUser, @"SOFTWARE\Classes\Installer\Products", @"SOFTWARE\Classes\Installer\Features", "User", me),
            (Registry.LocalMachine, $@"{Installer}\Managed\{me}\Installer\Products", $@"{Installer}\Managed\{me}\Installer\Features", "Managed", me)
        };
        foreach (var (hive, products, features, context, sid) in places)
        {
            try
            {
                using var list = hive.OpenSubKey(products);
                foreach (var name in list?.GetSubKeyNames() ?? [])
                {
                    using var key = list!.OpenSubKey(name);
                    Add(name, context, sid, key?.GetValue("ProductName") as string ?? "");
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
            // A features key outliving its product's key is what an undo that failed on the key's permissions leaves.
            try
            {
                using var list = features is null ? null : hive.OpenSubKey(features);
                foreach (var name in list?.GetSubKeyNames() ?? []) Add(name, context, sid, "");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }

        // The other half: the product's data survives where its registration is gone, so Windows Installer's own list never shows it.
        foreach (var (sid, context) in new[] { (MachineSid, "Machine"), (me, "User") })
        {
            if (sid.Length == 0) continue;
            try
            {
                using var list = Registry.LocalMachine.OpenSubKey($@"{Installer}\UserData\{sid}\Products");
                foreach (var name in list?.GetSubKeyNames() ?? [])
                {
                    // Only a key that holds the program's install properties was ever a program; some drivers leave a bare features list here that nothing reads.
                    using var key = list!.OpenSubKey($@"{name}\InstallProperties");
                    if (key is not null) Add(name, context, context == "Machine" ? "" : sid, key.GetValue("DisplayName") as string ?? "");
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return [.. found.Values];
    }

    [GeneratedRegex("^[0-9A-Fa-f]{32}$")]
    private static partial Regex PackedCode();

    // ---- The component lists, read once per scan ----

    // One index per account. Scans of the Problems and Leftovers tabs and the uninstall recovery share them, and may run at the same time.
    private readonly ConcurrentDictionary<string, Lazy<ComponentIndex>> components = new(StringComparer.OrdinalIgnoreCase);
    private ConcurrentDictionary<string, bool> orphans = new(StringComparer.OrdinalIgnoreCase);
    private ConcurrentDictionary<string, string> onPath = new(StringComparer.OrdinalIgnoreCase);
    private ConcurrentDictionary<string, bool> inWindows = new(StringComparer.OrdinalIgnoreCase);

    private int recalled;

    public void EndScan() { if (genuineFiles is not null) ProgramBinary.Remember(genuineFiles); }

    public void BeginScan()
    {
        if (genuineFiles is not null && Interlocked.Exchange(ref recalled, 1) == 0) ProgramBinary.Recall(genuineFiles);
        // The registry says when a list changed; one that did not is as good as read again.
        foreach (var entry in components)
            if (entry.Value.IsValueCreated && entry.Value.Value.Changed && components.TryRemove(entry)) entry.Value.Value.Dispose();
        orphans = new(StringComparer.OrdinalIgnoreCase); onPath = new(StringComparer.OrdinalIgnoreCase); inWindows = new(StringComparer.OrdinalIgnoreCase);
        lock (studioGate) { studioRead = false; studioRecords = null; }
    }

    private ComponentIndex ComponentsOf(string sid) =>
        components.GetOrAdd(sid, static name => new(() => ComponentIndex.Read(Registry.LocalMachine, $@"{Installer}\UserData\{name}\Components"))).Value;

    private static string AccountOf(MsiProduct product) => string.Equals(product.Context, "Machine", StringComparison.OrdinalIgnoreCase) || product.Sid.Length == 0 ? MachineSid : product.Sid;

    public bool ProductFilesPresent(MsiProduct product)
    {
        // Windows Installer's own answer first: it is one call, against a registry walk.
        if (Info(product.Code, product.Sid, ContextOf(product.Context), "InstallLocation") is { Length: > 0 } location && Directory.Exists(location)) return true;
        foreach (var path in ComponentsOf(AccountOf(product)).PathsOf(InstallRepair.Pack(product.Code)))
            // A component's key path is a file or folder, or a registry value ("01:\Software\Vendor\App\Value"). A program whose components all have registry key paths is still there when they are.
            if (ComponentIndex.FileOf(path) is { } file ? File.Exists(file) || Directory.Exists(file) : RegistryValuePresent(path)) return true;
        return false;
    }

    private static readonly string[] BinaryFiles = [".exe", ".dll", ".ocx", ".sys", ".scr", ".cpl", ".pyd"];

    // Installers unpack helpers in a Temp folder and never clean up the record of them, so those are not part of the program.
    public ProductFiles FilesOf(MsiProduct product)
    {
        var all = ComponentsOf(AccountOf(product)).PathsOf(InstallRepair.Pack(product.Code)).Select(ComponentIndex.FileOf).OfType<string>()
            .Where(x => !x.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var files = all.Where(x => Array.Exists(BinaryFiles, extension => x.EndsWith(extension, StringComparison.OrdinalIgnoreCase))).ToList();
        // A package of headers, fonts or scripts is judged only as a whole: people do edit and delete those one by one, but one with none of its files left is gone.
        if (files.Count == 0) return all.Count > 0 && all.All(FileGone) ? new(all.Count, all) : new(0, []);
        List<string> gone = [], damaged = [], recent = [], touched = [];
        var there = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in files.GroupBy(x => Path.GetDirectoryName(x) ?? "", StringComparer.OrdinalIgnoreCase)) if (Look(folder.Key, [.. folder], gone, damaged, recent, touched)) there.Add(folder.Key);
        damaged.AddRange(recent.Take(MostRecent).Where(UninstallerDamaged));
        damaged.AddRange(touched.Take(MostRecent).Except(damaged, StringComparer.OrdinalIgnoreCase).Where(Altered).ToList());
        // A script is only ever missing: an empty one can be meant to be (__init__.py), and people do edit them.
        var scripts = all.Where(InstallRepair.IsScript).ToList();
        foreach (var folder in scripts.GroupBy(x => Path.GetDirectoryName(x) ?? "", StringComparer.OrdinalIgnoreCase)) if (Look(folder.Key, [.. folder], gone, [], [], [])) there.Add(folder.Key);
        // Its other files (scripts, data) are not judged one by one either, but a program that lost whole folders of them is not the program any more: Python without its library starts and can do nothing.
        // A developer kit has thousands of folders of nothing but headers, which would cost more than everything else here and stop no program.
        var rest = all.GroupBy(x => Path.GetDirectoryName(x) ?? "", StringComparer.OrdinalIgnoreCase).Where(x => !there.Contains(x.Key)).ToList();
        var others = rest.Count > MostFolders ? [] : rest.Where(x => FolderGone(x.Key)).SelectMany(x => x).ToList();
        if (others.Count < 20 || others.Count * 10 < all.Count) return new(files.Count + scripts.Count, gone) { Damaged = damaged };
        return new(all.Count, [.. gone.Union(others, StringComparer.OrdinalIgnoreCase)]) { Damaged = damaged };
    }

    private bool FolderGone(string folder) => folder.Length > 3 && !FolderExists(folder) && FileGone(folder);

    /// <summary>How many of a product's recent files are opened and folders without programs are asked about, and for how long a file counts as recent.</summary>
    private const int MostRecent = 500, MostFolders = 100;
    private static readonly TimeSpan Recently = TimeSpan.FromDays(30);

    // Tens of thousands of files sit in a few thousand folders: listing a folder once answers for all of them in a sixth of the time. A list only ever clears a file; one it does not name is asked about by itself.
    // The list also says how big a file is and when it was written, for nothing: an empty program is broken, and one written lately is worth opening. Opening all of them would take most of a minute on a cold PC,
    // and what a crash or a full disk breaks is what was being written then.
    // Returns whether the folder is certainly there.
    private bool Look(string folder, List<string> files, List<string> gone, List<string> damaged, List<string> recent, List<string> touched)
    {
        var (since, listed) = (DateTimeOffset.UtcNow - Recently, false);
        void Judge(string path, long length, bool lately, bool changed)
        {
            if (changed && length > 0) touched.Add(path);
            if (length == 0) { if (UninstallerDamaged(path)) damaged.Add(path); }
            else if (lately) recent.Add(path);
        }
        if (files.Count >= 4)
            try
            {
                var there = new Dictionary<string, (long Length, bool Lately, bool Changed)>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, length, lately, changed) in new System.IO.Enumeration.FileSystemEnumerable<(string, long, bool, bool)>(folder,
                    (ref System.IO.Enumeration.FileSystemEntry x) => (x.FileName.ToString(), x.Length, x.CreationTimeUtc > since || x.LastWriteTimeUtc > since, x.LastWriteTimeUtc > x.CreationTimeUtc.AddSeconds(2)), new EnumerationOptions { AttributesToSkip = 0 })) there[name] = (length, lately, changed);
                listed = true;
                files.RemoveAll(x => { if (!there.TryGetValue(Path.GetFileName(x), out var found)) return false; Judge(x, found.Length, found.Lately, found.Changed); return true; });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        foreach (var path in files)
        {
            if (FileGone(path)) { gone.Add(path); continue; }
            try { if (new FileInfo(path) is { Exists: true } file) Judge(path, file.Length, file.CreationTimeUtc > since || file.LastWriteTimeUtc > since, file.LastWriteTimeUtc > file.CreationTimeUtc.AddSeconds(2)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            listed = true;
        }
        return listed;
    }

    public IReadOnlyList<string> LibrariesOf(string program) => ProgramBinary.Read(program).Imports;

    public bool Altered(string path) => ProgramBinary.Altered(path);

    public bool? Is64Bit(string program) => ProgramBinary.Read(program).Machine switch { 0x8664 => true, 0x14C => false, _ => null };

    // On 64-bit Windows the 32-bit libraries are in SysWOW64. On ARM, System32 serves 64-bit Intel programs as well, from files of its own kind.
    public bool LibraryInWindows(string library, bool bits64) => FileExists(Path.Combine(Windows, bits64 || !Environment.Is64BitOperatingSystem ? "System32" : "SysWOW64", library));

    public string? ReadSmallText(string path)
    {
        try { return new FileInfo(path) is { Exists: true, Length: < 1024 * 1024 } ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public IReadOnlyList<(string Name, Version Version)> DotNetRuntimes(bool bits64)
    {
        var part = bits64 ? "x64" : "x86";
        var roots = new List<string?>
        {
            Environment.GetEnvironmentVariable("DOTNET_ROOT"), Environment.GetEnvironmentVariable("DOTNET_ROOT_" + part.ToUpperInvariant()), bits64 ? null : Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)"),
            Path.Combine(Environment.GetFolderPath(bits64 ? Environment.SpecialFolder.ProgramFiles : Environment.SpecialFolder.ProgramFilesX86), "dotnet")
        };
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = root.OpenSubKey($@"SOFTWARE\dotnet\Setup\InstalledVersions\{part}");
            roots.Add(key?.GetValue("InstallLocation") as string);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        var found = new List<(string, Version)>();
        foreach (var root in roots.OfType<string>().Where(x => x.Length > 3).Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var framework in FoldersIn(Path.Combine(root, "shared")))
                foreach (var version in FoldersIn(framework))
                    if (Version.TryParse(Path.GetFileName(version).Split('-')[0], out var parsed)) found.Add((Path.GetFileName(framework), parsed));
        return found;
    }

    public IReadOnlyList<BrokenStoreApp> BrokenStoreApps() => StoreApps.Broken(InstallRepair.Workers);

    public IReadOnlyList<PythonPip> PythonPips() => Core.PythonPips.All();

    public IReadOnlyList<ServiceProgram> ServicePrograms()
    {
        var found = new List<ServiceProgram>();
        try
        {
            using var list = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            foreach (var name in list?.GetSubKeyNames() ?? [])
                try
                {
                    using var key = list!.OpenSubKey(name);
                    // Only a program of its own (0x10) or one shared by a few services (0x20): not a driver, and not the copies Windows makes for each person at sign-in (0xC0).
                    if (key?.GetValue("Type") is not int type || (type & 0x30) == 0 || (type & 0xC0) != 0 || key.GetValue("DeleteFlag") is not null) continue;
                    if (ServiceFile(Text(key, "ImagePath")) is not { } program) continue;
                    // A name that is a pointer into a library ("@tapisrv.dll,-10100") is only ever Windows' own.
                    var title = Text(key, "DisplayName");
                    found.Add(new(name, title.Length == 0 || title[0] == '@' ? name : title, program, key.GetValue("Start") is 4));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return found;
    }

    /// <summary>The program a service's command runs. An unquoted path with spaces may name several; the first that is there is it, and otherwise the text up to ".exe".</summary>
    internal static string? ServiceFile(string command)
    {
        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.StartsWith(@"\??\", StringComparison.Ordinal)) text = text[4..];
        else if (text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) text = Path.Combine(Windows, text[12..]);
        var named = InstallRepair.Candidates(text).Where(x => x.Length > 3 && x[1] == ':').ToList();
        var program = named.FirstOrDefault(File.Exists) ?? named.FirstOrDefault(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        try { return program is null ? null : Path.GetFullPath(program); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    // Windows keeps several versions of these side by side and picks one by the program's manifest, so a name alone does not say whether it is there.
    [GeneratedRegex(@"^(?:msvc[rpm]\d{2}|mfc\d{2}|atl\d{2}|vcomp\d{2}|gdiplus|comctl32)u?\.dll$", RegexOptions.IgnoreCase)]
    private static partial Regex SideBySide();

    public bool LibraryElsewhere(string program, string library)
    {
        // Nearly every library asked about is one of Windows' own few, so what was found there is remembered until the next scan.
        if (inWindows.ContainsKey(library)) return true;
        if (new[] { "System32", "SysWOW64", "", "System32\\downlevel" }.Any(x => FileExists(Path.Combine(Windows, x, library)))) { inWindows[library] = true; return true; }
        if (SideBySide().IsMatch(library) || FindOnPath(library) is not null) return true;
        // A program can be registered with folders of its own to look in, and one that carries a private copy in a subfolder is left to know how to find it.
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            try
            {
                using var key = hive.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{Path.GetFileName(program)}");
                if (key?.GetValue("Path") is string folders && folders.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(x => FileExists(Path.Combine(Expand(x.Trim().Trim('"')), library)))) return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException) { }
        return ContainsFile(Path.GetDirectoryName(program) ?? "", library);
    }

    public IReadOnlyList<string> PortableFiles(UninstallEntry entry)
    {
        var folder = Expand(entry.InstallLocation.Trim().Trim('"'));
        try
        {
            if (folder.Length == 0 || Directory.EnumerateFiles(folder, "*.db").FirstOrDefault(x => string.Equals(Path.GetFileNameWithoutExtension(x), entry.KeyName, StringComparison.OrdinalIgnoreCase)) is not { } record) return [];
            using var db = SqliteDb.OpenReadOnly(record);
            // A file WinGet unpacked by itself (1), a folder of them (2), and the commands it made (3), each of which names the program file it starts. Whether the command's own link could be made is another matter.
            var rows = db?.Query("SELECT filetype, filepath, symlinktarget FROM portable") ?? [];
            return [.. rows.Select(x => x[0] switch { "1" => x[1], "3" => x[2], _ => null }).OfType<string>().Where(x => x.Length > 3 && x[1] == ':').Select(Path.GetFullPath)
                .Where(x => BinaryFiles.Contains(Path.GetExtension(x), StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return []; }
    }

    public IReadOnlyList<string> FoldersIn(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetDirectories(folder) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    public IReadOnlyList<(string File, string Code)> OwnersOf(IReadOnlyCollection<string> files) =>
        files.Count == 0 ? [] : [.. new[] { MachineSid, CurrentSid() }.Where(x => x.Length > 0).SelectMany(sid => ComponentsOf(sid).OwnersOf(files)).Select(x => (x.File, InstallRepair.Unpack(x.Product))).Distinct()];

    public bool FileGone(string path)
    {
        if (File.Exists(path)) return false;
        // "Exists" also says no when Windows will not answer (no permission, a drive that is not plugged in); only its own "not found" counts.
        try { File.GetAttributes(path); return false; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return DriveAvailable(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public bool ContainsFile(string folder, string fileName)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = 0 };
        try { return Directory.Exists(folder) && Directory.EnumerateFiles(folder, fileName, options).Any(); }
        // A folder that cannot be looked through may hold it.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    /// <summary>
    /// Whether the registry value a component names as its key path is there. The two characters before ":\" are hex: the low bits pick the hive
    /// (0 classes root, 1 current user, 2 local machine, 3 users) and 0x20 means the 64-bit view.
    /// </summary>
    internal static bool RegistryValuePresent(string path)
    {
        if (path.Length < 5 || path[2] != ':' || path[3] != '\\' || !int.TryParse(path[..2], System.Globalization.NumberStyles.AllowHexSpecifier, null, out var code)) return false;
        var hive = (code & 0x0F) switch { 0 => RegistryHive.ClassesRoot, 1 => RegistryHive.CurrentUser, 2 => RegistryHive.LocalMachine, 3 => RegistryHive.Users, _ => (RegistryHive?)null };
        if (hive is null) return false;
        var rest = path[4..];
        var cut = rest.LastIndexOf('\\');
        var key = cut < 0 ? rest : rest[..cut];
        var value = cut < 0 ? "" : rest[(cut + 1)..];
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive.Value, (code & 0x20) != 0 ? RegistryView.Registry64 : RegistryView.Registry32);
            using var opened = root.OpenSubKey(key);
            return opened is not null && (value.Length == 0 || opened.GetValue(value) is not null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException) { return false; }
    }

    private static int ContextOf(string context) => string.Equals(context, "Machine", StringComparison.OrdinalIgnoreCase) ? MachineContext : string.Equals(context, "User", StringComparison.OrdinalIgnoreCase) ? UserContext : ManagedContext;

    public bool BundleHasChildren(string bundleId)
    {
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var list = hive.OpenSubKey(@"SOFTWARE\Classes\Installer\Dependencies");
                foreach (var name in list?.GetSubKeyNames() ?? [])
                {
                    if (name.Length != 38 || name[0] != '{') continue;
                    using var dependent = list!.OpenSubKey($@"{name}\Dependents\{bundleId}");
                    if (dependent is not null && ProductState(name) != InstallRepair.Unknown) return true;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return false;
    }

    private static string CurrentSid() => System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";

    /// <summary>Upgrade-code links to a product that Windows Installer does not know and that has no record in any place this account can see.</summary>
    public IReadOnlyList<ValueRef> DanglingLinks()
    {
        var links = new List<ValueRef>();
        var me = CurrentSid();
        // Every place an upgrade code lists the products that carry it, for the machine, this account, and the programs an administrator installed for it.
        var roots = new List<(RegistryKey Hive, string Name, string Path)>
        {
            (Registry.LocalMachine, "HKLM", @"SOFTWARE\Classes\Installer\UpgradeCodes"),
            (Registry.LocalMachine, "HKLM", $@"{Installer}\UpgradeCodes"),
            (Registry.LocalMachine, "HKLM", $@"{Installer}\Managed\{me}\Installer\UpgradeCodes"),
            (Registry.CurrentUser, "HKCU", @"SOFTWARE\Microsoft\Installer\UpgradeCodes"),
            (Registry.CurrentUser, "HKCU", @"SOFTWARE\Classes\Installer\UpgradeCodes"),
            (Registry.CurrentUser, "HKCU", $@"{Installer}\UpgradeCodes")
        };
        foreach (var (hive, name, path) in roots)
        {
            try
            {
                using var list = hive.OpenSubKey(path);
                foreach (var upgrade in list?.GetSubKeyNames() ?? [])
                {
                    using var key = list!.OpenSubKey(upgrade);
                    foreach (var product in key?.GetValueNames() ?? [])
                        if (product.Length == 32 && IsOrphan(product)) links.Add(new($@"{name}\{path}\{upgrade}", product));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }

        // A product ripped out of the registry without its components leaves its code in them, which keeps their files and keys from ever being cleaned up.
        foreach (var sid in new[] { MachineSid, me }.Where(x => x.Length > 0))
        {
            var index = ComponentsOf(sid);
            foreach (var product in index.Products)
            {
                if (product.All(x => x == '0') || !IsOrphan(product)) continue;
                foreach (var component in index.ComponentsOf(product)) links.Add(new($@"HKLM\{Installer}\UserData\{sid}\Components\{component}", product));
            }
        }
        return links;
    }

    /// <summary>A product code that Windows Installer does not know and that has no record in any place this account can see.</summary>
    private bool IsOrphan(string packed)
    {
        if (orphans.TryGetValue(packed, out var known)) return known;
        var orphan = ProductState(InstallRepair.Unpack(packed)) == InstallRepair.Unknown && !HasProductKey(packed);
        orphans[packed] = orphan;
        return orphan;
    }

    private static bool HasProductKey(string packed)
    {
        foreach (var (hive, path) in new[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Classes\Installer\Products"), (Registry.CurrentUser, @"SOFTWARE\Microsoft\Installer\Products"), (Registry.CurrentUser, @"SOFTWARE\Classes\Installer\Products"),
            (Registry.LocalMachine, $@"{Installer}\UserData\{MachineSid}\Products"), (Registry.LocalMachine, $@"{Installer}\UserData\{CurrentSid()}\Products")
        })
        {
            try { using var key = hive.OpenSubKey($@"{path}\{packed}"); if (key is not null) return true; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return true; }
        }
        try
        {
            using var managed = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Managed");
            foreach (var sid in managed?.GetSubKeyNames() ?? [])
            {
                using var key = managed!.OpenSubKey($@"{sid}\Installer\Products\{packed}");
                if (key is not null) return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return true; }
        return false;
    }

    /// <summary>Updates whose saved .msp file is gone while a program still wears them (error 1612 and 1714 when it is repaired, updated or removed).</summary>
    public IReadOnlyList<DeadPatch> DeadPatches()
    {
        var found = new List<DeadPatch>();
        var me = CurrentSid();
        foreach (var sid in new[] { MachineSid, me }.Where(x => x.Length > 0))
        {
            var data = $@"{Installer}\UserData\{sid}";
            try
            {
                using var patches = Registry.LocalMachine.OpenSubKey($@"{data}\Patches");
                foreach (var patch in patches?.GetSubKeyNames() ?? [])
                {
                    if (!PackedCode().IsMatch(patch)) continue;
                    using var record = patches!.OpenSubKey(patch);
                    if (record?.GetValue("LocalPackage") is not string { Length: > 0 } file) continue;
                    // A patch file that is there but empty, cut short or another update's is as useless to Windows Installer as one that is gone.
                    var damaged = FileExists(file);
                    if (damaged && !PackageHealth.PatchDamaged(file, InstallRepair.Unpack(patch))) continue;

                    var keys = new List<string>(); var programs = new List<string>();
                    var transforms = new List<ValueRef>(); var lists = new List<ValueRef>();
                    using (var products = Registry.LocalMachine.OpenSubKey($@"{data}\Products"))
                        foreach (var product in products?.GetSubKeyNames() ?? [])
                        {
                            using var worn = products!.OpenSubKey($@"{product}\Patches\{patch}");
                            if (worn is null) continue;
                            keys.Add($@"HKLM\{data}\Products\{product}\Patches\{patch}");
                            using var properties = products.OpenSubKey($@"{product}\InstallProperties");
                            programs.Add(properties?.GetValue("DisplayName") as string is { Length: > 0 } display ? display : InstallRepair.Unpack(product));
                            // The product's own lists of its updates, and the update's transform, which Windows Installer reads from these when it repairs or removes the program.
                            PatchRegistrations($@"HKLM\{data}\Products\{product}\Patches", patch, "AllPatches", transforms: null, lists);
                            var homes = sid == MachineSid
                                ? new[] { $@"HKLM\SOFTWARE\Classes\Installer\Products\{product}\Patches" }
                                : [$@"HKCU\SOFTWARE\Microsoft\Installer\Products\{product}\Patches", $@"HKCU\SOFTWARE\Classes\Installer\Products\{product}\Patches", $@"HKLM\{Installer}\Managed\{sid}\Installer\Products\{product}\Patches"];
                            foreach (var home in homes) PatchRegistrations(home, patch, "Patches", transforms, lists);
                        }
                    // A patch nothing wears is not what stops a program, so it is left alone.
                    if (keys.Count == 0) continue;
                    keys.Add($@"HKLM\{data}\Patches\{patch}");
                    var shared = sid == MachineSid
                        ? new[] { $@"HKLM\SOFTWARE\Classes\Installer\Patches\{patch}" }
                        : [$@"HKCU\SOFTWARE\Microsoft\Installer\Patches\{patch}", $@"HKCU\SOFTWARE\Classes\Installer\Patches\{patch}", $@"HKLM\{Installer}\Managed\{sid}\Installer\Patches\{patch}"];
                    keys.AddRange(shared.Where(KeyExists));
                    found.Add(new(patch, file, programs, keys, damaged, transforms.Count > 0 ? transforms : null, lists.Count > 0 ? lists : null));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return found;
    }

    /// <summary>
    /// What one product's key records about an update besides its own subkey: the list value (<paramref name="list"/>) that names the update among others, and (when <paramref name="transforms"/> is given)
    /// the value named by the update's packed code that holds its transform. Only what is actually there is listed.
    /// </summary>
    private static void PatchRegistrations(string key, string patch, string list, List<ValueRef>? transforms, List<ValueRef> lists)
    {
        try
        {
            using var opened = (key.StartsWith("HKCU\\", StringComparison.Ordinal) ? Registry.CurrentUser : Registry.LocalMachine).OpenSubKey(key[(key.IndexOf('\\') + 1)..]);
            if (opened is null) return;
            if (opened.GetValue(list) is string[] entries && entries.Any(x => string.Equals(x, patch, StringComparison.OrdinalIgnoreCase))) lists.Add(new(key, list));
            if (transforms is not null && opened.GetValueKind(patch) == RegistryValueKind.String) transforms.Add(new(key, patch));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }

    private static bool KeyExists(string path)
    {
        try
        {
            using var key = (path.StartsWith("HKCU\\", StringComparison.Ordinal) ? Registry.CurrentUser : Registry.LocalMachine).OpenSubKey(path[(path.IndexOf('\\') + 1)..]);
            return key is not null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    public bool InstallRollbackExists() => KeyExists(InstallRepair.InstallRollbackKey);

    /// <summary>Starting or stopping, twice in a row a moment apart, with nothing installing.</summary>
    public bool InstallerServiceStuck()
    {
        static bool Pending(string? state) => state is "START_PENDING" or "STOP_PENDING" or "CONTINUE_PENDING" or "PAUSE_PENDING";
        if (!Pending(WindowsInstallerOps.ServiceState())) return false;
        Thread.Sleep(1500);
        return Pending(WindowsInstallerOps.ServiceState());
    }

    public IReadOnlyList<string> FilesIn(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.EnumerateFiles(folder).ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    // ---- Installer files ----

    private static IEnumerable<string> Matching(string folder, string pattern)
    {
        try { return Directory.Exists(folder) ? Directory.EnumerateDirectories(folder, pattern).ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public IReadOnlyList<string> InstallerLeftovers(string code, bool packageCache)
    {
        var found = new List<string>();
        found.AddRange(Matching(Path.Combine(Windows, "Installer"), code));
        found.AddRange(Matching(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Installer"), code));
        if (packageCache)
        {
            found.AddRange(Matching(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Package Cache"), code + "*"));
            found.AddRange(Matching(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Package Cache"), code + "*"));
        }
        // Only folders of the shapes a repair is allowed to set aside, and never a link to somewhere else.
        return found.Where(x => RepairFolders.Classify(x) == FolderKind.InstallerCache && (new DirectoryInfo(x).Attributes & FileAttributes.ReparsePoint) == 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<string> OrphanInstallerFolders()
    {
        // While an install runs, the folder it is filling is new and the product is not registered yet.
        if (InstallerBusy()) return [];
        var found = new List<string>();
        foreach (var root in new[] { Path.Combine(Windows, "Installer"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Installer") })
            foreach (var folder in Matching(root, "{*}"))
            {
                var name = Path.GetFileName(folder);
                if (RepairFolders.Classify(folder) != FolderKind.InstallerCache || !Guid.TryParse(name, out _)) continue;
                try
                {
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) < TimeSpan.FromDays(2) || (new DirectoryInfo(folder).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (ProductState(name.ToUpperInvariant()) != InstallRepair.Unknown || HasProductKey(InstallRepair.Pack(name))) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
                found.Add(folder);
            }
        return found;
    }

    public IReadOnlyList<string> OrphanProgramFolders()
    {
        // While Visual Studio is being installed, changed or running, its folder is in use or not yet registered.
        if (VisualStudioBusy() || ProcessSnapshot.CaptureNames().Contains("devenv")) return [];
        return OrphanStudioFolders(Environment.GetEnvironmentVariable, ConfiguredPackageCaches());
    }

    /// <summary>Visual Studio instance folders that hold files but that none of the installer's instance records names. Nothing is called leftover when those records cannot be found or read.</summary>
    internal static IReadOnlyList<string> OrphanStudioFolders(Func<string, string?> env, IEnumerable<string> configuredCaches)
    {
        var machine = configuredCaches.Prepend(env("ProgramData") is { Length: > 0 } data ? Path.Combine(data, "Microsoft", "VisualStudio", "Packages") : "");
        var user = env("LocalAppData") is { Length: > 0 } local ? new[] { Path.Combine(local, "Microsoft", "VisualStudio", "Packages") } : [];
        var records = VisualStudioRecords(machine, user);
        if (records is null) return [];
        // The Programs list is not asked: a half-removed Visual Studio keeps its "Visual Studio Community" entry there, and its installer goes by its own instance records alone.
        var found = new List<string>();
        foreach (var root in new[] { env("ProgramFiles"), env("ProgramFiles(x86)") }.Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var studio = Path.Combine(root!, "Microsoft Visual Studio");
            try
            {
                foreach (var folder in Directory.EnumerateDirectories(studio).SelectMany(version => Directory.EnumerateDirectories(version)))
                {
                    if (RepairFolders.Classify(folder, env) != FolderKind.ProgramFolder || (new DirectoryInfo(folder).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (!Directory.EnumerateFileSystemEntries(folder).Any()) continue;
                    if (records.Names(folder)) continue;
                    found.Add(folder);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return found;
    }

    /// <summary>Where the installer was told to keep its package cache and instance records instead of the default (the CachePath policy or setting, in either registry view).</summary>
    private static IEnumerable<string> ConfiguredPackageCaches()
    {
        var found = new List<string>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            foreach (var key in new[] { @"SOFTWARE\Policies\Microsoft\VisualStudio\Setup", @"SOFTWARE\Microsoft\VisualStudio\Setup" })
                try
                {
                    using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var setup = root.OpenSubKey(key);
                    if (setup?.GetValue("CachePath") is string { Length: > 0 } path && Environment.ExpandEnvironmentVariables(path) is { } expanded && Path.IsPathRooted(expanded)) found.Add(expanded);
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException) { }
        return found;
    }

    /// <summary>The names of the installer processes that mean Visual Studio's installations and list entries are in flux right now.</summary>
    private static readonly string[] StudioInstallerProcesses = ["vs_installer", "vs_installershell", "setup", "vs_setup_bootstrapper"];

    private static bool StudioInstallerRunning() => ProcessSnapshot.CaptureNames() is var running && StudioInstallerProcesses.Any(running.Contains);

    private readonly object studioGate = new();
    private bool studioRead;
    private StudioInstances? studioRecords;

    public bool VisualStudioBusy() => InstallerBusy() || StudioInstallerRunning();
    /// <summary>The instance records of Visual Studio's installer (default or configured cache), read once per scan; null when they cannot be found or read.</summary>
    public StudioInstances? VisualStudioInstances()
    {
        lock (studioGate) return studioRead ? studioRecords : ReadStudioInstances();
    }

    private StudioInstances? ReadStudioInstances()
    {
        var machine = ConfiguredPackageCaches().Prepend(Environment.GetEnvironmentVariable("ProgramData") is { Length: > 0 } data ? Path.Combine(data, "Microsoft", "VisualStudio", "Packages") : "");
        var user = Environment.GetEnvironmentVariable("LocalAppData") is { Length: > 0 } local ? new[] { Path.Combine(local, "Microsoft", "VisualStudio", "Packages") } : [];
        var records = VisualStudioRecords(machine, user);
        studioRecords = records; studioRead = true;
        return records;
    }

    /// <summary>
    /// The instance records of Visual Studio's installer, or null when they cannot be relied on, so that nothing is ever called leftover on a guess: a machine-wide
    /// <c>_Instances</c> folder (the default or the configured cache) has to exist and be readable. The per-user one holds update metadata only, and counts as an extra source, never as the proof.
    /// </summary>
    internal static StudioInstances? VisualStudioRecords(IEnumerable<string> machinePackages, IEnumerable<string> userPackages)
    {
        var machine = machinePackages.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => Path.Combine(x, "_Instances")).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).ToList();
        if (machine.Count == 0) return null;
        var records = new StudioInstances();
        foreach (var instances in machine)
            try
            {
                foreach (var folder in Directory.EnumerateDirectories(instances)) records.AddInstance(Path.GetFileName(folder));
                foreach (var file in Directory.EnumerateFiles(instances, "state*.json", SearchOption.AllDirectories))
                    records.Add(File.ReadAllText(file), InstanceOf(instances, file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        // The per-user folder is update metadata the installer never cleans up on uninstall: a folder name there proves no instance is live, and a file with no installation path says nothing.
        foreach (var instances in userPackages.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => Path.Combine(x, "_Instances")).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
            try
            {
                foreach (var file in Directory.EnumerateFiles(instances, "state*.json", SearchOption.AllDirectories))
                {
                    var text = File.ReadAllText(file);
                    if (text.Contains("installationPath", StringComparison.OrdinalIgnoreCase)) records.Add(text);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return records;
    }

    /// <summary>The instance a state file belongs to: the first folder under <c>_Instances</c> on its way.</summary>
    private static string? InstanceOf(string instances, string file)
    {
        var relative = Path.GetRelativePath(instances, file);
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Length > 1 ? parts[0] : null;
    }

    public string? RollbackFolder()
    {
        var path = Path.Combine((Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + @"\", "Config.Msi");
        return Directory.Exists(path) && RepairFolders.Classify(path) == FolderKind.RollbackFolder ? path : null;
    }

    // ---- Shortcuts ----

    private static readonly EnumerationOptions Everything = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 8, AttributesToSkip = 0 };

    public IReadOnlyList<ShortcutRoot> ShortcutRoots() => ShortcutPlaces.Roots();

    public IReadOnlyList<ShortcutFile> Shortcuts()
    {
        var paths = new List<string>();
        var roots = ShortcutPlaces.Roots();
        foreach (var root in roots)
        {
            try
            {
                // Only the Start menu has program folders worth walking into; the others hold the shortcuts themselves.
                var options = root.Area == ShortcutArea.StartMenu ? Everything : new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
                paths.AddRange(Directory.EnumerateFiles(root.Path, "*", options).Where(x => (x.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) && !ShortcutPlaces.InNestedRoot(x, root, roots)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return ShortcutReader.ReadAll(paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    public IReadOnlyList<ShortcutFolder> ShortcutFolders()
    {
        var found = new List<ShortcutFolder>();
        var roots = ShortcutPlaces.Roots();
        void Walk(ShortcutRoot root, string folder, int depth)
        {
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
                var children = Directory.EnumerateDirectories(folder).ToList();
                found.Add(new(folder, Directory.EnumerateFiles(folder).ToList(), children));
                if (depth < 8) foreach (var child in children.Where(x => !ShortcutPlaces.InNestedRoot(x, root, roots))) Walk(root, child, depth + 1);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        foreach (var root in roots.Where(x => x.Area == ShortcutArea.StartMenu)) Walk(root, root.Path, 0);
        return found;
    }

    public void ShellChanged(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            var pointer = Marshal.StringToHGlobalUni(path);
            try
            {
                var link = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".url", StringComparison.OrdinalIgnoreCase);
                var here = File.Exists(path) || Directory.Exists(path);
                // SHCNE_DELETE / RMDIR for what is gone, UPDATEITEM / UPDATEDIR for what an undo put back.
                SHChangeNotify(here ? (link ? 0x2000 : 0x1000) : (link ? 0x4 : 0x10), 0x5, pointer, IntPtr.Zero);
            }
            finally { Marshal.FreeHGlobal(pointer); }
        }
        // The Start menu and search read their lists again when the shell says associations changed.
        if (paths.Count > 0) SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int events, uint flags, IntPtr item1, IntPtr item2);

    public bool RemoveEmptyFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return true;
            if (Directory.EnumerateFileSystemEntries(path).Any()) return false;
            Directory.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
    public bool FileExists(string path) { try { return File.Exists(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; } }
    public bool FolderExists(string path) { try { return Directory.Exists(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; } }

    public bool DriveAvailable(string path)
    {
        try { return Path.GetPathRoot(path) is { Length: > 0 } root && Directory.Exists(root); }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return true; }
    }

    // Many list entries run the same system program (msiexec, rundll32), and every look walks the whole PATH. Only what was found is remembered: a repair may put the rest there.
    public string? FindOnPath(string fileName)
    {
        if (onPath.TryGetValue(fileName, out var known)) return known;
        if (FindInPath(fileName) is not { } found) return null;
        onPath[fileName] = found;
        return found;
    }

    private static string? FindInPath(string fileName)
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { var full = Path.Combine(Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"')), fileName); if (File.Exists(full)) return full; }
            catch (Exception ex) when (ex is ArgumentException or IOException) { }
        }
        return null;
    }

    public string Expand(string text) => Environment.ExpandEnvironmentVariables(text);

    public bool InstallLockExists()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\InProgress");
        return key is not null;
    }

    /// <summary>Windows Installer holds this named mutex for as long as it is installing something.</summary>
    public bool InstallerBusy()
    {
        try
        {
            if (Mutex.TryOpenExisting(@"Global\_MSIExecute", out var mutex)) { mutex.Dispose(); return true; }
        }
        catch (UnauthorizedAccessException) { return true; }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or IOException) { }
        // A bundle or Windows Update installing several packages lets go of the mutex between them; the transaction file it keeps open (or has just written) shows it is not done.
        return WindowsInstallerOps.InstallTransactionActive();
    }

    /// <summary>Installers started in the signed-in user's session. The copy in session 0 is the Windows Installer service, which is never listed.</summary>
    public IReadOnlyList<RunningInstaller> Installers()
    {
        var found = new List<RunningInstaller>();
        // One look at the process list; the start time comes from it too, so no process has to be opened.
        foreach (var entry in NtProcessSnapshotter.Capture())
        {
            if (!string.Equals(entry.Name, "msiexec", StringComparison.OrdinalIgnoreCase) || entry.SessionId == 0) continue;
            DateTimeOffset? started = null;
            try { if (entry.CreateTime > 0) started = new DateTimeOffset(DateTime.FromFileTime(entry.CreateTime)); } catch (ArgumentOutOfRangeException) { }
            found.Add(new(entry.Pid, "Windows Installer (msiexec)", started));
        }
        return found;
    }

    public IReadOnlyList<string> PendingRestart()
    {
        var reasons = new List<string>();
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")) if (key is not null) reasons.Add("Windows servicing");
        using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")) if (key is not null) reasons.Add("Windows Update");
        using (var key = root.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
            if (key?.GetValue("PendingFileRenameOperations") is string[] waiting && NeedsRestart(waiting)) reasons.Add("files waiting to be replaced");
        return reasons;
    }

    /// <summary>
    /// Whether the files Windows is to move at its next start are worth restarting for. They come in pairs, from and to, and one that goes nowhere is deleted. Installers leave their own temporary files on that
    /// list to be cleaned up some day, which nothing waits for.
    /// </summary>
    internal static bool NeedsRestart(IReadOnlyList<string> pairs)
    {
        if (pairs.Count % 2 != 0) return pairs.Any(x => x.Length > 0 && !x.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase));
        for (var at = 0; at < pairs.Count; at += 2)
            if (pairs[at].Length > 0 && (pairs[at + 1].Length > 0 || !pairs[at].Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    public bool EndProcess(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            // The id could have been reused since the scan, so only a Windows Installer process is ever ended.
            if (!string.Equals(process.ProcessName, "msiexec", StringComparison.OrdinalIgnoreCase)) return false;
            process.Kill();
            return process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private const int AllContexts = 7, MachineContext = 4, UserContext = 2, ManagedContext = 1, NoMoreItems = 259, MoreData = 234;

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiQueryProductState(string product);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumProductsEx(string? product, string? userSid, int contexts, uint index, StringBuilder productCode, out int context, StringBuilder sid, ref uint sidLength);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfoEx(string product, string? userSid, int context, string property, StringBuilder value, ref uint length);
}
