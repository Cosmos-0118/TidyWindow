using System.Globalization;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>The columns of the result list that can be clicked to sort by.</summary>
public enum ScoutColumn { Name, Modified, Size }

public sealed record ScoutRow(ScoutEntry Entry)
{
    public const string Dash = "—";
    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string Name => Entry.Name;
    public string Path => Entry.FullPath;
    /// <summary>The folder the item is in, as a full path (a drive's own folder is empty).</summary>
    public string FolderPath => System.IO.Path.GetDirectoryName(Entry.FullPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)) ?? "";
    /// <summary>The folder as shown: the name is on the line above, so it is never repeated, and the profile folder is a ~.</summary>
    public string Directory => Shorten(FolderPath, Profile);
    public string ModifiedText => FormatModified(Entry.Modified, DateTimeOffset.Now);
    public string ModifiedTooltip => Entry.Modified is { } when ? when.ToLocalTime().ToString("dddd, d MMMM yyyy, HH:mm:ss", CultureInfo.CurrentCulture) : L.Get("scout.no_modified_date_is_known");
    public string SizeText => FormatSize(Entry.Size, Entry.IsFolder);
    public string Glyph => Entry.IsFolder ? "" : "";
    public string OpenLabel => L.Format("scout.show_in_file_explorer", ("name", Name));
    public string CopyLabel => L.Format("scout.copy_the_path_to", ("name", Name));
    public override string ToString() => $"{Name}. {SizeText}. {ModifiedText}. {Directory}";

    /// <summary>1.42 GB, 24.5 MB, 148 KB, 512 B; a dash for a folder (it has no size here) or when the size is not known.</summary>
    public static string FormatSize(long? size, bool folder, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (folder || size is not { } bytes || bytes < 0) return Dash;
        return bytes >= 1L << 30 ? (bytes / 1073741824d).ToString("0.##", culture) + " GB"
            : bytes >= 1L << 20 ? (bytes / 1048576d).ToString("0.#", culture) + " MB"
            : bytes >= 1L << 10 ? (bytes / 1024d).ToString("0", culture) + " KB"
            : bytes.ToString(culture) + " B";
    }

    /// <summary>Today, 14:32 · Yesterday, 09:15 · 10 Dec 2026; a dash when no date is known.</summary>
    public static string FormatModified(DateTimeOffset? modified, DateTimeOffset now, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (modified is not { } value) return Dash;
        var local = value.ToLocalTime(); var today = now.ToLocalTime().Date;
        var time = local.ToString("t", culture);
        return local.Date == today ? L.Format("scout.today_at", ("time", time)) : local.Date == today.AddDays(-1) ? L.Format("scout.yesterday_at", ("time", time)) : local.ToString("d MMM yyyy", culture);
    }

    /// <summary>The profile folder written as ~, so a long common start does not push the useful part of a path out of view.</summary>
    public static string Shorten(string folder, string? profile)
    {
        if (string.IsNullOrEmpty(profile) || folder.Length < profile.Length) return folder;
        profile = profile.TrimEnd('\\', '/');
        if (!folder.StartsWith(profile, StringComparison.OrdinalIgnoreCase)) return folder;
        if (folder.Length == profile.Length) return "~";
        return folder[profile.Length] is '\\' or '/' ? "~" + folder[profile.Length..] : folder;
    }
}

