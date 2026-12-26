using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The one way a list's rows move when its content changes under the person: a row that arrives or leaves fades, and the rows that stay glide into
/// their new place together, never flying in or hopping one after another. Set <c>local:RowMotion.Enabled="True"</c> on any ListView, ItemsControl or
/// ItemsRepeater. With Windows animations off, rows change place at once.
///
/// A whole new list (another tab, a new search) is not a change under the person: the page eases that in as one piece, so the rows themselves stay still.
///
/// Motion starts from a change of content only. Layout on its own (a row opening its details, a resize) moves rows straight to where they belong:
/// the XAML theme transitions animate those moves too and trail behind a drawer, so none are used.
/// </summary>
public static class RowMotion
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached("Enabled", typeof(bool), typeof(RowMotion),
        new PropertyMetadata(false, (sender, e) => { if ((bool)e.NewValue) Attach(sender); }));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    private static readonly TimeSpan FadeIn = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(110);
    private static readonly TimeSpan Glide = TimeSpan.FromMilliseconds(240);

    private static readonly ConditionalWeakTable<ItemsControl, object?> lists = new();
    // Lists whose rows were noted before a change and are waiting for the layout that moves them.
    private static readonly HashSet<ItemsControl> waiting = new();

    private static void Attach(DependencyObject element)
    {
        if (element is ItemsRepeater repeater) { repeater.ItemTransitionProvider = new RepeaterRowTransitions(); return; }
        if (element is not ItemsControl list || lists.TryGetValue(list, out _)) return;
        lists.Add(list, null);
        // Empty rather than unset: a ListView's own style would otherwise supply its transitions.
        list.ItemContainerTransitions = new TransitionCollection();
        list.Items.VectorChanged += (_, e) =>
        {
            if (e.CollectionChange == Windows.Foundation.Collections.CollectionChange.Reset) StandStill(list);
            Changed(list, e.CollectionChange == Windows.Foundation.Collections.CollectionChange.Reset);
        };
    }

    // A change in an inner list also moves the rows of the lists around it (the groups below), so those are noted too.
    private static void Changed(ItemsControl list, bool replaced)
    {
        if (!SystemUi.AnimationsEnabled) return;
        for (DependencyObject? at = list; at is not null; at = VisualTreeHelper.GetParent(at))
            if (at is ItemsControl around && lists.TryGetValue(around, out _) && !(replaced && ReferenceEquals(around, list))) Note(around);
    }

    // A list that gets new content all at once hands its rows straight on to the new items. A row still set to fade when it leaves would carry that fade
    // with it: the old words linger over the new ones and the row dims and snaps back, which reads as a flash. So the fades are taken off first, and
    // anything still running is put to rest. The next ordinary change sets them again.
    private static void StandStill(ItemsControl list)
    {
        if (list.ItemsPanelRoot is not { } panel) return;
        foreach (var row in panel.Children)
        {
            ElementCompositionPreview.SetImplicitHideAnimation(row, null);
            ElementCompositionPreview.SetImplicitShowAnimation(row, null);
            var visual = ElementCompositionPreview.GetElementVisual(row);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
            if (visual.Properties.TryGetVector3("Translation", out _) != CompositionGetValueStatus.Succeeded) continue;
            visual.Properties.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    // Runs before the change is laid out, so the rows still report where they are on screen. A burst of changes is noted once.
    private static void Note(ItemsControl list)
    {
        if (!waiting.Add(list)) return;
        var before = new Dictionary<UIElement, Vector3>();
        foreach (var row in Rows(list))
            if (row.ActualSize.Y > 0) before[row] = row.ActualOffset;
        // The row that is leaving is no longer among the items, but it is still in the panel, and it needs its fade before the layout that takes it away.
        if (list.ItemsPanelRoot is { } panel)
            foreach (var row in panel.Children) FadeWhenRemoved(row, ElementCompositionPreview.GetElementVisual(row));
        var settledOnce = list.IsLoaded && before.Count > 0;
        EventHandler<object>? laidOut = null;
        laidOut = (_, _) =>
        {
            list.LayoutUpdated -= laidOut;
            waiting.Remove(list);
            foreach (var row in Rows(list))
            {
                var visual = ElementCompositionPreview.GetElementVisual(row);
                FadeWhenRemoved(row, visual);
                if (!settledOnce) continue;
                if (!before.TryGetValue(row, out var from)) Appear(visual);
                else if (Vector3.DistanceSquared(from, row.ActualOffset) > 0.25f) Slide(row, visual, from - row.ActualOffset);
            }
        };
        list.LayoutUpdated += laidOut;
    }

    private static IEnumerable<UIElement> Rows(ItemsControl list)
    {
        for (var i = 0; i < list.Items.Count; i++)
            if (list.ContainerFromIndex(i) is UIElement row) yield return row;
    }

    private static void FadeWhenRemoved(UIElement row, Visual visual)
    {
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.Target = "Opacity";
        fade.InsertKeyFrame(1f, 0f);
        fade.Duration = FadeOut;
        ElementCompositionPreview.SetImplicitHideAnimation(row, fade);
        // The hide animation leaves the row at opacity 0, and a list recycles or re-shows that same row (a resize, a tab switch).
        var restore = visual.Compositor.CreateScalarKeyFrameAnimation();
        restore.Target = "Opacity";
        restore.InsertKeyFrame(0f, 1f);
        restore.InsertKeyFrame(1f, 1f);
        restore.Duration = FadeOut;
        ElementCompositionPreview.SetImplicitShowAnimation(row, restore);
    }

    private static void Appear(Visual visual)
    {
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, Motion.Decelerate(visual.Compositor));
        fade.Duration = FadeIn;
        visual.StartAnimation("Opacity", fade);
    }

    private static void Slide(UIElement row, Visual visual, Vector3 from)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(row, true);
        var glide = visual.Compositor.CreateVector3KeyFrameAnimation();
        glide.InsertKeyFrame(0f, from);
        glide.InsertKeyFrame(1f, Vector3.Zero, Motion.Decelerate(visual.Compositor));
        glide.Duration = Glide;
        visual.Properties.StartAnimation("Translation", glide);
    }
}

