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
    public string Exact => Entry.Time.ToLocalTime().ToString("F");
    public string Meta => string.Join(" · ", new[] { Entry.Area.ToString(), Stamp(Entry.Time) });

    // Every entry is a card: the level sets its colour, icon and label, and the most serious ones are the loudest.
    public string Label => Entry.Level.ToString();
    public string CountText => $"×{Entry.Count}";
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
    public string Source => Lines().FirstOrDefault(x => x.Contains(" · ") && !x.StartsWith("Exit code", StringComparison.OrdinalIgnoreCase)) ?? "";
    public string ExitCode => Lines().FirstOrDefault(x => x.StartsWith("Exit code:", StringComparison.OrdinalIgnoreCase))?["Exit code:".Length..].Trim() is { Length: > 0 } code ? "Exit " + code : "";
    public Visibility SourceVisibility => Source.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExitCodeVisibility => ExitCode.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Output => string.Join("\n", Lines().Where(x => x != Source && !x.StartsWith("Exit code:", StringComparison.OrdinalIgnoreCase)));
    public Visibility OutputVisibility => Output.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    // Laid out like the live output: step badges, the command that ran, quoted output and coloured results. Built only while the card is open.
    private IReadOnlyList<FormattedOutputLine>? document;
    public IReadOnlyList<FormattedOutputLine> OutputDocument => !expanded ? [] : document ??= CommandOutputFormatter.Format([new CommandOutput(Output)]);

    private IEnumerable<string> Lines() => Detail.Split('\n').Select(x => x.TrimEnd()).Where(x => x.Length > 0);
    private ThemeColor Tint(ThemeColor colour, double amount) => theme.Canvas.Mix(colour, amount);
    private SolidColorBrush Tone(ThemeColor info, ThemeColor success, ThemeColor warning, ThemeColor error) => BrushCache.Of(Entry.Level switch { ActivityLevel.Success => success, ActivityLevel.Warning => warning, ActivityLevel.Error => error, _ => info });
    public Brush DotBrush => BrushCache.Of(Entry.Level switch
    {
        ActivityLevel.Success => theme.Good,
        ActivityLevel.Warning => theme.Warn,
        ActivityLevel.Error => theme.Error,
        _ => theme.TextMuted
    });

    public void Toggle() { if (!HasDetail) return; expanded = !expanded; Changed(nameof(DetailVisibility)); Changed(nameof(Chevron)); Changed(nameof(OutputDocument)); }
    public void SetCopied(bool value) { copied = value; Changed(nameof(CopyGlyph)); }
    internal void SetTheme(AppTheme value) { theme = value; foreach (var name in new[] { nameof(DotBrush), nameof(CardBrush), nameof(CardBorder), nameof(IconBrush), nameof(ChipBrush), nameof(OutputBrush) }) Changed(name); }
    public void Update(ActivityEntry value)
    {
        Entry = value; document = null;
        foreach (var name in new[] { nameof(Message), nameof(Detail), nameof(HasDetail), nameof(DetailVisibility), nameof(ChevronVisibility), nameof(Chevron), nameof(Exact), nameof(Meta), nameof(DotBrush), nameof(CountText), nameof(CountVisibility), nameof(Source), nameof(ExitCode), nameof(SourceVisibility), nameof(ExitCodeVisibility), nameof(Output), nameof(OutputVisibility), nameof(OutputDocument) }) Changed(name);
    }
    // Screen readers announce a list item by its string form.
    public override string ToString() => $"{Entry.Level}: {Message}. {Meta}";

    private static string Stamp(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        var today = DateTime.Now.Date;
        return local.Date == today ? $"Today {local:t}" : local.Date == today.AddDays(-1) ? $"Yesterday {local:t}" : local.Year == today.Year ? $"{local:MMM d}, {local:t}" : $"{local:d MMM yyyy}, {local:t}";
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
    private CancellationTokenSource? typing;
    private AppTheme theme = ThemeCatalog.DefaultDark;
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

    public string Summary => Rows.Count == log.Count ? Plural(Rows.Count) : $"{Rows.Count} of {Plural(log.Count)}";
    public string StorageWarning => log.StorageError is { } error ? "Activity can’t be saved to disk, so it will be lost when TidyWindow closes. " + error : "";
    public Visibility StorageWarningVisibility => log.StorageError is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility EmptyVisibility => Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ListVisibility => Rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    public EmptyScene Scene => log.Count == 0 ? EmptyScene.Page : EmptyScene.Search;
    public string EmptyTitle => log.Count == 0 ? "Nothing to report" : "No matching entries";
    public string EmptyDetail => log.Count == 0 ? "Installs, setup results and problems appear here. Routine activity is not recorded." : "Change the filters to see more.";
    public IReadOnlyList<ActivityEntry> Visible => Rows.Select(x => x.Entry).Reverse().ToArray();

    /// <summary>
    /// Narrows the list. A change of level or area applies at once. Typed text waits until typing pauses, because rebuilding hundreds of
    /// rows on every keystroke is what makes a search box feel stuck; the last text typed is the one that is applied.
    /// </summary>
    public void SetFilter(ActivityFilter value)
    {
        typing?.Cancel(); typing = null;
        var typed = value with { Text = filter.Text } == filter;
        filter = value;
        if (!typed || settle <= TimeSpan.Zero) { Reload(); return; }
        var wait = typing = new CancellationTokenSource();
        _ = Task.Delay(settle, wait.Token).ContinueWith(_ => post(() => { if (ReferenceEquals(typing, wait)) { typing = null; Reload(); } }), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    /// <summary>Recolours every entry for a theme. Called again for a different theme of the same kind, which the old light/dark flag could not tell apart.</summary>
    internal void SetTheme(AppTheme value) { if (ReferenceEquals(theme, value)) return; theme = value; foreach (var row in Rows) row.SetTheme(value); }

    private static string Plural(int count) => count == 1 ? "1 entry" : $"{count} entries";
    private void OnWritten(ActivityEntry entry) => post(() => Apply(entry));
    private void OnCleared() => post(Reload);

    // A row that is still shown keeps its instance, so an entry the person opened stays open while the filter changes around it.
    private void Reload()
    {
        var kept = new Dictionary<string, LogRow>();
        var rows = new List<LogRow>();
        foreach (var entry in log.Snapshot().Reverse().Where(filter.Matches))
        {
            if (byId.TryGetValue(entry.Id, out var row)) { if (!ReferenceEquals(row.Entry, entry)) row.Update(entry); }
            else row = new LogRow(entry, theme);
            kept[entry.Id] = row; rows.Add(row);
        }
        byId = kept;
        Rows.Reset(rows);
        Refreshed();
    }

    // A repeat updates its row and moves it to the top rather than adding another.
    private void Apply(ActivityEntry entry)
    {
        byId.TryGetValue(entry.Id, out var row);
        if (!filter.Matches(entry))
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
        Refreshed();
    }

    private void Refreshed()
    {
        foreach (var name in new[] { nameof(Summary), nameof(StorageWarning), nameof(StorageWarningVisibility), nameof(EmptyVisibility), nameof(ListVisibility), nameof(EmptyTitle), nameof(EmptyDetail), nameof(Scene) }) Changed(name);
    }

    public void Dispose() { typing?.Cancel(); log.Written -= OnWritten; log.Cleared -= OnCleared; }
}
