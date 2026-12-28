using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>What a program has lost: files that are gone, and files that are there but certainly broken (empty, cut short or blank inside).</summary>
public sealed record Loss(IReadOnlyList<string> Missing, IReadOnlyList<string> Damaged)
{
    public static readonly Loss None = new([], []);
    /// <summary>Runtimes it waits for that were never its own files, so nothing of the program itself is lost.</summary>
    public IReadOnlyList<RuntimeNeed> Needs { get; init; } = [];
    public bool Any => Missing.Count + Damaged.Count > 0;
    public Loss With(Loss other) => !other.Any && other.Needs.Count == 0 ? this
        : new([.. Missing.Union(other.Missing, StringComparer.OrdinalIgnoreCase)], [.. Damaged.Union(other.Damaged, StringComparer.OrdinalIgnoreCase)]) { Needs = [.. Needs.Union(other.Needs)] };
}

public static partial class InstallRepair
{
    // ---- Whether an installed program can start ----

    /// <summary>How many of a program's own libraries are followed: more than any real one starts with.</summary>
    private const int MostLibraries = 400;

    /// <summary>
    /// What keeps a program from starting: itself, or a library it (or one of its own libraries) is linked to that Windows would not find, which is the "code execution cannot proceed" message.
    /// Only what Windows needs before the first line of the program runs is judged; what it loads later may be optional.
    /// </summary>
    internal static Loss LostToStart(IInstallSystem system, string program)
    {
        if (system.FileGone(program)) return new([program], []);
        if (Path.GetDirectoryName(program) is not { Length: > 0 } folder) return Loss.None;
        List<string> missing = [], damaged = [];
        List<RuntimeNeed> needs = [];
        var bits64 = system.Is64Bit(program);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { program };
        var queue = new Queue<string>([program]);
        while (queue.TryDequeue(out var file))
        {
            if (system.UninstallerDamaged(file) || system.Altered(file)) { damaged.Add(file); continue; }
            foreach (var library in system.LibrariesOf(file))
            {
                // Names Windows answers itself, without a file.
                if (library.StartsWith("api-ms-", StringComparison.OrdinalIgnoreCase) || library.StartsWith("ext-ms-", StringComparison.OrdinalIgnoreCase)) continue;
                var own = Path.Combine(folder, library);
                if (seen.Count >= MostLibraries || !seen.Add(own)) continue;
                if (system.FileExists(own)) queue.Enqueue(own);
                // A runtime Microsoft hands out separately has a copy for each kind of program, and the other kind's is no use to this one.
                else if (bits64 is { } wide && RuntimeOf(library, wide) is { } runtime)
                {
                    if (!system.LibraryInWindows(library, wide) && (system.LibraryInWindows(library, !wide) || !system.LibraryElsewhere(program, library)) && system.FileGone(own) && !system.ContainsFile(folder, library)) needs.Add(runtime);
                }
                else if (!system.LibraryElsewhere(program, library) && system.FileGone(own)) missing.Add(own);
            }
        }
        if (damaged.Count == 0 && missing.Count == 0) missing.AddRange(LostBody(system, program, folder));
        if (damaged.Count == 0 && missing.Count == 0) needs.AddRange(DotNetNeeds(system, program));
        return new(missing, damaged) { Needs = needs };
    }

    /// <summary>What is the program itself when its .exe only starts it, and is gone: the library beside a .NET program, the compiled app of a Flutter one, the app.asar and the engine files of an Electron one.</summary>
    private static IReadOnlyList<string> LostBody(IInstallSystem system, string program, string folder)
    {
        var name = Path.Combine(folder, Path.GetFileNameWithoutExtension(program));
        if (system.FileExists(name + ".runtimeconfig.json") && system.FileGone(name + ".dll")) return [name + ".dll"];
        // A debug build of a Flutter program has no app.so, but nobody installs one: it would need the whole toolkit.
        if (system.LibrariesOf(program).Contains("flutter_windows.dll", StringComparer.OrdinalIgnoreCase)) return Path.Combine(folder, "data", "app.so") is var compiled && system.FileGone(compiled) ? [compiled] : [];
        var resources = Path.Combine(folder, "resources");
        string Beside(string file) => Path.Combine(folder, file);
        // Every Electron program has these beside it; the two other ways to build on Chromium name their own library.
        if (!system.FolderExists(resources) || !system.FileExists(Beside("chrome_100_percent.pak")) || system.FileExists(Beside("libcef.dll")) || system.FileExists(Beside("nw.dll"))) return [];
        var app = Path.Combine(resources, "app.asar");
        var packed = system.FolderExists(Path.Combine(resources, "app")) || system.FilesIn(resources).Any(x => x.EndsWith(".asar", StringComparison.OrdinalIgnoreCase));
        if (!packed && !system.FileExists(Beside("ffmpeg.dll"))) return [];
        return [.. new[] { "ffmpeg.dll", "icudtl.dat", "resources.pak" }.Select(Beside).Concat(packed ? [] : [app]).Where(system.FileGone)];
    }

