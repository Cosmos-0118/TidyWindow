using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The one way a list's rows move when its content changes under the person: a row that arrives or leaves fades, and the rows that stay settle into
/// their new place together, never flying in or hopping one after another. Set <c>local:RowMotion.Enabled="True"</c> on any ListView, ItemsControl or
/// ItemsRepeater. With Windows animations off, rows change place at once.
/// </summary>
public static class RowMotion
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached("Enabled", typeof(bool), typeof(RowMotion),
        new PropertyMetadata(false, (sender, e) => { if ((bool)e.NewValue) Attach(sender); }));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    private sealed class ListState
    {
        public readonly RepositionThemeTransition Settle = new() { IsStaggeringEnabled = false };
        public readonly TransitionCollection Transitions = new();
        public int Holds;
    }

    private static readonly ConditionalWeakTable<ItemsControl, ListState> lists = new();
    private static readonly ConditionalWeakTable<UIElement, List<ListState>> holders = new();

    private static void Attach(DependencyObject element)
    {
        if (element is ItemsRepeater repeater) { repeater.ItemTransitionProvider = new RepeaterRowTransitions(); return; }
        if (element is not ItemsControl list) return;
        var state = lists.GetOrCreateValue(list);
        if (SystemUi.AnimationsEnabled && state.Transitions.Count == 0)
        {
            state.Transitions.Add(state.Settle);
            state.Transitions.Add(new AddDeleteThemeTransition());
        }
        list.ItemContainerTransitions = state.Transitions;
    }

    /// <summary>
    /// A row is about to open or close its details, which moves the rows below it frame by frame. A settling transition would chase every one of those
    /// frames and trail behind, so the lists around <paramref name="source"/> stop settling until <see cref="Release"/>.
    /// </summary>
    public static void Hold(UIElement source)
    {
        if (holders.TryGetValue(source, out _)) return;
        var held = new List<ListState>();
        for (DependencyObject? at = VisualTreeHelper.GetParent(source); at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is not ItemsControl list || !lists.TryGetValue(list, out var state)) continue;
            if (state.Holds++ == 0) state.Transitions.Remove(state.Settle);
            held.Add(state);
        }
        holders.Add(source, held);
    }

    public static void Release(UIElement source)
    {
        if (!holders.TryGetValue(source, out var held)) return;
        holders.Remove(source);
        // The last frame of the reveal is laid out after this call, so settling comes back once that has happened.
        source.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            foreach (var state in held)
                if (--state.Holds == 0 && state.Transitions.Count > 0) state.Transitions.Insert(0, state.Settle);
        });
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
