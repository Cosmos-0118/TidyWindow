using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed class LogRow : ObservableState
{
    private AppTheme theme;
    private bool expanded;
    private bool copied;
    // What a row works out from its entry is worked out once and kept until the entry changes: a list scrolls past these many times a second.
    private bool detailParsed;
    private string source = "", exitCode = "", output = "";
    private string? exact, meta, countText;
    private DateTime metaDay;
    private static readonly string[] ThemeProperties = [nameof(DotBrush), nameof(CardBrush), nameof(CardBorder), nameof(IconBrush), nameof(ChipBrush), nameof(OutputBrush)];
    private static readonly string[] UpdatedProperties =
    [
        nameof(Entry), nameof(Message), nameof(Detail), nameof(HasDetail), nameof(DetailVisibility), nameof(ChevronVisibility), nameof(Chevron), nameof(Exact), nameof(Meta), nameof(DotBrush),
        nameof(CountText), nameof(CountVisibility), nameof(Source), nameof(ExitCode), nameof(SourceVisibility), nameof(ExitCodeVisibility), nameof(Output), nameof(OutputVisibility), nameof(OutputDocument), nameof(IsExpanded)
    ];
    internal LogRow(ActivityEntry entry, AppTheme theme) { Entry = entry; this.theme = theme; }
    public ActivityEntry Entry { get; private set; }
    public string Message => Entry.Message;
    public string Detail => Entry.Detail ?? "";
    public bool HasDetail => Entry.Detail is not null;
    public Visibility DetailVisibility => HasDetail && expanded ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ChevronVisibility => HasDetail ? Visibility.Visible : Visibility.Collapsed;
    // Segoe Fluent Icons code points, written as escapes: the raw private-use characters are invisible and were once lost in an edit.
    public string CopyGlyph => copied ? "" : ""; // CheckMark : Copy
    public string Chevron => expanded ? "" : ""; // ChevronUp : ChevronDown
    /// <summary>True while the entry's details are open.</summary>
    public bool IsExpanded => expanded;
    public string Exact => exact ??= Entry.Time.ToLocalTime().ToString("F");
    // "Today" and "Yesterday" move on at midnight, so the text is kept per calendar day.
    public string Meta
    {
        get
        {
            var today = DateTime.Now.Date;
            if (meta is null || metaDay != today) { meta = Entry.Area + " · " + Stamp(Entry.Time, today); metaDay = today; }
            return meta;
        }
    }

    // Every entry is a card: the level sets its colour, icon and label, and the most serious ones are the loudest.
    public string Label => Entry.Level.ToString();
    public string CountText => countText ??= "\u00D7" + Entry.Count;
    public Visibility CountVisibility => Entry.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    // Info / CompletedSolid / Warning / ErrorBadge in Segoe Fluent Icons.
    public string BadgeGlyph => Entry.Level switch { ActivityLevel.Success => "\uE930", ActivityLevel.Warning => "\uE7BA", ActivityLevel.Error => "\uEA39", _ => "\uE946" };
    // The card is the theme's own card colour for plain entries and the level's tinted fill for the rest, so it sits on the page the same way in every theme.
    public Brush CardBrush => Tone(theme.Panel, theme.GoodSoft, theme.WarnSoft, theme.ErrorSoft);
    public Brush CardBorder => Tone(theme.Border, Tint(theme.Good, 0.40), Tint(theme.Warn, 0.40), Tint(theme.Error, 0.40));
    public Brush IconBrush => Tone(theme.Elevated, Tint(theme.Good, 0.30), Tint(theme.Warn, 0.30), Tint(theme.Error, 0.30));
    public Brush ChipBrush => Tone(theme.Badge, Tint(theme.Good, 0.24), Tint(theme.Warn, 0.24), Tint(theme.Error, 0.24));
    public Brush OutputBrush => BrushCache.Of(theme.Input);

    // The first line of an update or install failure is "Manager · package id", then "Exit code: n", then the reason and the manager's output.
    public string Source { get { EnsureDetailParsed(); return source; } }
    public string ExitCode { get { EnsureDetailParsed(); return exitCode; } }
    public Visibility SourceVisibility => Source.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExitCodeVisibility => ExitCode.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Output { get { EnsureDetailParsed(); return output; } }
    public Visibility OutputVisibility => Output.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    // Laid out like the live output: step badges, the command that ran, quoted output and coloured results. Built only while the card is open.
    private IReadOnlyList<FormattedOutputLine>? document;
    public IReadOnlyList<FormattedOutputLine> OutputDocument => !expanded || Output.Length == 0 ? [] : document ??= CommandOutputFormatter.Format([new CommandOutput(Output)]);

    // One pass over the detail, however long it is: the source line, the exit code and the rest.
    private void EnsureDetailParsed()
    {
        if (detailParsed) return;
        detailParsed = true;
        source = exitCode = output = "";
        var detail = Entry.Detail;
        if (string.IsNullOrEmpty(detail)) return;
        var lines = new List<string>();
        foreach (var raw in detail.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            lines.Add(line);
            if (source.Length == 0 && line.Contains(" · ") && !line.StartsWith("Exit code", StringComparison.OrdinalIgnoreCase)) source = line;
        }
        var sawExit = false;
        var text = new System.Text.StringBuilder(detail.Length);
        foreach (var line in lines)
        {
            if (line.StartsWith("Exit code:", StringComparison.OrdinalIgnoreCase))
            {
                if (!sawExit) { sawExit = true; var code = line["Exit code:".Length..].Trim(); if (code.Length > 0) exitCode = L.Get("logs.exit") + code; }
                continue;
            }
            if (source.Length > 0 && line == source) continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(line);
        }
        output = text.ToString();
    }
    private ThemeColor Tint(ThemeColor colour, double amount) => theme.Canvas.Mix(colour, amount);
    private SolidColorBrush Tone(ThemeColor info, ThemeColor success, ThemeColor warning, ThemeColor error) => BrushCache.Of(Entry.Level switch { ActivityLevel.Success => success, ActivityLevel.Warning => warning, ActivityLevel.Error => error, _ => info });
    public Brush DotBrush => BrushCache.Of(Entry.Level switch
    {
        ActivityLevel.Success => theme.Good,
        ActivityLevel.Warning => theme.Warn,
        ActivityLevel.Error => theme.Error,
        _ => theme.TextMuted
    });

    public void Toggle() { if (!HasDetail) return; expanded = !expanded; Changed(nameof(DetailVisibility)); Changed(nameof(Chevron)); Changed(nameof(OutputDocument)); Changed(nameof(IsExpanded)); }
    public void SetCopied(bool value) { copied = value; Changed(nameof(CopyGlyph)); }
    internal void SetTheme(AppTheme value) { if (ReferenceEquals(theme, value)) return; theme = value; foreach (var name in ThemeProperties) Changed(name); }
    public void Update(ActivityEntry value)
    {
        Entry = value; document = null; detailParsed = false; exact = meta = countText = null;
        // A row with no detail any more cannot stay open.
        if (!HasDetail) expanded = false;
        foreach (var name in UpdatedProperties) Changed(name);
    }
    // Screen readers announce a list item by its string form.
    public override string ToString() => $"{Entry.Level}: {Message}. {Meta}";

    private static string Stamp(DateTimeOffset time, DateTime today)
    {
        var local = time.ToLocalTime();
        return local.Date == today ? L.Format("logs.today", ("local", local.ToString("t", L.Culture))) : local.Date == today.AddDays(-1) ? L.Format("logs.yesterday", ("local", local.ToString("t", L.Culture))) : local.Year == today.Year ? $"{local:MMM d}, {local:t}" : $"{local:d MMM yyyy}, {local:t}";
    }
}

