using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The picture above an empty or waiting page's message: one line icon in a small neutral tile, as Geist, Primer and Windows 11 Settings do.
/// When it comes into view the tile settles in and the icon pops up a beat later (Fluent's decelerate curve), then the scene's one-shot
/// effect plays once (<see cref="EmptyMotion"/>). It never loops, and it stays still when Windows has animations turned off.
/// </summary>
public sealed class EmptyStateIcon : UserControl
{
    private const double TileSize = 56;
    private const double IconSize = 26;

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(EmptyScene), typeof(EmptyStateIcon), new PropertyMetadata(EmptyScene.Search, (s, _) => ((EmptyStateIcon)s).OnKind()));

    public EmptyScene Kind { get => (EmptyScene)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    private readonly Border tile;
    private readonly Viewbox box;
    private readonly Path path;
    private readonly Visual tileVisual, iconVisual;
    private readonly Compositor compositor;
    private readonly CubicBezierEasingFunction decelerate, standard;
    private bool hooked, wasShown;

    public EmptyStateIcon()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Center;
        Margin = new Thickness(0, 0, 0, 8);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);

        path = new Path
        {
            Width = 24, Height = 24, Stretch = Stretch.None, StrokeThickness = 1.75,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        };
        box = new Viewbox { Width = IconSize, Height = IconSize, Child = path, UseLayoutRounding = true };
        tile = new Border
        {
            Width = TileSize, Height = TileSize, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1),
            Child = box,
        };
        box.HorizontalAlignment = HorizontalAlignment.Center;
        box.VerticalAlignment = VerticalAlignment.Center;
        Content = tile;

        tileVisual = ElementCompositionPreview.GetElementVisual(tile);
        iconVisual = ElementCompositionPreview.GetElementVisual(box);
        tileVisual.CenterPoint = new Vector3((float)TileSize / 2, (float)TileSize / 2, 0);
        iconVisual.CenterPoint = new Vector3((float)IconSize / 2, (float)IconSize / 2, 0);
        compositor = tileVisual.Compositor;
        decelerate = compositor.CreateCubicBezierEasingFunction(new Vector2(0, 0), new Vector2(0, 1));
        standard = compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0), new Vector2(0.2f, 1));

        ApplyKind();
        Loaded += (_, _) => { HookAncestors(); ThemeEngine.Changed += OnTheme; ApplyTheme(); Sync(); };
        Unloaded += (_, _) => { ThemeEngine.Changed -= OnTheme; wasShown = false; };
        ActualThemeChanged += (_, _) => ApplyTheme();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Sync());
    }

    /// <summary>A page or a tab hides by collapsing an ancestor. The icon itself stays Visible, so it watches those too, to replay when it comes back.</summary>
    private void HookAncestors()
    {
        if (hooked) return;
        hooked = true;
        for (DependencyObject? node = VisualTreeHelper.GetParent(this); node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement element) element.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Sync());
    }

    private bool Shown()
    {
        if (!IsLoaded || Visibility != Visibility.Visible) return false;
        for (DependencyObject? node = VisualTreeHelper.GetParent(this); node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement element && element.Visibility != Visibility.Visible) return false;
        return true;
    }

    private void Sync()
    {
        var shown = Shown();
        if (shown && !wasShown) Play(withTile: true);
        wasShown = shown;
    }

    private void OnKind()
    {
        ApplyKind();
        ApplyTheme();
        if (wasShown && Shown()) Play(withTile: false);
    }

    private void ApplyKind() => path.Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), EmptySceneArt.PathOf(Kind));

    private void OnTheme(AppTheme _) => ApplyTheme();

    private void ApplyTheme()
    {
        var theme = ThemeEngine.Effective;
        tile.Background = BrushCache.Of(theme.Badge.WithAlpha(theme.IsLight ? (byte)0x99 : (byte)0xCC));
        tile.BorderBrush = BrushCache.Of(theme.Border);
        path.Stroke = BrushCache.Of(EmptySceneArt.ToneOf(Kind) switch
        {
            EmptyTone.Good => theme.GoodIcon,
            EmptyTone.Warn => theme.WarnIcon,
            _ => theme.TextMuted,
        });
    }

    private void Play(bool withTile)
    {
        tileVisual.StopAnimation("Scale");
        tileVisual.StopAnimation("Opacity");
        iconVisual.StopAnimation("Scale");
        iconVisual.StopAnimation("Opacity");
        iconVisual.StopAnimation("RotationAngleInDegrees");
        tileVisual.Scale = Vector3.One;
        tileVisual.Opacity = 1;
        iconVisual.Scale = Vector3.One;
        iconVisual.Opacity = 1;
        iconVisual.RotationAngleInDegrees = 0;
        if (!SystemUi.AnimationsEnabled) return;

        var delay = TimeSpan.Zero;
        if (withTile)
        {
            tileVisual.StartAnimation("Scale", Vector(0.9f, 1f, 333, TimeSpan.Zero, decelerate));
            tileVisual.StartAnimation("Opacity", Scalar(0f, 1f, 167, TimeSpan.Zero));
            delay = TimeSpan.FromMilliseconds(90);
        }
        iconVisual.StartAnimation("Opacity", Scalar(0f, 1f, 167, delay));

        var motion = EmptySceneArt.MotionOf(Kind);
        if (motion == EmptyMotion.Bounce)
        {
            // One animation for the pop-in and the bounce: a second animation on Scale would cancel the first.
            var bounce = compositor.CreateVector3KeyFrameAnimation();
            bounce.InsertKeyFrame(0f, new Vector3(0.6f, 0.6f, 1));
            bounce.InsertKeyFrame(0.45f, Vector3.One, decelerate);
            bounce.InsertKeyFrame(0.7f, new Vector3(1.12f, 1.12f, 1), standard);
            bounce.InsertKeyFrame(1f, Vector3.One, standard);
            Time(bounce, 740, delay);
            iconVisual.StartAnimation("Scale", bounce);
        }
        else iconVisual.StartAnimation("Scale", Vector(0.6f, 1f, 333, delay, decelerate));

        var after = delay + TimeSpan.FromMilliseconds(333);
        switch (motion)
        {
            case EmptyMotion.Turn:
            {
                var turn = compositor.CreateScalarKeyFrameAnimation();
                turn.InsertKeyFrame(0f, 0f);
                turn.InsertKeyFrame(1f, 360f, standard);
                Time(turn, 700, delay + TimeSpan.FromMilliseconds(120));
                iconVisual.StartAnimation("RotationAngleInDegrees", turn);
                break;
            }
            case EmptyMotion.Wiggle:
            {
                var wiggle = compositor.CreateScalarKeyFrameAnimation();
                wiggle.InsertKeyFrame(0.25f, -10f, standard);
                wiggle.InsertKeyFrame(0.6f, 7f, standard);
                wiggle.InsertKeyFrame(1f, 0f, standard);
                Time(wiggle, 480, after);
                iconVisual.StartAnimation("RotationAngleInDegrees", wiggle);
                break;
            }
        }
    }

    private Vector3KeyFrameAnimation Vector(float from, float to, double ms, TimeSpan delay, CompositionEasingFunction easing)
    {
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0f, new Vector3(from, from, 1));
        animation.InsertKeyFrame(1f, new Vector3(to, to, 1), easing);
        Time(animation, ms, delay);
        return animation;
    }

    private ScalarKeyFrameAnimation Scalar(float from, float to, double ms, TimeSpan delay)
    {
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0f, from);
        animation.InsertKeyFrame(1f, to, decelerate);
        Time(animation, ms, delay);
        return animation;
    }

    /// <summary>A delayed animation holds its first key frame while it waits, so the icon is hidden until its turn instead of flashing in first.</summary>
    private static void Time(KeyFrameAnimation animation, double ms, TimeSpan delay)
    {
        animation.Duration = TimeSpan.FromMilliseconds(ms);
        animation.DelayTime = delay;
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
    }
}
