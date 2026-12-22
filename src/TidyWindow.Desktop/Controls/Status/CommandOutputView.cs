using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

internal static class OutputPalette
{
    // One managed notification from the window's existing UISettings listener. Some unpackaged
    // Windows installations reject AccessibilitySettings.HighContrastChanged with 0x80070490.
    public static event Action? Changed;
    public static void Refresh() { SystemUi.Refresh(); Changed?.Invoke(); }
    public static Brush Brush(OutputTone tone, bool light)
    {
        // High contrast: the person's own text colour. Read through the guarded helper, which keeps the answer until the colours change,
        // because this runs for every line of output.
        if (SystemUi.HighContrast) return new SolidColorBrush(SystemUi.Color(Windows.UI.ViewManagement.UIColorType.Foreground, light ? Colors.Black : Colors.White));
        // Otherwise the colours of the theme in use, which keep the same contrast on the page in every theme.
        var theme = ThemeEngine.Current;
        return BrushCache.Of(tone switch
        {
            OutputTone.Success => theme.Good,
            OutputTone.Warning => theme.Warn,
            OutputTone.Error => theme.Error,
            OutputTone.Information or OutputTone.Progress => theme.Info,
            OutputTone.Muted => theme.TextMuted,
            _ => theme.TextPrimary
        });
    }
    /// <summary>The tinted fill behind a status badge. High contrast has none: the badge is outlined instead.</summary>
    public static Brush Soft(OutputTone tone)
    {
        if (SystemUi.HighContrast) return BrushCache.Transparent;
        var theme = ThemeEngine.Current;
        return BrushCache.Of(tone switch
        {
            OutputTone.Success => theme.GoodSoft,
            OutputTone.Warning => theme.WarnSoft,
            OutputTone.Error => theme.ErrorSoft,
            OutputTone.Information or OutputTone.Progress => theme.InfoSoft,
            _ => theme.Badge
        });
    }
    /// <summary>Quiet structure: the rule beside quoted output.</summary>
    public static Brush Rule(bool light) => SystemUi.HighContrast ? Brush(OutputTone.Normal, light) : BrushCache.Of(ThemeEngine.Current.BorderStrong);
}

