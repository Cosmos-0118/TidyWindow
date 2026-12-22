using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Holds one child and opens or closes it with a height reveal. While it moves the child is measured once at its full height and laid out at
/// that size, and the panel only clips it, so nothing inside re-flows frame by frame; the child also fades and glides in on the compositor.
/// Once settled it is out of the way: open, it is a plain pass-through (the child keeps its natural size and follows window resizes and content
/// changes); closed, the child is collapsed and no frame callback is left hooked.
/// </summary>
public sealed class CollapsiblePanel : Panel
{
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(nameof(IsExpanded), typeof(bool), typeof(CollapsiblePanel),
        new PropertyMetadata(false, (sender, e) => ((CollapsiblePanel)sender).ExpandedChanged((bool)e.NewValue)));
    public static readonly DependencyProperty RevealMillisecondsProperty = DependencyProperty.Register(nameof(RevealMilliseconds), typeof(double), typeof(CollapsiblePanel), new PropertyMetadata(200d));
    public static readonly DependencyProperty CollapseMillisecondsProperty = DependencyProperty.Register(nameof(CollapseMilliseconds), typeof(double), typeof(CollapsiblePanel), new PropertyMetadata(145d));

    public bool IsExpanded { get => (bool)GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }
    /// <summary>How long opening takes.</summary>
    public double RevealMilliseconds { get => (double)GetValue(RevealMillisecondsProperty); set => SetValue(RevealMillisecondsProperty, value); }
    /// <summary>How long closing takes.</summary>
    public double CollapseMilliseconds { get => (double)GetValue(CollapseMillisecondsProperty); set => SetValue(CollapseMillisecondsProperty, value); }

    private static readonly TimeSpan FadeIn = TimeSpan.FromMilliseconds(145);
    private static readonly TimeSpan GlideIn = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(100);
    private const float GlideFrom = -6f;

    private readonly Stopwatch clock = new();
    private readonly RectangleGeometry clip = new();
    private bool animating, opening, hooked, snapping;
    // The first frame of a reveal is spent measuring what was just uncovered, which can take longer than several frames of the motion. The clock and the child's own motion
    // start on the first frame after that measure instead, so the reveal never opens already half way.
    private bool waitingForFirstFrame, measuredSinceBegin, freshChild;
    private double from, shown, full, duration;

    /// <summary>The panel has come to rest, open (true) or closed (false): after a reveal, a collapse, a <see cref="Snap"/>, or when it leaves the screen. Content that is only needed while open can be let go of here.</summary>
    public event Action<bool>? Settled;

    public CollapsiblePanel() => Unloaded += (_, _) => Settle(IsExpanded);

    private UIElement? Child => Children.Count > 0 ? Children[0] : null;

    /// <summary>Puts the panel straight into its open or closed state with no motion: before it is on screen, when a recycled row takes new content, and when the system has animations off.</summary>
    public void Snap(bool expanded)
    {
        snapping = true;
        try { IsExpanded = expanded; }
        finally { snapping = false; }
        Settle(expanded);
    }

    private void ExpandedChanged(bool value)
    {
        if (snapping) return;
        if (Child is null || !IsLoaded || !SystemUi.AnimationsEnabled) { Settle(value); return; }
        Begin(value);
    }

    private void Begin(bool open)
    {
        var child = Child!;
        var wasMoving = animating;
        var wasClosed = !wasMoving && child.Visibility == Visibility.Collapsed;
        // Start from wherever it is right now, so turning round mid-flight does not jump.
        from = wasMoving ? shown : open && wasClosed ? 0 : Math.Max(0, DesiredSize.Height);
        shown = from;
        opening = open;
        duration = open ? RevealMilliseconds : CollapseMilliseconds;
        animating = true;
        RowMotion.Hold(this);
        child.Visibility = Visibility.Visible;
        Clip = clip;
        var fresh = open && (wasClosed || from <= 0.5);
        if (wasMoving && !waitingForFirstFrame)
        {
            // Already measured and moving: turn round on the spot.
            StartChildMotion(child, open, fresh);
            clock.Restart();
        }
        else
        {
            // Nothing has been measured at this size yet. The child is hidden until the first frame after it is, and the clock waits for that frame too.
            waitingForFirstFrame = true; measuredSinceBegin = false; freshChild = fresh;
            clock.Reset();
            if (fresh) PrepareFreshChild(child);
        }
        if (!hooked) { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnRendering; hooked = true; }
        InvalidateMeasure();
    }

