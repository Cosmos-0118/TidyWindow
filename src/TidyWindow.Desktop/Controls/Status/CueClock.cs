using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The one beat every live cue icon follows. A single compositor animation drives a shared number up and down, and each icon only
/// reads that number, so icons cannot drift apart however and whenever their rows appear. It runs while at least one icon follows
/// it, costs the UI thread nothing, and is used from the UI thread only.
/// </summary>
internal static class CueClock
{
    private const string Beat = "Beat";
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(2400);

    private static CompositionPropertySet? clock;
    private static int followers;

    /// <summary>Makes an element's opacity rise from <paramref name="floor"/> to full and back with the beat. False when it could not be animated, and it then stays fully visible.</summary>
    public static bool Follow(UIElement element, float floor)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            clock ??= visual.Compositor.CreatePropertySet();
            if (followers == 0) Start(clock);

            var follow = visual.Compositor.CreateExpressionAnimation("floor + (1 - floor) * clock.Beat");
            follow.SetScalarParameter("floor", floor);
            follow.SetReferenceParameter("clock", clock);
            visual.StartAnimation("Opacity", follow);
            followers++;
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or ObjectDisposedException) { return false; }
    }

    /// <summary>Lets go of the beat and leaves the element fully visible. Only for an element <see cref="Follow"/> returned true for.</summary>
    public static void Leave(UIElement element)
    {
        followers--;
        try
        {
            if (followers == 0) clock?.StopAnimation(Beat);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or ObjectDisposedException) { }
    }

    private static void Start(CompositionPropertySet target)
    {
        target.InsertScalar(Beat, 0);
        var compositor = target.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.45f, 0), new(0.55f, 1));
        var beat = compositor.CreateScalarKeyFrameAnimation();
        beat.InsertKeyFrame(0, 0);
        beat.InsertKeyFrame(0.5f, 1, ease);
        beat.InsertKeyFrame(1, 0, ease);
        beat.Duration = Period;
        beat.IterationBehavior = AnimationIterationBehavior.Forever;
        target.StartAnimation(Beat, beat);
    }
}
