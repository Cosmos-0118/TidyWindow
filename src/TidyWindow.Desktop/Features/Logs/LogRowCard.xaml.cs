using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// One entry of the Logs page. It has no bindings: <see cref="LogsView"/> gives it an entry with <see cref="Bind"/> and takes it back with <see cref="Unbind"/> as the list
/// recycles it, and it listens to that one entry only while it holds it. The detail drawer is empty until the entry is opened (the chips and the scrolling output are built
/// then), and is emptied again once it has closed, so a collapsed card is only a header.
/// </summary>
public sealed partial class LogRowCard : UserControl
{
    private static readonly Vector2 EaseA = new(0.16f, 1f), EaseB = new(0.3f, 1f);
    private static readonly FontFamily OutputFont = new("Cascadia Mono, Consolas"), CodeFont = new("Consolas");

    private LogRow? row;
    private bool subscribed, hover, chevronHover, pressed;
    private string? chevronLabel;

    // The drawer's content: present only while the entry is open or closing.
    private StackPanel? detail;
    private Border? sourceChip, exitChip, outputBox;
    private TextBlock? sourceText, exitText;
    private ScrollViewer? scroller;
    private CommandOutputView? outputView;

    public LogRowCard()
    {
        InitializeComponent();
        Drawer.Settled += DrawerSettled;
        // A card that left the tree and came back keeps its entry but lost its listener.
        Loaded += (_, _) => { if (row is not null && !subscribed) { Subscribe(); Refresh(); } };
        Unloaded += (_, _) => { Unsubscribe(); hover = chevronHover = pressed = false; };
        ApplyInteraction(animate: false);
    }

    private bool CanAnimate => IsLoaded && row is not null && SystemUi.AnimationsEnabled;

    /// <summary>Shows this entry, at once and without motion: a recycled card must not slide from the last entry's state.</summary>
    public void Bind(LogRow value)
    {
        Unsubscribe();
        row = value;
        Subscribe();
        Refresh();
    }

    /// <summary>Lets go of the entry and empties the drawer, so a card waiting in the recycle queue holds nothing.</summary>
    public void Unbind()
    {
        Unsubscribe();
        row = null;
        hover = chevronHover = pressed = false;
        ApplyExpansion(animate: false);
        ApplyInteraction(animate: false);
    }

    private void Subscribe() { if (row is null || subscribed) return; row.PropertyChanged += RowChanged; subscribed = true; }
    private void Unsubscribe() { if (row is not null && subscribed) row.PropertyChanged -= RowChanged; subscribed = false; }

    private void Refresh()
    {
        hover = chevronHover = pressed = false;
        ApplyContent();
        ApplyTheme();
        ApplyCopy();
        ApplyExpansion(animate: false);
        ApplyInteraction(animate: false);
    }

