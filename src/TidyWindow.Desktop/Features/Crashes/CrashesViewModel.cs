using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum CrashTab { Apps, Windows, Timeline }
public enum CrashRange { Day, Week, Month, Quarter }
public enum CrashFilter { All, Crashes, Hangs }
public enum CrashSort { Most, Recent, Name }

public sealed record CrashFact(string Label, string Value, bool Mono)
{
    public Visibility MonoVisibility => Mono ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlainVisibility => Mono ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InlineVisibility => Mono && !FactList.IsBlock(Value) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BlockVisibility => Mono && FactList.IsBlock(Value) ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>One bar of the small per-day chart on an app's row.</summary>
public sealed record DayBar(double Height, double Opacity, string Tip);

public sealed record SignatureRow(string Count, string Label);

public static class CrashTime
{
    public static string Stamp(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        var today = DateTime.Now.Date;
        return local.Date == today ? L.Format("crashes.today", ("local", local.ToString("t", L.Culture))) : local.Date == today.AddDays(-1) ? L.Format("crashes.yesterday", ("local", local.ToString("t", L.Culture))) : local.Year == today.Year ? $"{local:MMM d}, {local:t}" : $"{local:d MMM yyyy}, {local:t}";
    }

    /// <summary>When something that repeated began and ended. The end leaves out the day when it is the same one.</summary>
    public static string Span(DateTimeOffset first, DateTimeOffset last)
    {
        if (Stamp(first) == Stamp(last)) return Stamp(last);
        return L.Format("crashes.from_to", ("from", Stamp(first)), ("to", first.ToLocalTime().Date == last.ToLocalTime().Date ? last.ToLocalTime().ToString("t", L.Culture) : Stamp(last)));
    }

    public static string Ago(DateTimeOffset time, DateTimeOffset now)
    {
        var age = now - time;
        if (age < TimeSpan.FromMinutes(1)) return L.Get("crashes.just_now");
        if (age < TimeSpan.FromHours(1)) return L.Format("crashes.min_ago", ("totalMinutes", (int)age.TotalMinutes));
        if (age < TimeSpan.FromHours(24)) return age.TotalHours < 2 ? L.Get("crashes.1_hour_ago") : L.Plural("crashes.hours_ago", (int)age.TotalHours);
        var days = (now.ToLocalTime().Date - time.ToLocalTime().Date).Days;
        return days <= 1 ? L.Get("crashes.yesterday_word") : days < 30 ? L.Plural("crashes.days_ago", days) : time.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }
}

public sealed class CrashEventRow : ObservableState
{
    private AppTheme theme;
    private bool expanded, copied, technical;
    private IReadOnlyList<CrashFact>? facts, technicalFacts;

    internal CrashEventRow(CrashEvent entry, AppTheme theme) { Event = entry; this.theme = theme; }
    public CrashEvent Event { get; }
    public string Id => Event.Id;
    public string Headline => Event.Headline;
    public string Sub => string.Join(" · ", new[] { Event.Kind.Label(), CrashTime.Span(Event.Began, Event.Time), Event.Repeats > 1 ? L.Format("crashes.times", ("repeats", Event.Repeats.ToString("N0", L.Culture))) : "" }.Where(x => x.Length > 0));
    public string Exact => Event.Time.ToLocalTime().ToString("F");
    public string Explanation => Event.Explanation;
    public Visibility ExplanationVisibility => Explanation.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Repeats => $"×{Event.Repeats.ToString("N0", L.Culture)}";
    public Visibility RepeatsVisibility => Event.Repeats > 1 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReportVisibility => Event.ReportFolder.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgramVisibility => Event.Kind.IsApp() && Event.AppPath.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DumpVisibility => Event.DumpFile.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Brush DotBrush => BrushCache.Of(Event.Kind switch
    {
        CrashKind.AppCrash or CrashKind.BlueScreen or CrashKind.HardwareError or CrashKind.StorageError => theme.Error,
        _ => theme.Warn
    });

