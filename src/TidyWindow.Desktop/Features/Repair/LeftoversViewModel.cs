using System.Collections.ObjectModel;
using System.Runtime.Versioning;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>One thing a removed program left behind, as a row the person can tick. A sure match comes ticked; one to look at first comes unticked with an eye.</summary>
public sealed class LeftoverRow : ObservableState
{
    private readonly Action changed;
    private bool selected, expanded;

    public LeftoverRow(LeftoverFinding finding, Action changed)
    {
        Finding = finding;
        this.changed = changed;
        selected = finding.Confidence == LeftoverConfidence.High;
    }

    public LeftoverFinding Finding { get; }
    public bool IsSelected { get => selected; set { if (Set(ref selected, value)) changed(); } }
    public bool Expanded { get => expanded; set { if (Set(ref expanded, value)) Changed(nameof(ToggleName)); } }

    public string Title => Finding.Kind switch
    {
        LeftoverKind.RegistryValue => Finding.ValueName is { Length: > 0 } name ? LastSegment(name) : LastSegment(Finding.Path),
        LeftoverKind.Shortcut => System.IO.Path.GetFileNameWithoutExtension(Finding.Path),
        _ => LastSegment(Finding.Path)
    };

    /// <summary>Why it is thought to be a leftover: the one thing to weigh before ticking it.</summary>
    public IReadOnlyList<DrawerLine> Lines => Why.Length > 0 ? [new("Info", DrawerTone.Muted, L.Format("drawer.label", ("label", L.Get("repair.why")), ("text", Why)))] : [];
    /// <summary>The folder, shortcut or key itself.</summary>
    public IReadOnlyList<DrawerPart> Parts => [DrawerPart.SplitPath(PathText) is var (name, where) ? new("FileText", name, Kind, where) : new("FileText", PathText)];

    private static string LastSegment(string text) => text.TrimEnd('\\')[(text.TrimEnd('\\').LastIndexOf('\\') + 1)..];

    public string Kind => Finding.Kind switch
    {
        LeftoverKind.Folder => L.Get("repair.folder"),
        LeftoverKind.Shortcut => L.Get("repair.shortcut"),
        LeftoverKind.RegistryValue when Finding.Area == LeftoverArea.RegistryStartup => L.Get("repair.startup"),
        _ => L.Get("repair.registry")
    };

    public string Where => Finding is { Kind: LeftoverKind.RegistryKey, Area: LeftoverArea.RegistrySoftware } && SpecialKey(Finding.Path) is { } special ? special : Finding.Area switch
    {
        LeftoverArea.ProgramFiles => L.Get("repair.program_files"),
        LeftoverArea.AppDataRoaming => "AppData · Roaming",
        LeftoverArea.AppDataLocal => "AppData · Local",
        LeftoverArea.AppDataLocalLow => "AppData · LocalLow",
        LeftoverArea.ProgramData => "ProgramData",
        LeftoverArea.Shortcuts => L.Get("repair.shortcuts_2"),
        LeftoverArea.RegistrySoftware => L.Get("repair.registry_software"),
        LeftoverArea.RegistryStartup => L.Get("repair.registry_startup"),
        LeftoverArea.RegistryUninstall => L.Get("repair.registry_installed_programs"),
        _ => L.Get("repair.registry_compatibility")
    };

