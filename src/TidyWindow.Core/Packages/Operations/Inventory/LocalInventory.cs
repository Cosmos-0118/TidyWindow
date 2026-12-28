using System.Runtime.Versioning;

namespace TidyWindow.Next.Core;

/// <summary>What this PC itself reports as installed, ready to show: programs, Store apps and portable apps, each checked against WinGet's catalog.</summary>
public sealed record LocalApps(IReadOnlyList<ManagedPackage> Apps, IReadOnlyList<string> Errors);

/// <summary>
/// The first layer of the Installed page: everything Windows can say about what is installed, without WinGet and without a network: the registry's uninstall list, the Store
/// apps (read in process), and portable apps found on disk. Each is checked against WinGet's own catalog on disk (<see cref="WingetCatalogIndex"/>), so a program WinGet failed to
/// tie to a package still learns which package it is, and whether that package has a newer version. All of it takes well under a second, so the page can show it at once
/// while the WinGet command lines (which take far longer) are still running. If WinGet is missing or broken, this is the whole list.
/// </summary>
/// <param name="catalog">Opens WinGet's index for one read. It is closed again at the end of the read, so the file is never held open: WinGet replaces its source package when it updates, and an open file would be in the way.</param>
/// <param name="metadata">What earlier runs learned about program files and Windows Installer products (see <see cref="LocalMetadataCache"/>), kept on disk. Null reads everything afresh, as tests do.</param>
public sealed class LocalInventory(IAppxInventory? appx = null, Func<WingetCatalogIndex>? catalog = null, PortableAppScanner? portable = null, LocalMetadataCache? metadata = null)
{
    private readonly PortableAppScanner portableScanner = portable ?? new() { Metadata = metadata };

    /// <summary>Replaceable in tests: reads Windows' uninstall list.</summary>
    public Func<(IReadOnlyList<InstalledApp> Apps, IReadOnlyList<string> Errors)> ReadRegistry { get; init; } = () => DefaultRegistry(metadata);
    /// <summary>Folders other sources already account for (Scoop's and Chocolatey's app folders), which the portable scan must not list again.</summary>
    public Func<IReadOnlyList<string>> OtherManagedFolders { get; init; } = () => [];
    /// <summary>Turns the portable scan off (tests of the other layers).</summary>
    public bool ScanPortable { get; init; } = true;
    /// <summary>The Epic Games Launcher's games, which Windows' own list does not have. Null (or <see cref="ScanPortable"/> off) leaves them out.</summary>
    public EpicGamesInventory? Epic { get; init; } = new();

    private static (IReadOnlyList<InstalledApp>, IReadOnlyList<string>) DefaultRegistry(LocalMetadataCache? metadata) =>
        OperatingSystem.IsWindows() ? ReadRegistryWindows(metadata) : ([], []);

    [SupportedOSPlatform("windows")]
    private static (IReadOnlyList<InstalledApp>, IReadOnlyList<string>) ReadRegistryWindows(LocalMetadataCache? metadata) => WindowsInstalledApps.Read(listedByWindows: true, upgradeCodes: true, metadata);

