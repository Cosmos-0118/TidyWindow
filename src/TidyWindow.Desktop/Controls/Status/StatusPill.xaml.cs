using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A small pill that floats at the bottom centre of a page while it works in the background, says what it is doing, and, when the work ends, says how it went for a moment before it leaves.
/// It takes no room and no clicks, so the page under it never moves or stops. While a <see cref="SelectionBar"/> is up, <see cref="BottomOffset"/> lifts the pill above it.
/// All motion runs on the compositor and is skipped (the pill just appears and goes) when Windows has animations off.
/// </summary>
public sealed partial class StatusPill : UserControl
{
    private const float Elevation = 28f;
    private static readonly TimeSpan EnterTime = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan ExitTime = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan MorphTime = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan MoveTime = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan HoldWithUpdates = TimeSpan.FromMilliseconds(2200);
    private static readonly TimeSpan HoldUpToDate = TimeSpan.FromMilliseconds(1800);

    public static readonly DependencyProperty IsActiveProperty = Register(nameof(IsActive), typeof(bool), false, x => x.ActiveChanged());
    public static readonly DependencyProperty TextProperty = Register(nameof(Text), typeof(string), "", x => x.TextChanged());
    public static readonly DependencyProperty CompletionTextProperty = Register(nameof(CompletionText), typeof(string), "", null);
    public static readonly DependencyProperty HasUpdatesProperty = Register(nameof(HasUpdates), typeof(bool), false, null);
    public static readonly DependencyProperty BottomOffsetProperty = Register(nameof(BottomOffset), typeof(double), 0d, x => x.OffsetChanged());

    private static DependencyProperty Register(string name, Type type, object value, Action<StatusPill>? changed) =>
        DependencyProperty.Register(name, type, typeof(StatusPill), new PropertyMetadata(value, (sender, _) => changed?.Invoke((StatusPill)sender)));

    /// <summary>The work is going on: the pill is up and spinning. When it turns false the pill shows <see cref="CompletionText"/> for a moment, or leaves at once when there is none.</summary>
    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    /// <summary>What is being done now.</summary>
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    /// <summary>How the work ended, read at the moment <see cref="IsActive"/> turns false. Empty when it did not end with an answer worth showing.</summary>
    public string CompletionText { get => (string)GetValue(CompletionTextProperty); set => SetValue(CompletionTextProperty, value); }
    /// <summary>The ending found something to act on: it gets the update arrow instead of the tick, and stays a little longer.</summary>
    public bool HasUpdates { get => (bool)GetValue(HasUpdatesProperty); set => SetValue(HasUpdatesProperty, value); }
    /// <summary>How far to float above the bottom of the page, for whatever else sits there (<see cref="SelectionBar.OccupiedHeight"/>).</summary>
    public double BottomOffset { get => (double)GetValue(BottomOffsetProperty); set => SetValue(BottomOffsetProperty, value); }

    private readonly Visual floater;
    private readonly Visual ring;
    private readonly Visual doneIcon;
    private readonly Visual updatesIcon;
    private DispatcherQueueTimer? timer;
    // The pill is meant to be up (it may still be on its way out when this turns true again).
    private bool open;
    // The pill is on screen at all, including while it fades out.
    private bool visible;
    // Showing how the work ended instead of spinning.
    private bool done;
    private bool doneWithUpdates;
    private int run;
    private int morph;

