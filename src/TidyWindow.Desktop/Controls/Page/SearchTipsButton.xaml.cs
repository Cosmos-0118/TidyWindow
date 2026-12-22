using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// The (?) beside a search box. It opens a short guide: a title, one line of intro, then groups of "what to type / what it does" with the examples in one aligned column.
/// Pick the guide with <see cref="Guide"/>; the rows live here so every search explains itself the same way.
/// </summary>
public sealed partial class SearchTipsButton : UserControl
{
    private sealed record Tip(string Type, string Does);
    private sealed record Group(string Title, Tip[] Tips);
    private sealed record GuideText(string Intro, Group[] Groups, string? Footer);

    private static GuideText Files => new(
        L.Get("control.type_a_name_or_only_a_filter_every_word"),
        [
            new(L.Get("control.words"), [new("invoice 2026", L.Get("control.both_words")), new("\"tax return\"", L.Get("control.exact_phrase")), new("-draft", L.Get("control.leave_out")), new("*.png  d?ta*", L.Get("control.wildcards"))]),
            new(L.Get("control.kind"), [new("kind:image|video", L.Get("control.either_kind_also_document_pdf_spreadsheet")), new("ext:psd|ai", L.Get("control.exact_extensions"))]),
            new(L.Get("common.size"), [new("size:>100mb", L.Get("control.also")), new("size:1mb..10mb", L.Get("control.a_range")), new("size:empty", L.Get("control.or_tiny_small_medium_large_huge"))]),
            new(L.Get("control.date"), [new("date:today", L.Get("control.or_yesterday_week_month_7d_2w_3m_1y_2026")), new("after:2026-10-01", L.Get("control.only_after_that_day")), new("before:2026-11-01", L.Get("control.only_before_that_day"))]),
            new(L.Get("control.where_and_order"), [new("in:downloads", L.Get("control.inside_a_folder")), new("name:setup", L.Get("control.in_the_file_name_only")), new("sort:newest", L.Get("control.or_oldest_largest_smallest_name_used"))]),
            new(L.Get("control.smart_filters"), [new("is:empty", L.Get("control.empty_folders")), new("child:package.json", L.Get("control.folders_holding_that_file_or_has_git")), new("depth:3", L.Get("control.folders_three_deep_also_depth_2_4")), new("dupe:size", L.Get("control.duplicate_sizes_or_dupe_name_needs"))]),
        ],
        L.Get("control.try_kind_installer_in_downloads_size_50mb"));

    private static GuideText Repairs => new(
        L.Get("control.type_words_to_find_them_anywhere_the"),
        [
            new(L.Get("control.words"), [new("cmake rust", L.Get("control.both_words")), new("\"start menu\"", L.Get("control.exact_phrase")), new("-python", L.Get("control.leave_out"))]),
            new(L.Get("control.filters"), [new("kind:folder|shortcut", L.Get("control.either_kind")), new("size:>100mb", L.Get("control.also")), new("path:programdata", L.Get("control.where_it_was")), new("repair:leftovers", L.Get("control.which_repair")), new("admin:yes", L.Get("control.needed_administrator"))]),
            new(L.Get("control.date"), [new("date:today", L.Get("control.or_yesterday_week_month_2026_10_25_2026")), new("after:2026-10-01", L.Get("control.only_after_that_day")), new("before:2026-11-01", L.Get("control.only_before_that_day"))]),
        ],
        null);

    private static GuideText Crashes => new(
        L.Get("control.type_any_words_each_one_must_appear"),
        [
            new(L.Get("control.words"), [new("chrome freeze", L.Get("control.both_words")), new("\"access violation\"", L.Get("control.exact_phrase")), new("-edge", L.Get("control.leave_out"))]),
            new(L.Get("control.fields"), [new("app:chrome", L.Get("control.the_program")), new("module:nvlddmkm", L.Get("control.the_module_that_failed")), new("code:c0000005", L.Get("control.the_error_code")), new("version:130", L.Get("control.the_program_version")), new("source:\"Application Error\"", L.Get("control.where_it_was_logged"))]),
            new(L.Get("control.kind_and_time"), [new("kind:hang", L.Get("control.or_crash_bsod_windows_service")), new("since:7d", L.Get("control.or_yesterday_2026_10_01")), new("before:2d", L.Get("control.only_older_than_that"))]),
        ],
        L.Get("control.several_values_for_one_field_app_chrome"));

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
        header.Children.Add(new TextBlock { Text = L.Get("control.search_tips"), Style = title });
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