public sealed class LogsViewModel : ObservableState, IDisposable
{
    /// <summary>How long typing in the search box is left to settle before the rows are rebuilt.</summary>
    public static readonly TimeSpan TypingSettle = TimeSpan.FromMilliseconds(150);
    private readonly ActivityLog log;
    private readonly Action<Action> post;
    private readonly TimeSpan settle;
    private Dictionary<string, LogRow> byId = [];
    private ActivityFilter filter = new();
    private string filterText = "";
    private CancellationTokenSource? typing;
    private AppTheme theme = ThemeCatalog.DefaultDark;
    // While the page is not on screen nothing is changed or announced: what happened is remembered and the list catches up in one step when it is opened.
    private volatile bool pageActive = true, pendingReload, disposed;
    private bool pendingTheme;
    // Entries written by any thread wait here and are applied together, so a burst of writes costs the list one pass.
    private readonly System.Collections.Concurrent.ConcurrentQueue<ActivityEntry> queued = new();
    private int drainScheduled;
    // What the last announcement said, so only what really changed is announced again.
    private string? announcedWarning;
    private bool? announcedEmpty, announcedNoEntries;
    /// <summary>Newest first. Swapped as a whole when the filter changes, so the list control hears one change rather than one per row.</summary>
    public BulkObservableCollection<LogRow> Rows { get; } = [];

