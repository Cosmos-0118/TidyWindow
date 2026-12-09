using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace TidyWindow.Next.Core;

/// <summary>Where an icon comes from. <see cref="ShellApp"/> is an app in the shell's Apps folder (<c>shell:AppsFolder\AUMID</c>), which always has the icon Start shows; <see cref="ShellItem"/> is the shell's own picture of a file, tried only after the specific places.</summary>
public enum IconSource { Package, Shortcut, Program, DisplayIcon, AppPaths, Folder, ShellApp, ShellItem, FileType }

/// <summary>One place to try for an icon: a file and, for programs and libraries, which of its icon resources (a negative index is a resource id).
/// For <see cref="IconSource.FileType"/> the file only supplies the type, so Windows' icon for that kind of file is used. For <see cref="IconSource.ShellApp"/> the path is the app's user model id.</summary>
public sealed record IconRef(string Path, int Index, IconSource Source)
{
    public string Key => $"{Path.ToLowerInvariant()}|{Index}|{Source switch { IconSource.FileType => 'T', IconSource.ShellApp => 'A', IconSource.ShellItem => 'I', _ => 'F' }}";
}

/// <summary>What is known about the thing that needs an icon. Any of it may be empty.</summary>
/// <param name="PackageFamilyName">A Store app's package family (<c>Name_PublisherId</c>).</param>
/// <param name="PackageFullName">A Store app's full package name (<c>Name_Version_Arch_ResourceId_PublisherId</c>).</param>
/// <param name="AppUserModelId">What Start calls the app (<c>Family!App</c> for a Store app).</param>
/// <param name="ShortcutPath">A shortcut (.lnk or .url) known to start the thing, which carries its icon.</param>
public sealed record IconQuery(string Name, string Command = "", string ExePath = "", string DisplayIcon = "", string InstallLocation = "", string UninstallCommand = "", string ProductCode = "",
    string PackageFamilyName = "", string PackageFullName = "", string AppUserModelId = "", string ShortcutPath = "")
{
    public string Key => string.Join('\u001f', Name, Command, ExePath, DisplayIcon, InstallLocation, UninstallCommand, ProductCode, PackageFamilyName, PackageFullName, AppUserModelId, ShortcutPath);
}

public sealed record UninstallIconFact(string Name, string DisplayIcon, string InstallLocation, string UninstallString = "");

/// <summary>An app in the shell's Apps folder: what Start lists. <paramref name="TargetPath"/> is the program a desktop app's shortcut starts; empty for a Store app.</summary>
public sealed record ShellAppFact(string Name, string AppUserModelId, string PackageFamilyName, string TargetPath);

/// <summary>Where an app execution alias (<c>%LocalAppData%\Microsoft\WindowsApps\app.exe</c>, an empty file Windows treats as a link) leads.</summary>
public sealed record AppExecLinkFact(string PackageFamilyName, string AppUserModelId, string TargetPath);

/// <summary>What a shortcut says: the program it starts and with what, its own icon location ("file,index") and the app user model id it carries. All empty when it cannot be read.</summary>
public sealed record ShortcutFact(string Target, string Icon, string Arguments = "", string AppUserModelId = "");

/// <summary>Everything the finder needs to know about the PC, so the search can be tested without touching a real one.</summary>
public interface IIconSystem
{
    string Expand(string text);
    bool FileExists(string path);
    string? FindOnPath(string fileName);
    /// <summary>The program Windows has registered under App Paths for this file name.</summary>
    string? AppPath(string fileName);
    /// <summary>What a shortcut (.lnk or .url) points at and shows. Empty when it cannot be read.</summary>
    ShortcutFact Shortcut(string path);
    IReadOnlyList<string> Subfolders(string folder);
    /// <summary>Full paths of the files in a folder that match a pattern such as "*.exe".</summary>
    IReadOnlyList<string> Files(string folder, string pattern);
    /// <summary>Small text files only (a Store app's manifest); null when there is none.</summary>
    string? ReadText(string path);
    /// <summary>The "Installed apps" list, for the icon each program registered. Read once per finder.</summary>
    IReadOnlyList<UninstallIconFact> Programs();
    /// <summary>Every shortcut (.lnk and .url) in the Start menu. Read once per finder.</summary>
    IReadOnlyList<string> StartMenu();
    /// <summary>The icon Windows Installer recorded for a product ("file,index"), given the product code in braces; empty when it has none.</summary>
    string ProductIcon(string productCode);
    /// <summary>The apps in the shell's Apps folder (everything Start lists). Read once per finder.</summary>
    IReadOnlyList<ShellAppFact> ShellApps();
    /// <summary>The folder a Store package is installed in, from its full name or its family name; null when it is not installed (or not readable).</summary>
    string? PackagePath(string familyOrFullName);
    /// <summary>The full name of the installed package of a family (the newest one); null when there is none.</summary>
    string? PackageFullName(string familyName);
    /// <summary>What an indirect string such as <c>@{Package?ms-resource://...}</c> or <c>@shell32.dll,-16739</c> stands for; null when Windows cannot resolve it.</summary>
    string? ResolveIndirectString(string indirect);
    /// <summary>Where an app execution alias leads; null for anything that is not one.</summary>
    AppExecLinkFact? AppExecLink(string path);
}

public sealed record LaunchTarget(string Path, string Arguments);

/// <summary>Works out which program a startup command line really starts, looking through the wrappers that only start something else.</summary>
public static partial class IconCommand
{
    private const string Types = "exe|lnk|bat|cmd|ico|msc|cpl|scr|vbs|ps1|jar|msi|dll";
    private static readonly string[] ScansArguments = ["powershell", "pwsh", "wscript", "cscript", "mshta", "conhost", "bash", "wsl"];
    private static readonly string[] Scripts = [".bat", ".cmd", ".vbs", ".ps1", ".jar", ".msi", ".js", ".wsf", ".py"];

    public static IReadOnlyList<LaunchTarget> Targets(string command, Func<string, string> expand)
    {
        var found = new List<LaunchTarget>();
        Collect(command, expand, found, 0);
        return found;
    }

