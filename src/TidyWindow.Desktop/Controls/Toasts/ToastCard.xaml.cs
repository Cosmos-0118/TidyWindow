using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// One toast: a neutral floating card where only the status glyph carries colour. A short message is one row; a long one opens into a panel with its
/// buttons underneath. It rises into place, waits while hovered, focused or expanded, and fades away.
/// </summary>
public sealed partial class ToastCard : UserControl
{
    private const float Elevation = 32f;
    private const double PanelWidth = 380;
    private static readonly TimeSpan EnterTime = TimeSpan.FromMilliseconds(220);
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private ToastItem? item;
    private UIElement? shadowReceiver;
    private bool entered, exited, expanded, canExpand, compact;
    private DispatcherQueueTimer? copied;

    public ToastCard()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as ToastItem);
        Loaded += (_, _) => { ApplyShadow(); Enter(); ThemeEngine.Changed -= Themed; ThemeEngine.Changed += Themed; };
        Unloaded += (_, _) => { copied?.Stop(); Release(); ThemeEngine.Changed -= Themed; };
        ActualThemeChanged += (_, _) => UpdateMark();
    }

    /// <summary>A non-ancestor element behind the toast stack that receives its floating shadow.</summary>
    public UIElement? ShadowReceiver
    {
        get => shadowReceiver;
        set { shadowReceiver = value; ApplyShadow(); }
    }

    private void Themed(AppTheme theme) => UpdateMark();

    private void ApplyShadow()
    {
        if (shadowReceiver is null || Card.Shadow is not null || !IsLoaded) return;
        var shadow = new ThemeShadow();
        try { shadow.Receivers.Add(shadowReceiver); }
        catch (ArgumentException) { return; }
        Card.Shadow = shadow;
        Card.Translation = new Vector3(0, 0, Elevation);
    }

    private void Attach(ToastItem? next)
    {
        if (ReferenceEquals(item, next)) return;
        if (item is not null) { item.PropertyChanged -= ItemChanged; item.Renewed -= Renewed; Release(); }
        item = next;
        if (item is null) return;
        item.PropertyChanged += ItemChanged; item.Renewed += Renewed;
        // A toast that was told to go before its card existed has nothing to show.
        if (item.Closing) Card.Opacity = 0;
        UpdateMark();
        UpdateActions();
    }

    private void Release()
    {
        // A toast must not stay held by a card that is gone.
        item?.Hold("pointer", false); item?.Hold("focus", false); item?.Hold("open", false);
    }

    private void ItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ToastItem.Closing) && item is { Closing: true }) Exit();
        else if (e.PropertyName == nameof(ToastItem.Kind)) { UpdateMark(); UpdateActions(); }
        else if (e.PropertyName is nameof(ToastItem.Title) or nameof(ToastItem.Detail) or nameof(ToastItem.ActionLabel) or nameof(ToastItem.SecondLabel) or nameof(ToastItem.Rows)) UpdateActions();
    }

    // ----- Surface & status glyph -----

    private void UpdateMark()
    {
        if (item is null) return;
        var theme = ThemeEngine.Effective;
        var (glyph, colour) = item.Kind switch
        {
            ToastKind.Success => ("\uEC61", theme.GoodIcon),
            ToastKind.Warning => ("\uE814", theme.WarnIcon),
            _ => ("\uF167", theme.AccentIcon),
        };
        Mark.Glyph = glyph;
        Mark.Foreground = BrushCache.Of(colour);

        if (SystemUi.HighContrast)
        {
            Card.BorderThickness = new Thickness(2);
            Card.ClearValue(Border.BackgroundProperty);
            Card.ClearValue(Border.BorderBrushProperty);
            return;
        }
        Card.BorderThickness = new Thickness(1);
        Card.Background = BrushCache.Of(theme.IsLight ? theme.Canvas : theme.Elevated);
        Card.BorderBrush = BrushCache.Of(theme.IsLight ? theme.Border : theme.Border.Mix(theme.TextPrimary, 0.10) with { A = 255 });
    }

    // ----- Coming and going -----

    private Visual CardVisual => ElementCompositionPreview.GetElementVisual(Card);

    private void Enter()
    {
        if (entered) return;
        entered = true;
        var visual = CardVisual;
        ElementCompositionPreview.SetIsTranslationEnabled(Card, true);
        var rest = new Vector3(0, 0, Elevation);
        if (animate && item is { Closing: false })
        {
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f));
            visual.Opacity = 0;
            visual.Properties.InsertVector3("Translation", new(0, 12, Elevation));
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f, ease); fade.Duration = EnterTime;
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(1f, rest, ease); slide.Duration = EnterTime;
            visual.StartAnimation("Opacity", fade);
            visual.Properties.StartAnimation("Translation", slide);
        }
        else
        {
            visual.Opacity = item?.Closing == true ? 0 : 1;
            visual.Properties.InsertVector3("Translation", rest);
        }
        UpdateActions();
    }

    private void Exit()
    {
        if (exited) return;
        exited = true;
        Card.IsHitTestVisible = false;
        var visual = CardVisual;
        if (!animate) { visual.Opacity = 0; return; }
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.4f, 0f), new(1f, 1f));
        var time = ToastCenter.ExitTime - TimeSpan.FromMilliseconds(20);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 0f, ease); fade.Duration = time;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(1f, new(0, 8, Elevation), ease); slide.Duration = time;
        visual.StartAnimation("Opacity", fade);
        visual.Properties.StartAnimation("Translation", slide);
    }

    /// <summary>The message came up again: a small nudge shows it was refreshed rather than ignored.</summary>
    private void Renewed(bool same)
    {
        if (expanded) FillRows();
        if (!animate || exited) return;
        var visual = CardVisual;
        visual.CenterPoint = new((float)(Card.ActualWidth / 2), (float)(Card.ActualHeight / 2), 0);
        var nudge = visual.Compositor.CreateVector3KeyFrameAnimation();
        nudge.InsertKeyFrame(0.4f, new(1.015f, 1.015f, 1f)); nudge.InsertKeyFrame(1f, Vector3.One);
        nudge.Duration = TimeSpan.FromMilliseconds(180);
        visual.StartAnimation("Scale", nudge);
    }

    // ----- Being read -----

    private void PointerOver(object sender, PointerRoutedEventArgs e) => item?.Hold("pointer", true);
    private void PointerAway(object sender, PointerRoutedEventArgs e) => item?.Hold("pointer", false);
    private void FocusInside(object sender, RoutedEventArgs e) => item?.Hold("focus", true);
    private void FocusOutside(object sender, RoutedEventArgs e) => item?.Hold("focus", false);
    // ----- Long messages -----

    private void TrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) => UpdateActions();

    private void UpdateActions()
    {
        if (item is null) return;
        var hasAction = item.ActionVisibility == Visibility.Visible;
        var hasSecond = item.SecondVisibility == Visibility.Visible;
        var hasRows = item.Rows.Count > 0;
        var small = ToastPolicy.Compact(item.Kind, item.Title, item.Detail, hasAction, hasSecond, hasRows);
        if (small != compact) { compact = small; if (compact && expanded) SetExpanded(false); }
        // The shortened text is hidden while open, so what it says about being cut off is kept from before.
        if (!expanded) canExpand = !compact && (hasRows || TitleText.IsTextTrimmed || DetailText.IsTextTrimmed);

        // Beside two lines of text the glyph grows with them, so it does not look lost.
        Mark.FontSize = compact && item.Detail.Length > 0 ? 20 : 16;
        Card.Width = compact ? double.NaN : PanelWidth;
        Header.Padding = compact ? new Thickness(14, 8, 8, 8) : new Thickness(16, 9, 8, 0);
        Header.MinHeight = compact ? 44 : 0;
        SubText.Visibility = compact && item.Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CompactButton.Visibility = compact && hasAction ? Visibility.Visible : Visibility.Collapsed;
        Divider.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        Body.Visibility = !compact && (item.Detail.Length > 0 || hasRows) ? Visibility.Visible : Visibility.Collapsed;
        DetailText.Visibility = !expanded && item.Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Visibility = canExpand || expanded ? Visibility.Visible : Visibility.Collapsed;
        Footer.Visibility = !compact && (hasAction || hasSecond || canExpand || expanded) ? Visibility.Visible : Visibility.Collapsed;
        // With nothing under the header it needs its own bottom edge.
        if (!compact && Body.Visibility == Visibility.Collapsed) Header.Padding = new Thickness(16, 9, 8, 9);
        CopyButton.Visibility = !compact && item.Detail.Length > 0 && (canExpand || expanded || item.Kind == ToastKind.Warning) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MoreClick(object sender, RoutedEventArgs e) => SetExpanded(!expanded);

    private void SetExpanded(bool open)
    {
        expanded = open;
        // The title stays in its row beside the icon and just stops being cut; the detail swaps to a scrolling, selectable copy, or to the figures.
        TitleText.MaxLines = expanded ? 0 : 2;
        TitleText.TextTrimming = expanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        TitleText.IsTextSelectionEnabled = expanded;
        if (expanded) FillRows();
        FullText.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Content = expanded ? L.Get("common.show_less") : L.Get("common.details");
        // Open for reading: the toast stays until it is closed again or dismissed.
        item?.Hold("open", expanded);
        UpdateActions();
    }

    private void FillRows()
    {
        if (item is null) return;
        RowsList.Children.Clear();
        var rows = item.Rows;
        FullDetail.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NotesText.Text = item.Notes;
        NotesText.Visibility = item.Notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var row in rows)
        {
            var line = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 5, 0, 5), BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = Divider.Background };
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock { Text = row.Label, FontSize = 12.5, Foreground = DetailText.Foreground, TextWrapping = TextWrapping.Wrap };
            var value = new TextBlock { Text = row.Value, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = TitleText.Foreground };
            if (row.Warn) value.Foreground = BrushCache.Of(ThemeEngine.Effective.Warn);
            Grid.SetColumn(value, 1);
            line.Children.Add(label);
            line.Children.Add(value);
            RowsList.Children.Add(line);
        }
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (item is null) return;
        try
        {
            var package = new DataPackage();
            package.SetText(item.CopyText);
            Clipboard.SetContent(package);
            ShowCopyResult("", L.Get("common.copied"));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { ShowCopyResult("", L.Get("control.could_not_copy")); }
        copied ??= CreateResetTimer();
        copied.Stop(); copied.Start();
    }

    // The icon briefly says what happened (a tick, or a cross), then goes back to the copy icon.
    private void ShowCopyResult(string glyph, string tip)
    {
        CopyIcon.Glyph = glyph;
        ToolTipService.SetToolTip(CopyButton, tip);
    }

    private DispatcherQueueTimer CreateResetTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1.6); timer.IsRepeating = false;
        timer.Tick += (_, _) => { CopyIcon.Glyph = ""; ToolTipService.SetToolTip(CopyButton, L.Get("control.copy_this_message")); };
        return timer;
    }

    // RunAsync reports its own failures to the center; this is only the last barrier, because an exception leaving a click handler ends the app.
    private async void ActionClick(object sender, RoutedEventArgs e)
    {
        if (item is null) return;
        try { await item.RunAsync(); }
        catch (Exception) { /* already reported; nothing a card could add */ }
    }
    private async void SecondActionClick(object sender, RoutedEventArgs e)
    {
        if (item is null) return;
        try { await item.RunSecondAsync(); }
        catch (Exception) { /* already reported; nothing a card could add */ }
    }
    private void DismissClick(object sender, RoutedEventArgs e) => item?.Dismiss();
}