/// <summary>The drop-down filters beside the Scout search box. Each choice is a filter as it would be typed, added to the search text.</summary>
public static class ScoutChoices
{
    public static (string Label, string Token)[] Types =>
    [
        (L.Get("scout.all_items"), ""), (L.Get("scout.files"), "kind:file"), (L.Get("scout.folders"), "kind:folder"),
        .. ScoutCategories.All.Select(x => (x.DisplayLabel, "kind:" + x.Key))
    ];
    public static (string Label, string Token)[] Modified =>
    [
        (L.Get("scout.any_time"), ""), (L.Get("common.today"), "date:today"), (L.Get("scout.last_7_days"), "date:7d"), (L.Get("scout.last_30_days"), "date:30d"), (L.Get("scout.last_3_months"), "date:3m"), (L.Get("scout.last_year"), "date:1y"), (L.Get("scout.older_than_a_year"), "before:1y")
    ];
    public static (string Label, string Token)[] Sizes =>
    [
        (L.Get("scout.any_size"), ""), (L.Get("scout.empty"), "size:empty"), (L.Get("scout.tiny_under_10_kb"), "size:tiny"), (L.Get("scout.small_10_kb_to_1_mb"), "size:small"), (L.Get("scout.medium_1_to_100_mb"), "size:medium"),
        (L.Get("scout.large_100_mb_to_1_gb"), "size:large"), (L.Get("scout.huge_over_1_gb"), "size:huge")
    ];
    public static (string Label, string Token)[] Sorts =>
    [
        (L.Get("scout.best_match"), ""), (L.Get("scout.newest_first"), "sort:newest"), (L.Get("scout.oldest_first"), "sort:oldest"), (L.Get("scout.largest_first"), "sort:largest"), (L.Get("scout.smallest_first"), "sort:smallest"), (L.Get("scout.name_a_to_z"), "sort:name"),
        (L.Get("scout.most_used"), "sort:used")
    ];

    /// <summary>The drop-down entry that stands for a sort order, so a click on a column title and the Sort box always agree.</summary>
    public static int SortIndex(ScoutSort sort)
    {
        var token = sort switch
        {
            ScoutSort.Newest => "sort:newest", ScoutSort.Oldest => "sort:oldest", ScoutSort.Largest => "sort:largest", ScoutSort.Smallest => "sort:smallest",
            ScoutSort.Name => "sort:name", ScoutSort.Frequent => "sort:used", _ => ""
        };
        var index = Array.FindIndex(Sorts, x => x.Token == token);
        return index < 0 ? 0 : index;
    }
}

