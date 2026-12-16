using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public static class ByteSize
{
    public static string Format(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.##} GB",
        >= 1048576 => $"{bytes / 1048576d:0.#} MB",
        >= 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B"
    };
}

public sealed class CleanupRow(CleanupFinding finding, Action<CleanupRow> changed, Func<string, string?>? variable = null) : ObservableState
{
    private const long LargeBytes = 500L * 1024 * 1024;
    // A row whose size is unknown until it runs, or that needs administrator permission, is offered but never ticked for the user:
    // ticking it is what asks for permission, so the prompt is always the person's own doing.
    private bool selected = finding.Rule.Level == CleanupLevel.Recommended && !finding.Unmeasured && !finding.NeedsAdmin && !finding.Rule.IsSystemAction;
    private MeasuredItem? exact;
    private bool measuring, declined, allowed, expanded;
    private List<CleanupTreeNode>? treeRoots;
    public CleanupFinding Finding { get; private set; } = finding;
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) { NotifyTone(); changed(this); } } }
    public string Name => Finding.Rule.Name;
    public string Detail => Finding.Rule.Detail;
    /// <summary>The opening sentence of <see cref="Detail"/>, so a row stays short on small windows; the eye button opens the rest.</summary>
    public string ShortDetail => FixText.ShortSummary(Detail);
    public string AboutName => $"Details of {Name}";
    /// <summary>Group, size and file count on one line for the details popup header.</summary>
    public string DialogMeta => $"{Finding.Rule.Group} · {SizeText} · {FilesText}";
    public IReadOnlyList<CleanupFact> Facts => CleanupDetails.Facts(Finding);
    /// <summary>The folders this item cleans, as the scan found them on this PC.</summary>
    public IReadOnlyList<string> Roots => Finding.Roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    public Visibility RootsVisibility => Finding.Roots.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Raised when the size shown for this row changes, so its group can update its total.</summary>
    public event Action? SizeChanged;
    /// <summary>What the elevated helper found, once the person has allowed it to look.</summary>
    public MeasuredItem? Exact { get => exact; set { exact = value; NotifySize(); } }
    public bool Measuring { get => measuring; set { if (measuring != value) { measuring = value; NotifySize(); } } }
    /// <summary>Permission has been given, so what is left is the measuring itself.</summary>
    public bool Allowed { get => allowed; set { if (allowed != value) { allowed = value; NotifySize(); } } }
    public bool Declined { get => declined; set { if (declined != value) { declined = value; NotifySize(); } } }
    // A row Windows can only size after cleaning has nothing to measure, so ticking it never asks for permission early.
    public bool NeedsMeasuring => NeedsAdmin && exact is null && !Finding.Unmeasured;
    /// <summary>Windows still has to be asked about this one: it has no size yet, or it is the component store, which only an estimate can size.</summary>
    public bool NeedsEstimate => NeedsAdmin && (exact is null || (Finding.Rule.Action == CleanupAction.ComponentStore && !exact.Estimated));
    public long Bytes => exact?.Bytes ?? Finding.Bytes;
    private void NotifySize() { Changed(nameof(SizeText)); Changed(nameof(FilesText)); Changed(nameof(DialogMeta)); Changed(nameof(AutomationName)); NotifyTone(); SizeChanged?.Invoke(); }
    private void NotifyTone()
    {
        foreach (var name in new[] { nameof(SizePrimary), nameof(SizeGood), nameof(SizeWarn), nameof(SizeInfo), nameof(SizeMuted) }) Changed(name);
    }
    public string SizeText
    {
        get
        {
            if (measuring) return "Measuring…";
            if (exact is { } found) return found.Unmeasured ? "Size shown after" : found.Bytes > 0 ? (found.Estimated ? "About " : "") + ByteSize.Format(found.Bytes) : "Empty";
            if (NeedsAdmin && !Finding.Unmeasured) return declined ? "Needs permission" : Finding.Bytes > 0 ? "At least " + ByteSize.Format(Finding.Bytes) : "Tick to measure";
            return Finding.Unmeasured ? "Size shown after" : Finding.Bytes > 0 || Finding.Rule.Action == CleanupAction.RecycleBin ? (Finding.Unreadable > 0 ? "At least " : "") + ByteSize.Format(Finding.Bytes) : "Empty";
        }
    }
    /// <summary>Green for what ticking frees, amber for a large item left unticked, blue while the size is still to come, muted when there is nothing.</summary>
    public CleanupTone SizeTone
    {
        get
        {
            var text = SizeText;
            if (text == "Needs permission") return CleanupTone.Warn;
            if (text is "Tick to measure" or "Measuring…") return CleanupTone.Info;
            if (text is "Empty" or "Size shown after") return CleanupTone.Muted;
            if (selected && Bytes > 0) return CleanupTone.Good;
            return !selected && Bytes >= LargeBytes ? CleanupTone.Warn : CleanupTone.Primary;
        }
    }
    public Visibility SizePrimary => SizeTone == CleanupTone.Primary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SizeGood => SizeTone == CleanupTone.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SizeWarn => SizeTone == CleanupTone.Warn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SizeInfo => SizeTone == CleanupTone.Info ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SizeMuted => SizeTone == CleanupTone.Muted ? Visibility.Visible : Visibility.Collapsed;
    public string FilesText
    {
        get
        {
            if (measuring) return !allowed ? "asking for permission" : Finding.Rule.Action == CleanupAction.ComponentStore ? "Windows is working it out, a few minutes" : "measuring";
            if (exact is { } found) return found.Unmeasured ? "cleaning" : found.Estimated ? "estimated by Windows" : Count(found.Files);
            if (NeedsAdmin && !Finding.Unmeasured) return declined ? "permission declined" : "needs admin to measure";
            return Finding.Unmeasured ? "cleaning" : Count(Finding.Files);
        }
    }
    private string Count(int files)
    {
        var text = files == 1 ? "1 file" : $"{files:N0} files";
        return Folders > 0 ? text + (Folders == 1 ? " · 1 folder" : $" · {Folders:N0} folders") : text;
    }
    /// <summary>Subfolders the scan found to clean from (or the folders themselves when there are several and none has subfolders).</summary>
    public int Folders
    {
        get
        {
            if (Finding.Locations is not { Count: > 0 } found) return 0;
            var below = found.Sum(x => x.Children?.Count ?? 0);
            return below > 0 ? below : found.Count > 1 ? found.Count : 0;
        }
    }
    public bool NeedsAdmin => Finding.NeedsAdmin || Finding.Rule.IsSystemAction;
    public Visibility AdminVisibility => NeedsAdmin ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReviewVisibility => Finding.Rule.Level == CleanupLevel.Review ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SafeVisibility => Finding.Rule.Level == CleanupLevel.Recommended ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UndoableVisibility => Finding.Rule.Quarantine ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AppOpenVisibility => Finding.AppRunning ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>An app that uses these files was opened or closed since the scan. Only the mark changes: nothing is scanned again.</summary>
    public void UpdateAppRunning(bool running)
    {
        if (Finding.AppRunning == running) return;
        Finding = Finding with { AppRunning = running };
        Changed(nameof(AppOpenVisibility));
        Changed(nameof(Facts));
    }
    public string AutomationName => $"{Name}, {SizeText}";
    private bool first, last;
    /// <summary>The last row of a group card drops its bottom divider.</summary>
    public bool IsFirst { get => first; set => Set(ref first, value); }
    public bool IsLast { get => last; set { if (Set(ref last, value)) Changed(nameof(DividerThickness)); } }
    public Thickness DividerThickness => last ? new Thickness(0) : new Thickness(0, 0, 0, 1);
    private string stateText = "";
    /// <summary>What is happening to this row during a clean: Waiting, Working…, Cleaned. Empty otherwise.</summary>
    public string StateText { get => stateText; set { if (Set(ref stateText, value)) { Changed(nameof(StateInfo)); Changed(nameof(StateGood)); Changed(nameof(StateWarn)); Changed(nameof(StateMuted)); } } }
    public Visibility StateInfo => stateText == "Working…" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StateGood => stateText == "Cleaned" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StateWarn => stateText is "Skipped" or "Stopped" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StateMuted => stateText == "Waiting" ? Visibility.Visible : Visibility.Collapsed;

    // The folder tree opens under the row. It is built the first time it is shown, so a scan stays instant.
    public BulkObservableCollection<CleanupTreeNode> Tree { get; } = new();
    public bool Expanded => expanded;
    public string DetailsName => $"Folders of {Name}";
    public void ToggleDetails()
    {
        expanded = !expanded;
        if (expanded && treeRoots is null)
        {
            var entries = CleanupTreeBuilder.For(Finding, variable ?? CleanupContext.Current.Variable);
            if (entries.Count == 0) entries = [new TreeEntry("Nothing to list for this item.", "", TreeKind.Info, 0, 0, [])];
            treeRoots = entries.Select(x => new CleanupTreeNode(x, 0, Reflatten)).ToList();
            Reflatten();
        }
        Changed(nameof(Expanded));
    }
    /// <summary>Opens the folder list if it is not open already.</summary>
    public void ShowDetails() { if (!expanded) ToggleDetails(); }
    private void Reflatten() { if (treeRoots is not null) Tree.Reset(treeRoots.SelectMany(x => x.Visible())); }
}

