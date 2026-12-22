using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed class ManagerRow(ManagerDefinition definition) : ObservableState
{
    public ManagerDefinition Definition { get; } = definition;
    public ManagerStatus? Status { get; private set; }
    public string Name => Definition.Name;
    public ImageSource Icon
    {
        get
        {
            var uri = new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Managers", Definition.Kind switch { ManagerKind.Winget => "winget.png", ManagerKind.Chocolatey => "chocolatey.svg", _ => "scoop.png" }));
            return Definition.Kind == ManagerKind.Chocolatey ? new SvgImageSource(uri) : new BitmapImage(uri) { DecodePixelWidth = 32, DecodePixelType = DecodePixelType.Logical };
        }
    }
    public string Version => Status?.Version ?? "";
    public string StatusText => Busy ? L.Get("install.working") : Status?.Health switch { ManagerHealth.Ready => L.Get("install.ready"), ManagerHealth.Missing => L.Get("install.not_installed"), ManagerHealth.ConnectionIssue => L.Get("install.connection_issue"), ManagerHealth.Restricted => L.Get("install.restricted"), ManagerHealth.Unavailable => L.Get("install.needs_repair"), _ => L.Get("install.checking") };
    public string Detail => Status?.Detail ?? L.Get("install.checking_this_device");
    public Visibility SetupVisibility => Status is not null && Status.Health != ManagerHealth.Ready ? Visibility.Visible : Visibility.Collapsed;
    public string SetupAction => Busy ? (Status?.Health == ManagerHealth.Missing ? L.Get("install.installing") : L.Get("install.repairing"))
        : Status?.Health switch { ManagerHealth.Missing => L.Get("common.install"), ManagerHealth.ConnectionIssue => L.Get("common.retry"), ManagerHealth.Restricted => L.Get("common.details"), _ => L.Get("install.repair") };
    private bool busy;
    public bool Busy { get => busy; set { if (Set(ref busy, value)) { Changed(nameof(StatusText)); Changed(nameof(StatusTextVisibility)); Changed(nameof(SetupAction)); Changed(nameof(BusyVisibility)); Changed(nameof(UpdateVisibility)); } } }

    /// <summary>The newest release of the manager itself, when it is newer than the one installed. Empty otherwise, including when it could not be looked up.</summary>
    public string AvailableVersion => Status?.AvailableVersion ?? "";
    public Visibility UpdateVisibility => Status is { Health: ManagerHealth.Ready, AvailableVersion.Length: > 0 } && !Busy ? Visibility.Visible : Visibility.Collapsed;
    public string UpdateAction => AvailableVersion.Length > 0 ? L.Format("install.update_to", ("availableVersion", AvailableVersion)) : L.Get("common.update");
    public string UpdateName => L.Format("install.update_to_2", ("name", Name), ("availableVersion", AvailableVersion));
    /// <summary>What the person should know before the update starts, per manager.</summary>
    public string UpdateNote => Definition.Kind switch
    {
        ManagerKind.Winget => L.Get("install.winget_is_updated_through_windows_app"),
        ManagerKind.Chocolatey => L.Get("install.chocolatey_opens_in_a_separate"),
        _ => L.Get("install.scoop_updates_itself_and_refreshes_its")
    };
    private string progress = "";
    /// <summary>What the running setup is doing right now, shown on the manager's own row so the click visibly did something.</summary>
    public string Progress { get => progress; set => Set(ref progress, value); }
    public Visibility BusyVisibility => Busy ? Visibility.Visible : Visibility.Collapsed;
    private bool canRecover;
    public bool CanRecover { get => canRecover; set => Set(ref canRecover, value); }
    public string Summary => Definition.Kind switch
    {
        ManagerKind.Winget => L.Get("install.microsofts_package_manager_built_into"),
        ManagerKind.Chocolatey => L.Get("install.community_packages_for_windows_installed"),
        _ => L.Get("install.portable_apps_that_install_without")
    };
    public Visibility VersionVisibility => Version.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    private AppTheme theme = ThemeCatalog.DefaultDark;
    internal void SetTheme(AppTheme value) { theme = value; Changed(nameof(StatusBrush)); }
    /// <summary>A healthy manager is shown by its dot alone; anything else, or a manager mid-setup, also says what is going on.</summary>
    public Visibility StatusTextVisibility => Status?.Health == ManagerHealth.Ready && !Busy ? Visibility.Collapsed : Visibility.Visible;
    public Brush StatusBrush => BrushCache.Of(Status?.Health switch
    {
        ManagerHealth.Ready => theme.Good,
        ManagerHealth.Unavailable or ManagerHealth.Restricted or ManagerHealth.ConnectionIssue => theme.Warn,
        _ => theme.TextMuted
    });
    public void Update(ManagerStatus status)
    { Status = status; foreach (var name in new[] { nameof(Version), nameof(VersionVisibility), nameof(StatusText), nameof(Detail), nameof(SetupVisibility), nameof(SetupAction), nameof(StatusBrush), nameof(StatusTextVisibility), nameof(BucketsToggleVisibility), nameof(BucketsVisibility), nameof(AvailableVersion), nameof(UpdateVisibility), nameof(UpdateAction), nameof(UpdateName) }) Changed(name); }

    /// <summary>Only Scoop has buckets: lists of apps it can install, which a search covers only once they are added.</summary>
    public BucketsViewModel? Buckets { get; } = definition.Kind == ManagerKind.Scoop ? new() : null;
    private bool bucketsOpen;
    public bool BucketsOpen => bucketsOpen;
    public Visibility BucketsToggleVisibility => Buckets is not null && Status?.Health == ManagerHealth.Ready ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BucketsVisibility => bucketsOpen && BucketsToggleVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    public string BucketsChevron => bucketsOpen ? "" : "";
    public string BucketsName => bucketsOpen ? L.Get("install.hide_scoop_buckets") : L.Get("install.show_scoop_buckets");
    public void ToggleBuckets()
    {
        bucketsOpen = !bucketsOpen;
        foreach (var name in new[] { nameof(BucketsOpen), nameof(BucketsVisibility), nameof(BucketsChevron), nameof(BucketsName) }) Changed(name);
    }
}

