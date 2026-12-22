using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Translated text in XAML: <c>local:Loc.Text="nav.overview"</c> names a key, and the property follows the language on screen.
///
/// Nothing is kept alive for this: an element is held only between its Loaded and Unloaded events, and one that was away when the
/// language changed catches up when it loads again. A property that code has since written to is left as code set it.
/// </summary>
public static class Loc
{
    private sealed record Target(Func<FrameworkElement, object?> Read, Action<FrameworkElement, string> Write);

    private sealed class State
    {
        public readonly Dictionary<DependencyProperty, (Target Target, string? Applied)> Values = [];
        public uint Revision;
    }

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("LocState", typeof(object), typeof(Loc), new PropertyMetadata(null));
    private static readonly HashSet<FrameworkElement> Live = [];
    private static uint revision = 1;

    static Loc() => LocalizationEngine.Changed += (_, _) => Refresh();

    public static readonly DependencyProperty TextProperty = Register("Text", new(
        e => e switch { TextBlock t => t.Text, MenuFlyoutItem m => m.Text, MenuFlyoutSubItem s => s.Text, LoadingOverlay o => o.Text, _ => null },
        (e, v) => { switch (e) { case TextBlock t: t.Text = v; break; case MenuFlyoutItem m: m.Text = v; break; case MenuFlyoutSubItem s: s.Text = v; break; case LoadingOverlay o: o.Text = v; break; } }));

    public static readonly DependencyProperty ContentProperty = Register("Content", new(
        e => e is ComboBoxItem { Content: TextBlock text } ? text.Text : (e as ContentControl)?.Content,
        (e, v) =>
        {
            // A closed ComboBox keeps showing the words it was given; a TextBlock inside the item can change under it.
            if (e is ComboBoxItem { Content: TextBlock text }) text.Text = v;
            else if (e is ComboBoxItem item) item.Content = new TextBlock { Text = v };
            else if (e is ContentControl c) c.Content = v;
        }));

    public static readonly DependencyProperty ToolTipProperty = Register("ToolTip", new(
        e => ToolTipService.GetToolTip(e) is ToolTip tip ? tip.Content : ToolTipService.GetToolTip(e),
        (e, v) => { if (ToolTipService.GetToolTip(e) is ToolTip tip) tip.Content = v; else ToolTipService.SetToolTip(e, v); }));

    public static readonly DependencyProperty AutomationNameProperty = Register("AutomationName", new(
        e => AutomationProperties.GetName(e), AutomationProperties.SetName));

    public static readonly DependencyProperty HelpTextProperty = Register("HelpText", new(
        e => AutomationProperties.GetHelpText(e), AutomationProperties.SetHelpText));

    public static readonly DependencyProperty PlaceholderProperty = Register("Placeholder", new(
        e => e switch { TextBox t => t.PlaceholderText, AutoSuggestBox a => a.PlaceholderText, ComboBox c => c.PlaceholderText, _ => null },
        (e, v) => { switch (e) { case TextBox t: t.PlaceholderText = v; break; case AutoSuggestBox a: a.PlaceholderText = v; break; case ComboBox c: c.PlaceholderText = v; break; } }));

    public static readonly DependencyProperty HeaderProperty = Register("Header", new(
        e => e switch { TextBox t => t.Header, ComboBox c => c.Header, ToggleSwitch s => s.Header, Expander x => x.Header, _ => null },
        (e, v) => { switch (e) { case TextBox t: t.Header = v; break; case ComboBox c: c.Header = v; break; case ToggleSwitch s: s.Header = v; break; case Expander x: x.Header = v; break; } }));

    public static readonly DependencyProperty TitleProperty = Register("Title", new(
        e => e switch { PageHeader h => h.Title, PopoverHeader p => p.Title, PopoverStatStrip s => s.Title, ContentDialog d => d.Title, _ => null },
        (e, v) => { switch (e) { case PageHeader h: h.Title = v; break; case PopoverHeader p: p.Title = v; break; case PopoverStatStrip s: s.Title = v; break; case ContentDialog d: d.Title = v; break; } }));

    public static readonly DependencyProperty SubtitleProperty = Register("Subtitle", new(
        e => (e as PopoverHeader)?.Subtitle, (e, v) => { if (e is PopoverHeader p) p.Subtitle = v; }));

    public static readonly DependencyProperty InfoHeadingProperty = Register("InfoHeading", new(
        e => (e as PageHeader)?.InfoHeading, (e, v) => { if (e is PageHeader h) h.InfoHeading = v; }));
    public static readonly DependencyProperty InfoSummaryProperty = Register("InfoSummary", new(
        e => (e as PageHeader)?.InfoSummary, (e, v) => { if (e is PageHeader h) h.InfoSummary = v; }));
    public static readonly DependencyProperty InfoSectionTitleProperty = Register("InfoSectionTitle", new(
        e => (e as PageHeader)?.InfoSectionTitle, (e, v) => { if (e is PageHeader h) h.InfoSectionTitle = v; }));
    public static readonly DependencyProperty InfoSectionNoteProperty = Register("InfoSectionNote", new(
        e => (e as PageHeader)?.InfoSectionNote, (e, v) => { if (e is PageHeader h) h.InfoSectionNote = v; }));
    public static readonly DependencyProperty InfoNoteProperty = Register("InfoNote", new(
        e => (e as PageHeader)?.InfoNote, (e, v) => { if (e is PageHeader h) h.InfoNote = v; }));