    public bool Expanded => expanded;
    public string CopyGlyph => copied ? "" : "";
    public string DetailsName => L.Format("crashes.details", ("headline", Headline));
    public void Toggle() { expanded = !expanded; Changed(nameof(Expanded)); }
    public void SetCopied(bool value) { copied = value; Changed(nameof(CopyGlyph)); }
    internal void SetTheme(AppTheme value) { if (ReferenceEquals(theme, value)) return; theme = value; Changed(nameof(DotBrush)); }
    // A screen reader announces a list item by its string form.
    public override string ToString() => $"{Headline}. {Sub}";

    /// <summary>What most people need: which program, what failed and the error. Built only when the row is opened.</summary>
    public IReadOnlyList<CrashFact> Facts => facts ??= BuildFacts(primary: true);

    /// <summary>The rest, for someone filing a bug report: offsets, process, file paths, report numbers.</summary>
    public IReadOnlyList<CrashFact> TechnicalFacts => technicalFacts ??= BuildFacts(primary: false);

    public Visibility TechnicalVisibility => technical ? Visibility.Visible : Visibility.Collapsed;
    public string TechnicalLabel => technical ? L.Get("crashes.hide_technical_details") : L.Get("crashes.technical_details");
    public void ToggleTechnical() { technical = !technical; Changed(nameof(TechnicalVisibility)); Changed(nameof(TechnicalLabel)); }

    private List<CrashFact> BuildFacts(bool primary)
    {
        var e = Event;
        var list = new List<CrashFact>();
        void Add(bool main, string label, string value, bool mono = false) { if (main == primary && value.Length > 0) list.Add(new(label, value, mono)); }
        Add(true, e.Kind.IsApp() ? L.Get("crashes.program") : L.Get("common.name"), e.Kind.IsApp() && e.AppVersion.Length > 0 ? L.Format("crashes.version", ("app", e.App), ("appVersion", e.AppVersion)) : e.App);
        Add(true, e.Kind == CrashKind.BlueScreen ? L.Get("crashes.possibly_related_driver") : L.Get("crashes.failed_in"), e.Module.Length > 0 ? (e.ModuleVersion.Length > 0 ? L.Format("crashes.version_2", ("module", e.Module), ("moduleVersion", e.ModuleVersion)) : e.Module) : "");
        Add(true, e.Kind == CrashKind.BlueScreen ? L.Get("crashes.stop_code") : L.Get("crashes.error_code"), e.Code.Length > 0 ? (e.CodeName.Length > 0 ? $"{e.Code} · {e.CodeName}" : e.Code) : "", true);
        Add(true, L.Get("crashes.exception"), e.Managed);
        Add(true, L.Get("common.details"), e.Detail, e.Managed.Length > 0);
        Add(false, L.Get("crashes.when"), Exact);
        Add(false, L.Get("crashes.offset"), e.Offset, true);
        Add(false, L.Get("crashes.process"), e.ProcessId);
        Add(false, L.Get("crashes.program_file"), e.AppPath, true);
        Add(false, L.Get("crashes.module_file"), e.ModulePath, true);
        Add(false, L.Get("crashes.memory_dump"), e.DumpFile, true);
        Add(false, L.Get("crashes.recorded_by"), L.Format("crashes.event", ("source", e.Source), ("eventId", e.EventId)));
        Add(false, L.Get("crashes.report"), e.ReportId, true);
        return list;
    }
}

public sealed class CrashAppRow : ObservableState
{
    private const int FirstEvents = 8;
    private CrashApp current;
    private int biggest;
    private AppTheme theme;
    private bool expanded, showAll, copied;
    internal CrashAppRow(CrashApp app, int max, AppTheme theme) { current = app; biggest = max; this.theme = theme; }
    private DateTimeOffset now = DateTimeOffset.Now;
    private Microsoft.UI.Xaml.Media.ImageSource? icon;