public sealed class CleanupGroup(string name) : ObservableState
{
    public string Name { get; } = name;
    public ObservableCollection<CleanupRow> Rows { get; } = [];
    /// <summary>What every item in this group would free, kept up to date as administrator sizes arrive.</summary>
    public string TotalText => Rows.Sum(x => x.Bytes) is var total and > 0 ? ByteSize.Format(total) : "";
    public string CountText => Rows.Count == 1 ? "1 item" : $"{Rows.Count} items";
    public void Refresh()
    {
        for (var i = 0; i < Rows.Count; i++) { Rows[i].IsFirst = i == 0; Rows[i].IsLast = i == Rows.Count - 1; }
        Changed(nameof(TotalText)); Changed(nameof(CountText));
    }
    public CleanupTone Tone => Name switch { "Windows" or "Browsers" => CleanupTone.Info, "Apps" => CleanupTone.Violet, "Games" => CleanupTone.Good, "Developer" or "Projects" => CleanupTone.Warn, _ => CleanupTone.Muted };
    /// <summary>Lucide vector icon from <see cref="FixIconPaths"/> that says what the group cleans.</summary>
    public string Icon => Name switch { "Windows" => "Monitor", "Browsers" => "Globe", "Apps" => "AppGrid", "Games" => "Gamepad", "Developer" => "Code", "Projects" => "Package", _ => "FolderOpen" };
    public Visibility InfoTile => Tone == CleanupTone.Info ? Visibility.Visible : Visibility.Collapsed;
    public Visibility VioletTile => Tone == CleanupTone.Violet ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GoodTile => Tone == CleanupTone.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnTile => Tone == CleanupTone.Warn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NeutralTile => Tone == CleanupTone.Muted ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class CleanupViewModel : ObservableState, IDisposable
{
    private static readonly string[] GroupOrder = ["Windows", "Browsers", "Apps", "Games", "Developer", "Projects", "Files"];
    private readonly IReadOnlyList<CleanupRule> rules;
    private readonly CleanupScanner scanner;
    private readonly CleanupCleaner cleaner;
    private readonly CleanupQuarantine quarantine;
    private readonly SystemCleanLauncher system;
    private readonly ActivityLog log;
    private readonly Action<Action> post;
    private readonly ToastCenter toasts;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? work;
    private CancellationTokenSource? estimateWork;
    private Task? estimateTask;
    private long generation;
    private bool scanning, cleaning, scanned, measuringAdmin, estimating;
    private long selectedBytes, foundBytes;
    private int selectedCount, selectedAdmin;
    // How the last clean ended, so the status icon can say it in colour: green when it all worked, amber when it was stopped, declined or skipped files.
    private bool statusWarn, afterClean;
    private string outcomeNote = "", lastCleanDetail = "";
    private IReadOnlyList<StatItem> lastCleanRows = [];
    private string status = "Scan to see what can be cleaned";

    public ObservableCollection<CleanupGroup> Groups { get; } = [];
    /// <param name="pickFolder">Asks the person for a folder (null when they cancel). Without it, project folders cannot be added.</param>
    /// <param name="projectFoldersFilePath">Where the project folders are kept between runs; when it is not given they last until the window closes.</param>
    /// <param name="context">The machine facts that decide which folders may be added; the real ones unless a test supplies its own.</param>
    public CleanupViewModel(IReadOnlyList<CleanupRule> rules, CleanupScanner scanner, CleanupCleaner cleaner, CleanupQuarantine quarantine, SystemCleanLauncher system, ActivityLog log, Action<Action> post, ToastCenter toasts,
        IProcessMonitor? processMonitor = null, Func<Task<string?>>? pickFolder = null, string? projectFoldersFilePath = null, CleanupContext? context = null)
    {
        this.rules = rules; this.scanner = scanner; this.cleaner = cleaner; this.quarantine = quarantine; this.system = system; this.log = log; this.post = post; this.toasts = toasts;
        this.processMonitor = processMonitor;
        this.pickFolder = pickFolder;
        projectFolders = new ProjectFolderList(new ProjectArtifactDiscovery(context ?? CleanupContext.Current), projectFoldersFilePath,
            reason => log.Write(ActivityLevel.Warning, ActivityArea.App, "The project folders added to Cleanup could not be saved", reason));
        projectFolders.Load();
        AdminPrompts.Changed += PromptHintsChanged;
    }

    // ---- Project folders: the person's own code folders, searched for proven build caches ----

    private readonly ProjectFolderList projectFolders;
    private readonly Func<Task<string?>>? pickFolder;

    /// <summary>The folders added for scanning, in full form, without repeats or folders inside one another.</summary>
    public ObservableCollection<string> ProjectFolders => projectFolders.Folders;
    public string ProjectFoldersLabel => ProjectFolders.Count == 0 ? "Project folders" : $"Project folders ({ProjectFolders.Count})";
    public bool HasProjectFolders => ProjectFolders.Count > 0;
    /// <summary>The list is only changed between scans, so a scan or clean never works from a list that moves under it.</summary>
    public bool CanManageProjectFolders => !Busy;

    /// <summary>
    /// Asks for a folder and adds it. Null when it was added or the person cancelled; otherwise a sentence saying why it was not (or what was merged), for the window to show beside the list.
    /// A folder that holds folders already added replaces them, since scanning the outer one covers the inner ones.
    /// </summary>
    public async Task<string?> AddProjectFolderAsync()
    {
        if (pickFolder is null || Busy) return null;
        var picked = await pickFolder().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(picked)) return null;
        var message = projectFolders.Add(picked, out var added);
        if (added) ProjectFoldersChanged();
        return message;
    }

