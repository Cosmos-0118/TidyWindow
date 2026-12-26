using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum BackgroundTab { Telemetry, Ai, Optional, Changes }
public enum BackgroundFilter { All, Running, On, Off }

/// <param name="pageBusy">Whether the page is in the middle of a change. Every switch waits for it, so a second flip cannot be lost while the first is still being made.</param>
public sealed class BackgroundRow(BackgroundEntry entry, Func<bool>? pageBusy = null) : ObservableState
{
    private BackgroundEntry current = entry;
    private bool busy, expanded, reverted;
    private IReadOnlyList<DrawerLine>? lines;
    private IReadOnlyList<DrawerPart>? parts;

    public BackgroundEntry Entry => current;
    public string Id => current.Id;
    public string Name => current.Item.DisplayName();
    // Two-way only so the switch stays attached to this value after the person flips it; the change itself is made by the page, and the switch snaps to the real state when this is raised.
    public bool Enabled { get => current.On; set { } }
    public bool CanToggle => current.CanChange && !busy && pageBusy?.Invoke() != true;
    public int PresentTargetCount => current.Targets.Count(x => x.Present);
    public Visibility CustomizeVisibility => PresentTargetCount > 1 ? Visibility.Visible : Visibility.Collapsed;
    public bool CanCustomize => PresentTargetCount > 1 && !busy && pageBusy?.Invoke() != true;
    public string CustomizeName => L.Format("quiet.customize_parts_of", ("name", Name));
    public bool Busy { get => busy; set { if (Set(ref busy, value)) { Changed(nameof(CanToggle)); Changed(nameof(CanCustomize)); } } }
    /// <summary>The page started or finished a change; the switch follows.</summary>
    public void PageBusyChanged() { Changed(nameof(CanToggle)); Changed(nameof(CanCustomize)); }
    // Items that are off stay in the list, but step back so the ones still active are easy to spot.
    public double Dim => current.On ? 1 : 0.7;

    public string Glyph => GlyphFor(current.Item);

    /// <summary>The icon the catalog gives an item, or one for its group when it names none.</summary>
    public static string GlyphFor(BackgroundItem item) => char.ConvertFromUtf32(int.TryParse(item.Icon, System.Globalization.NumberStyles.HexNumber, null, out var code) ? code : item.Group switch
    {
        BackgroundGroup.Telemetry => 0xE774,
        BackgroundGroup.Ai => 0xE7B3,
        _ => 0xE713
    });

    /// <summary>What it does, in a few words.</summary>
    public string Sub => current.Item.DisplayBrief();
    /// <summary>The part of Windows it belongs to, in a column of its own.</summary>
    public string Area => current.Item.Topic.Length > 0 ? CatalogLocalization.BackgroundTopic(current.Item.Topic) : "";

    /// <summary>What it is made of ("2 services, 1 scheduled task"), so a search for a kind still finds it. The opened row lists the parts themselves.</summary>
    public string Contents
    {
        get
        {
            var present = current.Targets.Where(x => x.Present).Select(x => x.Target.Kind).ToList();
            var pieces = new List<string>();
            void Add(BackgroundTargetKind kind, string one, string many) { var n = present.Count(x => x == kind); if (n > 0) pieces.Add(n == 1 ? $"1 {one}" : $"{n} {many}"); }
            Add(BackgroundTargetKind.Service, "service", "services");
            Add(BackgroundTargetKind.Task, L.Get("quiet.scheduled_task"), L.Get("quiet.scheduled_tasks"));
            Add(BackgroundTargetKind.Policy, L.Get("quiet.windows_setting"), L.Get("quiet.windows_settings"));
            return string.Join(", ", pieces);
        }
    }

    public string Note => current.On ? current.Lock ?? "" : "";
    public Visibility LockVisibility => current.On && current.Lock is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVisibility => current.On && current.Lock is not null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RunningVisibility => current.Running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WakeVisibility => current.WakesPc ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PartlyVisibility => current.On && !current.FullyOn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RevertedVisibility => reverted && current.FullyOn ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => L.Format("quiet.is_allowed_in_the_background", ("name", Name));
    public string DetailsName => L.Format("quiet.details_for", ("name", Name));

    /// <summary>TidyWindow turned this off earlier and something has switched it back on, as a Windows update sometimes does.</summary>
    public bool Reverted { get => reverted; set { if (Set(ref reverted, value)) Changed(nameof(RevertedVisibility)); } }

    public bool Expanded => expanded;
    public void ToggleDetails() { expanded = !expanded; Changed(nameof(Expanded)); }

    /// <summary>What the opened row says: what it is, whether it can go, and anything unusual.</summary>
    public IReadOnlyList<DrawerLine> Lines => lines ??= BuildLines();
    /// <summary>The services, tasks and settings it is made of, and how each one stands.</summary>
    public IReadOnlyList<DrawerPart> Parts => parts ??= current.Targets.Where(x => x.Present).Select(Part).ToList();

    // The lines are kept once they are built, so a new language has to build them again.
    protected override void Relocalize() { lines = null; parts = null; base.Relocalize(); }

