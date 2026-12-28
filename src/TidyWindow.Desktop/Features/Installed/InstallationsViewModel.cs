using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed class InstalledRow(ManagedPackage package) : ObservableState
{
    public ManagedPackage Package { get; private set; } = package;
    public string Name => Package.Name;
    // Registry programs and Store apps have no package name to show; their WinGet id is a registry path.
    public string Detail => Package.Origin == AppOrigin.Package ? $"{Package.ManagerName}{(Package.Global ? " · all users" : "")} · {Package.Id}" : Source;
    public string Id => Package.Id;
    /// <summary>Set once the row's picture and publisher were asked for, so scrolling past it again asks for nothing.</summary>
    internal bool DetailsRequested;
    internal bool PublisherRequested;
    /// <summary>Shown from the saved list while the real one is still being read: it can be looked at, not acted on.</summary>
    internal bool FromSnapshot;

    private ImageSource? icon;
    public ImageSource? Icon => icon;
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    /// <summary>Shown while the real icon loads, and kept when the app has none: what kind of app it is.</summary>
    public string Glyph => Package.Origin switch { AppOrigin.StoreApp => "", AppOrigin.WindowsProgram or AppOrigin.Portable => AppIcon.DefaultGlyph, _ => "" };
    public IconQuery IconQuery => InstalledHints.IconFor(Package);

    private FoundPublisher publisher = FoundPublisher.None;
    public string Publisher => publisher.Name;
    public void SetPublisher(FoundPublisher found)
    {
        if (found == publisher) return;
        publisher = found;
        search = null;
        foreach (var name in new[] { nameof(Publisher), nameof(Subtitle), nameof(CompactDetail) }) Changed(name);
    }
    private SmartSearch.Prepared? search;
    /// <summary>What the search box looks in, split into words once per row (and again when the publisher turns up) instead of once per keystroke. The name counts most.</summary>
    internal SmartSearch.Prepared Search => search ??= new([new(Name, 4), new(Publisher, 2), new(Package.Id, 1.5), new(Package.ManagerName, 0.6), new(Source, 0.4)]);
    /// <summary>The line under the name: who made it, then what the package manager calls it. Windows programs and Store apps have no package name worth showing.</summary>
    public string Subtitle => (Publisher.Length > 0, Package.Origin == AppOrigin.Package) switch
    {
        (true, true) => $"{Publisher} · {Id}",
        (true, false) => Publisher,
        (false, true) => Id,
        _ => Source
    };

    public string Source => Package.Origin switch
    {
        AppOrigin.WindowsProgram => L.Get("installed.installed_on_this_pc"),
        AppOrigin.StoreApp => L.Get("installed.microsoft_store_app"),
        AppOrigin.Portable => LauncherGames.UpdatedBy(Package.Id) is { } launcher ? L.Format("installed.game", ("launcher", launcher)) : L.Get("installed.portable_app"),
        _ => Package.ManagerName + (Package.Global ? L.Get("installed.all_users") : "")
    };
    public string Version => Package.Version.Length == 0 ? L.Get("installed.unknown_version") : Package.Version;
    /// <summary>The latest read registered no size, so the app's folder is measured.</summary>
    internal bool NeedsSize { get; private set; } = package.SizeKb == 0;
    internal void SetMeasuredSize(long kb)
    {
        Update(Package with { SizeKb = kb }, FromSnapshot);
        NeedsSize = true;
    }
    private InstalledSort sort;
    /// <summary>The order the list is in, which decides what the size column tells.</summary>
    internal InstalledSort Sort { get => sort; set { if (sort == value) return; sort = value; Changed(nameof(Footprint)); Changed(nameof(CompactDetail)); } }
    /// <summary>How big the app is, or when it was installed (see <see cref="InstalledViews.Footprint"/>).</summary>
    public string Footprint => InstalledViews.Footprint(Package, sort);
    /// <summary>Who updates the app and to what: the tooltip of the Update button, and the one place the update path is spelled out (see <see cref="InstalledViews.UpdatePath"/>).</summary>
    public string UpdateDetail => InstalledViews.UpdatePath(Package);
    /// <summary>What the "more" menu offers when the app has no package-manager update of its own: its updater, its store page, website, folder.</summary>
    public IReadOnlyList<RowAction> Actions => InstalledViews.Menu(Package);
    public Visibility MoreVisibility => Actions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The empty slot a row without a "more" button keeps, so the buttons line up.</summary>
    public Visibility NoMoreVisibility => Actions.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    public string MoreName => L.Format("installed.more_actions_for", ("name", Name));
    /// <summary>A portable app has no uninstaller to run, so it gets its folder instead of an Uninstall button.</summary>
    public Visibility UninstallVisibility => Package.Origin == AppOrigin.Portable ? Visibility.Collapsed : Visibility.Visible;
    public Visibility FolderVisibility => Package.Origin == AppOrigin.Portable && Package.InstallLocation is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    public string FolderName => L.Format("installed.open_the_folder_of", ("name", Name));
    /// <summary>What the queue last did with this app (see <see cref="InstalledViews.MarkOf"/>).</summary>
    public QueueMark Mark { get; private set; }
    /// <summary>The queue entry the mark comes from, so a click on the status can open it in the Queue.</summary>
    internal Guid? QueueEntryId { get; private set; }
    private string QueueStatus => InstalledViews.StatusText(Mark);
    /// <summary>The Available column names a version to update to (not "Pinned", "Updates itself", "Pre-release", "Update in app", "Needs attention" or a queue state), so the page can make it stand out.</summary>
    public bool HasUpdate => Mark == QueueMark.None && Package.HasUpdateInfo;
    public Visibility AvailableAccentVisibility => HasUpdate && AvailableVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AvailableMutedVisibility => !HasUpdate && AvailableVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    public string Available => Mark != QueueMark.None ? QueueStatus : InstalledViews.AvailableStatus(Package);
    /// <summary>Why the Available column says what it does (who updates the app): the tooltip of the column. Null while a queue state is shown.</summary>
    public string? AvailableTip => Mark != QueueMark.None ? null : InstalledViews.AvailableTooltip(Package);
    /// <summary>The one line of a narrow window. In an order by size or date it starts with what the list is ordered by, which has no column there.</summary>
    public string CompactDetail => $"{(sort is InstalledSort.Size or InstalledSort.Installed && Footprint.Length > 0 ? Footprint + " · " : "")}{(Publisher.Length > 0 ? Publisher + " · " : "")}{Source} · {Version}" + (Mark != QueueMark.None ? $" · {QueueStatus}" : Package.Held ? L.Get("installed.pinned_2") : Package.AvailableVersion is { } latest ? $" → {latest}" : Package.HasStoreUpdate ? $" → {Package.StoreVersion}" : Package.HasExternalUpdate ? $" → {Package.ExternalVersion}" : (Package.Note.Length > 0 ? Package.Note : SelfManagedEnvironments.Find(Package)?.Note ?? "") is { Length: > 0 } note ? $" · {note}" : "");
    /// <summary>The last queued action on this app failed. The list shows a red segment that opens the Logs instead of plain text.</summary>
    public bool Failed => Mark == QueueMark.Failed;
    public Visibility FailedVisibility => Failed && !Compact ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The status is a button that opens the queue entry behind it (waiting, running, to be checked, or waiting for a restart).</summary>
    public Visibility QueueLinkVisibility => InstalledViews.LinksToQueue(Mark) && Mark != QueueMark.Working && !Compact ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>A running action has its own animated pill, which opens the queue entry like the others.</summary>
    public Visibility WorkingVisibility => Mark == QueueMark.Working && !Compact ? Visibility.Visible : Visibility.Collapsed;
    public string QueueLinkName => L.Format("installed.open_in_the_queue", ("queueStatus", QueueStatus), ("name", Name));
    public Visibility AvailableVisibility => Failed || InstalledViews.LinksToQueue(Mark) || Compact ? Visibility.Collapsed : Visibility.Visible;
    public bool CanUpdate => CanAct && Package.CanQueueUpdate && !UseStoreLink && !InstalledViews.BlocksUpdate(Mark);
    public bool CanUninstall => CanAct && Package.Origin != AppOrigin.Portable;
    /// <summary>The update is a Store one TidyWindow cannot install itself (no Store product id), or the last try to install it failed: the Microsoft Store is where to update it.</summary>
    private bool UseStoreLink => Package.AvailableVersion is null && Package.HasStoreUpdate && (!Package.CanUpdateFromStore || storeFailed);
    private bool storeFailed;
    /// <param name="readSince">The entry finished before the latest full read began, so that read, not the queue, says how the app is now.</param>
    public void SetQueueEntry(QueueEntry? entry, bool readSince)
    {
        var mark = InstalledViews.MarkOf(entry, readSince);
        QueueEntryId = mark == QueueMark.None ? null : entry?.Id;
        var failedNow = entry is { State: QueueItemState.Finished, Result.Outcome: ActionOutcome.Failed } && Package.CanUpdateFromStore;
        if (failedNow != storeFailed)
        {
            storeFailed = failedNow;
            Changed(nameof(StoreVisibility)); Changed(nameof(UpdateVisibility)); Changed(nameof(CanUpdate));
        }
        if (mark == Mark) return;
        Mark = mark;
        foreach (var name in new[] { nameof(Available), nameof(AvailableTip), nameof(CompactDetail), nameof(HasUpdate), nameof(AvailableAccentVisibility), nameof(AvailableMutedVisibility), nameof(AvailableVisibility), nameof(Failed), nameof(FailedVisibility), nameof(QueueLinkVisibility), nameof(WorkingVisibility), nameof(QueueLinkName), nameof(CanUpdate) }) Changed(name);
    }
    // What the queue knew this app as before its id changed (an update moves a Store app from its MSIX id to its Store product id): its entry is still found.
    private readonly List<string> pastKeys = [];
    /// <summary>The keys the queue may know this app by: the current one first.</summary>
    internal IEnumerable<string> QueueKeys => [PackageOperation.Resource(Package.Manager, Package.Id, Package.Global), .. pastKeys];

    // Everything the page shows that is worked out from the package: compared before and after an update, so only what really changed is announced.
    private static readonly (string Name, Func<InstalledRow, object?> Read)[] Derived =
    [
        (nameof(Name), x => x.Name), (nameof(Detail), x => x.Detail), (nameof(Id), x => x.Id), (nameof(Glyph), x => x.Glyph), (nameof(Subtitle), x => x.Subtitle), (nameof(Source), x => x.Source),
        // The website a package's manifest names arrives after the list (see BackfillWebsitesAsync) and changes the "more" menu's Open website item.
        ("UpdateUrl", x => x.Package.UpdateUrl),
        (nameof(Version), x => x.Version), (nameof(Footprint), x => x.Footprint),
        // What the "more" menu offers is worked out from the offered version, its source and the person's choices, which can change without anything else on the row changing.
        ("Menu", x => (UpdateChoices.Offered(x.Package), x.Package.Release, x.Package.NoteKind)), (nameof(UpdateDetail), x => x.UpdateDetail), (nameof(MoreVisibility), x => x.MoreVisibility), (nameof(NoMoreVisibility), x => x.NoMoreVisibility), (nameof(MoreName), x => x.MoreName),
        (nameof(UninstallVisibility), x => x.UninstallVisibility), (nameof(FolderVisibility), x => x.FolderVisibility), (nameof(FolderName), x => x.FolderName),
        (nameof(Available), x => x.Available), (nameof(AvailableTip), x => x.AvailableTip), (nameof(CompactDetail), x => x.CompactDetail), (nameof(HasUpdate), x => x.HasUpdate),
        (nameof(AvailableAccentVisibility), x => x.AvailableAccentVisibility), (nameof(AvailableMutedVisibility), x => x.AvailableMutedVisibility),
        (nameof(CanUpdate), x => x.CanUpdate), (nameof(CanUninstall), x => x.CanUninstall), (nameof(StoreVisibility), x => x.StoreVisibility), (nameof(ReleaseVisibility), x => x.ReleaseVisibility),
        (nameof(ReleaseName), x => x.ReleaseName), (nameof(ReleaseLink), x => x.ReleaseLink), (nameof(StoreName), x => x.StoreName), (nameof(StoreLink), x => x.StoreLink),
        (nameof(UpdateName), x => x.UpdateName), (nameof(UninstallName), x => x.UninstallName), (nameof(UpdateVisibility), x => x.UpdateVisibility)
    ];

    /// <summary>
    /// Puts a newer read of the same app on this row. The row keeps its picture, publisher, tick and place, so the list control has nothing to rebuild; only the properties whose value
    /// really changed are announced.
    /// </summary>
    /// <param name="fromSnapshot">True while the package is still the saved one from the last run.</param>
    /// <returns>True when anything the row shows changed.</returns>
    internal bool Update(ManagedPackage next, bool fromSnapshot = false)
    {
        var settled = FromSnapshot != fromSnapshot;
        FromSnapshot = fromSnapshot;
        if (ReferenceEquals(next, Package)) return settled;
        // A read knows no size for some apps: the measured one stays on show until it is measured again.
        NeedsSize = next.SizeKb == 0;
        if (NeedsSize && Package.SizeKb > 0) next = next with { SizeKb = Package.SizeKb };
        var before = new object?[Derived.Length];
        for (var i = 0; i < Derived.Length; i++) before[i] = Derived[i].Read(this);
        var identity = (Package.Manager, Package.Id, Package.Name, Package.Global, Package.Source);
        var oldKey = PackageOperation.Resource(Package.Manager, Package.Id, Package.Global);
        if (!oldKey.Equals(PackageOperation.Resource(next.Manager, next.Id, next.Global), StringComparison.OrdinalIgnoreCase) && !pastKeys.Contains(oldKey)) pastKeys.Add(oldKey);
        Package = next;
        // The words the search looks in are the name, the id, the manager and the source: only a change of those costs the row its prepared search.
        if ((next.Manager, next.Id, next.Name, next.Global, next.Source) != identity) search = null;
        var changed = false;
        for (var i = 0; i < Derived.Length; i++)
        {
            if (Equals(before[i], Derived[i].Read(this))) continue;
            Changed(Derived[i].Name); changed = true;
        }
        if (changed) Changed(nameof(Actions));
        return changed || settled;
    }
    private bool isSelected;
    public bool IsSelected { get => isSelected; set => Set(ref isSelected, value); }
    public Visibility StoreVisibility => UseStoreLink ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>A newer release the vendor announces (a GitHub release) that nothing here installs: the row offers its release page, in the place of Open in Store.</summary>
    public Visibility ReleaseVisibility => Package.ExternalLink is not null && !UseStoreLink && !Package.CanQueueUpdate ? Visibility.Visible : Visibility.Collapsed;
    public string ReleaseName => L.Format("installed.open_the_release_page_of", ("name", Name), ("externalVersion", Package.ExternalVersion));
    public string? ReleaseLink => Package.ExternalLink;
    public string StoreName => L.Format("installed.open_in_the_microsoft_store", ("name", Name));
    /// <summary>Where the Store can update this app: its own page by product id when the Store catalog gave one, else by the family name (a Store app's id carries it), else a search for its name.</summary>
    public string StoreLink => InstalledViews.StoreLink(Package, Name);
    public string UpdateName => L.Format("installed.update_using", ("name", Name), ("managerName", Package.CanUpdateFromRelease ? Package.Release!.SourceName : Package.ManagerName));
    public string UninstallName => Package.Origin == AppOrigin.Package ? L.Format("installed.uninstall_using", ("name", Name), ("managerName", Package.ManagerName)) : L.Format("installed.uninstall", ("name", Name));
    public Visibility UpdateVisibility => Package.CanQueueUpdate && !UseStoreLink ? Visibility.Visible : Visibility.Collapsed;
    private bool canAct;
    public bool CanAct { get => canAct; set { if (Set(ref canAct, value)) { Changed(nameof(CanUpdate)); Changed(nameof(CanUninstall)); } } }
    private bool compact;
    public bool Compact { get => compact; set { if (Set(ref compact, value)) { Changed(nameof(MetadataWidth)); Changed(nameof(FootprintWidth)); Changed(nameof(NameWidth)); Changed(nameof(ColumnGap)); Changed(nameof(WideVisibility)); Changed(nameof(CompactVisibility)); Changed(nameof(FailedVisibility)); Changed(nameof(QueueLinkVisibility)); Changed(nameof(WorkingVisibility)); Changed(nameof(AvailableVisibility)); Changed(nameof(AvailableAccentVisibility)); Changed(nameof(AvailableMutedVisibility)); } } }
    public GridLength NameWidth => new(Compact ? 1 : 2.5, GridUnitType.Star);
    /// <summary>The size column is as wide as its longest figure, and gone in a narrow window.</summary>
    internal static GridLength FootprintColumn(bool compact) => new(compact ? 0 : 76);
    public GridLength FootprintWidth => FootprintColumn(Compact);
    public GridLength MetadataWidth => Compact ? new(0) : new(1, GridUnitType.Star);
    public double ColumnGap => Compact ? 4 : 16;
    public Visibility WideVisibility => Compact ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CompactVisibility => Compact ? Visibility.Visible : Visibility.Collapsed;
    public override string ToString() => $"{Name}. {Version}. {Detail}. {UpdateDetail}";
}

