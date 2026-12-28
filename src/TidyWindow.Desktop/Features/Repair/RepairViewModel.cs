using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed class RepairRow(RepairFinding finding, Action changed) : ObservableState
{
    // Only what is clearly leftover is ticked for the person; anything that might still be in use is offered, never assumed.
    private bool selected = finding.Level == RepairLevel.Recommended && finding.CanFix;
    public RepairFinding Finding { get; } = finding;
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) changed(); } }
    public string Title => Finding.Title;
    public string Detail => Finding.Detail;
    public string Evidence => Finding.Evidence;
    public Visibility CheckVisibility => Finding.CanFix ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InfoVisibility => Finding.CanFix ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AdminVisibility => Finding.NeedsAdmin ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReviewVisibility => Finding.Level == RepairLevel.Review ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Title}. {Detail}";

    private bool expanded;
    public bool Expanded { get => expanded; set { if (Set(ref expanded, value)) Changed(nameof(ToggleName)); } }
    public string ToggleName => expanded ? L.Format("repair.hide_details_of_2", ("title", Title)) : L.Format("repair.show_details_of_2", ("title", Title));
    /// <summary>What the technical line in the opened row is: a registry key, a place on disk, or otherwise just details.</summary>
    public string EvidenceLabel => Finding.Kind switch
    {
        RepairKind.BrokenEntry or RepairKind.BundleRecord or RepairKind.DeadService => L.Get("repair.registry_key"),
        RepairKind.BrokenShortcut or RepairKind.EmptyFolder or RepairKind.InstallerFiles or RepairKind.DamagedProgram or RepairKind.MissingRuntime => L.Get("repair.location"),
        _ => L.Get("common.details")
    };

    /// <summary>What is wrong, then what the repair does about it.</summary>
    public IReadOnlyList<DrawerLine> Lines =>
    [
        new("AlertCircle", Finding.CanFix ? DrawerTone.Bad : DrawerTone.Warn, FixText.FirstSentence(Detail), Detail),
        new("Wrench", DrawerTone.Muted, Fix)
    ];

    /// <summary>The key, file or product behind the finding.</summary>
    public IReadOnlyList<DrawerPart> Parts
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Evidence)) return [];
            // One path is shown by its last name; several, or a sentence, are shown as they are.
            var (name, where) = Evidence.Contains('\\') && !Evidence.Contains(", ", StringComparison.Ordinal) ? DrawerPart.SplitPath(Evidence) : (Evidence, "");
            return [new("FileText", name, EvidenceLabel, where, Copy: Evidence)];
        }
    }

    private string Fix => Finding switch
    {
        { Kind: RepairKind.PendingRestart } => L.Get("repair.fix_restart"),
        { ProcessId: not null } => L.Get("repair.fix_process"),
        { ServiceDisabled: true } => L.Get("repair.fix_disabled"),
        { ServiceStuck: true } => L.Get("repair.fix_stuck"),
        { Kind: RepairKind.MissingRuntime } => L.Get("repair.fix_runtime"),
        { Kind: RepairKind.DeadService } => L.Get("repair.fix_service"),
        { Pip: not null } => L.Get("repair.fix_pip"),
        { Store: not null } => L.Get("repair.fix_store_app"),
        { Kind: RepairKind.DamagedProgram } => !Finding.CanFix ? L.Get("repair.fix_with_visual_studio") : Finding.Product is null ? L.Get("repair.fix_reinstall") : L.Get("repair.fix_missing_files"),
        { Kind: RepairKind.EmptyFolder } => L.Get("repair.fix_empty_folder"),
        { Shortcuts.Count: > 0 } => L.Get("repair.fix_shortcuts"),
        { Folders.Count: > 0 } => L.Get("repair.fix_folders"),
        { Kind: RepairKind.BrokenEntry or RepairKind.BundleRecord } => Finding.Alive ? L.Get("repair.fix_entry_alive") : L.Get("repair.fix_entry"),
        { Kind: RepairKind.InstallerRecord } => Finding.Alive ? L.Get("repair.fix_record_alive") : L.Get("repair.fix_record"),
        { Kind: RepairKind.MissingPatch } => L.Get("repair.fix_patch"),
        { Kind: RepairKind.DanglingLinks } => L.Get("repair.fix_links"),
        _ => L.Get("repair.fix_lock")
    };
}

/// <summary>What happened to one thing in the last repair, with every step that was tried on the way.</summary>
public sealed class ResultRow(RepairResult result)
{
    public string Title => result.Title;
    public string Summary => result.Summary;
    public string Status => result.Status switch { RepairStatus.Fixed => L.Get("repair.fixed"), RepairStatus.FixedAfterRestart => L.Get("repair.fixed_after_restart"), _ => L.Get("repair.could_not_fix") };
    public string Glyph => result.Status == RepairStatus.NotFixed ? "\uE7BA" : result.Status == RepairStatus.FixedAfterRestart ? "\uE777" : "\uE73E";
    public string Steps => string.Join("\n", result.Steps);
    public IReadOnlyList<StepRow> StepItems => result.Steps.Select(x => new StepRow(x)).ToList();
    public string StepsLabel => L.Plural("repair.steps_tried", result.Steps.Count);
    public Visibility StepsVisibility => result.Steps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Title}: {Status}. {Summary}";
}

/// <summary>One step of a repair, marked when it did not work out so the list reads at a glance.</summary>
public sealed class StepRow(string text)
{
    private static readonly string[] Setbacks = ["could not", "not allowed", "none matches", "does not list", "is not this", "still missing", "still names", "still does not", "nothing there", "none is there", "no setup program", "Windows Installer said:"];
    public string Text => text;
    private bool Problem => Setbacks.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase));
    public Visibility OkVisibility => Problem ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ProblemVisibility => Problem ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class RepairGroup(int order, Func<string> name) : ObservableState
{
    /// <summary>Where the group sits, and which findings it takes, whatever it is called.</summary>
    public int Order { get; } = order;
    public string Name => name();
    public ObservableCollection<RepairRow> Rows { get; } = [];
    private IEnumerable<RepairRow> Fixable => Rows.Where(x => x.Finding.CanFix);

    /// <summary>Ticks or clears every row in the group that can be fixed; a broken bundle can bring dozens of them with it.</summary>
    public bool AllSelected
    {
        get => Fixable.Any() && Fixable.All(x => x.IsSelected);
        set { foreach (var row in Fixable) row.IsSelected = value; Changed(nameof(AllSelected)); }
    }
    public Visibility SelectAllVisibility => Fixable.Count() > 1 ? Visibility.Visible : Visibility.Collapsed;
    public void Refresh() => Changed(nameof(AllSelected));
}