public sealed class ScoutViewModel : ObservableState, IDisposable
{
    public const int PageSize = 150;
    private readonly ScoutService service;
    private readonly Action<Action> post;
    private readonly ActivityLog log;
    private CancellationTokenSource? searchCancellation;
    private CancellationTokenSource? moreCancellation;
    private readonly CancellationTokenSource lifetime = new();
    private long generation;
    private bool indexed;
    private bool searching;
    private bool checkingBackend;
    private bool usingFallback;
    private bool installing;
    private bool hasMore;
    private bool loadingMore;
    private bool showDate = true, showSize = true;
    private ScoutBackendStatus backend = new(false, false);
    private ScoutResult? last;
    private ScoutRequest? lastRequest;
    private bool lastUsedIndex;
    private ScoutSort activeSort;
    private string query = "";
    private string? root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private ScoutItemKind kind;
    private bool filtering;
    public BulkObservableCollection<ScoutRow> Rows { get; } = [];
    /// <summary>How the typed filters were read (Type: images, Size at least 100 MB…), so a result is never a mystery.</summary>
    public BulkObservableCollection<string> Chips { get; } = [];
    public Visibility ChipsVisibility => Chips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The strip under the filters (chips, and the bar while searching) takes no room when it has nothing to show.</summary>
    public Visibility StripVisibility => Chips.Count > 0 || Searching ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ClearVisibility => filtering ? Visibility.Visible : Visibility.Collapsed;
    public bool Indexed { get => indexed; private set { Set(ref indexed, value); Changed(nameof(SetupVisibility)); NotifyInfo(); } }
    public Visibility SetupVisibility => Indexed ? Visibility.Collapsed : Visibility.Visible;
    public bool NeedsInstallation => !backend.Installed;
    public bool NeedsBackendCheck => backend.Installed && !Indexed;
    public bool CanSetup => !installing && !checkingBackend && !backend.Indexing;
    public string SetupLabel => installing ? L.Get("scout.installing") : checkingBackend ? L.Get("scout.checking") : NeedsInstallation ? L.Get("scout.enable_instant_search") : backend.Indexing ? L.Get("scout.indexing") : L.Get("scout.retry_instant_search");
    private string BackendInstruction => NeedsInstallation ? L.Get("scout.enable_instant_search_or_choose_a_folder") : backend.Error ?? L.Get("scout.everything_is_installed_its_index_is_not");
    public bool Searching { get => searching; private set { Set(ref searching, value); Changed(nameof(ProgressVisibility)); Changed(nameof(StripVisibility)); Changed(nameof(EmptyVisibility)); Changed(nameof(MoreEnabled)); } }
    public Visibility ProgressVisibility => Searching ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => Rows.Count == 0 && !Searching ? Visibility.Visible : Visibility.Collapsed;
    private string status = "";
    /// <summary>One line on the search that was run: how many were found, with what, and how fast. It is the tooltip of the status button.</summary>
    public string Status { get => status; private set { if (Set(ref status, value)) NotifyInfo(); } }
    /// <summary>The resting picture shows only before anything has been searched, never over a result, an error or a no-match message.</summary>
    public Visibility IdleVisibility => query.Length == 0 && Error.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    public EmptyScene Scene => Error.Length > 0 ? EmptyScene.Trouble : query.Length == 0 ? EmptyScene.Scout : EmptyScene.Search;
    public string EmptyTitle => query.Length == 0 ? (backend.Indexing ? L.Get("scout.preparing_instant_search") : L.Get("scout.find_files_and_folders")) : Error.Length > 0 ? L.Get("scout.search_needs_attention") : L.Get("scout.no_matching_items");
    public string EmptyDetail => query.Length == 0 ? (Indexed ? L.Get("scout.type_a_name_or_add_a_filter_like_kind_pdf") : L.Get("scout.searching_your_user_folder_choose_another"))
        : Error.Length > 0 ? L.Get("scout.open_logs_for_details_or_choose_a_folder") : Notice.Length > 0 ? Notice : L.Get("scout.try_another_name_or_loosen_the_filters");
    private string notice = "";
    /// <summary>Worth knowing, not a failure: instant search is off so the user folder is searched instead, the search text needs a change, or the folder index may be out of date. Never raised as a problem.</summary>
    public string Notice { get => notice; private set { if (Set(ref notice, value)) { Changed(nameof(NoticeVisibility)); Changed(nameof(EmptyDetail)); NotifyInfo(); } } }
    public Visibility NoticeVisibility => Notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    private string error = "";
    /// <summary>A real failure only: the search threw, the index worker failed, or a location could not be opened. The shell turns each new value into a warning toast, so ordinary states never go here.</summary>
    public string Error { get => error; private set { if (Set(ref error, value)) { Changed(nameof(ErrorVisibility)); Changed(nameof(IdleVisibility)); Changed(nameof(EmptyTitle)); Changed(nameof(EmptyDetail)); Changed(nameof(Scene)); NotifyInfo(); } } }
    public Visibility ErrorVisibility => Error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---- the result list: column titles, sorting by them, and more results ----
    public Visibility ListHeaderVisibility => Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The sort order of what is shown, whether it came from the Sort box or was typed (sort:newest).</summary>
    public ScoutSort ActiveSort { get => activeSort; private set { if (Set(ref activeSort, value)) { Changed(nameof(NameSortGlyph)); Changed(nameof(ModifiedSortGlyph)); Changed(nameof(SizeSortGlyph)); } } }
    public string NameSortGlyph => ActiveSort == ScoutSort.Name ? "▲" : "";
    public string ModifiedSortGlyph => ActiveSort switch { ScoutSort.Newest => "▼", ScoutSort.Oldest => "▲", _ => "" };
    public string SizeSortGlyph => ActiveSort switch { ScoutSort.Largest => "▼", ScoutSort.Smallest => "▲", _ => "" };
    /// <summary>The order a click on a column title asks for: the first click gives its natural order (A to Z, newest, largest), the next the opposite; Name gives way to Best match.</summary>
    public ScoutSort SortAfterClick(ScoutColumn column) => column switch
    {
        ScoutColumn.Name => ActiveSort == ScoutSort.Name ? ScoutSort.Best : ScoutSort.Name,
        ScoutColumn.Modified => ActiveSort == ScoutSort.Newest ? ScoutSort.Oldest : ScoutSort.Newest,
        _ => ActiveSort == ScoutSort.Largest ? ScoutSort.Smallest : ScoutSort.Largest
    };
    public Visibility DateColumnVisibility => showDate ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SizeColumnVisibility => showSize ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Drops the date column, then the size column, as the window narrows, so the name and the buttons never get squeezed.</summary>
    public void SetWindowWidth(double width)
    {
        var date = width >= 900; var size = width >= 720;
        if (date == showDate && size == showSize) return;
        showDate = date; showSize = size;
        Changed(nameof(DateColumnVisibility)); Changed(nameof(SizeColumnVisibility));
    }
    /// <summary>More matches follow the ones shown.</summary>
    public bool HasMore { get => hasMore; private set { if (Set(ref hasMore, value)) { Changed(nameof(MoreVisibility)); } } }
    public Visibility MoreVisibility => HasMore && Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool MoreEnabled => !loadingMore && !Searching;
    public string MoreLabel => loadingMore ? L.Get("common.loading") : L.Get("scout.load_more_results");

