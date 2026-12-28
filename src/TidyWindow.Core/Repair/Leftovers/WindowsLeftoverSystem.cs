using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>
/// The real PC for the leftover scan. Strictly read-only, never follows a link to another place, and every read that Windows refuses is treated as nothing found.
/// What is in use right now is read once per scan (<see cref="BeginScan"/>) from the installed-programs list, Windows Installer, Store apps, running programs, services, shortcuts and PATH.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsLeftoverSystem(IInstallSystem install, IAppxInventory? appx = null, Func<ProcessSnapshot>? processes = null) : ILeftoverSystem
{
    private const int MaxEntries = 4000, MaxDepth = 6;
    private static readonly string[] ProgramExtensions = [".exe", ".dll", ".sys", ".scr", ".com", ".msi", ".bat", ".cmd", ".ocx"];
    private static readonly EnumerationOptions Skip = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = false };

    private ActiveFootprint? footprint;
    private readonly Dictionary<string, IReadOnlyList<ShortcutFile>> shortcuts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();

    public void BeginScan()
    {
        lock (gate) { footprint = null; shortcuts.Clear(); }
        install.BeginScan();
    }

    public string? Env(string name) => Environment.GetEnvironmentVariable(name);

    public LeftoverRoots Roots()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = new[] { Env("ProgramFiles"), Env("ProgramFiles(x86)"), Env("ProgramW6432") }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var self = new List<string> { AppContext.BaseDirectory, Path.Combine(local, "TidyWindow.Next"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TidyWindow.Next"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TidyWindow.Next") };
        return new(programFiles, Path.Combine(local, "Programs"), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), local, Path.Combine(profile, "AppData", "LocalLow"),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), profile, Environment.GetFolderPath(Environment.SpecialFolder.Windows), self);
    }

    // ---- Folders ----

    public IReadOnlyList<string> Folders(string path)
    {
        try { return Directory.Exists(path) ? [.. Directory.EnumerateDirectories(path, "*", Skip)] : []; }
        catch (Exception ex) when (IsReadFailure(ex)) { return []; }
    }

    public FolderFacts? Folder(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists) return null;
            var reparse = (info.Attributes & FileAttributes.ReparsePoint) != 0;
            var ancestor = HasReparseAncestor(info);
            var childFolders = new List<string>();
            var childFiles = new List<string>();
            long size = 0;
            var count = 0;
            var executables = false;
            var complete = true;
            var seen = 0;
            DateTimeOffset? last = info.LastWriteTimeUtc;
            if (!reparse)
            {
                var pending = new Stack<(DirectoryInfo Folder, int Depth)>();
                pending.Push((info, 0));
                while (pending.Count > 0)
                {
                    var (folder, depth) = pending.Pop();
                    IEnumerable<FileSystemInfo> entries;
                    try { entries = folder.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }); }
                    catch (Exception ex) when (IsReadFailure(ex)) { complete = false; continue; }
                    foreach (var entry in entries)
                    {
                        if (++seen > MaxEntries) { complete = false; break; }
                        var link = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                        if (entry is DirectoryInfo directory)
                        {
                            if (depth == 0) childFolders.Add(directory.FullName);
                            // A link inside is not followed, and not understood either: nothing may be said about a folder that holds one.
                            if (link) { complete = false; continue; }
                            if (depth + 1 > MaxDepth) { complete = false; continue; }
                            pending.Push((directory, depth + 1));
                        }
                        else if (entry is FileInfo file)
                        {
                            if (depth == 0) childFiles.Add(file.FullName);
                            count++;
                            size += link ? 0 : file.Length;
                            if (ProgramExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase)) executables = true;
                            if (depth == 0 && file.LastWriteTimeUtc > last) last = file.LastWriteTimeUtc;
                        }
                    }
                    if (!complete && seen > MaxEntries) break;
                }
            }
            else complete = false;
            return new(info.FullName, size, count, executables, complete, last?.ToLocalTime(), reparse, ancestor, childFolders, childFiles);
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private static bool HasReparseAncestor(DirectoryInfo info)
    {
        try
        {
            for (var parent = info.Parent; parent is not null; parent = parent.Parent)
                if (parent.Parent is not null && (parent.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return true; }
        return false;
    }

    private static bool IsReadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    // ---- Registry ----

    private static RegistryKey? Open(string key)
    {
        var cut = key.IndexOf('\\');
        var hive = cut < 0 ? key : key[..cut];
        var sub = cut < 0 ? "" : key[(cut + 1)..];
        var root = hive.ToUpperInvariant() switch
        {
            "HKLM" => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
            "HKCU" => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
            _ => null
        };
        if (root is null) return null;
        try { return sub.Length == 0 ? root : root.OpenSubKey(sub, false); }
        finally { if (sub.Length > 0) root.Dispose(); }
    }

    public IReadOnlyList<string> RegistrySubKeys(string key)
    {
        try { using var opened = Open(key); return opened?.GetSubKeyNames() ?? []; }
        catch (Exception ex) when (IsReadFailure(ex)) { return []; }
    }

    public IReadOnlyList<RegistryText> RegistryValues(string key)
    {
        try
        {
            using var opened = Open(key);
            if (opened is null) return [];
            var values = new List<RegistryText>();
            foreach (var name in opened.GetValueNames())
            {
                string data;
                try { data = opened.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? ""; }
                catch (Exception ex) when (IsReadFailure(ex)) { data = ""; }
                values.Add(new(name, data));
            }
            return values;
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return []; }
    }

    public bool RegistryKeyExists(string key)
    {
        try { using var opened = Open(key); return opened is not null; }
        catch (Exception ex) when (IsReadFailure(ex)) { return false; }
    }

    // ---- What is in use ----

    public ActiveFootprint Footprint()
    {
        lock (gate) { if (footprint is not null) return footprint; }
        IReadOnlyList<UninstallEntry> entries = []; IReadOnlyList<MsiProduct> products = []; IReadOnlyList<AppxPackageInfo> packages = [];
        IReadOnlyList<string> running = [], services = [], paths = [], games = [];
        IReadOnlyList<ShortcutFile> links = [];
        var managed = new List<ManagedApp>();
        // Each list comes from a different part of Windows and is only read, so they are read at the same time.
        InstallRepair.Together(() => entries = Safe(install.Entries), () => products = Safe(install.Products), () => packages = Safe(() => appx?.Read() ?? []),
            () => running = RunningFiles(), () => services = ServiceFiles(), () => links = AllShortcuts(), () => paths = PathFolders(), () => games = ReadManaged(managed));
        var built = new ActiveFootprint(entries, products, packages, running, services, links, paths, managed, games);
        lock (gate) return footprint ??= built;
    }

    /// <summary>Adds what Steam, Scoop and Chocolatey manage, and returns the folders Steam keeps its games in.</summary>
    private IReadOnlyList<string> ReadManaged(List<ManagedApp> managed)
    {
        var libraries = ManagedAppReader.SteamLibraries(SteamRoots());
        managed.AddRange(ManagedAppReader.Steam(libraries));
        managed.AddRange(ManagedAppReader.Scoop(Candidates("SCOOP", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop"), "SCOOP_GLOBAL", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "scoop"))));
        managed.AddRange(ManagedAppReader.Chocolatey(Candidates("ChocolateyInstall", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey"))));
        return ManagedAppReader.SteamCommonFolders(libraries);
    }

    // Each argument is an environment variable's name (its folder is used) or a rooted folder, as given; the usual one follows the variable that may move it.
    private static IEnumerable<string> Candidates(params string[] variablesAndFolders)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in variablesAndFolders)
        {
            var value = Path.IsPathRooted(text) ? text : Environment.GetEnvironmentVariable(text);
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value)) yield return value;
        }
    }

    // Where Steam says it is installed (the account's and the machine's key), and where it usually is.
    private IEnumerable<string> SteamRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path) { if (!string.IsNullOrWhiteSpace(path)) roots.Add(path.Replace('/', '\\')); }
        Add(RegistryValues(@"HKCU\SOFTWARE\Valve\Steam").FirstOrDefault(x => x.Name.Equals("SteamPath", StringComparison.OrdinalIgnoreCase))?.Data);
        Add(RegistryValues(@"HKLM\SOFTWARE\WOW6432Node\Valve\Steam").FirstOrDefault(x => x.Name.Equals("InstallPath", StringComparison.OrdinalIgnoreCase))?.Data);
        if (Env("ProgramFiles(x86)") is { Length: > 0 } x86) Add(Path.Combine(x86, "Steam"));
        return roots;
    }

    private static IReadOnlyList<T> Safe<T>(Func<IReadOnlyList<T>> read)
    {
        try { return read(); }
        catch (Exception ex) when (IsReadFailure(ex) || ex is InvalidOperationException) { return []; }
    }

    private IReadOnlyList<string> RunningFiles()
    {
        try { return [.. (processes?.Invoke() ?? ProcessSnapshot.Capture()).Processes.Where(x => x.Path is { Length: > 0 }).Select(x => x.Path!).Distinct(StringComparer.OrdinalIgnoreCase)]; }
        catch (Exception ex) when (IsReadFailure(ex) || ex is InvalidOperationException) { return []; }
    }

    private IReadOnlyList<string> ServiceFiles()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in RegistrySubKeys(@"HKLM\SYSTEM\CurrentControlSet\Services"))
        {
            var image = RegistryValues(@"HKLM\SYSTEM\CurrentControlSet\Services\" + name).FirstOrDefault(x => x.Name.Equals("ImagePath", StringComparison.OrdinalIgnoreCase))?.Data;
            if (string.IsNullOrWhiteSpace(image)) continue;
            var text = image.Trim();
            if (text.StartsWith(@"\??\", StringComparison.Ordinal)) text = text[4..];
            if (text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) text = Path.Combine(windows, text[12..]);
            var file = LeftoverSafety.FileIn(text, Expand);
            // Windows' own services and drivers are in Windows' folders, which are never offered anyway.
            if (file is not null && !LeftoverSafety.Under(file, LeftoverSafety.Norm(windows))) files.Add(file);
        }
        return [.. files];
    }

    private IReadOnlyList<ShortcutFile> AllShortcuts() => [.. install.ShortcutRoots().SelectMany(ShortcutsIn)];

    private IReadOnlyList<string> PathFolders()
    {
        var windows = LeftoverSafety.Norm(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in new[] { EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Process })
        {
            var text = Environment.GetEnvironmentVariable("PATH", target);
            foreach (var part in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var folder = LeftoverSafety.Norm(Expand(part.Trim().Trim('"')));
                if (folder is null || LeftoverSafety.Same(folder, windows) || LeftoverSafety.Under(folder, windows)) continue;
                try { if (Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.exe", Skip).Any()) folders.Add(folder); }
                catch (Exception ex) when (IsReadFailure(ex)) { }
            }
        }
        return [.. folders];
    }

    // ---- Shortcuts ----

    public IReadOnlyList<ShortcutRoot> ShortcutRoots() => install.ShortcutRoots();

    public IReadOnlyList<ShortcutFile> ShortcutsIn(ShortcutRoot root)
    {
        lock (gate) { if (shortcuts.TryGetValue(root.Path, out var cached)) return cached; }
        var paths = new List<string>();
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = root.Area == ShortcutArea.StartMenu, MaxRecursionDepth = 8, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            var all = install.ShortcutRoots();
            paths.AddRange(Directory.EnumerateFiles(root.Path, "*", options).Where(x => (x.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) && !ShortcutPlaces.InNestedRoot(x, root, all)));
        }
        catch (Exception ex) when (IsReadFailure(ex)) { }
        var read = paths.Count == 0 ? [] : ShortcutReader.ReadAll(paths);
        lock (gate) shortcuts[root.Path] = read;
        return read;
    }

    // ---- Plain checks ----

    public bool FileExists(string path) => install.FileExists(path);
    public bool FolderExists(string path) => install.FolderExists(path);
    public bool DriveAvailable(string path) => install.DriveAvailable(path);
    public string Expand(string text) => Environment.ExpandEnvironmentVariables(text);
    public bool InstallerBusy() => install.InstallerBusy();
}