    // The two software keys that are not a program's own settings: a browser helper registration and a program's "start it by name" entry.
    private static string? SpecialKey(string path) =>
        path.Contains(@"\NativeMessagingHosts\", StringComparison.OrdinalIgnoreCase) ? L.Get("repair.registry_browser_helper")
        : path.Contains(@"\App Paths\", StringComparison.OrdinalIgnoreCase) ? L.Get("repair.registry_app_paths") : null;

    public string Detail => Finding.Kind == LeftoverKind.Folder && Finding.FileCount > 0 ? $"{Where} · {L.Plural("repair.file_count", Finding.FileCount, ("count", Finding.FileCount.ToString("N0", L.Culture)))}" : Where;
    public string PathText => Finding.ValueName is { Length: > 0 } name ? $"{Finding.Path}  →  {name}" : Finding.Path;
    public string Why => Finding.Signals.Count == 0 ? L.Get("repair.no_reason_recorded") : Finding.Why.Length > 0 ? Finding.Why : L.Get("repair.matched_by_where_it_is");
    public string SizeText => Finding.Kind == LeftoverKind.Folder && Finding.SizeBytes > 0 ? StorageText.Size(Finding.SizeBytes) : "";
    public Visibility SizeVisibility => SizeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool IsUncertain => Finding.Confidence == LeftoverConfidence.Low;
    public Visibility UncertainVisibility => IsUncertain ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReviewVisibility => Finding.Confidence == LeftoverConfidence.High ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AdminVisibility => Finding.NeedsAdmin ? Visibility.Visible : Visibility.Collapsed;
    public bool CanOpen => Finding.Kind is LeftoverKind.Folder or LeftoverKind.Shortcut;
    public Visibility OpenVisibility => CanOpen ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => IsUncertain ? L.Format("repair.uncertain_3", ("title", Title), ("kind", Kind), ("detail", Detail)) : $"{Title}. {Kind}. {Detail}";
    public string ToggleName => expanded ? L.Format("repair.hide_details_of_2", ("title", Title)) : L.Format("repair.show_details_of_2", ("title", Title));
}

/// <summary>The leftovers of one program, together.</summary>
public sealed class LeftoverGroup(string name, Action<LeftoverGroup> changed) : ObservableState
{
    public string Name { get; } = name;
    public ObservableCollection<LeftoverRow> Rows { get; } = [];
    private bool updating;

    public bool AllSelected
    {
        get => Rows.Count > 0 && Rows.All(x => x.IsSelected);
        set
        {
            updating = true;
            foreach (var row in Rows) row.IsSelected = value;
            updating = false;
            Changed(); changed(this);
        }
    }

    public bool Updating => updating;
    public string Total
    {
        get
        {
            var size = Rows.Where(x => x.Finding.Kind == LeftoverKind.Folder).Sum(x => x.Finding.SizeBytes);
            return L.Plural("repair.items", Rows.Count, ("count", Rows.Count.ToString("N0", L.Culture))) + (size > 0 ? $" · {StorageText.Size(size)}" : "");
        }
    }
    public Visibility SelectAllVisibility => Rows.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    public void Refresh() { Changed(nameof(AllSelected)); Changed(nameof(Total)); Changed(nameof(SelectAllVisibility)); }
}

/// <summary>One recently removed app, as a button that sweeps for what it left.</summary>
public sealed class RecentUninstallRow(UninstalledAppFingerprint app)
{
    public UninstalledAppFingerprint App { get; } = app;
    public string Name => App.Name;
    public string DateText { get; } = L.Format("repair.uninstalled_at", ("localDateTime", app.UninstalledAt.LocalDateTime.ToString("d MMM yyyy", L.Culture)));
    public string ToolTip => L.Format("repair.look_for_what_left_behind_removed", ("name", App.Name), ("localDateTime", App.UninstalledAt.LocalDateTime.ToString("g", L.Culture)));
    public string AutomationName => L.Format("repair.sweep", ("name", App.Name));
}

/// <summary>What happened to one leftover that was swept.</summary>
public sealed class LeftoverResultRow(RepairResult result)
{
    public string Title => result.Title;
    public string Summary => result.Summary;
    public string Status => result.Status == RepairStatus.NotFixed ? L.Get("repair.not_swept") : L.Get("repair.swept");
    public string Glyph => result.Status == RepairStatus.NotFixed ? "" : "";
    public string AutomationName => $"{Title}: {Status}. {Summary}";
}

/// <summary>
/// The Leftovers tab of Repair: what the sweeps found, which of it is ticked, and what the last sweep did. Scanning only reads; sweeping goes through the repair service,
/// so everything swept lands in the Quarantine and Undo tabs.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LeftoversViewModel(LeftoverScanner scanner, RecentUninstallStore store, ActivityLog log, ToastCenter toasts,
    Func<IReadOnlyList<LeftoverFinding>, string, CancellationToken, IProgress<RepairProgress>?, Task<RepairOutcome>>? sweeper = null, Func<RepairBatch, Task>? undo = null) : ObservableState
{
    private IReadOnlyList<LeftoverFinding> all = [];
    private bool scanning, sweeping, scanned, showLow, summaryOpen;
    private string query = "", notice = "", summary = "";
    private int selectedCount;
    private long selectedBytes;
    private bool rebuilding;

    public ObservableCollection<LeftoverGroup> Groups { get; } = [];
    public BulkObservableCollection<RecentUninstallRow> RecentUninstalls { get; } = new();
    public BulkObservableCollection<LeftoverResultRow> SweepResults { get; } = new();

    public string LeftoverQuery { get => query; set { if (Set(ref query, value)) Changed(nameof(CanSweepApp)); } }
    public bool ShowLowConfidence { get => showLow; set { if (Set(ref showLow, value)) ApplyLowConfidence(); } }

    public bool Scanning => scanning;
    public bool Sweeping => sweeping;
    public bool Busy => scanning || sweeping;
    public bool Scanned => scanned;
    public bool CanScan => !Busy;
    public bool CanSweepApp => !Busy && query.Trim().Length >= 3;
    public bool CanSweep => !Busy && selectedCount > 0 && sweeper is not null;
    public int SelectedLeftoverCount => selectedCount;
    public long SelectedBytes => selectedBytes;
    public string SelectedLeftoverSizeText => selectedBytes > 0 ? StorageText.Size(selectedBytes) : "";
    public string SweepLabel => sweeping ? L.Get("repair.sweeping") : selectedCount == 0 ? L.Get("repair.sweep_2") : selectedBytes > 0 ? L.Format("repair.sweep_3", ("selectedCount", selectedCount.ToString("N0", L.Culture)), ("size", StorageText.Size(selectedBytes))) : L.Format("repair.sweep_4", ("selectedCount", selectedCount.ToString("N0", L.Culture)));
    public string ScanLabel => scanning ? L.Get("repair.scanning") : scanned ? L.Get("repair.scan_again") : L.Get("repair.scan_leftovers");

    /// <summary>The count of what is shown (sure matches and ones to review), for the tab.</summary>
    public int ShownCount => all.Count(Shown);
    public string LeftoversTabTitle => ShownCount > 0 ? L.Format("repair.leftovers", ("shownCount", ShownCount.ToString("N0", L.Culture))) : L.Get("repair.leftovers_2");
    public int LowCount => all.Count(x => x.Confidence == LeftoverConfidence.Low);
    public string ShowUncertainText => L.Format("repair.show_uncertain", ("lowCount", LowCount.ToString("N0", L.Culture)));
    public string UncertainButtonText => L.Format("repair.uncertain_2", ("lowCount", LowCount.ToString("N0", L.Culture)));
    public Visibility ShowUncertainVisibility => LowCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    private bool HasSummary => summaryOpen;
    public Visibility ResultsVisibility => Groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdleVisibility => !scanned && !scanning && Groups.Count == 0 && !HasSummary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => scanned && !scanning && Groups.Count == 0 && !HasSummary ? Visibility.Visible : Visibility.Collapsed;
    public bool LoadingOverlay => scanning && Groups.Count == 0 && !HasSummary;
    public bool SweepOverlay => sweeping;
    public string NoticeText => notice;
    public string EmptyTitle => notice.Length > 0 ? L.Get("repair.nothing_to_sweep") : L.Get("repair.no_leftovers_found");
    public string EmptyDetail => notice.Length > 0 ? notice : L.Get("repair.nothing_left_behind");
    public Visibility NoticeVisibility => notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string SummaryText => summary;
    public Visibility SummaryVisibility => HasSummary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RecentVisibility => RecentUninstalls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private bool Shown(LeftoverFinding finding) => finding.Confidence != LeftoverConfidence.Low || showLow;

    // ---- Showing results ----

    /// <summary>Replaces what is listed with the findings of one scan.</summary>
    public void Load(IReadOnlyList<LeftoverFinding> findings, string? notice = null)
    {
        all = findings;
        scanned = true;
        this.notice = notice ?? "";
        Rebuild();
    }

    /// <summary>Adds the findings of one removed app to what is listed (the same thing found twice is listed once).</summary>
    public void Merge(IReadOnlyList<LeftoverFinding> findings)
    {
        var ids = findings.Select(x => x.Id).ToHashSet();
        all = [.. all.Where(x => !ids.Contains(x.Id)), .. findings];
        scanned = true;
        notice = "";
        Rebuild();
    }

    private static string GroupNameOf(LeftoverFinding finding) => finding.AppName.Length > 0 ? finding.AppName : L.Get("repair.other");

    private void Rebuild()
    {
        rebuilding = true;
        var kept = all.Where(Shown).GroupBy(GroupNameOf, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x.Any(y => y.Confidence == LeftoverConfidence.High) ? 0 : 1).ThenBy(x => x.Key, StringComparer.CurrentCultureIgnoreCase);
        var keepTicks = Groups.SelectMany(x => x.Rows).ToDictionary(x => x.Finding.Id, x => x.IsSelected);
        Groups.Clear();
        foreach (var set in kept)
        {
            var group = new LeftoverGroup(set.Key, _ => RowChanged());
            foreach (var finding in set.OrderBy(x => x.Confidence).ThenByDescending(x => x.Score).ThenByDescending(x => x.SizeBytes))
            {
                var row = new LeftoverRow(finding, RowChanged);
                if (keepTicks.TryGetValue(finding.Id, out var ticked)) row.IsSelected = ticked;
                group.Rows.Add(row);
            }
            Groups.Add(group);
        }
        rebuilding = false;
        RowChanged();
        Notify();
    }

    // Toggle uncertain rows in place so existing High/Review groups and visual containers are never torn down and recreated.
    private void ApplyLowConfidence()
    {
        rebuilding = true;
        var touched = new List<LeftoverGroup>();
        if (showLow)
        {
            foreach (var set in all.Where(x => x.Confidence == LeftoverConfidence.Low).GroupBy(GroupNameOf, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                var existing = Groups.FirstOrDefault(g => string.Equals(g.Name, set.Key, StringComparison.OrdinalIgnoreCase));
                var group = existing ?? new LeftoverGroup(set.Key, _ => RowChanged());
                foreach (var finding in set.OrderByDescending(x => x.Score).ThenByDescending(x => x.SizeBytes))
                {
                    if (group.Rows.Any(r => r.Finding.Id == finding.Id)) continue;
                    group.Rows.Add(new LeftoverRow(finding, RowChanged));
                }
                if (existing is null)
                {
                    var index = 0;
                    while (index < Groups.Count && (Groups[index].Rows.Any(r => r.Finding.Confidence == LeftoverConfidence.High)
                        || StringComparer.CurrentCultureIgnoreCase.Compare(Groups[index].Name, group.Name) < 0))
                        index++;
                    Groups.Insert(index, group);
                }
                else touched.Add(existing);
            }
        }
        else
        {
            for (var i = Groups.Count - 1; i >= 0; i--)
            {
                var group = Groups[i];
                var removed = false;
                for (var j = group.Rows.Count - 1; j >= 0; j--)
                {
                    if (group.Rows[j].Finding.Confidence == LeftoverConfidence.Low)
                    {
                        group.Rows.RemoveAt(j);
                        removed = true;
                    }
                }
                if (!removed) continue;
                if (group.Rows.Count == 0) Groups.RemoveAt(i);
                else touched.Add(group);
            }
        }
        rebuilding = false;
        UpdateSelection(touched);
        foreach (var name in new[] { nameof(LeftoversTabTitle), nameof(ShownCount), nameof(ResultsVisibility), nameof(IdleVisibility), nameof(EmptyVisibility), nameof(LoadingOverlay) }) Changed(name);
    }

    private void RowChanged() => UpdateSelection(Groups);

    private void UpdateSelection(IEnumerable<LeftoverGroup> refresh)
    {
        if (rebuilding) return;
        var count = 0;
        long bytes = 0;
        foreach (var group in Groups)
            foreach (var row in group.Rows)
                if (row.IsSelected)
                {
                    count++;
                    if (row.Finding.Kind == LeftoverKind.Folder) bytes += row.Finding.SizeBytes;
                }
        selectedCount = count;
        selectedBytes = bytes;
        foreach (var group in refresh) if (!group.Updating) group.Refresh();
        foreach (var name in new[] { nameof(CanSweep), nameof(SweepLabel), nameof(SelectedLeftoverCount), nameof(SelectedBytes), nameof(SelectedLeftoverSizeText) }) Changed(name);
    }

    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(Scanning), nameof(Sweeping), nameof(Scanned), nameof(CanScan), nameof(CanSweepApp), nameof(CanSweep), nameof(ScanLabel), nameof(SweepLabel), nameof(LeftoversTabTitle), nameof(ShownCount),
            nameof(LowCount), nameof(ShowUncertainText), nameof(UncertainButtonText), nameof(ShowUncertainVisibility), nameof(ResultsVisibility), nameof(IdleVisibility), nameof(EmptyVisibility), nameof(LoadingOverlay), nameof(SweepOverlay),
            nameof(NoticeText), nameof(NoticeVisibility), nameof(EmptyTitle), nameof(EmptyDetail), nameof(SummaryText), nameof(SummaryVisibility), nameof(RecentVisibility) }) Changed(name);
    }

    public IReadOnlyList<LeftoverFinding> SelectedFindings() => [.. Groups.SelectMany(x => x.Rows).Where(x => x.IsSelected).Select(x => x.Finding)];

    public void DismissSummary()
    {
        summaryOpen = false;
        foreach (var name in new[] { nameof(SummaryVisibility), nameof(IdleVisibility), nameof(EmptyVisibility), nameof(LoadingOverlay) }) Changed(name);
    }

    public void RefreshRecent()
    {
        RecentUninstalls.Reset(store.Recent().Select(x => new RecentUninstallRow(x)).ToList());
        Changed(nameof(RecentVisibility));
    }

    public void ClearRecentUninstalls()
    {
        store.Clear();
        RefreshRecent();
    }

    // ---- Scanning ----

    /// <summary>The whole-PC sweep: recently removed apps that are still gone, and orphans proved by their own paths.</summary>
    public async Task ScanLeftoversAsync(CancellationToken cancellationToken = default)
    {
        if (Busy) return;
        await ScanAsync(() => scanner.ScanOrphansAsync(store.Recent(), cancellationToken), cancellationToken, null);
    }

    public async Task ScanLeftoversForAppAsync(UninstalledAppFingerprint app, CancellationToken cancellationToken = default)
    {
        if (Busy) return;
        await ScanAsync(() => scanner.ScanForAppAsync(app, cancellationToken), cancellationToken, app.Name);
    }

    /// <summary>Sweeps for an app the person names. One that is still installed is left alone and said so.</summary>
    public async Task ScanLeftoversForQueryAsync(string text, CancellationToken cancellationToken = default)
    {
        var name = text.Trim();
        if (Busy || name.Length < 3) return;
        if (store.Recent().FirstOrDefault(x => LeftoverMatcher.Compact(x.Name) == LeftoverMatcher.Compact(name)) is { } known)
        {
            await ScanLeftoversForAppAsync(known, cancellationToken);
            return;
        }
        summaryOpen = false;
        scanning = true; Notify();
        bool installed;
        try { installed = await Task.Run(() => scanner.IsInstalled(name), cancellationToken); }
        catch (OperationCanceledException) { scanning = false; Notify(); return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { installed = false; }
        scanning = false;
        if (installed)
        {
            Load([], L.Format("repair.still_looks_installed_so_nothing_was", ("name", name)));
            return;
        }
        await ScanAsync(() => scanner.ScanForQueryAsync(name, cancellationToken), cancellationToken, name);
    }

    private async Task ScanAsync(Func<Task<LeftoverScanResult>> scan, CancellationToken cancellationToken, string? app)
    {
        var what = app is null ? "Leftover scan" : $"Leftover scan for {app}";
        summaryOpen = false;
        scanning = true; Notify();
        try
        {
            var result = await scan();
            Load(result.Findings, result.Findings.Count == 0 && app is not null ? L.Format("repair.nothing_left_behind_by_was_found", ("app", app)) : null);
            var shown = result.Shown.Count;
            log.Write(ActivityLevel.Info, ActivityArea.App, what + " finished", $"{shown} {(shown == 1 ? "item" : "items")} found" + (result.Findings.Count > shown ? $", {result.Findings.Count - shown} more uncertain." : "."));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("leftovers-scan", ToastKind.Warning, L.Get("repair.the_scan_could_not_finish"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, what + " could not finish", ex.Message);
        }
        finally { scanning = false; RefreshRecent(); Notify(); }
    }

    /// <summary>Puts the leftovers a just-finished uninstall found into the list, ready to look over.</summary>
    public void LoadPostUninstallFindings(UninstalledAppFingerprint app, LeftoverScanResult result)
    {
        var shown = result.Shown;
        if (shown.Count == 0) return;
        Merge(shown);
        RefreshRecent();
        log.Write(ActivityLevel.Info, ActivityArea.App, $"Leftovers found for {app.Name}", $"{shown.Count} {(shown.Count == 1 ? "item" : "items")} left behind.");
    }

    // ---- Sweeping ----

    /// <summary>Sweeps what is ticked. Only what was swept leaves the list, and it is in Quarantine and Undo from then on.</summary>
    public async Task<RepairOutcome?> SweepAsync(CancellationToken cancellationToken, IProgress<RepairProgress>? progress)
    {
        var chosen = SelectedFindings();
        if (chosen.Count == 0 || sweeper is null || Busy) return null;
        sweeping = true; Notify();
        RepairOutcome? outcome = null;
        var title = chosen.Select(x => x.AppName).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: 1 } one ? L.Format("repair.swept_leftovers_of", ("one", one[0])) : L.Plural("repair.swept_leftovers", chosen.Count, ("count", chosen.Count.ToString("N0", L.Culture)));
        try
        {
            outcome = await sweeper(chosen, title, cancellationToken, progress);
            Absorb(chosen, outcome, title);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { toasts.Show("leftovers-sweep", ToastKind.Info, L.Get("repair.administrator_permission_was_declined"), L.Get("repair.nothing_was_changed")); }
        catch (OperationCanceledException) { toasts.Show("leftovers-sweep", ToastKind.Info, L.Get("repair.sweep_stopped"), L.Get("repair.nothing_was_changed")); }
        catch (Exception ex)
        {
            toasts.Show("leftovers-sweep", ToastKind.Warning, L.Get("repair.the_sweep_could_not_finish"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Leftover sweep could not finish", ex.ToString());
        }
        finally { sweeping = false; Notify(); }
        return outcome;
    }

    private void Absorb(IReadOnlyList<LeftoverFinding> chosen, RepairOutcome outcome, string title)
    {
        var results = outcome.Results ?? [];
        var gone = results.Where(x => x.Status != RepairStatus.NotFixed).Select(x => x.Id).ToHashSet();
        all = [.. all.Where(x => !gone.Contains(x.Id))];
        // The page keeps only what still needs attention; a sweep that went well is told by the toast and the activity log.
        var attention = results.Where(x => x.Status != RepairStatus.Fixed).OrderByDescending(x => x.Status == RepairStatus.NotFixed).ToList();
        SweepResults.Reset(attention.Select(x => new LeftoverResultRow(x)).ToList());
        summaryOpen = attention.Count > 0 || outcome.Stopped is not null || outcome.Problems.Count > 0;
        summary = outcome.Summary ?? L.Format("repair.of_swept", ("fixed", outcome.Fixed), ("count", chosen.Count));
        if (outcome.Stopped is not null) summary += " " + outcome.Stopped;
        else if (attention.Count == 0 && outcome.Problems.Count > 0) summary += " " + string.Join(" ", outcome.Problems);
        Rebuild();
        var batch = outcome.Batch;
        var undoNow = batch is null || undo is null ? null : (Func<Task>)(() => undo(batch));
        if (outcome.Stopped is not null)
            toasts.Show("leftovers-sweep", ToastKind.Warning, L.Format("repair.of_swept_before_it_stopped", ("fixed", outcome.Fixed), ("count", chosen.Count)), outcome.Stopped + (batch is null ? "" : L.Get("repair.what_was_swept_can_be_undone_from_the")), batch is null ? "" : L.Get("common.undo"), undoNow, 15);
        else if (outcome.Problems.Count == 0)
            toasts.Show("leftovers-sweep", ToastKind.Success, title, summary, batch is null ? "" : L.Get("common.undo"), undoNow, 12);
        else
            toasts.Show("leftovers-sweep", ToastKind.Warning, L.Format("repair.of_swept_2", ("fixed", outcome.Fixed), ("count", chosen.Count)), ToastCenter.Flat(string.Join(" ", outcome.Problems)), batch is null ? "" : L.Get("common.undo"), undoNow, 15);
        log.Write(outcome.Problems.Count == 0 ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, $"Swept {chosen.Count:N0} leftovers",
            (outcome.Summary ?? $"{outcome.Fixed} of {chosen.Count} swept.") + (outcome.Stopped is null ? "" : " " + outcome.Stopped) + string.Concat(results.Select(x => $"\n{x.Title}: {x.Status}. {x.Summary}")));
    }
}