    public CrashApp App => current;
    public string Key => current.Key;
    public string Name => current.Name;
    public string Path => current.Path;
    public ImageSource? Icon => icon;
    public IconQuery IconQuery => new(current.Name, ExePath: current.Path);
    public string Count => current.Total.ToString("N0");
    public double Bar => biggest == 0 ? 0 : (double)current.Total / biggest;
    public string Sub => string.Join(" · ", new[]
    {
        current.Crashes > 0 ? L.Plural("crashes.crashes_2", current.Crashes, ("count", current.Crashes.ToString("N0", L.Culture))) : "",
        current.Hangs > 0 ? L.Format("crashes.not_responding_2", ("hangs", current.Hangs.ToString("N0", L.Culture))) : "",
        current.StartFailures > 0 ? L.Format("crashes.could_not_start", ("startFailures", current.StartFailures.ToString("N0", L.Culture))) : "",
        L.Format("crashes.last", ("ago", CrashTime.Ago(current.Last, now)))
    }.Where(x => x.Length > 0));
    public string AutomationName => L.Plural("crashes.problems", current.Total, ("name", Name));
    public string DetailsName => L.Format("crashes.details_for", ("name", Name));
    public Visibility PathVisibility => Path.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Versions => current.Versions.Count == 0 ? "" : current.Versions.Count == 1 ? L.Format("crashes.version_3", ("versions", current.Versions[0])) : L.Format("crashes.versions_seen", ("value", string.Join(", ", current.Versions.Take(5))), ("value2", (current.Versions.Count > 5 ? ", …" : "")));
    public Visibility VersionsVisibility => Versions.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<SignatureRow> Signatures => current.Signatures.Select(x => new SignatureRow($"{x.Count}×", x.Label)).ToList();
    public Visibility SignaturesVisibility => current.Signatures.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<DayBar> Days
    {
        get
        {
            var peak = Math.Max(1, current.Daily.Max());
            var today = now.Date;
            return current.Daily.Select((n, i) =>
            {
                var day = today.AddDays(i - (current.Daily.Count - 1));
                return new DayBar(n == 0 ? 2 : 4 + 18.0 * n / peak, n == 0 ? 0.3 : 1, n == 0 ? L.Format("crashes.none_on", ("day", day.ToString("ddd d MMM", L.Culture))) : L.Format("crashes.on", ("n", n), ("day", day.ToString("ddd d MMM", L.Culture))));
            }).ToList();
        }
    }

    public bool Expanded => expanded;
    public BulkObservableCollection<CrashEventRow> Events { get; } = new();
    public string MoreText => L.Plural("crashes.show_all_events", current.Events.Count, ("count", current.Events.Count.ToString("N0", L.Culture)));
    public Visibility MoreVisibility => expanded && !showAll && current.Events.Count > FirstEvents ? Visibility.Visible : Visibility.Collapsed;

    public string CopyGlyph => copied ? "" : "";
    public void SetCopied(bool value) { copied = value; Changed(nameof(CopyGlyph)); }
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    internal void SetTheme(AppTheme value) { theme = value; foreach (var row in Events) row.SetTheme(value); }
    public void Toggle() { expanded = !expanded; LoadEvents(); Notify(nameof(Expanded), nameof(MoreVisibility)); }
    public void ShowAll() { showAll = true; LoadEvents(); Notify(nameof(MoreVisibility)); }

    public void Update(CrashApp app, int max, DateTimeOffset clock)
    {
        current = app; biggest = max; now = clock;
        LoadEvents();
        Notify(nameof(App), nameof(Name), nameof(Path), nameof(Count), nameof(Bar), nameof(Sub), nameof(AutomationName), nameof(DetailsName), nameof(PathVisibility), nameof(Versions), nameof(VersionsVisibility),
            nameof(Signatures), nameof(SignaturesVisibility), nameof(Days), nameof(MoreText), nameof(MoreVisibility));
    }