/// <summary>The same motion for an ItemsRepeater, which has no theme transitions of its own. Only a change of content moves rows: a resize,
/// a row opening or a whole new list does not.</summary>
internal sealed partial class RepeaterRowTransitions : ItemCollectionTransitionProvider
{
    private static readonly TimeSpan Fade = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan Glide = TimeSpan.FromMilliseconds(240);

    protected override bool ShouldAnimateCore(ItemCollectionTransition transition) =>
        SystemUi.AnimationsEnabled
        && (transition.Triggers & (ItemCollectionTransitionTriggers.CollectionChangeAdd | ItemCollectionTransitionTriggers.CollectionChangeRemove)) != 0;

    protected override void StartTransitions(IList<ItemCollectionTransition> transitions)
    {
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var ease = Motion.Decelerate(compositor);
        foreach (var transition in transitions.ToArray())
        {
            // The bounds are read before the transition starts, while they are certainly this change's.
            var from = new Vector3((float)(transition.OldBounds.X - transition.NewBounds.X), (float)(transition.OldBounds.Y - transition.NewBounds.Y), 0);
            var operation = transition.Operation;
            var progress = transition.Start();
            var element = progress.Element;
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            CompositionAnimation animation;
            if (operation == ItemCollectionTransitionOperation.Move)
            {
                var glide = compositor.CreateVector3KeyFrameAnimation();
                glide.Target = "Translation";
                glide.Duration = Glide;
                glide.InsertKeyFrame(0f, from);
                glide.InsertKeyFrame(1f, Vector3.Zero, ease);
                animation = glide;
            }
            else
            {
                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.Target = "Opacity";
                fade.Duration = Fade;
                fade.InsertKeyFrame(0f, operation == ItemCollectionTransitionOperation.Add ? 0f : 1f);
                fade.InsertKeyFrame(1f, operation == ItemCollectionTransitionOperation.Add ? 1f : 0f, ease);
                animation = fade;
            }
            element.StartAnimation(animation);
            batch.End();
            // The element is reused for another row afterwards, so it is left at rest.
            batch.Completed += (_, _) =>
            {
                element.StopAnimation(animation);
                element.Opacity = 1;
                element.Translation = Vector3.Zero;
                progress.Complete();
            };
        }
    }
}
