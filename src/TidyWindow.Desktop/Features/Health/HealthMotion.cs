using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The Health page's motion: views slide in, cards rise in a quick stagger, placeholders breathe, meters fill and the refresh icon turns.
/// Everything runs on the compositor, so it costs the UI thread nothing. Nothing moves when Windows has animations turned off, and a
/// failure to animate (an element already gone, a compositor that is shutting down) only means that thing does not move.
/// </summary>
public static class HealthMotion
{
    private static readonly Vector2 EaseOutA = new(0.215f, 0.61f), EaseOutB = new(0.355f, 1f);

    private static bool Enabled => SystemUi.AnimationsEnabled;

    private static void Safely(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or ObjectDisposedException) { }
    }

    /// <summary>Fades an element in from a small offset. A delay staggers a group: each element holds its starting point until its turn.</summary>
    public static void Enter(UIElement element, Vector3 from, TimeSpan delay = default, int milliseconds = 240)
    {
        if (!Enabled) return;
        Safely(() =>
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(EaseOutA, EaseOutB);
            var duration = TimeSpan.FromMilliseconds(milliseconds);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0, 0);
            fade.InsertKeyFrame(1, 1, ease);
            fade.Duration = duration; fade.DelayTime = delay; fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;

            var move = compositor.CreateVector3KeyFrameAnimation();
            move.InsertKeyFrame(0, from);
            move.InsertKeyFrame(1, Vector3.Zero, ease);
            move.Duration = duration; move.DelayTime = delay; move.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;

            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Translation", move);
        });
    }

    /// <summary>Brings a group in one after another, each a few frames behind the last.</summary>
    public static void Stagger(IEnumerable<UIElement> elements, int stepMilliseconds = 40)
    {
        var i = 0;
        foreach (var element in elements.Where(x => x.Visibility == Visibility.Visible))
            Enter(element, new Vector3(0, 10, 0), TimeSpan.FromMilliseconds(stepMilliseconds * i++), 260);
    }

    /// <summary>Grows a meter's fill from a fraction of its new width to the whole of it, from its left edge.</summary>
    public static void Grow(UIElement fill, double from)
    {
        if (!Enabled || from >= 1) return;
        Safely(() =>
        {
            var visual = ElementCompositionPreview.GetElementVisual(fill);
            var compositor = visual.Compositor;
            visual.CenterPoint = Vector3.Zero;
            var grow = compositor.CreateScalarKeyFrameAnimation();
            grow.InsertKeyFrame(0, (float)Math.Max(0, from));
            grow.InsertKeyFrame(1, 1, compositor.CreateCubicBezierEasingFunction(EaseOutA, EaseOutB));
            grow.Duration = TimeSpan.FromMilliseconds(520);
            visual.StartAnimation("Scale.X", grow);
        });
    }

    /// <summary>A small pop, for a button whose icon has just changed to say it worked.</summary>
    public static void Pop(FrameworkElement element)
    {
        if (!Enabled) return;
        Safely(() =>
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            visual.CenterPoint = new Vector3((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
            var pop = compositor.CreateVector3KeyFrameAnimation();
            pop.InsertKeyFrame(0, new Vector3(0.6f, 0.6f, 1));
            pop.InsertKeyFrame(1, Vector3.One, compositor.CreateCubicBezierEasingFunction(new(0.34f, 1.56f), new(0.64f, 1f)));
            pop.Duration = TimeSpan.FromMilliseconds(320);
            visual.StartAnimation("Scale", pop);
        });
    }

    /// <summary>Turns an icon round and round until <see cref="StopSpin"/>.</summary>
    public static void Spin(FrameworkElement element)
    {
        if (!Enabled) return;
        Safely(() =>
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            // A glyph in a hidden bar has no size yet, so its set size gives the centre to turn about.
            var width = element.ActualWidth > 0 ? element.ActualWidth : double.IsNaN(element.Width) ? 0 : element.Width;
            var height = element.ActualHeight > 0 ? element.ActualHeight : double.IsNaN(element.Height) ? 0 : element.Height;
            visual.CenterPoint = new Vector3((float)width / 2, (float)height / 2, 0);
            var spin = compositor.CreateScalarKeyFrameAnimation();
            spin.InsertKeyFrame(0, 0);
            spin.InsertKeyFrame(1, 360, compositor.CreateLinearEasingFunction());
            spin.Duration = TimeSpan.FromMilliseconds(900);
            spin.IterationBehavior = AnimationIterationBehavior.Forever;
            visual.StartAnimation("RotationAngleInDegrees", spin);
        });
    }

    public static void StopSpin(UIElement element) => Safely(() =>
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("RotationAngleInDegrees");
        visual.RotationAngleInDegrees = 0;
    });

    // ---- Placeholders that breathe ----

    public static readonly DependencyProperty PulseProperty = DependencyProperty.RegisterAttached("Pulse", typeof(bool), typeof(HealthMotion), new PropertyMetadata(false, PulseChanged));
    public static bool GetPulse(DependencyObject element) => (bool)element.GetValue(PulseProperty);
    public static void SetPulse(DependencyObject element, bool value) => element.SetValue(PulseProperty, value);

    private static void PulseChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || e.NewValue is not true) return;
        // It breathes only while it is on screen: a placeholder that has been swapped for the real thing stops costing anything.
        element.Loaded += (_, _) => Breathe(element);
        element.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (changed, _) => Breathe((FrameworkElement)changed));
    }

    private static void Breathe(FrameworkElement element) => Safely(() =>
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        if (element.Visibility != Visibility.Visible) return;
        if (!Enabled) { visual.Opacity = 0.55f; return; }
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.45f, 0f), new(0.55f, 1f));
        var breathe = compositor.CreateScalarKeyFrameAnimation();
        breathe.InsertKeyFrame(0, 0.35f);
        breathe.InsertKeyFrame(0.5f, 0.75f, ease);
        breathe.InsertKeyFrame(1, 0.35f, ease);
        breathe.Duration = TimeSpan.FromMilliseconds(1400);
        breathe.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("Opacity", breathe);
    });
}