    public LocalApps Read()
    {
        var errors = new List<string>();
        var apps = new List<ManagedPackage>();
        // Windows' program list, the Store apps and the Epic Games Launcher's games are three independent reads: they run side by side.
        // The Store apps are read once: they are shown, and they also say where WinGet keeps its index.
        var registryRead = Task.Run(() =>
        {
            try { var read = ReadRegistry(); return (Read: (IReadOnlyList<InstalledApp>?)read.Apps, Errors: read.Errors, Failure: (string?)null); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (Read: (IReadOnlyList<InstalledApp>?)null, Errors: (IReadOnlyList<string>)[], Failure: "Windows’ list of programs could not be read: " + ex.Message); }
        });
        var appxRead = Task.Run(() =>
        {
            try { return (Read: appx?.Read() ?? [], Failure: (string?)null); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (Read: (IReadOnlyList<AppxPackageInfo>)[], Failure: "The Store apps could not be read: " + ex.Message); }
        });
        var epicRead = ScanPortable && Epic is not null ? Task.Run(() => Epic.Read().ToArray()) : null;
        try { Task.WaitAll([registryRead, appxRead, epicRead ?? Task.CompletedTask]); }
        // A read that failed outright fails the whole one, with its own exception, as it did when they ran one after another.
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 1) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw(); }
        IReadOnlyList<InstalledApp> registry = [];
        var registryResult = registryRead.Result;
        if (registryResult.Read is not null) { registry = registryResult.Read; errors.AddRange(registryResult.Errors); }
        if (registryResult.Failure is not null) errors.Add(registryResult.Failure);
        var store = appxRead.Result.Read;
        if (appxRead.Result.Failure is not null) errors.Add(appxRead.Result.Failure);
        using var catalogIndex = OpenIndex(store);

        // Everything is collected first and checked against the catalog together: one pass over the index instead of one per program.
        var pending = new List<(ManagedPackage App, InstalledProgramRecord Record)>();
        foreach (var program in registry.Where(x => x.ArpId is not null && PackageOutputParser.IsWindowsId(x.ArpId)))
        {
            var package = new ManagedPackage(ManagerKind.Winget, program.ArpId!, program.Name, program.Version, Source: "", InstallLocation: program.InstallLocation, Publisher: program.Publisher,
                UninstallString: program.QuietUninstallString ?? program.UninstallString, UpdateUrl: program.UpdateUrl, ProductCode: program.ProductCode, VersionUnknown: program.Version.Length == 0, DisplayIcon: program.DisplayIcon,
                SizeKb: program.EstimatedSizeKb, InstalledOn: program.InstalledOn);
            pending.Add((package, new(program.Name, program.Publisher, program.Version, program.ProductCode, program.UpgradeCode, RegistryKey: program.ArpId, InstallLocation: program.InstallLocation, UninstallString: program.QuietUninstallString ?? program.UninstallString)));
        }

        foreach (var package in store.Where(x => !x.SystemSigned && PackageOutputParser.IsWindowsId(x.Id)))
        {
            var app = new ManagedPackage(ManagerKind.Winget, package.Id, package.DisplayName, package.Version, InstallLocation: package.InstallLocation, Publisher: package.Publisher, PackageFamilyName: package.FamilyName);
            pending.Add((app, new(package.DisplayName, package.Publisher, package.Version, PackageFamilyName: package.FamilyName)));
        }

        var epicGames = new List<ManagedPackage>();
        if (ScanPortable && Epic is not null)
        {
            // A game the launcher also registered in Windows' list (or two entries for one folder) is shown once, as the registry has it.
            var names = registry.Select(x => InstalledInventory.NameKey(x.Name)).Where(x => x.Length > 0).ToHashSet();
            var folders = registry.Select(x => FolderKey(x.InstallLocation)).Where(x => x.Length > 0).ToHashSet();
            foreach (var game in epicRead!.Result)
                if (!names.Contains(InstalledInventory.NameKey(game.Name)) && folders.Add(FolderKey(game.Folder)))
                    epicGames.Add(new ManagedPackage(ManagerKind.Winget, game.Id, game.Name, game.Version, InstallLocation: game.Folder, VersionUnknown: game.Version.Length == 0));
        }

        if (ScanPortable)
        {
            try
            {
                var known = registry.SelectMany(x => new[] { x.InstallLocation, DirectoryOfIcon(x.DisplayIcon) })
                    .Concat(store.Select(x => x.InstallLocation)).Concat(epicGames.Select(x => x.InstallLocation)).Concat(OtherManagedFolders()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToArray();
                var names = pending.Select(x => InstalledInventory.NameKey(x.App.Name)).Where(x => x.Length > 0).ToHashSet();
                foreach (var found in portableScanner.Scan(known, name => InstalledInventory.NameKey(name) is { Length: > 0 } key && names.Contains(key)))
                {
                    var package = new ManagedPackage(ManagerKind.Winget, found.Id, found.Name, found.Version, InstallLocation: found.Folder, Publisher: found.Publisher, VersionUnknown: found.Version.Length == 0);
                    if (PackageOutputParser.IsWindowsId(package.Id)) pending.Add((package, new(found.Name, found.Publisher, found.Version)));
                }
                metadata?.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add("Portable apps could not be scanned."); }
        }
        var matches = catalogIndex.CorrelateMany([.. pending.Select(x => x.Record)]);
        for (var i = 0; i < pending.Count; i++) apps.Add(Correlated(pending[i].App, matches[i]));
        // A launcher's game is never tied to a catalog package that merely shares its name.
        apps.AddRange(epicGames);
        return new(apps, errors.Distinct().ToArray());
    }

    private static string FolderKey(string? folder) => string.IsNullOrWhiteSpace(folder) ? "" : Path.TrimEndingDirectorySeparator(folder.Trim().Replace('/', '\\')).ToUpperInvariant();

    private WingetCatalogIndex OpenIndex(IReadOnlyList<AppxPackageInfo> store)
    {
        try { return catalog is not null ? catalog() : WingetCatalogIndex.Open(WingetCatalogIndex.Locate(store)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return WingetCatalogIndex.Empty; }
    }

    private static string? DirectoryOfIcon(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        var path = icon.Trim().Trim('"');
        var comma = path.LastIndexOf(',');
        if (comma > 1 && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma].Trim('"');
        try { return Path.IsPathFullyQualified(path) ? Path.GetDirectoryName(path) : null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Ties the app to the catalog package it is, and notes the newer version the catalog lists, when it is a real step forward in the same numbering.</summary>
    internal static ManagedPackage Correlated(ManagedPackage app, CatalogMatch? match)
    {
        if (match is null || !PackageOutputParser.IsSafeId(match.Id))
            return SelfManagedEnvironments.Find(app) is { } own ? app with { Note = own.Note, NoteKind = PackageNoteKind.SelfManaged } : app;
        // The catalog's newer installer is never offered to an environment that updates itself (MSYS2 refuses to install over its folder): the page says how it updates instead.
        if ((SelfManagedEnvironments.FindById(match.Id) ?? SelfManagedEnvironments.Find(app)) is { } environment)
            return app with { CatalogId = match.Id, AvailableVersion = null, Note = environment.Note, NoteKind = PackageNoteKind.SelfManaged };
        var update = PackageVersionComparer.IsPlausibleUpdate(app.Version, match.LatestVersion) ? match.LatestVersion : null;
        return app with { CatalogId = match.Id, AvailableVersion = update };
    }
}
