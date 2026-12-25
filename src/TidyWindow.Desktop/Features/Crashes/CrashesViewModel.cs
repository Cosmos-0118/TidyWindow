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
public enum CrashColumn { Problem, Type, Count, Last }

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

    /// <summary>A date for a table column: today keeps the time, older days only say which day.</summary>
    public static string Short(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        var today = DateTime.Now.Date;
        return local.Date == today ? Stamp(time) : local.Date == today.AddDays(-1) ? Capital(L.Get("crashes.yesterday_word")) : local.ToString(local.Year == today.Year ? "MMM d" : "d MMM yyyy", L.Culture);
    }

    /// <summary>The heading over one day of the timeline.</summary>
    public static string Day(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        var today = DateTime.Now.Date;
        return local.Date == today ? L.Get("crashes.today_word") : local.Date == today.AddDays(-1) ? Capital(L.Get("crashes.yesterday_word")) : Date(time);
    }

    public static string Date(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return local.ToString(local.Year == DateTime.Now.Year ? "ddd, MMM d" : "ddd, d MMM yyyy", L.Culture);
    }

    // The word is shared with sentences, where it is written in lower case.
    private static string Capital(string word) => word.Length == 0 ? word : char.ToUpper(word[0], L.Culture) + word[1..];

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
    private readonly Dictionary<string, CrashEventRow> eventRows = [], problemRows = [];
    private CrashHistory? history;
    private CrashScanner? scanner;
    private CrashSearchIndex? index;
    private IReadOnlyList<CrashEvent> merged = [];
    private CancellationTokenSource? pending;
    private Task? loading;
    private bool scanning, loaded, listening;
    private AppTheme theme = ThemeCatalog.DefaultDark;
    private string query = "", problem = "";
    private DateTimeOffset lastScan = DateTimeOffset.MinValue;
    private CrashTab tab = CrashTab.Windows;
    private CrashRange range = CrashRange.Month;
    private CrashFilter filter = CrashFilter.All;
    private CrashSort sort = CrashSort.Most;
    private CrashColumn column = CrashColumn.Last;
    private bool ascending;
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

    // ---- The Windows table's column titles ----
    public string ProblemArrow => Arrow(CrashColumn.Problem);
    public string TypeArrow => Arrow(CrashColumn.Type);
    public string CountArrow => Arrow(CrashColumn.Count);
    public string LastArrow => Arrow(CrashColumn.Last);
    private string Arrow(CrashColumn of) => column != of ? "" : ascending ? "▲" : "▼";

    /// <summary>A second click turns the order round. A new column starts the way it is usually wanted: names A to Z, numbers and dates biggest first.</summary>
    public void SortBy(CrashColumn next)
    {
        ascending = next == column ? !ascending : next is CrashColumn.Problem or CrashColumn.Type;
        column = next;
        Apply();
    }

    private List<IGrouping<string, CrashEvent>> Ordered(IEnumerable<IGrouping<string, CrashEvent>> problems)
    {
        List<IGrouping<string, CrashEvent>> By<TKey>(Func<IGrouping<string, CrashEvent>, TKey> key, IComparer<TKey>? comparer = null) =>
            (ascending ? problems.OrderBy(key, comparer) : problems.OrderByDescending(key, comparer)).ToList();
        var names = StringComparer.CurrentCultureIgnoreCase;
        // The sorts are stable, so rows that tie stay newest first.
        return column switch
        {
            CrashColumn.Problem => By(x => x.First().Headline, names),
            CrashColumn.Type => By(x => x.First().Kind.Label(), names),
            CrashColumn.Count => By(x => x.Sum(e => e.Repeats)),
            _ => By(x => x.First().Time)
        };
    }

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
        foreach (var row in eventRows.Values.Concat(problemRows.Values)) row.SetTheme(value);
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
        Apply();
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
            if (result.Problems.Count > 0) log.Write(ActivityLevel.Warning, ActivityArea.App, "Crash records could not all be read", problem);
            if (!quiet) Apply(); else UpdateUnseen();
            foreach (var name in new[] { nameof(Problem), nameof(ProblemVisibility), nameof(StorageWarning), nameof(StorageWarningVisibility) }) Changed(name);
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

        // The Windows tab lists each problem once, however many times it happened. Newest first, as the matches are.
        var windows = Ordered(shown.Where(x => x.Kind.IsWindows()).GroupBy(x => $"{x.Kind}|{x.Headline}"));
        windowsCount = windows.Count;
        timelineCount = shown.Count;

        var apps = CrashDigest.Apps(shown, stamp, 14);
        appCount = apps.Count;
        IEnumerable<CrashApp> ordered = sort switch
        {
            CrashSort.Recent => apps.OrderByDescending(x => x.Last),
            CrashSort.Name => apps.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => apps
        };
        var appList = ordered.Select(x => Reuse(x, stamp)).ToList();
        Apps.Sync(appList, x => x.Key);

        WindowsEvents.Sync(windows.Take(RowLimit).Select(x => Row(problemRows, x.Key, x.ToList())), x => x.Key);
        var timeline = shown.Take(RowLimit).Select(x => Row(eventRows, x.Id, [x])).ToList();
        foreach (var group in timeline.GroupBy(x => x.Event.Time.ToLocalTime().Date))
        {
            var rows = group.ToList();
            var time = rows[0].Event.Time;
            var heading = CrashTime.Day(time);
            var date = CrashTime.Date(time);
            for (var i = 0; i < rows.Count; i++) rows[i].SetDay(i == 0 ? heading : "", i == 0 && heading != date ? date : "", rows.Count, i == rows.Count - 1);
        }
        Timeline.Sync(timeline, x => x.Key);
        hiddenRows = tab switch { CrashTab.Windows => Math.Max(0, windows.Count - RowLimit), CrashTab.Timeline => Math.Max(0, shown.Count - RowLimit), _ => 0 };

        // The row cache only holds rows that can still be shown.
        var alive = new HashSet<string>(shown.Select(x => x.Id));
        foreach (var gone in eventRows.Keys.Where(x => !alive.Contains(x)).ToList()) eventRows.Remove(gone);
        var aliveProblems = new HashSet<string>(windows.Select(x => x.Key));
        foreach (var gone in problemRows.Keys.Where(x => !aliveProblems.Contains(x)).ToList()) problemRows.Remove(gone);
        var aliveApps = new HashSet<string>(apps.Select(x => x.Key));
        foreach (var gone in appRows.Keys.Where(x => !aliveApps.Contains(x)).ToList()) appRows.Remove(gone);

        var start = RangeStart;
        Insights.Sync(CrashDigest.Insights(merged.Where(x => x.Time >= start)).Where(x => history?.IsDismissed(x.Title) != true), x => x.Title);

        foreach (var name in new[]
        {
            nameof(ProblemArrow), nameof(TypeArrow), nameof(CountArrow), nameof(LastArrow),
            nameof(AppsTab), nameof(WindowsTab), nameof(TimelineTab), nameof(TabTitle), nameof(TabNote),
            nameof(AppsVisibility), nameof(WindowsVisibility), nameof(TimelineVisibility), nameof(FilterVisibility), nameof(SortVisibility), nameof(FilterChangedVisibility), nameof(FilterSummary), nameof(InsightsVisibility),
            nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyText), nameof(Scene), nameof(MoreRowsNote), nameof(MoreRowsVisibility), nameof(Understood), nameof(UnderstoodVisibility), nameof(Overlay)
        }) Changed(name);
        LoadIcons();
    }

    private CrashAppRow Reuse(CrashApp app, DateTimeOffset clock)
    {
        if (appRows.TryGetValue(app.Key, out var row)) { row.Update(app, clock); return row; }
        row = new CrashAppRow(app);
        row.Update(app, clock);
        if (icons.TryGet(row.IconQuery, out var cached) && cached is not null) row.SetIcon(cached);
        appRows[app.Key] = row;
        return row;
    }

    private CrashEventRow Row(Dictionary<string, CrashEventRow> cache, string key, IReadOnlyList<CrashEvent> occurrences)
    {
        if (cache.TryGetValue(key, out var row)) row.Update(occurrences);
        else cache[key] = row = new CrashEventRow(key, occurrences, theme);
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
        text.AppendLine($"{shown.Count(x => x.Kind == CrashKind.AppCrash)} crashes, {shown.Count(x => x.Kind == CrashKind.AppHang)} not responding, {shown.Count(x => x.Kind.IsWindows())} Windows problems, {appCount} apps");
        if (ParsedQuery.Chips.Count > 0) text.AppendLine("Search: " + query);
        text.AppendLine();
        text.Append(tab == CrashTab.Apps ? string.Join("\n", Apps.Take(30).Select(x => CrashReport.Format(x.App))) : CrashReport.Format((tab == CrashTab.Windows ? shown.Where(x => x.Kind.IsWindows()) : shown).Take(200)));
        return text.ToString();
    }

    /// <summary>The Windows record behind an entry, read only when it is asked for. Null once Windows has dropped it.</summary>
    public Task<OriginalRecord?> ReadOriginalAsync(CrashEvent e) => Task.Run(() =>
    {
        // The id is "log/record/time", and a log's own name can hold a slash.
        var parts = e.Id.Split('/');
        if (parts.Length < 3 || !long.TryParse(parts[^2], out var number)) return null;
        var xml = source.ReadXml(string.Join('/', parts[..^2]), number);
        var record = xml is null ? null : OriginalRecord.Parse(xml);
        // Record numbers start over when a log is cleared, so the time has to match too.
        return record?.Time.UtcTicks.ToString("x") == parts[^1] ? record : null;
    }, lifetime.Token);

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
