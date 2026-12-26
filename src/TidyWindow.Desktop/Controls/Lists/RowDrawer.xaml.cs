using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The drawer of an <see cref="ExpandableRow"/>: <see cref="Lines"/> say what a person opened the row to find out, <see cref="Parts"/> list what it is made of, and
/// <see cref="Footer"/> holds the buttons. Nothing is built until the row is first opened, since a page has a hundred of these and few are ever looked at.
/// </summary>
public sealed partial class RowDrawer : UserControl
{
    /// <summary>A list one or two longer than this is shown whole: a button that hides a single line only costs a click.</summary>
    private const int PartsShown = 4, PartsSlack = 1;
    /// <summary>Under this width the words of "Full description" would crowd the sentence beside them.</summary>
    private const double CompactWidth = 560;

    public static readonly DependencyProperty LinesProperty = DependencyProperty.Register(nameof(Lines), typeof(object), typeof(RowDrawer), new PropertyMetadata(null, (sender, _) => ((RowDrawer)sender).ContentChanged()));
    public static readonly DependencyProperty PartsProperty = DependencyProperty.Register(nameof(Parts), typeof(object), typeof(RowDrawer), new PropertyMetadata(null, (sender, _) => ((RowDrawer)sender).ContentChanged()));
    public static readonly DependencyProperty VisualProperty = DependencyProperty.Register(nameof(Visual), typeof(object), typeof(RowDrawer), new PropertyMetadata(null, (sender, _) => ((RowDrawer)sender).Arrange()));
    public static readonly DependencyProperty FooterProperty = DependencyProperty.Register(nameof(Footer), typeof(object), typeof(RowDrawer), new PropertyMetadata(null, (sender, _) => ((RowDrawer)sender).Arrange()));
    public static readonly DependencyProperty InsetProperty = DependencyProperty.Register(nameof(Inset), typeof(double), typeof(RowDrawer), new PropertyMetadata(18d, (sender, _) => ((RowDrawer)sender).Arrange()));
    public static readonly DependencyProperty IconWidthProperty = DependencyProperty.Register(nameof(IconWidth), typeof(double), typeof(RowDrawer), new PropertyMetadata(36d, (sender, _) => ((RowDrawer)sender).Arrange()));
    public static readonly DependencyProperty IconGapProperty = DependencyProperty.Register(nameof(IconGap), typeof(double), typeof(RowDrawer), new PropertyMetadata(14d, (sender, _) => ((RowDrawer)sender).Arrange()));

    /// <summary>A list of <see cref="DrawerLine"/>.</summary>
    public object? Lines { get => GetValue(LinesProperty); set => SetValue(LinesProperty, value); }
    /// <summary>A list of <see cref="DrawerPart"/>.</summary>
    public object? Parts { get => GetValue(PartsProperty); set => SetValue(PartsProperty, value); }
    /// <summary>A picture above the sentences, such as the bar of a disk. It gets the width of the words.</summary>
    public object? Visual { get => GetValue(VisualProperty); set => SetValue(VisualProperty, value); }
    /// <summary>The buttons, usually a <see cref="ActionRow"/>.</summary>
    public object? Footer { get => GetValue(FooterProperty); set => SetValue(FooterProperty, value); }
    /// <summary>The space left of the icons: the row's own header padding.</summary>
    public double Inset { get => (double)GetValue(InsetProperty); set => SetValue(InsetProperty, value); }
    /// <summary>The width of what stands in front of the row's name; the drawer's icons are centred in it.</summary>
    public double IconWidth { get => (double)GetValue(IconWidthProperty); set => SetValue(IconWidthProperty, value); }
    public double IconGap { get => (double)GetValue(IconGapProperty); set => SetValue(IconGapProperty, value); }

    private object? shownFor;
    private bool opened, all, compact;
    /// <summary>A row opens with the whole explanation; the short one is a click away for whoever wants less.</summary>
    private bool full = true;

    public RowDrawer()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            // A row reused for another item starts the way a new one does.
            if (ReferenceEquals(e.NewValue, shownFor)) return;
            shownFor = e.NewValue;
            full = true;
            all = false;
            ContentChanged();
        };
        SizeChanged += (_, e) =>
        {
            var next = e.NewSize.Width < CompactWidth;
            if (next == compact) return;
            compact = next;
            NameFullButton();
        };
        Arrange();
    }

    /// <summary>Called by the row right before it opens.</summary>
    public void Open()
    {
        if (opened) return;
        opened = true;
        Build();
    }

    /// <summary>The row is shut. What was built stays, so it is there while the row slides closed, but it is not kept up to date: a list hands its rows on to other
    /// items by the dozen, and building a drawer nobody sees for each would slow the hand-over down.</summary>
    public void Close() => opened = false;

    private void ContentChanged() { if (opened) Build(); }

    private void Build()
    {
        var lines = (Lines as IEnumerable<DrawerLine>)?.ToList() ?? [];
        var parts = (Parts as IEnumerable<DrawerPart>)?.ToList() ?? [];
        var text = Inset + IconWidth + IconGap;

        LinesHost.Children.Clear();
        foreach (var line in lines)
            if (line.Shown(full) is { Length: > 0 } words) LinesHost.Children.Add(new DrawerLineRow(line, words, Inset, IconWidth, IconGap));
        FullButton.Visibility = lines.Any(x => x.HasMore) ? Visibility.Visible : Visibility.Collapsed;
        LinesArea.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NameFullButton();

        var cut = parts.Count > PartsShown + PartsSlack;
        PartsHost.Children.Clear();
        foreach (var part in cut && !all ? parts.Take(PartsShown) : parts) PartsHost.Children.Add(new DrawerPartRow(part, Inset, IconWidth, IconGap));
        MoreButton.Visibility = cut ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Content = all ? L.Get("drawer.show_fewer") : L.Format("drawer.show_more", ("count", (parts.Count - PartsShown).ToString("N0", L.Culture)));
        MoreButton.Margin = new Thickness(text, 5, 18, 3);
        Rule.Visibility = parts.Count > 0 && (lines.Count > 0 || Visual is not null) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Everything that follows from the row's own measurements.</summary>
    private void Arrange()
    {
        if (FooterBar is null) return;
        var text = Inset + IconWidth + IconGap;
        VisualHost.Margin = new Thickness(text, 2, 18, 0);
        VisualHost.Visibility = Visual is null ? Visibility.Collapsed : Visibility.Visible;
        FullButton.Margin = new Thickness(0, 0, 18, 0);
        Rule.Margin = new Thickness(text, 12, 18, 6);
        FooterBar.Padding = new Thickness(Inset, 9, 18, 9);
        FooterBar.Visibility = Footer is null ? Visibility.Collapsed : Visibility.Visible;
        ContentChanged();
    }

    private void NameFullButton()
    {
        if (full) Loc.SetText(FullText, "drawer.short"); else Loc.SetText(FullText, "drawer.full");
        if (compact) { if (full) Loc.SetText(FullText, "drawer.less"); else Loc.SetText(FullText, "drawer.more"); }
        FixIcon.SetKind(FullChevron, full ? "ChevronUp" : "ChevronDown");
        AutomationProperties.SetName(FullButton, full ? L.Get("drawer.short") : L.Get("drawer.full"));
    }

    private void FullClicked(object sender, RoutedEventArgs e) { full = !full; Build(); }

    private void MoreClicked(object sender, RoutedEventArgs e) { all = !all; Build(); }
}