public sealed class PackageRow(Package package) : ObservableState
{
    public Package Package { get; } = package;
    public string Name => Package.Name;
    public string Id => Package.Id;
    /// <summary>The installed version when the app is installed, else the catalog's latest; a starter app or a Store listing names none, and always installs the latest.</summary>
    public string Version => Installed?.Version is { Length: > 0 } version ? version : Package.DisplayVersion;
    public string Source => Package.SourceName;
    public string InstallLabel => L.Format("install.from", ("action", Action), ("name", Name), ("source", Source));
    public InstalledApp? Installed { get; private set; }
    public string ActionDetail => Installed is null ? L.Format("install.install_from", ("name", Name), ("source", Source)) : Installed.Version.Length == 0 ? L.Get("install.already_installed_on_this_computer") : L.Format("install.installed_version", ("version", Installed.Version));
    public void SetInstalled(InstalledApp? value)
    {
        Installed = value;
        Changed(nameof(Version)); Changed(nameof(CompactDetail)); Changed(nameof(ActionDetail));
    }
    public string CompactDetail => $"{Version} · {Source}";
    private bool compact;
    public bool Compact
    {
        get => compact;
        set { if (Set(ref compact, value)) { Changed(nameof(DetailColumnWidth)); Changed(nameof(ColumnGap)); Changed(nameof(CompactVisibility)); Changed(nameof(WideVisibility)); } }
    }
    /// <summary>The two detail columns are 0 wide when compact; the gaps around them must not stay.</summary>
    public double ColumnGap => Compact ? 4 : 16;
    public GridLength DetailColumnWidth => new(Compact ? 0 : 100);
    public Visibility CompactVisibility => Compact ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WideVisibility => Compact ? Visibility.Collapsed : Visibility.Visible;
    private bool canInstall = true;
    private string? action;
    public bool CanInstall { get => canInstall; set { if (Set(ref canInstall, value)) Changed(nameof(CanSelect)); } }
    /// <summary>Only what can be installed right now can be ticked for "Install selected".</summary>
    public bool CanSelect => CanInstall;
    private bool isSelected;
    public bool IsSelected { get => isSelected; set { if (Set(ref isSelected, value)) SelectionChanged?.Invoke(this); } }
    internal Action<PackageRow>? SelectionChanged;
    public string Action { get => action ?? L.Get("common.install"); set { if (Set(ref action, value)) Changed(nameof(InstallLabel)); } }
}