    // Built only while the row is open, and kept in place when a refresh changes the list underneath.
    private void LoadEvents()
    {
        if (!expanded) { Events.Reset([]); return; }
        var known = Events.ToDictionary(x => x.Id);
        Events.Sync(current.Events.Take(showAll ? 500 : FirstEvents).Select(x => known.TryGetValue(x.Id, out var row) ? row : new CrashEventRow(x, theme)), x => x.Id);
    }

    private void Notify(params string[] names) { foreach (var name in names) Changed(name); }
    public override string ToString() => $"{Name}. {Sub}";
}

/// <summary>
/// Crashes, freezes and Windows problems, read from Windows' own records when the page is opened or refreshed. Nothing is watched or polled: the history
/// is a small file, a scan reads only what is new on a low-priority thread, and the lists only build the rows that are open.
/// </summary>
public sealed class CrashesViewModel(string folder, ICrashEventSource source, ActivityLog log, ToastCenter toasts, IconService? iconService = null, Func<DateTimeOffset>? clock = null) : ObservableState, IDisposable
{
    private const int RowLimit = 500, StaleMinutes = 2;
    private readonly CancellationTokenSource lifetime = new();
    private readonly IconService icons = iconService ?? IconService.Shared;
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);
    private readonly Dictionary<string, CrashAppRow> appRows = [];
    private readonly Dictionary<string, CrashEventRow> eventRows = [];
    private CrashHistory? history;
    private CrashScanner? scanner;
    private CrashSearchIndex? index;
    private IReadOnlyList<CrashEvent> merged = [];
    private CancellationTokenSource? pending;
    private Task? loading;
    private bool scanning, loaded, listening;
    private AppTheme theme = ThemeCatalog.DefaultDark;
    private string query = "", status = "", problem = "";
    private DateTimeOffset lastScan = DateTimeOffset.MinValue;
    private CrashTab tab = CrashTab.Apps;
    private CrashRange range = CrashRange.Month;
    private CrashFilter filter = CrashFilter.All;
    private CrashSort sort = CrashSort.Most;
    private int unseen, windowsCount, appCount, timelineCount, hiddenRows;
    private IReadOnlyList<CrashEvent> shown = [];

    public BulkObservableCollection<CrashAppRow> Apps { get; } = new();
    public BulkObservableCollection<CrashEventRow> WindowsEvents { get; } = new();
    public BulkObservableCollection<CrashEventRow> Timeline { get; } = new();
    public BulkObservableCollection<CrashInsight> Insights { get; } = new();

    /// <summary>Problems recorded since the page was last opened. Drives the dot on the sidebar.</summary>
    public int Unseen { get => unseen; private set { if (Set(ref unseen, value)) { Changed(nameof(UnseenText)); Changed(nameof(UnseenVisibility)); } } }
    public string UnseenText => unseen == 0 ? "" : unseen > 99 ? "99+" : unseen.ToString();
    public Visibility UnseenVisibility => unseen > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool Loaded => loaded;
    public bool Busy => scanning || !loaded;
    public bool CanScan => !scanning && loaded;
    public string ScanLabel => scanning ? L.Get("crashes.checking") : L.Get("common.refresh");
    public bool Overlay => !loaded || scanning && history?.Count == 0;
    public string OverlayText => loaded ? L.Get("crashes.reading_windows_crash_records") : L.Get("crashes.opening_saved_history");
    public string Status => status;
    public string Problem => problem;
    public Visibility ProblemVisibility => problem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string StorageWarning => history?.StorageError is { } error ? L.Get("crashes.history_cant_be_saved_to_disk_so_it_will") + error : "";
    public Visibility StorageWarningVisibility => StorageWarning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string AppsTab => loaded ? appCount.ToString("N0") : "–";
    public string WindowsTab => loaded ? windowsCount.ToString("N0") : "–";
    public string TimelineTab => loaded ? timelineCount.ToString("N0") : "–";