    // The row itself already says what the item does in a few words, so the opened row adds the whole explanation, and the short version leaves it out.
    private List<DrawerLine> BuildLines()
    {
        var item = current.Item;
        var careful = item.Risk == BackgroundRisk.Careful;
        var list = new List<DrawerLine> { new("Info", DrawerTone.Muted, "", item.DisplaySummary()) };
        if (current.On && current.Lock is { } rule)
        {
            list.Add(new("Lock", DrawerTone.Muted, L.Format("drawer.locked", ("text", FixText.FirstSentence(rule))), L.Format("drawer.locked", ("text", rule))));
            list.Add(new("Info", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("quiet.if_you_turn_it_off")), ("text", item.DisplayEffect()))));
        }
        else
        {
            var (icon, tone) = !current.On ? ("Power", DrawerTone.Muted) : !current.FullyOn ? ("Partly", careful ? DrawerTone.Warn : DrawerTone.Good) : careful ? ("Warning", DrawerTone.Warn) : ("CircleCheck", DrawerTone.Good);
            list.Add(new(icon, tone, Verdict(item.DisplayEffectBrief(), careful), Verdict(item.DisplayEffect(), careful)));
        }
        if (current.WakesPc) list.Add(new("Zap", DrawerTone.Warn, L.Get("quiet.line_wakes")));
        if (item.Processes.Length > 0) list.Add(new("Monitor", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("quiet.seen_as")), ("text", string.Join(", ", item.Processes)))));
        list.Add(new("Shield", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("quiet.changes")), ("text", L.Get("quiet.settings_for_every_user_of_this_pc_needs")))));
        return list;
    }

    private string Verdict(string text, bool careful) => !current.On ? L.Format("drawer.is_off", ("text", text))
        : !current.FullyOn ? L.Format("drawer.partly", ("text", text))
        : careful ? L.Format("drawer.care", ("text", text)) : L.Format("drawer.safe", ("text", text));

    // The process id is what Task Manager's Details tab shows, so a person can find exactly what is running. Services often share one process.
    private static DrawerPart Part(BackgroundTargetState state)
    {
        var target = state.Target;
        var (icon, kind) = target.Kind switch
        {
            BackgroundTargetKind.Service => ("Server", L.Get("quiet.service")),
            BackgroundTargetKind.Task => ("Clock", L.Get("quiet.task")),
            _ => ("Sliders", L.Get("quiet.setting"))
        };
        var (name, where) = target.Kind switch
        {
            BackgroundTargetKind.Task => DrawerPart.SplitPath(target.Name),
            BackgroundTargetKind.Policy => (target.Name, @"HKLM\" + target.Key),
            _ => (target.Name, state.Running && state.ProcessId > 0 ? $"PID {state.ProcessId}" : "")
        };
        var copy = target.Kind == BackgroundTargetKind.Policy ? $@"HKLM\{target.Key}\{target.Name}" : target.Name;
        return new(icon, name, kind, where, !state.On ? L.Get("quiet.off") : state.Running ? L.Get("quiet.running") : "", Good: state.On && state.Running, Copy: copy);
    }

    public void Update(BackgroundEntry updated)
    {
        current = updated; lines = null; parts = null;
        foreach (var name in new[]
        {
            nameof(Enabled), nameof(Entry), nameof(Sub), nameof(RunningVisibility), nameof(WakeVisibility), nameof(CanToggle), nameof(CanCustomize), nameof(CustomizeVisibility), nameof(Dim), nameof(Lines), nameof(Parts), nameof(Note),
            nameof(LockVisibility), nameof(ToggleVisibility), nameof(PartlyVisibility), nameof(RevertedVisibility)
        }) Changed(name);
    }
}

public sealed class BackgroundChangeRow(BackgroundChange change, string glyph, IconQuery? query) : ObservableState
{
    private ImageSource? icon;
    public BackgroundChange Change { get; } = change;
    /// <summary>The app's own icon when one is found, else the same category icon the item has in its list.</summary>
    public ImageSource? Icon => icon;
    public string Glyph { get; } = glyph;
    public IconQuery? IconQuery { get; } = query;
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    public string Name => Change.Name;
    public string Sub => L.Format("quiet.turned_off_2", ("toLocalTime", Change.When.ToLocalTime().ToString("d MMM yyyy, h:mm tt", L.Culture)));
    public string AutomationName => L.Format("quiet.turn_back_on_2", ("name", Name));
}