public sealed class WorkspaceViewModel : ObservableState, IDisposable
{
    private readonly PackageService service;
    private readonly ActivityLog log;
    private readonly ManagerHealthService health;
    private readonly ManagerRecoveryService recovery;
    private CancellationTokenSource? searchCancellation;
    private readonly CancellationTokenSource lifetime = new();
    private int searchGeneration;
    private readonly OperationQueueViewModel queue;
    private InstalledInventory inventory = new([]);
    private bool inventoryChecking = true;
    private string sourceErrors = "";
    private string inventoryErrors = "";
    public ObservableCollection<ManagerRow> Managers { get; } = new(ManagerDefinition.All.Select(x => new ManagerRow(x)));
    public BulkObservableCollection<PackageRow> Packages { get; } = [];
    private bool compactResults;
    public Visibility ResultsHeaderVisibility => compactResults ? Visibility.Collapsed : Visibility.Visible;
    internal void ApplyLayout(AdaptiveLayout layout)
    {
        compactResults = layout.CompactResults;
        foreach (var package in Packages) package.Compact = compactResults;
        Changed(nameof(ResultsHeaderVisibility));
    }
    private bool detecting;
    public bool Detecting { get => detecting; private set { Set(ref detecting, value); Changed(nameof(CanRefresh)); Changed(nameof(CanReadInstalled)); Changed(nameof(CanQueue)); SyncBucketLock(); } }
    public bool CanRefresh => !Detecting && !inventoryChecking && !Busy && !refreshing;
    /// <summary>The installed list can be read: unlike <see cref="CanRefresh"/> this does not wait for the queue, because reading WinGet's list takes the same lock a running operation's reads do and changes nothing.</summary>
    public bool CanReadInstalled => !Detecting && !inventoryChecking && !Recovering && !bucketWorking && !refreshing;
    /// <summary>A refresh is still reading WinGet's own list, though everything quicker was read and shown already.</summary>
    private bool refreshing;
    private bool recovering;
    public bool Recovering { get => recovering; private set { Set(ref recovering, value); Changed(nameof(Busy)); Changed(nameof(CanRefresh)); Changed(nameof(CanReadInstalled)); Changed(nameof(CanQueue)); Changed(nameof(RecoveryProgressVisibility)); SyncBucketLock(); } }
    public bool Busy => Recovering || bucketWorking || queue.HasWork;
    public bool CanQueue => !Detecting && !inventoryChecking && !Recovering && !bucketWorking;
    private bool bucketWorking;
    private void QueueChanged()
    {
        Changed(nameof(Busy)); Changed(nameof(CanRefresh)); Changed(nameof(CanQueue));
        foreach (var manager in Managers) manager.CanRecover = !Busy && CanQueue;
        SyncBucketLock();
        foreach (var row in Packages) UpdateInstalledState(row);
        SelectionChangedAll();
    }

    /// <summary>Buckets are cloned with git into Scoop's own folder, so adding one waits while anything else is installing, recovering or checking.</summary>
    private void SyncBucketLock() { foreach (var manager in Managers) if (manager.Buckets is { } buckets) buckets.Locked = Busy || !CanQueue; }
    public Visibility RecoveryProgressVisibility => Recovering ? Visibility.Visible : Visibility.Collapsed;
    private string recoveryMessage = "";
    public string RecoveryMessage { get => recoveryMessage; private set { Set(ref recoveryMessage, value); Changed(nameof(RecoveryVisibility)); } }
    private string recoveryDetail = "";
    public string RecoveryDetail { get => recoveryDetail; private set => Set(ref recoveryDetail, value); }
    public Visibility RecoveryVisibility => RecoveryMessage.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    private bool searching;
    public bool Searching { get => searching; private set { Set(ref searching, value); Changed(nameof(CancelVisibility)); Changed(nameof(EmptyVisibility)); Changed(nameof(SearchLoading)); } }
    /// <summary>True while a search has nothing to show yet; once results arrive they replace the loading state.</summary>
    public bool SearchLoading => Searching && Packages.Count == 0;
    public Visibility CancelVisibility => Searching ? Visibility.Visible : Visibility.Collapsed;
    private string sourceStatus = "";
    /// <summary>Which sources are still being waited for, or what a late one added. Empty when the list is complete.</summary>
    public string SourceStatus { get => sourceStatus; private set { if (Set(ref sourceStatus, value)) Changed(nameof(SourceStatusVisibility)); } }
    public Visibility SourceStatusVisibility => SourceStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    private bool sourceBusy;
    public bool SourceBusy { get => sourceBusy; private set { if (Set(ref sourceBusy, value)) Changed(nameof(SourceBusyVisibility)); } }
    public Visibility SourceBusyVisibility => SourceBusy ? Visibility.Visible : Visibility.Collapsed;
    // Null until something is searched for, so the invitation follows the language.
    private string? searchSummary;
    private bool searchTrouble;
    public string SearchSummary { get => searchSummary ?? L.Get("install.search_for_an_app"); private set { searchTrouble = false; if (Set(ref searchSummary, value)) Changed(nameof(Scene)); } }
    private void Invite() { searchSummary = null; searchTrouble = false; Changed(nameof(SearchSummary)); Changed(nameof(Scene)); }
    private void Trouble(string summary) { SearchSummary = summary; searchTrouble = true; Changed(nameof(Scene)); }
    public EmptyScene Scene => searchSummary is null ? EmptyScene.Parcel : searchTrouble ? EmptyScene.Trouble : EmptyScene.Search;
    private string? emptyDetail;
    public string EmptyDetail { get => emptyDetail ?? L.Get("install.enter_a_name_or_package_id"); private set => Set(ref emptyDetail, value); }
    public Visibility EmptyVisibility => Packages.Count == 0 && !Searching ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResultsVisibility => Packages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    private string errors = "";
    public string Errors { get => errors; private set { Set(ref errors, value); Changed(nameof(ErrorVisibility)); } }
    public Visibility ErrorVisibility => Errors.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    /// <param name="runner">The runner the rest of the app uses, so that repairing and updating Chocolatey go through the same administrator helper as its installs. Plain process runs when not given.</param>
    public WorkspaceViewModel(PackageService service, ActivityLog log, OperationQueueViewModel queue, ICommandRunner? runner = null)
    {
        this.service = service; this.log = log; this.queue = queue; queue.StateChanged += QueueChanged;
        runner ??= new ProcessRunner(); var locator = new ExecutableLocator();
        health = new(service, runner, locator, fast: ManagerFastHealth.ForThisPc(PackageCaches.File("winget-version.json")));
        recovery = new(service, runner, locator);
        scoopBuckets = new(service, runner);
        ShowStarter();
    }

