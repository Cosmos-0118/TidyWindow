using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The small entrance and sliding motions the app uses. They use WinUI's UIElement facade animations so they run on the compositor without
/// taking over or pinning the element's native hand-off visual, and they are stopped cleanly before an element collapses or unloads.
/// With Windows animations off the content simply lands in its resting place.
/// </summary>
internal static class Motion
{
    private static readonly Vector2 DecelerateA = new(0.1f, 0.9f), DecelerateB = new(0.2f, 1f);
    private static readonly ConditionalWeakTable<UIElement, ActiveAnimations> active = new();

    private sealed class ActiveAnimations
    {
        public CompositionAnimation? Opacity;
        public CompositionAnimation? Translation;
    }

    /// <summary>The page that was just shown eases in: it fades up from most of the way and settles a few pixels upward.</summary>
    public static void RevealPage(UIElement element) => Reveal(element, 0.42f, new Vector3(0, 6, 0), TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(150));

    /// <summary>
    /// A tab's content eases in from the side the tab came from (+1 from the right, -1 from the left). With no direction it only settles slightly.
    /// </summary>
    public static void RevealTab(UIElement element, int direction) =>
        Reveal(element, 0.45f, direction == 0 ? new Vector3(0, 4, 0) : new Vector3(Math.Sign(direction) * 10f, 0, 0), TimeSpan.FromMilliseconds(110), TimeSpan.FromMilliseconds(140));

    /// <summary>Stops any running entrance or slide animation on <paramref name="element"/> and leaves it at rest. Safe before collapsing or unloading.</summary>
    public static void Stop(UIElement? element)
    {
        if (element is null) return;
        if (active.TryGetValue(element, out var state))
        {
            if (state.Opacity is { } op) { try { element.StopAnimation(op); } catch { } state.Opacity = null; }
            if (state.Translation is { } tr) { try { element.StopAnimation(tr); } catch { } state.Translation = null; }
        }
        element.Opacity = 1;
        element.Translation = Vector3.Zero;
    }

    /// <summary>Stops any running slide animation on <paramref name="element"/> without changing its opacity.</summary>
    public static void StopSlide(UIElement? element, Vector3 rest)
    {
        if (element is null) return;
        if (active.TryGetValue(element, out var state) && state.Translation is { } tr)
        {
            try { element.StopAnimation(tr); } catch { }
            state.Translation = null;
        }
        element.Translation = rest;
    }

    /// <summary>Glides <paramref name="element"/> horizontally from <paramref name="fromX"/> to <paramref name="toX"/> on the compositor.</summary>
    public static void SlideX(UIElement element, float fromX, float toX, TimeSpan duration) =>
        Slide(element, new Vector3(fromX, 0, 0), new Vector3(toX, 0, 0), duration);

    /// <summary>Glides <paramref name="element"/> vertically from <paramref name="fromY"/> to <paramref name="toY"/> on the compositor.</summary>
    public static void SlideY(UIElement element, float fromY, float toY, TimeSpan duration) =>
        Slide(element, new Vector3(0, fromY, 0), new Vector3(0, toY, 0), duration);

    private static void Slide(UIElement element, Vector3 from, Vector3 to, TimeSpan duration)
    {
        StopSlide(element, to);
        if (!SystemUi.AnimationsEnabled || element is FrameworkElement { IsLoaded: false }) return;
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        if (compositor is null) return;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.Target = "Translation";
        slide.Duration = duration;
        slide.InsertKeyFrame(0f, from);
        slide.InsertKeyFrame(1f, to, Decelerate(compositor));
        var state = active.GetOrCreateValue(element);
        state.Translation = slide;
        element.StartAnimation(slide);
    }

    private static void Reveal(UIElement element, float fromOpacity, Vector3 offset, TimeSpan fade, TimeSpan slide)
    {
        Stop(element);
        if (!SystemUi.AnimationsEnabled || element is FrameworkElement { IsLoaded: false }) return;
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        if (compositor is null) return;
        var ease = Decelerate(compositor);
        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Target = "Opacity";
        opacity.Duration = fade;
        opacity.InsertKeyFrame(0f, fromOpacity);
        opacity.InsertKeyFrame(1f, 1f, ease);
        var translation = compositor.CreateVector3KeyFrameAnimation();
        translation.Target = "Translation";
        translation.Duration = slide;
        translation.InsertKeyFrame(0f, offset);
        translation.InsertKeyFrame(1f, Vector3.Zero, ease);
        var state = active.GetOrCreateValue(element);
        state.Opacity = opacity;
        state.Translation = translation;
        element.StartAnimation(opacity);
        element.StartAnimation(translation);
    }

    private static readonly ConditionalWeakTable<Panel, StrongBox<int>> lastTab = new();

    /// <summary>
    /// Which way the open tab moved: +1 when the one just chosen sits to the right of the one before it, -1 to the left, 0 for the first choice or
    /// when it cannot be told. Remembered per row of tabs, so it does not depend on the order the tabs' own handlers run in.
    /// </summary>
    public static int DirectionOf(RadioButton tab)
    {
        if (VisualTreeHelper.GetParent(tab) is not Panel row) return 0;
        var index = row.Children.IndexOf(tab);
        var last = lastTab.GetValue(row, _ => new StrongBox<int>(-1));
        var previous = last.Value;
        last.Value = index;
        return previous < 0 ? 0 : Math.Sign(index - previous);
    }

    /// <summary>Eases a tab's content in from the side its tab came from. Nothing moves until the page is on screen, so the first tab chosen at load stays still.</summary>
    public static void RevealTab(FrameworkElement? body, RadioButton tab)
    {
        var direction = DirectionOf(tab);
        if (body is { IsLoaded: true }) RevealTab(body, direction);
    }

    /// <summary>The curve every glide in the app shares.</summary>
    public static CubicBezierEasingFunction Decelerate(Compositor compositor) => compositor.CreateCubicBezierEasingFunction(DecelerateA, DecelerateB);
}
