using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The app's name in the title bar, drawn in square pixels. It dissolves in once, then a soft accent glint crosses it every few seconds.
/// With animations off or in high contrast it is simply drawn.
/// </summary>
public sealed class TitleWordmark : UserControl
{
    private const int CapRows = 5;
    private const double PreferredCell = 2;

    // "TidyWindow". The first five rows end on the baseline; the two below it hold the y's tail.
    private static readonly string[][] Glyphs = BuildGlyphs();

    private readonly Canvas surface = new();
    private Storyboard? motion;
    private Brush? ink, accent;
    private double cell;
    private bool active = true, introduced;

    public TitleWordmark()
    {
        Content = surface;
        FlowDirection = FlowDirection.LeftToRight;
        IsTabStop = false;
        Loaded += (_, _) =>
        {
            XamlRoot.Changed += RootChanged;
            Draw();
        };
        Unloaded += (_, _) =>
        {
            if (XamlRoot is not null) XamlRoot.Changed -= RootChanged;
            motion?.Stop();
        };
    }

    public void SetColors(Brush text, Brush glint)
    {
        ink = text;
        accent = glint;
        Draw();
    }

    /// <summary>The glint rests while the window is not in use.</summary>
    public void SetActive(bool value)
    {
        if (active == value) return;
        active = value;
        if (active) motion?.Resume();
        else motion?.Pause();
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (CellFor(sender.RasterizationScale) != cell) Draw();
    }

    // A whole number of physical pixels, so no square is blurred and no seam shows between neighbours.
    private static double CellFor(double scale) => Math.Floor(PreferredCell * scale + 0.5) / scale;

    private void Draw()
    {
        if (!IsLoaded || ink is null || accent is null) return;
        motion?.Stop();
        motion = null;
        surface.Children.Clear();
        cell = CellFor(XamlRoot.RasterizationScale);

        var animate = SystemUi.AnimationsEnabled && !SystemUi.HighContrast;
        var board = new Storyboard();
        var column = 0;
        foreach (var glyph in Glyphs)
        {
            for (var x = 0; x < glyph[0].Length; x++, column++)
            {
                var glint = new Canvas { Opacity = 0 };
                for (var y = 0; y < glyph.Length; y++)
                {
                    if (glyph[y][x] != '#') continue;
                    var pixel = Pixel(column, y, ink);
                    surface.Children.Add(pixel);
                    if (!animate) continue;
                    glint.Children.Add(Pixel(column, y, accent));
                    if (introduced) continue;
                    // Scattered but repeatable start times give the dissolve its grain.
                    pixel.Opacity = 0;
                    board.Children.Add(Fade(pixel, TimeSpan.FromMilliseconds((column * 37 + y * 101) % 500)));
                }
                if (!animate) continue;
                surface.Children.Add(glint);
                board.Children.Add(Glint(glint, TimeSpan.FromMilliseconds(1200 + column * 22)));
            }
            column++;
        }

        // The box stops at the baseline, so the capitals centre on the logo and the caption buttons; the tail hangs below.
        Width = surface.Width = (column - 1) * cell;
        Height = surface.Height = CapRows * cell;
        if (!animate) return;
        introduced = true;
        motion = board;
        board.Begin();
        if (!active) board.Pause();
    }

    private Rectangle Pixel(int column, int row, Brush fill)
    {
        var pixel = new Rectangle { Width = cell, Height = cell, Fill = fill };
        Canvas.SetLeft(pixel, column * cell);
        Canvas.SetTop(pixel, row * cell);
        return pixel;
    }

    private static DoubleAnimation Fade(UIElement target, TimeSpan delay)
    {
        var fade = new DoubleAnimation { From = 0, To = 1, BeginTime = delay, Duration = TimeSpan.FromMilliseconds(260) };
        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");
        return fade;
    }

    private static DoubleAnimationUsingKeyFrames Glint(UIElement target, TimeSpan delay)
    {
        var glint = new DoubleAnimationUsingKeyFrames { BeginTime = delay, RepeatBehavior = RepeatBehavior.Forever };
        foreach (var (at, value) in new[] { (0, 0d), (350, 1d), (900, 0d), (6000, 0d) })
            glint.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(at)), Value = value });
        Storyboard.SetTarget(glint, target);
        Storyboard.SetTargetProperty(glint, "Opacity");
        return glint;
    }

    private static string[][] BuildGlyphs()
    {
        string[] t = ["###", ".#.", ".#.", ".#.", ".#."];
        string[] i = ["#", ".", "#", "#", "#"];
        string[] d = ["...#", ".###", "#..#", "#..#", ".###"];
        string[] y = ["....", "#..#", "#..#", "#..#", ".###", "...#", "###."];
        string[] w = ["#...#", "#...#", "#.#.#", "#.#.#", ".#.#."];
        string[] n = ["....", "###.", "#..#", "#..#", "#..#"];
        string[] o = ["....", ".##.", "#..#", "#..#", ".##."];
        string[] smallW = [".....", "#...#", "#.#.#", "#.#.#", ".#.#."];
        return [t, i, d, y, w, i, n, d, o, smallW];
    }
}