    private readonly ManagerUpdateCheck updateCheck = new();

    /// <summary>The manager's health, plus whether a newer release of it exists. The lookup is a single redirect and its failure leaves the health alone.</summary>
    private async Task<(ManagerStatus Status, InventoryResult? Installed)> CheckManagerAsync(ManagerKind kind)
    {
        var (status, installed) = await health.CheckWithInventoryAsync(kind, token: lifetime.Token);
        return (await updateCheck.WithAvailableAsync(status, lifetime.Token), installed);
    }

    /// <summary>The lists the health checks read on the way, by manager, so reading what is installed does not run <c>winget list</c> a second time.</summary>
    private static Dictionary<ManagerKind, InventoryResult> Prefetched((ManagerStatus Status, InventoryResult? Installed)[] checks) =>
        checks.Where(x => x.Installed is not null && x.Status.Health == ManagerHealth.Ready).ToDictionary(x => x.Status.Definition.Kind, x => x.Installed!);

    private bool quietRefreshing;

    /// <param name="quiet">Re-reads the managers and what is installed without locking anything: no "checking" overlay, and installing and queueing stay available.
    /// Used to catch up after the queue finishes a job, when the person is already looking at a list and may want to queue the next thing.</param>
    public async Task RefreshAsync(bool quiet = false)
    {
        if (lifetime.IsCancellationRequested || Detecting || Busy || quietRefreshing || refreshing) return;
        if (quiet) { await QuietRefreshAsync(); return; }
        foreach (var manager in Managers) manager.CanRecover = false;
        service.ClearSearchCache();
        refreshing = true;
        Detecting = true;
        try
        {
            var checks = await Task.WhenAll(ManagerDefinition.All.Select(x => Task.Run(() => CheckManagerAsync(x.Kind))));
            var statuses = checks.Select(x => x.Status).ToArray();
            var prefetched = Prefetched(checks);
            foreach (var status in statuses)
            {
                var row = Managers.Single(x => x.Definition.Kind == status.Definition.Kind);
                ManagerStatusLog.Record(log, row.Status, status);
                row.Update(status);
            }
            Detecting = false;
            // The first search should not be the one that pays for Chocolatey's connection and Scoop's index.
            _ = service.WarmUpAsync(statuses, lifetime.Token);
            inventoryChecking = true; Changed(nameof(CanRefresh)); Changed(nameof(CanReadInstalled));
            foreach (var package in Packages) UpdateInstalledState(package);
            try
            {
                // What needs no WinGet process (Scoop and Chocolatey from disk, Windows' own list tied to WinGet's catalog) is shown at once: installing is possible while WinGet's own list is still being read.
                var early = new Progress<InstalledInventory>(value =>
                {
                    if (lifetime.IsCancellationRequested || !inventoryChecking) return;
                    SetInventory(value);
                    inventoryChecking = false; Changed(nameof(CanReadInstalled)); Changed(nameof(CanQueue)); SyncBucketLock();
                    foreach (var package in Packages) UpdateInstalledState(package);
                    UpdateErrors();
                });
                SetInventory(await service.GetInstalledAsync(statuses, lifetime.Token, early, prefetched));
            }
            finally
            {
                inventoryChecking = false; refreshing = false; Changed(nameof(CanRefresh)); Changed(nameof(CanReadInstalled)); Changed(nameof(CanQueue)); SyncBucketLock();
                foreach (var package in Packages) UpdateInstalledState(package);
                UpdateErrors();
            }
        }
        catch (OperationCanceledException) { }
        finally { Detecting = false; refreshing = false; Changed(nameof(CanRefresh)); Changed(nameof(CanReadInstalled)); foreach (var manager in Managers) manager.CanRecover = !Busy && !inventoryChecking; }
        if (lifetime.IsCancellationRequested) return;
        // A bucket list that is open should reflect the Scoop that was just checked.
        foreach (var manager in Managers.Where(x => x.BucketsOpen)) await LoadBucketsAsync(manager);
    }