/// <summary>One program in the full list, for removing an entry by hand.</summary>
public sealed class ProgramRow(UninstallEntry entry, IReadOnlyList<string> keys, MsiProduct? repairable = null, bool managedByVisualStudio = false) : ObservableState
{
    private ImageSource? icon;
    public UninstallEntry Entry { get; } = entry;
    public ImageSource? Icon => icon;
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    // Windows Installer products without a registered icon are found through the shortcut or folder they installed; the uninstaller says where that is.
    public IconQuery IconQuery => new(Entry.Name, "", "", Entry.DisplayIcon, Entry.InstallLocation, Entry.UninstallString.Length > 0 ? Entry.UninstallString : Entry.QuietUninstallString, InstallRepair.ProductCode(Entry) ?? "");
    public IReadOnlyList<string> Keys { get; } = keys;
    public string Name => Entry.Name;
    /// <summary>A package another program installs for itself (a Burn bundle's parts): Windows hides it from the list.</summary>
    public bool Hidden => Entry.SystemComponent;
    /// <summary>The Windows Installer product this row can be repaired as, when it still has its saved installer copy.</summary>
    public MsiProduct? RepairProduct { get; } = repairable;
    /// <summary>Programs installed by Visual Studio refuse to run on their own ("use the Visual Studio Installer and select Modify"), so there is nothing to offer for them here.</summary>
    public bool ManagedByVisualStudio { get; } = managedByVisualStudio;
    public Visibility RepairVisibility => RepairProduct is null || ManagedByVisualStudio ? Visibility.Collapsed : Visibility.Visible;
    public string Sub => string.Join(" · ", new[] { Entry.Publisher, Entry.Version, Hidden ? L.Get("repair.hidden_sub_package") : "" }.Where(x => x.Length > 0));
    public string Where => Entry.Key.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase) ? L.Get("repair.just_for_you") : L.Get("repair.all_users");
    public Visibility AdminVisibility => Keys.Any(InstallRepair.IsMachine) ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Name}, {Where}";
    public string RepairAutomationName => L.Format("repair.repair_2", ("name", Name), ("where", Where));
}