public sealed class CommandOutputView : UserControl
{
    private readonly RichTextBlock text = new() { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Stretch, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(nameof(Document), typeof(object), typeof(CommandOutputView), new PropertyMetadata(null, (sender, _) => ((CommandOutputView)sender).Render(fresh: false)));
    public object? Document { get => GetValue(DocumentProperty); set => SetValue(DocumentProperty, value); }
    private bool listening;
    // What the paragraphs show now, and the theme they were coloured for, so an update only touches what changed.
    private IReadOnlyList<FormattedOutputLine> shown = [];
    private AppTheme? shownTheme;
    // The most lines a document may have dropped from its top for the rest to be kept in place; past that it is rebuilt.
    private const int MaxDrop = 64;
    // Every line's text starts at the same column; the status badges sit in the gutter to its left.
    private const double BadgeWidth = 58, Gutter = BadgeWidth + 10, MarkerWidth = 22;
    private static readonly FontFamily BadgeFont = new("Segoe UI Variable Text, Segoe UI");

    public CommandOutputView()
    {
        Content = text;
        // Command output is English console text, so it reads left to right in every language.
        FlowDirection = FlowDirection.LeftToRight;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        ActualThemeChanged += (_, _) => Render(fresh: true);
        Loaded += (_, _) => { if (!listening) { OutputPalette.Changed += Recolour; listening = true; } Render(fresh: false); };
        Unloaded += (_, _) => { if (listening) { OutputPalette.Changed -= Recolour; listening = false; } };
    }

    private void Recolour() => Render(fresh: true);

    /// <summary>
    /// Brings the paragraphs in line with <see cref="Document"/>. Output grows a few lines at a time, up to ten times a second while a command
    /// runs, so only the difference is touched: new lines go on the end, lines the document dropped from its top come off, and the rest stay
    /// put, with the person's text selection. <paramref name="fresh"/> redraws everything, for a change of theme.
    /// </summary>
    private void Render(bool fresh)
    {
        var lines = Document as IReadOnlyList<FormattedOutputLine> ?? [];
        var theme = ThemeEngine.Current;
        // Nothing shown and nothing to show: there is no work, and none of the setup below is needed.
        if (lines.Count == 0 && shown.Count == 0 && text.Blocks.Count == 0) { shownTheme = theme; return; }
        text.FontFamily = FontFamily; text.FontSize = FontSize;
        // The same document in the same theme is already on screen (a Loaded after the document was set): nothing to compare, nothing to rebuild.
        if (!fresh && ReferenceEquals(theme, shownTheme) && ReferenceEquals(lines, shown) && text.Blocks.Count == shown.Count) return;
        var light = ActualTheme == ElementTheme.Light;
        if (fresh || !ReferenceEquals(theme, shownTheme) || text.Blocks.Count != shown.Count) { text.Blocks.Clear(); shown = []; }
        var (keep, drop, note) = Overlap(shown, lines);
        for (var i = 0; i < drop; i++) text.Blocks.RemoveAt(keep);
        var brushes = new Dictionary<OutputTone, Brush>();
        Brush Ink(OutputTone tone) => brushes.TryGetValue(tone, out var brush) ? brush : brushes[tone] = OutputPalette.Brush(tone, light);
        var lineHeight = Math.Round(FontSize * 1.6);
        Paragraph Make(FormattedOutputLine line, int index)
        {
            var paragraph = new Paragraph { LineHeight = lineHeight, Margin = new Thickness(Gutter, 0, 0, 2) };
            switch (line.Role)
            {
                case OutputRole.Heading:
                    // A step starts a group: space above it, its badge in the gutter, its title in strong text.
                    paragraph.Margin = new Thickness(0, index == 0 ? 0 : 12, 0, 3);
                    paragraph.Inlines.Add(Badge(line.Label, line.Tone));
                    paragraph.Inlines.Add(new Run { Text = line.Text, Foreground = Ink(line.Tone == OutputTone.Muted ? OutputTone.Muted : OutputTone.Normal), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    break;
                case OutputRole.Command:
                    // "would run" is a step that never ran: its command is there for the record, dimmed.
                    paragraph.Inlines.Add(Marker(line.Tone == OutputTone.Muted ? "" : "", Ink(line.Tone == OutputTone.Muted ? OutputTone.Muted : OutputTone.Information)));
                    if (line.Tone == OutputTone.Muted) paragraph.Inlines.Add(new Run { Text = "would run: ", Foreground = Ink(OutputTone.Muted), FontStyle = Windows.UI.Text.FontStyle.Italic });
                    paragraph.Inlines.Add(new Run { Text = line.Text, Foreground = Ink(OutputTone.Muted) });
                    break;
                case OutputRole.Meta:
                    paragraph.Inlines.Add(Marker(Glyph(line.Tone) ?? "", Ink(line.Tone)));
                    paragraph.Inlines.Add(new Run { Text = line.Text, Foreground = Ink(line.Tone) });
                    break;
                case OutputRole.Quote:
                    paragraph.Inlines.Add(Marker(null, line.Tone == OutputTone.Normal ? OutputPalette.Rule(light) : Ink(line.Tone)));
                    paragraph.Inlines.Add(new Run { Text = line.Text, Foreground = Ink(line.Tone) });
                    break;
                case OutputRole.Summary:
                    // The run's closing word stands apart from the last step.
                    paragraph.Margin = new Thickness(Gutter, index == 0 ? 0 : 12, 0, 2);
                    paragraph.Inlines.Add(Marker(Glyph(line.Tone) ?? "", Ink(line.Tone)));
                    paragraph.Inlines.Add(new Run { Text = line.Text, Foreground = Ink(line.Tone), FontWeight = line.Tone == OutputTone.Muted ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold });
                    break;
                default:
                    if (line.Nested) paragraph.Margin = new Thickness(Gutter + MarkerWidth, 0, 0, 2);
                    else if (line.Label.Length > 0) { paragraph.Margin = new Thickness(0, 0, 0, 2); paragraph.Inlines.Add(Badge(line.Label, line.Tone)); }
                    paragraph.Inlines.Add(new Run { Text = line.Text, Foreground = Ink(line.Tone) });
                    break;
            }
            return paragraph;
        }
        // A fixed-width column before a step's lines, so their text lines up whatever the mark: an icon, or for quoted output a rule that
        // runs unbroken from one quoted line to the next.
        InlineUIContainer Marker(string? glyph, Brush brush)
        {
            FrameworkElement mark = glyph is null
                ? new Border { Width = 2, Height = lineHeight + 2, Background = brush, CornerRadius = new CornerRadius(1), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(5, 0, 0, 0) }
                : new FontIcon { Glyph = glyph, FontSize = 11, Foreground = brush, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            mark.IsHitTestVisible = false;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(mark, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            var cell = new Grid { Width = MarkerWidth, Height = glyph is null ? lineHeight + 2 : lineHeight, Children = { mark } };
            cell.RenderTransform = new TranslateTransform { Y = Math.Round(FontSize * 0.2 + (glyph is null ? 1 : 2)) };
            return new InlineUIContainer { Child = cell };
        }
        InlineUIContainer Badge(string label, OutputTone tone)
        {
            var ink = Ink(tone);
            var badge = new Border
            {
                Width = BadgeWidth, Height = 17, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, Gutter - BadgeWidth, 0),
                Background = OutputPalette.Soft(tone), BorderBrush = SystemUi.HighContrast ? ink : null, BorderThickness = new Thickness(SystemUi.HighContrast ? 1 : 0),
                // Sits the badge on the text's centre line rather than on its baseline.
                RenderTransform = new TranslateTransform { Y = Math.Round((lineHeight - 17) / 2 + FontSize * 0.2) },
                Child = new TextBlock
                {
                    Text = label, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, CharacterSpacing = 40, Foreground = ink,
                    FontFamily = BadgeFont, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(badge, label);
            return new InlineUIContainer { Child = badge };
        }
        if (note) text.Blocks.Insert(keep, Make(lines[keep], keep));
        // Everything in place now matches the document up to here; the rest is new.
        for (var i = keep + (note ? 1 : 0) + (shown.Count - keep - drop); i < lines.Count; i++) text.Blocks.Add(Make(lines[i], i));
        shown = lines; shownTheme = theme;
    }

    // Segoe Fluent Icons: CheckMark, Warning, ErrorBadge.
    private static string? Glyph(OutputTone tone) => tone switch { OutputTone.Success => "", OutputTone.Warning => "", OutputTone.Error => "", _ => null };

    // (keep, drop, note): the first `keep` shown lines are unchanged; the next `drop` are gone from the document; `note` says the document has
    // one new line where they were (its "earlier lines omitted" note) before the remaining shown lines carry on. Whatever the answer, applying
    // it leaves the paragraphs equal to the document: when nothing overlaps, everything after the common start is replaced.
    private static (int Keep, int Drop, bool Note) Overlap(IReadOnlyList<FormattedOutputLine> shown, IReadOnlyList<FormattedOutputLine> lines)
    {
        var keep = 0;
        while (keep < shown.Count && keep < lines.Count && shown[keep] == lines[keep]) keep++;
        if (keep == shown.Count) return (keep, 0, false);
        for (var drop = 1; keep + drop < shown.Count && drop <= MaxDrop; drop++)
        {
            if (Continues(shown, keep + drop, lines, keep)) return (keep, drop, false);
            if (Continues(shown, keep + drop, lines, keep + 1)) return (keep, drop, true);
        }
        return (keep, shown.Count - keep, false);
    }

    // True when every shown line from `from` on appears, in order, in the document from `at` on.
    private static bool Continues(IReadOnlyList<FormattedOutputLine> shown, int from, IReadOnlyList<FormattedOutputLine> lines, int at)
    {
        if (lines.Count - at < shown.Count - from) return false;
        for (var i = 0; from + i < shown.Count; i++) if (shown[from + i] != lines[at + i]) return false;
        return true;
    }
}