    private async Task QuietRefreshAsync()
    {
        if (lifetime.IsCancellationRequested) return;
        quietRefreshing = true;
        try
        {
            service.ClearSearchCache();
            var checks = await Task.WhenAll(ManagerDefinition.All.Select(x => Task.Run(() => CheckManagerAsync(x.Kind))));
            var statuses = checks.Select(x => x.Status).ToArray();
            foreach (var status in statuses)
            {
                var row = Managers.Single(x => x.Definition.Kind == status.Definition.Kind);
                ManagerStatusLog.Record(log, row.Status, status);
                row.Update(status);
            }
            SetInventory(await service.GetInstalledAsync(statuses, lifetime.Token, prefetched: Prefetched(checks)));
            foreach (var package in Packages) UpdateInstalledState(package);
            UpdateErrors();
        }
        catch (OperationCanceledException) { }
        finally { quietRefreshing = false; }
    }

    private readonly ScoopBuckets scoopBuckets;

    public async Task ToggleBucketsAsync(ManagerRow row)
    {
        if (row.Buckets is null) return;
        row.ToggleBuckets();
        if (row.BucketsOpen) await LoadBucketsAsync(row);
    }

    private async Task LoadBucketsAsync(ManagerRow row)
    {
        if (lifetime.IsCancellationRequested || row.Buckets is not { } buckets || row.Status is not { Health: ManagerHealth.Ready } status) return;
        buckets.Loading = !buckets.Loaded;
        try { buckets.Apply(await Task.Run(() => scoopBuckets.Read(status), lifetime.Token)); }
        catch (OperationCanceledException) { }
        finally { buckets.Loading = false; SyncBucketLock(); }
    }

    public async Task AddBucketAsync(ManagerRow row, BucketRow bucket)
    {
        if (row.Buckets is not { } buckets || row.Status is not { } status || !bucket.CanAdd || Busy || !CanQueue) return;
        bucketWorking = true; bucket.Adding = true; buckets.ClearMessage();
        Changed(nameof(Busy)); Changed(nameof(CanQueue)); Changed(nameof(CanRefresh)); Changed(nameof(CanReadInstalled));
        foreach (var manager in Managers) manager.CanRecover = false;
        SyncBucketLock();
        buckets.Show(L.Format("install.adding_this_downloads_its_app_list_and", ("name", bucket.Name)), InfoBarSeverity.Informational);
        log.Write(ActivityLevel.Info, ActivityArea.Managers, $"Adding the {bucket.Name} Scoop bucket", bucket.Repository);
        try
        {
            var result = await scoopBuckets.AddAsync(status, bucket.Name, lifetime.Token);
            buckets.Show(result.Message, result.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Error, result.Detail);
            if (result.Ok) log.Write(ActivityLevel.Success, ActivityArea.Managers, result.Message);
            else log.Write(ActivityLevel.Warning, ActivityArea.Managers, $"The {bucket.Name} bucket could not be added", result.Message + (result.Detail.Length > 0 ? "\n" + result.Detail : ""));
        }
        catch (OperationCanceledException) { buckets.Show(L.Get("install.adding_the_bucket_was_interrupted_check"), InfoBarSeverity.Warning); }
        catch (Exception ex) { buckets.Show(L.Format("install.could_not_be_added", ("name", bucket.Name)), InfoBarSeverity.Error, ex.Message); log.Write(ActivityLevel.Error, ActivityArea.Managers, $"The {bucket.Name} bucket could not be added", ex.ToString()); }
        finally
        {
            bucketWorking = false; bucket.Adding = false;
            Changed(nameof(Busy)); Changed(nameof(CanQueue)); Changed(nameof(CanRefresh)); Changed(nameof(CanReadInstalled));
            foreach (var manager in Managers) manager.CanRecover = !Busy && CanQueue;
            await LoadBucketsAsync(row);
            foreach (var package in Packages) UpdateInstalledState(package);
        }
    }

    public Task RecoverAsync(ManagerRow row) => SetUpAsync(row, false);

    /// <summary>Brings a working manager to its newest release. Shares everything with a repair: the lock on other work, the progress on the row, the log and the re-read of what is installed.</summary>
    public Task UpdateManagerAsync(ManagerRow row) => row.UpdateVisibility == Visibility.Visible ? SetUpAsync(row, true) : Task.CompletedTask;