    private void OnRendering(object? sender, object e)
    {
        if (waitingForFirstFrame)
        {
            // Layout has not reached the panel yet: keep waiting without moving.
            if (!measuredSinceBegin) return;
            waitingForFirstFrame = false;
            // Nothing to reveal or hide.
            if (full <= 0.5) { Settle(opening); return; }
            if (Child is { } first) StartChildMotion(first, opening, freshChild);
            clock.Restart();
        }
        var t = RevealMath.Progress(clock.Elapsed.TotalMilliseconds, duration);
        shown = RevealMath.Height(opening, from, full, t);
        if (t >= 1) { Settle(opening); return; }
        InvalidateMeasure();
    }

    /// <summary>Ends any motion and leaves the panel in its resting open or closed state.</summary>
    private void Settle(bool open)
    {
        if (hooked) { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRendering; hooked = false; }
        clock.Reset();
        animating = false; waitingForFirstFrame = false; measuredSinceBegin = false;
        shown = open ? full : 0;
        Clip = null;
        RowMotion.Release(this);
        if (Child is { } child)
        {
            StopChildMotion(child);
            child.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }
        InvalidateMeasure();
        Settled?.Invoke(open);
    }

    // ---- layout ----

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return new Size(0, 0);
        var width = availableSize.Width;

        if (!animating && !IsExpanded)
        {
            if (child.Visibility != Visibility.Collapsed) child.Visibility = Visibility.Collapsed;
            return new Size(0, 0);
        }
        if (child.Visibility != Visibility.Visible) child.Visibility = Visibility.Visible;

        // The child is always measured at its full height; measuring the same size again is free, so a frame of motion costs no inner layout.
        child.Measure(new Size(width, double.PositiveInfinity));
        full = child.DesiredSize.Height;
        if (animating) measuredSinceBegin = true;
        if (!animating) return child.DesiredSize;
        return new Size(double.IsInfinity(width) ? child.DesiredSize.Width : width, shown);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child) return finalSize;
        if (!animating && !IsExpanded)
        {
            child.Arrange(new Rect(0, 0, 0, 0));
            return finalSize;
        }
        child.Arrange(new Rect(0, 0, finalSize.Width, animating ? Math.Max(full, child.DesiredSize.Height) : child.DesiredSize.Height));
        if (animating) clip.Rect = new Rect(0, 0, finalSize.Width, Math.Min(shown, finalSize.Height));
        return finalSize;
    }

    // ---- the child's own fade and glide, on the compositor ----

    // Hidden and lifted a little, ready for the glide: set before the first measure so the child never shows for a frame at its resting place.
    private static void PrepareFreshChild(UIElement child)
    {
        var visual = EnableTranslation(child);
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        visual.Opacity = 0;
        visual.Properties.InsertVector3("Translation", new Vector3(0, GlideFrom, 0));
    }

    private static void StartChildMotion(UIElement child, bool open, bool fresh)
    {
        var visual = EnableTranslation(child);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
        if (open)
        {
            if (fresh)
            {
                visual.StopAnimation("Opacity");
                visual.Properties.StopAnimation("Translation");
                visual.Opacity = 0;
                visual.Properties.InsertVector3("Translation", new Vector3(0, GlideFrom, 0));
            }
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f, ease); fade.Duration = FadeIn;
            visual.StartAnimation("Opacity", fade);
            var glide = compositor.CreateVector3KeyFrameAnimation();
            glide.InsertKeyFrame(1f, Vector3.Zero, ease); glide.Duration = GlideIn;
            visual.Properties.StartAnimation("Translation", glide);
            return;
        }
        var leave = compositor.CreateScalarKeyFrameAnimation();
        leave.InsertKeyFrame(1f, 0f, compositor.CreateLinearEasingFunction()); leave.Duration = FadeOut;
        visual.StartAnimation("Opacity", leave);
    }

    private static void StopChildMotion(UIElement child)
    {
        var visual = EnableTranslation(child);
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        visual.Opacity = 1;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    // The "Translation" property only exists on the visual once it has been enabled and given a value; animating or stopping it before that throws.
    private static Visual EnableTranslation(UIElement child)
    {
        var visual = ElementCompositionPreview.GetElementVisual(child);
        ElementCompositionPreview.SetIsTranslationEnabled(child, true);
        if (visual.Properties.TryGetVector3("Translation", out _) != CompositionGetValueStatus.Succeeded)
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        return visual;
    }
}
