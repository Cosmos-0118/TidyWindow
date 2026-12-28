using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;
using Windows.Graphics;
using Windows.System;

namespace TidyWindow.Next.Desktop;

public sealed partial class MainWindow : Window
{
    private enum Page { Overview, Install, Installed, Scout, Cleanup, Storage, Paths, Repair, Startup, Quiet, Tune, Debloat, Fixes, Unstick, Lab, Crashes, Queue, Logs, Settings }
    private readonly ActivityLog log;
    private readonly IntPtr hwnd;
    private readonly WorkspaceViewModel model;
    private readonly LogsViewModel logs;
    private readonly InstallationsViewModel installations;
    private readonly OperationQueueViewModel operationQueue;
    private readonly ScoutViewModel scout;
    private readonly CleanupViewModel cleanup;
    private readonly StorageViewModel storage;
    private readonly StorageSession storageSession;
    private readonly PathDoctorViewModel paths;
    private readonly RepairViewModel repair;
    private readonly ToastCenter toasts;
    private readonly UacNotifier uac;
    private readonly WindowsNotificationBridge notifications;
    private readonly AppCloseNotifier appClose;
    private readonly GitHubStarPromptCoordinator starPrompt;
    private readonly RepairSession repairSession;
    private readonly StartupViewModel startup;
    private readonly StartupSession startupSession;
    private readonly StartupLockService startupLocks;
    private readonly MachinePathSession machinePathSession;
    private readonly EndSessionHook endSession;
    // One watch over the process list for every page that shows what is running, fed instantly by the shell hook (windows opening and closing) while any page follows it.
    private readonly LiveProcessMonitor processMonitor = new();
    private ShellWindowHook? shellWindowHook;
    private readonly DriftViewModel drift;
    private readonly BackgroundViewModel quiet;
    private readonly BackgroundSession quietSession;
    private readonly TuneViewModel tune;
    private readonly TuneSession tuneSession;
    private readonly DebloatViewModel debloat;
    private readonly DebloatSession debloatSession;
    private readonly FixesViewModel fixes;
    private readonly FixSession fixSession;
    private readonly PackageSession packageSession;
    private readonly UnstickViewModel unstick;
    private readonly LabViewModel lab;
    private readonly CrashesViewModel crashes;
    private readonly HealthViewModel health;
    private readonly SettingsViewModel settings;
    private readonly TerminalViewModel terminal;
    private readonly PathFinder pathFinder;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer scoutStatusTimer;
    private string? scoutFolder;
    private long reconciledCompletions;
    private bool initialized;
    private bool scoutResetting;
    private bool closingDialog;
    private volatile bool closeConfirmed;
    // From the moment the person has chosen to close while work runs until the window really closes: the work is being stopped or finished, and closing is not yet allowed.
    private volatile bool finishingForClose;
    // What decides whether System info may measure live: its tab is the one showing, and the window is shown rather than minimized.
    private bool healthTabActive, windowMinimized;
    private ContentDialog? openDialog;
    private Task<ContentDialogResult>? openDialogShowing;
    private readonly InterruptedWork interrupted;
    private InterruptedOperation? previousRun;
    private Page page;
    private readonly AppearanceSettings appearanceSettings = new(AppearanceSettings.DefaultPath);
    private readonly ElevationSettings elevationSettings = new(ElevationSettings.DefaultPath);
    private readonly ElevationBrokerSession elevationBroker;
    private readonly ThemeChooser themes = new();
    private ThemePreference preference = ThemePreference.Default;
    private AppTheme activeTheme = ThemeCatalog.DefaultDark;
    public MainWindow(ActivityLog log)
    {
        this.log = log;
        Open = this;
        // Kept off the screen (but still drawing) until App has it drawn and sitting exactly under the splash, so nothing half-built is ever seen.
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WindowSurface.SetCloaked(hwnd, true);
        toasts = new(Post, log);
        // Chocolatey and elevated WinGet operations, and the repair of those managers, run in the administrator helper: hidden, with their output shown here, able to be stopped, and asking
        // for permission once for a whole queue. The helper is started on first use, not now.
        // Every administrator helper below is started through one broker session. Off by default, it just asks Windows for that tool, as before; when the person chose to be asked once at launch,
        // it starts them from a single approved administrator process (see BeginStartupElevationIfEnabled), and nothing asks again. The window itself never runs elevated.
        var cleanHostPath = Path.Combine(AppContext.BaseDirectory, "CleanHost", "TidyWindow.CleanHost.exe");
        elevationBroker = ElevationBrokerSession.ForHelper(cleanHostPath);
        AdminPrompts.Follow(elevationBroker);
        packageSession = new PackageSession(name => elevationBroker.Launch(PackageHost.Command, name));
        var runner = new ElevatedPackageRunner(new ProcessRunner(), packageSession, () => elevationBroker.IsOpen); var locator = new ExecutableLocator();
        // Store apps are read in process (no PowerShell), once for the Store update check and once for the Installed page's own first layer, which also checks each program against WinGet's catalog on disk.
        // What is slow to learn and does not change until the file or package does (a Store app's name, a program file's version details, where an installer put its files, the Store's and the vendors' answers) is
        // remembered between runs in one folder, so a second start asks for almost none of it again.
        var appx = new WindowsAppxInventory(PackageCaches.File("appx-packages.json"));
        var metadata = new LocalMetadataCache(PackageCaches.File("local-metadata.json"));
        // WinGet's package index is also kept fresh here from WinGet's own CDN, and whichever copy was written last is the one read.
        var indexSync = new WingetIndexSync(PackageCaches.Folder, () => WingetCatalogIndex.Locate(appx));
        var catalog = WingetCatalogIndex.Opener(appx, indexSync.IndexPath);
        var scoopHome = Environment.GetEnvironmentVariable("SCOOP") is { Length: > 0 } scoopRoot ? scoopRoot : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop");
        var local = new LocalInventory(appx, catalog, metadata: metadata) { OtherManagedFolders = () => [Path.Combine(scoopHome, "apps"), Path.Combine(ScoopDisk.GlobalRoot(), "apps"), .. (ChocolateyDisk.Root() is { } choco ? new[] { Path.Combine(choco, "lib") } : [])] };
        // WinGet's search is answered from its own package index on disk (milliseconds, no process); the Install page also learns what is installed from Windows' own list, tied to that catalog.
        var packages = new PackageService(runner, locator, new ChocolateyFeed(), new ScoopCatalog(), catalog, local);
        packages.Log = log;
        // Repairs to Windows-wide records go through a helper that only runs after the person approves the Windows permission prompt.
        // An uninstall that fails uses the same repair engine, so the helper is shared.
        var installSystem = new WindowsInstallSystem(PackageCaches.File("genuine-files.json"));
        var repairHistory = new RepairHistory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "RepairBackups"));
        repairSession = new RepairSession(name => elevationBroker.Launch(RepairHost.Command, name));
        var repairService = new RepairService(installSystem, RegistryRepair.User, repairSession, repairSession.OpenAsync, repairSession.Close, repairHistory, new WindowsInstallerOps(), repairSession, new WingetFetcher(), FileShortcutEditor.User(), repairSession, FileFolderEditor.User(), repairSession);
        var uninstallHost = new WindowsUninstallHost();
        var uninstallRecovery = new UninstallRecovery(installSystem, uninstallHost, runner, repairService) { AllowDownload = true };
        // An update tries the app's own updater first (Visual Studio, Microsoft 365, Edge, Chrome), then WinGet, then recovers from what WinGet reports; its log is read after an elevated run.
        // When the vendor has replaced an installer before WinGet's catalog caught up, the installer is run directly only if Windows vouches for it and its signer is the installed app's.
        // An app that stays open (a window, a Windows service of its package, a program with more rights) is put to the person in a toast or a Windows notification; a blocking
        // service is stopped by the administrator helper that already runs elevated package operations.
        notifications = new WindowsNotificationBridge(log);
        appClose = new AppCloseNotifier(toasts, log, Post, notifications);
        var updateRecovery = new UpdateRecovery(installSystem, uninstallHost, runner, WingetDiagLog.Folder(), new NativeUpdate(runner, uninstallHost) { OpenOmaha = OmahaComUpdater.OpenBundle }, new SignedInstallerUpdate(installSystem, uninstallHost, runner, locator),
            appClose, new PackageSessionServices(packageSession), MsiLogDiagnosis.Files());
        var dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next");
        // Where apps' own releases are, and what the person decided about updates: one of each, shared by the check, the update itself and the Installed page.
        var releases = new ReleaseFinder(new UpdateChoices(Path.Combine(dataFolder, "update-choices.json")));
        var management = new InstallationService(packages, runner, locator, new SkippedUpdates(Path.Combine(dataFolder, "skipped-updates.json")), uninstallRecovery, new StoreUpdateCheck(runner, appx: appx) { CachePath = PackageCaches.File("store-updates.json") }, updateRecovery,
            local, new UnknownVersionTracker(Path.Combine(dataFolder, "applied-unknown-updates.json")), new VendorUpdateCheck { CachePath = PackageCaches.File("vendor-updates.json"), Releases = releases },
            new WingetWebsiteLookup(catalog) { CachePath = PackageCaches.File("winget-websites.json") },
            new ChocolateyUpdateCheck { CachePath = PackageCaches.File("chocolatey-updates.json") }, new WingetDiskInventory(catalog, appx), indexSync,
            storeUpdater: new WindowsStoreAppUpdater(), releases: new ReleaseUpdater(releases, runner, uninstallHost, locator), choices: releases.Choices);
        var executor = new PackageOperationExecutor(packages, management, locator, InstalledInventory.ReadWindows, runner,
            () => WingetDownloaderSettings.EnsureFastDownloader(), () => WingetDownloaderSettings.ReadMode());
        // Fixes share the queue, and so its live output. Machine-wide fixes run in a helper that sends its output back as it is produced.
        fixSession = new FixSession(name => elevationBroker.Launch(FixHost.Command, name));
        var fixStore = new FixRunStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Fixes"));
        var fixCatalog = FixCatalog.Load();
        var fixService = new FixService(fixCatalog, new FixStepExecutor(), fixSession, FixService.IsAdministrator, () => fixSession.OpenAsync(), fixStore, helperOpen: () => fixSession.IsOpen, log: log);
        var packageQueue = PackageOperationQueue.WithLiveOutput((operation, progress, token) => operation.Fix is { } run ? fixService.RunAsync(run, progress, token) : executor.ExecuteAsync(operation, progress, token));
        // A note is kept while an operation runs, so a run that ended partway (closed, killed, crashed) is reported at the next launch.
        interrupted = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "interrupted-operation.json"));
        previousRun = interrupted.Take();
        packageQueue.Started += entry => interrupted.Begin(entry.Operation);
        // Closing from the warning stops the work on purpose but keeps the note, because the work was still cut short.
        // A run that ended because the app is closing is still unfinished work, and the note about it stays; one that finished properly in the meantime is not.
        packageQueue.Finished += entry => { if ((!finishingForClose && !closeConfirmed) || entry.Result is { Outcome: not ActionOutcome.Failed }) interrupted.End(); };
        operationQueue = new(packageQueue, log, Post);
        fixes = new(fixCatalog, operationQueue, fixStore, toasts, () => ShowPage(Page.Queue));
        model = new(packages, log, operationQueue, runner);
        // The terminal look is optional and only touches files in the person's own profile; installing its apps goes through the same queue as everything else.
        var terminalSetup = new TerminalSetup(TerminalPaths.ForCurrentUser());
        terminal = new(terminalSetup, runner, operationQueue, log, toasts,
            () => model.Managers.Any(x => x.Definition.Kind == ManagerKind.Winget && x.Status?.Health == ManagerHealth.Ready), ConfirmAsync,
            new FontSession((pipe, op) => elevationBroker.Launch(FontHost.Command, pipe, op)));
        installations = new(management, model, log, operationQueue, sizes: new AppSizes(PackageCaches.File("app-sizes.json")), snapshot: new InstalledSnapshot(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "installed-apps.json")), releases: releases);
        var scoutHost = Path.Combine(AppContext.BaseDirectory, "ScoutHost", "TidyWindow.SearchHost.exe");
        // Two long-running helpers: quick exact searches, and a separate one for slower near-match searches that can be stopped without disturbing typing.
        scout = new(new ScoutService(runner, scoutHost, worker: new PersistentScoutWorker(scoutHost), fuzzyWorker: new PersistentScoutWorker(scoutHost, killOnCancel: true)), log, Post);
        var undo = new CleanupQuarantine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Undo"));
        cleanup = new(CleanupCatalog.Load(), new CleanupScanner(CleanupContext.Current), new CleanupCleaner(CleanupContext.Current, undo), undo, new SystemCleanLauncher((pipe, ids) => elevationBroker.Launch(SystemCleanHost.Command, pipe, string.Join(",", ids))), log, Post, toasts, processMonitor,
            pickFolder: PickFolderAsync, projectFoldersFilePath: Path.Combine(dataFolder, "cleanup-project-folders.json"));
        _ = Task.Run(undo.Purge);
        // Storage Lens shares the undo folder, so what it moves aside is purged and undone the same way. Its administrator helper only starts when a scan, a compaction, or a disk Windows itself holds needs it.
        storageSession = new StorageSession(name => elevationBroker.Launch(StorageHost.Command, name));
        storage = new(new StorageEngine(storageSession, [undo.Folder]), undo, log, Post, toasts, PickFolderAsync, PickFileAsync, ConfirmAsync, confirmDelete: ConfirmDeleteDiskAsync,
            foldersFilePath: Path.Combine(dataFolder, "storage-folders.json"));
        var pathAnalyzer = new PathAnalyzer(Environment.ExpandEnvironmentVariables, Directory.Exists);
        var pathBackups = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "PathBackups");
        var registry = new RegistryPathStore();
        var pathDoctor = new PathDoctor(registry, new PathBackup(pathBackups), pathAnalyzer, EnvironmentBroadcast.Notify);
        // Windows-wide edits go through a helper that only runs after the person approves the Windows permission prompt.
        machinePathSession = new MachinePathSession(name => elevationBroker.Launch(MachinePathHost.Command, name));
        var machineDoctor = new PathDoctor(new ElevatedPathStore(registry, machinePathSession), new PathBackup(Path.Combine(pathBackups, "machine")), pathAnalyzer, EnvironmentBroadcast.Notify, PathScope.Machine);
        pathFinder = new PathFinder(Environment.ExpandEnvironmentVariables, SafeFolders, SafeFiles);
        paths = new(pathDoctor, machineDoctor, machinePathSession, new CommandResolver(File.Exists, IsStoreAlias, CommandResolver.DefaultExtensions()), new PathSetup(Environment.ExpandEnvironmentVariables, Directory.Exists, File.Exists, SafeSubdirectories), log, Post, toasts, ChooseFolderAsync, OpenAliasSettings);
        InitializeComponent();
        ShowOverviewInfo("Managers");
        ToastStack.ShadowReceiver = ToastShadowPlane;
        ToastStack.ItemsSource = toasts.Items;
        // A card is read from a file in the install folder when a toast appears. If that folder was changed under the open window, a plain card is shown instead.
        ToastStack.CardFailed = ex => log.Write(ActivityLevel.Warning, ActivityArea.App, "A message was shown in plain form", "Its card could not be loaded, usually because TidyWindow was updated or removed while it was open. Restart it to get the normal look back.\n" + ex.Message);
        Root.DataContext = model;
        TerminalSection.DataContext = terminal;
        // What an app leaves behind is looked for after every uninstall from the Installed page, and on the Repair page's Leftovers tab; both use these two.
        var leftoverStore = new RecentUninstallStore(Path.Combine(dataFolder, "recent-uninstalls.json"));
        var leftoverScanner = new LeftoverScanner(new WindowsLeftoverSystem(installSystem, appx));
        repair = new(installSystem, repairService, repairHistory, log, toasts, chooseFolder: PickFolderAsync, leftoverScanner: leftoverScanner, recentUninstalls: leftoverStore);
        WatchUninstalls(packageQueue, installSystem, leftoverScanner, leftoverStore);
        // Turning off a machine-wide item (a service, or something for every user) goes through a helper that only runs after the permission prompt.
        var startupSystem = new WindowsStartupSystem();
        startupSession = new StartupSession(name => elevationBroker.Launch(StartupHost.Command, name));
        var startupHistory = new StartupHistory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Startup"));
        // Adding something that needs administrator rights goes to the helper straight away instead of waiting for Windows to refuse it here.
        static bool IsAdministrator() { using var identity = System.Security.Principal.WindowsIdentity.GetCurrent(); return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator); }
        var startupWriter = new WindowsStartupWriter();
        // "Keep off": a person's own rules live in their profile and are watched by a hidden guard that exists only while there is a rule; Windows-wide ones go through the same helper, after the same prompt.
        startupLocks = new StartupLockService(startupSystem, startupWriter, new FileStartupLockStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Startup")),
            ProtectedStartupLockStore.ForThisPc(), startupSession, () => startupSession.OpenAsync(), new WindowsStartupTaskScheduler(), new WindowsGuardSignal(startupSystem.CurrentUserId),
            Path.Combine(AppContext.BaseDirectory, "CleanHost", "TidyWindow.Guard.exe"));
        var startupService = new StartupService(new LocalStartupChanger(startupSystem, startupWriter, isAdministrator: IsAdministrator), startupSession, () => startupSession.OpenAsync(), startupHistory, locks: startupLocks);
        startup = new(startupSystem, startupService, log, toasts,
            appCatalog: new WindowsStartupAppCatalog(startupSystem), pickFile: PickFileAsync, pickFolder: PickFolderAsync, processMonitor: processMonitor);
        // The same goes for the services, scheduled tasks and Windows settings behind Quiet Windows.
        var quietSystem = new WindowsBackgroundSystem();
        var quietCatalog = BackgroundCatalog.Load();
        quietSession = new BackgroundSession(name => elevationBroker.Launch(BackgroundHost.Command, name));
        var quietHistory = new BackgroundHistory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Background"));
        var quietManager = new BackgroundManager(new LocalBackgroundChanger(quietSystem, new WindowsBackgroundWriter(), quietCatalog), quietSession, () => quietSession.OpenAsync(), quietHistory);
        quiet = new(quietSystem, quietCatalog, quietManager, log, toasts, processMonitor: processMonitor);
        // Tune changes your own settings directly; settings for every user go through the same kind of helper, after the permission prompt.
        var tuneSystem = new WindowsTuneSystem();
        var tuneCatalog = TuneCatalog.Load();
        tuneSession = new TuneSession(name => elevationBroker.Launch(TuneHost.Command, name));
        var tuneHistory = new TuneHistory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Tune"));
        // Removing apps needs administrator rights, so the page never removes anything itself: it asks the helper, after the permission prompt.
        // The page reads the PC without them. The helper reads it again for every account and checks the same rules.
        var debloatCatalog = DebloatCatalog.Load();
        // The page's own list of apps is read in process (tens of milliseconds); PowerShell is only the fallback.
        var debloatSystem = new WindowsDebloatSystem(elevated: false, readUserPackages: WindowsDebloatPackageReader.Read, readDisplayNames: WindowsDebloatPackageReader.DisplayNames);
        debloatSession = new DebloatSession(name => elevationBroker.Launch(DebloatHost.Command, name));
        var debloatHistory = new DebloatHistory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Debloat"));
        var debloatManager = new DebloatManager(debloatSession, () => debloatSession.OpenAsync(), debloatHistory, new DebloatReinstaller(runner, locator, DebloatProcesses.Stop));
        debloat = new(debloatSystem, debloatCatalog, debloatManager, log, toasts);
        var labStore = new LabStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Lab"));
        lab = new(new PowerMode(new PowerCfgProcess(), labStore), labStore, new ProcessBoost(new LiveProcesses()), tuneSystem, log, toasts, OpenTune, PowerSource.HasBattery(), processMonitor);
        var tuneManager = new TuneManager(new LocalTuneChanger(tuneSystem, new WindowsTuneWriter(), tuneCatalog), tuneSession, () => tuneSession.OpenAsync(), tuneHistory);
        tune = new(tuneSystem, tuneCatalog, tuneManager, log, toasts, ExplorerShell.RestartAsync);
        // Drift guard: the same managers the four pages use, so a re-apply is exactly what a click on that page would do, with the same permission prompt and Undo. Profiles only ever name items of those catalogs.
        // Its checks read the PC on their own, usually while a page is busy, so they use readers of their own rather than the pages' (which keep what they read in between).
        var driftTuneSystem = new WindowsTuneSystem();
        var driftQuietSystem = new WindowsBackgroundSystem();
        var driftDebloatSystem = new WindowsDebloatSystem(elevated: false, readUserPackages: WindowsDebloatPackageReader.Read, readDisplayNames: WindowsDebloatPackageReader.DisplayNames);
        var driftStartupSystem = new WindowsStartupSystem();
        var driftSources = new IDriftSource[] { new TuneDriftSource(driftTuneSystem, tuneCatalog, tuneManager), new BackgroundDriftSource(driftQuietSystem, quietCatalog, quietManager), new DebloatDriftSource(driftDebloatSystem, debloatCatalog, debloatManager), new StartupDriftSource(driftStartupSystem, startupService) };
        var buildReader = new RegistryWindowsBuildReader();
        var driftService = new DriftService(driftSources, new FileDriftStateStore(FileDriftStateStore.DefaultFolder()), buildReader);
        var profileHost = new ProfileHost(management, () => [.. model.Managers.Select(x => x.Status).OfType<ManagerStatus>()], new ScoopBuckets(packages, runner), QueueProfileInstalls, () => terminalSetup.Inspect().LookApplied, log);
        var profileService = new TidyProfileService(driftTuneSystem, tuneCatalog, tuneManager, driftQuietSystem, quietCatalog, quietManager, driftDebloatSystem, debloatCatalog, debloatManager, pathDoctor, profileHost, buildReader,
            AppVersionText(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        drift = new(driftService, profileService, log, toasts, PickProfileSaveAsync, () => PickFileAsync([TidyProfile.Extension, ".json"]), ShowExportDialogAsync, ShowImportDialogAsync, ShowProfileProblemAsync, DriftChanged, () => OpenOverviewTab(TerminalTab));
        // Crash records are read from Windows' own event log when the page opens or is refreshed, and a short while after launch to show whether anything is new. Nothing watches the log.
        crashes = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Crashes"), new WindowsEventSource(), log, toasts);
        // Health only reads from the hardware's own drivers, so there is nothing to elevate. It reads everything when the person asks; its few live numbers are measured on a timer
        // that UpdateLiveWatchers runs only while System info is in front of the person, so nothing runs in the background.
        health = new(new WindowsBatteryReader(), PowerSource.HasBattery(), log);
        unstick = new(new UnstickRunner(new WindowsUnstickSystem(), (run, progress, token) => fixService.RunAsync(run, progress, token)), log, toasts, processMonitor: processMonitor);
        // The feature pages are built the first time they are opened (Realize), so launch only pays for the page that is showing.
        // Debloat removes apps behind the package managers' backs, so the Installed list is read again the next time it is opened.
        debloat.AppsChanged += () => installations.NeedsRefresh = true;
        CrashesNav.DataContext = crashes;
        logs = new(log, Post);
        // Nothing is shown until the Logs page is open: entries and theme changes are caught up in one step when it is (UpdateLiveWatchers).
        logs.SetPageActive(false);
        // The update asks before closing the app for anything that changes the PC, not only for the queue, and lets go of idle administrator helpers just before Setup starts.
        settings = new(log, toasts, HasActiveWorkForUpdate, Post, beforeInstallLaunch: CloseIdleHelpers, elevationSettings: elevationSettings, elevationBroker: elevationBroker, dropIdleHelpers: CloseIdleHelpers);
        // Problems a page cannot show in its own empty space arrive as a toast, with the full text kept in Logs.
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(model.Errors) && model.Errors.Length > 0) ReportProblem("search-errors", L.Get("main.search_needs_attention"), model.Errors); };
        installations.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(installations.Errors) && installations.Errors.Length > 0) ReportProblem("installed-errors", L.Get("main.some_apps_or_updates_could_not_be_checked"), installations.Errors); };
        scout.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(scout.Error) && scout.Error.Length > 0) ReportProblem("scout-error", L.Get("main.search_needs_attention"), scout.Error); };
        InstalledPage.DataContext = installations;
        // The status pill floats above the selection bar while it is up, and drops back to the bottom when it goes.
        InstalledSelectionBar.OccupiedHeightChanged += (_, height) => InstalledStatusPill.BottomOffset = height;
        UtilityOrb.BindQueue(operationQueue);
        UtilityOrb.BindUpdates(settings);
        QueuePage.DataContext = operationQueue;
        ScoutPage.DataContext = scout;
        ScoutType.ItemsSource = ScoutChoices.Types.Select(x => x.Label).ToArray();
        ScoutModified.ItemsSource = ScoutChoices.Modified.Select(x => x.Label).ToArray();
        ScoutSize.ItemsSource = ScoutChoices.Sizes.Select(x => x.Label).ToArray();
        ScoutSort.ItemsSource = ScoutChoices.Sorts.Select(x => x.Label).ToArray();
        ScoutType.SelectedIndex = ScoutModified.SelectedIndex = ScoutSize.SelectedIndex = ScoutSort.SelectedIndex = 0;
        LocalizationEngine.Changed += LanguageChanged;
        scoutStatusTimer = DispatcherQueue.CreateTimer();
        scoutStatusTimer.Interval = TimeSpan.FromSeconds(3);
        scoutStatusTimer.Tick += (_, _) => { if (page == Page.Scout && scout.NeedsBackendCheck) Run(RefreshScoutBackendAsync, "checking the search index"); };
        operationQueue.StateChanged += QueueStateChanged;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        ApplyDirection();
        ApplyBranding();
        PrepareNav();
        preference = appearanceSettings.Load();
        UtilityOrb.BindThemes(themes);
        themes.Picked += ThemePicked;
        themes.FollowRequested += FollowSystemChanged;
        ThemeEngine.Changed += ThemeApplied;
        // While the engine flips the root's kind to refresh stock controls, the window is updated once, from ThemeApplied.
        Root.ActualThemeChanged += (_, _) => { if (!ThemeEngine.Applying) UpdateThemeChrome(); };
        if (!SystemUi.Watch(SystemColorsChanged)) log.Write(ActivityLevel.Warning, ActivityArea.App, "Windows did not report its colour settings", "The theme and accent colour stay as they were when TidyWindow opened.");
        ApplyAppearance(force: true);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 480;
            presenter.PreferredMinimumHeight = 420;
        }
        // Placed before the window is first shown, so it opens where it will stay instead of moving once it is on screen.
        FitInitialWindow();
        initialized = true;
        PrepareSidebar();
        // Already fully in place on the first frame: nothing eases in behind the splash.
        ShowPage(Page.Overview, animate: false);
        Root.SizeChanged += (_, _) => ApplyResponsiveLayout();
        // The orb's menu and the sidebar never show together: opening one closes the other.
        UtilityOrb.MenuOpening += (_, _) => { sidebarPointer = sidebarKeyboard = false; sidebarTimer?.Stop(); SetSidebar(false); };
        UtilityOrb.ItemInvoked += UtilityItemInvoked;
        Root.Loaded += (_, _) => Run(async () =>
        {
            WatchFirstFrames();
            KeepGuardCurrent();
            ReportInterruptedRun();
            ApplyResponsiveLayout();
            _ = CheckCrashesLaterAsync();
            _ = CheckDriftLaterAsync();
            if (ShuttingDown) return;
            await Refresh();
            if (ShuttingDown) return;
            await RefreshTerminalAndInstalledAsync();
        }, "starting up");
        AppWindow.Closing += OnClosing;
        // Windows ending the session, and an installer's Restart Manager asking the app to close, are answered here without a dialog: see EndSession.
        endSession = new EndSessionHook(hwnd, RefuseEndSession, EndSession);
        // Windows' shell says when a window opens, closes or changes its title; the monitor then looks at the processes at once. The hook listens only while a page follows what is running.
        shellWindowHook = new ShellWindowHook(hwnd, titleChanged => processMonitor.NotifyWindowActivity(titleChanged));
        processMonitor.RunningChanged += _ => DispatcherQueue?.TryEnqueue(UpdateShellHook);
        AppWindow.Changed += OnAppWindowChanged;
        VisibilityChanged += (_, _) => RefreshWindowState();
        // A toast waits while the window is not in use, so it cannot come and go unseen; and the stack never grows taller than the window.
        Activated += (_, e) =>
        {
            var inUse = e.WindowActivationState != WindowActivationState.Deactivated;
            toasts.Attentive = inUse;
            TitleName.SetActive(inUse);
        };
        // Work that stops for a Windows permission prompt nobody has seen is announced, in the app or at the corner of the screen.
        uac = new UacNotifier(toasts, log, () => operationQueue.HasWork, Post, notifications);
        // Once the person has used TidyWindow enough, a calm moment asks for a GitHub star. The card sits in the top right; its confetti is thrown on the layer above the page.
        StarToast.ShadowReceiver = ToastShadowPlane;
        StarToast.ConfettiLayer = ConfettiLayer;
        starPrompt = new GitHubStarPromptCoordinator(log, new GitHubStarClient(), new GitHubStarPromptStore(), StarToast, Root, DispatcherQueue,
            () => toasts.Attentive && !windowMinimized, () => operationQueue.HasWork, () => openDialog is not null);
        Root.SizeChanged += (_, e) => ToastScroll.MaxHeight = Math.Max(120, e.NewSize.Height - 32);
        Closed += (_, _) => { endSession.Dispose(); Release(); };
    }

    /// <summary>The window that is open, for a page that needs <see cref="ShowDialogAsync"/>, <see cref="Post"/> or <see cref="Run"/>; null once it has closed.</summary>
    internal static MainWindow? Open { get; private set; }

    /// <summary>
    /// Runs something on the UI thread, from any thread. Every view model reaches the window through this, so an exception in a posted
    /// action is recorded instead of ending the process (the dispatcher raises it where the app's error handlers may never see it), and an
    /// action the queue would not take, because the window is shutting down, is noted rather than lost without trace.
    /// </summary>
    public void Post(Action action)
    {
        var queued = DispatcherQueue.TryEnqueue(() =>
        {
            try { action(); }
            catch (Exception ex) { log.Write(ActivityLevel.Error, ActivityArea.App, "A page could not update", ex.ToString()); }
        });
        if (!queued) log.Write(ActivityLevel.Warning, ActivityArea.App, "An update arrived after the window had closed", action.Method.DeclaringType?.ToString());
    }

    /// <summary>
    /// The exception barrier for work started by a click, a timer or a page event. Whatever it throws is recorded in Logs and reported with a
    /// toast, instead of ending the process the way an exception escaping an event handler does. <paramref name="doing"/> says what the work
    /// was, in plain words that fit after "while": "refreshing the package managers". Cancelled work is not reported; leaving a page or
    /// closing the window cancels whatever was running.
    /// </summary>
    public async void Run(Func<Task> work, string doing)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            log.Write(ActivityLevel.Error, ActivityArea.App, "Something went wrong while " + doing, ex.ToString());
            toasts.Show("failed:" + doing, ToastKind.Warning, L.Get("main.something_went_wrong"), L.Format("main.tidywindow_could_not_finish_the_details", ("doing", ActivityWords(doing))), L.Get("common.open_logs"), () => { ShowPage(Page.Logs); return Task.CompletedTask; }, 15);
        }
    }

    // The log keeps the English phrase a call site passes; the toast says it in the language on screen when there are words for it.
    private static string ActivityWords(string doing)
    {
        var key = "doing." + CatalogLocalization.Slug(doing).Replace('-', '_');
        return L.Current.Has(key) ? L.Get(key) : doing;
    }

    /// <summary>
    /// Shows a dialog over the window. WinUI allows one at a time, and a second ShowAsync throws (fatal from an event handler), so a dialog
    /// asked for while another is up is not shown and answers <see cref="ContentDialogResult.None"/>, as if it had been dismissed. The window's
    /// XamlRoot and theme are filled in when the dialog has none. Once the window has closed it answers None as well.
    /// </summary>
    public async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (!initialized || openDialog is not null) return ContentDialogResult.None;
        if (dialog.XamlRoot is null) dialog.XamlRoot = Root.XamlRoot;
        if (dialog.RequestedTheme == ElementTheme.Default) dialog.RequestedTheme = Root.ActualTheme;
        DialogChrome.ApplyDirection(dialog);
        openDialog = dialog;
        try { return await (openDialogShowing = dialog.ShowAsync().AsTask()); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "A dialog could not open", ex.ToString());
            return ContentDialogResult.None;
        }
        finally { if (ReferenceEquals(openDialog, dialog)) { openDialog = null; openDialogShowing = null; } }
    }

    private readonly TaskCompletionSource firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Completes once the window has laid out and drawn its first frames, which is when it is ready to be seen.</summary>
    internal Task FirstFrame => firstFrame.Task;

    /// <summary>Waits for a few frames to be drawn after the content loads, so the first one that is seen is not the half-built one.</summary>
    private void WatchFirstFrames()
    {
        var frames = 0;
        void Rendered(object? sender, object e)
        {
            if (++frames < 2) return;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendered -= Rendered;
            firstFrame.TrySetResult();
        }
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendered += Rendered;
    }

    private void ReportInterruptedRun()
    {
        if (previousRun is not { } last) return;
        previousRun = null;
        var title = L.Format("main.last_session_ended_while", ("kind", last.Kind), ("name", last.Name));
        var detail = L.Format("main.was_when_tidywindow_last_stopped_started", ("source", last.Source), ("kind", last.Kind), ("name", last.Name), ("started", last.Started.ToString("g", L.Culture)));
        // Logs stay in English, whatever language the toast is in.
        log.Write(ActivityLevel.Warning, ActivityArea.Install, $"Last session ended while {last.Kind} {last.Name}",
            $"{last.Source} was {last.Kind} {last.Name} when TidyWindow last stopped (started {last.Started.ToString("g", System.Globalization.CultureInfo.InvariantCulture)}). It may be incomplete: check it on Installed apps.");
        toasts.Show("interrupted-run", ToastKind.Warning, title, ToastCenter.Flat(detail), L.Get("main.open_installed_apps"),
            async () => { ShowPage(Page.Installed); if (installations.NeedsRefresh) await installations.RefreshAsync(); }, 0);
    }

    /// <summary>The window's handle, for the startup hand-over from the splash.</summary>
    internal IntPtr Handle => hwnd;

    /// <summary>
    /// Places the window so what the person sees (not the invisible resize borders Windows adds around it) covers exactly <paramref name="target"/>, which is where the splash is.
    /// Called once the window exists but is still hidden, because only then does Windows report how wide those borders are.
    /// </summary>
    internal void AlignVisibleFrameTo(RectInt32 target)
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }) return;
        AppWindow.MoveAndResize(WindowSurface.OuterFor(hwnd, target));
    }

    /// <summary>Lets the window be seen. Safe to call more than once.</summary>
    internal void Uncloak() => WindowSurface.SetCloaked(hwnd, false);

    private void ApplyBranding()
    {
        // Missing art must never stop the app from opening.
        var folder = Path.Combine(AppContext.BaseDirectory, "Assets", "Brand");
        try { AppWindow.SetIcon(Path.Combine(folder, "tidywindow.ico")); } catch (Exception ex) when (ex is IOException or ArgumentException or System.Runtime.InteropServices.COMException) { }
        var logo = Path.Combine(folder, "logo-64.png");
        if (File.Exists(logo)) TitleLogo.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(logo)) { DecodePixelWidth = 16, DecodePixelType = Microsoft.UI.Xaml.Media.Imaging.DecodePixelType.Logical };
    }

    private void FitInitialWindow()
    {
        // The same rectangle the splash already covers, worked out once for both.
        var area = StartupFrame.WorkArea;
        var scale = StartupFrame.Scale;
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        presenter.PreferredMinimumWidth = Math.Min(area.Width, (int)(480 * scale));
        presenter.PreferredMinimumHeight = Math.Min(area.Height, (int)(420 * scale));
        if (presenter.State == OverlappedPresenterState.Maximized) return;
        AppWindow.MoveAndResize(StartupFrame.Rect);
    }

    private void ApplyResponsiveLayout()
    {
        var layout = AdaptiveLayout.ForWidth(Root.ActualWidth, sidebarReserved);
        SidebarColumn.Width = new GridLength(layout.SidebarWidth);
        ContentArea.Padding = new Thickness(layout.Padding, 24, layout.Padding, 24);
        model.ApplyLayout(layout);
        installations.ApplyLayout(layout);
        operationQueue.SetOutputHeight(Math.Clamp((Root.ActualHeight - 180) * 0.45, 96, 280));
        var wrapSearch = Root.ActualWidth < 640;
        var wrapScout = Root.ActualWidth < 900;
        scout.SetWindowWidth(Root.ActualWidth);
        Grid.SetColumnSpan(ScoutSearchBox, wrapScout ? 3 : 1);
        Grid.SetRow(ScoutLocation, wrapScout ? 1 : 0); Grid.SetColumn(ScoutLocation, wrapScout ? 0 : 1); Grid.SetColumnSpan(ScoutLocation, wrapScout ? 2 : 1);
        Grid.SetRow(ScoutType, wrapScout ? 1 : 0);
        ScoutLocationColumn.Width = wrapScout ? new GridLength(0) : new GridLength(180);
        Grid.SetColumnSpan(SearchBox, wrapSearch ? 3 : 1);
        Grid.SetRow(SourceFilter, wrapSearch ? 1 : 0);
        Grid.SetColumn(SourceFilter, wrapSearch ? 0 : 1);
        Grid.SetColumnSpan(SourceFilter, wrapSearch ? 2 : 1);
        Grid.SetRow(SearchButton, wrapSearch ? 1 : 0);
        FilterColumn.Width = new GridLength(wrapSearch ? 0 : 150);
        // With the filter and the order beside it, the search box needs more room before it is worth keeping them on one line.
        var wrapInstalled = Root.ActualWidth < 900;
        Grid.SetColumnSpan(InstalledSearch, wrapInstalled ? 3 : 1);
        Grid.SetRow(InstalledChoices, wrapInstalled ? 1 : 0);
        Grid.SetColumn(InstalledChoices, wrapInstalled ? 0 : 1);
        Grid.SetColumnSpan(InstalledChoices, wrapInstalled ? 3 : 1);
        logsView?.SetWindowWidth(Root.ActualWidth);
    }

    // The sidebar opens a moment after the pointer arrives and closes a little after it leaves, so crossing the edge of the window does not make it flicker.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? sidebarTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? navThumbTimer;
    private bool navThumbHold;
    private bool sidebarOpen, sidebarReserved, sidebarPointer, sidebarKeyboard, keyboardUsed;
    private Microsoft.UI.Composition.CompositionPropertySet? sidebarState;
    private readonly bool sidebarAnimations = SystemUi.AnimationsEnabled;

    private void SidebarPointerEntered(object sender, PointerRoutedEventArgs e) { UtilityOrb.CloseForSidebar(); sidebarPointer = true; UpdateSidebar(); PlaceNavThumb(); }
    private void SidebarPointerExited(object sender, PointerRoutedEventArgs e) { sidebarPointer = false; UpdateSidebar(); PlaceNavThumb(); }
    // The first control to get focus when the app starts is in the sidebar; only focus the person moved there with the keyboard opens it.
    private void SidebarGotFocus(object sender, RoutedEventArgs e) { sidebarKeyboard = keyboardUsed && (e.OriginalSource as Control)?.FocusState == FocusState.Keyboard; UpdateSidebar(); }
    private void SidebarLostFocus(object sender, RoutedEventArgs e) { sidebarKeyboard = false; UpdateSidebar(); }

    // The rail is too narrow for a scrollbar. The wheel still scrolls. The hairline fades in while the pointer is here, and fades out a moment after it leaves.
    private Microsoft.UI.Composition.Visual? navThumbVisual;
    private bool navThumbShown;
    private double navThumbHeight = -1;

    private void NavScrolled(object sender, ScrollViewerViewChangedEventArgs e)
    {
        navThumbHold = true;
        PlaceNavThumb();
        navThumbTimer ??= DispatcherQueue.CreateTimer();
        navThumbTimer.Interval = TimeSpan.FromMilliseconds(600);
        navThumbTimer.IsRepeating = false;
        navThumbTimer.Tick -= NavThumbFaded;
        navThumbTimer.Tick += NavThumbFaded;
        navThumbTimer.Start();
    }

    private void NavThumbFaded(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) { navThumbHold = false; PlaceNavThumb(); }

    private void NavScrollSized(object sender, SizeChangedEventArgs e) => PlaceNavThumb();

    private void PlaceNavThumb()
    {
        if (navThumbVisual is null)
        {
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(NavThumb, true);
            navThumbVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(NavThumb);
            NavThumb.Opacity = 1;
            navThumbVisual.Opacity = 0;
        }
        var extent = NavScroll.ExtentHeight;
        var viewport = NavScroll.ViewportHeight;
        var track = NavScroll.ActualHeight;
        // The thumb is at least 28 px, so a rail shorter than that shows none (and Clamp refuses a range that ends below where it starts).
        var canScroll = extent > viewport + 0.5 && track >= 28;
        if (canScroll)
        {
            var thumb = Math.Clamp(viewport / extent * track, 28, track);
            if (Math.Abs(thumb - navThumbHeight) > 0.5)
            {
                navThumbHeight = thumb;
                NavThumb.Height = thumb;
            }
            var travel = Math.Max(0, track - thumb);
            var span = NavScroll.ScrollableHeight;
            navThumbVisual.Properties.InsertVector3("Translation", new System.Numerics.Vector3(0, (float)(span <= 0 ? 0 : NavScroll.VerticalOffset / span * travel), 0));
        }
        FadeNavThumb(canScroll && (sidebarPointer || navThumbHold));
    }

    private void FadeNavThumb(bool show)
    {
        if (navThumbVisual is null || show == navThumbShown) return;
        navThumbShown = show;
        var target = show ? 1f : 0f;
        if (!sidebarAnimations)
        {
            navThumbVisual.Opacity = target;
            return;
        }
        var compositor = navThumbVisual.Compositor;
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = TimeSpan.FromMilliseconds(show ? 180 : 280);
        fade.InsertKeyFrame(1, target, compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.215f, 0.61f), new System.Numerics.Vector2(0.355f, 1f)));
        navThumbVisual.StartAnimation("Opacity", fade);
    }

    /// <summary>
    /// The sidebar is as wide as it opens from the moment it is hovered, and a clip that follows <c>Reveal</c> decides how much of it shows.
    /// The clip and the edge line are animated by the compositor, so opening and closing never relayout the sidebar and keep their pace when the page behind is busy.
    /// </summary>
    private void PrepareSidebar()
    {
        var compositor = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Sidebar).Compositor;
        var sidebar = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Sidebar);
        sidebarState = compositor.CreatePropertySet();
        sidebarState.InsertScalar("Reveal", (float)AdaptiveLayout.RailWidth);

        var clip = compositor.CreateInsetClip();
        sidebar.Clip = clip;
        var inset = compositor.CreateExpressionAnimation("Max(0, sidebar.Size.X - state.Reveal)");
        inset.SetReferenceParameter("sidebar", sidebar);
        inset.SetReferenceParameter("state", sidebarState);
        clip.StartAnimation("RightInset", inset);

        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(SidebarEdge, true);
        var edge = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SidebarEdge);
        var follow = compositor.CreateExpressionAnimation("state.Reveal - 1");
        follow.SetReferenceParameter("state", sidebarState);
        edge.StartAnimation("Translation.X", follow);

        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, e) => { if (e.Key is VirtualKey.Tab or VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right) keyboardUsed = true; }), true);
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => keyboardUsed = false), true);
    }

    private void UpdateSidebar()
    {
        var wanted = sidebarPointer || sidebarKeyboard;
        if (sidebarTimer is null)
        {
            sidebarTimer = DispatcherQueue.CreateTimer();
            sidebarTimer.IsRepeating = false;
            sidebarTimer.Tick += (_, _) => SetSidebar(sidebarPointer || sidebarKeyboard);
        }
        sidebarTimer.Stop();
        if (wanted == sidebarOpen) return;
        sidebarTimer.Interval = TimeSpan.FromMilliseconds(wanted ? 30 : 200);
        sidebarTimer.Start();
    }

    private void SetSidebar(bool open)
    {
        if (open == sidebarOpen || sidebarState is null) return;
        sidebarOpen = open;
        // The width changes once, while the clip still shows only the rail (opening) or has just finished hiding the rest (closing).
        // On a narrower window the page moves aside with that width, and stays there until the close animation has covered the labels.
        if (open)
        {
            Sidebar.Width = AdaptiveLayout.OpenWidth;
            sidebarReserved = true;
            ApplyResponsiveLayout();
        }
        var target = (float)(open ? AdaptiveLayout.OpenWidth : AdaptiveLayout.RailWidth);
        if (!sidebarAnimations)
        {
            sidebarState.InsertScalar("Reveal", target);
            if (!open) CollapseSidebar();
            return;
        }
        var compositor = sidebarState.Compositor;
        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.Duration = TimeSpan.FromMilliseconds(open ? 160 : 130);
        slide.InsertKeyFrame(1, target, compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.215f, 0.61f), new System.Numerics.Vector2(0.355f, 1f)));
        var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        sidebarState.StartAnimation("Reveal", slide);
        batch.End();
        // Closed again only once the clip has covered everything past the rail, and not if the pointer came back in the meantime.
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!sidebarOpen) CollapseSidebar(); });
    }

    private void CollapseSidebar()
    {
        Sidebar.Width = AdaptiveLayout.RailWidth;
        sidebarReserved = false;
        ApplyResponsiveLayout();
    }

    /// <summary>The page's element, built first if this is the first time it is wanted.</summary>
    private UIElement PageElement(Page value) => value switch
    {
        Page.Install => InstallPage, Page.Installed => InstalledPage, Page.Scout => ScoutPage, Page.Queue => QueuePage, Page.Logs => BuildLogs(value),
        Page.Cleanup => Build<CleanupView>(value, cleanup), Page.Storage => Build<StorageView>(value, storage), Page.Paths => Build<PathDoctorView>(value, paths), Page.Repair => Build<RepairView>(value, repair),
        Page.Startup => Build<StartupView>(value, startup), Page.Quiet => Build<BackgroundView>(value, quiet), Page.Tune => Build<TuneView>(value, tune),
        Page.Debloat => Build<DebloatView>(value, debloat), Page.Fixes => Build<FixesView>(value, fixes), Page.Unstick => Build<UnstickView>(value, unstick),
        Page.Settings => BuildSettings(value), Page.Lab => Build<LabView>(value, lab), Page.Crashes => Build<CrashesView>(value, crashes),
        _ => OverviewPage
    };

    // The feature pages are made the first time they are opened. Each is a whole screen of controls and styles, so building all twelve at launch was most of the
    // time before the window could draw; later visits find the same page, with its state, where it was left.
    private readonly Dictionary<Page, FrameworkElement> builtPages = [];
    /// <summary>The Settings page; its About card opens the update pop-up, wired once when the page is first built.</summary>
    private SettingsView BuildSettings(Page key)
    {
        var first = !builtPages.ContainsKey(key);
        var view = Build<SettingsView>(key, settings);
        if (first) view.OpenUpdatesRequested += (_, _) => Run(ShowUpdateDialogAsync, "opening the update window");
        return view;
    }

    private LogsView? logsView;
    /// <summary>The Logs page; its Clear and Open folder buttons are wired once when it is first built, and its filter bar is laid out for the window's width.</summary>
    private LogsView BuildLogs(Page key)
    {
        var first = !builtPages.ContainsKey(key);
        var view = Build<LogsView>(key, logs);
        if (first)
        {
            logsView = view;
            view.ClearRequested += ClearLogsRequested;
            view.OpenFolderRequested += OpenLogsFolderRequested;
            view.SetWindowWidth(Root.ActualWidth);
        }
        return view;
    }

    private T Build<T>(Page key, object viewModel) where T : FrameworkElement, new()
    {
        if (builtPages.TryGetValue(key, out var built)) return (T)built;
        var view = new T { DataContext = viewModel, HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        ContentArea.Children.Add(view);
        builtPages[key] = view;
        return view;
    }

    private HealthView? healthPage;
    /// <summary>The System info tab, made the first time it is opened.</summary>
    private HealthView BuildHealth()
    {
        if (healthPage is not null) return healthPage;
        healthPage = new HealthView { DataContext = health, HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        Grid.SetRow(healthPage, 2);
        OverviewPage.Children.Add(healthPage);
        return healthPage;
    }

    private bool pageShown;
    private UIElement? activePageElement;
    private void ShowPage(Page next, bool animate = true)
    {
        if (pageShown && next == page) { if (next == Page.Install) SearchBox.Focus(FocusState.Programmatic); return; }
        page = next; pageShown = true;
        // The pages that follow what changes on the PC (and System info) do it only while they are the page on screen and the window is shown.
        UpdateLiveWatchers();
        if (next == Page.Scout) scoutStatusTimer.Start(); else scoutStatusTimer.Stop();
        // Cheap work first, so the sidebar answers the click before anything else happens.
        UpdateNavSelection();
        var element = PageElement(next);
        if (activePageElement is not null && !ReferenceEquals(activePageElement, element))
        {
            Motion.Stop(activePageElement);
            activePageElement.Visibility = Visibility.Collapsed;
        }
        activePageElement = element;
        element.Visibility = Visibility.Visible;
        // The entrance runs on the compositor once the page is in the tree; a newly built page runs it as soon as Loaded fires.
        if (animate)
        {
            if (element is FrameworkElement { IsLoaded: false } fresh)
            {
                void OnFirstLoad(object s, RoutedEventArgs e)
                {
                    fresh.Loaded -= OnFirstLoad;
                    if (ReferenceEquals(activePageElement, fresh) && fresh.Visibility == Visibility.Visible) Motion.RevealPage(fresh);
                }
                fresh.Loaded += OnFirstLoad;
            }
            else Motion.RevealPage(element);
        }
        if (page == Page.Install) SearchBox.Focus(FocusState.Programmatic);
    }

    /// <summary>Runs the work a click starts (scans, history reads) once the new page has been drawn, so the click itself is never held up by it.</summary>
    private void AfterClick(Action work) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (initialized) work(); });

    private void SystemColorsChanged(Windows.UI.ViewManagement.UISettings sender, object args) => Post(() =>
    {
        // Windows changes its colours for many reasons (an accent change, high contrast); only a different theme than the one showing is worth applying.
        if (preference.FollowSystem) ApplyAppearance();
        OutputPalette.Refresh();
        UpdateThemeChrome();
    });

    /// <summary>Wears the theme the saved choice gives now. Nothing happens when that is the theme already showing, unless <paramref name="force"/> is set.</summary>
    private void ApplyAppearance(bool force = false)
    {
        var theme = AppearanceSettings.Resolve(preference, SystemUi.Settings);
        if (!force && ReferenceEquals(theme, activeTheme)) { themes.Refresh(preference, theme); return; }
        ThemeEngine.Apply(theme, Root);
    }

    // Raised by the engine once the colours are in: everything drawn from code (nav, caption buttons, log and queue rows) follows.
    private void ThemeApplied(AppTheme theme)
    {
        activeTheme = theme;
        themes.Refresh(preference, theme);
        UpdateThemeChrome();
    }

    private string chromeKey = "";
    private Brush navSelected = BrushCache.Transparent, navPrimary = BrushCache.Transparent, navMuted = BrushCache.Transparent, navAccent = BrushCache.Transparent;
    private Dictionary<Page, Button>? navButtons;
    private Button? navCurrent;
    private bool navIndicatorPlaced;
    private float navIndicatorY;

    private void PrepareNav()
    {
        navButtons = new()
        {
            [Page.Overview] = OverviewNav, [Page.Install] = InstallNav, [Page.Installed] = InstalledNav, [Page.Scout] = ScoutNav, [Page.Cleanup] = CleanupNav, [Page.Storage] = StorageNav,
            [Page.Paths] = PathsNav, [Page.Repair] = RepairNav, [Page.Startup] = StartupNav, [Page.Quiet] = QuietNav, [Page.Tune] = TuneNav, [Page.Debloat] = DebloatNav,
            [Page.Fixes] = FixesNav, [Page.Unstick] = UnstickNav, [Page.Lab] = LabNav, [Page.Crashes] = CrashesNav
        };
    }

    // Only the button that was open and the one that opens change; every other button is already in its resting look.
    private void UpdateNavSelection()
    {
        if (navButtons is null) return;
        // Settings, Logs and Queue are not in the list: the orb shows them, and the list has no open page then.
        UtilityOrb.SetActivePage(page switch { Page.Settings => RadialItem.Settings, Page.Logs => RadialItem.Logs, Page.Queue => RadialItem.Queue, _ => null });
        if (!navButtons.TryGetValue(page, out var target))
        {
            if (navCurrent is null) return;
            StyleNav(navCurrent, false);
            navCurrent = null;
            Motion.StopSlide(NavIndicator, new System.Numerics.Vector3(0, navIndicatorY, 0));
            NavIndicator.Opacity = 0;
            navIndicatorPlaced = false;
            return;
        }
        if (ReferenceEquals(target, navCurrent)) return;
        var previous = navCurrent;
        navCurrent = target;
        if (previous is not null) StyleNav(previous, false);
        StyleNav(target, true);
        PlaceNavIndicator(animate: true);
    }

    // A new theme changes the brushes of every button, so then they are all restyled.
    private void RestyleNav()
    {
        if (navButtons is null) return;
        foreach (var button in navButtons.Values) StyleNav(button, ReferenceEquals(button, navCurrent));
        NavIndicator.Background = navAccent;
        PlaceNavIndicator(animate: false);
    }

    private void StyleNav(Button button, bool active)
    {
        button.Background = active ? navSelected : BrushCache.Transparent;
        // The open page's marker is the one shared shape that slides between the list's buttons, not a brush on each.
        button.BorderBrush = BrushCache.Transparent;
        button.Foreground = active ? navPrimary : navMuted;
    }

    private void NavItemsSized(object sender, SizeChangedEventArgs e) => PlaceNavIndicator(animate: false);

    /// <summary>Moves the page marker beside the open page's button: it glides when the page changed, and jumps when the layout changed under it.</summary>
    private void PlaceNavIndicator(bool animate)
    {
        if (navCurrent is null || NavIndicator is null) return;
        // A button that has not been laid out yet has no place to go (the layout pass calls this again).
        if (navCurrent.ActualHeight <= 0 || !NavIndicator.IsLoaded)
        {
            Motion.StopSlide(NavIndicator, new System.Numerics.Vector3(0, navIndicatorY, 0));
            NavIndicator.Opacity = 0;
            navIndicatorPlaced = false;
            return;
        }
        float y;
        try { y = (float)(navCurrent.TransformToVisual(NavItems).TransformPoint(new Windows.Foundation.Point(0, 0)).Y + (navCurrent.ActualHeight - NavIndicator.Height) / 2); }
        catch (ArgumentException) { return; }
        var fromY = navIndicatorY;
        navIndicatorY = y;
        if (animate && navIndicatorPlaced && SystemUi.AnimationsEnabled) Motion.SlideY(NavIndicator, fromY, y, TimeSpan.FromMilliseconds(160));
        else Motion.StopSlide(NavIndicator, new System.Numerics.Vector3(0, y, 0));
        NavIndicator.Opacity = 1;
        navIndicatorPlaced = true;
    }
    // Two dark themes, or two light ones, still count as a change: the key carries the theme's id as well as the kind Windows reports.
    private void UpdateThemeChrome()
    {
        var key = $"{activeTheme.Id}|{Root.ActualTheme}|{SystemUi.HighContrast}";
        if (key == chromeKey) return;
        chromeKey = key;
        var theme = ThemeEngine.Effective;
        IconService.SetDark(!theme.IsLight);
        if (SystemUi.HighContrast)
        {
            // The person's own colours: no fill behind the open page, and the page marker in the text colour.
            navSelected = BrushCache.Transparent;
            navPrimary = navMuted = navAccent = BrushCache.Of(theme.TextPrimary);
        }
        else
        {
            // The open page is a soft accent pill with an accent marker and primary text; the rest are muted until pointed at.
            navSelected = BrushCache.Of(theme.AccentSoft);
            navPrimary = BrushCache.Of(theme.TextPrimary);
            navMuted = BrushCache.Of(theme.TextMuted);
            navAccent = BrushCache.Of(theme.Accent);
        }
        RestyleNav();
        TitleName.SetColors(BrushCache.Of(theme.TextPrimary), BrushCache.Of(theme.Accent));
        UtilityOrb.UpdateThemeChrome(navSelected, navPrimary, navAccent);
        WindowSurface.SetDarkFrame(hwnd, !theme.IsLight);
        var bar = AppWindow.TitleBar;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = ThemeEngine.ToColor(theme.TextPrimary);
        bar.ButtonInactiveForegroundColor = ThemeEngine.ToColor(theme.TextMuted);
        bar.ButtonHoverBackgroundColor = ThemeEngine.ToColor(theme.Hover);
        bar.ButtonHoverForegroundColor = ThemeEngine.ToColor(theme.TextPrimary);
        bar.ButtonPressedBackgroundColor = ThemeEngine.ToColor(theme.Active);
        bar.ButtonPressedForegroundColor = ThemeEngine.ToColor(theme.TextPrimary);
        foreach (var manager in model.Managers) manager.SetTheme(theme);
        logs.SetTheme(theme);
        crashes.SetTheme(theme);
        operationQueue.SetTheme(theme);
    }

    private void ThemePicked(AppTheme theme) => ChoosePreference(preference.Pick(theme));
    private void FollowSystemChanged(bool follow) => ChoosePreference(preference.WithFollowSystem(follow, activeTheme));

    // Applies a new choice at once, then saves it. A save that fails leaves the theme on for this session and says so, without blocking.
    private void ChoosePreference(ThemePreference next)
    {
        preference = next;
        ApplyAppearance(force: true);
        try { appearanceSettings.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UtilityOrb.SetAppearanceSaveError(L.Get("main.appearance_changed_but_the_preference") + ex.Message);
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Appearance preference could not be saved", ex.Message);
        }
    }
    private void OverviewClick(object sender, RoutedEventArgs e) => ShowPage(Page.Overview);
    private void InstallClick(object sender, RoutedEventArgs e) => ShowPage(Page.Install);
    private void CleanupClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Cleanup);
        // The first visit scans straight away; it takes a fraction of a second and fills in as results arrive.
        AfterClick(() => { if (!cleanup.Scanned && !cleanup.Busy) _ = cleanup.ScanAsync(); });
    }
    private void StorageClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Storage);
        // Nothing is scanned on its own: a scan can ask for administrator permission, so it starts when the person picks a drive.
        AfterClick(storage.Open);
    }
    private void PathsClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Paths);
        // Also after a package was installed, updated or removed: a new Python or Node is on the disk, and may not be in PATH.
        AfterClick(() => { if ((!paths.Loaded || paths.NeedsRefresh) && !paths.Busy) _ = paths.RefreshAsync(); });
    }

    private void RepairClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Repair);
        // Reading the installed-programs list and leftover locations takes well under a second, so the first visit scans both at once.
        AfterClick(() =>
        {
            repair.RefreshHistory();
            if (!repair.Scanned && repair.CanScan) _ = repair.ScanAsync();
            if (!repair.Leftovers.Scanned && !repair.Leftovers.Busy && !repair.FixOverlay) _ = repair.ScanLeftoversAsync();
        });
    }

    private void StartupClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Startup);
        AfterClick(() =>
        {
            startup.RefreshChanges();
            if (!startup.Scanned && !startup.Busy) _ = startup.ScanAsync();
        });
    }

    private void QuietClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Quiet);
        AfterClick(() =>
        {
            quiet.RefreshChanges();
            if (!quiet.Scanned && !quiet.Busy) _ = quiet.ScanAsync();
        });
    }

    private void FixesClick(object sender, RoutedEventArgs e) => ShowPage(Page.Fixes);

    private void UnstickClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Unstick);
        AfterClick(() => _ = unstick.LoadAsync());
    }

    private void CrashesClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Crashes);
        AfterClick(() => _ = OpenCrashesAsync());
    }

    private async Task OpenCrashesAsync()
    {
        try { await crashes.OpenAsync(); }
        catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Crash history could not be opened", ex.Message); }
    }

    // A single quiet look a little after launch, so the sidebar can say whether anything crashed since the page was last opened. It reads only what is new, on a low-priority thread.
    private async Task CheckCrashesLaterAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            if (!initialized || ShuttingDown) return;
            await crashes.CheckQuietlyAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Crash records could not be checked at startup", ex.Message); }
    }

    /// <summary>What the (i) beside the Overview title says about the open tab.</summary>
    private void ShowOverviewInfo(string tab)
    {
        if (OverviewHeader is null) return;
        (OverviewHeader.InfoSectionTitle, OverviewHeader.InfoSectionNote) = tab switch
        {
            "Terminal" => (L.Get("main.terminal"), L.Get("main.optional_give_powershell_7_and_windows")),
            "Health" => (L.Get("main.system_info"), L.Get("main.reading_only_looks_nothing_here_changes_a")),
            "Drift" => (L.Get("main.drift_guard"), L.Get("main.after_a_windows_update_shows_what")),
            _ => (L.Get("main.package_managers"), L.Get("main.install_update_and_manage_winget"))
        };
    }

    private void OverviewTabChecked(object sender, RoutedEventArgs e)
    {
        // The initially checked tab can fire while InitializeComponent is still building the content.
        if (ManagersSection is null || TerminalScroll is null || OverviewRefresh is null || OverviewHeader is null) return;
        if (sender is not RadioButton { Tag: string tab } radio) return;
        overviewTab = tab;
        ShowOverviewInfo(tab);
        // System info is built the first time its tab opens; until then there is nothing to hide.
        UIElement shown = tab switch { "Terminal" => TerminalScroll, "Health" => BuildHealth(), "Drift" => BuildDrift(), _ => ManagersSection };
        if (!ReferenceEquals(ManagersSection, shown)) Motion.Stop(ManagersSection);
        if (!ReferenceEquals(TerminalScroll, shown)) Motion.Stop(TerminalScroll);
        if (healthPage is not null && !ReferenceEquals(healthPage, shown)) Motion.Stop(healthPage);
        if (driftPage is not null && !ReferenceEquals(driftPage, shown)) Motion.Stop(driftPage);
        OverviewRefresh.Visibility = tab == "Managers" ? Visibility.Visible : Visibility.Collapsed;
        ManagersSection.Visibility = tab == "Managers" ? Visibility.Visible : Visibility.Collapsed;
        TerminalScroll.Visibility = tab == "Terminal" ? Visibility.Visible : Visibility.Collapsed;
        if (healthPage is not null) healthPage.Visibility = tab == "Health" ? Visibility.Visible : Visibility.Collapsed;
        if (driftPage is not null) driftPage.Visibility = tab == "Drift" ? Visibility.Visible : Visibility.Collapsed;
        var direction = Motion.DirectionOf(radio);
        if (initialized && shown is FrameworkElement { IsLoaded: true }) Motion.RevealTab(shown, direction);
        healthTabActive = tab == "Health";
        if (tab == "Health") { health.ShowDevices(); Run(health.EnsureLoadedAsync, "reading this PC's details"); }
        UpdateLiveWatchers();
        if (tab == "Terminal" && initialized) Run(terminal.RefreshAsync, "checking the terminal setup");
        if (tab == "Drift" && initialized) Run(drift.CheckAsync, "checking for drift");
    }

    private void LabClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Lab);
        AfterClick(() => _ = lab.LoadAsync());
    }

    private void TuneClick(object sender, RoutedEventArgs e) => OpenTune();

    private void OpenTune()
    {
        ShowPage(Page.Tune);
        // Reading a few dozen registry values is instant, so the first visit scans at once.
        AfterClick(() =>
        {
            tune.RefreshChanges();
            if (!tune.Scanned && !tune.Busy) _ = tune.ScanAsync();
        });
    }

    private void DebloatClick(object sender, RoutedEventArgs e)
    {
        ShowPage(Page.Debloat);
        // An app can be uninstalled from Start or Settings while this page sits in the background, so every visit reads the PC again.
        // The first visit shows a loading screen; after that the list is updated in place, without losing the person's place or ticks.
        AfterClick(() =>
        {
            debloat.RefreshRemoved();
            if (!debloat.Busy) _ = debloat.ScanAsync();
        });
    }

    internal void ReportPickerFailure(Exception ex)
    {
        log.Write(ActivityLevel.Warning, ActivityArea.App, "The file picker could not open", ex.Message);
        toasts.Show("picker", ToastKind.Warning, L.Get("main.something_went_wrong"), L.Get("main.the_file_picker_could_not_open"));
    }

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker(); picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            return (await picker.PickSingleFolderAsync())?.Path;
        }
        catch (Exception ex)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The folder picker could not open", ex.Message);
            return null;
        }
    }

    private async Task<string?> PickFileAsync(IReadOnlyList<string> types)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            foreach (var type in types) picker.FileTypeFilter.Add(type);
            if (types.Count == 0) picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            return (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception ex)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The file picker could not open", ex.Message);
            return null;
        }
    }

    /// <summary>Asks where to save a profile, starting from the name the person gave it. Answers null when they cancel or the picker cannot open.</summary>
    private async Task<string?> PickProfileSaveAsync(string suggestedName)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = suggestedName, SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary };
            picker.FileTypeChoices.Add(L.Get("main.tidywindow_profile"), [TidyProfile.Extension]);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            return (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception ex)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The save picker could not open", ex.Message);
            return null;
        }
    }

    private static string AppVersionText() => AppUpdateService.ReadCurrentVersion().ToString();

    /// <summary>Profile installs join the queue the Install page uses, on the window's own thread.</summary>
    private void QueueProfileInstalls(IReadOnlyList<ProfilePackage> packages) =>
        Post(() => operationQueue.Enqueue([.. packages.Select(x => PackageOperation.Install(x.ToPackage()))]));

    private async Task<bool> ShowExportDialogAsync(ProfileExportModel model) => await ShowDialogAsync(new ProfileExportDialog(model)) == ContentDialogResult.Primary;
    private async Task<bool> ShowImportDialogAsync(ProfileImportModel model) => await ShowDialogAsync(new ProfileImportDialog(model)) == ContentDialogResult.Primary;

    private async Task ShowProfileProblemAsync(string file, IReadOnlyList<string> errors)
    {
        var text = new TextBlock { Text = string.Join("\n", errors), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxWidth = 460 };
        await ShowDialogAsync(new ContentDialog { Title = L.Format("main.cannot_be_imported", ("file", file)), Content = text, CloseButtonText = L.Get("common.close") });
    }

    /// <summary>Something changed a page's data from the Drift tab: pages that were already read are read again, so they never show what is no longer true. A page nobody has opened reads the PC on its first visit anyway.</summary>
    private void DriftChanged(DriftTouched touched) => Post(() =>
    {
        if (touched.HasFlag(DriftTouched.Tune)) { tune.RefreshChanges(); if (tune.Scanned && !tune.Busy) _ = tune.ScanAsync(); }
        if (touched.HasFlag(DriftTouched.Quiet)) { quiet.RefreshChanges(); if (quiet.Scanned && !quiet.Busy) _ = quiet.ScanAsync(); }
        if (touched.HasFlag(DriftTouched.Startup)) { startup.RefreshChanges(); if (startup.Scanned && !startup.Busy) _ = startup.ScanAsync(); }
        if (touched.HasFlag(DriftTouched.Debloat)) { debloat.RefreshRemoved(); if (debloat.Scanned && !debloat.Busy) _ = debloat.ScanAsync(); }
        if (touched.HasFlag(DriftTouched.Installed)) installations.NeedsRefresh = true;
        if (touched.HasFlag(DriftTouched.Paths)) _ = paths.PackagesChangedAsync(page == Page.Paths);
    });

    private void OpenOverviewTab(RadioButton tab)
    {
        ShowPage(Page.Overview);
        tab.IsChecked = true;
    }

    private DriftView? driftPage;
    /// <summary>The Drift guard tab, made the first time it is opened.</summary>
    private DriftView BuildDrift()
    {
        if (driftPage is not null) return driftPage;
        driftPage = new DriftView { DataContext = drift, HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        Grid.SetRow(driftPage, 2);
        OverviewPage.Children.Add(driftPage);
        return driftPage;
    }

    // A quiet look a little after launch: after a Windows update this is where the person first hears that something TidyWindow set was undone.
    private async Task CheckDriftLaterAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            if (!initialized || ShuttingDown) return;
            await drift.CheckQuietlyAsync(() => OpenOverviewTab(DriftTab));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift could not be checked at startup", ex.Message); }
    }

    /// <summary>Our own window first: suggestions and search, with File Explorer one button away for anything it did not find.</summary>
    private async Task<string?> ChooseFolderAsync(PathSnapshot snapshot)
    {
        try
        {
            using var finder = new AddFolderViewModel(pathFinder, snapshot);
            var dialog = new AddFolderDialog(finder, PickFolderAsync) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
            await ShowDialogAsync(dialog);
            return dialog.Chosen;
        }
        catch (Exception ex)
        {
            // A window that cannot open must not take the app down; the plain folder picker still works.
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The folder search window could not open", ex.ToString());
            return await PickFolderAsync();
        }
    }

    // Shortcuts and junctions are skipped so a folder that points back at its own parent cannot send the search round in circles.
    private static readonly EnumerationOptions Walk = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };

    private static IEnumerable<string> SafeFolders(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.EnumerateDirectories(folder, "*", Walk).ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> SafeFiles(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*", Walk).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> SafeSubdirectories(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetDirectories(folder) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsStoreAlias(string file)
    {
        // Store shortcuts are empty link files in the WindowsApps folder; whether one really is a placeholder is decided by what it says when asked.
        try { return file.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) && new FileInfo(file).Attributes.HasFlag(FileAttributes.ReparsePoint); }
        catch (IOException) { return false; }
    }

    private void OpenAliasSettings()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:appsfeatures-app-execution-aliases") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { log.Write(ActivityLevel.Warning, ActivityArea.App, "Windows settings could not open", ex.Message); }
    }

    private void ScoutClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        ShowPage(Page.Scout);
        await RefreshScoutBackendAsync();
        if (initialized && page == Page.Scout) ScoutSearchBox.Focus(FocusState.Programmatic);
    }, "opening Scout");
    private async Task RefreshScoutBackendAsync()
    {
        var wasReady = scout.Indexed;
        await scout.CheckBackendAsync();
        if (initialized && !wasReady && scout.Indexed && page == Page.Scout) await SearchScoutAsync(false);
    }
    private string? ScoutRoot => ScoutLocation.SelectedIndex switch { 1 => null, >= 2 => scoutFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), _ => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
    /// <summary>The drop-down choices as filters, added to whatever was typed.</summary>
    private string ScoutTokens => string.Join(' ', new[]
    {
        Choice(ScoutChoices.Types, ScoutType), Choice(ScoutChoices.Modified, ScoutModified), Choice(ScoutChoices.Sizes, ScoutSize), Choice(ScoutChoices.Sorts, ScoutSort)
    }.Where(x => x.Length > 0));
    private static string Choice((string Label, string Token)[] choices, ComboBox box) => choices[Math.Clamp(box.SelectedIndex, 0, choices.Length - 1)].Token;
    private Task SearchScoutAsync(bool debounce = true) => scout.SearchAsync(ScoutSearchBox.Text, ScoutRoot, ScoutItemKind.All, debounce, ScoutLocation.SelectedIndex >= 2, ScoutTokens);
    private void ScoutClearClick(object sender, RoutedEventArgs e)
    {
        // One search for all of it: the box and the four drop-downs are reset first and the changes they raise are ignored.
        scoutResetting = true;
        try { ScoutSearchBox.Text = ""; ScoutType.SelectedIndex = ScoutModified.SelectedIndex = ScoutSize.SelectedIndex = ScoutSort.SelectedIndex = 0; }
        finally { scoutResetting = false; }
        Run(() => SearchScoutAsync(false), "searching for files");
        ScoutSearchBox.Focus(FocusState.Programmatic);
    }
    private void ScoutTextChanged(object sender, TextChangedEventArgs e) { if (initialized && !scoutResetting) Run(() => SearchScoutAsync(), "searching for files"); }
    private void ScoutTypeChanged(object sender, SelectionChangedEventArgs e) { if (initialized && !scoutResetting) Run(() => SearchScoutAsync(false), "searching for files"); }
    private void ScoutLocationChanged(object sender, SelectionChangedEventArgs e) { if (initialized) Run(ScoutLocationChangedAsync, "choosing where to search"); }
    private async Task ScoutLocationChangedAsync()
    {
        if (ScoutLocation.SelectedIndex == 2)
        {
            try
            {
            var picker = new Windows.Storage.Pickers.FolderPicker(); picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) { ScoutLocation.SelectedIndex = scoutFolder is null ? 0 : 3; return; }
            scoutFolder = folder.Path; ScoutFolderChoice.Content = folder.DisplayName; ScoutFolderChoice.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(ScoutFolderChoice, scoutFolder);
            ScoutLocation.SelectedIndex = 3;
            }
            catch (Exception ex)
            {
                ScoutLocation.SelectedIndex = scoutFolder is null ? 0 : 3;
                scout.ReportError(L.Get("main.the_folder_picker_could_not_open") + ex.Message);
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Scout folder selection failed", ex.Message);
            }
            return;
        }
        await SearchScoutAsync(false);
    }
    // The popup sits outside the page's tree, so it is handed the page's data context each time it opens.
    private void ScoutInfoFlyoutOpening(object? sender, object e) => ScoutInfoPanel.DataContext = scout;
    private void ScoutListLoaded(object sender, RoutedEventArgs e) => ListLane.Attach(ScoutList, ScoutHeader);
    /// <summary>A click on a column title sorts by it. The Sort box is moved to match with its own change ignored, so the one search that follows is the only one.</summary>
    private void ScoutColumnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<ScoutColumn>(tag, out var column)) return;
        var next = scout.SortAfterClick(column);
        scoutResetting = true;
        try { ScoutSort.SelectedIndex = ScoutChoices.SortIndex(next); }
        finally { scoutResetting = false; }
        Run(() => SearchScoutAsync(false), "searching for files");
    }
    private void ScoutMoreClick(object sender, RoutedEventArgs e) => Run(scout.LoadMoreAsync, "loading more results");
    private void ScoutRefreshClick(object sender, RoutedEventArgs e) => Run(async () =>
    { scout.Cancel(); scout.RefreshFolder(); await scout.CheckBackendAsync(); await SearchScoutAsync(false); }, "refreshing the search index");
    private void ScoutCancelClick(object sender, RoutedEventArgs e) => scout.Cancel();
    private void ScoutSetupClick(object sender, RoutedEventArgs e) => Run(ScoutSetupAsync, "setting up instant search");
    private async Task ScoutSetupAsync()
    {
        if (!scout.CanSetup) return;
        await RefreshScoutBackendAsync();
        if (!initialized || !scout.NeedsInstallation || !scout.CanSetup) return;
        if (!model.CanQueue) return;
        var manager = model.Managers.FirstOrDefault(x => x.Status?.Health == ManagerHealth.Ready && x.Definition.Kind is ManagerKind.Winget or ManagerKind.Chocolatey);
        if (manager is null) { ShowPage(Page.Overview); return; }
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Get("main.enable_instant_search"), Content = L.Get("main.this_installs_everything_a_local_filename") + (AdminPrompts.WillAsk ? L.Get("main.windows_may_ask_for_administrator") : "") + L.Get("main.folder_search_remains_available_without"), PrimaryButtonText = L.Get("main.queue_installation"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        var kind = manager.Definition.Kind;
        model.QueueInstall(new(new(kind, kind == ManagerKind.Winget ? "voidtools.Everything" : "everything", "Everything", "", kind == ManagerKind.Winget ? "winget" : "chocolatey")));
        ShowPage(Page.Queue);
    }
    private void ScoutOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ScoutRow row }) Run(() => RevealScoutRowAsync(row), "opening this location");
    }
    /// <summary>Opens File Explorer with the file selected (a folder is simply opened), and counts it as used in Everything's run history.</summary>
    private async Task RevealScoutRowAsync(ScoutRow row)
    {
        try
        {
            var folder = row.Entry.IsFolder ? row.Path : Path.GetDirectoryName(row.Path);
            if (folder is null || !Directory.Exists(folder)) throw new DirectoryNotFoundException(L.Get("main.this_location_is_no_longer_available"));
            if (!row.Entry.IsFolder && File.Exists(row.Path))
            {
                // Explorer reads /select, with the path in quotes (a file name cannot hold a quote), and selects the file in its folder.
                using var explorer = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{row.Path}\"", UseShellExecute = false });
            }
            else if (!await Launcher.LaunchFolderPathAsync(folder)) throw new IOException(L.Get("main.file_explorer_could_not_open_this"));
            scout.Touch(row.Path);
        }
        catch (Exception ex) { scout.ReportError(ex.Message); log.Write(ActivityLevel.Warning, ActivityArea.App, "Scout could not open this location", ex.Message); }
    }
    /// <summary>Opens the file with its own program, or the folder in File Explorer, as double-clicking it there would.</summary>
    private void OpenScoutRow(ScoutRow row)
    {
        try
        {
            if (!File.Exists(row.Path) && !Directory.Exists(row.Path)) throw new FileNotFoundException(L.Get("main.this_item_is_no_longer_there_refresh_the"));
            using var started = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(row.Path) { UseShellExecute = true });
            scout.Touch(row.Path);
        }
        catch (Exception ex) { scout.ReportError(ex.Message); log.Write(ActivityLevel.Warning, ActivityArea.App, "Scout could not open this item", ex.Message); }
    }
    private void ScoutRowDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ScoutRow row }) return;
        // A double click on one of the row's own buttons is two uses of that button, not a request to open the item.
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, sender); node = VisualTreeHelper.GetParent(node))
            if (node is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase) return;
        e.Handled = true;
        OpenScoutRow(row);
    }
    private void ScoutRowContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ScoutRow row } element) return;
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add(L.Get("common.open"), "", () => OpenScoutRow(row));
        Add(L.Get("main.show_in_file_explorer"), "", () => Run(() => RevealScoutRowAsync(row), "opening this location"));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(L.Get("main.copy_path"), "", () => TryCopy(row.Path));
        Add(L.Get("main.copy_file_name"), "", () => TryCopy(row.Name));
        Add(L.Get("main.copy_folder_path"), "", () => TryCopy(row.FolderPath));
        if (args.TryGetPosition(element, out var point)) menu.ShowAt(element, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point }); else menu.ShowAt(element);
        args.Handled = true;
    }
    private void ScoutCopyClick(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { DataContext: ScoutRow row }) TryCopy(row.Path); }
    private void InstalledClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        ShowPage(Page.Installed);
        if (installations.NeedsRefresh) await installations.RefreshAsync();
    }, "loading the installed apps");
    private void InstalledRefreshClick(object sender, RoutedEventArgs e) => Run(() => installations.RefreshAsync(forceNetwork: true), "refreshing the installed apps");
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? installedFilterTimer;
    private void ApplyInstalledFilter() => installations.Filter(InstalledSearch.Text, Enum.IsDefined((InstalledFilterMode)Math.Max(InstalledFilter.SelectedIndex, 0)) ? (InstalledFilterMode)Math.Max(InstalledFilter.SelectedIndex, 0) : InstalledFilterMode.All);
    private void InstalledFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        if (sender is not TextBox) { installedFilterTimer?.Stop(); ApplyInstalledFilter(); return; }
        // Typing: the list is narrowed once the person pauses, not once per letter, which on a slow PC made every keystroke wait for the list.
        if (installedFilterTimer is null)
        {
            installedFilterTimer = DispatcherQueue.CreateTimer();
            installedFilterTimer.Interval = TimeSpan.FromMilliseconds(150);
            installedFilterTimer.IsRepeating = false;
            installedFilterTimer.Tick += (_, _) => ApplyInstalledFilter();
        }
        installedFilterTimer.Stop();
        installedFilterTimer.Start();
    }
    private void InstalledListLoaded(object sender, RoutedEventArgs e)
    {
        ListLane.Attach(InstalledList, InstalledHeader);
    }
    private void ResultsListLoaded(object sender, RoutedEventArgs e) => ListLane.Attach(ResultsList, ResultsHeader);
    private void InstalledRowRealized(ListViewBase sender, ContainerContentChangingEventArgs args)
    { if (!args.InRecycleQueue && args.Item is InstalledRow row) installations.Realized(row); }
    // The failure is in the Logs; open them already narrowed to this app so its entry is the one on screen.
    private void FailedStatusClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: InstalledRow row }) return;
        logs.ShowForSearch(row.Name);
        ShowPage(Page.Logs);
    }
    // The queue entry behind a row's status is opened already expanded, so why the app is waiting, still running, or needs a look is on screen.
    private void QueueStatusClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: InstalledRow row }) return;
        ShowPage(Page.Queue);
        if (row.QueueEntryId is { } id) operationQueue.Reveal(id);
    }
    private void UpdateAllClick(object sender, RoutedEventArgs e) => UpdateRows(() => installations.AllUpdates);
    private void InstalledMoreEntered(object sender, PointerRoutedEventArgs e)
    { if (sender is Button { Content: MoreDots dots }) dots.Wave(); }
    // What a row offers when it has no update of its own is built when the menu opens, so rows that have nothing to offer carry nothing.
    private void InstalledMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: InstalledRow row } button) return;
        var menu = new MenuFlyout();
        foreach (var action in row.Actions)
        {
            var item = new MenuFlyoutItem { Text = action.Label, Icon = new FontIcon { Glyph = action.Glyph }, IsEnabled = action.Id != "run-updater" || row.CanAct };
            item.Click += (_, _) => InstalledActionChosen(row, action);
            if (action.StartsGroup) menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }
    private async void OpenFolderClick(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { DataContext: InstalledRow row }) await OpenInstalledFolderAsync(row); }
    private async Task OpenInstalledFolderAsync(InstalledRow row)
    {
        // Only a folder that exists is opened: a stale install location says so instead of opening something else.
        if (row.Package.InstallLocation is not { Length: > 0 } folder || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) { log.Write(ActivityLevel.Info, ActivityArea.Install, "That folder is no longer there", row.Package.InstallLocation ?? ""); return; }
        try { await Launcher.LaunchFolderPathAsync(folder); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or FileNotFoundException) { log.Write(ActivityLevel.Warning, ActivityArea.Install, "Windows could not open that folder", folder); }
    }
    private async void InstalledActionChosen(InstalledRow row, RowAction action)
    {
        try
        {
            switch (action.Id)
            {
                case "run-updater": installations.RunUpdater(row); break;
                case "whats-new": await ShowReleaseNotesAsync(row); break;
                case "skip": installations.SkipVersion(row); break;
                case "ignore": installations.StopUpdates(row); break;
                case "resume": await installations.ResumeUpdatesAsync(row); break;
                case "source": await AskForSourceAsync(row); break;
                case "store" when Uri.TryCreate(row.StoreLink, UriKind.Absolute, out var store): await Launcher.LaunchUriAsync(store); break;
                // Only a web address is opened, never a file or a program a registry entry names.
                case "website" when Uri.TryCreate(row.Package.UpdateUrl, UriKind.Absolute, out var site) && site.Scheme is "http" or "https": await Launcher.LaunchUriAsync(site); break;
                // Only the release page that was found on github.com is opened: nothing is downloaded or run.
                case "release" when Uri.TryCreate(row.ReleaseLink, UriKind.Absolute, out var release): await Launcher.LaunchUriAsync(release); break;
                case "folder": await OpenInstalledFolderAsync(row); break;
                // The command is only copied for the person to run in the environment's own terminal; TidyWindow never runs it.
                case "copy-update-cmd" when SelfManagedEnvironments.Find(row.Package)?.Command is { Length: > 0 } updateCommand:
                    var commandData = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    commandData.SetText(updateCommand);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(commandData);
                    break;
                case "copy":
                    var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    data.SetText(InstalledViews.Details(row.Package));
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                    break;
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException) { /* The action is not available on this PC; there is nothing else to open. */ }
    }
    private void UpdateInstalledClick(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { DataContext: InstalledRow row }) UpdateRows(() => row.CanUpdate ? [row] : []); }
    private void InstalledSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || !Enum.IsDefined((InstalledSort)InstalledSortBox.SelectedIndex)) return;
        installations.SortBy((InstalledSort)InstalledSortBox.SelectedIndex);
        // The list control holds on to the app that was at the top; a new order is read from its beginning.
        DispatcherQueue.TryEnqueue(() => { if (installations.Rows.FirstOrDefault() is { } first) InstalledList.ScrollIntoView(first, ScrollIntoViewAlignment.Leading); });
    }
    private async void OpenInStoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: InstalledRow row } || !Uri.TryCreate(row.StoreLink, UriKind.Absolute, out var uri)) return;
        try { await Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException) { /* The Store is not available on this PC; there is nothing to add. */ }
    }
    private async void GetReleaseClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: InstalledRow row } || !Uri.TryCreate(row.ReleaseLink, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { await Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException) { /* No browser is available; there is nothing else to open. */ }
    }
    private void SelectAllInstalledClick(object sender, RoutedEventArgs e) => installations.SelectAll(installations.AllSelected != true);
    private void ClearInstalledSelectionClick(object sender, RoutedEventArgs e) => installations.ClearSelection();
    private void UpdateSelectedClick(object sender, RoutedEventArgs e) => UpdateRows(() => installations.SelectedUpdates);
    private void UninstallSelectedClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var rows = installations.Selected.Where(x => x.CanUninstall).ToArray();
        if (rows.Length == 0) return;
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Plural("main.uninstall_apps", rows.Length),
            Content = new ScrollViewer { MaxHeight = 300, Content = new TextBlock { Text = L.Get("main.save_your_work_and_close_these_apps_each") + string.Join("\n", rows.Select(x => $"{x.Name} · {x.Source}" + (x.Package.HasCopies ? L.Plural("main.all_installed_copies", x.Package.Copies!.Count) : "") + (x.Package.Companions is { Count: > 0 } extra ? L.Format("main.includes", ("names", string.Join(", ", extra))) : ""))), TextWrapping = TextWrapping.Wrap } },
            PrimaryButtonText = L.Get("main.queue_uninstalls"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
            operationQueue.Enqueue(rows.Where(x => x.CanUninstall).Select(x => PackageOperation.Manage(x.Package.HasCopies ? x.Package with { AllCopies = true } : x.Package, PackageAction.Uninstall)));
    }, "queueing the uninstalls");
    private void RemoveQueuedClick(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { DataContext: QueueRow row }) operationQueue.Cancel(row); }
    private void StopRunningClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (sender is not FrameworkElement { DataContext: QueueRow row } || row.Entry.State != QueueItemState.Running) return;
        var text = row.Entry.Operation.Fix is not null
            ? L.Get("main.the_fix_stops_after_the_step_it_is_on_and")
            : L.Get("main.tidywindow_will_end_the_running_installer");
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Format("main.stop", ("name", row.Name)),
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
            PrimaryButtonText = L.Get("main.stop_it"), CloseButtonText = L.Get("main.keep_running"), DefaultButton = ContentDialogButton.Close };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary) operationQueue.Stop(row);
    }, "stopping the operation");
    private void StopWaitingClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (sender is not FrameworkElement { DataContext: QueueRow row } || row.Entry.State != QueueItemState.Running || !row.Entry.StopRequested) return;
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Format("main.stop_waiting_for", ("name", row.Name)),
            Content = new TextBlock { Text = L.Format("main.the_queue_moves_on_but_is_not_ended_it", ("name", row.Name)), TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
            PrimaryButtonText = L.Get("main.stop_waiting"), CloseButtonText = L.Get("main.keep_waiting"), DefaultButton = ContentDialogButton.Close };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary) operationQueue.StopWaiting(row);
    }, "letting the queue move on");
    private void InstallerOptionsClick(object sender, RoutedEventArgs e) => operationQueue.ShowInstallerOptions = !operationQueue.ShowInstallerOptions;
    private void ClearWaitingClick(object sender, RoutedEventArgs e) => operationQueue.CancelWaiting();
    private void ClearFinishedQueueClick(object sender, RoutedEventArgs e) => operationQueue.ClearFinished();
    private void QueueClick(object sender, RoutedEventArgs e) => ShowPage(Page.Queue);
    private void QueueRowClick(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { DataContext: QueueRow row }) row.Toggle(); }
    private sealed class OutputScrollState { public double Offset = double.NaN; public bool Follow = true; }
    // Kept by queue row rather than by ScrollViewer: a list control reuses its containers, and a viewer's own state would carry one row's "stopped following" over to the next.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, OutputScrollState> outputScroll = new();
    private OutputScrollState OutputScroll(FrameworkElement element) => outputScroll.GetOrCreateValue(element.DataContext ?? element);
    private void QueueOutputViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll || e.IsIntermediate) return;
        var state = OutputScroll(scroll);
        // The first position seen is the baseline (a reused viewer arrives wherever the last row left it). After that, content growing is not a
        // request to stop following; only a changed scroll position is.
        if (double.IsNaN(state.Offset)) { state.Offset = scroll.VerticalOffset; return; }
        if (Math.Abs(scroll.VerticalOffset - state.Offset) > 0.5) state.Follow = scroll.ScrollableHeight - scroll.VerticalOffset < 24;
        state.Offset = scroll.VerticalOffset;
    }
    private void QueueOutputSizeChanged(object sender, SizeChangedEventArgs e)
    {
        DependencyObject? parent = sender as DependencyObject;
        while (parent is not null && parent is not ScrollViewer) parent = VisualTreeHelper.GetParent(parent);
        if (parent is not ScrollViewer scroll) return;
        var state = OutputScroll(scroll);
        if (!state.Follow) return;
        DispatcherQueue.TryEnqueue(() => { if (state.Follow) scroll.ChangeView(null, scroll.ScrollableHeight, null, true); });
    }
    /// <summary>The terminal check and the installed-apps read have nothing to do with each other, so the page the person is looking at is not held up behind the terminal.</summary>
    private async Task RefreshTerminalAndInstalledAsync()
    {
        if (ShuttingDown) return;
        var terminalRead = terminal.RefreshAsync();
        await (page == Page.Installed ? Task.WhenAll(terminalRead, installations.RefreshAsync()) : terminalRead);
    }
    private void QueueStateChanged() => Run(QueueStateChangedAsync, "catching up after the queue finished");
    private async Task QueueStateChangedAsync()
    {
        if (ShuttingDown) return;
        scout.SetInstallationPending(operationQueue.Snapshot.Entries.Any(x => x.State is QueueItemState.Waiting or QueueItemState.Running
            && x.Operation.Kind == PackageOperationKind.Install
            && (x.Operation.Id.Equals("voidtools.Everything", StringComparison.OrdinalIgnoreCase) || x.Operation.Manager == ManagerKind.Chocolatey && x.Operation.Id.Equals("everything", StringComparison.OrdinalIgnoreCase))));
        if (operationQueue.HasWork || operationQueue.Snapshot.Completions <= reconciledCompletions) return;
        reconciledCompletions = operationQueue.Snapshot.Completions;
        // Quietly: the person may already be queueing the next job, so nothing is covered or locked while this catches up.
        try
        {
            await RefreshScoutBackendAsync(); if (ShuttingDown) return;
            await Refresh(quiet: true); if (ShuttingDown) return;
            await RefreshTerminalAndInstalledAsync();
            if (ShuttingDown) return;
            await paths.PackagesChangedAsync(page == Page.Paths);
        }
        catch (OperationCanceledException) { }
        // The window started closing while this was waiting, and what it was reading (the Scout worker's gate, a view model's tokens) was disposed under it.
        catch (ObjectDisposedException) when (ShuttingDown) { }
        catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.Install, "Package status could not refresh after the queue finished", ex.Message); }
    }
    private void UninstallInstalledClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (sender is not FrameworkElement { DataContext: InstalledRow row } || !row.CanAct) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Format("main.uninstall", ("name", row.Name)),
            Content = new TextBlock { Text = string.Join(" ", new[] { L.Format("main.this_removes", ("name", row.Name), ("companions", row.Package.Companions is { Count: > 0 } companions ? L.Format("main.including", ("names", string.Join(", ", companions))) : ""), ("manager", row.Package.ManagerName)), row.Package.Global ? L.Get("main.for_all_users") : "", L.Get("main.save_your_work_first") }.Where(x => x.Length > 0)) + "\n\n" + (AdminPrompts.WillAsk ? L.Get("main.uninstaller_may_ask") + " " : "") + L.Get("main.personal_settings_are_handled"), TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
            PrimaryButtonText = L.Get("common.uninstall"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (row.Package.HasCopies)
        {
            // WinGet will not choose between several installed copies, so the person does, before anything is queued.
            var copies = row.Package.Copies!;
            var choices = new RadioButtons { SelectedIndex = 0, MaxWidth = 440 };
            choices.Items.Add(L.Plural("main.remove_all_copies", copies.Count));
            var single = copies.Where(c => copies.Count(o => o.Name == c.Name && o.Version == c.Version) == 1).ToList();
            foreach (var copy in single) choices.Items.Add(L.Format("main.remove_only", ("name", copy.Name), ("version", copy.Version.Length > 0 && !copy.Name.Contains(copy.Version) ? copy.Version : "")).TrimEnd());
            dialog.Title = L.Format("main.is_installed_times", ("name", row.Name), ("count", copies.Count));
            dialog.Content = new StackPanel { Spacing = 12, Children =
            {
                new TextBlock { Text = L.Get("main.several_copies_of_this_app_are_installed"), TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
                choices
            } };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            var picked = choices.SelectedIndex;
            installations.QueueAction(row, PackageAction.Uninstall, picked <= 0 ? row.Package with { AllCopies = true } : row.Package with { OnlyCopy = single[picked - 1] });
            return;
        }
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary) installations.QueueAction(row, PackageAction.Uninstall);
    }, "queueing the uninstall");
    private void UtilityItemInvoked(object? sender, RadialItem item)
    {
        switch (item)
        {
            case RadialItem.Settings: ShowPage(Page.Settings); break;
            case RadialItem.Logs: ShowPage(Page.Logs); break;
            case RadialItem.Queue: ShowPage(Page.Queue); break;
            case RadialItem.Updates: Run(ShowUpdateDialogAsync, "opening the update window"); break;
        }
    }

    /// <summary>The update pop-up: the download options and, one step over, the release notes. It reads and drives the same view model as the sidebar's Updates pill.</summary>
    private async Task ShowUpdateDialogAsync()
    {
        var dialog = new AppUpdateDialog(settings);
        dialog.Prepare(Root.XamlRoot);
        await ShowDialogAsync(dialog);
    }

    private void ReportProblem(string key, string title, string detail) =>
        toasts.Show(key, ToastKind.Warning, title, ToastCenter.Flat(detail), L.Get("common.open_logs"), () => { ShowPage(Page.Logs); return Task.CompletedTask; }, 15);

    private void SearchShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { ShowPage(Page.Install); args.Handled = true; }

    private static bool TryCopy(string text)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return false; }
    }
    private void OpenLogsFolderRequested(object? sender, EventArgs e) => Run(async () =>
    {
        if (log.Folder is null) return;
        try { Directory.CreateDirectory(log.Folder); await Launcher.LaunchFolderPathAsync(log.Folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        { log.Write(ActivityLevel.Warning, ActivityArea.App, "The log folder could not be opened", ex.Message); }
    }, "opening the log folder");
    private void ClearLogsRequested(object? sender, EventArgs e) => Run(async () =>
    {
        if (log.Count == 0) return;
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Get("main.clear_all_logs"), Content = L.Get("main.this_deletes_every_saved_entry_from_this"), PrimaryButtonText = L.Get("main.clear_logs"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary) log.Clear();
    }, "clearing the logs");
    /// <summary>What the source box asks for: all sources, WinGet's catalog, the Microsoft Store (WinGet's second source), Chocolatey or Scoop.</summary>
    private SearchScope Filter => SearchScopes.FromIndex(SourceFilter.SelectedIndex);
    private void SelectAllResultsClick(object sender, RoutedEventArgs e) => model.SelectAll(model.AllSelected != true);
    private void ClearResultsSelectionClick(object sender, RoutedEventArgs e) => model.ClearSelection();
    private void InstallSelectedClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var chosen = model.InstallableSelection();
        if (chosen.Count == 0 || !model.CanQueue) return;
        var content = new StackPanel { Spacing = 10, MaxWidth = 480 };
        var lines = chosen.Take(12).Select(x => $"• {x.Name} · {x.SourceName}").ToList();
        if (chosen.Count > 12) lines.Add(L.Format("main.and_more", ("count", chosen.Count - 12)));
        content.Children.Add(new TextBlock { Text = string.Join("\n", lines), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = L.Get("main.they_are_installed_one_after_another_each") + (AdminPrompts.WillAsk ? L.Get("main.an_installer_may_open_or_ask_for") : "") + L.Get("main.follow_the_progress_on_the_queue_page"), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = chosen.Count == 1 ? L.Format("main.install", ("name", chosen[0].Name)) : L.Plural("main.install_apps_2", chosen.Count), Content = content, PrimaryButtonText = chosen.Count == 1 ? L.Get("main.install_package") : L.Get("main.install_apps"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary) model.InstallSelected();
    }, "queueing the installs");
    private void SearchTextChanged(object sender, TextChangedEventArgs e) { if (initialized) Run(() => model.SearchAsync(SearchBox.Text, Filter), "searching for packages"); }
    private void SourceChanged(object sender, SelectionChangedEventArgs e) { if (initialized) Run(() => model.SearchAsync(SearchBox.Text, Filter, false), "searching for packages"); }
    private void SearchClick(object sender, RoutedEventArgs e) => Run(() => model.SearchAsync(SearchBox.Text, Filter, false), "searching for packages");
    private void SearchKeyDown(object sender, KeyRoutedEventArgs e)
    { if (e.Key == VirtualKey.Enter) { e.Handled = true; Run(() => model.SearchAsync(SearchBox.Text, Filter, false), "searching for packages"); } }
    private void CancelSearchClick(object sender, RoutedEventArgs e) => model.CancelSearch();
    private void RefreshClick(object sender, RoutedEventArgs e) => Run(() => Refresh(), "refreshing the package managers");
    private async Task Refresh(bool quiet = false)
    {
        if (ShuttingDown) return;
        await model.RefreshAsync(quiet);
        if (ShuttingDown) return;
        installations.NeedsRefresh = true;
        if (SearchBox.Text.Trim().Length >= 2 && !model.Searching && model.Packages.Count == 0)
            await model.SearchAsync(SearchBox.Text, Filter, false);
    }
    private void TerminalActClick(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { DataContext: TerminalRow row } button) Run(() => terminal.Act(row, (button.Tag as string) == "secondary"), "setting up the terminal"); }

    /// <summary>Asks before something that changes files outside TidyWindow. Answers false when the person cancels or the window cannot show the question.</summary>
    private async Task<bool> ConfirmAsync(string title, string body, string primary)
    {
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = title, Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 }, PrimaryButtonText = primary, CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    /// <summary>Asks, in a dialog that must be ticked to confirm, before a virtual disk is deleted for good. Answers false when the person cancels or the window cannot show the question.</summary>
    private async Task<bool> ConfirmDeleteDiskAsync(DiskRow row)
    {
        var dialog = new DeleteDiskDialog(row);
        dialog.Prepare(Root.XamlRoot);
        await ShowDialogAsync(dialog);
        return dialog.Confirmed;
    }

    private static async Task OpenLinkAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        await Launcher.LaunchUriAsync(uri);
    }

    private void BucketsToggleClick(object sender, RoutedEventArgs e)
    { if (sender is FrameworkElement { DataContext: ManagerRow row }) Run(() => model.ToggleBucketsAsync(row), "showing the buckets"); }

    private void AddBucketClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BucketRow bucket }) return;
        if (model.Managers.FirstOrDefault(x => x.Buckets?.Available.Contains(bucket) == true) is { } row) Run(() => model.AddBucketAsync(row, bucket), "adding the bucket");
    }

    private void ManagerRecoveryClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ManagerRow row }) return;
        if (row.Status?.Health == ManagerHealth.Restricted)
            Run(() => ShowDialogAsync(new ContentDialog { Title = L.Get("main.this_manager_is_restricted"), Content = new TextBlock { Text = row.Detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }, CloseButtonText = L.Get("common.close") }), L.Get("main.showing_the_managers_status"));
        else Run(() => model.RecoverAsync(row), "setting up the package manager");
    }
    private void ManagerUpdateClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (sender is not FrameworkElement { DataContext: ManagerRow row } || row.Status is not { AvailableVersion: { Length: > 0 } latest } status) return;
        var content = new StackPanel { Spacing = 14, MaxWidth = 480 };
        content.Children.Add(new TextBlock { Text = $"{row.Name} {status.Version} → {latest}", FontFamily = new FontFamily("Cascadia Mono, Consolas"), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = row.UpdateNote, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Format("main.update", ("name", row.Name)), Content = content, PrimaryButtonText = L.Get("common.update"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary) await model.UpdateManagerAsync(row);
    }, "updating the package manager");

    private void InstallPackageClick(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (sender is not FrameworkElement { DataContext: PackageRow row } || !row.CanInstall) return;
        var content = new StackPanel { Spacing = 14, MaxWidth = 480 };
        content.Children.Add(new TextBlock { Text = L.Format("main.available_version", ("id", row.Id), ("source", row.Source), ("version", row.Version)), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = PackageService.DisplayInstallCommand(row.Package), FontFamily = new FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        content.Children.Add(new TextBlock { Text = L.Get("main.this_installs_the_latest_version_from") + (AdminPrompts.WillAsk ? L.Get("main.the_package_manager_may_open_an_installer") : ""), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        if (row.Package.Manager == ManagerKind.Chocolatey)
            content.Children.Add(new TextBlock { Text = L.Get("main.chocolatey_will_open_in_a_separate"), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Format("main.install", ("name", row.Name)), Content = content, PrimaryButtonText = L.Get("main.install_package"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close };
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary) model.QueueInstall(row);
    }, "queueing the install");
    private static string Doing(PackageOperation operation) => operation.Fix is not null ? L.Get("main.being_applied")
        : operation.Kind switch { PackageOperationKind.Install => L.Get("main.being_installed"), PackageOperationKind.Update => L.Get("main.being_updated"), _ => L.Get("main.being_uninstalled") };

    /// <summary>
    /// Everything that follows the PC live runs only while it can be seen: System info needs Overview with its System info tab; Startup, Quiet, Cleanup, Unstick and Lab each need to be
    /// the page on screen. All of them need the window shown and not minimized, and not closing. Anything else stops at once, so nothing runs in the background. Always called on the UI thread.
    /// </summary>
    private void UpdateLiveWatchers()
    {
        // The first tab can be checked while the window is still being built, before the pages' view models exist.
        if (health is null || unstick is null) return;
        var visible = !windowMinimized && !finishingForClose && !closeConfirmed;
        health.SetLiveUpdatesEnabled(page == Page.Overview && healthTabActive && visible);
        startup.SetPageActive(visible && page == Page.Startup);
        quiet.SetPageActive(visible && page == Page.Quiet);
        cleanup.SetPageActive(visible && page == Page.Cleanup);
        unstick.SetPageActive(visible && page == Page.Unstick);
        lab.SetPageActive(visible && page == Page.Lab);
        logs.SetPageActive(visible && page == Page.Logs);
        processMonitor.SetVisible(visible);
        UpdateShellHook();
    }

    // Windows' window events are wanted exactly while the monitor is looking.
    private void UpdateShellHook() => shellWindowHook?.SetActive(processMonitor.IsRunning);

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange || args.DidSizeChange || args.DidVisibilityChange) RefreshWindowState();
    }

    private void RefreshWindowState()
    {
        var minimized = !AppWindow.IsVisible || (AppWindow.Presenter as OverlappedPresenter)?.State == OverlappedPresenterState.Minimized;
        if (minimized == windowMinimized) return;
        windowMinimized = minimized;
        UpdateLiveWatchers();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closeConfirmed) return;
        // The window stays until the work has been brought to a safe stop; the waiting dialog has the one way out.
        if (finishingForClose) { args.Cancel = true; return; }
        var running = RunningWork();
        if (running.Count == 0)
        {
            // Nothing to warn about, but the window still does not just vanish: programs started for searches and checks are ended and waited for first, out of sight.
            args.Cancel = true;
            finishingForClose = true;
            UpdateLiveWatchers();
            Run(CloseQuietlyAsync, "closing TidyWindow");
            return;
        }
        args.Cancel = true;
        if (closingDialog) return;
        closingDialog = true;
        Run(() => ConfirmCloseAsync(running), "closing TidyWindow");
    }

    /// <summary>What closing now would cut short, one line each. Empty when nothing is running.</summary>
    private List<string> RunningWork(bool includeUpdateDownload = true)
    {
        var what = new List<string>();
        var running = operationQueue.Running; var waiting = operationQueue.Waiting;
        if (running is not null) what.Add(L.Format("main.is_right_now", ("name", running.Operation.Name), ("doing", Doing(running.Operation))));
        if (waiting > 0) what.Add(L.Plural("main.more_items_are_waiting_in_the_queue", waiting));
        if (what.Count == 0 && model.Busy) what.Add(L.Get("main.a_package_manager_task_is_in_progress"));
        foreach (var name in operationQueue.Lingering) what.Add(L.Format("main.was_stopped_but_is_still_finishing_in_the", ("name", name)));
        // The pages that change the PC, by the state each exposes. A page whose first scan is still running is left alone: a scan only reads.
        if (cleanup.CleaningVisibility == Visibility.Visible) what.Add(L.Get("main.cleanup_is_still_cleaning"));
        if (storage.Busy) what.Add(L.Get("main.storage_lens_is_still_compacting_or"));
        if (repair.FixOverlay || repair.Changing) what.Add(L.Get("main.repair_is_still_fixing_a_program"));
        if (debloat.WorkOverlay && !debloat.ScanOverlay) what.Add(L.Get("main.debloat_is_still_removing_an_app_or"));
        if (startup.Busy && !startup.ScanOverlay) what.Add(L.Get("main.startup_is_still_working_on_a_change"));
        if (quiet.Busy && !quiet.ScanOverlay) what.Add(L.Get("main.quiet_is_still_working_on_a_change"));
        if (tune.Busy && !tune.ScanOverlay) what.Add(L.Get("main.tune_is_still_working_on_a_change"));
        if (paths.Busy && !paths.ScanOverlay) what.Add(L.Get("main.path_doctor_is_still_working_on_your_path"));
        if (unstick.Sections.Any(section => section.Rows.Any(row => row.Busy))) what.Add(L.Get("main.an_unstick_action_is_still_running"));
        if (lab.Running) what.Add(L.Get("main.lab_is_still_running_its_check"));
        if (includeUpdateDownload && settings.ProgressVisibility == Visibility.Visible) what.Add(L.Get("main.the_update_is_still_downloading"));
        return what;
    }

    private async Task ConfirmCloseAsync(List<string> what)
    {
        try
        {
            // A confirmation that is up steps aside, its handler seeing None, so the one question that matters now can be asked.
            if (openDialog is { } open)
            {
                open.Hide();
                try { if (openDialogShowing is { } showing) await showing; }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
            }
            var packages = operationQueue.HasWork || model.Busy;
            var fix = operationQueue.Running?.Operation.Fix is not null;
            var dialog = new ContentDialog
            {
                Title = L.Get("main.work_is_still_running"),
                Content = new TextBlock
                {
                    Text = string.Join(" ", what) + L.Get("main.tidywindow_stops_this_work_before_it") + (fix
                        ? L.Get("main.a_fix_finishes_the_step_it_is_on_and_puts")
                        : packages
                        ? L.Get("main.an_install_or_update_that_is_cut_off_can")
                        : L.Get("main.a_repair_or_cleanup_that_is_cut_off_can"))
                        + (operationQueue.Lingering.Count > 0 ? L.Get("main.a_fix_you_stopped_waiting_for_keeps") : "") + L.Get("main.closing_now_is_not_recommended"),
                    TextWrapping = TextWrapping.Wrap, MaxWidth = 440
                },
                CloseButtonText = L.Get("main.keep_open"), SecondaryButtonText = L.Get("main.stop_and_close"), DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Secondary) return;
            await FinishThenCloseAsync();
        }
        finally { closingDialog = false; }
    }

    /// <summary>
    /// Stops the queue and closes the window once it is safe to. A fix whose current step must not be ended half way (DISM, SFC) finishes that step, and the steps that put
    /// things back still run, so the window waits for all of it instead of for a fixed time. It cannot hang the window: the dialog it shows has "Close now", which closes
    /// at once after the risk has been said.
    /// </summary>
    private async Task FinishThenCloseAsync()
    {
        finishingForClose = true;
        UpdateLiveWatchers();
        try
        {
            Task idle;
            try { idle = operationQueue.StopAllAsync(); }
            catch (Exception ex)
            {
                log.Write(ActivityLevel.Warning, ActivityArea.App, "The queue could not be stopped cleanly before closing", ex.ToString());
                idle = Task.CompletedTask;
            }
            if (!idle.IsCompleted)
            {
                var text = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 440 };
                void Update() => text.Text = CloseNotice.Finishing(operationQueue.Running);
                Update();
                var waiting = new ContentDialog
                {
                    Title = L.Get("main.finishing_before_closing"),
                    Content = new StackPanel { Spacing = 14, Children = { new ProgressBar { IsIndeterminate = true }, text } },
                    SecondaryButtonText = L.Get("main.close_now")
                };
                // Escape or a click outside must not count as an answer: only the work ending, or "Close now", closes this dialog.
                waiting.Closing += (_, e) => { if (e.Result == ContentDialogResult.None && !idle.IsCompleted) e.Cancel = true; };
                // The work may end before the dialog is up, and then there is nothing to hide yet.
                waiting.Opened += (_, _) => { if (idle.IsCompleted) waiting.Hide(); };
                operationQueue.Refreshed += Update;
                _ = idle.ContinueWith(_ => Post(waiting.Hide), TaskScheduler.Default);
                try
                {
                    var answer = await ShowDialogAsync(waiting);
                    // A dialog that could not be shown at all (another is up, or it failed to open) must not mean closing at once: keep the old short wait as the fallback.
                    if (answer != ContentDialogResult.Secondary && !idle.IsCompleted)
                    {
                        try { await idle.WaitAsync(TimeSpan.FromSeconds(10)); }
                        catch (TimeoutException) { }
                    }
                }
                finally { operationQueue.Refreshed -= Update; }
            }
            await ReleaseAndDrainAsync();
            closeConfirmed = true;
            Close();
        }
        finally { finishingForClose = false; }
    }

    /// <summary>True from the moment closing has begun, while the hidden window waits for the last programs to end.</summary>
    internal bool IsClosing => finishingForClose || closeConfirmed;

    /// <summary>True once the pages have been released or closing has begun; a continuation that resumes after that must not touch a disposed view model.</summary>
    private bool ShuttingDown => released || IsClosing;

    private async Task CloseQuietlyAsync()
    {
        try { await ReleaseAndDrainAsync(); }
        finally { finishingForClose = false; }
        closeConfirmed = true;
        UpdateLiveWatchers();
        Close();
    }

    /// <summary>
    /// Hides the window, stops everything the pages are doing and waits (at most a few seconds) for the programs they started to be ended. A program
    /// left to the operating system when the process exits is cut off mid-write, and PowerShell reports the broken pipe as an error.
    /// </summary>
    private async Task ReleaseAndDrainAsync()
    {
        // First of all, before anything is hidden or waited for: a launch that comes in while this window finishes closing (which can take seconds) must start a window of its own,
        // not be handed to this one and dropped.
        Program.UnregisterInstanceKey();
        try { AppWindow.Hide(); } catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        Release();
        try
        {
            if (!await ChildProcesses.WaitIdleAsync(TimeSpan.FromSeconds(8)))
                log.Write(ActivityLevel.Warning, ActivityArea.App, "A program was still ending when TidyWindow closed", $"{ChildProcesses.Active} program(s) did not end within 8 seconds and were left to Windows.");
        }
        catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Waiting for programs to end failed", ex.ToString()); }
    }

    private bool released;

    /// <summary>
    /// True when something that changes the PC is running, which the installer closing this app would cut short. The same list closing the window warns about, except the update's own
    /// download: that is what is being started, and Setup only closes the app after it has finished.
    /// </summary>
    private bool HasActiveWorkForUpdate() => !released && (operationQueue.HasWork || RunningWork(includeUpdateDownload: false).Count > 0);

    /// <summary>
    /// Let go of the administrator helpers that are not in the middle of something, just before Setup starts. Setup replaces the helper's program file, and a helper left open would only be
    /// ended by it. One that is busy is left alone: the person was told, and it is theirs to stop. Runs on a background thread; every session is safe to close from any thread.
    /// </summary>
    private void CloseIdleHelpers()
    {
        if (released) return;
        foreach (var close in new Func<bool>[] { startupSession.CloseIfIdle, repairSession.CloseIfIdle, quietSession.CloseIfIdle, tuneSession.CloseIfIdle, storageSession.CloseIfIdle, debloatSession.CloseIfIdle, machinePathSession.CloseIfIdle, fixSession.CloseIfIdle, packageSession.CloseIfIdle, CloseBroker })
        {
            try { close(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "An administrator helper could not be closed before the update", ex.Message); }
        }
    }

    /// <summary>
    /// Lets go of the administrator session started at launch (the broker). Helpers it already started are not ended with it: each leaves by itself, and the idle ones were closed above.
    /// Setup replaces the broker's program file too, so it must not be left running.
    /// </summary>
    private bool CloseBroker()
    {
        elevationBroker.Close();
        return true;
    }

    /// <summary>
    /// When the person chose, in Settings, to be asked for administrator permission once at launch: asks now, in the background, so neither the first screen nor the first refresh waits for the Windows prompt.
    /// A "no", or a helper that will not start, only means each tool asks for itself as it always did.
    /// </summary>
    internal void BeginStartupElevationIfEnabled()
    {
        if (ShuttingDown || !elevationSettings.Load().ElevateAtLaunch) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await elevationBroker.OpenAsync().ConfigureAwait(false);
                if (released) return;
                switch (elevationBroker.State)
                {
                    case ElevationBrokerState.Active: log.Write(ActivityLevel.Info, ActivityArea.App, "Administrator session started at launch"); break;
                    case ElevationBrokerState.Declined: log.Write(ActivityLevel.Info, ActivityArea.App, "Administrator prompt at launch was declined", "TidyWindow will ask Windows for permission only when a tool needs it."); break;
                    case ElevationBrokerState.Failed: log.Write(ActivityLevel.Warning, ActivityArea.App, "Administrator session could not start at launch", elevationBroker.LastError); break;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Administrator session could not start at launch", ex.Message); }
        });
    }

    /// <summary>
    /// After an update (or a move of the install folder) the person's "Keep off" watcher may still point at the old program, or be gone. Done once the window is up and off the interface
    /// thread, and only when there are rules at all, so a person who never used Keep off gets nothing registered. Best effort: the next change to a rule does the same.
    /// </summary>
    private void KeepGuardCurrent()
    {
#if DEBUG
        // A development build runs from its own output folder; it must not point the installed copy's scheduled task at itself.
        return;
#else
        _ = Task.Run(() =>
        {
            try { if (!released && startupLocks.Rules().Count > 0) startupLocks.EnsureGuard(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "The Keep off watcher could not be checked", ex.Message); }
        });
#endif
    }

    /// <summary>Windows (or Restart Manager) asks whether the session may end. Restart Manager is told the app is busy when work that changes the PC is running; nobody else is made to wait.</summary>
    private string? RefuseEndSession(bool closeApp) =>
        closeApp && !released && RunningWork().Count > 0 ? L.Get("main.tidywindow_is_still_finishing_an_active") : null;

    /// <summary>
    /// The session is ending for real (a sign-out, a restart, or Setup replacing the app). Windows allows about five seconds, so everything that can be stopped is stopped now: the
    /// administrator helpers and search workers are closed and given a moment to exit, so none is left holding a file the installer needs.
    /// </summary>
    private void EndSession(bool closeApp)
    {
        finishingForClose = true; closeConfirmed = true;
        Program.UnregisterInstanceKey();
        Release();
        // Kept under the five seconds Windows allows. Programs that are still ending are left to the job object, which ends them with this process.
        try { ChildProcesses.WaitIdleAsync(TimeSpan.FromSeconds(3.5)).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        App.EndSessionCleanly();
        if (!closeApp) return;
        try { Close(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        try { Application.Current.Exit(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
    }

    /// <summary>Stops and disposes everything the window owns. Safe to call twice: the shutdown calls it first, and the window's Closed event calls it again.</summary>
    private void Release()
    {
        if (released) return;
        released = true;
        // The safety net for any way of closing that did not go through ReleaseAndDrainAsync.
        Program.UnregisterInstanceKey();
        initialized = false; Open = null; scoutStatusTimer.Stop(); SystemUi.Unwatch(SystemColorsChanged); ThemeEngine.Changed -= ThemeApplied; LocalizationEngine.Changed -= LanguageChanged; operationQueue.StateChanged -= QueueStateChanged; operationQueue.Dispose(); scout.Dispose(); cleanup.Dispose(); storage.Dispose(); storageSession.Dispose(); paths.Dispose(); repair.Dispose(); repairSession.Dispose(); startup.Dispose(); startupSession.Dispose(); quiet.Dispose(); quietSession.Dispose(); tune.Dispose(); tuneSession.Dispose(); debloat.Dispose(); debloatSession.Dispose(); fixes.Dispose(); fixSession.Dispose(); packageSession.Dispose(); unstick.Dispose(); lab.Dispose(); shellWindowHook?.Dispose(); processMonitor.Dispose(); crashes.Dispose(); health.Dispose(); settings.Dispose(); elevationBroker.Dispose(); terminal.Dispose(); starPrompt.Dispose(); uac.Dispose(); appClose.Dispose(); notifications.Dispose(); toasts.Dispose(); installations.Dispose(); logs.Dispose(); model.Dispose();
    }
}


