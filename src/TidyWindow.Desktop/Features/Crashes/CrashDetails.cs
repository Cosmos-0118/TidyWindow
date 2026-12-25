using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>How heavy one entry of the pop-up's timeline is, which picks its colour.</summary>
public enum CrashWeight { Light, Medium, Heavy }

/// <summary>One point on the pop-up's timeline: what and when, opening that one entry.</summary>
public sealed record CrashLine(string Title, string Note, CrashEvent Event, CrashWeight Weight)
{
    public string Count { get; init; } = "";
    /// <summary>This entry's size next to the biggest one, for its bar.</summary>
    public double Share { get; init; }
    public bool IsFirst { get; init; }
    public bool IsLast { get; init; }
    private ThemeColor Color => Weight switch { CrashWeight.Heavy => ThemeEngine.Effective.Error, CrashWeight.Medium => ThemeEngine.Effective.Warn, _ => ThemeEngine.Effective.Info };
    public Brush Ink => BrushCache.Of(Color);
    public Brush Halo => BrushCache.Of(SystemUi.HighContrast ? ThemeEngine.Effective.Canvas : ThemeEngine.Effective.Elevated.Mix(Color, 0.28));
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BarVisibility => Count.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AboveVisibility => IsFirst ? Visibility.Collapsed : Visibility.Visible;
    public Visibility BelowVisibility => IsLast ? Visibility.Collapsed : Visibility.Visible;
    public string Name => string.Join(". ", new[] { Title, Note, Count }.Where(x => x.Length > 0));
}

/// <summary>Everything the pop-up shows about one problem or one program.</summary>
public sealed class CrashDetails
{
    private CrashDetails() { }

    public string Title { get; private init; } = "";
    public string Lead { get; private init; } = "";
    public string Times { get; private init; } = "";
    public string First { get; private init; } = "";
    public string Last { get; private init; } = "";
    /// <summary>With nothing to span (once, or all in the same minute) a single date stands where the line would be.</summary>
    public Visibility SpanVisibility => Shown(First != Last);
    public Visibility MomentVisibility => Shown(First == Last);
    public Brush FromInk => BrushCache.Of(ThemeEngine.Effective.Info);
    public Brush ToInk => BrushCache.Of(ThemeEngine.Effective.Warn);
    public Brush FromLine => Fade(0, 0.5);
    /// <summary>The line into and out of a single moment, in the problem's own colour, fading away from it.</summary>
    public Brush LeadIn => Glow(0, 255);
    public Brush LeadOut => Glow(255, 0);