    // ---- what the entry says ----

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (row is null) return;
        switch (e.PropertyName)
        {
            case nameof(LogRow.IsExpanded): ApplyExpansion(CanAnimate); break;
            case nameof(LogRow.Entry): ApplyContent(); break;
            case nameof(LogRow.CopyGlyph): ApplyCopy(); break;
            // The six colours change together; the first of them stands for the lot.
            case nameof(LogRow.CardBrush): ApplyTheme(); break;
            case null or "": Refresh(); break;
        }
    }

    private void ApplyContent()
    {
        var r = row!;
        BadgeIcon.Glyph = r.BadgeGlyph;
        LevelText.Text = r.Label;
        MessageText.Text = r.Message;
        MetaText.Text = r.Meta;
        ExactTip.Content = r.Exact;
        var counted = r.CountVisibility;
        CountPill.Visibility = counted;
        if (counted == Visibility.Visible) CountLabel.Text = r.CountText;
        ChevronButton.Visibility = r.ChevronVisibility;
        HeaderHost.HandCursor = r.HasDetail;
        // Only while it is open: a closing card keeps showing what it showed.
        if (detail is not null && r.IsExpanded) FillDetail();
    }

    private void ApplyTheme()
    {
        var r = row!;
        Card.Background = r.CardBrush;
        Card.BorderBrush = r.CardBorder;
        var ink = r.DotBrush;
        BadgeIcon.Foreground = ink;
        LevelText.Foreground = ink;
        CountLabel.Foreground = ink;
        CountPill.Background = r.IconBrush;
        if (detail is not null) ApplyDetailTheme();
    }

    private void ApplyCopy() => CopyIcon.Glyph = row!.CopyGlyph;

    // ---- the drawer ----

    /// <summary>Brings the drawer, the arrow and the chevron's label to the entry's state, with motion or without it.</summary>
    private void ApplyExpansion(bool animate)
    {
        var open = row is { HasDetail: true, IsExpanded: true };
        Turn(open ? 180f : 0f, animate);
        Fade(ChevronInk, open || hover || chevronHover ? 1f : 0f, 120, animate);
        SetChevronLabel(open);
        if (!animate)
        {
            if (open) { EnsureDetail(); Drawer.Snap(true); }
            else { Drawer.Snap(false); TearDownDetail(); }
            return;
        }
        if (open) { EnsureDetail(); Drawer.IsExpanded = true; }
        else Drawer.IsExpanded = false;
    }

    // Closed for good: the content goes only now, after the drawer has finished closing, so it never empties in front of the person.
    private void DrawerSettled(bool open) { if (!open && !Drawer.IsExpanded) TearDownDetail(); }

    private void SetChevronLabel(bool open)
    {
        var label = open ? L.Get("logs.hide_details") : L.Get("common.show_details");
        if (label == chevronLabel) return;
        chevronLabel = label;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ChevronButton, label);
        ToolTipService.SetToolTip(ChevronButton, label);
    }

    private void EnsureDetail()
    {
        if (detail is null)
        {
            sourceText = new TextBlock { FontSize = 11, IsTextSelectionEnabled = true };
            sourceChip = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 3, 10, 3), Child = sourceText };
            exitText = new TextBlock { FontSize = 11, FontFamily = CodeFont, IsTextSelectionEnabled = true };
            exitChip = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 3, 10, 3), Child = exitText };
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { sourceChip, exitChip } };
            outputView = new CommandOutputView { FontFamily = OutputFont, FontSize = 12 };
            // The box scrolls only when the output is taller than it: short output must never take the mouse wheel from the list.
            scroller = new ScrollViewer
            {
                MaxHeight = 320, Padding = new Thickness(0, 0, 12, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollMode = ScrollMode.Disabled, IsVerticalScrollChainingEnabled = true, Content = outputView
            };
            outputView.SizeChanged += (_, _) => UpdateScrollMode();
            scroller.SizeChanged += (_, _) => UpdateScrollMode();
            outputBox = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 2, 12), Child = scroller };
            detail = new StackPanel { Spacing = 8, Margin = new Thickness(16, 0, 16, 14), Children = { chips, outputBox } };
            Drawer.Children.Add(detail);
        }
        FillDetail();
    }

    private void FillDetail()
    {
        var r = row!;
        var hasSource = r.SourceVisibility;
        sourceChip!.Visibility = hasSource;
        if (hasSource == Visibility.Visible) sourceText!.Text = r.Source;
        var hasExit = r.ExitCodeVisibility;
        exitChip!.Visibility = hasExit;
        if (hasExit == Visibility.Visible) exitText!.Text = r.ExitCode;
        outputBox!.Visibility = r.OutputVisibility;
        outputView!.Document = r.OutputDocument;
        ApplyDetailTheme();
    }

    private void ApplyDetailTheme()
    {
        var r = row!;
        sourceChip!.Background = r.ChipBrush;
        exitChip!.Background = r.ChipBrush;
        exitText!.Foreground = r.DotBrush;
        outputBox!.Background = r.OutputBrush;
        outputBox.BorderBrush = r.CardBorder;
    }

    private void TearDownDetail()
    {
        if (detail is null) return;
        outputView!.Document = null;
        Drawer.Children.Remove(detail);
        detail = null; sourceChip = exitChip = outputBox = null; sourceText = exitText = null; scroller = null; outputView = null;
    }

    private void UpdateScrollMode()
    {
        if (scroller is null || outputView is null) return;
        var overflows = scroller.ScrollableHeight > 0.5 || outputView.ActualHeight > scroller.MaxHeight + 0.5;
        var mode = overflows ? ScrollMode.Auto : ScrollMode.Disabled;
        if (scroller.VerticalScrollMode != mode) scroller.VerticalScrollMode = mode;
    }

    // ---- motion on the compositor ----

    /// <summary>Updates only the pointer washes and the arrow's ink, so moving the pointer never restarts a running drawer or turn.</summary>
    private void ApplyInteraction(bool animate)
    {
        var active = row is { HasDetail: true };
        Fade(HoverWash, active && hover && !pressed ? 0.55f : 0f, 90, animate);
        Fade(PressedWash, active && pressed ? 0.55f : 0f, 60, animate);
        Fade(ChevronInk, row is { IsExpanded: true } || hover || chevronHover ? 1f : 0f, 120, animate);
    }

    private static void Fade(UIElement element, float to, int milliseconds, bool animate)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        if (!animate) { visual.Opacity = to; return; }
        var compositor = visual.Compositor;
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, to, compositor.CreateLinearEasingFunction());
        fade.Duration = TimeSpan.FromMilliseconds(milliseconds);
        visual.StartAnimation("Opacity", fade);
    }

    private void Turn(float degrees, bool animate)
    {
        var visual = ElementCompositionPreview.GetElementVisual(ChevronGlyph);
        visual.CenterPoint = new Vector3((float)(ChevronGlyph.Width / 2), (float)(ChevronGlyph.Height / 2), 0);
        visual.StopAnimation("RotationAngleInDegrees");
        if (!animate) { visual.RotationAngleInDegrees = degrees; return; }
        var compositor = visual.Compositor;
        var turn = compositor.CreateScalarKeyFrameAnimation();
        turn.InsertKeyFrame(1f, degrees, compositor.CreateCubicBezierEasingFunction(EaseA, EaseB));
        turn.Duration = TimeSpan.FromMilliseconds(200);
        visual.StartAnimation("RotationAngleInDegrees", turn);
    }

    // ---- what the person does ----

    private void Toggle() => row?.Toggle();

    private void ChevronClicked(object sender, RoutedEventArgs e) => Toggle();

    private void ChevronEntered(object sender, PointerRoutedEventArgs e) { chevronHover = true; ApplyInteraction(CanAnimate); }

    private void ChevronExited(object sender, PointerRoutedEventArgs e) { chevronHover = false; ApplyInteraction(CanAnimate); }

    private void HeaderEntered(object sender, PointerRoutedEventArgs e) { if (row?.HasDetail != true) return; hover = true; ApplyInteraction(CanAnimate); }

    private void HeaderExited(object sender, PointerRoutedEventArgs e) { hover = false; pressed = false; ApplyInteraction(CanAnimate); }

    private void HeaderCanceled(object sender, PointerRoutedEventArgs e) { pressed = false; ApplyInteraction(CanAnimate); }

    private void HeaderPressed(object sender, PointerRoutedEventArgs e)
    {
        if (row?.HasDetail != true || InControl(e.OriginalSource)) return;
        var properties = e.GetCurrentPoint(HeaderHost).Properties;
        // Only the primary button (or a finger or pen) opens the entry.
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !properties.IsLeftButtonPressed) return;
        pressed = true;
        // A mouse or pen press is claimed here so a list item around the card cannot take the release; a finger is left alone so scrolling still works.
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) { e.Handled = true; HeaderHost.CapturePointer(e.Pointer); }
        ApplyInteraction(CanAnimate);
    }

    private void HeaderReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!pressed) return;
        pressed = false;
        HeaderHost.ReleasePointerCapture(e.Pointer);
        ApplyInteraction(CanAnimate);
        var point = e.GetCurrentPoint(HeaderHost).Position;
        if (point.X < 0 || point.Y < 0 || point.X > HeaderHost.ActualWidth || point.Y > HeaderHost.ActualHeight) return;
        e.Handled = true;
        Toggle();
    }

    // A press on the copy or chevron button belongs to that button and must never open or close the entry as well.
    private bool InControl(object? source)
    {
        for (var node = source as DependencyObject; node is not null && !ReferenceEquals(node, HeaderHost); node = VisualTreeHelper.GetParent(node))
            if (node is ButtonBase or TextBox or HyperlinkButton)
                return true;
        return false;
    }

    private void CopyClicked(object sender, RoutedEventArgs e)
    {
        var target = row;
        if (target is null) return;
        MainWindow.Open?.Run(async () =>
        {
            if (!LogsView.TryCopy(ActivityLog.Format([target.Entry]))) return;
            target.SetCopied(true);
            await Task.Delay(1500);
            target.SetCopied(false);
        }, "copying the entry");
    }
}
