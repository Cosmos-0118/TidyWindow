using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// The floating bar for acting on ticked things: how many are ticked, the actions for them, and Clear. It overlays the bottom of the list
/// instead of taking a row of its own, and only shows while something is ticked (or while <see cref="KeepOpen"/> asks it to stay).
/// The "select all" tick lives in the list's header instead: see <see cref="SelectAllCheck"/>.
/// </summary>
public sealed partial class SelectionBar : UserControl
{
    private const float Elevation = 32f;
    private const double BottomGap = 20;
    private static readonly TimeSpan EnterTime = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan ExitTime = TimeSpan.FromMilliseconds(140);

    public static readonly DependencyProperty CountProperty = Register(nameof(Count), typeof(int), 0);
    public static readonly DependencyProperty HiddenCountProperty = Register(nameof(HiddenCount), typeof(int), 0);
    public static readonly DependencyProperty ActionsProperty = Register(nameof(Actions), typeof(object), null);
    public static readonly DependencyProperty KeepOpenProperty = Register(nameof(KeepOpen), typeof(bool), false);
    public static readonly DependencyProperty ReserveProperty = Register(nameof(Reserve), typeof(object), null);

    private static DependencyProperty Register(string name, Type type, object? value) =>
        DependencyProperty.Register(name, type, typeof(SelectionBar), new PropertyMetadata(value, (sender, _) => ((SelectionBar)sender).Refresh()));