    public static readonly DependencyProperty HeadingProperty = Register("Heading", new(
        e => (e as PageInfoButton)?.Heading, (e, v) => { if (e is PageInfoButton b) b.Heading = v; }));
    public static readonly DependencyProperty SummaryProperty = Register("Summary", new(
        e => (e as PageInfoButton)?.Summary, (e, v) => { if (e is PageInfoButton b) b.Summary = v; }));
    public static readonly DependencyProperty NoteProperty = Register("Note", new(
        e => (e as PageInfoButton)?.Note, (e, v) => { if (e is PageInfoButton b) b.Note = v; }));

    public static readonly DependencyProperty CancelTextProperty = Register("CancelText", new(
        e => (e as LoadingOverlay)?.CancelText, (e, v) => { if (e is LoadingOverlay o) o.CancelText = v; }));

    public static readonly DependencyProperty ChevronToolTipProperty = Register("ChevronToolTip", new(
        e => (e as ExpandableRow)?.ChevronToolTip, (e, v) => { if (e is ExpandableRow r) r.ChevronToolTip = v; }));

    public static readonly DependencyProperty ToggleNameProperty = Register("ToggleName", new(
        e => (e as ExpandableRow)?.ToggleAutomationName, (e, v) => { if (e is ExpandableRow r) r.ToggleAutomationName = v; }));

    public static readonly DependencyProperty PrimaryButtonProperty = Register("PrimaryButton", new(
        e => (e as ContentDialog)?.PrimaryButtonText, (e, v) => { if (e is ContentDialog d) d.PrimaryButtonText = v; }));
    public static readonly DependencyProperty SecondaryButtonProperty = Register("SecondaryButton", new(
        e => (e as ContentDialog)?.SecondaryButtonText, (e, v) => { if (e is ContentDialog d) d.SecondaryButtonText = v; }));
    public static readonly DependencyProperty CloseButtonProperty = Register("CloseButton", new(
        e => (e as ContentDialog)?.CloseButtonText, (e, v) => { if (e is ContentDialog d) d.CloseButtonText = v; }));

