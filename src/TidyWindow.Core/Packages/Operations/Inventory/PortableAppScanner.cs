using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>A program that is on disk and in the Start menu or the user's program folder, but registered nowhere: no uninstall entry, no package.</summary>
public sealed record PortableApp(string Name, string Version, string? Publisher, string Executable, string Folder)
{
    /// <summary>The id the Installed page gives it: stable for the same executable, and in the shape <see cref="PackageOutputParser.IsWindowsId"/> accepts.</summary>
    public string Id => @"PORTABLE\" + PortableAppScanner.SafeName(Name) + "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Executable.ToLowerInvariant())), 0, 4);
}

/// <summary>
/// Finds programs Windows' own list does not show because they never registered an uninstall entry: apps unpacked into <c>%LOCALAPPDATA%\Programs</c>, and apps that only put a
/// shortcut in the Start menu. It is deliberately narrow, a few directory listings and a few file headers (well under 30 ms), and it errs towards showing nothing:
/// a program needs a real executable (never an empty leftover folder), outside Windows' own folder, outside every folder another source already accounts for, and
/// not an uninstaller or installer. Whatever it finds can be opened and checked against WinGet's catalog; it is never uninstalled by guesswork.
/// </summary>
public sealed partial class PortableAppScanner
{
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string WindowsFolder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    /// <summary>What was learned about program files on earlier runs. Null reads each file once per scan.</summary>
    public LocalMetadataCache? Metadata { get; init; }
    public IReadOnlyList<string> StartMenuFolders { get; init; } =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Start Menu", "Programs"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows", "Start Menu", "Programs")
    ];
    /// <summary>
    /// A shortcut only counts when its program is in the person's own profile (AppData, Downloads, a folder of theirs): that is where unregistered apps live. Programs under Program Files
    /// belong to installers that register themselves, and their shortcuts (the Windows SDK's tools, a Python launcher) are not apps of their own.
    /// </summary>
    public string UserProfile { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    /// <summary>The most programs this adds. A folder full of tools is not a list of apps.</summary>
    public int Limit { get; init; } = 150;
    /// <summary>Replaceable in tests: the shortcut target reader.</summary>
    public Func<string, string?> ShortcutTarget { get; init; } = ReadShortcutTarget;

    /// <summary>An installer, bootstrapper, updater, uninstaller or crash handler: never the app itself (see <see cref="AppBinaryClassifier"/>).</summary>
    internal static bool IsHelperExecutable(string fileName) => AppBinaryClassifier.IsAuxiliaryExecutable(fileName);

    internal static string? CleanVersion(string? text) => AppBinaryClassifier.CleanVersion(text);

    /// <summary>The name in the characters the Installed page's id may hold.</summary>
    internal static string SafeName(string name)
    {
        var safe = Regex.Replace(name, @"[^\p{L}\p{N} ._+\-]", "_").Trim();
        return safe.Length == 0 ? "App" : safe.Length > 60 ? safe[..60] : safe;
    }

    /// <param name="knownFolders">Install folders and icon folders other sources already account for (registry, Store, Scoop, Chocolatey); nothing inside one is added.</param>
    /// <param name="knownNames">Display names already listed; a program with the same name is not listed twice.</param>
    public IReadOnlyList<PortableApp> Scan(IEnumerable<string> knownFolders, Func<string, bool> isKnownName)
    {
        var known = knownFolders.Where(x => !string.IsNullOrWhiteSpace(x)).Select(Normalize).Where(x => x.Length > 3).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var found = new Dictionary<string, PortableApp>(StringComparer.OrdinalIgnoreCase);
        bool Excluded(string exe) => !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || IsHelperExecutable(Path.GetFileName(exe))
            || IsUnder(exe, WindowsFolder) || IsUnder(exe, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps")) || known.Any(k => IsUnder(exe, k));
        // What each program file says about itself is read side by side (a file's version details are a disk read, and one unlucky binary takes a tenth of a second); the choices below then run in order on what was read.
        var details = Metadata ?? new LocalMetadataCache();
        void Add(string exe, string name)
        {
            if (found.Count >= Limit || found.ContainsKey(exe) || Excluded(exe) || !File.Exists(exe) || isKnownName(name)) return;
            try
            {
                if (details.Details(exe) is not { } info) return;
                // A program that calls itself an installer or updater in its own details is not an app, whatever its file is named.
                if (AppBinaryClassifier.IsAuxiliaryExecutable(exe, info)) return;
                var version = AppBinaryClassifier.Prefer(CleanVersion(info.ProductVersion), CleanVersion(info.FileVersion));
                if (isKnownName(info.ProductName ?? "")) return;
                found[exe] = new(name, version ?? "", string.IsNullOrWhiteSpace(info.CompanyName) ? null : info.CompanyName.Trim(), exe, Path.GetDirectoryName(exe)!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* Unreadable program: not listed. */ }
        }

        var programCandidates = new List<(string Executable, string Name)>();
        try
        {
            var programs = Path.Combine(LocalAppData, "Programs");
            if (Directory.Exists(programs))
                foreach (var folder in Folders(programs, 2))
                    if (MainExecutable(folder) is { } exe) programCandidates.Add((exe, Path.GetFileName(folder)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* No user programs folder: nothing from it. */ }

        var shortcuts = new List<(string Executable, string Name)>();
        foreach (var start in StartMenuFolders)
        {
            try
            {
                if (!Directory.Exists(start)) continue;
                foreach (var link in Directory.EnumerateFiles(start, "*.lnk", SearchOption.AllDirectories).Take(1000))
                    if (ShortcutTarget(link) is { Length: > 0 } target && Path.IsPathFullyQualified(target) && IsUnder(target, UserProfile) && !IsHelperExecutable(Path.GetFileName(target)))
                        shortcuts.Add((target, Path.GetFileNameWithoutExtension(link)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* An unreadable Start menu folder adds nothing. */ }
        }
        try
        {
            Parallel.ForEach(programCandidates.Select(x => x.Executable).Concat(shortcuts.Select(x => x.Executable)).Distinct(StringComparer.OrdinalIgnoreCase).Where(x => !Excluded(x) && File.Exists(x)), x => details.Details(x));
        }
        catch (AggregateException) { /* A file that cannot be read is skipped below, as before. */ }
        foreach (var (exe, name) in programCandidates) Add(exe, name);
        // A folder whose several programs each have a shortcut (Python's python.exe and pythonw.exe) is one product with several entry points, and which one is "the app" is not a guess to make.
        foreach (var folder in shortcuts.GroupBy(x => Path.GetDirectoryName(x.Executable) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            if (folder.Select(x => x.Executable).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 || found.Values.Any(x => string.Equals(x.Folder, folder.Key, StringComparison.OrdinalIgnoreCase))) continue;
            Add(folder.First().Executable, folder.First().Name);
        }
        return [.. found.Values];
    }

    /// <summary>The folders at depth 1 and (for a vendor folder holding no program of its own) depth 2.</summary>
    private static IEnumerable<string> Folders(string root, int depth)
    {
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            if (MainExecutable(folder) is not null || depth == 1) { yield return folder; continue; }
            IEnumerable<string> inner;
            try { inner = Directory.EnumerateDirectories(folder).ToArray(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var child in inner) yield return child;
        }
    }

    /// <summary>The program of a folder: the one executable that is not a helper, or the one named like the folder. Several unrelated ones are not guessed between.</summary>
    internal static string? MainExecutable(string folder)
    {
        try
        {
            var executables = Directory.EnumerateFiles(folder, "*.exe", SearchOption.TopDirectoryOnly).Where(x => !IsHelperExecutable(Path.GetFileName(x))).Take(8).ToArray();
            if (executables.Length == 1) return executables[0];
            var key = Alnum(Path.GetFileName(folder));
            var named = executables.Where(x => Alnum(Path.GetFileNameWithoutExtension(x)) == key).ToArray();
            return named.Length == 1 ? named[0] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Alnum(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    private static string Normalize(string path) { try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return ""; } }
    private static bool IsUnder(string path, string folder)
    {
        var parent = Normalize(folder);
        return parent.Length > 3 && Normalize(path).StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The program a Start menu shortcut starts, read from the shortcut file itself (the Shell Link format's local path) without loading Windows' shell objects.
    /// Null for a shortcut with no plain local path, which includes every Store app's.
    /// </summary>
    internal static string? ReadShortcutTarget(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length is < 76 or > 65536) return null;
            var data = File.ReadAllBytes(path);
            if (BitConverter.ToUInt32(data, 0) != 0x4C) return null;
            var flags = BitConverter.ToUInt32(data, 0x14);
            var offset = 0x4C;
            if ((flags & 1) != 0) offset += 2 + BitConverter.ToUInt16(data, offset);
            if ((flags & 2) == 0 || offset + 28 > data.Length) return null;
            var linkInfo = offset;
            var headerSize = BitConverter.ToInt32(data, linkInfo + 4);
            var infoFlags = BitConverter.ToUInt32(data, linkInfo + 8);
            if ((infoFlags & 1) == 0) return null;
            string Ansi(int at) { var end = Array.IndexOf(data, (byte)0, at); return Encoding.Default.GetString(data, at, (end < 0 ? data.Length : end) - at); }
            string Wide(int at) { var end = at; while (end + 1 < data.Length && (data[end] != 0 || data[end + 1] != 0)) end += 2; return Encoding.Unicode.GetString(data, at, end - at); }
            string local, suffix;
            if (headerSize >= 0x24)
            {
                local = Wide(linkInfo + BitConverter.ToInt32(data, linkInfo + 28));
                suffix = Wide(linkInfo + BitConverter.ToInt32(data, linkInfo + 32));
            }
            else
            {
                local = Ansi(linkInfo + BitConverter.ToInt32(data, linkInfo + 16));
                suffix = Ansi(linkInfo + BitConverter.ToInt32(data, linkInfo + 24));
            }
            var target = local + suffix;
            return target.Contains('%') ? null : target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException) { return null; }
    }
}
