using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>The icon and colour a kind of problem is drawn with: the error colour for the serious ones, the warning colour for the rest.</summary>
internal static class CrashLook
{
    public static string Icon(CrashKind kind) => kind switch
    {
        CrashKind.AppCrash => "CrashApp",
        CrashKind.AppHang => "CrashHang",
        CrashKind.AppStartFailure => "CrashStart",
        CrashKind.BlueScreen => "CrashScreen",
        CrashKind.UnexpectedShutdown => "CrashPower",
        CrashKind.ServiceFailure => "CrashService",
        CrashKind.DriverReset => "CrashDriver",
        CrashKind.HardwareError => "CrashHardware",
        CrashKind.StorageError => "CrashDisk",
        CrashKind.LowMemory => "CrashMemory",
        CrashKind.NetworkProblem => "CrashNetwork",
        CrashKind.DeviceProblem => "CrashDevice",
        CrashKind.UpdateFailure => "CrashUpdate",
        _ => "CrashApp"
    };

    private static ThemeColor Color(AppTheme theme, CrashKind kind) =>
        kind is CrashKind.AppCrash or CrashKind.BlueScreen or CrashKind.HardwareError or CrashKind.StorageError ? theme.Error : theme.Warn;

    public static Brush Ink(AppTheme theme, CrashKind kind) => BrushCache.Of(Color(theme, kind));
    // High contrast knows no tints.
    public static Brush Soft(AppTheme theme, CrashKind kind) => BrushCache.Of(SystemUi.HighContrast ? theme.Canvas : theme.Panel.Mix(Color(theme, kind), 0.14));
}

/// <summary>
/// One line of the Windows or Timeline table. On the timeline it is a single entry; on the Windows tab it stands for every time the same problem happened,
/// newest first.
/// </summary>
public sealed class CrashEventRow : ObservableState
{
    private AppTheme theme;
    private string day = "", dayDate = "";
    private int dayCount;
    private bool dayEnd;

    internal CrashEventRow(string key, IReadOnlyList<CrashEvent> occurrences, AppTheme theme) { Key = key; Occurrences = occurrences; this.theme = theme; }

    public string Key { get; }
    public IReadOnlyList<CrashEvent> Occurrences { get; private set; }
    public CrashEvent Event => Occurrences[0];
    public int Total => Occurrences.Sum(x => x.Repeats);
    public string Headline => Event.Headline;
    public string Type => Event.Kind.Label();
    public string Count => Total.ToString("N0", L.Culture);
    public string Repeats => Total > 1 ? $"×{Count}" : "";
    public string Last => CrashTime.Short(Event.Time);
    public string Clock => Event.Time.ToLocalTime().ToString("t", L.Culture);
    public string Icon => CrashLook.Icon(Event.Kind);
    public string IconFill => Icon + "Fill";
    public Brush IconBrush => CrashLook.Ink(theme, Event.Kind);
    public Brush IconSoftBrush => CrashLook.Soft(theme, Event.Kind);
    /// <summary>The heading above this row, on the first row of each day of the timeline. Each day's rows are drawn as one card.</summary>
    public string Day => day;
    public string DayDate => dayDate;
    public string DayCount => dayCount.ToString("N0", L.Culture);
    public Visibility DayVisibility => day.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public CornerRadius Corners => new(day.Length > 0 ? 8 : 0, day.Length > 0 ? 8 : 0, dayEnd ? 8 : 0, dayEnd ? 8 : 0);
    public Thickness CardEdge => new(1, day.Length > 0 ? 1 : 0, 1, dayEnd ? 1 : 0);
    /// <summary>The hairline under a row; the last of a day is closed by the card's own edge.</summary>
    public Thickness Separator => new(0, 0, 0, dayEnd ? 0 : 1);

    internal void Update(IReadOnlyList<CrashEvent> occurrences)
    {
        if (Occurrences.SequenceEqual(occurrences)) return;
        Occurrences = occurrences;
        foreach (var name in new[] { nameof(Headline), nameof(Count), nameof(Repeats), nameof(Last), nameof(Clock) }) Changed(name);
    }

    internal void SetDay(string heading, string date, int count, bool end)
    {
        if (day == heading && dayDate == date && dayCount == count && dayEnd == end) return;
        (day, dayDate, dayCount, dayEnd) = (heading, date, count, end);
        foreach (var name in new[] { nameof(Day), nameof(DayDate), nameof(DayCount), nameof(DayVisibility), nameof(Corners), nameof(CardEdge), nameof(Separator) }) Changed(name);
    }
    internal void SetTheme(AppTheme value) { theme = value; Changed(nameof(IconBrush)); Changed(nameof(IconSoftBrush)); }
    // A screen reader announces a list item by its string form.
    public override string ToString() => $"{Headline}. {Type}. {Last}. {Repeats}";
}

/// <summary>One program in the By app table.</summary>
public sealed class CrashAppRow : ObservableState
{
    private CrashApp current;
    private DateTimeOffset now = DateTimeOffset.Now;
    private ImageSource? icon;

    internal CrashAppRow(CrashApp app) => current = app;

    public CrashApp App => current;
    public string Key => current.Key;
    public string Name => current.Name;
    public string Path => current.Path;
    public ImageSource? Icon => icon;
    public IconQuery IconQuery => new(current.Name, ExePath: current.Path);
    public string Count => current.Total.ToString("N0", L.Culture);
    public string Last => CrashTime.Ago(current.Last, now);
    public IReadOnlyList<DayBar> Days
    {
        get
        {
            var peak = Math.Max(1, current.Daily.Max());
            var today = now.Date;
            return current.Daily.Select((n, i) =>
            {
                var day = today.AddDays(i - (current.Daily.Count - 1));
                return new DayBar(n == 0 ? 2 : 4 + 12.0 * n / peak, n == 0 ? 0.3 : 1, n == 0 ? L.Format("crashes.none_on", ("day", day.ToString("ddd d MMM", L.Culture))) : L.Format("crashes.on", ("n", n), ("day", day.ToString("ddd d MMM", L.Culture))));
            }).ToList();
        }
    }

    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }

    public void Update(CrashApp app, DateTimeOffset clock)
    {
        current = app; now = clock;
        foreach (var name in new[] { nameof(App), nameof(Name), nameof(Path), nameof(Count), nameof(Last), nameof(Days) }) Changed(name);
    }

    public override string ToString() => $"{L.Plural("crashes.problems", current.Total, ("name", Name))}. {Last}";
}
