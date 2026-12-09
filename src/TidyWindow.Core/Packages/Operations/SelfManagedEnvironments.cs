namespace TidyWindow.Next.Core;

/// <summary>An environment that updates itself through its own package manager. <see cref="Command"/> is what a person runs in it, or null when it has a setup program instead.</summary>
public sealed record SelfManagedEnvironment(string Engine, string? Command, string Note);

/// <summary>
/// Rolling-release and bootstrap-once environments (MSYS2, Cygwin, Conda, Rustup, TeX, WSL Linux distributions, JetBrains Toolbox IDEs) and self-updating game launchers (Steam, Epic, Battle.net…) whose installer only works on a fresh machine: run over the existing folder it refuses ("folder already exists")
/// or damages the install, and the version Windows lists never moves when the environment updates itself. WinGet's newer "version" for them is therefore never offered or applied;
/// the page says how the environment updates instead. TidyWindow never runs the environment's own tools (<c>pacman.exe</c> is unsigned, and <c>pacman -Syu</c> can end its own terminal), it only offers the command to copy.
/// </summary>
public static class SelfManagedEnvironments
{
    private static readonly SelfManagedEnvironment Msys2 = new("pacman", "pacman -Syu", "MSYS2 is a rolling release updated with pacman -Syu, not its installer.");
    private static readonly SelfManagedEnvironment Cygwin = new("Cygwin Setup", null, "Cygwin updates through its own setup manager, not a fresh installer.");
    private static readonly SelfManagedEnvironment Conda = new("conda", "conda update --all", "Conda environments update with conda update --all, not a fresh installer.");
    private static readonly SelfManagedEnvironment Rustup = new("rustup", "rustup update", "Rust toolchains update with rustup update, not its installer.");
    private static readonly SelfManagedEnvironment Tex = new("TeX package manager", null, "TeX distributions update through their own package manager, not a fresh installer.");
    private const string WslNote = "Linux distributions on WSL update inside their Linux shell, not through a Windows installer.";
    private static readonly SelfManagedEnvironment WslApt = new("WSL Linux package manager", "sudo apt update && sudo apt upgrade", WslNote);
    private static readonly SelfManagedEnvironment Wsl = new("WSL Linux package manager", null, WslNote);
    private static readonly SelfManagedEnvironment Toolbox = new("JetBrains Toolbox", null, "Managed by JetBrains Toolbox. Update it in JetBrains Toolbox so WinGet doesn’t install a second copy.");
    // A launcher keeps itself current when opened; WinGet's manifest stays on the bootstrapper's number (Steam 2.10.91.91 is from 2014) or fails over a custom install folder (Battle.net 0x8A15005F).
    private static SelfManagedEnvironment Launcher(string name) => new(name, null, $"{name} updates itself automatically when opened.");
    private static readonly SelfManagedEnvironment Steam = Launcher("Steam"), Epic = Launcher("Epic Games Launcher"), BattleNet = Launcher("Battle.net"), Ubisoft = Launcher("Ubisoft Connect"),
        EaApp = Launcher("EA app"), Gog = Launcher("GOG Galaxy"), Riot = new("Riot Client", null, "Riot games update automatically through Riot Client.");