    // ---- the status button: what ran, how it went and what the index is ----
    private bool UsedFolder => last is not null && !lastUsedIndex;
    private string? EngineVersion => lastUsedIndex && last?.EngineVersion is { Length: > 0 } version ? version : backend.EngineVersion;
    /// <summary>Which engine answers: Everything with its version, or a folder search (and when it is only standing in).</summary>
    public string InfoTitle => UsedFolder ? (usingFallback ? L.Get("scout.folder_search_fallback") : L.Get("scout.folder_search"))
        : Indexed ? ("Everything " + EngineVersion).Trim() : backend.Indexing ? L.Get("scout.preparing_instant_search") : L.Get("scout.folder_search_fallback");
    public string InfoStatus => Error.Length > 0 ? Error
        : UsedFolder ? (usingFallback ? L.Get("scout.instant_search_is_off_so_your_user_folder") : L.Get("scout.searching_the_folder_you_chose"))
        : Indexed ? L.Get("scout.instant_search_is_ready") : backend.Indexing ? L.Get("scout.everything_is_still_building_its_index") : BackendInstruction;
    /// <summary>The one line the button's tooltip shows.</summary>
    public string InfoSummary => query.Length > 0 && Status.Length > 0 ? Status : InfoTitle;
    /// <summary>The button turns amber when results come from a stand-in, the index is not ready, something failed, or the ranking only looked at the top candidates.</summary>
    public bool InfoWarns => Error.Length > 0 || UsedFolder && usingFallback || !Indexed || last is { Limited: true } && query.Length > 0;
    /// <summary>The tone name the popup header understands: Warn or Info.</summary>
    public string InfoTone => InfoWarns ? "Warn" : "Info";
    public Visibility InfoCalmVisibility => InfoWarns ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InfoWarnVisibility => InfoWarns ? Visibility.Visible : Visibility.Collapsed;
    private bool HasResult => query.Length > 0 && last is not null && Error.Length == 0;
    public Visibility MetricsVisibility => HasResult ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>150 shown of 6,121 matches</summary>
    public string MatchesLine => !HasResult ? "" : lastUsedIndex && last!.Checked > Rows.Count ? L.Plural("scout.shown_of_matches", last.Checked, ("count", last.Checked.ToString("N0", L.Culture)), ("shown", Rows.Count.ToString("N0", L.Culture))) : L.Plural("scout.match_count", Rows.Count, ("count", Rows.Count.ToString("N0", L.Culture)));
    /// <summary>5,840 files · 281 folders; empty when the index did not say.</summary>
    public string BreakdownLine => HasResult && last!.TotalFiles + last.TotalFolders > 0 ? L.Plural("scout.files_folders", last.TotalFiles, ("count", last.TotalFiles.ToString("N0", L.Culture)), ("totalFolders", last.TotalFolders.ToString("N0", L.Culture))) : "";
    public Visibility BreakdownVisibility => BreakdownLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>24 ms</summary>
    public string SpeedLine => HasResult && last!.ElapsedMs > 0 ? L.Format("scout.ms", ("elapsedMs", last.ElapsedMs.ToString("N0", L.Culture))) : "";
    public Visibility SpeedVisibility => SpeedLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Says whether the order is across every match or only across the best candidates, and that more can be loaded, so a page is never mistaken for the whole.</summary>
    public string OrderLine => !HasResult || Rows.Count == 0 ? "" : last!.Limited ? L.Get("scout.ranked_from_top_candidates") : HasMore ? L.Get("scout.more_matches_available") : L.Get("scout.all_matches_shown");
    public Visibility OrderVisibility => OrderLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string SkippedLine => HasResult && last!.Skipped > 0 ? L.Plural("scout.inaccessible_folders_were_skipped", last.Skipped, ("count", last.Skipped.ToString("N0", L.Culture))) : "";
    public Visibility SkippedVisibility => SkippedLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    private long IndexedItems => lastUsedIndex && last is { IndexedItems: > 0 } ? last.IndexedItems : backend.IndexedItems;
    /// <summary>1,634,650 items indexed</summary>
    public string IndexLine => Indexed && IndexedItems > 0 ? L.Plural("scout.items_indexed", IndexedItems, ("count", IndexedItems.ToString("N0", L.Culture))) : "";
    public string FastSortLine => !Indexed || EngineVersion is null ? "" : (lastUsedIndex && last is not null ? last.FastSort : backend.FastSort) ? L.Get("scout.fast_sorting_is_on") : L.Get("scout.fast_sorting_is_off_in_everything_so");
    public Visibility IndexVisibility => Indexed ? Visibility.Visible : Visibility.Collapsed;
    private static readonly string[] InfoProperties =
    [
        nameof(InfoTitle), nameof(InfoStatus), nameof(InfoSummary), nameof(InfoWarns), nameof(InfoTone), nameof(InfoCalmVisibility), nameof(InfoWarnVisibility), nameof(MetricsVisibility), nameof(MatchesLine),
        nameof(BreakdownLine), nameof(BreakdownVisibility), nameof(SpeedLine), nameof(SpeedVisibility), nameof(OrderLine), nameof(OrderVisibility), nameof(SkippedLine), nameof(SkippedVisibility),
        nameof(IndexLine), nameof(FastSortLine), nameof(IndexVisibility)
    ];
    private void NotifyInfo() { foreach (var name in InfoProperties) Changed(name); }

