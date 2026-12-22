using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// A small (i) button that opens a note: what the page is for, what the open tab does, and anything good to know. Every part is optional and hides itself when empty;
/// with nothing to say the whole button disappears. It never sets its own data context, so bindings on its properties keep reading from the page.
/// </summary>
public sealed partial class PageInfoButton : UserControl
{
    public static readonly DependencyProperty HeadingProperty = Register(nameof(Heading), typeof(string));
    public static readonly DependencyProperty SummaryProperty = Register(nameof(Summary), typeof(string));
    public static readonly DependencyProperty SectionTitleProperty = Register(nameof(SectionTitle), typeof(string));
    public static readonly DependencyProperty SectionNoteProperty = Register(nameof(SectionNote), typeof(string));
    public static readonly DependencyProperty NoteProperty = Register(nameof(Note), typeof(string));
    public static readonly DependencyProperty ExtraContentProperty = Register(nameof(ExtraContent), typeof(object));

    public string? Heading { get => (string?)GetValue(HeadingProperty); set => SetValue(HeadingProperty, value); }
    public string? Summary { get => (string?)GetValue(SummaryProperty); set => SetValue(SummaryProperty, value); }
    public string? SectionTitle { get => (string?)GetValue(SectionTitleProperty); set => SetValue(SectionTitleProperty, value); }
    public string? SectionNote { get => (string?)GetValue(SectionNoteProperty); set => SetValue(SectionNoteProperty, value); }
    public string? Note { get => (string?)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }
    public object? ExtraContent { get => GetValue(ExtraContentProperty); set => SetValue(ExtraContentProperty, value); }

    public PageInfoButton()
    {
        InitializeComponent();
        Apply();
    }

    private static DependencyProperty Register(string name, Type type) =>
        DependencyProperty.Register(name, type, typeof(PageInfoButton), new PropertyMetadata(null, (sender, _) => ((PageInfoButton)sender).Apply()));

    private void FlyoutOpening(object? sender, object e) => Apply();

    private static bool Has(string? text) => !string.IsNullOrWhiteSpace(text);

    private static void Show(TextBlock? block, string? text)
    {
        if (block is null) return;
        block.Text = text?.Trim() ?? "";
        block.Visibility = Has(text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Apply()
    {
        if (InfoButton is null) return;
        var extra = ExtraContent is not null && !(ExtraContent is string s && !Has(s));
        var section = Has(SectionNote);
        var body = Has(Summary) || section || Has(Note) || extra;
        Visibility = body ? Visibility.Visible : Visibility.Collapsed;

        var label = Has(Heading) ? Heading!.Trim() : L.Get("control.page_info");
        AutomationProperties.SetName(InfoButton, label);
        ToolTipService.SetToolTip(InfoButton, label);

        Show(HeadingBlock, Heading);
        Show(SummaryBlock, Summary);
        SummaryBlock.Style = (Style)(Has(Heading) ? Application.Current.Resources["PopoverBody"] : Resources["SummaryHeadline"]);
        Show(SectionTitleBlock, SectionTitle);
        Show(SectionNoteBlock, SectionNote);
        Show(NoteText, Note);

        // The bands stack with a hairline between them; the first one showing has nothing above it, so it gets no line.
        var primary = Has(Heading) || Has(Summary);
        var shown = primary;
        PrimaryBand.Visibility = primary ? Visibility.Visible : Visibility.Collapsed;
        shown = Band(SectionBlock, section, shown);
        ExtraBand.Visibility = extra ? Visibility.Visible : Visibility.Collapsed;
        ExtraBand.Padding = new Thickness(16, shown ? 0 : 12, 16, 12);
        ExtraHost.Content = extra ? ExtraContent : null;
        shown |= extra;
        Band(NoteBlock, Has(Note), shown);
    }

    /// <summary>Shows or hides a band, and gives it a hairline on top only when something is already showing above it. Returns whether anything is showing now.</summary>
    private static bool Band(Border band, bool on, bool somethingAbove)
    {
        band.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        band.BorderThickness = somethingAbove ? new Thickness(0, 1, 0, 0) : new Thickness(0);
        return somethingAbove || on;
    }
}
