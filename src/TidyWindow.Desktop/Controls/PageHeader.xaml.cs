using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The top of a page: the title with its (i) note, then the tabs as a small pill switcher, then the actions, all on one row. When the row is too narrow the tabs drop onto a
/// second row under the title. It does not set its own data context, so bindings inside <see cref="Tabs"/>, <see cref="Actions"/> and the Info properties read from the page.
/// </summary>
public sealed partial class PageHeader : UserControl
{
    public static readonly DependencyProperty TitleProperty = Register(nameof(Title), typeof(string));
    public static readonly DependencyProperty InfoHeadingProperty = Register(nameof(InfoHeading), typeof(string));
    public static readonly DependencyProperty InfoSummaryProperty = Register(nameof(InfoSummary), typeof(string));
    public static readonly DependencyProperty InfoSectionTitleProperty = Register(nameof(InfoSectionTitle), typeof(string));
    public static readonly DependencyProperty InfoSectionNoteProperty = Register(nameof(InfoSectionNote), typeof(string));
    public static readonly DependencyProperty InfoNoteProperty = Register(nameof(InfoNote), typeof(string));
    public static readonly DependencyProperty InfoExtraContentProperty = Register(nameof(InfoExtraContent), typeof(object));
    public static readonly DependencyProperty TabsProperty = Register(nameof(Tabs), typeof(object));
    public static readonly DependencyProperty ActionsProperty = Register(nameof(Actions), typeof(object));

    public string? Title { get => (string?)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? InfoHeading { get => (string?)GetValue(InfoHeadingProperty); set => SetValue(InfoHeadingProperty, value); }
    public string? InfoSummary { get => (string?)GetValue(InfoSummaryProperty); set => SetValue(InfoSummaryProperty, value); }
    public string? InfoSectionTitle { get => (string?)GetValue(InfoSectionTitleProperty); set => SetValue(InfoSectionTitleProperty, value); }
    public string? InfoSectionNote { get => (string?)GetValue(InfoSectionNoteProperty); set => SetValue(InfoSectionNoteProperty, value); }
    public string? InfoNote { get => (string?)GetValue(InfoNoteProperty); set => SetValue(InfoNoteProperty, value); }
    public object? InfoExtraContent { get => GetValue(InfoExtraContentProperty); set => SetValue(InfoExtraContentProperty, value); }
    /// <summary>The tabs (radio buttons using HeaderTabStyle). They sit inside the pill track, which is only shown when there is something here.</summary>
    public object? Tabs { get => GetValue(TabsProperty); set => SetValue(TabsProperty, value); }
    /// <summary>Buttons and short status text on the right of the row.</summary>
    public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }

    private bool wrapped;
    private Panel? decoratedTabs;

    public PageHeader()
    {
        InitializeComponent();
        Apply();
        TabsTrack.SizeChanged += (_, _) => Relayout();
        TitleHost.SizeChanged += (_, _) => Relayout();
        ActionsHost.SizeChanged += (_, _) => Relayout();
    }

    private static DependencyProperty Register(string name, Type type) =>
        DependencyProperty.Register(name, type, typeof(PageHeader), new PropertyMetadata(null, (sender, _) => ((PageHeader)sender).Apply()));

    private void RootResized(object sender, SizeChangedEventArgs e) => Relayout();

    private void Apply()
    {
        if (Info is null) return;
        TitleBlock.Text = Title ?? "";
        Info.Heading = string.IsNullOrWhiteSpace(InfoHeading) ? (string.IsNullOrWhiteSpace(Title) ? "" : $"About {Title}") : InfoHeading;
        Info.Summary = InfoSummary;
        Info.SectionTitle = InfoSectionTitle;
        Info.SectionNote = InfoSectionNote;
        Info.Note = InfoNote;
        Info.ExtraContent = InfoExtraContent;

        if (!ReferenceEquals(TabsHost.Content, Tabs))
        {
            TabsHost.Content = Tabs;
            DecorateTabs(Tabs as Panel);
        }
        var hasTabs = Tabs is not null;
        TabsScroll.Visibility = hasTabs ? Visibility.Visible : Visibility.Collapsed;
        TabsDivider.Visibility = hasTabs && !wrapped ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(ActionsHost.Content, Actions)) ActionsHost.Content = Actions;
        ActionsHost.Visibility = Actions is null ? Visibility.Collapsed : Visibility.Visible;
        Relayout();
    }

    /// <summary>Gives the tabs one even gap so the track reads as a single evenly spaced segmented control.</summary>
    private void DecorateTabs(Panel? panel)
    {
        if (ReferenceEquals(decoratedTabs, panel)) return;
        decoratedTabs = panel;
        if (panel is StackPanel stack) { stack.Spacing = 2; stack.VerticalAlignment = VerticalAlignment.Center; }
    }

    /// <summary>Decides between one row and two. The parts are measured with no width limit, so the answer does not depend on where the tabs sit now.</summary>
    private void Relayout()
    {
        if (Root is null || Tabs is null) { Place(false); return; }
        var available = Root.ActualWidth;
        if (available <= 0) return;
        TitleHost.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        TabsTrack.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        var actions = 0.0;
        if (Actions is not null)
        {
            ActionsHost.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            actions = Math.Max(0, ActionsHost.DesiredSize.Width - ActionsHost.Margin.Left - ActionsHost.Margin.Right);
        }
        Place(HeaderLayout.ShouldWrap(available, TitleHost.DesiredSize.Width, TabsTrack.DesiredSize.Width, actions, wrapped));
    }

    private void Place(bool wrap)
    {
        var hasTabs = Tabs is not null;
        if (wrap == wrapped)
        {
            TabsDivider.Visibility = hasTabs && !wrap ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        wrapped = wrap;
        TabsDivider.Visibility = hasTabs && !wrap ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(TabsScroll, wrap ? 1 : 0);
        Grid.SetColumn(TabsScroll, wrap ? 0 : 2);
        Grid.SetColumnSpan(TabsScroll, wrap ? 4 : 1);
        TabsScroll.Margin = wrap ? new Thickness(0, 10, 0, 0) : new Thickness(0);
    }
}