public sealed partial class RepairViewModel(IInstallSystem system, RepairService service, RepairHistory history, ActivityLog log, ToastCenter toasts, IconService? iconService = null, Func<Task<string?>>? chooseFolder = null,
    LeftoverScanner? leftoverScanner = null, RecentUninstallStore? recentUninstalls = null) : ObservableState, IDisposable
{
    private readonly IconService icons = iconService ?? IconService.Shared;
    private static string[] GroupOrder => [L.Get("repair.programs_with_damaged_files"), L.Get("repair.programs_windows_still_lists_but_cannot"), L.Get("repair.windows_installer_records"), L.Get("repair.installs_that_got_stuck"), L.Get("repair.shortcuts_and_start_menu_leftovers"), L.Get("repair.leftover_installer_files"), L.Get("repair.dead_services"), L.Get("repair.waiting_on_windows")];
    private readonly CancellationTokenSource lifetime = new();
    // One repair, undo or quarantine change at a time: its own token, linked to the page's, so Stop ends that one and closing the page ends everything.
    private CancellationTokenSource? operation;
    private bool stoppable, stopRequested;
    private IReadOnlyList<ProgramRow> allPrograms = [], everyProgram = [];
    private bool showHidden;
    private IReadOnlyList<MsiProduct> scanProducts = [];
    private bool restartNeeded, allowDownload = true, removeProgramFolders;
    private readonly List<string> installerFolders = [];
    private bool scanning, fixing, scanned, listening, stale;
    /// <summary>The read of the PC that is running now: a change waits for it, so the two never use the installer records at once.</summary>
    private Task? reading;
    private int selectedCount;
    private string query = "";

    public ObservableCollection<RepairGroup> Groups { get; } = [];
    public BulkObservableCollection<ProgramRow> Programs { get; } = new();
    // The Undo and Quarantine lists: each has its own search, filters and sort, and is rebuilt from what is saved on disk.
    private readonly ArchiveState undoState = new("repairs", () => [L.Get("repair.newest_first"), L.Get("repair.oldest_first"), L.Get("repair.most_changes"), L.Get("common.name")]);
    private readonly ArchiveState quarantineState = new("items", () => [L.Get("repair.newest_first"), L.Get("repair.oldest_first"), L.Get("repair.largest"), L.Get("common.name")]);
    private IReadOnlyList<HistoryRow> allHistory = [];
    private IReadOnlyList<QuarantineRow> allQuarantine = [];
    private List<QuarantineRow> shownQuarantine = [];
    private readonly SemaphoreSlim measuring = new(4);
    private bool wired, bulkSelecting;
    private int refreshes;

    public ArchiveState UndoState { get { Wire(); return undoState; } }
    public ArchiveState QuarantineState { get { Wire(); return quarantineState; } }
    public BulkObservableCollection<object> UndoList { get; } = new();
    public BulkObservableCollection<object> QuarantineList { get; } = new();

    private void Wire()
    {
        if (wired) return;
        wired = true;
        undoState.Refiltered += ApplyUndo;
        quarantineState.Refiltered += ApplyQuarantine;
    }
    public BulkObservableCollection<ResultRow> Results { get; } = new();
    /// <summary>Whether a program's original installer may be fetched from WinGet when its own copy is gone.</summary>
    public bool AllowDownload { get => allowDownload; set => Set(ref allowDownload, value); }
    /// <summary>When a program's record is removed, also set aside the program's own folder under Program Files. Off by default: the folder may hold the person's own files. It goes to the Quarantine tab, not the bin.</summary>
    public bool RemoveProgramFolders { get => removeProgramFolders; set => Set(ref removeProgramFolders, value); }

    /// <summary>Also list the packages other programs install for themselves, which Windows hides: one of them can block an install with "another version is already installed".</summary>
    public bool ShowHidden { get => showHidden; set { if (Set(ref showHidden, value)) Relist(); } }
    public Visibility ClearFoldersVisibility => installerFolders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string InstallerFolderText => installerFolders.Count == 0 ? L.Get("repair.no_folder_chosen") : installerFolders.Count == 1 ? installerFolders[0] : L.Plural("repair.folders_chosen", installerFolders.Count);
    public Visibility LocateVisibility => chooseFolder is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Lets the person point at a folder that holds the program's installer, such as Downloads; the repair checks each file there against the program before using it.</summary>
    public async Task LocateInstallerAsync()
    {
        if (chooseFolder is null || Busy) return;
        if (await chooseFolder() is { Length: > 0 } folder && !installerFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) installerFolders.Add(folder);
        Changed(nameof(InstallerFolderText)); Changed(nameof(ClearFoldersVisibility));
    }

    /// <summary>Forgets the folders chosen for the installer.</summary>
    public void ClearInstallerFolders()
    {
        if (Busy) return;
        installerFolders.Clear();
        Changed(nameof(InstallerFolderText)); Changed(nameof(ClearFoldersVisibility));
    }

    public Visibility ResultsVisibility => Results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RestartVisibility => restartNeeded ? Visibility.Visible : Visibility.Collapsed;

    public bool Scanned => scanned;
    public bool Busy => scanning || fixing || (leftovers?.Busy ?? false);
    /// <summary>True while a repair, an undo or a quarantine change is being applied to the PC (a scan does not count): the shell must not close the window then.</summary>
    public bool Changing => fixing;
    /// <summary>The titles of the findings ticked on the Problems tab, for the confirmation before they are fixed.</summary>
    public IReadOnlyList<string> SelectedTitles => SelectedRows().Select(x => x.Title).ToList();
    public bool CanScan => !scanning && !fixing && !(leftovers?.Sweeping ?? false);
    /// <summary>The Undo and Quarantine lists stay usable during a scan.</summary>
    public bool CanChange => !fixing && !(leftovers?.Sweeping ?? false);
    /// <summary>What stops a change from starting. A scan does not: the change waits for it.</summary>
    private bool Working => fixing || (leftovers?.Busy ?? false);
    public bool CanFix => !Busy && selectedCount > 0;
    public string ScanLabel => scanning ? L.Get("repair.scanning") : scanned ? L.Get("repair.scan_again") : L.Get("common.scan");
    public string FixLabel => fixing ? L.Get("repair.fixing") : selectedCount > 0 ? L.Plural("repair.fix_issues_2", selectedCount) : L.Get("repair.fix");
    public string QuarantineTabTitle => allQuarantine.Count > 0 ? L.Format("repair.quarantine_2", ("count", allQuarantine.Count.ToString("N0", L.Culture))) : L.Get("repair.quarantine");
    public string QuarantineTabCount => allQuarantine.Count.ToString("N0", L.Culture);
    public Visibility QuarantineTabCountVisibility => allQuarantine.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string UndoTabTitle => allHistory.Count > 0 ? L.Format("repair.undo_2", ("count", allHistory.Count.ToString("N0", L.Culture))) : L.Get("common.undo");
    public string UndoTabCount => allHistory.Count.ToString("N0", L.Culture);
    public Visibility UndoTabCountVisibility => allHistory.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The scan animation covers a tab only while that tab has nothing to show. A list that is already there stays on screen, greyed out, until the new scan replaces it.</summary>
    public bool ProblemsScanOverlay => scanning && Results.Count == 0 && (Groups.Count == 0 || OnlyWaitingOnWindows);
    public bool ProgramsScanOverlay => scanning && allPrograms.Count == 0;

    // While a repair or undo runs: the page is blurred and says which item, what is happening now, and what already finished.
    private string progressHeading = "", progressCounter = "", progressText = L.Get("repair.getting_started");
    public bool FixOverlay => fixing;
    /// <summary>The label of the Stop button on the progress overlay; empty (no button) when what is running cannot be stopped part way, as an undo, which puts everything back or nothing.</summary>
    public string CancelLabel => fixing && stoppable ? (stopRequested ? L.Get("repair.stopping") : L.Get("common.stop")) : "";
    public string ProgressHeading => progressHeading;
    public string ProgressCounter => progressCounter;
    public string ProgressText => progressText;
    public BulkObservableCollection<string> ProgressSteps { get; } = new();

    private CancellationToken BeginOperation(bool canStop = true)
    {
        operation?.Dispose();
        operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        stale = scanning;
        stoppable = canStop; stopRequested = false;
        return operation.Token;
    }

    /// <summary>Holds a change back until the running scan has finished reading.</summary>
    private async Task WaitForScanAsync(CancellationToken token)
    {
        if (reading is not { IsCompleted: false } running) return;
        progressText = L.Get("repair.finishing_the_scan"); Changed(nameof(ProgressText));
        await Task.WhenAny(running).WaitAsync(token);
        progressText = L.Get("repair.getting_started"); Changed(nameof(ProgressText));
    }

    private void EndOperation()
    {
        var finished = operation;
        operation = null; stoppable = false;
        finished?.Dispose();
        Changed(nameof(CancelLabel));
    }

    /// <summary>Stops what the progress overlay shows: Windows Installer is ended, the item being worked on is reported as not done, and nothing after it is tried. What was already changed can be undone.</summary>
    public void CancelOperation()
    {
        if (!fixing || !stoppable || stopRequested) return;
        stopRequested = true;
        try { operation?.Cancel(); } catch (ObjectDisposedException) { }
        Changed(nameof(CancelLabel));
    }

    private void ShowStopped(string what)
    {
        toasts.Show("repair", ToastKind.Info, L.Get("repair.repair_stopped"), what);
        log.Write(ActivityLevel.Info, ActivityArea.App, "Repair stopped");
    }

    private void ResetProgress()
    {
        progressHeading = ""; progressCounter = ""; progressText = L.Get("repair.getting_started"); ProgressSteps.Reset([]);
        Changed(nameof(ProgressHeading)); Changed(nameof(ProgressCounter)); Changed(nameof(ProgressText));
    }

    private void OnProgress(RepairProgress progress)
    {
        progressHeading = progress.Title;
        progressCounter = progress.Total > 1 && progress.Index > 0 ? L.Format("repair.of", ("index", progress.Index), ("total", progress.Total)) : "";
        if (progress.Doing.Length > 0) progressText = progress.Doing;
        ProgressSteps.Reset(progress.Done);
        Changed(nameof(ProgressHeading)); Changed(nameof(ProgressCounter)); Changed(nameof(ProgressText));
    }
    public Visibility EmptyVisibility => scanned && !scanning && Groups.Count == 0 && Results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdleVisibility => !scanned && !scanning && Results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool WaitingHero => scanned && OnlyWaitingOnWindows;
    private bool OnlyWaitingOnWindows => Results.Count == 0 && Groups.Count > 0 && Groups.All(group => group.Rows.All(row => row.Finding.Kind == RepairKind.PendingRestart));
    public Visibility WaitingVisibility => WaitingHero ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FindingsVisibility => WaitingHero ? Visibility.Collapsed : Visibility.Visible;
    private RepairRow? FirstWaiting => Groups.SelectMany(group => group.Rows).FirstOrDefault(row => row.Finding.Kind == RepairKind.PendingRestart);
    public string WaitingTitle => FirstWaiting?.Title ?? L.Get("repair.windows_is_waiting_for_a_restart");
    public string WaitingDetail => FirstWaiting?.Detail ?? L.Get("repair.an_update_or_install_needs_a_restart_to");
    public string WaitingEvidence => FirstWaiting?.Evidence ?? "";
    public Visibility WaitingEvidenceVisibility => WaitingEvidence.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public EmptyScene ProgramsScene => scanned && allPrograms.Count > 0 && query.Trim().Length > 0 ? EmptyScene.Search : EmptyScene.Shelf;
    public Visibility NoProgramsVisibility => !scanning && Programs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string NoProgramsTitle => !scanned ? L.Get("repair.no_programs_listed_yet") : allPrograms.Count == 0 ? L.Get("repair.no_programs_found") : L.Format("repair.no_programs_match", ("trim", query.Trim()));
    public string NoProgramsDetail => !scanned ? L.Get("repair.press_scan_to_list_what_is_installed") : allPrograms.Count == 0 ? L.Get("repair.press_scan_again_to_refresh_the_list") : L.Get("repair.try_fewer_words_or_tick_show_hidden_sub");

    public string Query { get => query; set { if (Set(ref query, value)) ApplyFilter(); } }

    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(CanScan), nameof(CanChange), nameof(CanFix), nameof(ScanLabel), nameof(FixLabel), nameof(ProblemsScanOverlay), nameof(ProgramsScanOverlay), nameof(FixOverlay), nameof(CancelLabel), nameof(EmptyVisibility), nameof(IdleVisibility), nameof(WaitingVisibility), nameof(FindingsVisibility), nameof(WaitingTitle), nameof(WaitingDetail), nameof(WaitingEvidence), nameof(WaitingEvidenceVisibility), nameof(NoProgramsVisibility), nameof(NoProgramsTitle), nameof(NoProgramsDetail) }) Changed(name);
    }

    private IEnumerable<RepairRow> SelectedRows() => Groups.SelectMany(x => x.Rows).Where(x => x.IsSelected && x.Finding.CanFix);

    private void RowChanged()
    {
        var chosen = SelectedRows().ToList();
        selectedCount = chosen.Count;
        Changed(nameof(CanFix)); Changed(nameof(FixLabel));
        foreach (var group in Groups) group.Refresh();
    }

    public async Task ScanAsync(bool clearResults = false)
    {
        if (scanning || fixing || (leftovers?.Sweeping ?? false) || lifetime.IsCancellationRequested) return;
        if (clearResults) ShowResults([], false);
        scanning = true;
        Notify(); RowChanged();
        RefreshHistory();
        try
        {
            // The first scan lists the programs as soon as they are read, so All programs does not wait for the checks.
            IProgress<(List<ProgramRow> Rows, IReadOnlyList<MsiProduct> Products)> early = new Progress<(List<ProgramRow> Rows, IReadOnlyList<MsiProduct> Products)>(found =>
            {
                if (everyProgram.Count > 0) return;
                (everyProgram, scanProducts) = (found.Rows, found.Products);
                Relist();
            });
            var first = everyProgram.Count == 0;
            RepairScan scan;
            List<ProgramRow> rows;
            do
            {
                while (fixing) await Task.Delay(100, lifetime.Token);
                stale = false;
                // The rows are made here too: telling what can be repaired looks at a file for every program, which is not work for the screen's thread.
                var read = Task.Run(() =>
                {
                    var found = InstallRepair.ScanSettled(system, listed: first ? (entries, products) => early.Report((ListRows(entries, products), products)) : null);
                    return (Scan: found, Rows: ListRows(found.Entries, found.Products));
                }, lifetime.Token);
                reading = read;
                (scan, rows) = await read;
            }
            // Something was changed while this was being read: what it found is out of date.
            while (stale || fixing);
            Show(scan, rows);
            scanned = true;
            var fixable = scan.Findings.Count(x => x.CanFix);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Repair scan finished", $"{scan.Entries.Count} programs checked; {fixable} can be repaired, {scan.Findings.Count(x => x.Level == RepairLevel.Recommended)} of them clearly leftover.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("repair-scan", ToastKind.Warning, L.Get("repair.the_scan_could_not_finish"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Repair scan could not finish", ex.Message);
        }
        finally
        {
            scanning = false; RefreshHistory(); Notify(); RowChanged();
        }
    }

    private void Show(RepairScan scan, List<ProgramRow> rows)
    {
        Groups.Clear();
        foreach (var finding in scan.Findings.OrderBy(x => x.Level).ThenBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            var order = finding.Kind switch
            {
                RepairKind.DamagedProgram or RepairKind.MissingRuntime => 0,
                RepairKind.BrokenEntry => 1,
                RepairKind.InstallerRecord or RepairKind.BundleRecord or RepairKind.DanglingLinks or RepairKind.MissingPatch => 2,
                RepairKind.InstallLock or RepairKind.RunningInstaller or RepairKind.InstallerService => 3,
                RepairKind.BrokenShortcut or RepairKind.EmptyFolder => 4,
                RepairKind.InstallerFiles => 5,
                RepairKind.DeadService => 6,
                _ => 7
            };
            var group = Groups.FirstOrDefault(x => x.Order == order);
            if (group is null)
            {
                group = new RepairGroup(order, () => GroupOrder[order]);
                var position = Groups.TakeWhile(x => x.Order < order).Count();
                Groups.Insert(position, group);
            }
            group.Rows.Add(new RepairRow(finding, RowChanged));
        }
        scanProducts = scan.Products;
        everyProgram = rows;
        if (!listening) { IconService.DarkChanged += ReloadIcons; listening = true; }
        Relist();
    }

    private List<ProgramRow> ListRows(IReadOnlyList<UninstallEntry> entries, IReadOnlyList<MsiProduct> products) => entries
        .Where(x => x.Name.Trim().Length > 0 && !x.IsUpdate)
        .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
        .Select(x => NewRow(x, products)).ToList();

    private ProgramRow NewRow(UninstallEntry entry, IReadOnlyList<MsiProduct> products)
    {
        var product = Repairable(entry, products);
        // Only what Visual Studio installed is worth opening the installer file for; the package itself says whether it refuses to run on its own.
        var refuses = entry.NamedFromVisualStudio || (product is not null && !entry.SystemComponent && entry.FromVisualStudioCache && system.RefusesWithoutVisualStudio(product));
        return new ProgramRow(entry, InstallRepair.RemovalKeys(entry, products), product, refuses);
    }

    /// <summary>The product a list entry stands for, when Windows Installer still has the installer copy it needs to repair it.</summary>
    private MsiProduct? Repairable(UninstallEntry entry, IReadOnlyList<MsiProduct> products)
    {
        var code = InstallRepair.ProductCode(entry);
        return code is null ? null : products.FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(x.LocalPackage) && system.FileExists(x.LocalPackage));
    }

    /// <summary>Lists the programs again: the hidden sub-packages only when asked for.</summary>
    private void Relist()
    {
        allPrograms = showHidden ? everyProgram : everyProgram.Where(x => !x.Hidden).ToList();
        foreach (var row in allPrograms) if (row.Icon is null && icons.TryGet(row.IconQuery, out var cached) && cached is not null) row.SetIcon(cached);
        ApplyFilter(keepPosition: true);
        _ = LoadIconsAsync(allPrograms);
    }

    private void ReloadIcons() => _ = LoadIconsAsync(allPrograms, everyRow: true);

    // Icons arrive a few at a time after the list is up, rows in view first; a program with none keeps the plain app glyph.
    private async Task LoadIconsAsync(IReadOnlyList<ProgramRow> rows, bool everyRow = false)
    {
        var shown = Programs.ToHashSet();
        var queue = rows.Where(x => everyRow || x.Icon is null).OrderBy(x => shown.Contains(x) ? 0 : 1).ToList();
        try { await Task.WhenAll(queue.Select(async row => row.SetIcon(await icons.LoadAsync(row.IconQuery, lifetime.Token)))); }
        catch (OperationCanceledException) { }
    }

    /// <param name="keepPosition">The list is being refreshed under the person, not re-filtered by them: change only the rows that differ, so the scroll position stays.</param>
    private void ApplyFilter(bool keepPosition = false)
    {
        // Best match first; names of programs, so words that merely mean the same are not used.
        var shown = SmartSearch.Rank(allPrograms, query, x => [new(x.Name, 4), new(x.Sub, 2)], related: false);
        if (keepPosition) Programs.Sync(shown, x => x.Entry.Key); else Programs.Reset(shown);
        Changed(nameof(NoProgramsVisibility)); Changed(nameof(NoProgramsTitle)); Changed(nameof(NoProgramsDetail)); Changed(nameof(ProgramsScene));
    }

    /// <summary>Fixes everything ticked on the Problems tab.</summary>
    public async Task FixAsync()
    {
        if (Busy || selectedCount == 0) return;
        var chosen = SelectedRows().Select(x => x.Finding).ToList();
        var title = chosen.Count == 1 ? L.Format("repair.repaired", ("title", chosen[0].Title)) : L.Plural("repair.repaired_issues", chosen.Count);
        await RunAsync(chosen, title, rescan: true);
    }

    /// <summary>Takes one program off the list by hand, with Windows Installer's record when it has one.</summary>
    public async Task RemoveProgramAsync(ProgramRow row)
    {
        if (Working) return;
        var id = "manual:" + row.Entry.Key;
        var code = InstallRepair.ProductCode(row.Entry);
        var products = code is null ? [] : scanProducts.Where(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)).ToList();
        var findings = new List<RepairFinding>();
        if (products.Count > 0)
        {
            // A program Windows Installer knows is removed with its whole record, found in every place, and in every context it is registered in.
            foreach (var product in products)
                findings.Add(new(findings.Count == 0 ? id : $"{id}:{product.Context}", RepairKind.InstallerRecord, row.Name, "", row.Entry.Key, RepairLevel.Review, row.Keys, Footprint: new("product", product.Code, product.Context, product.Sid, [row.Entry.Key]), Product: product, Entry: row.Entry));
        }
        else if (row.Entry.BundleProvider.Length > 0)
            // A Burn bundle (Python, Visual C++ and many more) keeps dependency records that name it, and they go with its entry.
            findings.Add(new(id, RepairKind.BundleRecord, row.Name, "", row.Entry.Key, RepairLevel.Review, row.Keys, Footprint: new("bundle", Keys: [row.Entry.Key]), Entry: row.Entry));
        else
            findings.Add(new(id, RepairKind.BrokenEntry, row.Name, "", row.Entry.Key, RepairLevel.Review, row.Keys, Entry: row.Entry));
        await RunAsync(findings, L.Format("repair.removed_from_the_list", ("name", row.Name)), rescan: true);
    }

    /// <summary>Repairs a working program from the saved copy of its own installer, the way Windows' Repair does. Nothing is removed.</summary>
    public async Task RepairProgramAsync(ProgramRow row)
    {
        if (Working || row.RepairProduct is not { } product) return;
        ResetProgress();
        var token = BeginOperation();
        fixing = true; Notify();
        try
        {
            await WaitForScanAsync(token);
            // Whether the program's own folder may be removed is a choice about removing a record, which a repair in place never does: it is not passed on.
            var result = await service.RepairProgramAsync(product, row.Name, token, new Progress<RepairProgress>(OnProgress), new RepairOptions(allowDownload, installerFolders.ToList()));
            ShowResults([result], result.Status == RepairStatus.FixedAfterRestart);
            if (stopRequested && result.Status == RepairStatus.NotFixed) ShowStopped(L.Format("repair.was_not_repaired_windows_installer_was", ("name", row.Name)));
            else if (result.Status == RepairStatus.NotFixed) toasts.Show("repair", ToastKind.Warning, L.Format("repair.could_not_be_repaired", ("name", row.Name)), ToastCenter.Flat(result.Summary));
            else toasts.Show("repair", ToastKind.Success, L.Format("repair.repaired_2", ("name", row.Name)), result.Status == RepairStatus.FixedAfterRestart ? L.Get("repair.restart_windows_to_finish") : L.Get("repair.see_last_repair_on_the_problems_tab_for"));
            log.Write(result.Status == RepairStatus.NotFixed ? ActivityLevel.Warning : ActivityLevel.Success, ActivityArea.App, $"Repaired {row.Name}", result.Summary + " " + string.Join(" ", result.Steps));
        }
        catch (OperationCanceledException) when (stopRequested && !lifetime.IsCancellationRequested) { ShowStopped(L.Format("repair.was_not_repaired", ("name", row.Name))); }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { toasts.Show("repair", ToastKind.Info, L.Get("repair.administrator_permission_was_declined"), L.Get("repair.nothing_was_changed")); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("repair", ToastKind.Warning, L.Get("repair.the_repair_could_not_finish"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Repair could not finish", ex.ToString());
        }
        finally { EndOperation(); fixing = false; RefreshHistory(); Notify(); }
    }

    private async Task RunAsync(IReadOnlyList<RepairFinding> findings, string title, bool rescan)
    {
        ResetProgress();
        var token = BeginOperation();
        fixing = true; Notify();
        try
        {
            await WaitForScanAsync(token);
            var outcome = await service.FixAsync(findings, title, token, new RepairOptions(allowDownload, installerFolders.ToList(), RemoveProgramFolders: removeProgramFolders), new Progress<RepairProgress>(OnProgress));
            // Nothing is called fixed on a repair's own word: the PC is looked at again first.
            if (outcome.Fixed > 0 && rescan)
            {
                progressText = L.Get("repair.checking_the_result"); Changed(nameof(ProgressText));
                var repaired = outcome;
                outcome = await Task.Run(() => InstallRepair.Verify(system, repaired), CancellationToken.None);
            }
            var batch = outcome.Batch;
            var results = outcome.Results ?? [];
            // A repair that stopped or reported a problem without a failed item still has to say so on the page.
            if ((outcome.Stopped ?? outcome.Problems.FirstOrDefault()) is { } reason && results.All(x => x.Status != RepairStatus.NotFixed))
                results = [.. results, new("unfinished:" + title, title, RepairStatus.NotFixed, reason, [])];
            ShowResults(results, outcome.RestartNeeded);
            var undo = batch is null ? null : (Func<Task>)(() => UndoAsync(batch));
            if (outcome.Stopped is not null)
                // It stopped part way (the prompt was declined, or the window closed) after something had been changed: what was changed is in the Undo tab.
                toasts.Show("repair", ToastKind.Warning, L.Format("repair.of_repaired_before_it_stopped", ("fixed", outcome.Fixed), ("count", findings.Count)), outcome.Stopped + (batch is null ? "" : L.Get("repair.what_was_changed_can_be_undone_from_the")), batch is null ? "" : L.Get("common.undo"), undo, 15);
            else if (outcome.Problems.Count == 0)
                toasts.Show("repair", ToastKind.Success, title, outcome.RestartNeeded ? L.Get("repair.restart_windows_to_finish") : batch is null ? "" : L.Get("repair.you_can_undo_this_any_time_from_the_undo"), batch is null ? "" : L.Get("common.undo"), undo, 12);
            else
                toasts.Show("repair", ToastKind.Warning, L.Format("repair.of_repaired", ("fixed", outcome.Fixed), ("count", findings.Count)), ToastCenter.Flat(string.Join(" ", outcome.Problems)), batch is null ? "" : L.Get("common.undo"), undo, 15);
            log.Write(outcome.Problems.Count == 0 ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, findings.Count == 1 ? $"Repaired {findings[0].Title}" : $"Repaired {findings.Count} leftovers",
                $"{outcome.Fixed} of {findings.Count} repaired. " + (outcome.Stopped ?? "") + string.Join(" ", outcome.Problems) + string.Concat((outcome.Results ?? []).Select(x => $"\n{x.Title}: {x.Status}. " + string.Join(" ", x.Steps))));
        }
        catch (OperationCanceledException) when (stopRequested && !lifetime.IsCancellationRequested) { ShowStopped(L.Get("repair.nothing_was_changed")); }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
        {
            toasts.Show("repair", ToastKind.Info, L.Get("repair.administrator_permission_was_declined"), L.Get("repair.nothing_was_changed"));
            log.Write(ActivityLevel.Info, ActivityArea.App, "Repair stopped", "Administrator permission was declined.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // Whatever went wrong (the helper could not be started, a file was in the way), the page says so and stays usable rather than taking the app down.
            toasts.Show("repair", ToastKind.Warning, L.Get("repair.the_repair_could_not_finish"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Repair could not finish", ex.ToString());
        }
        finally { EndOperation(); fixing = false; RefreshHistory(); Notify(); }
        if (rescan) await ScanAsync();
    }

    public void DismissResults() => ShowResults([], false);

    private void ShowResults(IReadOnlyList<RepairResult> results, bool restart)
    {
        restartNeeded = restart;
        // Only what still needs attention stays on the page; what went well is told by the toast and the activity log.
        Results.Reset(results.Where(x => x.Status != RepairStatus.Fixed).OrderByDescending(x => x.Status == RepairStatus.NotFixed).Select(x => new ResultRow(x)).ToList());
        foreach (var name in new[] { nameof(ResultsVisibility), nameof(RestartVisibility), nameof(EmptyVisibility), nameof(IdleVisibility), nameof(WaitingVisibility), nameof(FindingsVisibility), nameof(ProblemsScanOverlay) }) Changed(name);
    }

    /// <summary>Puts back everything one earlier repair removed. Works for any repair still in the Undo tab, not only the last.</summary>
    public async Task UndoAsync(RepairBatch batch)
    {
        if (Working) return;
        ResetProgress();
        // An undo puts everything back or nothing, so there is no Stop for it once it runs; its token only ends the wait for the permission prompt.
        var token = BeginOperation(canStop: false);
        fixing = true; Notify();
        try
        {
            await WaitForScanAsync(token);
            var outcome = await service.UndoAsync(batch, token, new Progress<RepairProgress>(OnProgress));
            if (outcome.Complete)
            {
                ShowResults([], false);
                leftovers?.DismissSummary();
                var said = new List<string>();
                if (outcome.Restored > 0) said.Add(L.Format("repair.put_back_2", ("describe", HistoryRow.Describe(outcome.Restored, 0))));
                if (outcome.FoldersRestored > 0) said.Add(L.Format("repair.moved_back", ("describe", HistoryRow.Describe(0, 0, 0, 0, outcome.FoldersRestored))));
                if (outcome.ShortcutsRestored > 0) said.Add(L.Format("repair.put_back_2", ("describe", HistoryRow.Describe(0, 0, outcome.ShortcutsRestored))));
                if (outcome.FilesRemoved > 0) said.Add(L.Format("repair.removed_again", ("describe", HistoryRow.Describe(0, outcome.FilesRemoved))));
                toasts.Show("repair", ToastKind.Success, L.Get("repair.undone"), $"{batch.Title}. {string.Join(" and ", said)}.");
                log.Write(ActivityLevel.Info, ActivityArea.App, "Repair undone", batch.Title);
            }
            else
            {
                // Nothing was put back, and the page says exactly which keys stopped it.
                // The same reason for the same key can come up once for every copy of it; it is said once, and the toast carries all of it.
                var problems = outcome.Problems.Distinct().ToList();
                ShowResults([new($"undo:{batch.Id}", batch.Title, RepairStatus.NotFixed, problems[0], problems.Skip(1).Take(12).ToList())], false);
                toasts.Show("repair", ToastKind.Warning, L.Get("repair.the_undo_could_not_finish"), ToastCenter.Flat(string.Join(" ", problems)));
                log.Write(ActivityLevel.Error, ActivityArea.App, "Repair undo could not finish", string.Join(" ", outcome.Problems));
            }
        }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { toasts.Show("repair", ToastKind.Info, L.Get("repair.administrator_permission_was_declined"), L.Get("repair.nothing_was_restored")); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("repair", ToastKind.Warning, L.Get("repair.the_undo_could_not_finish"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Repair undo could not finish", ex.ToString());
        }
        finally { EndOperation(); fixing = false; RefreshHistory(); Notify(); }
        await ScanAsync();
        if (leftovers is { Scanned: true }) _ = ScanLeftoversAsync();
    }

    public Task UndoAsync(HistoryRow row) => UndoAsync(row.Batch);

    /// <summary>Reads the saved repairs again and builds both lists. This happens off the screen thread: a long history is thousands of files.</summary>
    public void RefreshHistory() => _ = RefreshHistoryAsync();

    private static string KeyOf(QuarantineItem item) => $"{item.BatchId}|{item.Kind}|{item.Original}";

    private async Task RefreshHistoryAsync()
    {
        if (lifetime.IsCancellationRequested) return;
        var mine = ++refreshes;
        try
        {
            var (repairs, items) = await Task.Run(() =>
            {
                history.Expire();
                return (history.All().Select(x => new HistoryRow(x)).ToList(), service.Quarantine());
            }, lifetime.Token);
            if (mine != refreshes) return;
            allHistory = repairs;
            // A row that is already on screen keeps its selection and its measured size.
            var before = new Dictionary<string, QuarantineRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in allQuarantine) before.TryAdd(KeyOf(row.Item), row);
            allQuarantine = items.Select(x => before.TryGetValue(KeyOf(x), out var kept) ? kept : new QuarantineRow(x, SelectionChanged)).ToList();
            ApplyUndo();
            ApplyQuarantine();
            _ = MeasureAsync(allQuarantine.Where(x => x.Bytes < 0).ToList());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The saved repairs could not be read", ex.Message);
        }
    }

    private void ApplyUndo()
    {
        var shown = allHistory.Where(x => undoState.Matches(x.Entry)).ToList();
        UndoList.Sync(ArchiveList.Build(shown, undoState.Sort, DateTimeOffset.Now, x => x.Batch.Created, x => x.Weight, x => x.Title, _ => ""), RowKey);
        undoState.Report(allHistory.Count, shown.Count, "");
        Changed(nameof(UndoTabTitle)); Changed(nameof(UndoTabCount)); Changed(nameof(UndoTabCountVisibility));
    }

    private void ApplyQuarantine()
    {
        var shown = allQuarantine.Where(x => quarantineState.Matches(x.Entry)).ToList();
        // What was ticked stays ticked while the list is searched: the count says how many of them the search is hiding.
        shownQuarantine = shown;
        QuarantineList.Sync(ArchiveList.Build(shown, quarantineState.Sort, DateTimeOffset.Now, x => x.Item.Created, x => Math.Max(x.Bytes, 0), x => x.Name,
            group => group.Sum(x => Math.Max(x.Bytes, 0)) is var total and > 0 ? QuarantineRow.Format(total) : ""), RowKey);
        var size = shown.Sum(x => Math.Max(x.Bytes, 0));
        quarantineState.Report(allQuarantine.Count, shown.Count, size > 0 ? QuarantineRow.Format(size) + L.Get("repair.on_disk") : "");
        Changed(nameof(QuarantineTabTitle)); Changed(nameof(QuarantineTabCount)); Changed(nameof(QuarantineTabCountVisibility)); SelectionChanged();
    }

    private static object RowKey(object row) => row is ArchiveHeader header ? "header:" + header.Label : row;

    private async Task MeasureAsync(IReadOnlyList<QuarantineRow> rows)
    {
        if (rows.Count == 0) return;
        try
        {
            await Task.WhenAll(rows.Select(async row =>
            {
                await measuring.WaitAsync(lifetime.Token);
                try
                {
                    var size = row.Item.Folder is { } folder ? await Task.Run(() => FolderSize.Of(folder.Stored), lifetime.Token) : row.Item.Link?.Data is { } data ? data.Length / 4 * 3 : 0;
                    row.SetBytes(Math.Max(size, 0));
                }
                finally { measuring.Release(); }
            }));
            ApplyQuarantine();
        }
        catch (OperationCanceledException) { }
    }

    // ---- Choosing things in the quarantine ----

    public int SelectedCount => allQuarantine.Count(x => x.IsSelected);
    public int HiddenSelectedCount => allQuarantine.Count(x => x.IsSelected && !shownQuarantine.Contains(x));
    public bool CanSelectShown => shownQuarantine.Count > 1;
    public Visibility SelectAllShownVisibility => CanSelectShown ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>All, some or none of what is shown in Quarantine is ticked (null means some).</summary>
    public bool? ShownSelectionState
    {
        get
        {
            var count = shownQuarantine.Count(x => x.IsSelected);
            return count == 0 ? false : count == shownQuarantine.Count ? true : null;
        }
    }

    /// <summary>Ticks or clears every item that is shown, however many a search has narrowed the list to.</summary>
    public bool AllShownSelected
    {
        get => shownQuarantine.Count > 0 && shownQuarantine.All(x => x.IsSelected);
        set
        {
            bulkSelecting = true;
            try { foreach (var row in shownQuarantine) row.IsSelected = value; }
            finally { bulkSelecting = false; }
            SelectionChanged();
        }
    }

    private void SelectionChanged()
    {
        if (bulkSelecting) return;
        Changed(nameof(SelectedCount)); Changed(nameof(AllShownSelected)); Changed(nameof(ShownSelectionState)); Changed(nameof(SelectAllShownVisibility)); Changed(nameof(CanSelectShown)); Changed(nameof(HiddenSelectedCount));
    }

    /// <summary>Clears every tick, including those on items a search is hiding.</summary>
    public void ClearSelection()
    {
        bulkSelecting = true;
        try { foreach (var row in allQuarantine) row.IsSelected = false; }
        finally { bulkSelecting = false; }
        SelectionChanged();
    }

    public Task ResolveSelectedAsync(bool keep) => ResolveAsync(allQuarantine.Where(x => x.IsSelected).ToList(), keep);

    /// <summary>Keeps (puts back where it was) or removes for good the chosen things from the quarantine.</summary>
    public async Task ResolveAsync(IReadOnlyList<QuarantineRow> rows, bool keep)
    {
        if (Working || rows.Count == 0) return;
        ResetProgress();
        var token = BeginOperation();
        fixing = true; Notify();
        var verb = keep ? L.Get("repair.put_back_3") : L.Get("repair.removed_2");
        try
        {
            await WaitForScanAsync(token);
            var outcome = await service.ResolveAsync(rows.Select(x => x.Item).ToList(), keep, token, new Progress<RepairProgress>(OnProgress));
            if (outcome.Problems.Count == 0)
                toasts.Show("repair", ToastKind.Success, keep ? L.Get("repair.put_back") : L.Get("repair.removed_for_good"), rows.Count == 1 ? L.Format("repair.was", ("name", rows[0].Name), ("verb", verb)) : L.Plural("repair.items_were", outcome.Done, ("verb", verb)));
            else
                toasts.Show("repair", ToastKind.Warning, L.Format("repair.of_2", ("done", outcome.Done), ("count", rows.Count), ("verb", verb)), ToastCenter.Flat(string.Join(" ", outcome.Problems)));
            log.Write(outcome.Problems.Count == 0 ? ActivityLevel.Info : ActivityLevel.Warning, ActivityArea.App, keep ? "Quarantine: put back" : "Quarantine: removed", $"{outcome.Done} of {rows.Count} {(keep ? "put back" : "removed")}. " + string.Join(" ", outcome.Problems));
        }
        catch (OperationCanceledException) when (stopRequested && !lifetime.IsCancellationRequested) { ShowStopped(L.Format("repair.what_was_already_stays_that_way_the_rest", ("verb", verb))); }
        catch (OperationCanceledException) { toasts.Show("repair", ToastKind.Info, L.Get("repair.administrator_permission_was_declined"), L.Get("repair.nothing_was_changed")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            toasts.Show("repair", ToastKind.Warning, L.Get("repair.that_could_not_finish"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Quarantine could not finish", ex.Message);
        }
        finally { EndOperation(); fixing = false; RefreshHistory(); Notify(); }
    }

    public Task ResolveAsync(QuarantineRow row, bool keep) => ResolveAsync([row], keep);

    public void Dispose() { IconService.DarkChanged -= ReloadIcons; lifetime.Cancel(); operation?.Dispose(); }
}