    public ScoutViewModel(ScoutService service, ActivityLog log, Action<Action> post)
    {
        this.service = service; this.log = log; this.post = post;
        Rows.CollectionChanged += (_, _) => { Changed(nameof(ListHeaderVisibility)); Changed(nameof(EmptyVisibility)); Changed(nameof(MoreVisibility)); };
    }
    public async Task CheckBackendAsync()
    {
        if (checkingBackend || lifetime.IsCancellationRequested) return;
        checkingBackend = true; NotifyBackend();
        try
        {
            backend = await service.CheckBackendAsync(lifetime.Token);
            Indexed = backend.Ready;
            // Without the index Scout still works: whole-computer searches fall back to the user folder. The reason stays visible, as a notice, not a problem.
            Notice = Indexed ? "" : BackendInstruction; Error = "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Error = L.Get("scout.instant_search_could_not_be_checked") + ex.Message; }
        finally { checkingBackend = false; NotifyBackend(); }
    }
    private void NotifyBackend()
    {
        foreach (var name in new[] { nameof(SetupVisibility), nameof(SetupLabel), nameof(CanSetup), nameof(NeedsInstallation), nameof(NeedsBackendCheck), nameof(EmptyDetail), nameof(EmptyTitle), nameof(Scene) }) Changed(name);
        NotifyInfo();
    }
    public void SetInstallationPending(bool value) { if (installing == value) return; installing = value; NotifyBackend(); }
    /// <param name="text">What the person typed, filters included.</param>
    /// <param name="tokens">The drop-down choices, as filters to add to the text (kind:image size:large…).</param>
    public async Task SearchAsync(string text, string? folder, ScoutItemKind type, bool debounce = true, bool directFolder = false, string tokens = "")
    {
        if (lifetime.IsCancellationRequested) return;
        var current = ++generation;
        searchCancellation?.Cancel(); searchCancellation?.Dispose();
        CancelMore();
        var search = searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = search.Token;
        query = string.Join(' ', text.Trim(), tokens.Trim()).Trim(); root = folder; kind = type;
        ActiveSort = ScoutFilter.Parse(query).Sort;
        Chips.Reset(ScoutFilter.Parse(text).Chips.ToList()); filtering = text.Trim().Length > 0 || tokens.Trim().Length > 0;
        Changed(nameof(ChipsVisibility)); Changed(nameof(StripVisibility)); Changed(nameof(ClearVisibility));
        // The previous results stay up while the next ones are found (the thin bar above the list shows the work), so typing never blanks the list on every letter.
        Error = ""; Notice = ""; HasMore = false;
        Changed(nameof(IdleVisibility)); Changed(nameof(EmptyTitle)); Changed(nameof(EmptyDetail)); Changed(nameof(Scene));
        if (query.Length == 0) { Rows.Reset([]); last = null; lastRequest = null; Searching = false; Status = ""; NotifyInfo(); return; }
        // A whole-computer search with no index falls back to the user folder instead of failing.
        var fallback = !Indexed && root is null;
        if (fallback) root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        usingFallback = fallback;
        var useIndex = Indexed && !directFolder;
        // Text the search cannot use (too many words, a wildcard carrying index commands) is pointed out here, not sent on to come back as a failure.
        try { _ = new ScoutQuery(query); }
        catch (ArgumentException ex) { Rows.Reset([]); last = null; Searching = false; Notice = ex.Message; Status = L.Get("scout.check_the_search_text"); Changed(nameof(EmptyVisibility)); return; }
        Searching = true; Status = useIndex ? L.Get("scout.searching_the_local_index") : fallback ? L.Get("scout.searching_your_user_folder") : L.Get("scout.searching_folder_index");
        if (fallback) Notice = BackendInstruction;
        try
        {
            // The index answers in a few milliseconds, so a short pause is enough to skip the letters typed in between; a folder search is slower and waits longer.
            if (debounce) await Task.Delay(useIndex ? 65 : 140, token);
            var progress = new SearchProgress(value => post(() => { if (current == generation && !token.IsCancellationRequested) Apply(value, useIndex, replace: true); }));
            var request = lastRequest = new ScoutRequest(query, root, kind, 0, PageSize);
            var result = await Task.Run(() => service.SearchAsync(request, useIndex, progress, token), token);
            if (current == generation && !token.IsCancellationRequested) Apply(result, useIndex, replace: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (current == generation) { Error = ex.Message; Status = L.Get("scout.search_could_not_finish"); log.Write(ActivityLevel.Warning, ActivityArea.App, "Scout search could not finish", ex.Message); }
        }
        finally { if (current == generation) { Searching = false; Changed(nameof(EmptyVisibility)); NotifyInfo(); } }
    }

    /// <summary>Adds the next page of matches under the ones shown, without disturbing where the list is scrolled to.</summary>
    public async Task LoadMoreAsync()
    {
        if (!HasMore || loadingMore || Searching || lastRequest is null || lifetime.IsCancellationRequested) return;
        var current = generation;
        var request = lastRequest with { Offset = Rows.Count, Limit = PageSize };
        var useIndex = lastUsedIndex;
        CancelMore();
        var cancel = moreCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        loadingMore = true; Changed(nameof(MoreLabel)); Changed(nameof(MoreEnabled));
        try
        {
            var result = await Task.Run(() => service.SearchAsync(request, useIndex, null, cancel.Token), cancel.Token);
            if (current != generation || cancel.IsCancellationRequested) return;
            Apply(result, useIndex, replace: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (current == generation) { Error = ex.Message; log.Write(ActivityLevel.Warning, ActivityArea.App, "Scout could not load more results", ex.Message); }
        }
        finally { loadingMore = false; Changed(nameof(MoreLabel)); Changed(nameof(MoreEnabled)); }
    }

    private void Apply(ScoutResult result, bool useIndex, bool replace)
    {
        if (replace) Rows.Reset(result.Entries.Select(x => new ScoutRow(x)));
        else
        {
            // Pages come from the same ordered list, so a repeat can only be something that moved while the list was on screen; it is not shown twice.
            var shown = new HashSet<string>(Rows.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var entry in result.Entries) if (shown.Add(entry.FullPath)) Rows.Add(new ScoutRow(entry));
        }
        last = result; lastUsedIndex = useIndex;
        HasMore = result.HasMore && result.Entries.Count > 0 && result.Error is null;
        var head = useIndex && result.Checked > Rows.Count ? L.Plural("scout.shown_of_matches", result.Checked, ("count", result.Checked.ToString("N0", L.Culture)), ("shown", Rows.Count.ToString("N0", L.Culture))) : L.Format("scout.shown", ("count", Rows.Count.ToString("N0", L.Culture)));
        Status = head + $" · {result.Engine}" + (usingFallback ? L.Get("scout.your_user_folder_the_whole_computer_index") : "") + (!result.Complete ? L.Plural("scout.indexing_items", result.Checked, ("count", result.Checked.ToString("N0", L.Culture))) : "")
            + (result.ElapsedMs > 0 ? L.Format("scout.ms_2", ("elapsedMs", result.ElapsedMs.ToString("N0", L.Culture))) : "")
            + (result.Skipped > 0 ? L.Plural("scout.folders_inaccessible", result.Skipped, ("count", result.Skipped.ToString("N0", L.Culture))) : "")
            + (result.Limited ? L.Get("scout.ranked_from_top_candidates_2") : "")
            + (result.Notice is { } note ? " · " + note : "");
        Error = result.Error ?? "";
        Notice = string.Join(" ", new[] { usingFallback ? BackendInstruction : "", result.Notice ?? "" }.Where(x => x.Length > 0));
        Changed(nameof(EmptyVisibility)); Changed(nameof(MoreVisibility)); NotifyInfo();
    }
    public void RefreshFolder() => service.RefreshFolder();
    /// <summary>Tells Everything this was opened, so its run history ranks it higher next time. Best effort.</summary>
    public void Touch(string fullPath) => service.Touch(fullPath);
    public void ReportError(string message) { Cancel(); Error = message; Status = L.Get("scout.search_needs_attention"); }
    public void Cancel() { ++generation; searchCancellation?.Cancel(); CancelMore(); Searching = false; Status = L.Get("scout.search_stopped"); }
    private void CancelMore()
    {
        var more = Interlocked.Exchange(ref moreCancellation, null);
        try { more?.Cancel(); } catch (ObjectDisposedException) { }
        more?.Dispose();
        if (loadingMore) { loadingMore = false; Changed(nameof(MoreLabel)); Changed(nameof(MoreEnabled)); }
    }
    public void Dispose()
    {
        lifetime.Cancel();
        // Taken out of the field first, so a stop that arrives while this runs never reaches a source that is being disposed.
        var search = Interlocked.Exchange(ref searchCancellation, null);
        try { search?.Cancel(); } catch (ObjectDisposedException) { }
        search?.Dispose(); CancelMore(); service.Dispose();
    }
    private sealed class SearchProgress(Action<ScoutResult> action) : IProgress<ScoutResult> { public void Report(ScoutResult value) => action(value); }
}