    /// <summary>Programs with their own installer (Inno Setup, NSIS, Squirrel and others) whose uninstaller works but which cannot start, and WinGet's portable packages that lost a file.</summary>
    private static IEnumerable<RepairFinding> DamagedEntries(IInstallSystem system, IReadOnlyList<UninstallEntry> entries, Lazy<IReadOnlyList<ShortcutFile>> shortcuts, Lazy<IReadOnlyList<ServiceProgram>> services, Action<(string, string, RuntimeNeed)> needs)
    {
        if (system.InstallerBusy()) return [];
        // Read before the threads start: they would all wait for it, and with them everything else that shares them.
        var (links, dead) = (shortcuts.Value, services.Value);
        return entries.AsParallel().AsOrdered().WithDegreeOfParallelism(Workers).Select(x => DamagedEntry(system, x, links, dead, needs)).OfType<RepairFinding>();
    }

    private static RepairFinding? DamagedEntry(IInstallSystem system, UninstallEntry entry, IReadOnlyList<ShortcutFile> shortcuts, IReadOnlyList<ServiceProgram> dead, Action<(string, string, RuntimeNeed)> needs)
    {
        if (string.IsNullOrWhiteSpace(entry.Name) || entry.IsUpdate || entry.SystemComponent || ProductCode(entry) is not null || VisualStudioEntries.InstallPath(entry) is not null) return null;
        // An entry without a working uninstaller is reported as that.
        if (!HasUninstaller(system, entry)) return null;
        var loss = entry.Portable ? PortableLoss(system, entry) : SquirrelFolder(system, entry) is { } squirrel ? SquirrelLoss(system, entry, squirrel, shortcuts) : ProgramLoss(system, entry, shortcuts);
        // A program whose service is gone may open and still do nothing: its service is the part that works.
        if (dead.Count > 0 && HomeOf(system, entry) is { Length: > 0 } home && dead.Where(x => ShortcutPlaces.Under(x.Program, home) && !Moved(system, x.Program, home)).Select(x => x.Program).ToList() is { Count: > 0 } gone) loss = loss.With(new(gone, []));
        foreach (var need in loss.Needs) needs((entry.Name, HomeOf(system, entry), need));
        if (!loss.Any) return null;
        var why = loss.Damaged.Count > 0 ? WhyDamaged : "An antivirus or a cleaner may have removed it.";
        return new($"files:{entry.Key}", RepairKind.DamagedProgram, entry.Name,
            $"{Tell(loss)} while the rest of the program is still installed, so it cannot work properly. {why} TidyWindow has WinGet install the same version over it, when downloading is allowed, and checks afterwards that it is whole again.",
            loss.Missing.Concat(loss.Damaged).First(), RepairLevel.Review, [], Alive: true, Entry: entry, Missing: loss.Missing, Damaged: loss.Damaged);
    }

    /// <summary>What "damaged" means and where it comes from: every way a file is found to be broken.</summary>
    private const string WhyDamaged = "A damaged file is empty, cut short, blank inside, or no longer what its maker signed; a crash, a power cut, a failing disk, a virus or a patch can leave it like that.";

    /// <summary>What a program lost, as the start of a sentence: "core.dll is missing and widget.exe is damaged".</summary>
    private static string Tell(Loss loss)
    {
        static string Part(IReadOnlyList<string> files, string what) => files.Count == 0 ? "" : $"{Names(files)} {(files.Count == 1 ? "is" : "are")} {what}";
        return string.Join(" and ", new[] { Part(loss.Missing, "missing"), Part(loss.Damaged, "damaged") }.Where(x => x.Length > 0));
    }

    /// <summary>The file its list entry shows the icon of and the ones its shortcuts start are what a person opens: all of them gone, or one that is there and cannot start, is a broken program.</summary>
    private static Loss ProgramLoss(IInstallSystem system, UninstallEntry entry, IReadOnlyList<ShortcutFile> shortcuts)
    {
        var folder = HomeOf(system, entry);
        // An icon that is only the uninstaller's says nothing about the program.
        var icon = MainFile(system, entry) is { } main && !UninstallerLike().IsMatch(Path.GetFileName(main)) ? main : null;
        if (icon is not null && system.FileGone(icon)) return Moved(system, icon, folder) ? Loss.None : new([icon], []);

        var started = StartedFrom(system, folder, shortcuts).Select(x => x.Target).Where(x => !UninstallerLike().IsMatch(Path.GetFileName(x)));
        var programs = started.Prepend(icon).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var there = programs.Where(x => !system.FileGone(x)).ToList();
        if (there.Count == 0) return new([.. programs.Where(x => !Moved(system, x, folder))], []);
        return there.Aggregate(Loss.None, (loss, x) => loss.With(LostToStart(system, x)));
    }