    public StatusPill()
    {
        InitializeComponent();
        ElementCompositionPreview.SetIsTranslationEnabled(Floater, true);
        floater = ElementCompositionPreview.GetElementVisual(Floater);
        ring = ElementCompositionPreview.GetElementVisual(Ring);
        doneIcon = ElementCompositionPreview.GetElementVisual(DoneIcon);
        updatesIcon = ElementCompositionPreview.GetElementVisual(UpdatesIcon);
        doneIcon.Opacity = 0; updatesIcon.Opacity = 0;
        Loaded += (_, _) => ApplyShadow();
        Unloaded += (_, _) => StopTimer();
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

    // Scale grows from the middle of the pill, whatever its width is now.
    private void FloaterResized(object sender, SizeChangedEventArgs e) => floater.CenterPoint = new Vector3((float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);

    private void IconResized(object sender, SizeChangedEventArgs e)
    {
        var visual = ReferenceEquals(sender, DoneIcon) ? doneIcon : updatesIcon;
        visual.CenterPoint = new Vector3((float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);
    }

    private void TextChanged()
    {
        if (!done) Label.Text = Text;
    }

    private void ActiveChanged()
    {
        if (IsActive)
        {
            // Work started again before the pill left: it goes back to spinning where it is.
            StopTimer();
            if (done) MorphToActive(); else Label.Text = Text;
            Show();
        }
        else if (open)
        {
            if (CompletionText.Length == 0) { Hide(); return; }
            MorphToDone();
            StartTimer(HasUpdates ? HoldWithUpdates : HoldUpToDate);
        }
    }

    private void OffsetChanged()
    {
        // While the pill is away (or leaving) nothing shows it, and the next Show starts from the current offset.
        if (!open) return;
        var target = new Vector3(0, -(float)BottomOffset, 0);
        if (!SystemUi.AnimationsEnabled) { floater.Properties.InsertVector3("Translation", target); return; }
        var slide = floater.Compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(1f, target, floater.Compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f)));
        slide.Duration = MoveTime;
        floater.Properties.StartAnimation("Translation", slide);
    }

    private void Show()
    {
        run++;
        open = true;
        Visibility = Visibility.Visible;
        if (!done) Ring.IsActive = true;
        var rest = new Vector3(0, -(float)BottomOffset, 0);
        if (!SystemUi.AnimationsEnabled)
        {
            floater.Opacity = 1; floater.Scale = Vector3.One; floater.Properties.InsertVector3("Translation", rest);
            visible = true;
            return;
        }
        var compositor = floater.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f));
        // Coming back while it was still leaving carries on from where it is; from nothing it rises a little and grows from slightly smaller.
        if (!visible)
        {
            floater.Opacity = 0; floater.Scale = new Vector3(0.94f, 0.94f, 1f);
            floater.Properties.InsertVector3("Translation", rest + new Vector3(0, 18, 0));
            visible = true;
        }
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 1f, ease); fade.Duration = EnterTime;
        var grow = compositor.CreateVector3KeyFrameAnimation();
        grow.InsertKeyFrame(1f, Vector3.One, ease); grow.Duration = EnterTime;
        var rise = compositor.CreateVector3KeyFrameAnimation();
        rise.InsertKeyFrame(1f, rest, ease); rise.Duration = EnterTime;
        floater.StartAnimation("Opacity", fade);
        floater.StartAnimation("Scale", grow);
        floater.Properties.StartAnimation("Translation", rise);
    }

    private void Hide()
    {
        StopTimer();
        open = false;
        var mine = ++run;
        if (!visible) return;
        if (!SystemUi.AnimationsEnabled) { Finish(); return; }
        var compositor = floater.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.4f, 0f), new(1f, 1f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 0f, ease); fade.Duration = ExitTime;
        var shrink = compositor.CreateVector3KeyFrameAnimation();
        shrink.InsertKeyFrame(1f, new Vector3(0.96f, 0.96f, 1f), ease); shrink.Duration = ExitTime;
        var sink = compositor.CreateVector3KeyFrameAnimation();
        sink.InsertKeyFrame(1f, new Vector3(0, -(float)BottomOffset + 10, 0), ease); sink.Duration = ExitTime;
        floater.StartAnimation("Opacity", fade);
        floater.StartAnimation("Scale", shrink);
        floater.Properties.StartAnimation("Translation", sink);
        batch.End();
        // Work starting again while it leaves brings it straight back, so only the latest change may take it off the page.
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mine == run && !open) Finish(); });
    }

    /// <summary>The pill is gone from the page: nothing keeps spinning behind it, and the next time it comes back spinning.</summary>
    private void Finish()
    {
        visible = false;
        Visibility = Visibility.Collapsed;
        Ring.IsActive = false;
        done = false;
        ring.Opacity = 1; doneIcon.Opacity = 0; updatesIcon.Opacity = 0;
    }

    private void MorphToDone()
    {
        done = true;
        doneWithUpdates = HasUpdates;
        Label.Text = CompletionText;
        var icon = doneWithUpdates ? updatesIcon : doneIcon;
        var other = doneWithUpdates ? doneIcon : updatesIcon;
        other.Opacity = 0;
        var mine = ++morph;
        if (!SystemUi.AnimationsEnabled || !visible)
        {
            ring.Opacity = 0; Ring.IsActive = false; icon.Opacity = 1; icon.Scale = Vector3.One;
            return;
        }
        var compositor = ring.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var fadeOut = compositor.CreateScalarKeyFrameAnimation();
        fadeOut.InsertKeyFrame(1f, 0f, ease); fadeOut.Duration = MorphTime;
        var fadeIn = compositor.CreateScalarKeyFrameAnimation();
        fadeIn.InsertKeyFrame(1f, 1f, ease); fadeIn.Duration = MorphTime;
        var pop = compositor.CreateVector3KeyFrameAnimation();
        pop.InsertKeyFrame(0f, new Vector3(0.6f, 0.6f, 1f)); pop.InsertKeyFrame(1f, Vector3.One, ease); pop.Duration = MorphTime;
        ring.StartAnimation("Opacity", fadeOut);
        icon.StartAnimation("Opacity", fadeIn);
        icon.StartAnimation("Scale", pop);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mine == morph && done) Ring.IsActive = false; });
    }

    private void MorphToActive()
    {
        done = false;
        Label.Text = Text;
        Ring.IsActive = true;
        var icon = doneWithUpdates ? updatesIcon : doneIcon;
        morph++;
        if (!SystemUi.AnimationsEnabled || !visible) { ring.Opacity = 1; icon.Opacity = 0; return; }
        var compositor = ring.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f));
        var fadeIn = compositor.CreateScalarKeyFrameAnimation();
        fadeIn.InsertKeyFrame(1f, 1f, ease); fadeIn.Duration = MorphTime;
        var fadeOut = compositor.CreateScalarKeyFrameAnimation();
        fadeOut.InsertKeyFrame(1f, 0f, ease); fadeOut.Duration = MorphTime;
        ring.StartAnimation("Opacity", fadeIn);
        icon.StartAnimation("Opacity", fadeOut);
    }

    private void StartTimer(TimeSpan hold)
    {
        timer ??= CreateTimer();
        if (timer is null) { Hide(); return; }
        timer.Interval = hold;
        timer.Start();
    }

    private DispatcherQueueTimer? CreateTimer()
    {
        if (DispatcherQueue?.CreateTimer() is not { } created) return null;
        created.IsRepeating = false;
        created.Tick += (_, _) => { created.Stop(); if (open && !IsActive) Hide(); };
        return created;
    }

    private void StopTimer() => timer?.Stop();
}
