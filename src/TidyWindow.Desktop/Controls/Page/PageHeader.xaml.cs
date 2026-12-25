using System.Numerics;
using TidyWindow.Next.Core;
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
        TabsInner.SizeChanged += (_, _) => { UpdatePill(animate: false); UpdateSeparators(); };
        // The theme is a static event, so it is followed only while this header is on screen and let go of when it leaves.
        Loaded += (_, _) => { ThemeEngine.Changed -= ThemeChanged; ThemeEngine.Changed += ThemeChanged; ActualThemeChanged -= ThemeKindChanged; ActualThemeChanged += ThemeKindChanged; ApplyPillLook(); UpdatePill(animate: false); UpdateSeparators(); };
        Unloaded += (_, _) => { ThemeEngine.Changed -= ThemeChanged; ActualThemeChanged -= ThemeKindChanged; Motion.StopSlide(TabIndicator, new Vector3(pillX, 0, 0)); };
    }

    private static DependencyProperty Register(string name, Type type) =>
        DependencyProperty.Register(name, type, typeof(PageHeader), new PropertyMetadata(null, (sender, _) => ((PageHeader)sender).Apply()));

    private void RootResized(object sender, SizeChangedEventArgs e) => Relayout();

    private void Apply()
    {
        if (Info is null) return;
        TitleBlock.Text = Title ?? "";
        Info.Heading = string.IsNullOrWhiteSpace(InfoHeading) ? (string.IsNullOrWhiteSpace(Title) ? "" : L.Format("page.about", ("title", Title))) : InfoHeading;
        Info.Summary = InfoSummary;
        Info.SectionTitle = InfoSectionTitle;
        Info.SectionNote = InfoSectionNote;
        Info.Note = InfoNote;
        Info.ExtraContent = InfoExtraContent;

        if (!ReferenceEquals(TabsHost.Content, Tabs))
        {
            TabsHost.Content = Tabs;
            DecorateTabs(Tabs as Panel);
            HookTabs(Tabs as Panel);
        }
        var hasTabs = Tabs is not null;
        TabsScroll.Visibility = hasTabs ? Visibility.Visible : Visibility.Collapsed;
        TabsDivider.Visibility = hasTabs && !wrapped ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(ActionsHost.Content, Actions)) ActionsHost.Content = Actions;
        ActionsHost.Visibility = Actions is null ? Visibility.Collapsed : Visibility.Visible;
        Relayout();
    }

    /// <summary>Room for a hairline with three pixels on each side.</summary>
    private const double TabGap = 7;
    private const double SeparatorHeight = 14;

    /// <summary>Gives the tabs one even gap so the track reads as a single evenly spaced segmented control.</summary>
    private void DecorateTabs(Panel? panel)
    {
        if (ReferenceEquals(decoratedTabs, panel)) return;
        decoratedTabs = panel;
        if (panel is StackPanel stack) { stack.Spacing = TabGap; stack.VerticalAlignment = VerticalAlignment.Center; }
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

    // The open tab's marker is one rounded pill that glides from tab to tab on the compositor, instead of each tab snapping its own fill on and off.
    private readonly List<RadioButton> hookedTabs = [];
    private RadioButton? pillTab;
    private float pillX;

    private void HookTabs(Panel? panel)
    {
        foreach (var old in hookedTabs) { old.Checked -= TabChecked; old.Unchecked -= TabUnchecked; old.SizeChanged -= TabSized; }
        hookedTabs.Clear();
        pillTab = null;
        if (panel is not null)
            foreach (var tab in panel.Children.OfType<RadioButton>()) { tab.Checked += TabChecked; tab.Unchecked += TabUnchecked; tab.SizeChanged += TabSized; hookedTabs.Add(tab); }
        ApplyPillLook();
        UpdatePill(animate: false);
    }

    private void TabChecked(object sender, RoutedEventArgs e) { UpdatePill(animate: true); UpdateSeparators(); }

    // Choosing another tab also lets go of the old one, which is no reason to move the pill. Only when no tab is open any more is it put away.
    private void TabUnchecked(object sender, RoutedEventArgs e) => DispatcherQueue.TryEnqueue(() => { if (hookedTabs.All(x => x.IsChecked != true)) { UpdatePill(animate: false); UpdateSeparators(); } });
    // A tab that grows (its count changed) moves the pill to the new bounds at once; sliding there would look like the selection changed.
    private void TabSized(object sender, SizeChangedEventArgs e) { if (sender is RadioButton { IsChecked: true }) UpdatePill(animate: false); UpdateSeparators(); }
    private void ThemeChanged(AppTheme theme) => ApplyPillLook();
    private void ThemeKindChanged(FrameworkElement sender, object args) => ApplyPillLook();

    /// <summary>
    /// Hands the marker back to the tabs' own fill in high contrast, which draws it in the system colours; otherwise the shared pill draws it.
    /// </summary>
    private void ApplyPillLook()
    {
        if (TabIndicator is null) return;
        var highContrast = SystemUi.HighContrast;
        TabIndicator.Visibility = highContrast ? Visibility.Collapsed : Visibility.Visible;
        foreach (var tab in hookedTabs)
        {
            if (highContrast) { tab.ClearValue(Control.BackgroundProperty); tab.ClearValue(Control.BorderBrushProperty); }
            else { tab.Background = BrushCache.Transparent; tab.BorderBrush = BrushCache.Transparent; }
        }
    }

    /// <summary>Puts a hairline in the middle of every gap between two tabs, and hides the ones on either side of the open tab.</summary>
    private void UpdateSeparators()
    {
        if (!IsLoaded || Separators is null || TabsInner is null) return;
        var shown = hookedTabs.Where(x => x.Visibility == Visibility.Visible && x.ActualWidth > 0).ToList();
        var needed = Math.Max(0, shown.Count - 1);
        while (Separators.Children.Count > needed) Separators.Children.RemoveAt(Separators.Children.Count - 1);
        while (Separators.Children.Count < needed)
            Separators.Children.Add(new Border { Width = 1, Height = SeparatorHeight, Style = (Style)Resources["TabSeparator"], OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(120) } });
        try
        {
            for (var i = 0; i < needed; i++)
            {
                var line = (Border)Separators.Children[i];
                var left = shown[i].TransformToVisual(TabsInner).TransformPoint(new Windows.Foundation.Point(shown[i].ActualWidth, 0)).X;
                var right = shown[i + 1].TransformToVisual(TabsInner).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
                Canvas.SetLeft(line, Math.Round((left + right - line.Width) / 2));
                Canvas.SetTop(line, Math.Round((TabsInner.ActualHeight - SeparatorHeight) / 2));
                line.Opacity = shown[i].IsChecked == true || shown[i + 1].IsChecked == true ? 0 : 1;
            }
        }
        catch (ArgumentException) { } // not in the visual tree (yet)
    }

    private void UpdatePill(bool animate)
    {
        if (!IsLoaded || TabIndicator is null || TabsInner is null) return;
        var tab = hookedTabs.FirstOrDefault(x => x.IsChecked == true);
        float nextX;
        double nextWidth;
        try
        {
            if (tab is null || tab.ActualWidth <= 0 || TabsInner.ActualWidth <= 0)
            {
                pillTab = null;
                TabIndicator.Opacity = 0;
                return;
            }
            var origin = tab.TransformToVisual(TabsInner).TransformPoint(new Windows.Foundation.Point(0, 0));
            nextX = MathF.Round((float)origin.X);
            nextWidth = Math.Round(tab.ActualWidth);
        }
        catch (ArgumentException) { return; } // not in the visual tree (yet)
        var glide = animate && pillTab is not null && !ReferenceEquals(pillTab, tab) && SystemUi.AnimationsEnabled && !SystemUi.HighContrast;
        var fromX = pillX;
        pillX = nextX;
        pillTab = tab;
        TabIndicator.Width = nextWidth;
        TabIndicator.Opacity = 1;
        if (glide) Motion.SlideX(TabIndicator, fromX, nextX, TimeSpan.FromMilliseconds(160));
        else Motion.StopSlide(TabIndicator, new Vector3(nextX, 0, 0));
    }
}
