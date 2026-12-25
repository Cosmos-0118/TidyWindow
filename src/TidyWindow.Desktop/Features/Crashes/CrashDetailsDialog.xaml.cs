using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>The pop-up for one problem or program. Its rows open further pages inside it, and Back returns.</summary>
public sealed partial class CrashDetailsDialog : ContentDialog
{
    private enum Page { Main, Explain, Lines, Technical }

    private readonly CrashesViewModel model;
    private readonly Stack<(CrashDetails Details, Page Page)> back = new();
    private CrashDetails details;
    private Page page;
    private XamlRoot? watchedRoot;
    private readonly List<UIElement> watchedLayers = [];
    private PointerEventHandler? pressed;
    private CrashEvent? loaded;
    private string originalXml = "";

    public CrashDetailsDialog(CrashDetails details, CrashesViewModel model)
    {
        this.details = details;
        this.model = model;
        InitializeComponent();
        // Listening starts when it is actually shown: the window's dialog gate can turn it away, and then Closed never comes.
        Opened += DialogOpened;
        Closed += DialogClosed;
        Show(details, Page.Main);
    }

    public void Prepare(XamlRoot? root)
    {
        if (root is not null)
        {
            XamlRoot = root;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
    }

    private void DialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ThemeEngine.Changed += ThemeChanged;
        if (XamlRoot is { } root)
        {
            watchedRoot = root;
            root.Changed += RootChanged;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
        WatchOutside();
    }

    // A ContentDialog has no light dismiss. The dimmed layer behind it is a popup of its own, so both are listened to.
    private void WatchOutside()
    {
        if (XamlRoot is null) return;
        pressed = OutsidePressed;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
            if (popup.Child is UIElement layer && (ReferenceEquals(layer, this) || layer is Rectangle))
            {
                layer.AddHandler(PointerPressedEvent, pressed, true);
                watchedLayers.Add(layer);
            }
    }

    private void OutsidePressed(object sender, PointerRoutedEventArgs e)
    {
        if (DialogChrome.FindTemplatePart(this, "BackgroundElement") is not FrameworkElement surface) return;
        var at = e.GetCurrentPoint(surface).Position;
        if (at.X < 0 || at.Y < 0 || at.X > surface.ActualWidth || at.Y > surface.ActualHeight) Hide();
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        ThemeEngine.Changed -= ThemeChanged;
        foreach (var layer in watchedLayers) layer.RemoveHandler(PointerPressedEvent, pressed);
        watchedLayers.Clear();
        if (watchedRoot is not null) { watchedRoot.Changed -= RootChanged; watchedRoot = null; }
        DataContext = null;
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySize(sender.Size);

    private void ThemeChanged(AppTheme theme)
    {
        DialogChrome.ApplyTheme(this, theme, flip: true);
        // The icon's colours are worked out from the theme, so they are read again.
        DataContext = null;
        DataContext = details;
        if (originalXml.Length > 0) Colour(originalXml);
    }

    private void ApplySize(Windows.Foundation.Size available)
    {
        var (width, height, body) = FixText.PopupSizeFor(available.Width, available.Height);
        // Wider than a fix's popup, so file paths and names stay on one line where the window allows.
        width = Math.Clamp(available.Width - 48, width, 620);
        DialogRoot.Width = width;
        Body.MaxHeight = Math.Max(150, body - 40);
        DialogChrome.Fit(this, width, height);
    }

    private void Show(CrashDetails next, Page view)
    {
        details = next;
        page = view;
        DataContext = next;
        PageTitle.Text = view switch { Page.Explain => L.Get("crashes.what_happened"), Page.Lines => next.LinesTitle, Page.Technical => L.Get("crashes.technical_details"), _ => next.Title };
        MainPanel.Visibility = view == Page.Main ? Visibility.Visible : Visibility.Collapsed;
        ExplainPanel.Visibility = view == Page.Explain ? Visibility.Visible : Visibility.Collapsed;
        LinesPanel.Visibility = view == Page.Lines ? Visibility.Visible : Visibility.Collapsed;
        TechnicalPanel.Visibility = view == Page.Technical ? Visibility.Visible : Visibility.Collapsed;
        Tile.Visibility = view == Page.Main ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = back.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.VerticalAlignment = view == Page.Main ? VerticalAlignment.Top : VerticalAlignment.Center;
        CloseButton.Margin = new Thickness(0, view == Page.Main ? -7 : 0, 0, 0);
        CopyLabel.Text = next.CopyLabel;
        Body.ChangeView(null, 0, null, true);
        if (view == Page.Technical && next.Event is { } entry) _ = LoadOriginalAsync(entry);
    }

    private async Task LoadOriginalAsync(CrashEvent entry)
    {
        if (ReferenceEquals(loaded, entry)) return;
        loaded = entry;
        OriginalBody.Visibility = CopyOriginalButton.Visibility = Visibility.Collapsed;
        OriginalStatus.Visibility = Visibility.Visible;
        OriginalStatus.Text = L.Get("crashes.reading_the_record");
        OriginalRecord? record;
        try { record = await model.ReadOriginalAsync(entry); }
        catch (OperationCanceledException) { return; }
        // Another entry may have been opened while Windows was answering.
        if (!ReferenceEquals(loaded, entry)) return;
        if (record is null) { OriginalStatus.Text = L.Get("crashes.record_gone"); return; }
        originalXml = record.Xml;
        Colour(originalXml);
        OriginalStatus.Visibility = Visibility.Collapsed;
        OriginalBody.Visibility = CopyOriginalButton.Visibility = Visibility.Visible;
    }

    // Tags, attribute names, their values and the text between them each get a colour of the theme in use.
    private void Colour(string xml)
    {
        var theme = ThemeEngine.Effective;
        Brush Readable(ThemeColor colour) => BrushCache.Of(AppTheme.Readable(colour, theme.IsLight, theme.Elevated));
        Brush tag = Readable(theme.Info), name = Readable(theme.Violet), value = Readable(theme.Good), plain = Readable(theme.TextPrimary), mark = Readable(theme.TextMuted);
        var line = new Paragraph();
        void Add(string text, Brush brush) { if (text.Length > 0) line.Inlines.Add(new Run { Text = text, Foreground = brush }); }
        var last = 0;
        foreach (Match part in XmlParts().Matches(xml.Replace("\r\n", "\n")))
        {
            Add(xml.Replace("\r\n", "\n")[last..part.Index], plain);
            last = part.Index + part.Length;
            if (part.Groups["open"].Success) { Add(part.Groups["open"].Value, mark); Add(part.Groups["tag"].Value, tag); }
            else if (part.Groups["attribute"].Success) { Add(part.Groups["attribute"].Value, name); Add("=", mark); Add(part.Groups["value"].Value, value); }
            else Add(part.Value, mark);
        }
        Add(xml.Replace("\r\n", "\n")[last..], plain);
        OriginalCode.Blocks.Clear();
        OriginalCode.Blocks.Add(line);
    }

    [GeneratedRegex("""(?<open></?)(?<tag>[\w:.-]+)|(?<=\s)(?<attribute>[\w:.-]+)=(?<value>"[^"<>]*"|'[^'<>]*')|\s*/?>""")]
    private static partial Regex XmlParts();

    private async void CopyOriginalClick(object sender, RoutedEventArgs e)
    {
        CopyOriginalLabel.Text = CrashesView.TryCopy(originalXml) ? L.Get("common.copied") : L.Get("crashes.clipboard_busy");
        await Task.Delay(1500);
        CopyOriginalLabel.Text = L.Get("crashes.copy_original");
    }

    private void Open(CrashDetails next, Page view)
    {
        back.Push((details, page));
        Show(next, view);
    }

    private bool GoBack()
    {
        if (!back.TryPop(out var previous)) return false;
        Show(previous.Details, previous.Page);
        return true;
    }

    private void ExplainClick(object sender, RoutedEventArgs e) => Open(details, Page.Explain);
    private void LinesClick(object sender, RoutedEventArgs e) => Open(details, Page.Lines);
    private void TechnicalClick(object sender, RoutedEventArgs e) => Open(details, Page.Technical);
    private void LineClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is CrashLine line) Open(CrashDetails.Of([line.Event]), Page.Main); }
    private void BackClick(object sender, RoutedEventArgs e) => GoBack();
    private void CloseClick(object sender, RoutedEventArgs e) => Hide();
    private void EscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; if (!GoBack()) Hide(); }
    private void BackInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; GoBack(); }
    private void SearchClick(object sender, RoutedEventArgs e) { if (details.Event is { } entry) model.SearchWeb(entry); }
    private void ReportClick(object sender, RoutedEventArgs e) { if (details.Event is { } entry) model.OpenReport(entry); }
    private void ProgramClick(object sender, RoutedEventArgs e) => model.ShowFile(details.ProgramPath, L.Get("crashes.that_program_is_no_longer_where_it_was"));

    private async void CopyClick(object sender, RoutedEventArgs e)
    {
        var copied = details;
        CopyLabel.Text = CrashesView.TryCopy(copied.CopyText) ? L.Get("common.copied") : L.Get("crashes.clipboard_busy");
        await Task.Delay(1500);
        CopyLabel.Text = details.CopyLabel;
    }
}