    /// <summary>How many are ticked, including any a search is hiding.</summary>
    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }
    /// <summary>How many of the ticked ones a search or filter is hiding right now.</summary>
    public int HiddenCount { get => (int)GetValue(HiddenCountProperty); set => SetValue(HiddenCountProperty, value); }
    /// <summary>The buttons that work on the ticked things.</summary>
    public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }
    /// <summary>Keeps the bar up with nothing ticked, for an action that must stay in reach while it runs (such as Stop).</summary>
    public bool KeepOpen { get => (bool)GetValue(KeepOpenProperty); set => SetValue(KeepOpenProperty, value); }
    /// <summary>The scrolling list under the bar. While the bar is up, it gets that much more room at its end so its last row can be scrolled clear of the bar.</summary>
    public object? Reserve { get => GetValue(ReserveProperty); set => SetValue(ReserveProperty, value); }

    public event RoutedEventHandler? ClearClick;

    /// <summary>How much of the page's bottom the bar covers while it is up (its card and a small gap), 0 while it is away. Anything else that floats there rides above it.</summary>
    public double OccupiedHeight { get; private set; }
    public event EventHandler<double>? OccupiedHeightChanged;

    private readonly bool animate = SystemUi.AnimationsEnabled;
    private bool open;
    private int motion;
    private FrameworkElement? reserved;
    private Thickness reservedBase;
    private double reservedExtra;

    public SelectionBar()
    {
        InitializeComponent();
        Loaded += (_, _) => { ApplyShadow(); ApplyReserve(); };
        Unloaded += (_, _) => RestoreReserve();
        Refresh();
    }

    private void ClearClicked(object sender, RoutedEventArgs e) => ClearClick?.Invoke(this, e);

    private void EscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Count == 0) return;
        args.Handled = true;
        ClearClick?.Invoke(this, new RoutedEventArgs());
    }

    private void BarResized(object sender, SizeChangedEventArgs e) => Arrange();

    private void CardResized(object sender, SizeChangedEventArgs e) { ApplyReserve(); UpdateOccupied(); }

    private void UpdateOccupied()
    {
        var next = open ? Math.Max(Card.ActualHeight, Card.MinHeight) + 10 : 0;
        if (next == OccupiedHeight) return;
        OccupiedHeight = next;
        OccupiedHeightChanged?.Invoke(this, next);
    }

    private void ApplyShadow()
    {
        if (Caster.Shadow is not null) return;
        var shadow = new ThemeShadow();
        try { shadow.Receivers.Add(ShadowPlane); }
        catch (ArgumentException) { return; }
        Caster.Shadow = shadow;
        Caster.Translation = new Vector3(0, 0, Elevation);
    }

    /// <summary>On a narrow window the actions drop under the count instead of squeezing it.</summary>
    private void Arrange()
    {
        if (Layout is null) return;
        var narrow = ActualWidth > 0 && ActualWidth < 560;
        Card.MaxWidth = Math.Max(0, ActualWidth - 32);
        Grid.SetRow(ActionsHost, narrow ? 1 : 0);
        Grid.SetColumn(ActionsHost, narrow ? 0 : 2);
        Grid.SetColumnSpan(ActionsHost, narrow ? 4 : 1);
        Divider.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        ClearButton.HorizontalAlignment = narrow ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Layout.ColumnDefinitions[1].Width = narrow ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        Layout.RowSpacing = narrow ? 8 : 0;
    }

    private void Refresh()
    {
        if (Card is null) return;
        var selected = Count > 0;
        CountNumber.Text = Compact(Count);
        ToolTipService.SetToolTip(CountPill, Count >= 1000 ? L.Format("control.selected_2", ("count", Count.ToString("N0", L.Culture))) : null);
        AutomationProperties.SetName(Card, selected ? L.Format("control.selected_2", ("count", Count.ToString("N0", L.Culture))) : L.Get("control.selection_actions"));
        HiddenNote.Visibility = selected && HiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        HiddenText.Text = L.Format("control.hidden", ("hiddenCount", HiddenCount.ToString("N0", L.Culture)));
        ToolTipService.SetToolTip(HiddenNote, L.Get("control.ticked_but_hidden_by_the_search_or_filter"));
        ClearButton.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(ActionsHost.Content, Actions)) ActionsHost.Content = Actions;
        SetOpen(selected || KeepOpen);
        ApplyReserve();
    }

    /// <summary>The count as it fits the pill: 999, 1.2k, 12k, 345k, 1.2M. Rounded down, so it never claims more than is ticked; the tooltip and screen readers get the exact number.</summary>
    internal static string Compact(int count)
    {
        if (count < 1000) return count.ToString("N0");
        var (scaled, suffix) = count >= 1_000_000 ? (count / 100_000, "M") : (count / 100, "k");
        // scaled is tenths of the unit; keep one decimal only while it is a single digit before the point.
        return scaled < 100 ? $"{scaled / 10}.{scaled % 10}{suffix}".Replace(".0", "") : $"{scaled / 10:N0}{suffix}";
    }

    private void SetOpen(bool value)
    {
        if (open == value) return;
        open = value;
        UpdateOccupied();
        var run = ++motion;
        // The whole floater slides and fades, with no Z of its own (see the note in the XAML): only Caster is lifted.
        var visual = ElementCompositionPreview.GetElementVisual(Floater);
        ElementCompositionPreview.SetIsTranslationEnabled(Floater, true);
        var rest = Vector3.Zero;
        if (value)
        {
            Visibility = Visibility.Visible;
            Floater.IsHitTestVisible = true;
            if (!animate) { visual.Opacity = 1; visual.Properties.InsertVector3("Translation", rest); return; }
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f));
            visual.Opacity = 0;
            visual.Properties.InsertVector3("Translation", new(0, 16, 0));
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f, ease); fade.Duration = EnterTime;
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(1f, rest, ease); slide.Duration = EnterTime;
            visual.StartAnimation("Opacity", fade);
            visual.Properties.StartAnimation("Translation", slide);
            return;
        }

        Floater.IsHitTestVisible = false;
        if (!animate) { Visibility = Visibility.Collapsed; ApplyReserve(); return; }
        var exitCompositor = visual.Compositor;
        var exitEase = exitCompositor.CreateCubicBezierEasingFunction(new(0.4f, 0f), new(1f, 1f));
        var batch = exitCompositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var exitFade = exitCompositor.CreateScalarKeyFrameAnimation();
        exitFade.InsertKeyFrame(1f, 0f, exitEase); exitFade.Duration = ExitTime;
        var exitSlide = exitCompositor.CreateVector3KeyFrameAnimation();
        exitSlide.InsertKeyFrame(1f, new(0, 12, 0), exitEase); exitSlide.Duration = ExitTime;
        visual.StartAnimation("Opacity", exitFade);
        visual.Properties.StartAnimation("Translation", exitSlide);
        batch.End();
        // Ticking something again while it leaves brings it straight back, so only the latest change may hide it.
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (run != motion || open) return;
            Visibility = Visibility.Collapsed;
            ApplyReserve();
        });
    }

    /// <summary>Gives the list under the bar extra room at its end while the bar is up, and takes it back when it goes.</summary>
    private void ApplyReserve()
    {
        var target = Reserve as FrameworkElement;
        if (!ReferenceEquals(target, reserved))
        {
            RestoreReserve();
            reserved = target;
            if (target is null) return;
            reservedBase = target is Control control ? control.Padding : target.Margin;
        }
        if (target is null) return;
        var extra = Visibility == Visibility.Visible ? Math.Max(Card.ActualHeight, Card.MinHeight) + BottomGap + 12 : 0;
        if (extra == reservedExtra) return;
        reservedExtra = extra;
        Set(target, new Thickness(reservedBase.Left, reservedBase.Top, reservedBase.Right, reservedBase.Bottom + extra));
    }

    private void RestoreReserve()
    {
        if (reserved is not null && reservedExtra != 0) Set(reserved, reservedBase);
        reservedExtra = 0;
    }

    private static void Set(FrameworkElement target, Thickness value)
    {
        // A list's padding sits inside its scrolling area; anything else gets a margin inside the scroller that holds it.
        if (target is Control control) control.Padding = value; else target.Margin = value;
    }
}