    /// <summary>Takes a folder off the list. Only the scanning stops: nothing on the disk is touched.</summary>
    public void RemoveProjectFolder(string path)
    {
        if (!Busy && projectFolders.Remove(path)) ProjectFoldersChanged();
    }

    private void ProjectFoldersChanged() { Changed(nameof(ProjectFoldersLabel)); Changed(nameof(HasProjectFolders)); }

    // ---- Apps opening and closing, live ----

    private readonly IProcessMonitor? processMonitor;
    private IDisposable? processSubscription;
    private bool pageActive;

    /// <summary>The page is shown or hidden. While it is shown and has results to show, an app that opens or closes updates the "App open" mark of the rows it concerns.</summary>
    public void SetPageActive(bool active)
    {
        if (pageActive == active) return;
        pageActive = active;
        UpdateFollowing();
    }

    // Followed only while the page shows its results and nothing is scanning or cleaning, since those replace the rows.
    private void UpdateFollowing()
    {
        var wanted = processMonitor is not null && pageActive && scanned && !Busy && !lifetime.IsCancellationRequested;
        if (wanted == (processSubscription is not null)) return;
        if (!wanted)
        {
            processSubscription?.Dispose();
            processSubscription = null;
            processMonitor?.WatchPids(this, []);
            return;
        }
        processSubscription = processMonitor!.Subscribe(snapshot => post(() => { if (pageActive && !Busy) RefreshAppRunning(snapshot); }));
        // What happened while the page was away, read off the interface thread so opening the page never waits on a cold process cache.
        _ = Task.Run(ProcessSnapshot.Capture).ContinueWith(
            task => { if (task.IsCompletedSuccessfully) post(() => { if (pageActive && !Busy && !lifetime.IsCancellationRequested) RefreshAppRunning(task.Result); }); },
            TaskScheduler.Default);
    }

    /// <summary>Sets the "App open" mark of every row from the processes that run now, and asks the monitor to say the moment one of those apps closes.</summary>
    internal void RefreshAppRunning(ProcessSnapshot snapshot)
    {
        var watch = new HashSet<int>();
        foreach (var row in Groups.SelectMany(x => x.Rows))
        {
            var running = row.Finding.Files > 0 && row.Finding.Rule.Processes.Any(snapshot.Names.Contains);
            row.UpdateAppRunning(running);
            if (running) foreach (var pid in snapshot.PidsOf(row.Finding.Rule.Processes)) watch.Add(pid);
        }
        processMonitor?.WatchPids(this, watch.Take(64).ToList());
    }

    // The note about Windows asking for permission is left out while the administrator session is running, and comes back when it stops.
    private void PromptHintsChanged() => post(() => { Changed(nameof(AdminNote)); Changed(nameof(AdminVisibility)); });

    private string cleanStep = "", cleanHint = "", cleanElapsed = "0:00";
    private double cleanValue;
    private bool cleanIndeterminate, progressShown;
    private int stepsDone, stepsTotal;