public sealed class InstallationsViewModel : ObservableState, IDisposable
{
    private readonly InstallationService service;
    private readonly WorkspaceViewModel workspace;
    private readonly ActivityLog log;
    private readonly OperationQueueViewModel queue;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<ManagerKind, ManagedInventory> inventories = [];
    private readonly List<InstalledRow> all = [];
    private string query = "";
    private InstalledFilterMode mode;
    private bool updatesOnly => mode == InstalledFilterMode.Updates;
    private bool compact;
    private bool refreshing;

    private bool loaded;
    public BulkObservableCollection<InstalledRow> Rows { get; } = [];
    public Visibility TableHeaderVisibility => !compact && Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The header row itself, with the select-all tick, stays on a narrow window; only its column names (<see cref="TableHeaderVisibility"/>) go.</summary>
    public Visibility ListHeaderVisibility => Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool NeedsRefresh { get; set; } = true;
    /// <summary>The first read, with nothing to show yet: this is the only time the page is covered and its buttons are off.</summary>
    public bool Refreshing { get => refreshing; private set { Set(ref refreshing, value); NotifyState(); } }
    private bool updating;
    /// <summary>A later read, with the list already on screen. The list stays usable, so apps can still be queued while it catches up.</summary>
    public bool Updating { get => updating; private set { Set(ref updating, value); NotifyState(); } }
    private bool refreshAgain;