    private async Task SetUpAsync(ManagerRow row, bool update)
    {
        if (Busy || Detecting || inventoryChecking) return;
        var noun = update ? "update" : "setup";
        CancelSearch();
        Recovering = true; row.Busy = true;
        foreach (var manager in Managers) manager.CanRecover = false;
        foreach (var package in Packages) package.CanInstall = false;
        RecoveryMessage = row.Progress = L.Format("install.checking_2", ("name", row.Name)); RecoveryDetail = "";
        log.Write(ActivityLevel.Info, ActivityArea.Managers, update ? $"{row.Name} update started" : $"{row.Name} setup started", update && row.Status is { } started ? $"{started.Version} → {started.AvailableVersion}" : null);
        try
        {
            var progress = new Progress<string>(message => { if (Recovering) RecoveryMessage = row.Progress = message; });
            var result = update ? await recovery.UpdateAsync(row.Definition.Kind, progress, lifetime.Token) : await recovery.RecoverAsync(row.Definition.Kind, progress, lifetime.Token);
            // Whether a newer release still exists is asked again: an update that worked clears it, one that did not leaves the button where it was.
            row.Update(await updateCheck.WithAvailableAsync(result.Status, lifetime.Token));
            RecoveryDetail = result.Status.Detail + (result.LogDirectory is null ? "" : L.Get("install.details_and_backups") + result.LogDirectory);
            if (result.Success)
            {
                service.ClearSearchCache();
                SetInventory(await service.GetInstalledAsync(Managers.Where(x => x.Status is not null).Select(x => x.Status!).ToArray(), lifetime.Token));
                UpdateErrors();
            }
            RecoveryMessage = result.Message;
            // A failed attempt that changed nothing (declined, restricted, offline) is a warning; one that changed things and failed is an error.
            if (result.Success) log.Write(ActivityLevel.Success, ActivityArea.Managers, update ? result.Message : result.Changed ? $"{row.Name} setup finished" : $"{row.Name} checked, no changes needed", result.LogDirectory is null ? null : "Backups and details: " + result.LogDirectory);
            else log.Write(result.Changed ? ActivityLevel.Error : ActivityLevel.Warning, ActivityArea.Managers, $"{row.Name} {noun} failed", result.Message + "\n" + result.Status.Detail + (result.LogDirectory is null ? "" : "\nBackups and details: " + result.LogDirectory));
        }
        catch (OperationCanceledException) { RecoveryMessage = update ? L.Get("install.the_update_was_interrupted_check_the") : L.Get("install.setup_was_interrupted_check_the_manager"); log.Write(ActivityLevel.Warning, ActivityArea.Managers, $"{row.Name} {noun} was interrupted", "Check the manager before retrying."); }
        catch (Exception ex) { RecoveryMessage = update ? L.Get("install.the_update_could_not_be_completed") : L.Get("install.setup_could_not_be_completed"); RecoveryDetail = ex.Message; log.Write(ActivityLevel.Error, ActivityArea.Managers, $"{row.Name} {noun} failed", ex.ToString()); }
        finally
        {
            Recovering = false; row.Busy = false; row.Progress = "";
            foreach (var manager in Managers) manager.CanRecover = true;
            foreach (var package in Packages) UpdateInstalledState(package);
        }
    }