    public string CleanStep { get => cleanStep; private set => Set(ref cleanStep, value); }
    public string CleanHint { get => cleanHint; private set { Set(ref cleanHint, value); Changed(nameof(HintVisibility)); } }
    public string CleanElapsed { get => cleanElapsed; private set => Set(ref cleanElapsed, value); }
    public double CleanValue { get => cleanValue; private set => Set(ref cleanValue, value); }
    public bool CleanIndeterminate { get => cleanIndeterminate; private set => Set(ref cleanIndeterminate, value); }
    public Visibility HintVisibility => cleanHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CleaningVisibility => progressShown ? Visibility.Visible : Visibility.Collapsed;

    public bool Scanned => scanned;
    public bool Busy => scanning || cleaning || measuringAdmin;
    public bool CanScan => !Busy;
    /// <summary>The scan button turns into a stop button while a scan or a clean runs; whatever a clean already removed stays removed.</summary>
    public bool CanStop => (scanning || cleaning) && !lifetime.IsCancellationRequested;
    public bool CanScanOrStop => CanScan || CanStop;
    public bool CanClean => !Busy && selectedCount > 0;
    /// <summary>The estimate runs in the background and never blocks the page; the same button stops it.</summary>
    public bool CanEstimate => estimating || (scanned && !Busy && Groups.Any(x => x.Rows.Any(row => row.NeedsEstimate)));
    public string EstimateLabel => estimating ? "Stop estimating" : "Estimate";
    public string ScanLabel => scanning ? "Stop scan" : cleaning ? "Stop cleaning" : scanned ? "Scan again" : "Scan";
    public string CleanLabel => cleaning ? "Cleaning…" : selectedBytes > 0 ? $"Clean {ByteSize.Format(selectedBytes)}" : "Clean";
    public string Status { get => status; private set => Set(ref status, value); }

    /// <summary>Blue while working or ready, green after a clean that worked, amber when stopped, declined or nothing is ticked.</summary>
    public CleanupTone StatusTone
    {
        get
        {
            if (Busy || estimating || !scanned) return CleanupTone.Info;
            if (statusWarn) return CleanupTone.Warn;
            if (afterClean) return CleanupTone.Good;
            return selectedCount == 0 && foundBytes > 0 ? CleanupTone.Warn : CleanupTone.Info;
        }
    }
    public string StatusTitle => StatusTone switch { CleanupTone.Good => "Clean finished", CleanupTone.Warn => "Needs a look", _ => Busy || estimating ? "Working" : "Cleanup status" };
    public Visibility StatusInfoVisibility => StatusTone == CleanupTone.Info ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusGoodVisibility => StatusTone == CleanupTone.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusWarnVisibility => StatusTone == CleanupTone.Warn ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The numbers in the status popup, one label / value row each.</summary>
    public IReadOnlyList<StatItem> Stats => [new("Found", ByteSize.Format(foundBytes)), new("Selected", selectedCount == 1 ? "1 item" : $"{selectedCount:N0} items"), new("To free", ByteSize.Format(selectedBytes))];
    public Visibility SummaryVisibility => scanned && Groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>What the last clean did, kept for the status popup instead of a banner: rows when it finished or stopped part way, otherwise a title and a line. Empty until a
    /// clean has run since the last fresh scan.</summary>
    public IReadOnlyList<StatItem> LastCleanStats => lastCleanRows;
    public string LastCleanTitle => outcomeNote;
    public string LastCleanDetail => lastCleanDetail;
    public Visibility LastCleanVisibility => outcomeNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LastCleanTitleVisibility => outcomeNote.Length > 0 && lastCleanRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LastCleanDetailVisibility => lastCleanDetail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool ScanOverlay => scanning && Groups.Count == 0;
    public Visibility EmptyVisibility => scanned && !scanning && Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UndoVisibility => UndoText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string UndoText { get; private set; } = "";
    public string AdminNote => selectedAdmin == 0 || !AdminPrompts.WillAsk ? "" : $"{selectedAdmin} selected {(selectedAdmin == 1 ? "item needs" : "items need")} administrator permission. Windows asks when you tick one, to measure it, and once more when you clean.";
    public Visibility AdminVisibility => selectedAdmin > 0 && AdminPrompts.WillAsk ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Names of selected items that cannot be undone and are not plain caches; empty when the clean needs no confirmation.</summary>
    public string ConfirmText
    {
        get
        {
            var risky = SelectedRows().Where(x => x.Finding.Rule.Level == CleanupLevel.Review && !x.Finding.Rule.Quarantine).Select(x => x.Name).ToList();
            return risky.Count == 0 ? "" : $"These are marked Review and cannot be undone: {string.Join(", ", risky)}.";
        }
    }