    /// <summary>A program that updates itself keeps each version in its own folder and may leave its entry or a shortcut naming the last one: the file is then still somewhere under its folder.</summary>
    private static bool Moved(IInstallSystem system, string file, string folder)
    {
        if (!ShortcutPlaces.Under(file, folder)) folder = Path.GetDirectoryName(file) ?? "";
        if (Path.GetDirectoryName(folder) is { } parent && !system.FolderExists(folder) && IsSpecificFolder(parent)) folder = parent;
        return system.ContainsFile(folder, Path.GetFileName(file));
    }

    /// <summary>The programs in a folder of their own that shortcuts start, and what each is handed.</summary>
    private static IEnumerable<(string Target, string Arguments)> StartedFrom(IInstallSystem system, string folder, IReadOnlyList<ShortcutFile> shortcuts) =>
        !IsSpecificFolder(folder) ? [] : shortcuts.Where(x => !x.Unparsed && !x.Unreadable && !x.IsUrl).Select(x => (Target: system.Expand(x.Target.Trim().Trim('"')), x.Arguments))
            .Where(x => x.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && ShortcutPlaces.Under(x.Target, folder));

    // ---- Squirrel (Postman, Discord, GitHub Desktop, Slack): Update.exe, and each version in a folder named app-1.2.3 ----

    private static string? SquirrelFolder(IInstallSystem system, UninstallEntry entry) =>
        Launched(system, string.IsNullOrWhiteSpace(entry.UninstallString) ? entry.QuietUninstallString : entry.UninstallString).Select(x => system.Expand(x.Trim().Trim('"')))
            .FirstOrDefault(x => string.Equals(Path.GetFileName(x), "Update.exe", StringComparison.OrdinalIgnoreCase) && system.FileExists(x)) is { } updater
        && Path.GetDirectoryName(updater) is { } folder && IsSpecificFolder(folder) ? folder : null;

    private static Loss SquirrelLoss(IInstallSystem system, UninstallEntry entry, string folder, IReadOnlyList<ShortcutFile> shortcuts)
    {
        // What it is opened by: a shortcut to Update.exe naming the program to start, or to the small program of the same name beside it.
        var names = StartedFrom(system, folder, shortcuts).Select(x => ProcessStart().Match(x.Arguments) is { Success: true } start ? start.Groups[1].Value : Path.GetFileName(x.Target))
            .Where(x => !UninstallerLike().IsMatch(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0) return Loss.None;
        var versions = system.FoldersIn(folder).Where(x => Path.GetFileName(x).StartsWith("app-", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => Version.TryParse(Path.GetFileName(x)[4..].Split('-')[0], out var version) ? version : new Version(0, 0)).ToList();
        var newest = versions.FirstOrDefault() ?? Path.Combine(folder, "app-" + entry.Version);
        var losses = names.Select(name => versions.Select(x => LostToStart(system, Path.Combine(x, name))).FirstOrDefault(x => !x.Any) ?? LostToStart(system, Path.Combine(newest, name))).ToList();
        // One version that works is enough: an update may be half way, and Update.exe starts what is there.
        return losses.All(x => x.Any) ? losses.Aggregate((x, y) => x.With(y)) : Loss.None;
    }

    [GeneratedRegex(@"--processStart(?:AndWait)?[=\s]+""?([^""\s]+\.exe)", RegexOptions.IgnoreCase)]
    private static partial Regex ProcessStart();

    // ---- WinGet's portable packages, which have no installer: WinGet unpacks them and notes every file ----

    private static Loss PortableLoss(IInstallSystem system, UninstallEntry entry)
    {
        var files = system.PortableFiles(entry);
        return new([.. files.Where(system.FileGone)], [.. files.Where(x => system.UninstallerDamaged(x) || system.Altered(x))])
            { Needs = [.. files.Where(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Take(20).SelectMany(x => LostToStart(system, x).Needs).Distinct()] };
    }

    /// <summary>A WinGet portable package whose own folder is gone: nothing of it is left but its list entry.</summary>
    private static bool PortableGone(IInstallSystem system, UninstallEntry entry) =>
        entry.Portable && system.Expand(entry.InstallLocation.Trim().Trim('"')) is { Length: > 3 } folder && !system.FolderExists(folder) && system.DriveAvailable(folder);
}