    public async Task SearchAsync(string query, SearchScope scope, bool debounce = true)
    {
        if (lifetime.IsCancellationRequested) return;
        var generation = ++searchGeneration;
        searchCancellation?.Cancel();
        searchCancellation?.Dispose();
        var search = searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = search.Token;
        query = query.Trim();
        // With nothing typed the page shows its curated list instead of an empty screen; it goes away the moment a search starts.
        if (query.Length == 0) { sourceErrors = ""; UpdateErrors(); SourceStatus = ""; SourceBusy = false; Searching = false; ShowStarter(); return; }
        IsStarter = false;
        Packages.Reset([]); Changed(nameof(EmptyVisibility)); Changed(nameof(ResultsVisibility)); Changed(nameof(SearchLoading)); sourceErrors = ""; UpdateErrors();
        SelectionChangedAll();
        SourceStatus = ""; SourceBusy = false;
        if (query.Length < 2)
        {
            Searching = false; Invite();
            EmptyDetail = L.Get("install.type_at_least_2_characters");
            return;
        }
        Searching = true; SearchSummary = L.Format("install.searching_for", ("query", query)); EmptyDetail = L.Get("install.checking_available_sources_you_can_keep");
        try
        {
            if (debounce) await Task.Delay(200, token);
            if (Detecting) { Trouble(L.Get("install.package_managers_are_still_being_checked")); EmptyDetail = L.Get("install.try_your_search_again_in_a_moment"); return; }
            var available = Managers.Where(x => x.Status?.Health == ManagerHealth.Ready && scope.Includes(x.Definition.Kind)).Select(x => x.Status!).ToArray();
            if (available.Length == 0) { Trouble(L.Get("install.no_available_sources")); EmptyDetail = L.Get("install.set_up_the_selected_package_manager_on"); return; }
            // WinGet's own catalog answers from disk in milliseconds; the Microsoft Store (asked through WinGet) takes a second or two and joins the list when it arrives.
            var sources = new List<(ManagerKind, Task<SearchResult>)>();
            var named = new List<(string Name, Task<SearchResult> Work)>();
            void Add(string name, ManagerKind kind, Task<SearchResult> work) { sources.Add((kind, work)); named.Add((name, work)); }
            foreach (var status in available)
            {
                var kind = status.Definition.Kind;
                if (kind != ManagerKind.Winget) { Add(SourceName(kind), kind, service.SearchAsync(status, query, token)); continue; }
                if (scope.IncludesWinget()) Add(SourceName(kind), kind, service.SearchAsync(status, query, token));
                if (scope.IncludesStore()) Add(StoreName, kind, service.SearchStoreAsync(status, query, token));
            }
            var logged = new HashSet<string>();
            var waitedFor = new List<string>();
            var shown = 0;
            // One ranked list for everything that answers together. A source that is slow enough to miss it is announced, not slipped in.
            await foreach (var snapshot in PackageSearchSession.StreamAsync(sources, query, PackageSearchSession.DefaultSettle, token: token))
            {
                if (generation != searchGeneration) return;
                // Searches themselves are routine; only a source failing is worth a line.
                foreach (var failed in snapshot.Answered.Where(x => x.Error is not null && logged.Add(NameOf(x))))
                    log.Write(ActivityLevel.Warning, ActivityArea.Search, $"{NameOf(failed)} search failed", failed.Error!);
                var existing = Packages.ToDictionary(x => x.Package.Key);
                var rows = new List<PackageRow>(snapshot.Packages.Count);
                foreach (var package in snapshot.Packages)
                {
                    var row = existing.GetValueOrDefault(package.Key) ?? NewRow(package);
                    row.Compact = compactResults;
                    UpdateInstalledState(row);
                    rows.Add(row);
                }
                Packages.Reset(rows);
                SelectionChangedAll();
                sourceErrors = string.Join("\n", snapshot.Answered.Where(x => x.Error is not null).Select(x => $"{NameOf(x)}: {x.Error}"));
                UpdateErrors();
                if (!snapshot.Complete)
                {
                    var waiting = named.Where(x => !x.Work.IsCompleted).Select(x => x.Name).Distinct().ToList();
                    waitedFor = waiting.Count > 0 ? waiting : [.. snapshot.Waiting.Select(SourceName)];
                    SourceStatus = L.Format("install.still_searching", ("join", Join(waitedFor))); SourceBusy = true;
                }
                else
                {
                    SourceBusy = false;
                    // Results that arrive after the list was shown are said out loud, so nobody misses them.
                    var added = snapshot.Packages.Count - shown;
                    SourceStatus = waitedFor.Count > 0 && added > 0 ? L.Plural("install.answered_more_results_were_added", added, ("join", Join(waitedFor))) : "";
                }
                shown = snapshot.Packages.Count;
                Changed(nameof(ResultsVisibility)); Changed(nameof(SearchLoading));
            }
            SearchSummary = Packages.Count == 0 ? Errors.Length > 0 ? L.Get("install.search_could_not_be_completed") : L.Format("install.no_results_for", ("query", query)) : "";
            if (Packages.Count == 0 && Errors.Length > 0) Trouble(SearchSummary);
            EmptyDetail = Errors.Length > 0 ? L.Get("install.open_logs_for_details_then_try_again")
                : available.Any(x => x.Definition.Kind == ManagerKind.Scoop) ? L.Get("install.try_a_different_name_or_source_scoop_only")
                : L.Get("install.try_a_different_name_or_source");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (generation == searchGeneration) { log.Write(ActivityLevel.Error, ActivityArea.Search, "Search failed unexpectedly", ex.ToString()); sourceErrors = ex.Message; UpdateErrors(); SearchSummary = L.Get("install.search_needs_attention"); EmptyDetail = L.Get("install.check_the_details_above_and_try_again"); } }
        finally { if (generation == searchGeneration) { Searching = false; Changed(nameof(EmptyVisibility)); Changed(nameof(ResultsVisibility)); Changed(nameof(SearchLoading)); } }
    }

    private const string StoreName = "Microsoft Store";
    private static string NameOf(SearchResult result) => result.Label ?? SourceName(result.Manager);

    /// <summary>The curated list: the same rows, installed badge, queue and ticks as a search result, with no network and no search.</summary>
    private void ShowStarter()
    {
        IsStarter = true;
        Invite(); EmptyDetail = L.Get("install.enter_a_name_or_package_id");
        var existing = Packages.ToDictionary(x => x.Package.Key);
        var rows = new List<PackageRow>();
        foreach (var package in StarterCatalog.Packages(null))
        {
            var row = existing.GetValueOrDefault(package.Key) ?? NewRow(package);
            row.Compact = compactResults;
            UpdateInstalledState(row);
            rows.Add(row);
        }
        Packages.Reset(rows);
        SelectionChangedAll();
        Changed(nameof(EmptyVisibility)); Changed(nameof(ResultsVisibility)); Changed(nameof(SearchLoading));
    }

    private bool isStarter;
    /// <summary>Nothing is searched: the list shows the curated essentials.</summary>
    public bool IsStarter { get => isStarter; private set => Set(ref isStarter, value); }
    private PackageRow NewRow(Package package)
    {
        var row = new PackageRow(package) { IsSelected = selection.Contains(package.Key) };
        row.SelectionChanged = OnRowSelection;
        return row;
    }

    private readonly InstallSelection selection = new();
    private void OnRowSelection(PackageRow row)
    {
        selection.Set(row.Package, row.IsSelected);
        SelectionChangedAll();
    }

