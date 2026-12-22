using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using TidyWindow.Next.Core;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A small pixel-art lightning bolt that marks something as running. A dim copy of the bolt sits underneath and a bright
/// copy flashes on top in hard, stepped beats. The flash is one compositor opacity animation per bolt, so it costs the
/// UI thread nothing. It only runs while loaded and visible, shows a still bolt when OS animations are off, and follows the theme.
/// </summary>
public sealed class RunningBolt : UserControl
{
    // 7 x 9 pixel grid, one run of cells per row (column, row, width), so the bolt is a handful of crisp rectangles.
    private static readonly (double X, double Y, double W)[] Runs =
        [(3, 0, 4), (2, 1, 4), (1, 2, 4), (0, 3, 7), (2, 4, 4), (2, 5, 3), (1, 6, 3), (1, 7, 2), (0, 8, 2)];

    private readonly Path dim = new() { Stretch = Stretch.None, Opacity = 0.28, UseLayoutRounding = true };
    private readonly Path lit = new() { Stretch = Stretch.None, UseLayoutRounding = true };
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private Storyboard? flash;

    private static GeometryGroup Bolt()
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var (x, y, w) in Runs)
            group.Children.Add(new RectangleGeometry { Rect = new Windows.Foundation.Rect(x, y, w, 1) });
        return group;
    }

    public RunningBolt()
    {
        dim.Data = Bolt();
        lit.Data = Bolt();
        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
        Loc.SetAutomationName(this, "control.running");
        Loc.SetToolTip(this, "control.running");

        // 2x the grid keeps every pixel on a whole device pixel, so the bolt stays crisp.
        Content = new Viewbox { Width = 14, Height = 18, Child = new Grid { Children = { dim, lit } } };
        ApplyTheme();

        Loaded += (_, _) => { ThemeEngine.Changed += ThemeChanged; ApplyTheme(); Sync(); };
        Unloaded += (_, _) => { ThemeEngine.Changed -= ThemeChanged; Stop(); };
        ActualThemeChanged += (_, _) => ApplyTheme();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Sync());
    }

    private void ThemeChanged(AppTheme _) => ApplyTheme();

    private void ApplyTheme()
    {
        Brush fill = SystemUi.HighContrast
            ? new SolidColorBrush(SystemUi.Color(Windows.UI.ViewManagement.UIColorType.Foreground, Microsoft.UI.Colors.White))
            : BrushCache.Of(ThemeEngine.Effective.Good);
        dim.Fill = lit.Fill = fill;
    }

    private void Sync()
    {
        if (IsLoaded && Visibility == Visibility.Visible) Start();
        else Stop();
    }

    private void Start()
    {
        if (!animate) { lit.Opacity = 1; return; }
        if (flash is not null) return;

        // Hard steps rather than easing: a double strike, a held glow, then a quiet beat.
        var beats = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        foreach (var (ms, value) in new (int, double)[] { (0, 0), (120, 1), (240, 0.15), (360, 1), (900, 1), (1000, 0), (1700, 0) })
            beats.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(ms), Value = value });

        Storyboard.SetTarget(beats, lit);
        Storyboard.SetTargetProperty(beats, "Opacity");
        flash = new Storyboard { Children = { beats } };
        flash.Begin();
    }

    private void Stop()
    {
        if (flash is null) return;
        flash.Stop();
        flash = null;
        lit.Opacity = 1;
    }
}
