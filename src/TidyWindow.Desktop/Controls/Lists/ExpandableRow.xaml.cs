using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A list row that opens in place. <see cref="Header"/> is the line you see, <see cref="Details"/> the drawer under it. Clicking the header (anywhere that is not
/// itself a control) or the arrow at its right raises <see cref="Toggled"/>; the page's model flips its own state and <see cref="IsExpanded"/> follows. With
/// nobody listening the row flips itself, so a two-way binding works too.
/// </summary>
public sealed partial class ExpandableRow : UserControl
{
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(nameof(IsExpanded), typeof(bool), typeof(ExpandableRow),
        new PropertyMetadata(false, (sender, _) => ((ExpandableRow)sender).ExpandedChanged()));
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(nameof(Header), typeof(object), typeof(ExpandableRow), new PropertyMetadata(null));
    public static readonly DependencyProperty DetailsProperty = DependencyProperty.Register(nameof(Details), typeof(object), typeof(ExpandableRow), new PropertyMetadata(null));
    public static readonly DependencyProperty HeaderPaddingProperty = DependencyProperty.Register(nameof(HeaderPadding), typeof(Thickness), typeof(ExpandableRow), new PropertyMetadata(new Thickness(18, 12, 18, 12)));
    public static readonly DependencyProperty HeaderMinHeightProperty = DependencyProperty.Register(nameof(HeaderMinHeight), typeof(double), typeof(ExpandableRow), new PropertyMetadata(62d));
    public static readonly DependencyProperty DrawerPaddingProperty = DependencyProperty.Register(nameof(DrawerPadding), typeof(Thickness), typeof(ExpandableRow), new PropertyMetadata(new Thickness(18, 14, 18, 16)));
    public static readonly DependencyProperty DividerThicknessProperty = DependencyProperty.Register(nameof(DividerThickness), typeof(Thickness), typeof(ExpandableRow), new PropertyMetadata(new Thickness(0, 0, 0, 1)));
    public static readonly DependencyProperty ShowChevronProperty = DependencyProperty.Register(nameof(ShowChevron), typeof(bool), typeof(ExpandableRow),
        new PropertyMetadata(true, (sender, _) => ((ExpandableRow)sender).ChevronChanged()));
    public static readonly DependencyProperty ChevronToolTipProperty = DependencyProperty.Register(nameof(ChevronToolTip), typeof(string), typeof(ExpandableRow), new PropertyMetadata("Details"));
    public static readonly DependencyProperty ToggleAutomationNameProperty = DependencyProperty.Register(nameof(ToggleAutomationName), typeof(string), typeof(ExpandableRow), new PropertyMetadata("Details"));
    public static readonly DependencyProperty IsExpandEnabledProperty = DependencyProperty.Register(nameof(IsExpandEnabled), typeof(bool), typeof(ExpandableRow), new PropertyMetadata(true));

    public bool IsExpanded { get => (bool)GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }
    /// <summary>The line that is always visible.</summary>
    public object? Header { get => GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    /// <summary>What opens underneath.</summary>
    public object? Details { get => GetValue(DetailsProperty); set => SetValue(DetailsProperty, value); }
    public Thickness HeaderPadding { get => (Thickness)GetValue(HeaderPaddingProperty); set => SetValue(HeaderPaddingProperty, value); }
    public double HeaderMinHeight { get => (double)GetValue(HeaderMinHeightProperty); set => SetValue(HeaderMinHeightProperty, value); }
    public Thickness DrawerPadding { get => (Thickness)GetValue(DrawerPaddingProperty); set => SetValue(DrawerPaddingProperty, value); }
    /// <summary>The row's own bottom line; a row that ends a list inside a card turns it off.</summary>
    public Thickness DividerThickness { get => (Thickness)GetValue(DividerThicknessProperty); set => SetValue(DividerThicknessProperty, value); }
    public bool ShowChevron { get => (bool)GetValue(ShowChevronProperty); set => SetValue(ShowChevronProperty, value); }
    public string ChevronToolTip { get => (string)GetValue(ChevronToolTipProperty); set => SetValue(ChevronToolTipProperty, value); }
    public string ToggleAutomationName { get => (string)GetValue(ToggleAutomationNameProperty); set => SetValue(ToggleAutomationNameProperty, value); }
    /// <summary>False keeps the row shut (and the header from reacting) while something else, such as a scan, owns it.</summary>
    public bool IsExpandEnabled { get => (bool)GetValue(IsExpandEnabledProperty); set => SetValue(IsExpandEnabledProperty, value); }

    /// <summary>The person asked to open or close the row. The page flips its state; <see cref="IsExpanded"/> follows.</summary>
    public event RoutedEventHandler? Toggled;

    private static readonly Vector2 EaseA = new(0.16f, 1f), EaseB = new(0.3f, 1f);
    private object? lastDataContext;
    private bool hover, chevronHover, pressed, settling;

    public ExpandableRow()
    {
        InitializeComponent();
        // The defaults, in the language on screen; a page that names its own replaces them.
        Loc.SetChevronToolTip(this, "common.details");
        Loc.SetToggleName(this, "common.details");
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => { ChevronChanged(); Apply(animate: false); };
        Unloaded += (_, _) => { hover = chevronHover = pressed = false; Apply(animate: false); };
        ChevronChanged();
        Apply(animate: false);
    }

    private bool CanAnimate => IsLoaded && !settling && SystemUi.AnimationsEnabled;

    // A row that is reused for another item must show that item's state at once, not slide there from the last one's.
    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (ReferenceEquals(args.NewValue, lastDataContext)) return;
        lastDataContext = args.NewValue;
        hover = chevronHover = pressed = false;
        settling = true;
        Apply(animate: false);
        // The binding that carries the new item's state lands during this same turn; anything after it animates again.
        DispatcherQueue.TryEnqueue(() => settling = false);
    }

    private void ExpandedChanged() => ApplyExpanded(CanAnimate);

    private void ChevronChanged()
    {
        if (ChevronButton is null) return;
        ChevronButton.Visibility = ShowChevron ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Brings every moving part to the current state: the drawer, the arrow, the rail and the tints.</summary>
    private void Apply(bool animate)
    {
        ApplyExpanded(animate);
        ApplyInteraction(animate);
    }

    /// <summary>Updates only the open/closed parts so moving the pointer never restarts a running drawer, rail or chevron turn.</summary>
    private void ApplyExpanded(bool animate)
    {
        if (Drawer is null) return;
        var open = IsExpanded;
        // The drawer fills itself now, before it is measured for the slide.
        if (Details is RowDrawer details) { if (open) details.Open(); else details.Close(); }
        if (animate) Drawer.IsExpanded = open; else Drawer.Snap(open);
        Fade(ExpandedTint, open ? 1f : 0f, 140, animate);
        Fade(Rail, open ? 1f : 0f, 160, animate);
        Fade(ChevronInk, open || hover || chevronHover ? 1f : 0f, 120, animate);
        Turn(open ? 180f : 0f, animate);
    }

    /// <summary>Updates only the pointer hover and press washes without disturbing an in-flight expand or collapse.</summary>
    private void ApplyInteraction(bool animate)
    {
        if (Drawer is null) return;
        Fade(HoverWash, hover && !pressed ? 0.55f : 0f, 90, animate);
        Fade(PressedWash, pressed ? 0.55f : 0f, 60, animate);
        Fade(ChevronInk, IsExpanded || hover || chevronHover ? 1f : 0f, 120, animate);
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

    private void Toggle()
    {
        if (!IsExpandEnabled) return;
        if (Toggled is { } handler) handler(this, new RoutedEventArgs());
        else IsExpanded = !IsExpanded;
    }

    private void ChevronClicked(object sender, RoutedEventArgs e) => Toggle();

    private void ChevronEntered(object sender, PointerRoutedEventArgs e) { chevronHover = true; ApplyInteraction(CanAnimate); }

    private void ChevronExited(object sender, PointerRoutedEventArgs e) { chevronHover = false; ApplyInteraction(CanAnimate); }

    private void HeaderEntered(object sender, PointerRoutedEventArgs e) { if (!IsExpandEnabled) return; hover = true; ApplyInteraction(CanAnimate); }

    private void HeaderExited(object sender, PointerRoutedEventArgs e) { hover = false; pressed = false; ApplyInteraction(CanAnimate); }

    private void HeaderCanceled(object sender, PointerRoutedEventArgs e) { pressed = false; ApplyInteraction(CanAnimate); }

    private void HeaderPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsExpandEnabled || InControl(e.OriginalSource)) return;
        var properties = e.GetCurrentPoint(HeaderHost).Properties;
        // Only the primary button (or a finger or pen) opens the row.
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !properties.IsLeftButtonPressed) return;
        pressed = true;
        // A mouse or pen press is claimed here so a list item around the row cannot take the release; a finger is left alone so scrolling still works.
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

    // A press on a switch, tick box, button or text box belongs to that control and must never open or close the row.
    private bool InControl(object? source)
    {
        for (var node = source as DependencyObject; node is not null && !ReferenceEquals(node, HeaderHost); node = VisualTreeHelper.GetParent(node))
            if (node is ToggleSwitch or CheckBox or ButtonBase or TextBox or ComboBox or Slider or HyperlinkButton or RichEditBox or PasswordBox)
                return true;
        return false;
    }
}