    public int SelectedCount => selection.Count;
    /// <summary>Ticked apps the list is not showing (an earlier search, another category).</summary>
    public int HiddenSelectedCount => selection.Hidden(Packages.Select(x => x.Package.Key));
    public bool CanSelect => Packages.Any(x => x.CanSelect);
    /// <summary>All, some or none of what can be ticked is ticked (null is "some").</summary>
    public bool? AllSelected
    {
        get
        {
            var selectable = Packages.Where(x => x.CanSelect).ToArray();
            return InstallSelection.TickState(selectable.Length, selectable.Count(x => x.IsSelected));
        }
    }
    public bool CanInstallSelected => CanQueue && InstallableSelection().Count > 0;

    private void SelectionChangedAll()
    { foreach (var name in new[] { nameof(SelectedCount), nameof(HiddenSelectedCount), nameof(CanSelect), nameof(AllSelected), nameof(CanInstallSelected) }) Changed(name); }

    public void SelectAll(bool select)
    {
        foreach (var row in Packages.Where(x => x.CanSelect).ToArray()) row.IsSelected = select;
    }

    public void ClearSelection()
    {
        selection.Clear();
        foreach (var row in Packages) row.IsSelected = false;
        SelectionChangedAll();
    }

    /// <summary>What "Install selected" would queue: ticked apps that are not installed and not already waiting or running.</summary>
    public IReadOnlyList<Package> InstallableSelection() =>
        selection.Installable(x => inventory.Find(x) is not null || queue.Find(x.Manager, x.Id)?.State is QueueItemState.Waiting or QueueItemState.Running);

    /// <summary>Queues every ticked app that can be installed, in the order they were ticked, and clears the ticks.</summary>
    public int InstallSelected()
    {
        if (!CanQueue) return 0;
        var packages = InstallableSelection();
        if (packages.Count == 0) return 0;
        queue.Enqueue([.. packages.Select(PackageOperation.Install)]);
        ClearSelection();
        return packages.Count;
    }

    private static string SourceName(ManagerKind kind) => ManagerDefinition.All.Single(m => m.Kind == kind).Name;
    private static string Join(IReadOnlyList<string> names) => names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    public void CancelSearch()
    {
        ++searchGeneration; searchCancellation?.Cancel(); Searching = false; SourceBusy = false; SourceStatus = "";
        SearchSummary = L.Get("install.search_cancelled"); EmptyDetail = L.Get("install.edit_your_search_or_press_enter_to_try");
    }

    public void QueueInstall(PackageRow row)
    {
        if (!row.CanInstall || !CanQueue) return;
        queue.Enqueue([PackageOperation.Install(row.Package)]);
    }

    private void UpdateInstalledState(PackageRow row)
    {
        row.SetInstalled(inventory.Find(row.Package));
        var entry = queue.Find(row.Package.Manager, row.Package.Id);
        var pending = entry?.State is QueueItemState.Waiting or QueueItemState.Running;
        var completedInstall = entry is { State: QueueItemState.Finished, Operation.Kind: PackageOperationKind.Install, Result.Outcome: ActionOutcome.Completed or ActionOutcome.RestartRequired };
        var installed = row.Installed is not null || completedInstall && queue.HasWork;
        row.CanInstall = CanQueue && !installed && !pending;
        // Something already installed or on its way is no longer a thing to tick.
        if ((installed || pending) && row.IsSelected) row.IsSelected = false;
        row.Action = pending ? entry!.State == QueueItemState.Waiting ? L.Get("install.queued") : L.Get("install.working")
            : installed ? L.Get("install.installed") : inventoryChecking ? L.Get("install.checking")
            : entry is { State: QueueItemState.Finished, Result.Outcome: ActionOutcome.Failed or ActionOutcome.Unverified } ? L.Get("common.retry") : L.Get("common.install");
    }

    /// <summary>A ticked app that turned out to be installed (an earlier search, a hidden category) leaves the selection too.</summary>
    private void PruneSelection()
    {
        selection.Prune(x => inventory.Find(x) is not null);
        SelectionChangedAll();
    }

    private void SetInventory(InstalledInventory value)
    {
        inventory = value;
        PruneSelection();
        inventoryErrors = string.Join("\n", value.Errors);
        if (value.Errors.Any()) log.Write(ActivityLevel.Warning, ActivityArea.Managers, "Installed apps could not be fully checked", inventoryErrors);
    }

    private void UpdateErrors() => Errors = string.Join("\n", new[] { sourceErrors, inventoryErrors }.Where(x => x.Length > 0));


    public void Dispose()
    {
        queue.StateChanged -= QueueChanged; lifetime.Cancel();
        // Taken out of the field first, so a search or a stop that arrives while this runs never reaches a source that is being disposed.
        var search = Interlocked.Exchange(ref searchCancellation, null);
        try { search?.Cancel(); } catch (ObjectDisposedException) { }
        search?.Dispose(); updateCheck.Dispose();
    }
}