    /// <param name="post">Runs an action on the UI thread; the log can be written from any thread.</param>
    /// <param name="settle">How long typed text waits before the list is rebuilt; zero rebuilds at once. <see cref="TypingSettle"/> when not given.</param>
    public LogsViewModel(ActivityLog log, Action<Action> post, TimeSpan? settle = null)
    {
        this.log = log; this.post = post; this.settle = settle ?? TypingSettle;
        log.Written += OnWritten; log.Cleared += OnCleared;
        Reload();
    }

    public string StorageWarning => log.StorageError is { } error ? L.Get("logs.activity_cant_be_saved_to_disk_so_it_will") + error : "";
    public Visibility StorageWarningVisibility => log.StorageError is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility EmptyVisibility => Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ListVisibility => Rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    public EmptyScene Scene => log.Count == 0 ? EmptyScene.Page : EmptyScene.Search;
    public string EmptyTitle => log.Count == 0 ? L.Get("logs.nothing_to_report") : L.Get("logs.no_matching_entries");
    public string EmptyDetail => log.Count == 0 ? L.Get("logs.installs_setup_results_and_problems") : L.Get("logs.change_the_filters_to_see_more");
    public IReadOnlyList<ActivityEntry> Visible => Rows.Select(x => x.Entry).Reverse().ToArray();
    /// <summary>What the list is narrowed to now. Changes are announced under this name only when something other than the person's own filter controls set it (see <see cref="ShowForSearch"/>).</summary>
    public ActivityFilter Filter => filter;

    /// <summary>Tells the model whether the Logs page is on screen. Hidden, it only remembers what it missed; shown again, it catches up once. A new model counts as shown.</summary>
    public void SetPageActive(bool active)
    {
        if (pageActive == active) return;
        pageActive = active;
        if (!active) { DiscardQueued(); return; }
        if (pendingReload) { pendingReload = false; pendingTheme = false; DiscardQueued(); Rebuild(); }
        else if (pendingTheme) { pendingTheme = false; foreach (var row in Rows) row.SetTheme(theme); }
    }

    /// <summary>Opens the list narrowed to this text, at once, with every level and area. The page's filter controls follow (<see cref="Filter"/> is announced).</summary>
    public void ShowForSearch(string query)
    {
        typing?.Cancel(); typing = null;
        SetActiveFilter(new ActivityFilter(ActivityLevel.Info, null, query));
        Reload();
        Changed(nameof(Filter));
    }

    /// <summary>The folder the log files are in, if there is one.</summary>
    public string? Folder => log.Folder;
    /// <summary>How many entries the log holds, whatever the filter shows.</summary>
    public int EntryCount => log.Count;

    private void SetActiveFilter(ActivityFilter value) { filter = value; filterText = value.Text.Trim(); }