    private IEnumerable<CleanupRow> SelectedRows() => Groups.SelectMany(x => x.Rows).Where(x => x.IsSelected);

    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(CanScan), nameof(CanStop), nameof(CanScanOrStop), nameof(CanClean), nameof(CanEstimate), nameof(EstimateLabel), nameof(ScanLabel), nameof(CleanLabel), nameof(ScanOverlay), nameof(EmptyVisibility), nameof(CleaningVisibility), nameof(CanManageProjectFolders) }) Changed(name);
        NotifyStatus();
        UpdateFollowing();
    }

    private void NotifyStatus()
    {
        foreach (var name in new[] { nameof(StatusTone), nameof(StatusTitle), nameof(StatusInfoVisibility), nameof(StatusGoodVisibility), nameof(StatusWarnVisibility), nameof(Stats), nameof(SummaryVisibility), nameof(LastCleanStats), nameof(LastCleanTitle), nameof(LastCleanDetail), nameof(LastCleanVisibility), nameof(LastCleanTitleVisibility), nameof(LastCleanDetailVisibility) }) Changed(name);
    }

    private void RowChanged(CleanupRow row)
    {
        // Ticking or unticking something is the person moving on from the last clean's result.
        if (!scanning) afterClean = false;
        Recount();
        // Ticking something that needs administrator permission is the person asking to see its size.
        if (row.IsSelected && row.NeedsMeasuring && !row.Measuring && !Busy && !estimating) _ = MeasureAdminAsync();
    }

    private void Recount()
    {
        var chosen = SelectedRows().ToList();
        selectedBytes = chosen.Sum(x => x.Bytes); selectedCount = chosen.Count; selectedAdmin = chosen.Count(x => x.NeedsAdmin);
        foundBytes = Groups.SelectMany(x => x.Rows).Sum(x => x.Bytes);
        Changed(nameof(CanClean)); Changed(nameof(CleanLabel)); Changed(nameof(AdminNote)); Changed(nameof(AdminVisibility));
        NotifyStatus();
    }

    /// <summary>
    /// Asks Windows for administrator permission once, then sizes every administrator row at once, so ticking the next one asks nothing more.
    /// Declining leaves the rows as they were, unticks what was just ticked, and never blocks the rest of the page.
    /// </summary>
    private async Task MeasureAdminAsync()
    {
        if (Busy || estimating || lifetime.IsCancellationRequested) return;
        var rows = Groups.SelectMany(x => x.Rows).Where(x => x.NeedsMeasuring).ToList();
        if (rows.Count == 0) return;
        var asked = rows.Where(x => x.IsSelected).ToList();
        var current = generation;
        var before = Status;
        work?.Dispose(); work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = work.Token;
        measuringAdmin = true;
        foreach (var row in rows) { row.Declined = false; row.Allowed = false; row.Measuring = true; }
        Status = "Waiting for administrator permission to measure…";
        Notify();
        string? problem = null;
        var byId = rows.ToDictionary(x => x.Finding.Rule.Id);
        try
        {
            // Sizes are shown as the helper reports them rather than all at the end.
            var report = await system.MeasureAsync(rows.Select(x => x.Finding.Rule.Id).ToList(),
                onItem: item => post(() =>
                {
                    if (current != generation || !byId.TryGetValue(item.Id, out var row)) return;
                    row.Exact = item; row.Measuring = false;
                    Recount();
                }),
                onAllowed: () => post(() =>
                {
                    if (current != generation) return;
                    foreach (var row in rows.Where(x => x.Exact is null)) row.Allowed = true;
                    Status = "Measuring…";
                    Notify();
                }),
                cancellationToken: token);
            if (current != generation) return;
            if (report.Declined) problem = "Administrator permission was declined, so the size of system areas is not shown. Tick the item again to retry.";
            else if (report.Error is not null) problem = "The sizes could not be measured: " + ToastPolicy.Brief(report.Error);
            else
            {
                foreach (var row in rows) row.Exact = report.Items.FirstOrDefault(x => x.Id == row.Finding.Rule.Id);
                var total = report.Items.Where(x => !x.Unmeasured).Sum(x => x.Bytes);
                log.Write(ActivityLevel.Info, ActivityArea.App, "Cleanup measured administrator areas", $"{ByteSize.Format(total)} found in {report.Items.Count(x => x.Bytes > 0)} of {rows.Count} areas.");
            }
        }
        catch (OperationCanceledException) { problem = "Measuring was stopped."; }
        catch (Exception ex)
        {
            problem = "The sizes could not be measured: " + ToastPolicy.Brief(ex.Message);
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Cleanup could not measure administrator areas", ex.Message);
        }
        finally
        {
            foreach (var row in rows) { row.Measuring = false; if (problem is not null && row.Exact is null) row.Declined = true; }
            // What was ticked only to be measured goes back to unticked when that failed.
            if (problem is not null) foreach (var row in asked) row.IsSelected = false;
            measuringAdmin = false;
            Status = before;
            Notify(); Recount();
        }
        if (problem is not null) toasts.Show("clean", ToastKind.Info, "Sizes not measured", problem);
    }

    /// <summary>
    /// Asks Windows how much its component store could give back, and sizes every administrator row on the way. Windows can take minutes
    /// over this, so the page stays usable meanwhile; scanning or cleaning stops it first, and the same button stops it too.
    /// </summary>
    public Task EstimateAsync()
    {
        if (estimating) { estimateWork?.Cancel(); return Task.CompletedTask; }
        if (Busy || !scanned || lifetime.IsCancellationRequested) return Task.CompletedTask;
        return estimateTask = RunEstimateAsync();
    }

    private async Task StopEstimateAsync()
    {
        estimateWork?.Cancel();
        if (estimateTask is { } running) await running.ConfigureAwait(true);
    }

    private async Task RunEstimateAsync()
    {
        var rows = Groups.SelectMany(x => x.Rows).Where(x => x.NeedsEstimate).ToList();
        if (rows.Count == 0) return;
        var current = generation;
        var before = Status;
        estimateWork?.Dispose(); estimateWork = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = estimateWork.Token;
        estimating = true;
        foreach (var row in rows) { row.Declined = false; row.Allowed = false; row.Measuring = true; }
        Status = "Waiting for administrator permission to estimate…";
        Notify();
        string? problem = null;
        var byId = rows.ToDictionary(x => x.Finding.Rule.Id);
        try
        {
            var report = await system.MeasureAsync(rows.Select(x => x.Finding.Rule.Id).ToList(),
                onItem: item => post(() =>
                {
                    if (current != generation || !byId.TryGetValue(item.Id, out var row)) return;
                    row.Exact = item; row.Measuring = false;
                    Recount(); Changed(nameof(CanEstimate));
                }),
                onAllowed: () => post(() =>
                {
                    if (current != generation) return;
                    foreach (var row in rows.Where(x => x.Measuring)) row.Allowed = true;
                    Status = "Estimating… Windows can take a few minutes over its update files. You can keep working; Scan or Clean stops it.";
                }),
                estimate: true,
                cancellationToken: token);
            if (current != generation || token.IsCancellationRequested) return;
            if (report.Declined) problem = "Administrator permission was declined, so the estimate was not made. Press Estimate to try again.";
            else if (report.Error is not null) problem = "The estimate could not be made: " + ToastPolicy.Brief(report.Error);
            else
            {
                foreach (var row in rows) row.Exact = report.Items.FirstOrDefault(x => x.Id == row.Finding.Rule.Id) ?? row.Exact;
                var total = report.Items.Where(x => !x.Unmeasured).Sum(x => x.Bytes);
                log.Write(ActivityLevel.Info, ActivityArea.App, "Cleanup estimated administrator areas", $"{ByteSize.Format(total)} found in {report.Items.Count(x => x.Bytes > 0)} of {rows.Count} areas.");
                toasts.Show("clean", ToastKind.Info, "Estimate ready", $"About {ByteSize.Format(total)} can be freed from Windows system areas. Tick the ones to include.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            problem = "The estimate could not be made: " + ToastPolicy.Brief(ex.Message);
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Cleanup could not estimate administrator areas", ex.Message);
        }
        finally
        {
            foreach (var row in rows) { row.Measuring = false; if (problem is not null && row.Exact is null) row.Declined = true; }
            estimating = false;
            if (current == generation) Status = before;
            Notify(); Recount();
        }
        if (problem is not null) toasts.Show("clean", ToastKind.Info, "Estimate not made", problem);
    }

    /// <summary>Stops the scan or clean in progress.</summary>
    public void Stop() { if (CanStop) work?.Cancel(); }

    public Task ScanAsync() => RunScanAsync(keepOutcome: false);

    /// <param name="keepOutcome">The scan that follows a clean keeps that clean's result in the status popup instead of starting fresh.</param>
    private async Task RunScanAsync(bool keepOutcome)
    {
        if (estimating) await StopEstimateAsync();
        if (Busy || lifetime.IsCancellationRequested) return;
        if (!keepOutcome) { statusWarn = false; afterClean = false; outcomeNote = ""; lastCleanDetail = ""; lastCleanRows = []; }
        var current = ++generation;
        work?.Dispose(); work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = work.Token;
        scanning = true; selectedBytes = 0; selectedCount = 0; selectedAdmin = 0;
        Groups.Clear();
        Status = "Scanning…";
        Notify(); Changed(nameof(AdminNote)); Changed(nameof(AdminVisibility));
        // Findings arrive from worker threads, several within a few milliseconds. They are collected and applied together every ~50 ms, so the list, each touched
        // group's total and the selection summary are updated once per batch instead of once per finding.
        var batcher = new CleanupFindingBatcher();
        var touched = new HashSet<CleanupGroup>();
        void Flush()
        {
            if (current != generation) { batcher.Discard(); return; }
            touched.Clear();
            var added = batcher.Flush(finding => touched.Add(Insert(finding)));
            foreach (var group in touched) group.Refresh();
            if (added > 0) Recount();
        }
        using var flushStop = new CancellationTokenSource();
        var flushing = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(CleanupFindingBatcher.Interval);
            try { while (await timer.WaitForNextTickAsync(flushStop.Token).ConfigureAwait(false)) if (batcher.HasPending) post(Flush); }
            catch (OperationCanceledException) { }
        });
        async Task FlushLastAsync()
        {
            flushStop.Cancel();
            await flushing.ConfigureAwait(true);
            Flush();
        }
        try
        {
            var progress = new Reporter(batcher.Enqueue);
            var findings = await scanner.ScanAsync(rules, progress, token, ProjectFolders.ToArray());
            await FlushLastAsync();
            if (current != generation) return;
            scanned = true;
            var total = findings.Where(x => x.Skipped is null).Sum(x => x.Bytes);
            Status = total == 0 ? "Nothing to clean right now" : $"{ByteSize.Format(total)} can be cleaned.";
            log.Write(ActivityLevel.Info, ActivityArea.App, "Cleanup scan finished", $"{ByteSize.Format(total)} found in {findings.Count(x => x.HasContent)} areas; {batcher.Empty} areas were already clean; {findings.Count(x => x.NeedsAdmin && x.HasContent)} need administrator permission to clean.");
        }
        catch (OperationCanceledException) { await FlushLastAsync(); Status = "Scan stopped"; statusWarn = true; }
        catch (Exception ex)
        {
            await FlushLastAsync();
            Status = "The scan could not finish: " + ex.Message;
            statusWarn = true;
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Cleanup scan could not finish", ex.Message);
        }
        finally
        {
            if (current == generation)
            {
                scanning = false; RefreshUndo(); Notify();
                Changed(nameof(AdminNote)); Changed(nameof(AdminVisibility));
            }
        }
    }

    /// <summary>Puts a finding's row in its group (creating the group in its place) and returns the group. The caller refreshes the group and recounts once per batch.</summary>
    private CleanupGroup Insert(CleanupFinding finding)
    {
        var group = Groups.FirstOrDefault(x => x.Name == finding.Rule.Group);
        if (group is null)
        {
            group = new CleanupGroup(finding.Rule.Group);
            Groups.Insert(CleanupFindingOrder.GroupIndex(Groups.Select(x => x.Name), group.Name, GroupOrder), group);
            Changed(nameof(ScanOverlay)); Changed(nameof(EmptyVisibility));
        }
        var row = new CleanupRow(finding, RowChanged);
        row.SizeChanged += group.Refresh;
        group.Rows.Insert(CleanupFindingOrder.RowIndex(group.Rows.Select(x => x.Finding.Bytes), finding.Bytes), row);
        return group;
    }

    /// <summary>Opens a folder of the tree in File Explorer, or the special place a system item stands for.</summary>
    public void OpenLocation(CleanupTreeNode node)
    {
        if (node.IsMore) { node.ShowAll(); return; }
        var path = node.FullPath;
        if (path.Length == 0 || node.Kind == TreeKind.Info) return;
        ProcessStartInfo start;
        switch (node.Kind)
        {
            case TreeKind.RecycleBin:
                start = new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true };
                break;
            case TreeKind.File:
                if (!File.Exists(path)) { toasts.Show("clean-open", ToastKind.Info, "This file is not there any more", path); return; }
                start = new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true };
                break;
            default:
                if (!Directory.Exists(path)) { toasts.Show("clean-open", ToastKind.Info, "This folder is not there any more", "It may have been cleaned already, or the app removed it."); return; }
                start = new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true };
                break;
        }
        try { Process.Start(start); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { toasts.Show("clean-open", ToastKind.Warning, "Could not open Explorer", ToastCenter.Flat(ex.Message)); }
    }

    public async Task CleanAsync()
    {
        // Only one elevated helper at a time, and Windows cannot run two servicing jobs at once, so an estimate in progress is stopped first.
        if (estimating) await StopEstimateAsync();
        if (Busy || selectedCount == 0 || lifetime.IsCancellationRequested) return;
        var chosen = SelectedRows().Select(x => x.Finding).ToList();
        // Anything that needs administrator rights goes to the elevated helper in one go; everything else stays in this process.
        var elevated = chosen.Where(x => x.NeedsAdmin || x.Rule.IsSystemAction).ToList();
        var normal = chosen.Except(elevated).ToList();
        work?.Dispose(); work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = work.Token;
        var rows = SelectedRows().ToList();
        var timer = Stopwatch.StartNew();
        using var clockStop = new CancellationTokenSource();
        stepsDone = 0; stepsTotal = chosen.Count; progressShown = true; CleanElapsed = "0:00";
        foreach (var row in rows) row.StateText = "Waiting";
        BeginProgress(normal.Count > 0 ? "Cleaning…" : "Waiting for administrator permission…", normal.Count > 0 ? "" : PermissionHint, indeterminate: normal.Count == 0);
        cleaning = true; Notify();
        Status = "Cleaning…";
        _ = RunClockAsync(timer, clockStop.Token);
        CleanupResult? result = null;
        try
        {
            var progress = new Reporter<CleanupProgress>(step => post(() => { if (cleaning) OnStep(rows, step); }));
            result = await cleaner.CleanAsync(normal, progress, token);
            var notes = new List<string>();
            var declined = false;
            // A clean that was stopped during its own part does not go on to ask for administrator permission.
            if (elevated.Count > 0 && !result.Stopped)
            {
                // The permission prompt and Windows' own tools give no steady output, so the bar keeps moving on its own meanwhile.
                BeginProgress("Waiting for administrator permission…", PermissionHint, indeterminate: true);
                var report = await system.RunAsync(elevated.Select(x => x.Rule.Id).ToList(), progress, token);
                result = result with { FreedBytes = result.FreedBytes + report.Result.FreedBytes, Removed = result.Removed + report.Result.Removed, InUse = result.InUse + report.Result.InUse, Denied = result.Denied + report.Result.Denied, Failed = result.Failed + report.Result.Failed, Stopped = report.Result.Stopped };
                declined = report.Declined;
                notes.AddRange(report.Notes);
            }
            result = result with { Elapsed = timer.Elapsed };
            outcomeNote = Headline(result, declined);
            statusWarn = result.Stopped || declined || result.Denied + result.Failed > 0;
            afterClean = !statusWarn;
            ShowResult(result, notes, declined);
            // A declined prompt or a stop is not a success, whatever the in-process part freed.
            var level = result.Stopped ? ActivityLevel.Info : declined || result.Skipped > 0 ? ActivityLevel.Warning : ActivityLevel.Success;
            var headline = result.Stopped ? $"Cleanup stopped after freeing {ByteSize.Format(result.FreedBytes)}"
                : declined ? $"Cleanup freed {ByteSize.Format(result.FreedBytes)}; administrator permission was declined"
                : $"Cleanup freed {ByteSize.Format(result.FreedBytes)}";
            log.Write(level, ActivityArea.App, headline,
                $"{result.Removed:N0} files removed in {result.Elapsed.TotalSeconds:0.0} s. {result.InUse} in use, {result.Denied} protected, {result.Failed} failed." + (result.HeldBytes > 0 ? $" {ByteSize.Format(result.HeldBytes)} held for undo." : ""));
        }
        catch (OperationCanceledException)
        {
            outcomeNote = "Cleaning stopped"; lastCleanDetail = "Anything already removed stays removed."; lastCleanRows = []; statusWarn = true;
            toasts.Show("clean", ToastKind.Info, "Cleaning stopped", "Anything already removed stays removed.");
        }
        catch (Exception ex)
        {
            outcomeNote = "Cleaning could not finish"; lastCleanDetail = ToastPolicy.Brief(ex.Message); lastCleanRows = []; statusWarn = true;
            toasts.Show("clean", ToastKind.Warning, "Cleaning could not finish", ToastPolicy.Brief(ex.Message));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Cleanup could not finish", ex.Message);
        }
        finally
        {
            clockStop.Cancel();
            progressShown = false; cleaning = false; Notify();
            foreach (var row in rows) row.StateText = "";
            Changed(nameof(CleaningVisibility));
        }
        await RunScanAsync(keepOutcome: true);
    }

    private const string PermissionHint = "Approve the Windows prompt to continue. It may be waiting behind this window.";

    private void BeginProgress(string step, string hint, bool indeterminate)
    {
        CleanStep = step; CleanHint = hint; CleanIndeterminate = indeterminate;
        CleanValue = stepsTotal == 0 ? 0 : stepsDone * 100d / stepsTotal;
        Changed(nameof(CleaningVisibility));
    }

    private void OnStep(IReadOnlyList<CleanupRow> rows, CleanupProgress step)
    {
        var row = rows.FirstOrDefault(x => x.Name == step.Name);
        if (step.Partial)
        {
            // A running tally. A rule already reported as finished can still have a late tally on its way; it must not bring the row back to "Working…".
            if (row is null || row.StateText == "Cleaned") return;
            row.StateText = "Working…";
            BeginProgress($"Cleaning {step.Name}", $"{ByteSize.Format(step.FreedBytes)} freed so far · {step.Removed:N0} files", indeterminate: false);
            return;
        }
        if (step.Starting)
        {
            if (row is not null) row.StateText = "Working…";
            BeginProgress($"Cleaning {step.Name}", step.Detail ?? "Windows is doing this itself and it can take several minutes. Keep TidyWindow open.", indeterminate: true);
            return;
        }
        if (row is not null && row.StateText != "Cleaned") { row.StateText = "Cleaned"; stepsDone = Math.Min(stepsTotal, stepsDone + 1); }
        BeginProgress($"Cleaned {step.Name}", $"{ByteSize.Format(step.FreedBytes)} freed so far", indeterminate: false);
        Status = $"Cleaning · {stepsDone} of {stepsTotal} done";
    }

    private async Task RunClockAsync(Stopwatch timer, CancellationToken stop)
    {
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await tick.WaitForNextTickAsync(stop))
            {
                var elapsed = timer.Elapsed;
                post(() => CleanElapsed = elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours}:{elapsed:mm\\:ss}" : $"{(int)elapsed.TotalMinutes}:{elapsed:ss}");
            }
        }
        catch (OperationCanceledException) { }
    }

    // Files moved to the undo folder free nothing yet, so a clean of only those would read "0 B freed" next to a Success tick.
    // A stop or a declined permission prompt is said in the headline too: "0 B freed" next to a green tick would be the wrong message.
    private static string Headline(CleanupResult result, bool declined) => result.Stopped ? $"Cleaning stopped · {ByteSize.Format(result.FreedBytes)} freed"
        : declined ? $"{ByteSize.Format(result.FreedBytes)} freed · Windows areas not cleaned"
        : result.FreedBytes == 0 && result.HeldBytes > 0 ? ByteSize.Format(result.HeldBytes) + " held for undo" : ByteSize.Format(result.FreedBytes) + " freed";

    private void ShowResult(CleanupResult result, IReadOnlyList<string> resultNotes, bool declined)
    {
        var took = result.Elapsed.TotalMinutes >= 1 ? $"{(int)result.Elapsed.TotalMinutes} min {result.Elapsed.Seconds} s" : $"{result.Elapsed.TotalSeconds:0.0} s";
        var parts = new List<string> { result.Stopped ? $"Stopped after {took}" : $"Finished in {took}" };
        if (result.HeldBytes > 0 && result.FreedBytes > 0) parts.Add($"{ByteSize.Format(result.HeldBytes)} held for 14 days");
        else if (result.HeldBytes > 0) parts.Add("Space is freed when the 14 days are over");
        if (result.InUse > 0) parts.Add(result.InUse == 1 ? "1 file in use, skipped" : $"{result.InUse:N0} files in use, skipped");
        var missed = result.Denied + result.Failed;
        if (missed > 0) parts.Add($"{missed:N0} could not be removed");
        var detail = string.Join(" · ", parts) + (resultNotes.Count > 0 ? "\n" + string.Join("\n", resultNotes) : "");
        // The popup shows the same facts as rows rather than one dotted sentence; only Windows' own notes stay as text under them.
        static string Files(int n) => n == 1 ? "1 file" : $"{n:N0} files";
        var rows = new List<StatItem>();
        if (result.Stopped) rows.Add(new("Result", "Stopped part way", Warn: true));
        if (declined) rows.Add(new("Windows areas", "Not cleaned", Warn: true));
        rows.Add(new("Freed", ByteSize.Format(result.FreedBytes)));
        if (result.HeldBytes > 0) rows.Add(new("Held for undo", ByteSize.Format(result.HeldBytes)));
        rows.Add(new(result.Stopped ? "Ran for" : "Took", took));
        if (result.InUse > 0) rows.Add(new("In use, skipped", Files(result.InUse)));
        if (missed > 0) rows.Add(new("Not removed", Files(missed), Warn: true));
        lastCleanRows = rows;
        lastCleanDetail = string.Join("\n", resultNotes);
        var kind = result.Stopped ? ToastKind.Info : declined || missed > 0 ? ToastKind.Warning : ToastKind.Success;
        toasts.Show("clean", kind, Headline(result, declined), detail, result.HeldBytes > 0 ? "Undo" : "", result.HeldBytes > 0 ? UndoAsync : null, 14);
    }

    public async Task UndoAsync()
    {
        if (Busy || quarantine.Latest() is not { } batch) return;
        cleaning = true; Notify();
        RestoreResult restored;
        try { restored = await Task.Run(() => quarantine.Restore(batch.Id)); }
        // An undo folder a scanner is holding, or one that lost its permissions, is a warning, not the end of the app.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            toasts.Show("clean", ToastKind.Warning, "Undo could not finish", ToastPolicy.Brief(ex.Message));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Cleanup undo could not finish", ex.ToString());
            return;
        }
        finally { cleaning = false; Notify(); }
        var summary = restored.Conflicts > 0 ? $"Restored {restored.Restored:N0} files. {restored.Conflicts:N0} were left held because a file already exists there." : $"Restored {restored.Restored:N0} files.";
        toasts.Show("clean", restored.Conflicts > 0 ? ToastKind.Warning : ToastKind.Success, "Cleanup undone", summary);
        log.Write(ActivityLevel.Info, ActivityArea.App, "Cleanup undone", summary);
        await ScanAsync();
    }

    private void RefreshUndo()
    {
        var batch = quarantine.Latest();
        UndoText = batch is null ? "" : $"{batch.Files:N0} files ({ByteSize.Format(batch.Bytes)}) are held until {(batch.Created + CleanupQuarantine.Retention):d MMM}. Undo puts them back.";
        Changed(nameof(UndoText)); Changed(nameof(UndoVisibility));
    }

    public void Cancel() { work?.Cancel(); }
    public void Dispose()
    {
        AdminPrompts.Changed -= PromptHintsChanged;
        processSubscription?.Dispose();
        processSubscription = null;
        lifetime.Cancel();
        work?.Cancel(); work?.Dispose(); work = null;
        estimateWork?.Cancel(); estimateWork?.Dispose(); estimateWork = null;
    }

    private sealed class Reporter(Action<CleanupFinding> action) : IProgress<CleanupFinding> { public void Report(CleanupFinding value) => action(value); }
    private sealed class Reporter<T>(Action<T> action) : IProgress<T> { public void Report(T value) => action(value); }
}