    public static readonly DependencyProperty OnContentProperty = Register("OnContent", new(
        e => (e as ToggleSwitch)?.OnContent, (e, v) => { if (e is ToggleSwitch s) s.OnContent = v; }));
    public static readonly DependencyProperty OffContentProperty = Register("OffContent", new(
        e => (e as ToggleSwitch)?.OffContent, (e, v) => { if (e is ToggleSwitch s) s.OffContent = v; }));

    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string key) => element.SetValue(TextProperty, key);
    public static string GetContent(DependencyObject element) => (string)element.GetValue(ContentProperty);
    public static void SetContent(DependencyObject element, string key) => element.SetValue(ContentProperty, key);
    public static string GetToolTip(DependencyObject element) => (string)element.GetValue(ToolTipProperty);
    public static void SetToolTip(DependencyObject element, string key) => element.SetValue(ToolTipProperty, key);
    public static string GetAutomationName(DependencyObject element) => (string)element.GetValue(AutomationNameProperty);
    public static void SetAutomationName(DependencyObject element, string key) => element.SetValue(AutomationNameProperty, key);
    public static string GetHelpText(DependencyObject element) => (string)element.GetValue(HelpTextProperty);
    public static void SetHelpText(DependencyObject element, string key) => element.SetValue(HelpTextProperty, key);
    public static string GetPlaceholder(DependencyObject element) => (string)element.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject element, string key) => element.SetValue(PlaceholderProperty, key);
    public static string GetHeader(DependencyObject element) => (string)element.GetValue(HeaderProperty);
    public static void SetHeader(DependencyObject element, string key) => element.SetValue(HeaderProperty, key);
    public static string GetTitle(DependencyObject element) => (string)element.GetValue(TitleProperty);
    public static void SetTitle(DependencyObject element, string key) => element.SetValue(TitleProperty, key);
    public static string GetSubtitle(DependencyObject element) => (string)element.GetValue(SubtitleProperty);
    public static void SetSubtitle(DependencyObject element, string key) => element.SetValue(SubtitleProperty, key);
    public static string GetInfoHeading(DependencyObject element) => (string)element.GetValue(InfoHeadingProperty);
    public static void SetInfoHeading(DependencyObject element, string key) => element.SetValue(InfoHeadingProperty, key);
    public static string GetInfoSummary(DependencyObject element) => (string)element.GetValue(InfoSummaryProperty);
    public static void SetInfoSummary(DependencyObject element, string key) => element.SetValue(InfoSummaryProperty, key);
    public static string GetInfoSectionTitle(DependencyObject element) => (string)element.GetValue(InfoSectionTitleProperty);
    public static void SetInfoSectionTitle(DependencyObject element, string key) => element.SetValue(InfoSectionTitleProperty, key);
    public static string GetInfoSectionNote(DependencyObject element) => (string)element.GetValue(InfoSectionNoteProperty);
    public static void SetInfoSectionNote(DependencyObject element, string key) => element.SetValue(InfoSectionNoteProperty, key);
    public static string GetInfoNote(DependencyObject element) => (string)element.GetValue(InfoNoteProperty);
    public static void SetInfoNote(DependencyObject element, string key) => element.SetValue(InfoNoteProperty, key);
    public static string GetHeading(DependencyObject element) => (string)element.GetValue(HeadingProperty);
    public static void SetHeading(DependencyObject element, string key) => element.SetValue(HeadingProperty, key);
    public static string GetSummary(DependencyObject element) => (string)element.GetValue(SummaryProperty);
    public static void SetSummary(DependencyObject element, string key) => element.SetValue(SummaryProperty, key);
    public static string GetNote(DependencyObject element) => (string)element.GetValue(NoteProperty);
    public static void SetNote(DependencyObject element, string key) => element.SetValue(NoteProperty, key);
    public static string GetCancelText(DependencyObject element) => (string)element.GetValue(CancelTextProperty);
    public static void SetCancelText(DependencyObject element, string key) => element.SetValue(CancelTextProperty, key);
    public static string GetChevronToolTip(DependencyObject element) => (string)element.GetValue(ChevronToolTipProperty);
    public static void SetChevronToolTip(DependencyObject element, string key) => element.SetValue(ChevronToolTipProperty, key);
    public static string GetPrimaryButton(DependencyObject element) => (string)element.GetValue(PrimaryButtonProperty);
    public static void SetPrimaryButton(DependencyObject element, string key) => element.SetValue(PrimaryButtonProperty, key);
    public static string GetSecondaryButton(DependencyObject element) => (string)element.GetValue(SecondaryButtonProperty);
    public static void SetSecondaryButton(DependencyObject element, string key) => element.SetValue(SecondaryButtonProperty, key);
    public static string GetCloseButton(DependencyObject element) => (string)element.GetValue(CloseButtonProperty);
    public static void SetCloseButton(DependencyObject element, string key) => element.SetValue(CloseButtonProperty, key);
    public static string GetOnContent(DependencyObject element) => (string)element.GetValue(OnContentProperty);
    public static void SetOnContent(DependencyObject element, string key) => element.SetValue(OnContentProperty, key);
    public static string GetOffContent(DependencyObject element) => (string)element.GetValue(OffContentProperty);
    public static void SetOffContent(DependencyObject element, string key) => element.SetValue(OffContentProperty, key);

    public static string GetToggleName(DependencyObject element) => (string)element.GetValue(ToggleNameProperty);
    public static void SetToggleName(DependencyObject element, string key) => element.SetValue(ToggleNameProperty, key);

    private static DependencyProperty Register(string name, Target target)
    {
        DependencyProperty? property = null;
        property = DependencyProperty.RegisterAttached(name, typeof(string), typeof(Loc), new PropertyMetadata(null, (sender, _) =>
        {
            if (sender is FrameworkElement element) Track(element, property!, target);
        }));
        return property;
    }

    private static void Track(FrameworkElement element, DependencyProperty property, Target target)
    {
        if (element.GetValue(StateProperty) is not State state)
        {
            state = new State { Revision = revision };
            element.SetValue(StateProperty, state);
            element.Loaded += OnLoaded;
            element.Unloaded += OnUnloaded;
        }
        state.Values[property] = (target, null);
        Apply(element, state, property);
        if (element.IsLoaded) Live.Add(element);
    }

    private static void Apply(FrameworkElement element, State state, DependencyProperty property)
    {
        var (target, applied) = state.Values[property];
        if (element.GetValue(property) is not string { Length: > 0 } key) return;
        // Code that has written its own words over ours keeps them.
        if (applied is not null && target.Read(element) as string != applied) return;
        var text = L.Get(key);
        target.Write(element, text);
        state.Values[property] = (target, text);
    }

    private static void Update(FrameworkElement element)
    {
        if (element.GetValue(StateProperty) is not State state || state.Revision == revision) return;
        state.Revision = revision;
        foreach (var property in state.Values.Keys.ToArray()) Apply(element, state, property);
    }

    private static void Refresh()
    {
        revision++;
        foreach (var element in Live.ToArray()) Update(element);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        Live.Add(element);
        Update(element);
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Moving an element can raise Unloaded after it is already back in the tree.
        if (sender is FrameworkElement { IsLoaded: false } element) Live.Remove(element);
    }
}