    /// <summary>
    /// Narrows the list. A change of level or area applies at once. Typed text waits until typing pauses, because rebuilding hundreds of
    /// rows on every keystroke is what makes a search box feel stuck; the last text typed is the one that is applied.
    /// </summary>
    public void SetFilter(ActivityFilter value)
    {
        typing?.Cancel(); typing = null;
        var typed = value with { Text = filter.Text } == filter;
        SetActiveFilter(value);
        if (!typed || settle <= TimeSpan.Zero) { Reload(); return; }
        var wait = typing = new CancellationTokenSource();
        _ = Task.Delay(settle, wait.Token).ContinueWith(_ => post(() => { if (ReferenceEquals(typing, wait)) { typing = null; Reload(); } }), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    /// <summary>Recolours every entry for a theme. Called again for a different theme of the same kind, which the old light/dark flag could not tell apart.</summary>
    internal void SetTheme(AppTheme value)
    {
        if (ReferenceEquals(theme, value)) return;
        theme = value;
        if (!pageActive) { pendingTheme = true; return; }
        foreach (var row in Rows) row.SetTheme(value);
    }

    // Called from any thread. Hidden, nothing is queued: the list is read again from the log when it is opened.
    private void OnWritten(ActivityEntry entry)
    {
        if (disposed) return;
        if (!pageActive) { pendingReload = true; return; }
        queued.Enqueue(entry);
        if (Interlocked.Exchange(ref drainScheduled, 1) == 0) post(DrainQueued);
    }

    private void OnCleared()
    {
        if (disposed) return;
        if (!pageActive) { pendingReload = true; return; }
        post(() => { if (disposed) return; DiscardQueued(); Reload(); });
    }

    private void DiscardQueued() { while (queued.TryDequeue(out _)) { } }

    private void DrainQueued()
    {
        // Entries that arrive from here on schedule a pass of their own.
        Volatile.Write(ref drainScheduled, 0);
        if (disposed) { DiscardQueued(); return; }
        if (!pageActive) { DiscardQueued(); pendingReload = true; return; }
        var any = false;
        while (queued.TryDequeue(out var entry)) { Apply(entry); any = true; }
        if (any) Refreshed();
    }

    // A row that is still shown keeps its instance, so an entry the person opened stays open while the filter changes around it.
    private void Reload()
    {
        if (!pageActive) { pendingReload = true; return; }
        Rebuild();
    }

    private void Rebuild()
    {
        var kept = new Dictionary<string, LogRow>();
        var rows = new List<LogRow>();
        var text = filterText;
        foreach (var entry in log.Snapshot().Reverse().Where(x => filter.Matches(x, text)))
        {
            if (byId.TryGetValue(entry.Id, out var row)) { if (!ReferenceEquals(row.Entry, entry)) row.Update(entry); row.SetTheme(theme); }
            else row = new LogRow(entry, theme);
            kept[entry.Id] = row; rows.Add(row);
        }
        byId = kept;
        Rows.Reset(rows);
        Refreshed();
    }

    // A repeat updates its row and moves it to the top rather than adding another. The caller announces the result once its batch is applied.
    private void Apply(ActivityEntry entry)
    {
        byId.TryGetValue(entry.Id, out var row);
        if (!filter.Matches(entry, filterText))
        {
            if (row is not null) { Rows.Remove(row); byId.Remove(entry.Id); }
        }
        else if (row is null)
        {
            row = new LogRow(entry, theme);
            byId[entry.Id] = row; Rows.Insert(0, row);
        }
        else
        {
            row.Update(entry);
            var index = Rows.IndexOf(row);
            if (index > 0) Rows.Move(index, 0);
        }
    }

    // Announces only what is different from the last time.
    private void Refreshed()
    {
        var warning = StorageWarning;
        var empty = Rows.Count == 0;
        var noEntries = log.Count == 0;
        if (warning != announcedWarning) { announcedWarning = warning; Changed(nameof(StorageWarning)); Changed(nameof(StorageWarningVisibility)); }
        if (empty != announcedEmpty) { announcedEmpty = empty; Changed(nameof(EmptyVisibility)); Changed(nameof(ListVisibility)); }
        if (noEntries != announcedNoEntries) { announcedNoEntries = noEntries; Changed(nameof(EmptyTitle)); Changed(nameof(EmptyDetail)); Changed(nameof(Scene)); }
    }

    public void Dispose() { disposed = true; typing?.Cancel(); log.Written -= OnWritten; log.Cleared -= OnCleared; DiscardQueued(); }
}