public sealed class BackgroundViewModel(IBackgroundSystem system, IReadOnlyList<BackgroundItem> catalog, BackgroundManager manager, ActivityLog log, ToastCenter toasts, IconService? iconService = null, IProcessMonitor? processMonitor = null) : ObservableState, IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    // While the page shows, the services behind it are followed by Windows' own change notifications; scheduled tasks, which have none, by the shared process monitor.
    private ServiceStatusWatcher? serviceWatcher;
    private IDisposable? processSubscription;
    private bool pageActive, runningDirty, refreshingRunning;
    private readonly IconService icons = iconService ?? IconService.Shared;
    private bool scanning, scanned, working, listening;
    private string query = "", checkedAt = "";
    private BackgroundTab tab = BackgroundTab.Telemetry;
    private BackgroundFilter filter = BackgroundFilter.All;
    private IReadOnlyList<BackgroundRow> all = [];
    private int notOnThisPc;

    /// <summary>The rows of the open tab, already narrowed by the search and the On/Off filter.</summary>
    public BulkObservableCollection<BackgroundRow> Rows { get; } = new();
    public BulkObservableCollection<BackgroundChangeRow> Changes { get; } = new();
    /// <summary>The Turned off list as shown: what its search matches. <see cref="Changes"/> keeps everything, so the count and the button that undoes all of it never depend on a search.</summary>
    public BulkObservableCollection<BackgroundChangeRow> ShownChanges { get; } = new();
    private string changesQuery = "";
    public string ChangesQuery { get => changesQuery; set { if (Set(ref changesQuery, value)) FilterChanges(); } }
    public Visibility NoChangeMatchesVisibility => Changes.Count > 0 && ShownChanges.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    private void FilterChanges()
    {
        ShownChanges.Reset(SmartSearch.Rank(Changes.ToList(), changesQuery, x => [new(x.Name, 4), new(x.Sub, 2), .. x.Change.Saved.Select(s => new SearchField(s.Name, 1))], related: false));
        Changed(nameof(NoChangeMatchesVisibility));
    }

    public bool Scanned => scanned;
    public bool Busy => scanning || working;
    public bool CanScan => !Busy;
    public bool CanRestore => !Busy && Changes.Count > 0;
    public string ScanLabel => scanning ? L.Get("quiet.checking") : L.Get("common.refresh");
    public string CheckedText => checkedAt;
    public bool ScanOverlay => scanning && all.Count == 0;

    public string TelemetryCount => Count(BackgroundGroup.Telemetry);
    public string AiCount => Count(BackgroundGroup.Ai);
    public string OptionalCount => Count(BackgroundGroup.Optional);
    public string ChangesCount => Changes.Count.ToString("N0");
    private string Count(BackgroundGroup group) => scanned ? all.Count(x => x.Entry.Item.Group == group).ToString("N0") : "–";

    public string TabNote => tab switch
    {
        BackgroundTab.Telemetry => L.Get("quiet.diagnostic_and_usage_data_sent_to"),
        BackgroundTab.Ai => L.Get("quiet.features_that_watch_your_screen_or_run_ai"),
        BackgroundTab.Optional => L.Get("quiet.features_many_people_never_use_each_one"),
        _ => L.Get("quiet.everything_tidywindow_has_turned_off_is")
    };

    /// <summary>The name of the open tab, for the heading in the page's (i) note.</summary>
    public string TabTitle => tab switch
    {
        BackgroundTab.Telemetry => L.Get("quiet.telemetry"),
        BackgroundTab.Ai => L.Get("quiet.windows_ai"),
        BackgroundTab.Optional => L.Get("quiet.optional"),
        _ => L.Get("quiet.turned_off")
    };

    public Visibility ListVisibility => tab == BackgroundTab.Changes ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ChangesVisibility => tab == BackgroundTab.Changes ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => scanned && tab != BackgroundTab.Changes && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoChangesVisibility => Changes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public EmptyScene Scene => query.Length > 0 ? EmptyScene.Search : EmptyScene.Sleep;
    public string EmptyTitle => query.Length > 0 ? L.Get("quiet.no_matches") : filter switch { BackgroundFilter.Running => L.Get("quiet.nothing_is_running"), BackgroundFilter.On => L.Get("quiet.nothing_is_allowed"), BackgroundFilter.Off => L.Get("quiet.nothing_is_turned_off"), _ => L.Get("quiet.nothing_here_on_this_pc") };
    public string EmptyText => query.Length > 0 ? L.Get("quiet.try_a_different_name_or_the_name_you_saw") : filter switch
    {
        BackgroundFilter.Running => L.Get("quiet.none_of_the_items_in_this_list_is_running"),
        BackgroundFilter.On => L.Get("quiet.everything_in_this_list_is_already_turned"),
        BackgroundFilter.Off => L.Get("quiet.everything_in_this_list_is_still_allowed"),
        _ => L.Get("quiet.none_of_these_features_exist_on_this_pc")
    };

    public string FooterNote => L.Get("quiet.footer_note") + (notOnThisPc > 0 ? " " + L.Plural("quiet.more_not_on_this_pc", notOnThisPc) : "");

    // Turned off by TidyWindow earlier and switched back on since, such as by a Windows update. Only those that can be changed again are offered.
    private IReadOnlyList<BackgroundRow> RevertedRows => all.Where(x => x.Reverted && x.Entry.FullyOn && x.Entry.CanChange).ToList();
    public int RevertedCount => RevertedRows.Count;
    public Visibility RevertedVisibility => RevertedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RevertedTitle => L.Plural("quiet.windows_turned_items_back_on", RevertedCount, ("count", RevertedCount.ToString("N0", L.Culture)));
    public bool CanTurnOffAgain => !Busy && RevertedCount > 0;

    /// <summary>What "Turn off safe items" would switch off in the open tab: allowed to run, can be changed, and not marked Careful. The search and filter do not narrow it, so the person always sees the whole set.</summary>
    public IReadOnlyList<BackgroundRow> SafeRows
    {
        get
        {
            if (tab == BackgroundTab.Changes) return [];
            var group = tab switch { BackgroundTab.Telemetry => BackgroundGroup.Telemetry, BackgroundTab.Ai => BackgroundGroup.Ai, _ => BackgroundGroup.Optional };
            return all.Where(x => x.Entry.Item.Group == group && x.Entry.Item.Risk == BackgroundRisk.Safe && x.Entry.On && x.Entry.CanChange).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    public string SafeLabel => SafeRows.Count > 0 ? L.Format("quiet.turn_off_safe_items_2", ("count", SafeRows.Count.ToString("N0", L.Culture))) : L.Get("quiet.turn_off_safe_items");
    public bool CanTurnOffSafe => !Busy && SafeRows.Count > 0;
    public Visibility SafeVisibility => tab == BackgroundTab.Changes ? Visibility.Collapsed : Visibility.Visible;

    public string Query { get => query; set { if (Set(ref query, value)) ApplyFilter(); } }
    public BackgroundTab Tab { get => tab; set { if (Set(ref tab, value)) ApplyFilter(); } }
    public BackgroundFilter Filter { get => filter; set { if (Set(ref filter, value)) ApplyFilter(); } }

    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(CanScan), nameof(CanRestore), nameof(CanTurnOffAgain), nameof(CanTurnOffSafe), nameof(ScanLabel), nameof(ScanOverlay), nameof(EmptyVisibility) }) Changed(name);
        foreach (var row in all) row.PageBusyChanged();
        // What was seen while a change was being made is looked at now.
        if (!Busy && runningDirty && pageActive) { runningDirty = false; _ = RefreshRunningAsync(); }
    }

    // ---- What is running, live ----

    /// <summary>The page is shown or hidden. Only while it is shown is anything followed, and the marks catch up with whatever changed while it was away.</summary>
    public void SetPageActive(bool active)
    {
        if (pageActive == active) return;
        pageActive = active;
        if (!active) { StopFollowing(); return; }
        if (!scanned) return;
        StartFollowing();
        _ = RefreshRunningAsync();
    }

    private void StartFollowing()
    {
        StopFollowing();
        if (processMonitor is null || !pageActive || lifetime.IsCancellationRequested) return;
        var present = all.SelectMany(x => x.Entry.Targets).Where(x => x.Present).ToList();
        var services = present.Where(x => x.Target.Kind == BackgroundTargetKind.Service).Select(x => x.Target.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (services.Count > 0)
        {
            var watcher = new ServiceStatusWatcher(services, watchDatabase: false);
            watcher.Changed += RunningChanged;
            serviceWatcher = watcher;
        }
        if (present.Any(x => x.Target.Kind == BackgroundTargetKind.Task)) processSubscription = processMonitor.Subscribe(snapshot => RunningChanged());
    }

    private void StopFollowing()
    {
        processSubscription?.Dispose();
        processSubscription = null;
        var watcher = serviceWatcher;
        serviceWatcher = null;
        if (watcher is null) return;
        watcher.Changed -= RunningChanged;
        watcher.Dispose();
    }

    // Raised on a thread-pool thread; the list is only touched on the interface thread.
    private void RunningChanged() => ui?.TryEnqueue(() => { if (pageActive && !lifetime.IsCancellationRequested) _ = RefreshRunningAsync(); });

    /// <summary>
    /// Reads again only which services and tasks are running, and puts that on the rows that have it. The service keys in the registry are not read again, and the list is
    /// only re-sorted if some row's answer really changed, so it keeps its scroll position.
    /// </summary>
    public async Task RefreshRunningAsync()
    {
        if (!scanned || !pageActive || lifetime.IsCancellationRequested) return;
        if (Busy || refreshingRunning) { runningDirty = true; return; }
        refreshingRunning = true;
        try
        {
            var rows = all;
            var entries = rows.Select(x => x.Entry).ToList();
            var fresh = await Task.Run(() => BackgroundScan.RefreshRunning(system, entries), lifetime.Token);
            // A scan that finished meanwhile replaced the rows; what was read belongs to the old ones.
            if (!ReferenceEquals(rows, all) || fresh.Count != rows.Count) return;
            var changed = false;
            for (var i = 0; i < rows.Count; i++)
            {
                var merged = WithRunning(rows[i].Entry, fresh[i]);
                if (ReferenceEquals(merged, rows[i].Entry)) continue;
                changed |= merged.Running != rows[i].Entry.Running;
                rows[i].Update(merged);
            }
            if (changed) ApplyFilter(keepPosition: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Running state could not be read", ex.Message);
        }
        finally
        {
            refreshingRunning = false;
            if (runningDirty && !Busy && pageActive) { runningDirty = false; _ = RefreshRunningAsync(); }
        }
    }

    // Only the running marks of the fresh read are taken; the rest of the row (on or off, locks) stays as the page last knew it, so a change made meanwhile is not undone.
    private static BackgroundEntry WithRunning(BackgroundEntry current, BackgroundEntry fresh)
    {
        if (current.Targets.Count != fresh.Targets.Count) return current;
        var changed = false;
        var targets = new List<BackgroundTargetState>(current.Targets.Count);
        for (var i = 0; i < current.Targets.Count; i++)
        {
            var state = current.Targets[i];
            var next = state.Present ? state with { Running = fresh.Targets[i].Running, ProcessId = fresh.Targets[i].ProcessId } : state;
            changed |= next != state;
            targets.Add(next);
        }
        return !changed ? current : current with { Running = targets.Any(x => x.Present && x.Running), Targets = targets };
    }

    public async Task ScanAsync()
    {
        if (Busy || lifetime.IsCancellationRequested) return;
        scanning = true; Notify();
        try
        {
            var scan = await Task.Run(() => BackgroundScan.Run(system, catalog), lifetime.Token);
            all = scan.Entries.Select(x => new BackgroundRow(x, () => Busy)).ToList();
            notOnThisPc = scan.NotOnThisPc;
            scanned = true;
            foreach (var change in manager.History.All())
            {
                // Gone from this PC (a Windows feature was removed): nothing to turn back on.
                if (all.FirstOrDefault(x => x.Id == change.Id) is { } row) { row.Reverted = row.Entry.FullyOn; continue; }
                // The scan itself succeeded; a record that cannot be dropped right now is tried again next time.
                try { manager.History.Remove(change.Id); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Background history could not be tidied", $"{change.Name}: {ex.Message}"); }
            }
            checkedAt = L.Format("quiet.checked", ("now", DateTime.Now.ToString("h:mm tt", L.Culture)));
            ApplyFilter(keepPosition: true);
            RefreshChanges();
            if (pageActive) StartFollowing();
            foreach (var name in new[] { nameof(FooterNote), nameof(CheckedText) }) Changed(name);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Background scan finished", $"{all.Count} items on this PC; {all.Count(x => x.Entry.Running)} running.");
            var back = all.Where(x => x.Reverted).ToList();
            if (back.Count > 0)
            {
                var title = back.Count == 1 ? L.Format("quiet.was_turned_back_on", ("name", back[0].Name)) : L.Plural("quiet.items_were_turned_back_on", back.Count);
                const string why = "Something, such as a Windows update, switched them back on.";
                if (RevertedRows.Count > 0) toasts.Show("background-reverted", ToastKind.Info, title, why, L.Get("quiet.turn_off_again"), TurnOffAgainAsync, 12);
                else toasts.Show("background-reverted", ToastKind.Info, title, why, seconds: 12);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("background-scan", ToastKind.Warning, L.Get("quiet.background_items_could_not_be_read"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Background scan could not finish", ex.Message);
        }
        finally { scanning = false; Notify(); }
    }

    /// <param name="keepPosition">The list is being refreshed under the person, not re-filtered by them: change only the rows that differ, so the scroll position stays.</param>
    private void ApplyFilter(bool keepPosition = false)
    {
        bool Wanted(BackgroundRow row) => filter switch { BackgroundFilter.Running => row.Entry.Running, BackgroundFilter.On => row.Enabled, BackgroundFilter.Off => !row.Enabled, _ => true };
        var group = tab switch { BackgroundTab.Telemetry => BackgroundGroup.Telemetry, BackgroundTab.Ai => BackgroundGroup.Ai, _ => BackgroundGroup.Optional };
        var inTab = tab == BackgroundTab.Changes ? [] : all.Where(x => x.Entry.Item.Group == group);
        // What is still active comes first, running before idle, then A to Z.
        // A search then puts the best match first and leaves ties in that order.
        var shown = SmartSearch.Rank(inTab.Where(Wanted).OrderByDescending(x => x.Enabled).ThenByDescending(x => x.Entry.Running).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), query, x =>
        {
            var fields = new List<SearchField> { new(x.Name, 4), new(x.Area, 2), new(x.Contents, 2), new(x.Sub, 1.5), new(x.Entry.Item.DisplaySummary(), 1.5) };
            fields.AddRange(x.Entry.Item.Processes.Select(p => new SearchField(p, 1.5)));
            fields.AddRange(x.Entry.Targets.Select(t => new SearchField(t.Target.Name, 1)));
            return fields;
        });
        if (keepPosition) Rows.Sync(shown, x => x.Id); else Rows.Reset(shown);
        foreach (var name in new[]
        {
            nameof(TelemetryCount), nameof(AiCount), nameof(OptionalCount), nameof(TabNote), nameof(TabTitle),
            nameof(ListVisibility), nameof(ChangesVisibility), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyText), nameof(Scene),
            nameof(RevertedCount), nameof(RevertedVisibility), nameof(RevertedTitle), nameof(CanTurnOffAgain), nameof(SafeLabel), nameof(CanTurnOffSafe), nameof(SafeVisibility)
        }) Changed(name);
    }

    /// <summary>Reads the saved history off the interface thread, then shows it. A newer call wins, so quick revisits never apply stale rows.</summary>
    public void RefreshChanges() => _ = RefreshChangesAsync();

    private int changeRefreshes;

    private async Task RefreshChangesAsync()
    {
        var mine = ++changeRefreshes;
        IReadOnlyList<BackgroundChange> saved;
        try { saved = await Task.Run(() => manager.History.All()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The saved changes could not be read", ex.Message);
            return;
        }
        if (mine != changeRefreshes) return;
        // An item Windows has already switched back on is not "turned off" any more; it shows in its list with a notice instead.
        var stillOff = saved.Where(x => all.FirstOrDefault(r => r.Id == x.Id) is not { Entry.FullyOn: true }).Select(x =>
        {
            var item = catalog.FirstOrDefault(c => string.Equals(c.Id, x.Id, StringComparison.OrdinalIgnoreCase));
            // An item the catalog no longer lists keeps the generic Optional icon.
            return new BackgroundChangeRow(x, item is null ? "" : BackgroundRow.GlyphFor(item), item is null ? null : AppIconQuery(item));
        }).ToList();
        foreach (var row in stillOff) if (row.IconQuery is { } query && icons.TryGet(query, out var cached) && cached is not null) row.SetIcon(cached);
        Changes.Reset(stillOff);
        FilterChanges();
        foreach (var name in new[] { nameof(ChangesCount), nameof(NoChangesVisibility), nameof(CanRestore) }) Changed(name);
        if (!listening) { IconService.DarkChanged += ReloadIcons; listening = true; }
        _ = LoadIconsAsync(stillOff);
    }

    private void ReloadIcons() => _ = LoadIconsAsync(Changes.ToList(), everyRow: true);

    // Most items are parts of Windows that run from the Windows folder, which have no icon of their own; only a program installed elsewhere (a media player's sharing service, say) is worth looking up.
    private IconQuery? AppIconQuery(BackgroundItem item)
    {
        foreach (var target in item.Targets)
        {
            if (target.Kind != BackgroundTargetKind.Service || system.Service(target.Name) is not { ImagePath.Length: > 0 } service) continue;
            if (!BackgroundGuard.IsInWindows(service.ImagePath, system.WindowsFolder)) return new(item.Name, service.ImagePath);
        }
        return null;
    }

    private async Task LoadIconsAsync(IReadOnlyList<BackgroundChangeRow> rows, bool everyRow = false)
    {
        try
        {
            await Task.WhenAll(rows.Where(x => x.IconQuery is not null && (everyRow || x.Icon is null)).Select(async row =>
            {
                if (await icons.LoadAsync(row.IconQuery!, lifetime.Token) is { } image) row.SetIcon(image);
            }));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>What turning this off will mean, shown before the person confirms. Null when no confirmation is needed.</summary>
    public static string? Warning(BackgroundRow row) => row.Entry.Item.Risk == BackgroundRisk.Careful
        ? row.Entry.Item.DisplayEffect() + L.Get("quiet.you_can_turn_it_back_on_from_this_page_at")
        : null;

    /// <summary>Turns one item on or off. Returns false if nothing changed, so the switch can go back to where it was.</summary>
    public async Task<bool> SetAsync(BackgroundRow row, bool enable)
    {
        // Nothing to do when it is already fully on, or already off everywhere; a partly turned-off item can still be brought back in full.
        if (Busy || !row.Entry.CanChange || (enable ? row.Entry.FullyOn : !row.Entry.On)) return false;
        working = true; row.Busy = true; Notify();
        var changed = false;
        try
        {
            var outcome = await manager.SetAsync(row.Entry, enable);
            if (outcome.Ok)
            {
                changed = true;
                if (await Task.Run(() => BackgroundScan.Find(system, catalog, row.Id)) is { } after) row.Update(after);
                row.Reverted = false;
                if (enable) toasts.Show("background", ToastKind.Success, L.Format("quiet.turned_back_on", ("name", row.Name)), outcome.NoteKey?.Render() ?? outcome.Note ?? "");
                // The toast outlives a refresh, so it finds the row again by id rather than keeping one that may since have been replaced.
                else toasts.Show("background", ToastKind.Success, L.Format("quiet.turned_off_3", ("name", row.Name)), outcome.NoteKey?.Render() ?? outcome.Note ?? L.Get("quiet.you_can_turn_it_back_on_any_time"), L.Get("quiet.turn_back_on"), () => SetByIdAsync(row.Id, true), 12);
                log.Write(ActivityLevel.Success, ActivityArea.App, enable ? "Background item turned on" : "Background item turned off", $"{row.Entry.Item.Name}.{(outcome.Note is { } note ? " " + note : "")}");
            }
            else
            {
                toasts.Show("background", ToastKind.Warning, L.Format("quiet.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("quiet.windows_did_not_accept_the_change")));
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Background item could not be changed", $"{row.Entry.Item.Name}: {outcome.Error}");
                if (await Task.Run(() => BackgroundScan.Find(system, catalog, row.Id)) is { } current) row.Update(current);
            }
        }
        catch (OperationCanceledException)
        {
            toasts.Show("background", ToastKind.Info, L.Get("quiet.administrator_permission_was_declined"), L.Get("quiet.nothing_was_changed"));
            log.Write(ActivityLevel.Info, ActivityArea.App, "Background change stopped", "Administrator permission was declined.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            toasts.Show("background", ToastKind.Warning, L.Format("quiet.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Background item could not be changed", ex.Message);
        }
        catch (Exception ex)
        {
            // Anything else is a fault in the app, not in Windows. It is reported like a failure rather than ending the app from a switch.
            toasts.Show("background", ToastKind.Warning, L.Format("quiet.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Background item could not be changed", ex.ToString());
        }
        finally
        {
            row.Busy = false; working = false;
            RefreshChanges(); Notify();
            // A rescan is not needed for one switch; the filtered lists only need the new order, and the person keeps their place in them.
            ApplyFilter(keepPosition: true);
        }
        return changed;
    }

    /// <summary>Checks whether a custom set of per-target choices violates any lock or service dependency, before asking for administrator permission.</summary>
    public string? ValidateTargetChoices(BackgroundRow row, IReadOnlyList<BackgroundTargetChoice> choices)
    {
        var turningOff = new List<BackgroundTargetState>();
        var turningOffServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var turningOnServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var choice in choices)
        {
            var state = row.Entry.Targets.FirstOrDefault(x => x.Present && x.Target.Kind == choice.Kind && string.Equals(x.Target.Name, choice.Name, StringComparison.OrdinalIgnoreCase));
            if (state is null || state.On == choice.Enable) continue;
            if (!choice.Enable)
            {
                turningOff.Add(state);
                if (state.Target.Kind == BackgroundTargetKind.Service) turningOffServices.Add(state.Target.Name);
            }
            else if (state.Target.Kind == BackgroundTargetKind.Service) turningOnServices.Add(state.Target.Name);
        }
        if (turningOff.Count == 0) return null;
        var offAfter = row.Entry.Targets
            .Where(s => s.Present && s.Target.Kind == BackgroundTargetKind.Service && (!s.On || turningOffServices.Contains(s.Target.Name)) && !turningOnServices.Contains(s.Target.Name))
            .Select(s => s.Target.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var state in turningOff)
        {
            if (state.Lock is not null) return state.Lock;
            if (state.Target.Kind == BackgroundTargetKind.Service && BackgroundScan.ServiceTurnOffLock(system, state.Target, offAfter) is { } depLock)
                return depLock;
        }
        return null;
    }

    /// <summary>Applies per-target on/off choices from the customize popup in one pass.</summary>
    public async Task<bool> SetTargetsAsync(BackgroundRow row, IReadOnlyList<BackgroundTargetChoice> choices)
    {
        if (Busy || choices.Count == 0) return false;
        working = true; row.Busy = true; Notify();
        var changed = false;
        try
        {
            var outcome = await manager.SetTargetsAsync(row.Entry, choices);
            if (outcome.Ok)
            {
                changed = true;
                if (await Task.Run(() => BackgroundScan.Find(system, catalog, row.Id)) is { } after) row.Update(after);
                row.Reverted = false;
                var off = choices.Count(x => !x.Enable);
                var on = choices.Count(x => x.Enable);
                var summary = (on, off) switch
                {
                    (> 0, 0) => L.Plural("quiet.parts_turned_on", on),
                    (0, > 0) => L.Plural("quiet.parts_turned_off", off),
                    _ => L.Format("quiet.turned_on_turned_off", ("on", on), ("off", off))
                };
                var shownNote = outcome.NoteKey?.Render() ?? outcome.Note;
                toasts.Show("background", ToastKind.Success, L.Format("quiet.updated", ("name", row.Name)), shownNote is { Length: > 0 } ? $"{summary} {shownNote}" : summary);
                log.Write(ActivityLevel.Success, ActivityArea.App, "Background item parts updated", $"{row.Entry.Item.Name}: {on} turned on, {off} turned off.{(outcome.Note is { Length: > 0 } note ? " " + note : "")}");
            }
            else
            {
                toasts.Show("background", ToastKind.Warning, L.Format("quiet.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("quiet.windows_did_not_accept_the_change")));
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Background item parts could not be changed", $"{row.Entry.Item.Name}: {outcome.Error}");
                if (await Task.Run(() => BackgroundScan.Find(system, catalog, row.Id)) is { } current) row.Update(current);
            }
        }
        catch (OperationCanceledException)
        {
            toasts.Show("background", ToastKind.Info, L.Get("quiet.administrator_permission_was_declined"), L.Get("quiet.nothing_was_changed"));
            log.Write(ActivityLevel.Info, ActivityArea.App, "Background change stopped", "Administrator permission was declined.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            toasts.Show("background", ToastKind.Warning, L.Format("quiet.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Background item parts could not be changed", ex.Message);
        }
        catch (Exception ex)
        {
            toasts.Show("background", ToastKind.Warning, L.Format("quiet.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Background item parts could not be changed", ex.ToString());
        }
        finally
        {
            row.Busy = false; working = false;
            RefreshChanges(); Notify();
            ApplyFilter(keepPosition: true);
        }
        return changed;
    }

    /// <summary>The row an item has now; a toast or a Changes entry may hold one from before a refresh.</summary>
    private Task<bool> SetByIdAsync(string id, bool enable) =>
        all.FirstOrDefault(x => x.Id == id) is { } row ? SetAsync(row, enable) : Task.FromResult(false);

    /// <summary>Turns off again everything that Windows switched back on, in one go. They were turned off by the person before, so they are not asked about one by one.</summary>
    public Task TurnOffAgainAsync() => TurnOffManyAsync(RevertedRows, "turned off again");

    /// <summary>Turns off the safe items of the open tab. The page has already shown the person exactly which ones (<see cref="SafeRows"/>).</summary>
    public Task TurnOffSafeAsync(IReadOnlyList<BackgroundRow> rows) => TurnOffManyAsync(rows, "turned off");

    // The log keeps the English words; the toast says them in the language on screen.
    private static string Words(string what) => what == "turned off again" ? L.Get("quiet.turned_off_again") : L.Get("quiet.turned_off_2");

    private async Task TurnOffManyAsync(IReadOnlyList<BackgroundRow> rows, string what)
    {
        var todo = rows.Where(x => x.Entry.CanChange).ToList();
        if (Busy || todo.Count == 0) return;
        working = true; foreach (var row in todo) row.Busy = true; Notify();
        BackgroundBatch? batch = null;
        try { batch = await manager.SetManyAsync(todo.Select(x => x.Entry), false); }
        catch (Exception ex)
        {
            // Each item's own failure is in the batch, so only a fault in the app gets here. It runs from a toast as well as a button, so it must never end the app.
            toasts.Show("background", ToastKind.Warning, L.Format("quiet.items_could_not_be", ("what", Words(what))), ToastCenter.Flat(LocalizableText.Describe(ex)), seconds: 15);
            log.Write(ActivityLevel.Error, ActivityArea.App, $"Background items could not be {what}", ex.ToString());
        }
        finally
        {
            // Read each item again, so the rows show what Windows really did even if the batch stopped part-way.
            foreach (var row in todo)
            {
                try { if (await Task.Run(() => BackgroundScan.Find(system, catalog, row.Id)) is { } now) row.Update(now); }
                catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Background item could not be read back", $"{row.Entry.Item.Name}: {ex.Message}"); }
                row.Busy = false;
                if (batch?.Results.Any(x => x.Entry.Id == row.Id && x.Outcome.Ok) == true) row.Reverted = false;
            }
            working = false;
            RefreshChanges(); Notify(); ApplyFilter(keepPosition: true);
        }
        if (batch is not null) Report(batch, todo.Count, what);
    }

    private void Report(BackgroundBatch batch, int asked, string what)
    {
        var done = batch.Results.Count(x => x.Outcome.Ok);
        var failed = batch.Results.Where(x => !x.Outcome.Ok).ToList();
        var notes = string.Join(" ", batch.Results.Select(x => x.Outcome.NoteKey?.Render() ?? x.Outcome.Note).Where(x => !string.IsNullOrEmpty(x)).Distinct());
        var title = L.Plural("quiet.items", done, ("what", Words(what)));
        if (batch.Declined) toasts.Show("background", ToastKind.Info, L.Get("quiet.administrator_permission_was_declined"), done > 0 ? L.Format("quiet.before_that_the_rest_were_not_changed", ("title", title)) : L.Get("quiet.nothing_was_changed"), seconds: 12);
        else if (failed.Count == 0) toasts.Show("background", ToastKind.Success, title, notes.Length > 0 ? ToastCenter.Flat(notes) : L.Get("quiet.find_them_under_turned_off_to_undo"), seconds: 12);
        else toasts.Show("background", ToastKind.Warning, L.Format("quiet.of", ("done", done), ("asked", asked), ("what", Words(what))), ToastCenter.Flat(string.Join(" ", failed.Select(x => $"{x.Entry.Item.Name}: {x.Outcome.ErrorKey?.Render() ?? x.Outcome.Error}"))), seconds: 15);
        log.Write(failed.Count == 0 && !batch.Declined ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, $"Background items {what}", $"{done} of {asked}.{(batch.Declined ? " Administrator permission was declined." : "")}{(failed.Count > 0 ? " Not changed: " + string.Join(", ", failed.Select(x => x.Entry.Item.Name)) + "." : "")}");
    }

    public Task<bool> TurnBackOnAsync(BackgroundChangeRow change) => SetByIdAsync(change.Change.Id, true);

    /// <summary>Turns back on everything TidyWindow turned off.</summary>
    public async Task RestoreAllAsync()
    {
        if (Busy) return;
        working = true; Notify();
        try
        {
            var results = await manager.RestoreAllAsync(system, catalog);
            var done = results.Count(x => x.Outcome.Ok);
            if (results.Count == 0) toasts.Show("background", ToastKind.Info, L.Get("quiet.nothing_to_turn_back_on"));
            else if (done == results.Count) toasts.Show("background", ToastKind.Success, L.Plural("quiet.items_turned_back_on", done));
            else toasts.Show("background", ToastKind.Warning, L.Format("quiet.of_turned_back_on", ("done", done), ("count", results.Count)), ToastCenter.Flat(string.Join(" ", results.Where(x => !x.Outcome.Ok).Select(x => $"{x.Change.Name}: {x.Outcome.ErrorKey?.Render() ?? x.Outcome.Error}"))), seconds: 15);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Background items turned back on", $"{done} of {results.Count}.");
        }
        catch (OperationCanceledException) { toasts.Show("background", ToastKind.Info, L.Get("quiet.administrator_permission_was_declined"), L.Get("quiet.nothing_was_changed")); }
        catch (Exception ex)
        {
            toasts.Show("background", ToastKind.Warning, L.Get("quiet.could_not_turn_everything_back_on"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Background restore could not finish", ex is IOException or UnauthorizedAccessException or InvalidOperationException ? ex.Message : ex.ToString());
        }
        finally { working = false; Notify(); }
        await ScanAsync();
    }

    public void Dispose() { IconService.DarkChanged -= ReloadIcons; StopFollowing(); lifetime.Cancel(); }
}