    /// <summary>The open tab's heading and description, for the page's (i) note.</summary>
    public string TabTitle => tab switch { CrashTab.Apps => L.Get("crashes.by_app"), CrashTab.Windows => L.Get("crashes.windows"), _ => L.Get("crashes.timeline") };
    public string TabNote => tab switch
    {
        CrashTab.Apps => L.Get("crashes.which_programs_crash_or_freeze_the_most_2"),
        CrashTab.Windows => L.Get("crashes.blue_screens_unexpected_shutdowns_failing_2"),
        _ => L.Get("crashes.everything_newest_first_2")
    };

    public Visibility AppsVisibility => tab == CrashTab.Apps ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WindowsVisibility => tab == CrashTab.Windows ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TimelineVisibility => tab == CrashTab.Timeline ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FilterVisibility => tab == CrashTab.Windows ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SortVisibility => tab == CrashTab.Apps ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InsightsVisibility => Insights.Count > 0 && ParsedQuery.IsEmpty ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EmptyVisibility => loaded && ActiveCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    private bool Unfiltered => ParsedQuery.IsEmpty && filter == CrashFilter.All;
    public EmptyScene Scene => merged.Count > 0 && !Unfiltered ? EmptyScene.Search : EmptyScene.Shield;
    public string EmptyTitle => merged.Count == 0 ? L.Get("crashes.no_crashes_found")
        : !Unfiltered ? L.Get("crashes.nothing_matches")
        : tab switch { CrashTab.Apps => L.Get("crashes.no_app_crashes_in_this_time_range"), CrashTab.Windows => L.Get("crashes.no_windows_problems_in_this_time_range"), _ => L.Get("crashes.nothing_recorded_in_this_time_range") };
    public string EmptyText => merged.Count == 0
        ? L.Get("crashes.windows_has_not_recorded_any_app_crashes")
        : Unfiltered ? L.Get("crashes.choose_a_longer_time_range_to_look")
        : L.Get("crashes.try_fewer_words_a_longer_time_range_or");
    public string MoreRowsNote => hiddenRows > 0 ? L.Format("crashes.showing_the_newest_of_search_or_shorten", ("rowLimit", RowLimit.ToString("N0", L.Culture)), ("hiddenRows", (RowLimit + hiddenRows).ToString("N0", L.Culture))) : "";
    public Visibility MoreRowsVisibility => hiddenRows > 0 && tab != CrashTab.Apps ? Visibility.Visible : Visibility.Collapsed;
    public string Understood => ParsedQuery.Chips.Count == 0 ? "" : L.Get("crashes.looking_for") + string.Join(" · ", ParsedQuery.Chips);
    public Visibility UnderstoodVisibility => ParsedQuery.Chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Query { get => query; set { if (Set(ref query, value)) Schedule(); } }
    public CrashTab Tab { get => tab; set { if (Set(ref tab, value)) Apply(); } }
    public CrashRange Range { get => range; set { if (Set(ref range, value)) Apply(); } }
    public CrashFilter Filter { get => filter; set { if (Set(ref filter, value)) Apply(); } }
    public CrashSort Sort { get => sort; set { if (Set(ref sort, value)) Apply(); } }

    // ---- The Filter button ----
    /// <summary>Whether something in the popup is not at its usual setting. Only what the open tab offers counts.</summary>
    private bool FilterChanged => range != CrashRange.Month || (filter != CrashFilter.All && tab != CrashTab.Windows) || (sort != CrashSort.Most && tab == CrashTab.Apps);
    public Visibility FilterChangedVisibility => FilterChanged ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The time range, then the kind of problem when only one kind is shown.</summary>
    public string FilterSummary
    {
        get
        {
            var time = range switch { CrashRange.Day => L.Get("crashes.24_hours"), CrashRange.Week => L.Get("crashes.7_days"), CrashRange.Quarter => L.Get("crashes.90_days"), _ => L.Get("crashes.30_days") };
            return tab == CrashTab.Windows || filter == CrashFilter.All ? time : $"{time} · {(filter == CrashFilter.Crashes ? L.Get("crashes.crashes") : L.Get("crashes.not_responding"))}";
        }
    }
    public void ResetFilters()
    {
        range = CrashRange.Month; filter = CrashFilter.All; sort = CrashSort.Most;
        Apply();
    }

