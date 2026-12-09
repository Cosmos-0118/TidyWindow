using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A small pixel-art padlock that marks a startup item as kept off, in the same slot as <see cref="RunningBolt"/>.
/// A dim copy of the lock sits underneath and a bright copy latches on top in hard, stepped beats: a click, a short
/// rebound, then a held shut. The latch is one compositor opacity animation, so it costs the UI thread nothing.
/// It only runs while loaded and visible, shows a still lock when OS animations are off, and follows the theme.
/// Rows take different points in the cycle so a long list does not blink together.
/// </summary>
public sealed class KeptOffMark : UserControl
{
    // 7 x 9 pixel grid, one run of cells (column, row, width): a shackle over a body with a keyhole.
    private static readonly (double X, double Y, double W)[] Runs =
    [
        (2, 0, 3), (1, 1, 1), (5, 1, 1), (1, 2, 1), (5, 2, 1),
        (0, 3, 7),
        (0, 4, 1), (6, 4, 1),
        (0, 5, 1), (3, 5, 1), (6, 5, 1),
        (0, 6, 1), (3, 6, 1), (6, 6, 1),
        (0, 7, 1), (2, 7, 3), (6, 7, 1),
        (0, 8, 7)
    ];

    private readonly Path dim = new() { Stretch = Stretch.None, Opacity = 0.45, UseLayoutRounding = true };
    private readonly Path lit = new() { Stretch = Stretch.None, UseLayoutRounding = true };
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private Storyboard? latch;
    private static int phase;

    private static Geometry Lock()
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var (x, y, w) in Runs)
            group.Children.Add(new RectangleGeometry { Rect = new Windows.Foundation.Rect(x, y, w, 1) });
        return group;
    }

    public KeptOffMark()
    {
        dim.Data = Lock();
        lit.Data = Lock();
        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(this, "Kept off");
        ToolTipService.SetToolTip(this, "If this switches itself back on, TidyWindow switches it off again.");

        // 2x the grid keeps every pixel on a whole device pixel. Same box as the running bolt, so the two cues line up.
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
            : BrushCache.Of(ThemeEngine.Effective.Accent);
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
        if (latch is not null) return;

        // Hard steps rather than easing: the shackle clicks shut, rebounds once, then stays shut through a quiet beat.
        var beats = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        foreach (var (ms, value) in new (int, double)[] { (0, 0), (180, 1), (320, 0.15), (460, 1), (1100, 1), (1220, 0), (2200, 0) })
            beats.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(ms), Value = value });

        var shift = (phase++ & 0x7FFF_FFFF) % 6 * 366;
        if (shift > 0) beats.BeginTime = TimeSpan.FromMilliseconds(shift);

        Storyboard.SetTarget(beats, lit);
        Storyboard.SetTargetProperty(beats, "Opacity");
        latch = new Storyboard { Children = { beats } };
        latch.Begin();
    }

    private void Stop()
    {
        if (latch is null) return;
        latch.Stop();
        latch = null;
        lit.Opacity = 1;
    }
}