    private Brush Glow(byte from, byte to)
    {
        var colour = ((SolidColorBrush)IconBrush).Color;
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
        brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(from, colour.R, colour.G, colour.B), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(to, colour.R, colour.G, colour.B), Offset = 1 });
        return brush;
    }
    public Brush ToLine => Fade(0.5, 1);

    /// <summary>One half of the line, which runs from the first colour to the last behind the count.</summary>
    private static Brush Fade(double from, double to)
    {
        var (start, end) = (ThemeEngine.Effective.Info, ThemeEngine.Effective.Warn);
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0) };
        brush.GradientStops.Add(new GradientStop { Color = ((SolidColorBrush)BrushCache.Of(start.Mix(end, from))).Color, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = ((SolidColorBrush)BrushCache.Of(start.Mix(end, to))).Color, Offset = 1 });
        return brush;
    }

    /// <summary>The "What happened" page: the explanation's first sentence, the reason Windows recorded, and the rest of the advice one point at a time.</summary>
    public string Summary { get; private init; } = "";
    public string Reason { get; private init; } = "";
    public IReadOnlyList<string> Points { get; private init; } = [];
    public Visibility ExplainVisibility => Shown(Summary.Length > 0 || Reason.Length > 0);
    public Visibility SummaryVisibility => Shown(Summary.Length > 0);
    public Visibility ReasonVisibility => Shown(Reason.Length > 0);
    public Visibility PointsVisibility => Shown(Points.Count > 0);
    public Visibility LinesDividerVisibility => Shown(Lines.Count > 0 && ExplainVisibility == Visibility.Visible);
    public IReadOnlyList<CrashFact> Facts { get; private init; } = [];
    public IReadOnlyList<CrashFact> Technical { get; private init; } = [];
    public IReadOnlyList<SignatureRow> Signatures { get; private init; } = [];
    public IReadOnlyList<CrashLine> Lines { get; private init; } = [];
    public string LinesTitle { get; private init; } = "";
    /// <summary>The newest entry, which the web search, the Windows report and the program's folder refer to.</summary>
    public CrashEvent? Event { get; private init; }
    public CrashApp? App { get; private init; }
    public IReadOnlyList<CrashEvent> Occurrences { get; private init; } = [];
    public ImageSource? Image { get; private init; }
    public CrashKind Kind { get; private init; }

    public string Icon => CrashLook.Icon(Kind);
    public string IconFill => Icon + "Fill";
    public Brush IconBrush => CrashLook.Ink(ThemeEngine.Effective, Kind);
    public Brush IconSoftBrush => CrashLook.Soft(ThemeEngine.Effective, Kind);
    public Visibility ImageVisibility => Image is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility TileVisibility => Image is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LeadVisibility => Shown(Lead.Length > 0);
    public Visibility FactsVisibility => Shown(Facts.Count > 0);
    public Visibility SignaturesVisibility => Shown(Signatures.Count > 0);
    public Visibility LinesVisibility => Shown(Lines.Count > 0);
    public Visibility TechnicalVisibility => Shown(Technical.Count > 0);
    public Visibility RowsVisibility => Shown(ExplainVisibility == Visibility.Visible || Lines.Count > 0 || Technical.Count > 0);
    public Visibility DividerVisibility => Shown((ExplainVisibility == Visibility.Visible || Lines.Count > 0) && Technical.Count > 0);
    public string LinesCount => Lines.Count.ToString("N0", L.Culture);
    public string CopyLabel => App is null ? L.Get("crashes.copy_details") : L.Get("crashes.copy_summary");
    public Visibility SearchVisibility => Shown(App is null);
    public Visibility ReportVisibility => Shown(Event?.ReportFolder.Length > 0);
    public Visibility ProgramVisibility => Shown(App is null ? Event is { } e && e.Kind.IsApp() && e.AppPath.Length > 0 : App.Path.Length > 0);
    public string ProgramPath => App?.Path ?? Event?.AppPath ?? "";

    public string CopyText => App is null ? CrashReport.Format(Occurrences) : CrashReport.Format(App);

    private static Visibility Shown(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>One entry, or every time the same problem happened (newest first).</summary>
    public static CrashDetails Of(IReadOnlyList<CrashEvent> occurrences)
    {
        var latest = occurrences[0];
        var total = occurrences.Sum(x => x.Repeats);
        // A .NET program's detail is its stack trace, which stays with the facts; anything else is a sentence and belongs with the explanation.
        var reason = latest.Managed.Length > 0 || latest.Headline.Contains(latest.Detail, StringComparison.OrdinalIgnoreCase) ? "" : latest.Detail;
        var sentences = Sentences(latest.Explanation);
        return new CrashDetails
        {
            Title = latest.Headline,
            Summary = sentences.FirstOrDefault() ?? "",
            Reason = reason,
            Points = sentences.Skip(1).ToList(),
            Times = Count(total),
            First = CrashTime.Stamp(occurrences.Min(x => x.Began)),
            Last = CrashTime.Stamp(occurrences.Max(x => x.Time)),
            Facts = BuildFacts(latest, primary: true).Where(x => latest.Managed.Length > 0 || x.Value != latest.Detail).ToList(),
            Technical = BuildFacts(latest, primary: false),
            Lines = occurrences.Count < 2 ? [] : Timeline(occurrences),
            LinesTitle = L.Get("crashes.when_it_happened"),
            Event = latest,
            Occurrences = occurrences,
            Kind = latest.Kind
        };
    }

    public static CrashDetails Of(CrashApp app, ImageSource? image)
    {
        var kinds = new[]
        {
            app.Crashes > 0 ? L.Plural("crashes.crashes_2", app.Crashes, ("count", app.Crashes.ToString("N0", L.Culture))) : "",
            app.Hangs > 0 ? L.Format("crashes.not_responding_2", ("hangs", app.Hangs.ToString("N0", L.Culture))) : "",
            app.StartFailures > 0 ? L.Format("crashes.could_not_start", ("startFailures", app.StartFailures.ToString("N0", L.Culture))) : ""
        }.Where(x => x.Length > 0).ToArray();
        var facts = new List<CrashFact>();
        if (app.Versions.Count > 0)
            facts.Add(new(L.Get("crashes.version_label"), string.Join(", ", app.Versions.Take(5)) + (app.Versions.Count > 5 ? ", …" : ""), false));
        if (app.Path.Length > 0) facts.Add(new(L.Get("crashes.program_file"), app.Path, true));
        return new CrashDetails
        {
            Title = app.Name,
            // The count is said once: on the line, by name when there is one kind, and broken down above it only when there are several.
            Lead = kinds.Length > 1 ? string.Join(" · ", kinds) : "",
            Times = kinds.Length == 1 && app.Total > 1 ? kinds[0] : Count(app.Total),
            First = CrashTime.Stamp(app.First),
            Last = CrashTime.Stamp(app.Last),
            Facts = facts,
            Signatures = app.Signatures.Select(x => new SignatureRow($"{x.Count}×", x.Label)).ToList(),
            Lines = Ends(app.Events.Take(500).Select(x => new CrashLine(x.Headline, CrashTime.Span(x.Began, x.Time), x,
                x.Kind == CrashKind.AppCrash ? CrashWeight.Heavy : CrashWeight.Medium)).ToList()),
            LinesTitle = L.Get("crashes.what_happened"),
            App = app,
            Image = image,
            Kind = app.Crashes > 0 ? CrashKind.AppCrash : app.Hangs > 0 ? CrashKind.AppHang : CrashKind.AppStartFailure
        };
    }

    // A capital has to follow, so an abbreviation inside a sentence does not end it.
    private static string[] Sentences(string text) => Regex.Split(text.Trim(), @"(?<=[.!?])\s+(?=\p{Lu})").Where(x => x.Length > 0).ToArray();

    private static string Count(int total) => total == 1 ? L.Get("crashes.once") : L.Format("crashes.times", ("repeats", total.ToString("N0", L.Culture)));

    /// <summary>Each time it happened, coloured and measured against the worst of them.</summary>
    private static List<CrashLine> Timeline(IReadOnlyList<CrashEvent> occurrences)
    {
        var most = Math.Max(1, occurrences.Max(x => x.Repeats));
        return Ends(occurrences.Select(x =>
        {
            var share = (double)x.Repeats / most;
            return new CrashLine(CrashTime.Span(x.Began, x.Time), "", x, share >= 0.66 ? CrashWeight.Heavy : share >= 0.25 ? CrashWeight.Medium : CrashWeight.Light)
            {
                Count = L.Format("crashes.times", ("repeats", x.Repeats.ToString("N0", L.Culture))),
                Share = Math.Max(0.02, share)
            };
        }).ToList());
    }

    /// <summary>The rail stops at the first and last points.</summary>
    private static List<CrashLine> Ends(List<CrashLine> lines)
    {
        if (lines.Count == 0) return lines;
        lines[0] = lines[0] with { IsFirst = true };
        lines[^1] = lines[^1] with { IsLast = true };
        return lines;
    }

    /// <summary>The primary facts are what most people need; the rest is for someone filing a bug report.</summary>
    private static List<CrashFact> BuildFacts(CrashEvent e, bool primary)
    {
        var list = new List<CrashFact>();
        void Add(bool main, string label, string value, bool mono = false) { if (main == primary && value.Length > 0) list.Add(new(label, value, mono)); }
        Add(true, e.Kind.IsApp() ? L.Get("crashes.program") : L.Get("common.name"), e.Kind.IsApp() && e.AppVersion.Length > 0 ? L.Format("crashes.version", ("app", e.App), ("appVersion", e.AppVersion)) : e.App);
        Add(true, e.Kind == CrashKind.BlueScreen ? L.Get("crashes.possibly_related_driver") : L.Get("crashes.failed_in"), e.Module.Length > 0 ? (e.ModuleVersion.Length > 0 ? L.Format("crashes.version_2", ("module", e.Module), ("moduleVersion", e.ModuleVersion)) : e.Module) : "");
        Add(true, e.Kind == CrashKind.BlueScreen ? L.Get("crashes.stop_code") : L.Get("crashes.error_code"), e.Code.Length > 0 ? (e.CodeName.Length > 0 ? $"{e.Code} · {e.CodeName}" : e.Code) : "", true);
        Add(true, L.Get("crashes.exception"), e.Managed);
        Add(true, L.Get("common.details"), e.Detail, e.Managed.Length > 0);
        Add(false, L.Get("crashes.when"), e.Time.ToLocalTime().ToString("F", L.Culture));
        Add(false, L.Get("crashes.offset"), e.Offset, true);
        Add(false, L.Get("crashes.process"), e.ProcessId);
        Add(false, L.Get("crashes.program_file"), e.AppPath, true);
        Add(false, L.Get("crashes.module_file"), e.ModulePath, true);
        Add(false, L.Get("crashes.memory_dump"), e.DumpFile, true);
        Add(false, L.Get("crashes.recorded_by"), L.Format("crashes.event", ("source", e.Source.Replace("Microsoft-Windows-", "", StringComparison.Ordinal)), ("eventId", e.EventId)));
        Add(false, L.Get("crashes.report"), e.ReportId, true);
        return list;
    }
}