    private CrashQuery ParsedQuery => CrashQuery.Parse(query, now());
    private int ActiveCount => tab switch { CrashTab.Apps => Apps.Count, CrashTab.Windows => WindowsEvents.Count, _ => Timeline.Count };
    private DateTimeOffset RangeStart => now() - range switch { CrashRange.Day => TimeSpan.FromDays(1), CrashRange.Week => TimeSpan.FromDays(7), CrashRange.Quarter => TimeSpan.FromDays(90), _ => TimeSpan.FromDays(30) };

    internal void SetTheme(AppTheme value)
    {
        if (ReferenceEquals(theme, value)) return;
        theme = value;
        foreach (var row in eventRows.Values) row.SetTheme(value);
        foreach (var row in appRows.Values) row.SetTheme(value);
    }

    /// <summary>Called when the page is shown: opens the saved history at once, reads anything new unless that was done a moment ago, and marks everything seen.</summary>
    public async Task OpenAsync()
    {
        await EnsureLoadedAsync();
        MarkSeen();
        if (now() - lastScan > TimeSpan.FromMinutes(StaleMinutes)) await ScanAsync(full: false, quiet: false);
    }

    /// <summary>A one-time look at launch, so the sidebar can say something new happened. Reads the same small amount a refresh does and shows nothing but the count.</summary>
    public async Task CheckQuietlyAsync()
    {
        await EnsureLoadedAsync();
        await ScanAsync(full: false, quiet: true);
        UpdateUnseen();
    }

    public Task RefreshAsync() => ScanAsync(full: false, quiet: false);
    public Task ReadEverythingAgainAsync() => ScanAsync(full: true, quiet: false);

    public async Task ClearHistoryAsync()
    {
        await EnsureLoadedAsync();
        history!.Clear();
        lastScan = DateTimeOffset.MinValue;
        await RebuildAsync();
        status = L.Get("crashes.saved_history_cleared");
        Apply();
        Changed(nameof(Status));
        log.Write(ActivityLevel.Info, ActivityArea.App, "Saved crash history cleared", "Windows’ own event log was not touched.");
        await ScanAsync(full: false, quiet: false);
    }

    /// <summary>Closes an observation for good. It comes back only if the situation changes enough to be worded differently.</summary>
    public void DismissInsight(CrashInsight insight)
    {
        history?.Dismiss(insight.Title);
        Insights.Remove(insight);
        Changed(nameof(InsightsVisibility));
    }