    // Reading what is installed changes nothing, so it does not wait for the queue: the list can be refreshed while updates are still running.
    public bool CanRefresh => !Refreshing && !Updating && workspace.CanReadInstalled;
    // Finished queue entries a full read began after: that read saw their result, so their rows say what it found instead of what the queue did.
    private HashSet<Guid> readSince = [];
    /// <summary>The header's way to the Queue: its count while work is waiting or running, else a plain link while the queue still lists what finished.</summary>
    public string QueueLabel => queue.HasWork ? queue.Label : L.Get("installed.view_queue");
    public Visibility QueueVisibility => queue.Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    // A read was asked for while the package managers were still being checked (or busy): it starts by itself as soon as they are free.
    private bool waiting;
    /// <summary>Covers the page only while there is nothing at all to show, whether the read is running or only waiting for its turn. With apps on screen (even the saved ones) progress is the status pill's.</summary>
    public bool ShowLoading => (Refreshing || waiting) && all.Count == 0;
    public string ProgressText => Refreshing ? L.Get("installed.checking_installed_apps_and_updates") : L.Get("installed.waiting_for_your_package_managers");
    public Visibility ProgressVisibility => ShowLoading ? Visibility.Visible : Visibility.Collapsed;

    // ---- The status pill: what the read is doing now, and how it ended ----
    /// <summary>The list is on screen and still being read or waiting for its turn: the pill floats over it instead of the page being covered or pushed down.</summary>
    public bool StatusPillActive => !ShowLoading && (all.Count > 0 || loaded) && (Updating || waiting);
    public string StatusPillText => waiting ? L.Get("installed.preparing_package_managers") : !fullReported ? L.Get("installed.checking_installed_apps") : updatesReported ? L.Get("installed.checking_live_feeds") : L.Get("installed.checking_for_updates");
    private string statusPillCompletion = "";
    /// <summary>How the last full read ended, for the pill to show for a moment: empty when it did not end cleanly (an error or a cancelled read), so "up to date" is never claimed then.</summary>
    public string StatusPillCompletion { get => statusPillCompletion; private set => Set(ref statusPillCompletion, value); }
    private bool statusPillHasUpdates;
    public bool StatusPillHasUpdates { get => statusPillHasUpdates; private set => Set(ref statusPillHasUpdates, value); }
    private int statusPillGeneration;
    /// <summary>Counts the reads that ended with an answer for the pill, so two identical answers in a row are still two events.</summary>
    public int StatusPillGeneration { get => statusPillGeneration; private set => Set(ref statusPillGeneration, value); }
    // Some manager has told what is installed, beyond what the PC itself reports: from then on the wait is for the update check.
    private bool fullReported;
    // Some manager has told the updates it can know at once; the live feeds are still being asked, and the pill says so.
    private bool updatesReported;
    private void Complete(bool clean)
    {
        var updates = clean ? all.Count(x => x.Package.HasUpdateInfo) : 0;
        StatusPillHasUpdates = updates > 0;
        StatusPillCompletion = !clean ? "" : updates == 0 ? L.Get("installed.everything_is_up_to_date") : L.Plural("installed.updates_available", updates);
        if (clean) StatusPillGeneration++;
    }
    public Visibility EmptyVisibility => Rows.Count == 0 && !ShowLoading ? Visibility.Visible : Visibility.Collapsed;
    public EmptyScene Scene => query.Length > 0 ? EmptyScene.Search : Errors.Length > 0 ? EmptyScene.Trouble : updatesOnly ? EmptyScene.Updates : EmptyScene.Shelf;
    public string EmptyTitle => query.Length > 0 ? L.Get("installed.no_matching_apps") : Errors.Length > 0 ? L.Get("installed.the_list_could_not_be_fully_checked") : EmptyTitleForFilter;
    public string EmptyDetail => Errors.Length > 0 ? L.Get("installed.open_logs_for_details_then_refresh_to_try") : query.Length > 0 || mode != InstalledFilterMode.All ? L.Get("installed.change_your_search_or_filter_to_see_more") : L.Get("installed.apps_from_windows_winget_chocolatey_and");
    public string EmptyTitleForFilter => mode switch { InstalledFilterMode.Updates => L.Get("installed.no_available_updates"), InstalledFilterMode.Managed => L.Get("installed.no_managed_apps"), InstalledFilterMode.Other => L.Get("installed.no_other_apps"), InstalledFilterMode.Silenced => L.Get("installed.no_silenced_apps"), _ => L.Get("installed.no_apps_to_manage") };
    private string errors = "";
    public string Errors { get => errors; private set { if (Set(ref errors, value)) { Changed(nameof(ErrorVisibility)); Changed(nameof(Scene)); } } }
    public Visibility ErrorVisibility => Errors.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    private readonly IconService icons;
    private readonly PublisherService publishers;
    private readonly InstalledSnapshot? snapshot;
    private readonly AppSizes sizes;
    private readonly ReleaseFinder releases;
    private readonly LiveReleaseReader web = new();
    /// <summary>What the person decided about updates, shared with the service that applies it.</summary>
    public UpdateChoices Choices => releases.Choices;
    private bool listening;
    private int generation;
    public InstallationsViewModel(InstallationService service, WorkspaceViewModel workspace, ActivityLog log, OperationQueueViewModel queue, IconService? iconService = null, PublisherService? publisherService = null, InstalledSnapshot? snapshot = null, ReleaseFinder? releases = null, AppSizes? sizes = null)
    {
        this.sizes = sizes ?? new();
        this.releases = releases ?? new(new UpdateChoices());
        this.service = service; this.workspace = workspace; this.log = log; this.queue = queue; this.snapshot = snapshot; queue.StateChanged += NotifyState;
        icons = iconService ?? IconService.Shared; publishers = publisherService ?? PublisherService.Shared;
        workspace.PropertyChanged += WorkspaceChanged;
    }
    private void WorkspaceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.Busy) or nameof(WorkspaceViewModel.CanReadInstalled) or nameof(WorkspaceViewModel.CanQueue)) NotifyState();
        // Whatever finished while this page was not being looked at is read the next time it opens.
        if (e.PropertyName == nameof(WorkspaceViewModel.Busy) && !workspace.Busy) NeedsRefresh = true;
        if (waiting && e.PropertyName is nameof(WorkspaceViewModel.CanReadInstalled) or nameof(WorkspaceViewModel.Busy)) _ = ResumeAsync();
    }
    // The managers report "free" a moment before they start checking what is installed, so let that settle before looking again.
    private async Task ResumeAsync()
    {
        await Task.Yield();
        if (waiting && !lifetime.IsCancellationRequested && workspace.CanReadInstalled) await RefreshAsync();
    }
    private void SetWaiting(bool value)
    {
        if (waiting == value) return;
        waiting = value;
        NotifyState();
    }
    private void NotifyState()
    {
        var index = queue.Index();
        var updated = false;
        selecting = true;
        try
        {
            foreach (var row in all)
            {
                // An update can change the id the app is listed by, so its entry is looked for under every id the row has had.
                QueueEntry? entry = null;
                foreach (var key in row.QueueKeys) if (index.TryGetValue(key, out entry)) break;
                row.SetQueueEntry(entry, entry is not null && readSince.Contains(entry.Id));
                // An update that went through shows its new version at once, while the rest of the queue is still running, and no longer offers it.
                if (row.Mark is QueueMark.Updated or QueueMark.UpToDate) updated |= row.Update(InstalledViews.AfterUpdate(row.Package, entry!.Result!.UpdatedPackage), row.FromSnapshot);
                row.CanAct = !Refreshing && !row.FromSnapshot && workspace.CanQueue && entry?.State is not (QueueItemState.Waiting or QueueItemState.Running) && row.Mark != QueueMark.Uninstalled;
                // Only an app that is now queued loses its tick. One that is merely not actionable for a moment (the managers are being checked) keeps it.
                if (entry?.State is QueueItemState.Waiting or QueueItemState.Running) row.IsSelected = false;
            }
        }
        finally { selecting = false; }
        // An app that no longer has an update leaves the Updates list as soon as it is updated; in the other lists it keeps its place.
        if (updated && mode != InstalledFilterMode.All) ApplyFilter(keepPosition: true);
        NotifySelection();
        foreach (var name in new[] { nameof(QueueLabel), nameof(QueueVisibility), nameof(CanRefresh), nameof(ShowLoading), nameof(ProgressVisibility), nameof(StatusPillActive), nameof(StatusPillText), nameof(ProgressText), nameof(EmptyVisibility) }) Changed(name);
        NotifyHeader();
    }
    internal void ApplyLayout(AdaptiveLayout layout) { compact = layout.CompactResults; foreach (var row in all) row.Compact = compact; Changed(nameof(TableHeaderVisibility)); Changed(nameof(FootprintWidth)); }
    public GridLength FootprintWidth => InstalledRow.FootprintColumn(compact);
    /// <summary>The size column tells the day an app was installed while the list is in that order.</summary>
    public string FootprintHeader => L.Get(sort == InstalledSort.Installed ? "installed.installed_on" : "common.size");
    // While true, selection changes are batched: one notification at the end instead of one per row.
    private bool selecting;
    // What is ticked stays ticked while the list is searched or filtered: the person is hunting for the next app to add, not starting over.
    public void Filter(string text, InstalledFilterMode filter) { query = text.Trim(); mode = filter; ApplyFilter(); }

    // ---- The header: how many apps, how many updates, and the one-click "Update all" ----
    /// <summary>Apps with an update TidyWindow can install right now (not pinned, not already queued, and the managers are free to take it).</summary>
    public int UpdatableCount => all.Count(x => x.CanUpdate);
    public bool CanUpdateAll => UpdatableCount > 0 && workspace.CanQueue;
    public string UpdateAllLabel => L.Format("installed.update_all", ("updatableCount", UpdatableCount));
    public Visibility UpdateAllVisibility => UpdatableCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Every app that has an update, including ones the search or filter is hiding: "all" means all.</summary>
    public IReadOnlyList<InstalledRow> AllUpdates => all.Where(x => x.CanUpdate).ToArray();
    /// <summary>The ticked apps that have an update.</summary>
    public IReadOnlyList<InstalledRow> SelectedUpdates => Selected.Where(x => x.CanUpdate).ToArray();
    /// <summary>Queues the updates of <paramref name="rows"/>. Asking about unsigned ones comes first and is the page's to do.</summary>
    public void QueueUpdates(IReadOnlyList<InstalledRow> rows)
    {
        rows = rows.Where(x => x.CanUpdate && !x.Package.NeedsReleaseApproval).ToArray();
        if (rows.Count == 0) return;
        queue.Enqueue(rows.Select(x => PackageOperation.Manage(x.Package, PackageAction.Update)));
        selecting = true;
        try { foreach (var row in rows) row.IsSelected = false; }
        finally { selecting = false; }
        NotifySelection();
    }

    // ---- What the person decides about an app's updates ----
    /// <summary>The person trusts where these unsigned apps come from. Remembered per app and source, so it is asked once.</summary>
    public void Approve(IReadOnlyList<InstalledRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.Package.Release is not { } release) continue;
            Choices.Change(row.Package, x => x with { Approved = release.SourceKey });
            row.Update(row.Package with { Release = release with { NeedsApproval = false } }, row.FromSnapshot);
            log.Write(ActivityLevel.Info, ActivityArea.Install, $"{row.Name}: releases from {release.SourceName} are trusted", "The app is not signed. You said you trust where it comes from; each download is still checked against its published checksum.");
        }
    }
    /// <summary>Leaves out the offered version; a newer one is offered again.</summary>
    public void SkipVersion(InstalledRow row) { if (UpdateChoices.Offered(row.Package) is { } version) Decide(row, x => x with { Skipped = version }); }
    /// <summary>Offers no update of the app until the person says so.</summary>
    public void StopUpdates(InstalledRow row) => Decide(row, x => x with { Ignored = true });
    /// <summary>Takes back a skip or a stop. What the app is offered is not known here any more, so the list is read again (from answers that are still fresh, mostly).</summary>
    public Task ResumeUpdatesAsync(InstalledRow row)
    {
        Choices.Change(row.Package, x => x with { Ignored = false, Skipped = null });
        row.Update(row.Package with { Note = "", NoteKind = PackageNoteKind.None }, row.FromSnapshot);
        Settle();
        return RefreshAsync();
    }
    private void Decide(InstalledRow row, Func<UpdateChoice, UpdateChoice> change)
    {
        Choices.Change(row.Package, change);
        row.Update(Choices.Apply(row.Package), row.FromSnapshot);
        row.IsSelected = false;
        Settle();
    }
    private void Settle() { SortAll(); ApplyFilter(keepPosition: true); NotifyHeader(); }

    /// <summary>Remembers the GitHub repository an app comes from, once it was found and has a release.</summary>
    /// <returns>Whether it was saved, and what to tell the person.</returns>
    public async Task<(bool Saved, string Message)> SetSourceAsync(InstalledRow row, string address, CancellationToken token)
    {
        var text = address.Trim();
        // "owner/repo" alone is enough.
        if ((VendorUpdateCheck.Repository(text) ?? VendorUpdateCheck.Repository("https://github.com/" + text.TrimStart('/'))) is not var (owner, repo)) return (false, L.Get("installed.not_a_github_address"));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            if (await web.LatestTagAsync(owner, repo, timeout.Token) is not { } tag) return (false, L.Format("installed.no_releases_there", ("repository", $"{owner}/{repo}")));
            if (VendorUpdateCheck.VersionOfTag(tag) is null) return (false, L.Format("installed.release_is_not_a_version", ("tag", tag)));
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !token.IsCancellationRequested) { return (false, L.Get("installed.github_could_not_be_reached")); }
        // Trust belongs to one source: naming another starts over.
        Choices.Change(row.Package, x => x with { Repository = $"{owner}/{repo}", Approved = null });
        return (true, "");
    }
    public void RemoveSource(InstalledRow row) => Choices.Change(row.Package, x => x with { Repository = null, Approved = null });

    /// <summary>What the offered version changed, or null when nobody published it.</summary>
    public Task<ReleaseNotes?> FindReleaseNotesAsync(ManagedPackage package, CancellationToken token) => new ReleaseNotesLookup(web).FindAsync(package, token);

    /// <summary>Runs the app's own updater although no newer version is known (the menu's "Check for updates"): an app that keeps itself current may know of one the catalogs do not.</summary>
    public void RunUpdater(InstalledRow row)
    {
        if (!row.CanAct || !row.Package.Updatable || row.Package.Held) return;
        queue.Enqueue([PackageOperation.Manage(row.Package, PackageAction.Update)]);
        row.IsSelected = false;
    }
    private void NotifyHeader()
    { foreach (var name in new[] { nameof(UpdatableCount), nameof(CanUpdateAll), nameof(UpdateAllLabel), nameof(UpdateAllVisibility) }) Changed(name); }
    public void ClearSelection()
    {
        selecting = true;
        try { foreach (var row in all) row.IsSelected = false; }
        finally { selecting = false; }
        NotifySelection();
    }
    private InstalledSort sort;
    /// <summary>The order of the list. A new one starts the list over from its top.</summary>
    public void SortBy(InstalledSort value)
    {
        if (sort == value) return;
        sort = value;
        Changed(nameof(FootprintHeader));
        SortAll();
        ApplyFilter();
    }
    /// <summary>Puts <see cref="all"/> in the order the person chose. Done once per read, not once per keystroke in the search box.</summary>
    private void SortAll()
    {
        foreach (var row in all) row.Sort = sort;
        var sorted = InstalledViews.Sort(all, x => x.Package, sort).ToList();
        all.Clear();
        all.AddRange(sorted);
    }

    /// <param name="keepPosition">The list is being refreshed under the person, not re-filtered by them: change only the rows that differ, so the scroll position stays.</param>
    private void ApplyFilter(bool keepPosition = false)
    {
        // Forgiving search (typos, part of a name, "vsc" for Visual Studio Code), best match first. The page's own order only breaks ties, and without a search it is untouched.
        // Words that mean the same thing are not used here: on a list of app names, "store" must not find everything Microsoft made.
        var candidates = all.Where(x => InstalledViews.Matches(x.Package, mode));
        var shown = SmartSearch.RankPrepared(candidates, query, x => x.Search, related: false).ToArray();
        // A new filter starts the list over (one reset instead of clearing and re-adding every row, which would re-measure on each step).
        // Rows are updated in place, so the same instance is the same row: a row that only changed its text produces no collection change at all.
        if (keepPosition) Rows.Sync(shown); else Rows.Reset(shown);
        foreach (var name in new[] { nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyDetail), nameof(Scene), nameof(TableHeaderVisibility), nameof(ListHeaderVisibility) }) Changed(name);
        NotifySelection();
    }
    public Task RefreshAsync() => RefreshAsync(forceNetwork: false);

    // A forced read asked for while another was running is not lost: the next one asks the live feeds again.
    private bool forceAgain;

    /// <param name="forceNetwork">Asks the Store, Windows Update, the vendors and Chocolatey again even when their last answer is still fresh: the Refresh button. Every other read reuses a fresh answer.</param>
    public async Task RefreshAsync(bool forceNetwork)
    {
        if (lifetime.IsCancellationRequested) return;
        // Something finished while a read was already going, so what that read saw may be out of date: read once more when it ends.
        if (Refreshing || Updating) { if (workspace.CanReadInstalled) { refreshAgain = true; forceAgain |= forceNetwork; } return; }
        if (!CanRefresh)
        {
            SetWaiting(true);
            // The managers are still being checked (the app has only just started): the apps seen last time are shown now instead of a page that says it is waiting.
            await ShowSavedWhileWaitingAsync();
            return;
        }
        SetWaiting(false);
        do { refreshAgain = false; var force = forceNetwork || forceAgain; forceAgain = false; forceNetwork = false; await ReadAsync(force); }
        while (refreshAgain && workspace.CanReadInstalled && !lifetime.IsCancellationRequested);
    }

    private bool loadingSaved;
    private async Task ShowSavedWhileWaitingAsync()
    {
        if (loaded || all.Count > 0 || snapshot is null || loadingSaved) return;
        loadingSaved = true;
        try
        {
            var saved = await Task.Run(snapshot.Load, lifetime.Token);
            // The read may have started, and shown something, while the file was being read.
            if (saved.Count > 0 && !loaded && all.Count == 0 && !Refreshing && !Updating) ShowSaved(saved);
        }
        catch (OperationCanceledException) { }
        finally { loadingSaved = false; }
    }

    private async Task ReadAsync(bool forceNetwork)
    {
        if (lifetime.IsCancellationRequested) return;
        Errors = "";
        Complete(clean: false);
        fullReported = false;
        updatesReported = false;
        var mine = Interlocked.Increment(ref generation);
        // What finished before this read began is in what it reads; what finishes while it runs is not, and keeps its say until the next read.
        // Committed only once the read finishes, so rows do not flash back to stale state while it is still running or if it fails.
        var finishedAtStart = queue.Snapshot.Entries.Where(x => x.State == QueueItemState.Finished).Select(x => x.Id).ToHashSet();
        // Nothing here is cleared before the first answer: the page shows what it already has (the last read, or the saved list from the last run) and
        // changes only what differs, instead of covering everything until every package manager has finished.
        Updating = true;
        try
        {
            var managers = workspace.Managers.Select(x => x.Status).Where(x => x is not null).Cast<ManagerStatus>().ToArray();
            if (!loaded && all.Count > 0 && all.All(x => x.FromSnapshot))
            {
                // Already on screen from the wait for the managers: only the rows of a manager that cannot be read now go.
                var ready = managers.Where(x => x.Health == ManagerHealth.Ready).Select(x => x.Definition.Kind).ToHashSet();
                if (all.Any(x => !ready.Contains(x.Package.Manager))) { Drop(all.Where(x => !ready.Contains(x.Package.Manager)).ToList()); ApplyFilter(keepPosition: true); }
                NotifyState();
            }
            else if (!loaded)
            {
                var saved = await SavedListAsync(managers);
                if (saved.Count > 0) ShowSaved(saved);
                else { Updating = false; Refreshing = true; all.Clear(); ApplyFilter(); }
            }

            var done = new HashSet<ManagerKind>();
            // The list arrives as soon as a manager knows what is installed; its check for updates (the slow part) fills in the rest afterwards.
            var early = new Progress<ManagedInventory>(partial => { if (mine == generation && !done.Contains(partial.Manager)) Apply(partial, partial: true); });
            // What a manager can tell at once about updates (WinGet's own files, Scoop's buckets, answers that are still fresh) is applied as soon as it arrives, so the updates can be acted on while the live feeds are still being asked.
            var updatesEarly = new Progress<ManagedInventory>(stage =>
            {
                if (mine != generation || done.Contains(stage.Manager)) return;
                updatesReported = true;
                Apply(stage, partial: false);
            });
            var pending = managers.Select(x => service.ReadAsync(x, token: lifetime.Token, installedReady: early, updatesReady: updatesEarly, forceNetwork: forceNetwork)).ToList();
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending); pending.Remove(completed);
                var inventory = await completed;
                done.Add(inventory.Manager);
                Apply(inventory, partial: false);
            }
            loaded = true; NeedsRefresh = false;
            readSince = finishedAtStart;
            // Whatever is still from the saved list belongs to a manager that was not read this time, so it is gone.
            if (all.Any(x => x.FromSnapshot)) { Drop(all.Where(x => x.FromSnapshot).ToList()); ApplyFilter(keepPosition: true); }
            // Another read is already due: what this one found is about to be replaced, so it is not announced as the answer.
            Complete(clean: Errors.Length == 0 && !(refreshAgain && workspace.CanReadInstalled));
            if (snapshot is not null && inventories.Values.All(x => x.Error is null))
            {
                var packages = all.Select(x => x.Package).ToArray();
                _ = Task.Run(() => snapshot.Save(packages));
            }
            // Neither of these is needed to use the page, so neither holds it up.
            _ = BackfillPublishersAsync(mine);
            _ = BackfillWebsitesAsync(mine, forceNetwork);
            _ = BackfillSizesAsync(mine);
            _ = LogCoverageAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Errors = ex.Message; log.Write(ActivityLevel.Warning, ActivityArea.Install, "Installed packages could not be checked", ex.ToString()); }
        finally
        {
            // A read that failed before its first answer must not leave rows that can never be acted on.
            if (!loaded && all.Any(x => x.FromSnapshot)) { Drop(all.Where(x => x.FromSnapshot).ToList()); ApplyFilter(keepPosition: true); }
            Refreshing = false; Updating = false; NotifyState();
        }
    }

    // Adding up folders takes a while on a large PC, so rows fill in as each one is done.
    private async Task BackfillSizesAsync(int mine)
    {
        var rows = all.ToArray();
        var packages = rows.Select(x => x.Package).ToArray();
        var wanted = rows.Select(x => x.NeedsSize).ToArray();
        var measured = new Progress<(int Index, long Kb)>(x => { if (mine == generation) rows[x.Index].SetMeasuredSize(x.Kb); });
        try
        {
            IProgress<(int, long)> report = measured;
            await Task.Run(() => sizes.Measure(packages, i => wanted[i], (i, kb) => report.Report((i, kb)), lifetime.Token), lifetime.Token);
            await Task.Yield();
            if (mine != generation) return;
            if (sort == InstalledSort.Size) { SortAll(); ApplyFilter(keepPosition: true); }
            if (snapshot is not null && inventories.Values.All(x => x.Error is null))
            {
                var latest = all.Select(x => x.Package).ToArray();
                _ = Task.Run(() => snapshot.Save(latest));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.Install, "App sizes could not be measured", ex.ToString()); }
    }

    private InstalledRow MakeRow(ManagedPackage package)
    {
        var row = new InstalledRow(package) { Compact = compact };
        // What was found before comes back with the list, so a refresh does not blank it.
        if (icons.TryGet(row.IconQuery, out var cached) && cached is not null) row.SetIcon(cached);
        if (publishers.TryGet(package, out var named)) row.SetPublisher(named);
        row.PropertyChanged += SelectionChanged;
        return row;
    }

    private void Drop(IReadOnlyList<InstalledRow> rows)
    {
        foreach (var row in rows) row.PropertyChanged -= SelectionChanged;
        var gone = rows.ToHashSet();
        all.RemoveAll(gone.Contains);
    }

    /// <summary>The list from the last run, for the managers that can be read now. Empty when there is none.</summary>
    private async Task<IReadOnlyList<ManagedPackage>> SavedListAsync(IReadOnlyList<ManagerStatus> managers)
    {
        if (snapshot is null) return [];
        var ready = managers.Where(x => x.Health == ManagerHealth.Ready).Select(x => x.Definition.Kind).ToHashSet();
        var saved = await Task.Run(snapshot.Load, lifetime.Token);
        return saved.Where(x => ready.Contains(x.Manager)).ToArray();
    }

    private void ShowSaved(IReadOnlyList<ManagedPackage> saved)
    {
        all.Clear();
        // The saved updates are from another day and may be installed by now: only what is installed is shown until this run's read says what is out of date.
        foreach (var package in saved) { var row = MakeRow(InstalledViews.WithoutUpdates(package)); row.FromSnapshot = true; all.Add(row); }
        SortAll();
        ApplyFilter();
        NotifyState();
    }

    /// <summary>Puts one manager's answer on the page. A row that did not change keeps its place, its picture and its selection, so only what really changed is touched on screen.</summary>
    /// <param name="partial">What is installed, before the check for updates is known: the update information already on the page is kept until the real answer arrives.</param>
    private void Apply(ManagedInventory inventory, bool partial)
    {
        inventories[inventory.Manager] = inventory;
        if (!inventory.LocalOnly) fullReported = true;
        var previous = all.Where(x => x.Package.Manager == inventory.Manager).ToList();
        // The first answer names a program by its registry id and WinGet's answer names it by its package id: either way it is the same row, updated where it stands.
        // By name alone only while the list is still settling, and only when the name is that app's alone.
        var matches = InstalledViews.MatchPrevious([.. previous.Select(x => x.Package)], inventory.Packages, index => partial || inventory.LocalOnly || previous[index].FromSnapshot);
        var reused = new HashSet<InstalledRow>();
        var current = new List<InstalledRow>(inventory.Packages.Count);
        for (var i = 0; i < inventory.Packages.Count; i++)
        {
            var listed = inventory.Packages[i];
            if (matches[i] < 0) { current.Add(MakeRow(listed)); continue; }
            var old = previous[matches[i]];
            // What the page already knew about updates (from the last read in this run, not from the saved list) is kept until the real answer replaces it, unless it is already installed.
            var iconBefore = old.IconQuery.Key;
            old.Update(partial && !old.FromSnapshot ? InstalledViews.CarryUpdates(old.Package, listed) : listed);
            // A row that showed a plain glyph while little was known about it (saved list, then Windows, then WinGet) asks again once its new facts give the icon a better place to look.
            if (InstalledViews.IconNeedsReload(old.DetailsRequested, old.Icon is not null, iconBefore, old.IconQuery.Key)) _ = LoadRowAsync(old);
            reused.Add(old); current.Add(old);
        }
        // Only what this PC itself reports: WinGet's own packages are not in it yet, so the ones already on the page are not gone, just not told about.
        if (inventory.LocalOnly)
            foreach (var old in previous.Where(reused.Add)) current.Add(old);
        Drop(all.Where(x => x.Package.Manager == inventory.Manager && !reused.Contains(x)).ToList());
        all.RemoveAll(x => x.Package.Manager == inventory.Manager);
        all.AddRange(current);
        SortAll();
        Errors = string.Join("\n", inventories.Values.Where(x => x.Error is not null || x.UpdateError is not null)
            .Select(x => $"{ManagerDefinition.All.Single(m => m.Kind == x.Manager).Name}: {x.Error ?? "Updates could not be checked. " + x.UpdateError}"));
        ApplyFilter(keepPosition: true);
        if (!listening) { IconService.DarkChanged += ReloadIcons; listening = true; }
        // The first rows to show lift the cover: from here the page is usable while the rest is read.
        if (Refreshing && all.Count > 0) { Refreshing = false; Updating = true; }
        else NotifyState();
    }

    /// <summary>
    /// A row is about to be shown. Its picture is asked for now rather than when the list is read: a list of hundreds is only ever looked at a screenful at a time,
    /// and reading every program's icon from disk is what made a slow PC crawl.
    /// </summary>
    public void Realized(InstalledRow row)
    {
        if (row.DetailsRequested) return;
        row.DetailsRequested = true;
        _ = LoadRowAsync(row);
    }

    // A theme change gives Store apps a different logo, so the rows that were already shown ask again. The others ask when they are shown.
    private void ReloadIcons() { foreach (var row in all.Where(x => x.DetailsRequested).ToList()) _ = LoadRowAsync(row); }

    private async Task LoadRowAsync(InstalledRow row)
    {
        try
        {
            var publisher = row.PublisherRequested ? null : publishers.FindAsync(row.Package);
            row.PublisherRequested = true;
            if (await icons.LoadAsync(row.IconQuery, lifetime.Token) is { } image) row.SetIcon(image);
            if (publisher is not null) row.SetPublisher(await publisher);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Names the publisher of the rows nobody has scrolled to yet, one at a time and after the list has settled, because searching by publisher should find them too.
    /// One at a time keeps a slow PC's disk and processor free for what the person is doing.
    /// </summary>
    private async Task BackfillPublishersAsync(int mine)
    {
        try
        {
            await Task.Delay(750, lifetime.Token);
            foreach (var row in all.ToArray())
            {
                if (mine != generation) return;
                if (row.PublisherRequested) continue;
                row.PublisherRequested = true;
                row.SetPublisher(await publishers.FindAsync(row.Package));
                lifetime.Token.ThrowIfCancellationRequested();
            }
            // The search box may be waiting on a publisher name that only now exists.
            if (mine == generation && query.Length > 0) ApplyFilter(keepPosition: true);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Asks for the website of the WinGet packages whose Windows entry names none (about half of them) once the list and its updates are on screen: the website is only the "Open website" item of the "more" menu, so no update waits for it.
    /// What is found is put on the rows where they stand.
    /// </summary>
    private async Task BackfillWebsitesAsync(int mine, bool forceNetwork)
    {
        try
        {
            await Task.Delay(500, lifetime.Token);
            var wanted = all.Select(x => x.Package).Where(x => x.Manager == ManagerKind.Winget && x.UpdateUrl is null).ToArray();
            if (wanted.Length == 0) return;
            var sites = await service.FindWebsitesAsync(wanted, lifetime.Token, forceNetwork);
            if (mine != generation || sites.Count == 0) return;
            foreach (var row in all.ToArray())
                if (row.Package.UpdateUrl is null && sites.TryGetValue(row.Package.Key, out var site)) row.Update(row.Package with { UpdateUrl = site }, row.FromSnapshot);
        }
        catch (OperationCanceledException) { }
    }

    // Records how much of Windows' own installed-apps list this page shows, so a gap in detection is visible in Logs instead of silent.
    private async Task LogCoverageAsync()
    {
        try
        {
            var listed = all.Select(x => x.Name).ToArray();
            var coverage = await Task.Run(() => InstalledInventory.Coverage(InstalledInventory.ReadListedByWindows(), listed), lifetime.Token);
            if (coverage.Total == 0 || coverage.Missing.Count == 0) return;
            log.Write(ActivityLevel.Info, ActivityArea.Install, $"{coverage.Listed} of {coverage.Total} installed programs are listed ({coverage.Percent:0}%)",
                "Windows lists these but no package manager reported them:\n" + string.Join("\n", coverage.Missing));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    /// <param name="package">The row's package with the person's choice of installed copies on it, when it is installed more than once.</param>
    public void QueueAction(InstalledRow row, PackageAction action, ManagedPackage? package = null)
    {
        if (!row.CanAct || action == PackageAction.Update && !row.CanUpdate || action == PackageAction.Uninstall && !row.CanUninstall) return;
        queue.Enqueue([PackageOperation.Manage(package ?? row.Package, action)]);
        row.IsSelected = false;
    }
    public void QueueSelected(PackageAction action)
    {
        var selected = Selected.Where(x => action == PackageAction.Update ? x.CanUpdate : x.CanUninstall).ToArray();
        queue.Enqueue(selected.Select(x => PackageOperation.Manage(x.Package, action)));
        selecting = true;
        try { foreach (var row in all) row.IsSelected = false; }
        finally { selecting = false; }
        NotifySelection();
    }
    public void SelectAll(bool value)
    {
        selecting = true;
        try { foreach (var row in Rows.Where(x => x.CanAct)) row.IsSelected = value; }
        finally { selecting = false; }
        NotifySelection();
    }
    /// <summary>Everything ticked, including apps a search is hiding right now.</summary>
    public IReadOnlyList<InstalledRow> Selected => all.Where(x => x.IsSelected && x.CanAct).ToArray();
    public bool? AllSelected
    {
        get
        {
            var eligible = Rows.Where(x => x.CanAct).ToArray();
            var count = eligible.Count(x => x.IsSelected);
            return count == 0 ? false : count == eligible.Length ? true : null;
        }
    }
    public bool CanSelect => Rows.Any(x => x.CanAct);
    public bool CanUpdateSelected => Selected.Any(x => x.CanUpdate);
    public bool CanUninstallSelected => Selected.Any(x => x.CanUninstall);
    public int SelectedCount => Selected.Count;
    /// <summary>Apps ticked earlier and hidden by the search are still part of what the buttons act on, so say so.</summary>
    public int HiddenSelectedCount
    {
        get
        {
            var shown = Rows.ToHashSet();
            return Selected.Count(x => !shown.Contains(x));
        }
    }
    private void SelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    { if (!selecting && e.PropertyName == nameof(InstalledRow.IsSelected)) NotifySelection(); }
    private void NotifySelection()
    { foreach (var name in new[] { nameof(AllSelected), nameof(CanSelect), nameof(CanUpdateSelected), nameof(CanUninstallSelected), nameof(SelectedCount), nameof(HiddenSelectedCount) }) Changed(name); }
    public void Dispose() { IconService.DarkChanged -= ReloadIcons; queue.StateChanged -= NotifyState; workspace.PropertyChanged -= WorkspaceChanged; lifetime.Cancel(); web.Dispose(); }
}