    /// <summary>The app user model id in a command that opens an app from the Apps folder (<c>explorer.exe shell:AppsFolder\Family!App</c>, quoted or not, or just <c>shell:AppsFolder\Family!App</c>), or null.</summary>
    public static string? ShellAppId(string command) => ShellAppToken().Match(command ?? "") is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>True for a Squirrel launch such as <c>Update.exe --processStart Discord.exe</c>: the program named is the app, and Update.exe only starts it.</summary>
    public static bool IsSquirrelLaunch(string command) => ProcessStart().IsMatch(command);

    /// <summary>The app a Squirrel or Velopack launch starts (Discord, Slack, GitHub Desktop): the named program inside the newest <c>app-*</c> folder next to Update.exe, or in the <c>current</c> folder Velopack uses, or null.</summary>
    public static string? SquirrelApp(string path, string arguments, Func<string, IEnumerable<string>> subfolders, Func<string, bool> exists)
    {
        if (!string.Equals(Path.GetFileName(path), "Update.exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (ProcessStart().Match(arguments) is not { Success: true } match || Path.GetDirectoryName(path) is not { } directory) return null;
        var exe = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        // 1.0.10 is newer than 1.0.9, which a plain text comparison gets wrong.
        var versions = subfolders(directory).Where(x => Path.GetFileName(x).StartsWith("app-", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => VersionOf(Path.GetFileName(x)), Comparer<Version?>.Default).ThenByDescending(x => x, StringComparer.OrdinalIgnoreCase);
        foreach (var folder in versions)
        {
            var candidate = Path.Combine(folder, exe);
            if (exists(candidate)) return candidate;
        }
        var current = Path.Combine(directory, "current", exe);
        return exists(current) ? current : null;
    }

    /// <summary>The version in a folder named <c>app-1.2.3</c> (or <c>app-1.2.3-beta</c>); null when it is not one.</summary>
    public static Version? VersionOf(string folderName)
    {
        var text = folderName.StartsWith("app-", StringComparison.OrdinalIgnoreCase) ? folderName[4..] : folderName;
        if (text.IndexOfAny(['-', '+']) is >= 0 and var end) text = text[..end];
        if (text.Length > 0 && text.IndexOf('.') < 0) text += ".0";
        return Version.TryParse(text, out var version) ? version : null;
    }

    [GeneratedRegex(@"--processStart(?:AndWait)?(?:\s+|=)(?:""([^""]+)""|([^""\s]+))", RegexOptions.IgnoreCase)]
    private static partial Regex ProcessStart();

    [GeneratedRegex(@"shell:AppsFolder\\([^\s""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex ShellAppToken();

    /// <summary>The icon location in a registry value such as <c>"C:\App\app.exe",1</c>, <c>C:\App\app.ico</c> or <c>@%SystemRoot%\System32\shell32.dll,-16739</c>. An indirect string (<c>@{...}</c>) is not a location: Windows resolves it.</summary>
    public static (string Path, int Index)? Location(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || IsIndirect(text)) return null;
        if (text[0] == '@') text = text[1..].TrimStart();
        if (text.Length == 0) return null;
        var path = text; var index = 0;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            if (end < 0) return null;
            path = text[1..end];
            var rest = text[(end + 1)..].Trim();
            if (rest.StartsWith(',') && int.TryParse(rest[1..].Trim(), out var quoted)) index = quoted;
        }
        else if (text.LastIndexOf(',') is > 0 and var comma && int.TryParse(text[(comma + 1)..].Trim(), out var plain))
        {
            path = text[..comma]; index = plain;
        }
        path = NormalizePath(path.Trim().Trim('"'));
        return path.Length == 0 ? null : (path, index);
    }

    /// <summary>True for an indirect string such as <c>@{Package?ms-resource://...}</c>, which only Windows can turn into a file.</summary>
    public static bool IsIndirect(string text) => text.TrimStart().StartsWith("@{", StringComparison.Ordinal);

    /// <summary>Services and drivers name their files the way the kernel does: <c>\??\C:\x.exe</c>, <c>\SystemRoot\System32\x.exe</c> or <c>system32\x.exe</c>. This gives the usual path (with %SystemRoot% still to expand).</summary>
    public static string NormalizePath(string path)
    {
        path = path.Trim();
        if (path.StartsWith(@"\??\", StringComparison.Ordinal)) return path[4..];
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) return @"%SystemRoot%\" + path[12..];
        if (path.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"syswow64\", StringComparison.OrdinalIgnoreCase)) return @"%SystemRoot%\" + path;
        return path;
    }

    private static void Collect(string command, Func<string, string> expand, List<LaunchTarget> found, int depth)
    {
        // An app opened from the Apps folder is found by its id, not by the explorer.exe that opens it.
        if (ShellAppId(command) is not null) return;
        var (program, args) = Split(command.Trim());
        if (program.Length == 0 || depth > 3) return;
        var path = expand(NormalizePath(program)).Trim().Trim('"');
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (name == "cmd") { Shell(args, expand, found, depth); return; }
        if (name == "rundll32")
        {
            // rundll32 takes switches before the library ("/d acproxy.dll,Entry"); they are not part of its name.
            var rest = args.TrimStart();
            while (rest.Length > 1 && rest[0] == '/' && char.IsLetter(rest[1])) { var space = rest.IndexOf(' '); rest = space < 0 ? "" : rest[(space + 1)..].TrimStart(); }
            var library = Split(rest).Program;
            if (library.IndexOfAny(['\\', '/']) >= 0) found.Add(new(expand(library).Trim('"'), ""));
            return;
        }
        if (name == "explorer")
        {
            foreach (var token in Tokens(args, expand)) found.Add(new(token, ""));
            found.Add(new(path, ""));
            return;
        }
        if (Array.IndexOf(ScansArguments, name) >= 0)
        {
            foreach (var token in Tokens(args, expand)) found.Add(new(token, ""));
            return;
        }
        if (StartupGuard.IsLauncher(path)) return;
        found.Add(new(path, args));
    }

    // cmd /c "cd /d D:\App && start "" app.exe --tray": each part may name the program, and cd says where a bare name lives.
    private static void Shell(string args, Func<string, string> expand, List<LaunchTarget> found, int depth)
    {
        var switchMatch = ShellSwitch().Match(args);
        if (!switchMatch.Success) return;
        var inner = args[(switchMatch.Index + switchMatch.Length)..].Trim();
        // cmd drops the outer quotes of a whole command in quotes; a lone quoted path is left for the program to be read from.
        if (inner.Length > 2 && inner[0] == '"' && inner[^1] == '"' && (inner.IndexOf('"', 1) < inner.Length - 1 || inner.IndexOfAny(['&', '|', '<', '>', '^']) >= 0)) inner = inner[1..^1];
        var folders = new List<string>();
        foreach (var part in Chain().Split(inner).Select(x => x.Trim()).Where(x => x.Length > 0))
        {
            if (ChangeFolder().Match(part) is { Success: true } cd) { folders.Add(expand(cd.Groups[1].Value.Trim().Trim('"'))); continue; }
            var command = part.StartsWith("start", StringComparison.OrdinalIgnoreCase) && (part.Length == 5 || char.IsWhiteSpace(part[5])) ? WithoutStart(part) : part;
            var parts = new List<LaunchTarget>();
            Collect(command, expand, parts, depth + 1);
            foreach (var target in parts)
            {
                if (target.Path.IndexOfAny(['\\', '/']) < 0) foreach (var folder in folders) found.Add(target with { Path = Path.Combine(folder, target.Path) });
                found.Add(target);
            }
        }
    }

    private static string WithoutStart(string text)
    {
        var rest = text[5..].TrimStart();
        while (rest.StartsWith('/')) { var space = rest.IndexOf(' '); rest = space < 0 ? "" : rest[(space + 1)..].TrimStart(); }
        // start treats a first quoted word as the window title, unless it is plainly the program.
        if (rest.StartsWith('"') && rest.IndexOf('"', 1) is > 0 and var end && rest[(end + 1)..].Trim().Length > 0 && !LooksLikeProgram(rest[1..end]))
            rest = rest[(end + 1)..].TrimStart();
        return rest;
    }

    private static bool LooksLikeProgram(string text) => Extension().IsMatch(text);

    /// <summary>Program paths written out inside a script command, programs first and scripts after.</summary>
    private static List<string> Tokens(string text, Func<string, string> expand)
    {
        var all = new List<string>();
        foreach (Match match in PathToken().Matches(text))
            all.Add(expand(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value).Trim());
        return [.. all.Where(x => !IsScript(x)), .. all.Where(IsScript)];
    }

    private static bool IsScript(string path) => Array.IndexOf(Scripts, Path.GetExtension(path).ToLowerInvariant()) >= 0;

    /// <summary>Splits a command line into the program and what follows it. Handles quotes and unquoted paths that contain spaces.</summary>
    public static (string Program, string Arguments) Split(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return ("", "");
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end < 0 ? (text[1..], "") : (text[1..end], text[(end + 1)..].Trim());
        }
        var space = text.IndexOf(' ');
        var first = space < 0 ? text : text[..space];
        // Only a path can have spaces in it; a bare word such as "cmd" ends at the first space, whatever .exe comes later.
        if (first.IndexOfAny(['\\', '/']) >= 0 && Prefix().Match(text) is { Success: true } match) return (match.Groups[1].Value, text[match.Length..].TrimStart(',', ' '));
        return space < 0 ? (text, "") : (first, text[(space + 1)..].Trim());
    }

    [GeneratedRegex(@"^(.+?\.(?:exe|com|bat|cmd|lnk|msc|cpl|scr|vbs|ps1|msi|jar|dll|ico))(?=[\s,""]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Prefix();

    [GeneratedRegex(@"(?:^|\s)/[ck](?=\s|""|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ShellSwitch();

    [GeneratedRegex(@"\s*(?:&&|\|\||&|\|)\s*")]
    private static partial Regex Chain();

    [GeneratedRegex(@"^cd(?:\s+/d)?\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ChangeFolder();

    [GeneratedRegex(@"\.(?:" + Types + @")$", RegexOptions.IgnoreCase)]
    private static partial Regex Extension();

    [GeneratedRegex(@"""([^""]+?\.(?:" + Types + @"))""|'([^']+?\.(?:" + Types + @"))'|((?:[A-Za-z]:|%[^%\s]+%|\\\\[^\\\s]+)\\[^\s""'|<>*?&]*?\.(?:" + Types + @"))(?=[\s""',;)&|]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex PathToken();
}

/// <summary>
/// Lists the places an icon for a startup item or an installed program can come from, best first: what the item itself names (a shortcut, the icon it registered, its Store package),
/// the program the command really starts (a Store app's own logo before its executable), what the program registered when it was installed, the folder it lives in, the Start menu,
/// App Paths, and finally Windows' icon for that kind of file. The caller tries them in order until one gives a picture; none left means a plain glyph.
/// </summary>
public sealed partial class IconFinder(IIconSystem system, Func<bool>? dark = null)
{
    private static readonly string[] Roots = ["%ProgramFiles%", "%ProgramFiles(x86)%", "%ProgramW6432%", "%CommonProgramFiles%", "%CommonProgramFiles(x86)%", "%LocalAppData%", @"%LocalAppData%\Programs", "%AppData%", "%ProgramData%", "%UserProfile%", "%SystemRoot%", @"%SystemRoot%\System32", @"%SystemRoot%\Installer", "%SystemDrive%", "%Temp%"];
    private static readonly string[] ScriptTypes = [".bat", ".cmd", ".vbs", ".ps1", ".jar", ".msi", ".js", ".wsf", ".py"];
    private static readonly string[] HelperFolders = ["bin", "app", "application", "current", "updater", "64bit", "32bit", "x64", "x86", "win64", "win32", "release"];
    private readonly Lazy<IReadOnlyList<UninstallIconFact>> programs = new(system.Programs, LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly Lazy<IReadOnlyList<string>> startMenu = new(system.StartMenu, LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly Lazy<IReadOnlyList<ShellAppFact>> shellApps = new(system.ShellApps, LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly Lazy<HashSet<string>> roots = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in Roots)
            if (system.Expand(root) is { Length: > 0 } expanded && expanded != root) set.Add(expanded.TrimEnd('\\', '/'));
        return set;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>True when the list holds something more specific than Windows' icon for the file type.</summary>
    public static bool IsSpecific(IReadOnlyList<IconRef> icons) => icons.Any(x => x.Source != IconSource.FileType);

    public IReadOnlyList<IconRef> Find(IconQuery query)
    {
        var found = new List<IconRef>();
        var seen = new HashSet<string>();
        var programsFound = new List<string>();
        var parents = new List<string>();
        string? fileType = null;
        void Add(IconRef icon) { if (seen.Add(icon.Key)) found.Add(icon); }
        void AddAll(IEnumerable<IconRef> icons) { foreach (var icon in icons) Add(icon); }
        IconRef? Registered(string raw, IconSource source)
        {
            raw = raw.Trim();
            if (raw.Length == 0) return null;
            if (IconCommand.IsIndirect(raw))
                return system.ResolveIndirectString(raw) is { Length: > 0 } resolved && Locate(resolved) is { } direct ? new IconRef(direct.Path, 0, source) : null;
            if (IconCommand.Location(system.Expand(raw)) is not { } at) return null;
            return Locate(at.Path) is { } located ? new IconRef(located.Path, at.Index, source) : null;
        }

        // What the item itself names comes first: a shortcut made for it, the icon it registered, the Store package it is.
        if (query.ShortcutPath.Length > 0) FromTarget(new(system.Expand(query.ShortcutPath), ""), 0);
        if (Registered(query.DisplayIcon, IconSource.DisplayIcon) is { } own) Add(own);
        if (query.ProductCode.Length > 0 && Registered(system.ProductIcon(query.ProductCode), IconSource.DisplayIcon) is { } product) Add(product);

        var location = query.InstallLocation.Length > 0 ? system.Expand(query.InstallLocation).Trim().Trim('"') : "";
        var appId = query.AppUserModelId.Length > 0 ? query.AppUserModelId : IconCommand.ShellAppId(query.Command) ?? "";
        // A Store app's folder holds its manifest, and the logo in it is the app's own picture.
        AddAll(PackageIcons(appId, query.PackageFamilyName, query.PackageFullName, location, declared: appId.Length > 0 || query.PackageFamilyName.Length > 0 || query.PackageFullName.Length > 0));

        var targets = IconCommand.Targets(query.Command, system.Expand).ToList();
        if (query.ExePath.Length > 0) targets.Add(new(system.Expand(query.ExePath), ""));
        foreach (var target in targets) FromTarget(target, 0);

        if (location.Length > 0) AddAll(BestFolderIcons(location, query.Name));

        foreach (var (fact, _) in Matching(query, programsFound).Take(2))
        {
            if (Registered(fact.DisplayIcon, IconSource.DisplayIcon) is { } registered) { Add(registered); continue; }
            var there = fact.InstallLocation.Length > 0 ? BestFolderIcons(system.Expand(fact.InstallLocation).Trim().Trim('"'), query.Name).ToList() : [];
            if (there.Count == 0 && fact.UninstallString.Length > 0 && UninstallerFolder(fact.UninstallString) is { } installedBy) there = [.. BestFolderIcons(installedBy, query.Name)];
            AddAll(there);
        }

        if (query.UninstallCommand.Length > 0 && UninstallerFolder(query.UninstallCommand) is { } folder) AddAll(BestFolderIcons(folder, query.Name));

        // A helper such as bin\tool.exe says little; the app's own program or icon file is in the folder around it.
        foreach (var parent in parents.Distinct(StringComparer.OrdinalIgnoreCase)) AddAll(BestFolderIcons(parent, query.Name));

        // The shortcut an installer put in the Start menu carries the app's icon even when nothing else says where the app is.
        if (StartMenuShortcut(query.Name) is { } shortcut) FromTarget(new(shortcut, ""), 0);

        // Start lists every app the person can open; one named like this (or starting this program) has the icon Start shows.
        if (ShellAppFor(query.Name, programsFound) is { } listed) AddAll(PackageIcons(listed.AppUserModelId, listed.PackageFamilyName, "", "", declared: true));

        // A name such as "Spotify" is often registered as spotify.exe even when the command line is no help.
        var guess = new string(query.Name.Where(char.IsLetterOrDigit).ToArray());
        if (guess.Length >= 3 && guess.Length == query.Name.Trim().Length && system.AppPath(guess + ".exe") is { } registeredApp && system.FileExists(registeredApp)) Add(new(registeredApp, 0, IconSource.AppPaths));

        // The shell's own picture of the program is the last specific place: for a program with no icon of its own it is only what the file type gives.
        foreach (var program in programsFound.Take(2)) Add(new(program, 0, IconSource.ShellItem));

        if (fileType is not null) Add(new(fileType, 0, IconSource.FileType));
        return found;

        void FromTarget(LaunchTarget target, int depth)
        {
            var raw = target.Path.Trim().Trim('"');
            if (raw.Length == 0 || depth > 4) return;
            if (Locate(raw) is not { } located)
            {
                if (Path.HasExtension(raw) && !StartupGuard.IsLauncher(raw)) fileType ??= raw;
                return;
            }
            var (path, via) = located;
            if (StartupGuard.IsLauncher(path)) return;
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".url")
            {
                // A web shortcut (Steam and Epic games, installed web apps) names its icon file itself.
                if (system.ReadText(path) is { } text && InternetShortcutIcon(text) is { } at && Registered(at, IconSource.Shortcut) is { } webIcon) Add(webIcon);
                return;
            }
            if (extension == ".lnk")
            {
                if (depth >= 2) return;
                var link = system.Shortcut(path);
                if (Registered(link.Icon ?? "", IconSource.Shortcut) is { } shortcutIcon) Add(shortcutIcon);
                if (!string.IsNullOrEmpty(link.AppUserModelId)) AddAll(PackageIcons(link.AppUserModelId, "", "", "", declared: true));
                if (!string.IsNullOrEmpty(link.Target)) FromTarget(new(system.Expand(link.Target), link.Arguments ?? ""), depth + 1);
                return;
            }
            fileType ??= path;
            if (Array.IndexOf(ScriptTypes, extension) >= 0) return;
            // %LocalAppData%\Microsoft\WindowsApps\app.exe is an empty link to a Store app: its picture is in the package, not in the file.
            if (system.AppExecLink(path) is { } alias)
            {
                AddAll(PackageIcons(alias.AppUserModelId, alias.PackageFamilyName, "", "", declared: true));
                if (alias.TargetPath.Length > 0) FromTarget(new(alias.TargetPath, target.Arguments), depth + 1);
                return;
            }
            // Scoop's shims are small launchers that carry no icon of the app they start.
            if (extension == ".exe" && ShimTarget(path) is { } real && Locate(real) is not null)
            {
                FromTarget(new(real, target.Arguments), depth + 1);
                return;
            }
            AddAll(PackageLogo(path));
            if (Squirrel(path, target.Arguments) is { } app) Add(new(app, 0, IconSource.Program));
            Add(new(path, 0, via));
            programsFound.Add(path);
            if (ParentAppFolder(path) is { } parent) parents.Add(parent);
        }
    }

    private (string Path, IconSource Source)? Locate(string path)
    {
        path = system.Expand(IconCommand.NormalizePath(path.Trim().Trim('"'))).Trim();
        if (path.Length == 0) return null;
        var named = Path.HasExtension(path) ? path : path + ".exe";
        if (path.IndexOfAny(['\\', '/']) >= 0)
        {
            if (system.FileExists(path)) return (Tidy(path), IconSource.Program);
            if (!Path.HasExtension(path) && system.FileExists(named)) return (Tidy(named), IconSource.Program);
        }
        else if (system.FindOnPath(named) is { } onPath) return (Tidy(onPath), IconSource.Program);
        // The file moved or the command is a bare name: the program may have registered where it really is.
        var file = Path.GetFileName(named);
        return system.AppPath(file) is { Length: > 0 } registered && system.FileExists(registered) ? (Tidy(registered), IconSource.AppPaths) : null;
    }

    // The shell turns down a path with a doubled backslash, which registry values often have.
    private static string Tidy(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    [GeneratedRegex(@"^\s*IconFile\s*=\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex UrlIconFile();

    [GeneratedRegex(@"^\s*IconIndex\s*=\s*(-?\d+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex UrlIconIndex();

    [GeneratedRegex(@"^\s*path\s*=\s*""?(.+?)""?\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ShimPath();

    // A .url file is a small INI file; its icon is "IconFile=" and "IconIndex=".
    private static string? InternetShortcutIcon(string text) =>
        UrlIconFile().Match(text) is { Success: true } file ? file.Groups[1].Value.Trim('"') + (UrlIconIndex().Match(text) is { Success: true } index ? "," + index.Groups[1].Value : "") : null;

    private string? ShimTarget(string exe) =>
        system.ReadText(Path.ChangeExtension(exe, ".shim")) is { } text && ShimPath().Match(text) is { Success: true } match ? system.Expand(match.Groups[1].Value.Trim()) : null;

    private string? ParentAppFolder(string exe)
    {
        if (Path.GetDirectoryName(exe) is not { } directory || Segments(directory) < 4 || Array.IndexOf(HelperFolders, Path.GetFileName(directory).ToLowerInvariant()) < 0) return null;
        return Path.GetDirectoryName(directory) is { } parent && Segments(parent) >= 3 && !roots.Value.Contains(parent.TrimEnd('\\', '/')) ? parent : null;
    }

    private string? StartMenuShortcut(string name)
    {
        var wanted = Core(name);
        if (wanted.Length < 3) return null;
        string? best = null; var bestScore = 0;
        foreach (var shortcut in startMenu.Value)
        {
            var stem = Core(Path.GetFileNameWithoutExtension(shortcut));
            var folder = Core(Path.GetFileName(Path.GetDirectoryName(shortcut) ?? ""));
            var score = Math.Max(Related(wanted, stem), Related(wanted, folder) - 1);
            if (score > bestScore) { best = shortcut; bestScore = score; }
        }
        return best;
    }

    // ---- The Apps folder: what Start lists ----

    private static readonly HashSet<string> StopTokens = ["app", "apps", "the", "for", "and", "of", "windows", "microsoft", "desktop", "client", "free", "pro", "edition", "software", "version"];

    /// <summary>The Start entry for this program: it starts one of the programs found, or has the same name (or the same words, as "Windows Terminal" and "Terminal"). Never merely the same maker.</summary>
    private ShellAppFact? ShellAppFor(string name, IReadOnlyList<string> found)
    {
        var wanted = Core(name);
        var words = Significant(name);
        ShellAppFact? best = null; var bestScore = 0;
        foreach (var app in shellApps.Value)
        {
            var score = app.TargetPath.Length > 0 && found.Any(x => string.Equals(x, Tidy(system.Expand(app.TargetPath)), StringComparison.OrdinalIgnoreCase)) ? 4 : 0;
            if (score == 0 && wanted.Length >= 3 && Core(app.Name) is { Length: >= 3 } other)
            {
                var theirs = Significant(app.Name);
                score = wanted == other ? 3 : words.Count > 0 && words.SequenceEqual(theirs) && string.Concat(words).Length >= 4 ? 2 : 0;
            }
            if (score > bestScore) { best = app; bestScore = score; }
        }
        return best;
    }

    private static List<string> Words(string text) => [.. WordSplit().Split(Noise().Replace(text, " ").ToLowerInvariant()).Where(x => x.Length > 0)];
    private static List<string> Significant(string text) => [.. Words(text).Where(x => !StopTokens.Contains(x))];

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex WordSplit();

    // ---- Store apps: the logo in the manifest is better than the executable's own icon ----

    private IEnumerable<IconRef> PackageLogo(string exe)
    {
        if (!exe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return [];
        var folder = Path.GetDirectoryName(exe);
        for (var step = 0; step < 4 && !string.IsNullOrEmpty(folder) && !folder.EndsWith("WindowsApps", StringComparison.OrdinalIgnoreCase); step++, folder = Path.GetDirectoryName(folder))
            if (system.ReadText(Path.Combine(folder, "AppxManifest.xml")) is not null)
                return PackageIcons("", "", "", folder, declared: false);
        return [];
    }

    /// <summary>
    /// What the Store package an item is shows: the logo in its manifest, then the picture Start shows for it. The package is found from the folder it was given, else from its full or family name (or the
    /// family in an app id). The picture Start shows is added when the item <paramref name="declared"/> its identity; otherwise only when Start really lists the package.
    /// </summary>
    private IEnumerable<IconRef> PackageIcons(string aumid, string family, string fullName, string location, bool declared)
    {
        if (aumid.Length == 0 && family.Length == 0 && fullName.Length == 0 && location.Length == 0) yield break;
        if (family.Length == 0) family = FamilyOfAppId(aumid);
        if (family.Length == 0) family = FamilyOfFullName(fullName);
        var folder = location;
        var manifest = ReadManifest(folder);
        if (manifest is null)
        {
            folder = (fullName.Length > 0 ? system.PackagePath(fullName) : null) ?? (family.Length > 0 ? system.PackagePath(family) : null) ?? "";
            manifest = ReadManifest(folder);
        }
        if (fullName.Length == 0 && folder.Length > 0 && Path.GetFileName(folder.TrimEnd('\\', '/')) is { } named && FamilyOfFullName(named).Length > 0) fullName = named;
        if (family.Length == 0) family = FamilyOfFullName(fullName);

        var wantedApp = aumid.Contains('!') ? aumid[(aumid.IndexOf('!') + 1)..] : "";
        if (manifest is not null && LogoOf(manifest, folder, fullName, family, wantedApp) is { } logo) yield return new(logo, 0, IconSource.Package);

        var id = aumid;
        if (id.Length == 0 && family.Length > 0)
        {
            var manifestApp = manifest is null ? "" : ManifestAppId(manifest);
            var listed = shellApps.Value.Where(x => string.Equals(x.PackageFamilyName, family, StringComparison.OrdinalIgnoreCase)).ToList();
            id = (listed.FirstOrDefault(x => manifestApp.Length > 0 && x.AppUserModelId.EndsWith("!" + manifestApp, StringComparison.OrdinalIgnoreCase)) ?? listed.FirstOrDefault())?.AppUserModelId
                ?? (declared && manifestApp.Length > 0 ? $"{family}!{manifestApp}" : "");
        }
        if (id.Length > 0) yield return new(id, 0, IconSource.ShellApp);
    }

    private XDocument? ReadManifest(string folder)
    {
        if (folder.Length == 0 || system.ReadText(Path.Combine(folder, "AppxManifest.xml")) is not { } xml) return null;
        try { return XDocument.Parse(xml); }
        catch (XmlException) { return null; }
    }

    private static string FamilyOfAppId(string aumid) =>
        aumid.IndexOf('!') is > 0 and var bang && aumid[..bang].Contains('_') ? aumid[..bang] : "";

    // Name_Version_Architecture_ResourceId_PublisherId is in the family Name_PublisherId.
    private static string FamilyOfFullName(string fullName) =>
        fullName.Split('_') is { Length: >= 5 } parts && parts[0].Length > 0 && parts[4].Length > 0 ? $"{parts[0]}_{parts[4]}" : "";

    private static IEnumerable<XElement> Elements(XDocument document, string name) => document.Descendants().Where(x => x.Name.LocalName == name);

    private static bool Hidden(XElement visual) => string.Equals(visual.Attribute("AppListEntry")?.Value, "none", StringComparison.OrdinalIgnoreCase);

    // The app Start shows is the one with a visible tile; the manifest's other applications (helpers, background tasks) are not it.
    private static string ManifestAppId(XDocument document)
    {
        var applications = Elements(document, "Application").ToList();
        var shown = applications.FirstOrDefault(x => x.Elements().Any(v => v.Name.LocalName == "VisualElements" && !Hidden(v))) ?? applications.FirstOrDefault();
        return shown?.Attribute("Id")?.Value ?? "";
    }

    private static readonly string[] LogoAttributes = ["Square44x44Logo", "Square150x150Logo", "Square71x71Logo", "Square30x30Logo", "Logo"];

    private string? LogoOf(XDocument document, string folder, string fullName, string family, string appId)
    {
        var all = Elements(document, "VisualElements").ToList();
        var visuals = new List<XElement>();
        // The application named by the app id has its own tile; otherwise the first one Start would show.
        if (appId.Length > 0 && Elements(document, "Application").FirstOrDefault(x => string.Equals(x.Attribute("Id")?.Value, appId, StringComparison.OrdinalIgnoreCase)) is { } chosen)
            visuals.AddRange(chosen.Elements().Where(x => x.Name.LocalName == "VisualElements"));
        visuals.AddRange(all.Where(x => !Hidden(x)));
        visuals.AddRange(all);
        foreach (var visual in visuals.Distinct())
            foreach (var attribute in LogoAttributes)
                if (visual.Attribute(attribute)?.Value is { } name && !string.IsNullOrWhiteSpace(name) && PickLogo(folder, name.Trim(), fullName, family) is { } logo) return logo;
        var properties = Elements(document, "Properties").FirstOrDefault()?.Elements().FirstOrDefault(x => x.Name.LocalName == "Logo")?.Value;
        return !string.IsNullOrWhiteSpace(properties) ? PickLogo(folder, properties.Trim(), fullName, family) : null;
    }

    private string? PickLogo(string folder, string relative, string fullName, string family)
    {
        // "ms-resource:" names a resource in the package's index, which only Windows can turn into the file.
        if (relative.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            return Existing(system.ResolveIndirectString(fullName.Length > 0 ? $"@{{{fullName}?{relative}}}" : $"@{{{Path.Combine(folder, "resources.pri")}?{relative}}}"));
        var full = Path.Combine(folder, relative.Replace('/', '\\'));
        var directory = Path.GetDirectoryName(full);
        if (directory is null) return null;
        var pattern = Path.GetFileNameWithoutExtension(full) + "*" + Path.GetExtension(full);
        // The pictures are named for their scale and theme (Logo.scale-200.png) or sit in folders that are (scale-200\Logo.png, theme-dark\Logo.png).
        var candidates = new List<string>(system.Files(directory, pattern));
        foreach (var inner in system.Subfolders(directory).Where(IsQualifier))
        {
            candidates.AddRange(system.Files(inner, pattern));
            foreach (var deeper in system.Subfolders(inner).Where(IsQualifier)) candidates.AddRange(system.Files(deeper, pattern));
        }
        var best = candidates.Select(x => (File: x, Score: LogoScore(Path.GetRelativePath(directory, x)))).Where(x => x.Score > 0).OrderByDescending(x => x.Score).FirstOrDefault();
        if (best.File is not null) return best.File;
        if (system.FileExists(full)) return full;
        return FromResources(folder, relative, fullName, family);
    }

    // Windows 11 splits a package's scale packs from the package, so the file is not in the folder at all, only in its resource index.
    private string? FromResources(string folder, string relative, string fullName, string family)
    {
        var slashed = relative.Replace('\\', '/');
        var package = fullName.Length > 0 ? fullName : family.Length > 0 ? system.PackageFullName(family) ?? "" : "";
        if (package.Length > 0 && package.Split('_')[0] is { Length: > 0 } name && Existing(system.ResolveIndirectString($"@{{{package}?ms-resource://{name}/Files/{slashed}}}")) is { } byName) return byName;
        return Existing(system.ResolveIndirectString($"@{{{Path.Combine(folder, "resources.pri")}?ms-resource:///Files/{slashed}}}"));
    }

    private string? Existing(string? path) => path is { Length: > 0 } && system.FileExists(path) ? path : null;

    private static bool IsQualifier(string folder) =>
        Path.GetFileName(folder.TrimEnd('\\', '/')) is var name && (name.StartsWith("scale-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("targetsize-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("theme-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("contrast-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("altform-", StringComparison.OrdinalIgnoreCase));

    // Store apps ship a glyph for each theme (white for dark, black for light) next to a plated logo that suits both. The glyph for the current theme wins, the other theme's would vanish, and the plated logo is the safe middle.
    private int LogoScore(string file)
    {
        var name = file.ToLowerInvariant();
        if (name.Contains("contrast-")) return 0;
        var score = 1;
        var onDark = dark?.Invoke() ?? true;
        if (name.Contains("altform-lightunplated")) score += onDark ? -40 : 50;
        else if (name.Contains("altform-unplated")) score += onDark ? 50 : -40;
        if (name.Contains("theme-dark")) score += onDark ? 45 : -35;
        else if (name.Contains("theme-light")) score += onDark ? -35 : 45;
        var size = TargetSize().Match(name);
        var scale = Scale().Match(name);
        if (size.Success) score += Math.Max(0, 40 - Math.Abs(int.Parse(size.Groups[1].Value) - 48));
        else if (scale.Success) score += int.Parse(scale.Groups[1].Value) switch { 200 => 20, 100 or 150 => 15, _ => 10 };
        else score += 10;
        return Math.Max(score, 1);
    }

    [GeneratedRegex(@"targetsize-(\d+)")]
    private static partial Regex TargetSize();

    [GeneratedRegex(@"scale-(\d+)")]
    private static partial Regex Scale();

    // Squirrel and Velopack apps (Discord, Slack, GitHub Desktop) start through Update.exe, whose own icon says nothing; the app lives in the newest app-* folder (or current).
    private string? Squirrel(string path, string arguments) => IconCommand.SquirrelApp(path, arguments, system.Subfolders, system.FileExists);

    // ---- What programs registered when they were installed ----

    /// <summary>Installed programs that look like the same thing: they live around the program found, or are named like it. Best first.</summary>
    private IEnumerable<(UninstallIconFact Fact, int Score)> Matching(IconQuery query, IReadOnlyList<string> found)
    {
        var name = Core(query.Name);
        var scored = new List<(UninstallIconFact, int)>();
        foreach (var fact in programs.Value)
        {
            if (fact.DisplayIcon.Length == 0 && fact.InstallLocation.Length == 0 && fact.UninstallString.Length == 0) continue;
            var score = 0;
            var location = system.Expand(fact.InstallLocation).Trim().Trim('"');
            var icon = IconCommand.Location(system.Expand(fact.DisplayIcon))?.Path;
            foreach (var exe in found)
            {
                if (location.Length > 0 && Shares(exe, location)) score = Math.Max(score, 3);
                if (icon is not null && Shares(exe, Path.GetDirectoryName(icon) ?? "")) score = Math.Max(score, 3);
            }
            score = Math.Max(score, Related(name, Core(fact.Name)));
            if (score > 0) scored.Add((fact, score));
        }
        return scored.OrderByDescending(x => x.Item2);
    }

    // The program sits in (or beside) the registered folder, which must be its own folder rather than Program Files itself.
    private bool Shares(string exe, string folder)
    {
        folder = folder.TrimEnd('\\', '/');
        if (folder.Length == 0 || roots.Value.Contains(folder) || Segments(folder) < 3) return false;
        return exe.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase) || exe.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static int Segments(string path) => path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Length;
    private static string Plain(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>A name boiled down to what identifies the app: no brackets, version numbers or "x64", letters and digits only.</summary>
    private static string Core(string text) => Plain(Noise().Replace(text, " "));

    // 3 for the same name, 2 when one starts with the other ("7-Zip" and "7-Zip File Manager"), else 0.
    private static int Related(string a, string b)
    {
        if (a.Length < 3 || b.Length < 3) return 0;
        if (a == b) return 3;
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return (shorter.Length >= 4 && longer.StartsWith(shorter, StringComparison.Ordinal)) || (shorter.Length >= 6 && longer.Contains(shorter, StringComparison.Ordinal)) ? 2 : 0;
    }

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]|\bv?\d+(?:[.\-_]\d+)+\b|\b(?:x64|x86|64-bit|32-bit|amd64|win64|win32|edition|setup|installer)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Noise();

    // ---- Looking inside an install folder ----

    private static readonly string[] SkipPrefixes = ["unins", "uninst", "setup", "install", "update", "upgrade", "crash", "report", "elevate", "vc_redist", "vcredist", "dxsetup", "notification", "diagnos", "cleanup", "repair", "dotnet", "msiexec"];
    private static readonly string[] ArchSuffixes = ["win64", "win32", "x64", "x86", "64", "32"];
    private static readonly string[] IconFolders = ["", "resources", "icons", "assets"];
    private static readonly string[] GenericIcons = ["app", "icon", "logo", "main", "application"];

    /// <summary>
    /// The icons an app's folder offers, best first: the program that most likely is the app (one named like it, or the only candidate left once installers and helpers are set aside; looked for
    /// in the folder, bin, app, current and the newest app-* folder), then an icon file (one named like the app, app.ico or the only one).
    /// </summary>
    private IEnumerable<IconRef> BestFolderIcons(string folder, string name)
    {
        folder = folder.TrimEnd('\\', '/');
        if (folder.Length == 0 || roots.Value.Contains(folder)) yield break;
        var wanted = Core(name);
        var words = Words(name);
        var significant = Significant(name);
        foreach (var place in Places(folder))
        {
            var candidates = system.Files(place, "*.exe").Where(x => !Skipped(Path.GetFileNameWithoutExtension(x))).ToList();
            if (candidates.Count == 0) continue;
            // Of the programs that are named like the app, the one whose name is closest to it (7zFM over 7z for "7-Zip").
            var named = candidates.Select(x => (File: x, Stem: Stem(Path.GetFileNameWithoutExtension(x))))
                .Where(x => IsNamedLike(x.Stem, wanted, words, significant)).OrderBy(x => Math.Abs(x.Stem.Length - wanted.Length)).ToList();
            if (named.Count > 0) { yield return new(named[0].File, 0, IconSource.Folder); break; }
            if (candidates.Count == 1) { yield return new(candidates[0], 0, IconSource.Folder); break; }
        }
        foreach (var inside in IconFolders)
        {
            var icons = system.Files(inside.Length == 0 ? folder : Path.Combine(folder, inside), "*.ico").Where(x => !Skipped(Path.GetFileNameWithoutExtension(x))).ToList();
            if (icons.Count == 0) continue;
            var pick = icons.FirstOrDefault(x => IsNamedLike(Stem(Path.GetFileNameWithoutExtension(x)), wanted, words, significant))
                ?? icons.FirstOrDefault(x => Array.IndexOf(GenericIcons, Plain(Path.GetFileNameWithoutExtension(x))) >= 0)
                ?? (icons.Count == 1 ? icons[0] : null);
            if (pick is null) continue;
            yield return new(pick, 0, IconSource.Folder);
            break;
        }
    }

    private IEnumerable<string> Places(string folder)
    {
        var places = new List<string> { folder, Path.Combine(folder, "bin"), Path.Combine(folder, "app"), Path.Combine(folder, "current"), Path.Combine(folder, "Application"),
            Path.Combine(folder, "bin", "64bit"), Path.Combine(folder, "bin", "x64"), Path.Combine(folder, "bin", "win64") };
        var subfolders = system.Subfolders(folder);
        // Squirrel keeps each version in app-<version>: the newest is the one that is installed.
        places.AddRange(subfolders.Where(IsVersionFolder).OrderByDescending(x => IconCommand.VersionOf(Path.GetFileName(x)), Comparer<Version?>.Default).ThenByDescending(x => x, StringComparer.OrdinalIgnoreCase).Take(3));
        places.AddRange(subfolders.Where(x => !IsVersionFolder(x)).Take(12));
        return places.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsVersionFolder(string folder) => Path.GetFileName(folder).StartsWith("app-", StringComparison.OrdinalIgnoreCase);

    // A program's own name without what its maker adds for the build: obs64, idea64, gimp-2.10 and 7zFM are OBS, IDEA, GIMP and 7-Zip's.
    private static string Stem(string file)
    {
        var stem = Core(file);
        foreach (var arch in ArchSuffixes)
            if (stem.Length > arch.Length + 1 && stem.EndsWith(arch, StringComparison.Ordinal)) return stem[..^arch.Length];
        return stem;
    }

    // The program's name and the app's run into each other, or it is one of the app's words (obs for "OBS Studio"), or it is the app's initials (wt for "Windows Terminal", 7z and 7zFM for "7-Zip").
    private static bool IsNamedLike(string stem, string wanted, List<string> words, List<string> significant)
    {
        if (stem.Length < 2 || wanted.Length < 3) return false;
        if (wanted.StartsWith(stem, StringComparison.Ordinal) || (stem.Length >= 3 && (wanted.Contains(stem, StringComparison.Ordinal) || stem.Contains(wanted, StringComparison.Ordinal) || significant.Contains(stem)))) return true;
        var initials = string.Concat(words.Select(x => x[0]));
        return initials.Length >= 2 && stem.StartsWith(initials, StringComparison.Ordinal) && stem.Length <= initials.Length + 2;
    }

    private static bool Skipped(string stem) =>
        Array.Exists(SkipPrefixes, x => stem.StartsWith(x, StringComparison.OrdinalIgnoreCase)) || stem.Contains("helper", StringComparison.OrdinalIgnoreCase) || stem.Contains("crashpad", StringComparison.OrdinalIgnoreCase);

    // An uninstaller usually sits in the program's own folder, but not when Windows Installer or a setup cache keeps it.
    private string? UninstallerFolder(string command)
    {
        foreach (var target in IconCommand.Targets(command, system.Expand))
        {
            if (Locate(target.Path) is not { } located || Path.GetDirectoryName(located.Path) is not { } folder) continue;
            if (folder.Contains(@"\Installer", StringComparison.OrdinalIgnoreCase) || folder.Contains("Package Cache", StringComparison.OrdinalIgnoreCase) || folder.Contains(@"\Temp", StringComparison.OrdinalIgnoreCase)) continue;
            if (roots.Value.Contains(folder.TrimEnd('\\')) || Segments(folder) < 3) continue;
            return folder;
        }
        return null;
    }
}