    private Task EnsureLoadedAsync() => loading ??= LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            history = await Task.Run(() => new CrashHistory(folder), lifetime.Token);
            scanner = new CrashScanner(source, history);
            await RebuildAsync();
        }
        catch (OperationCanceledException) { return; }
        loaded = true;
        if (history.SeenUpTo is null) history.MarkSeen(now());
        NotifyState();
        Apply();
    }

    private async Task RebuildAsync()
    {
        var stored = history!.All();
        (merged, index) = await Task.Run(() =>
        {
            var events = CrashDigest.Merge(stored);
            return (events, new CrashSearchIndex(events));
        }, lifetime.Token);
    }

    private async Task ScanAsync(bool full, bool quiet)
    {
        if (scanning || lifetime.IsCancellationRequested || scanner is null || history is null) return;
        scanning = true; NotifyState();
        try
        {
            var result = await LowImpact.RunAsync(() => scanner.Scan(lifetime.Token, full));
            lastScan = now();
            if (result.Changed || full) await RebuildAsync();
            problem = result.Problems.Count == 0 ? "" : string.Join(" ", result.Problems.Distinct());
            status = L.Plural("crashes.checked_events_kept", merged.Count, ("count", merged.Count.ToString("N0", L.Culture)), ("now", now().ToString("h:mm tt", L.Culture)));
            if (result.Problems.Count > 0) log.Write(ActivityLevel.Warning, ActivityArea.App, "Crash records could not all be read", problem);
            if (!quiet) Apply(); else UpdateUnseen();
            foreach (var name in new[] { nameof(Status), nameof(Problem), nameof(ProblemVisibility), nameof(StorageWarning), nameof(StorageWarningVisibility) }) Changed(name);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!quiet) toasts.Show("crash-scan", ToastKind.Warning, L.Get("crashes.crash_records_could_not_be_read"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Crash scan could not finish", ex.Message);
        }
        finally { scanning = false; NotifyState(); }
    }

    private void MarkSeen()
    {
        history?.MarkSeen(now());
        Unseen = 0;
    }

    private void UpdateUnseen()
    {
        var seen = history?.SeenUpTo ?? now();
        Unseen = merged.Count(x => x.Time > seen && x.Kind is not CrashKind.ServiceFailure);
    }

    private async void Schedule()
    {
        pending?.Cancel();
        var mine = pending = new CancellationTokenSource();
        // Typing is answered after a short pause, so a fast typist does not rebuild the list on every key.
        try { await Task.Delay(140, mine.Token); }
        catch (TaskCanceledException) { return; }
        if (!lifetime.IsCancellationRequested) Apply();
    }

    private void NotifyState()
    {
        foreach (var name in new[] { nameof(Loaded), nameof(Busy), nameof(CanScan), nameof(ScanLabel), nameof(Overlay), nameof(OverlayText), nameof(AppsTab), nameof(WindowsTab), nameof(TimelineTab) }) Changed(name);
    }

    private void Apply()
    {
        if (!loaded || index is null) return;
        var stamp = now();
        var parsed = ParsedQuery;
        var matches = index.Search(parsed, RangeStart);
        shown = filter == CrashFilter.All ? matches : matches.Where(x => x.Kind == (filter == CrashFilter.Crashes ? CrashKind.AppCrash : CrashKind.AppHang)).ToList();

        windowsCount = shown.Count(x => x.Kind.IsWindows());
        timelineCount = shown.Count;

        var apps = CrashDigest.Apps(shown, stamp, 14);
        appCount = apps.Count;
        var max = apps.Count == 0 ? 0 : apps.Max(x => x.Total);
        IEnumerable<CrashApp> ordered = sort switch
        {
            CrashSort.Recent => apps.OrderByDescending(x => x.Last),
            CrashSort.Name => apps.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => apps
        };
        var appList = ordered.Select(x => Reuse(x, max, stamp)).ToList();
        Apps.Sync(appList, x => x.Key);

        var windows = shown.Where(x => x.Kind.IsWindows()).ToList();
        WindowsEvents.Sync(windows.Take(RowLimit).Select(EventRow), x => x.Id);
        Timeline.Sync(shown.Take(RowLimit).Select(EventRow), x => x.Id);
        hiddenRows = tab switch { CrashTab.Windows => Math.Max(0, windows.Count - RowLimit), CrashTab.Timeline => Math.Max(0, shown.Count - RowLimit), _ => 0 };

        // The row cache only holds rows that can still be shown.
        var alive = new HashSet<string>(shown.Select(x => x.Id));
        foreach (var gone in eventRows.Keys.Where(x => !alive.Contains(x)).ToList()) eventRows.Remove(gone);
        var aliveApps = new HashSet<string>(apps.Select(x => x.Key));
        foreach (var gone in appRows.Keys.Where(x => !aliveApps.Contains(x)).ToList()) appRows.Remove(gone);

        var start = RangeStart;
        Insights.Sync(CrashDigest.Insights(merged.Where(x => x.Time >= start)).Where(x => history?.IsDismissed(x.Title) != true), x => x.Title);

        foreach (var name in new[]
        {
            nameof(AppsTab), nameof(WindowsTab), nameof(TimelineTab), nameof(TabTitle), nameof(TabNote),
            nameof(AppsVisibility), nameof(WindowsVisibility), nameof(TimelineVisibility), nameof(FilterVisibility), nameof(SortVisibility), nameof(FilterChangedVisibility), nameof(FilterSummary), nameof(InsightsVisibility),
            nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyText), nameof(Scene), nameof(MoreRowsNote), nameof(MoreRowsVisibility), nameof(Understood), nameof(UnderstoodVisibility), nameof(Overlay)
        }) Changed(name);
        LoadIcons();
    }

    private CrashAppRow Reuse(CrashApp app, int max, DateTimeOffset clock)
    {
        if (appRows.TryGetValue(app.Key, out var row)) { row.Update(app, max, clock); return row; }
        row = new CrashAppRow(app, max, theme);
        if (icons.TryGet(row.IconQuery, out var cached) && cached is not null) row.SetIcon(cached);
        appRows[app.Key] = row;
        return row;
    }

    private CrashEventRow EventRow(CrashEvent e)
    {
        if (!eventRows.TryGetValue(e.Id, out var row)) eventRows[e.Id] = row = new CrashEventRow(e, theme);
        return row;
    }

    // Real icons make a list of unfamiliar file names readable at a glance. They arrive a moment after the list.
    private void LoadIcons()
    {
        if (!listening) { IconService.DarkChanged += ReloadIcons; listening = true; }
        foreach (var row in Apps.Where(x => x.Icon is null).Take(60)) _ = LoadIconAsync(row);
    }

    private void ReloadIcons() { foreach (var row in Apps.Take(60)) _ = LoadIconAsync(row); }

    private async Task LoadIconAsync(CrashAppRow row)
    {
        try
        {
            var image = await icons.LoadAsync(row.IconQuery, lifetime.Token);
            if (image is not null) row.SetIcon(image);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Everything shown on the current tab as plain text, for a support request.</summary>
    public string Report()
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine($"TidyWindow crash report, {now():yyyy-MM-dd HH:mm}");
        text.AppendLine($"{shown.Count(x => x.Kind == CrashKind.AppCrash)} crashes, {shown.Count(x => x.Kind == CrashKind.AppHang)} not responding, {windowsCount} Windows problems, {appCount} apps");
        if (ParsedQuery.Chips.Count > 0) text.AppendLine("Search: " + query);
        text.AppendLine();
        text.Append(tab == CrashTab.Apps ? string.Join("\n", Apps.Take(30).Select(x => CrashReport.Format(x.App))) : CrashReport.Format((tab == CrashTab.Windows ? shown.Where(x => x.Kind.IsWindows()) : shown).Take(200)));
        return text.ToString();
    }

    public void ShowFile(string path, string missing)
    {
        if (path.Length == 0 || !File.Exists(path)) { toasts.Show("crash-open", ToastKind.Info, missing); return; }
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { toasts.Show("crash-open", ToastKind.Warning, L.Get("crashes.could_not_open_explorer"), ToastCenter.Flat(LocalizableText.Describe(ex))); }
    }

    public void OpenReport(CrashEvent e)
    {
        if (e.ReportFolder.Length == 0 || !Directory.Exists(e.ReportFolder)) { toasts.Show("crash-open", ToastKind.Info, L.Get("crashes.windows_no_longer_keeps_this_report"), L.Get("crashes.it_removes_old_reports_on_its_own_the")); return; }
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{e.ReportFolder}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { toasts.Show("crash-open", ToastKind.Warning, L.Get("crashes.could_not_open_explorer"), ToastCenter.Flat(LocalizableText.Describe(ex))); }
    }

    public void SearchWeb(CrashEvent e)
    {
        try { Process.Start(new ProcessStartInfo("https://duckduckgo.com/?q=" + Uri.EscapeDataString(CrashReport.SearchText(e))) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { toasts.Show("crash-open", ToastKind.Warning, L.Get("crashes.could_not_open_the_browser"), ToastCenter.Flat(LocalizableText.Describe(ex))); }
    }

    public void Dispose()
    {
        IconService.DarkChanged -= ReloadIcons;
        pending?.Cancel();
        lifetime.Cancel();
    }
}
