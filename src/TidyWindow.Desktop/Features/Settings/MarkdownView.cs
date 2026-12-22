using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// Draws GitHub Markdown (a release body) with the app's own theme: headings with an accent bar, tinted callouts, code blocks and pills, task lists, tables and links.
/// It is built from code, one element per block, from <see cref="MarkdownDocument"/>, and drawn again when the theme changes while it is on screen.
/// </summary>
public sealed class MarkdownView : UserControl
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(nameof(Markdown), typeof(string), typeof(MarkdownView),
        new PropertyMetadata("", (sender, _) => ((MarkdownView)sender).MarkdownChanged()));

    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    private readonly StackPanel host = new() { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
    private MarkdownDocument document = MarkdownDocument.Empty;
    private bool parsed, listening;

    public MarkdownView()
    {
        Content = host;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Loaded += (_, _) =>
        {
            if (!listening) { ThemeEngine.Changed += ThemeChanged; listening = true; }
            Render();
        };
        Unloaded += (_, _) =>
        {
            if (listening) { ThemeEngine.Changed -= ThemeChanged; listening = false; }
        };
    }

    /// <summary>The Markdown to show. An empty one shows that nothing was published.</summary>
    public string Markdown { get => (string?)GetValue(MarkdownProperty) ?? ""; set => SetValue(MarkdownProperty, value); }

    /// <summary>A link could not be opened: its address and why.</summary>
    public event Action<string, string>? LinkFailed;

    private void MarkdownChanged()
    {
        parsed = false;
        if (IsLoaded) Render();
    }

    private void ThemeChanged(AppTheme theme)
    {
        if (DispatcherQueue.HasThreadAccess) Render(); else DispatcherQueue.TryEnqueue(Render);
    }

    private void Render()
    {
        if (!parsed) { document = MarkdownDocument.Parse(Markdown); parsed = true; }
        host.Children.Clear();
        var palette = new Palette(ThemeEngine.Effective);
        if (document.IsEmpty)
        {
            host.Children.Add(new TextBlock { Text = L.Get("settings.no_release_notes_were_published_with_this"), FontSize = 13, Foreground = palette.Muted, TextWrapping = TextWrapping.Wrap });
            return;
        }
        foreach (var block in document.Blocks) host.Children.Add(Build(block, palette));
    }

    // ---- the theme's colours, as brushes ----

    private sealed class Palette(AppTheme theme)
    {
        public Brush Ink { get; } = BrushCache.Of(theme.TextPrimary);
        public Brush Muted { get; } = BrushCache.Of(theme.TextMuted);
        public Brush Dim { get; } = BrushCache.Of(theme.TextDim);
        public Brush Accent { get; } = BrushCache.Of(theme.Accent);
        public Brush AccentText { get; } = BrushCache.Of(theme.AccentText);
        public Brush AccentSoft { get; } = BrushCache.Of(theme.AccentSoft);
        public Brush Good { get; } = BrushCache.Of(theme.Good);
        public Brush Canvas { get; } = BrushCache.Of(theme.Canvas);
        public Brush Panel { get; } = BrushCache.Of(theme.Panel);
        public Brush Badge { get; } = BrushCache.Of(theme.Badge);
        public Brush Line { get; } = BrushCache.Of(theme.Border);

        public (Brush Bar, Brush Soft, string Title) Callout(CalloutKind kind) => kind switch
        {
            CalloutKind.Note => (BrushCache.Of(theme.Info), BrushCache.Of(theme.InfoSoft), L.Get("settings.note")),
            CalloutKind.Tip => (BrushCache.Of(theme.Good), BrushCache.Of(theme.GoodSoft), L.Get("settings.tip")),
            CalloutKind.Important => (BrushCache.Of(theme.Violet), BrushCache.Of(theme.VioletSoft), L.Get("settings.important")),
            CalloutKind.Warning => (BrushCache.Of(theme.Warn), BrushCache.Of(theme.WarnSoft), L.Get("settings.warning")),
            CalloutKind.Caution => (BrushCache.Of(theme.Error), BrushCache.Of(theme.ErrorSoft), L.Get("settings.caution")),
            _ => (Accent, AccentSoft, "")
        };
    }

    // ---- blocks ----

    private UIElement Build(MarkdownBlock block, Palette p) => block switch
    {
        HeadingBlock heading => BuildHeading(heading, p),
        ParagraphBlock paragraph => Text(paragraph.Inlines, p, 13, FontWeights.Normal, p.Ink),
        ListBlock list => BuildList(list, p),
        CodeBlock code => BuildCode(code, p),
        QuoteBlock quote => BuildQuote(quote, p),
        TableBlock table => BuildTable(table, p),
        RuleBlock => new Border { Height = 1, Background = p.Line, Margin = new Thickness(0, 4, 0, 4), HorizontalAlignment = HorizontalAlignment.Stretch },
        _ => new Border()
    };

    private UIElement BuildHeading(HeadingBlock heading, Palette p)
    {
        switch (heading.Level)
        {
            case 1:
                var title = Text(heading.Inlines, p, 18, FontWeights.SemiBold, p.Ink, lineHeight: 24);
                return new Border { BorderBrush = p.Line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 4, 0, 8), Child = title, Margin = new Thickness(0, 2, 0, 0) };
            case 2:
                var section = new Grid { ColumnSpacing = 9, Margin = new Thickness(0, 6, 0, 0) };
                section.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                section.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                section.Children.Add(new Border { Width = 3, Height = 16, CornerRadius = new CornerRadius(1.5), Background = p.Accent, VerticalAlignment = VerticalAlignment.Center });
                var text = Text(heading.Inlines, p, 15, FontWeights.SemiBold, p.Ink, lineHeight: 22);
                Grid.SetColumn(text, 1);
                section.Children.Add(text);
                return section;
            default:
                var small = Text(heading.Inlines, p, 13.5, FontWeights.SemiBold, heading.Level == 3 ? p.AccentText : p.Ink, lineHeight: 20);
                small.Margin = new Thickness(0, 4, 0, 0);
                return small;
        }
    }

    private RichTextBlock Text(IReadOnlyList<MarkdownInline> inlines, Palette p, double size, Windows.UI.Text.FontWeight weight, Brush foreground, double lineHeight = 20)
    {
        var block = new RichTextBlock
        {
            FontSize = size,
            FontWeight = weight,
            Foreground = foreground,
            LineHeight = lineHeight,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var paragraph = new Paragraph();
        AddInlines(paragraph.Inlines, inlines, p, foreground);
        block.Blocks.Add(paragraph);
        return block;
    }

    private UIElement BuildList(ListBlock list, Palette p)
    {
        var items = new StackPanel { Spacing = 4 };
        foreach (var item in list.Items)
        {
            var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(item.IndentLevel * 16, 0, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(item.Number is not null ? 24 : 16) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(Marker(item, p));
            var text = Text(item.Inlines, p, 13, FontWeights.Normal, p.Ink);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            items.Children.Add(row);
        }
        return items;
    }

    private static UIElement Marker(MarkdownListItem item, Palette p)
    {
        if (item.Checked is { } ticked)
        {
            return new FontIcon
            {
                Glyph = ticked ? "" : "",
                FontSize = 14,
                Foreground = ticked ? p.Good : p.Muted,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 0, 0)
            };
        }
        if (item.Number is { } number)
        {
            return new TextBlock
            {
                Text = number + ".",
                FontFamily = Mono,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = p.AccentText,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0)
            };
        }
        return new Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = item.IndentLevel == 0 ? p.Accent : p.Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 0, 0)
        };
    }

    private static UIElement BuildCode(CodeBlock code, Palette p)
    {
        var surface = new Grid();
        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            IsTabStop = false,
            Content = new TextBlock
            {
                Text = code.Code,
                FontFamily = Mono,
                FontSize = 12,
                LineHeight = 18,
                Foreground = p.Ink,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.NoWrap,
                Margin = new Thickness(0, code.Language.Length > 0 ? 8 : 0, 0, 6)
            }
        };
        surface.Children.Add(scroller);
        if (code.Language.Length > 0)
        {
            surface.Children.Add(new TextBlock
            {
                Text = code.Language,
                FontFamily = Mono,
                FontSize = 10.5,
                Foreground = p.Dim,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            });
        }
        return new Border
        {
            Background = p.Canvas,
            BorderBrush = p.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 4),
            Child = surface
        };
    }

    private UIElement BuildQuote(QuoteBlock quote, Palette p)
    {
        var (bar, soft, title) = p.Callout(quote.Callout);
        var content = new StackPanel { Spacing = 4 };
        if (title.Length > 0) content.Children.Add(new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = bar });
        content.Children.Add(Text(quote.Inlines, p, 13, FontWeights.Normal, p.Ink));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new Border { Width = 3, Background = bar, CornerRadius = new CornerRadius(6, 0, 0, 6) });
        var body = new Border { Background = soft, CornerRadius = new CornerRadius(0, 6, 6, 0), Padding = new Thickness(12, 9, 12, 10), Child = content };
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        return grid;
    }

    private UIElement BuildTable(TableBlock table, Palette p)
    {
        var columns = table.Headers.Count;
        var grid = new Grid();
        for (var column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 90 });
        var rowCount = table.Rows.Count + 1;
        for (var row = 0; row < rowCount; row++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var row = 0; row < rowCount; row++)
        {
            var cells = row == 0 ? table.Headers : table.Rows[row - 1];
            for (var column = 0; column < columns; column++)
            {
                var cell = new Border
                {
                    Background = row == 0 ? p.Panel : null,
                    BorderBrush = p.Line,
                    BorderThickness = new Thickness(0, 0, column == columns - 1 ? 0 : 1, row == rowCount - 1 ? 0 : 1),
                    Padding = new Thickness(10, 7, 10, 7),
                    Child = Text(cells[column], p, 12.5, row == 0 ? FontWeights.SemiBold : FontWeights.Normal, p.Ink, lineHeight: 18)
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        return new Border { BorderBrush = p.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = grid, HorizontalAlignment = HorizontalAlignment.Stretch };
    }

    // ---- inlines ----

    private void AddInlines(InlineCollection target, IReadOnlyList<MarkdownInline> inlines, Palette p, Brush foreground)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextInline text:
                    target.Add(new Run { Text = text.Text });
                    break;
                case BoldInline bold:
                    target.Add(Wrap(bold.Children, p, foreground, weight: FontWeights.SemiBold));
                    break;
                case ItalicInline italic:
                    target.Add(Wrap(italic.Children, p, foreground, italic: true));
                    break;
                case BoldItalicInline both:
                    target.Add(Wrap(both.Children, p, foreground, weight: FontWeights.SemiBold, italic: true));
                    break;
                case StrikeInline strike:
                    var struck = Wrap(strike.Children, p, p.Muted);
                    struck.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
                    target.Add(struck);
                    break;
                case CodeInline code:
                    target.Add(new InlineUIContainer { Child = CodePill(code.Code, p) });
                    break;
                case LinkInline link:
                    target.Add(Link(link, p));
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
            }
        }
    }

    private Span Wrap(IReadOnlyList<MarkdownInline> children, Palette p, Brush foreground, Windows.UI.Text.FontWeight? weight = null, bool italic = false)
    {
        var span = new Span();
        if (weight is { } w) span.FontWeight = w;
        if (italic) span.FontStyle = Windows.UI.Text.FontStyle.Italic;
        span.Foreground = foreground;
        AddInlines(span.Inlines, children, p, foreground);
        return span;
    }

    private static Border CodePill(string code, Palette p) => new()
    {
        Background = p.Badge,
        BorderBrush = p.Line,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(5, 0, 5, 1),
        Margin = new Thickness(1, 0, 1, -3),
        Child = new TextBlock { Text = code, FontFamily = Mono, FontSize = 12, Foreground = p.AccentText, TextWrapping = TextWrapping.NoWrap }
    };

    private Hyperlink Link(LinkInline link, Palette p)
    {
        var anchor = new Hyperlink { Foreground = p.AccentText };
        anchor.Inlines.Add(new Run { Text = link.Label });
        ToolTipService.SetToolTip(anchor, link.Url);
        anchor.Click += (_, _) => Open(link.Url);
        return anchor;
    }

    /// <summary>Opens an address in the browser, once more checked to be a plain web address.</summary>
    private async void Open(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            {
                LinkFailed?.Invoke(url, L.Get("settings.only_web_addresses_http_and_https_are"));
                return;
            }
            if (!await Launcher.LaunchUriAsync(uri)) LinkFailed?.Invoke(url, L.Get("settings.the_browser_could_not_open_this_link"));
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            LinkFailed?.Invoke(url, ex.Message);
        }
    }
}