    private static readonly Dictionary<string, SelfManagedEnvironment> ById = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MSYS2.MSYS2"] = Msys2,
        ["Cygwin.Cygwin"] = Cygwin,
        ["Anaconda.Anaconda3"] = Conda,
        ["Anaconda.Miniconda3"] = Conda,
        ["CondaForge.Miniforge3"] = Conda,
        ["CondaForge.Miniforge3.PyPy3"] = Conda,
        ["CondaForge.Mambaforge"] = Conda,
        ["CondaForge.Mambaforge.PyPy3"] = Conda,
        ["Rustlang.Rustup"] = Rustup,
        ["MiKTeX.MiKTeX"] = Tex,
        ["Git.SDK"] = Msys2,
        ["Cygwin.CygwinSetup"] = Cygwin,
        ["Debian.Debian"] = WslApt,
        ["Valve.Steam"] = Steam,
        ["EpicGames.EpicGamesLauncher"] = Epic,
        ["Blizzard.BattleNet"] = BattleNet,
        ["Ubisoft.Connect"] = Ubisoft,
        ["ElectronicArts.EADesktop"] = EaApp,
        ["ElectronicArts.Origin"] = EaApp,
        ["GOG.Galaxy"] = Gog
    };

    // WinGet id prefixes: a family of packages with one rule. Linux distributions for WSL (Ubuntu has one id per release: Canonical.Ubuntu.2404) and Riot's launcher and games.
    private static readonly (string Prefix, SelfManagedEnvironment Environment)[] ByPrefix =
    [
        ("TeXLive.", Tex), ("Canonical.Ubuntu.", WslApt), ("KaliLinux.", WslApt), ("OpenSUSE.", Wsl), ("SUSE.", Wsl), ("WhitewaterFoundry.", Wsl), ("RiotGames.", Riot)
    ];

    private const string ToolboxApps = @"\JetBrains\Toolbox\apps\";

    /// <summary>The environment this app is, by its id, its verified catalog id, its name, or the <c>pacman.exe</c> in its folder; null for any other app.</summary>
    /// <remarks>Only WinGet's list: another package manager (Chocolatey's <c>msys2</c>) installs and updates through its own package, which is not this fresh-only installer.</remarks>
    public static SelfManagedEnvironment? Find(ManagedPackage app, Func<string, bool>? fileExists = null) =>
        app.Manager != ManagerKind.Winget ? null : FindById(app.CatalogId, null, null) ?? FindById(app.Id, app.Name, app.InstallLocation, fileExists);

    /// <summary>The environment for a WinGet package id (<c>MSYS2.MSYS2</c>), an uninstall-list name (<c>MSYS2</c>), or an install folder holding <c>usr\bin\pacman.exe</c>.</summary>
    public static SelfManagedEnvironment? FindById(string? id, string? name = null, string? installLocation = null, Func<string, bool>? fileExists = null)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var key = id.Trim();
            if (ById.TryGetValue(key, out var known)) return known;
            if (key.Equals("Canonical.Ubuntu", StringComparison.OrdinalIgnoreCase)) return WslApt;
            foreach (var (prefix, environment) in ByPrefix) if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return environment;
        }
        if (!string.IsNullOrWhiteSpace(name))
        {
            var label = name.Trim();
            if (label.Equals("MSYS2", StringComparison.OrdinalIgnoreCase) || label.Equals("MSYS2 Installer", StringComparison.OrdinalIgnoreCase)) return Msys2;
            if (label.Equals("Cygwin", StringComparison.OrdinalIgnoreCase)) return Cygwin;
        }
        // An IDE JetBrains Toolbox installed (whatever its id: JetBrains.* or an ARP\… key) is updated in Toolbox; a second WinGet copy would sit beside it. The path alone says so, the disk is not asked.
        if (installLocation is { Length: > 0 } && installLocation.Contains(ToolboxApps, StringComparison.OrdinalIgnoreCase)) return Toolbox;
        if (!string.IsNullOrWhiteSpace(installLocation) && HasPacman(installLocation.Trim().Trim('"'), fileExists ?? CachedFileExists)) return Msys2;
        return null;
    }

    // Updatable is read for every row on every refresh, so the disk is asked once per folder for the life of the app.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Seen = new(StringComparer.OrdinalIgnoreCase);
    private static bool CachedFileExists(string path) => Seen.GetOrAdd(path, File.Exists);

    private static bool HasPacman(string folder, Func<string, bool> fileExists)
    {
        try { return Path.IsPathFullyQualified(folder) && fileExists(Path.Combine(folder, "usr", "bin", "pacman.exe")); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }
}
