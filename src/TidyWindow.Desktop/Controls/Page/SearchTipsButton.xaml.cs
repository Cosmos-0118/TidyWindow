using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The (?) beside a search box. It opens a short guide: a title, one line of intro, then groups of "what to type / what it does" with the examples in one aligned column.
/// Pick the guide with <see cref="Guide"/>; the rows live here so every search explains itself the same way.
/// </summary>
public sealed partial class SearchTipsButton : UserControl
{
    private sealed record Tip(string Type, string Does);
    private sealed record Group(string Title, Tip[] Tips);
    private sealed record GuideText(string Intro, Group[] Groups, string? Footer);

    private static readonly GuideText Files = new(
        "Type a name, or only a filter. Every word has to match. The boxes above add the same filters for you.",
        [
            new("Words", [new("invoice 2026", "Both words"), new("\"tax return\"", "Exact phrase"), new("-draft", "Leave out"), new("*.png  d?ta*", "Wildcards")]),
            new("Kind", [new("kind:image|video", "Either kind. Also document, pdf, spreadsheet, installer, archive, code, folder"), new("ext:psd|ai", "Exact extensions")]),
            new("Size", [new("size:>100mb", "Also <, >=, <=, ="), new("size:1mb..10mb", "A range"), new("size:empty", "Or tiny, small, medium, large, huge")]),
            new("Date", [new("date:today", "Or yesterday, week, month, 7d, 2w, 3m, 1y, 2026-10-25, 2026-10, 2026"), new("after:2026-10-01", "Only after that day"), new("before:2026-11-01", "Only before that day")]),
            new("Where and order", [new("in:downloads", "Inside a folder"), new("name:setup", "In the file name only"), new("sort:newest", "Or oldest, largest, smallest, name, used (opened most)")]),
            new("Smart filters", [new("is:empty", "Empty folders"), new("child:package.json", "Folders holding that file (or has:.git)"), new("depth:3", "Folders three deep; also depth:2..4"), new("dupe:size", "Duplicate sizes, or dupe:name. Needs instant search")]),
        ],
        "Try: kind:installer in:downloads size:>50mb");

    private static readonly GuideText Repairs = new(
        "Type words to find them anywhere: the repair's name, what it changed, the path, the date or the kind. Every word has to match.",
        [
            new("Words", [new("cmake rust", "Both words"), new("\"start menu\"", "Exact phrase"), new("-python", "Leave out")]),
            new("Filters", [new("kind:folder|shortcut", "Either kind"), new("size:>100mb", "Also <, >=, <=, ="), new("path:programdata", "Where it was"), new("repair:leftovers", "Which repair"), new("admin:yes", "Needed administrator")]),
            new("Date", [new("date:today", "Or yesterday, week, month, 2026-10-25, 2026-10"), new("after:2026-10-01", "Only after that day"), new("before:2026-11-01", "Only before that day")]),
        ],
        null);

    private static readonly GuideText Crashes = new(
        "Type any words: each one must appear somewhere in the event. Small typos are forgiven.",
        [
            new("Words", [new("chrome freeze", "Both words"), new("\"access violation\"", "Exact phrase"), new("-edge", "Leave out")]),
            new("Fields", [new("app:chrome", "The program"), new("module:nvlddmkm", "The module that failed"), new("code:c0000005", "The error code"), new("version:130", "The program version"), new("source:\"Application Error\"", "Where it was logged")]),
            new("Kind and time", [new("kind:hang", "Or crash, bsod, windows, service"), new("since:7d", "Or yesterday, 2026-10-01"), new("before:2d", "Only older than that")]),
        ],
        "Several values for one field (app:chrome app:edge) mean either.");

    public static readonly DependencyProperty GuideProperty = DependencyProperty.Register(nameof(Guide), typeof(string), typeof(SearchTipsButton), new PropertyMetadata("Files"));

    /// <summary>Which search this explains: Files, Repairs or Crashes.</summary>
    public string Guide { get => (string)GetValue(GuideProperty); set => SetValue(GuideProperty, value); }

    public SearchTipsButton() => InitializeComponent();

    // Built when the popup opens, so a page that never shows it pays nothing.
    private void FlyoutOpening(object? sender, object e) => Build();

    private void Build()
    {
        var guide = Guide switch { "Repairs" => Repairs, "Crashes" => Crashes, _ => Files };
        var resources = Application.Current.Resources;
        var title = (Style)resources["PopoverTitle"];
        var body = (Style)resources["PopoverBody"];
        var label = (Style)resources["PopoverSectionLabel"];
        var code = (Style)resources["PopoverCode"];
        var band = (Style)resources["PopoverBand"];
        var footer = (Style)resources["PopoverFooterBand"];

        // One column width for every group, sized to the longest example, so the descriptions line up from top to bottom.
        var typeWidth = guide.Groups.SelectMany(g => g.Tips).Max(t => t.Type.Length) * 7.4 + 16;

        // Full-width bands, as in the other popups: the heading, the groups under a hairline, then an optional recessed footer. Every colour comes from a style,
        // so the bands follow a theme change and High Contrast by themselves.
        Body.Children.Clear();
        var header = new StackPanel { Spacing = 3, Padding = new Thickness(16, 14, 16, 12) };
        header.Children.Add(new TextBlock { Text = "Search tips", Style = title });
        header.Children.Add(new TextBlock { Text = guide.Intro, Style = body });
        Body.Children.Add(header);

        var groups = new StackPanel { Spacing = 12 };
        foreach (var group in guide.Groups)
        {
            var section = new StackPanel { Spacing = 6 };
            section.Children.Add(new TextBlock { Text = group.Title, Style = label });

            var rows = new Grid { RowSpacing = 5, ColumnSpacing = 12 };
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(typeWidth) });
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < group.Tips.Length; i++)
            {
                rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var type = new TextBlock { Text = group.Tips[i].Type, Style = code };
                var does = new TextBlock { Text = group.Tips[i].Does, Style = body };
                Grid.SetRow(type, i);
                Grid.SetRow(does, i);
                Grid.SetColumn(does, 1);
                rows.Children.Add(type);
                rows.Children.Add(does);
            }
            section.Children.Add(rows);
            groups.Children.Add(section);
        }
        Body.Children.Add(new Border { Style = band, Padding = new Thickness(16, 12, 16, 14), Child = groups });

        if (guide.Footer is { } note)
            Body.Children.Add(new Border { Style = footer, Child = new TextBlock { Text = note, Style = (Style)resources["PopoverFootnote"] } });
    }
}
