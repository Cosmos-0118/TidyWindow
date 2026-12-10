using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A tiny frame-by-frame pixel animation (see <see cref="PixelSpriteArt"/>) for a status pill. It is one path per ink
/// colour whose geometry is swapped each frame, so a sprite is a handful of elements however busy its frames are. Every
/// sprite on screen steps on one shared clock, and only while it is loaded and visible. It shows a still frame when OS
/// animations are off, follows the theme (High Contrast included), and is decoration only: the pill names the state.
/// </summary>
public sealed class PixelSprite : UserControl
{
    private const double Cell = 2;

    public static readonly DependencyProperty ArtProperty = DependencyProperty.Register(
        nameof(Art), typeof(PixelArt), typeof(PixelSprite), new PropertyMetadata(PixelArt.Working, (d, _) => ((PixelSprite)d).Build()));

    public PixelArt Art { get => (PixelArt)GetValue(ArtProperty); set => SetValue(ArtProperty, value); }

    private static int nextPhase;
    private readonly int phase;
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private readonly Grid stage = new() { IsHitTestVisible = false };
    private PixelFrames frames = PixelSpriteArt.Working;
    private char[] inks = [];
    private Path[] paths = [];
    private Geometry?[][] cache = [];
    private int shown = -1;
    private bool running;

    public PixelSprite()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
        UseLayoutRounding = true;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        // Rows that show the same sprite start at different points, so a list of them does not move in lockstep.
        phase = (nextPhase++ & 0x7FFF_FFFF) % 5 * 9;
        Content = stage;
        Build();

        Loaded += (_, _) => { ThemeEngine.Changed += ThemeChanged; ApplyTheme(); Sync(); };
        Unloaded += (_, _) => { ThemeEngine.Changed -= ThemeChanged; Stop(); };
        ActualThemeChanged += (_, _) => ApplyTheme();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Sync());
    }

    private void Build()
    {
        frames = PixelSpriteArt.For(Art);
        inks = frames.Frames.SelectMany(f => f).SelectMany(r => r).Where(c => c != '.').Distinct().Order().ToArray();
        paths = inks.Select(_ => new Path { UseLayoutRounding = true }).ToArray();
        cache = new Geometry?[frames.Frames.Count][];
        stage.Children.Clear();
        foreach (var path in paths) stage.Children.Add(path);
        stage.Width = frames.Width * Cell;
        stage.Height = frames.Height * Cell;
        shown = -1;
        ApplyTheme();
        Show(frames.Still);
        Sync();
    }

    private void ThemeChanged(AppTheme _) => ApplyTheme();

    private void ApplyTheme()
    {
        var theme = ThemeEngine.Effective;
        for (var i = 0; i < inks.Length; i++)
        {
            var (color, alpha) = Ink(theme, inks[i]);
            paths[i].Fill = BrushCache.Of(color);
            paths[i].Opacity = alpha;
        }
    }

    private static (ThemeColor Color, double Alpha) Ink(AppTheme theme, char ink) => ink switch
    {
        'A' => (theme.Accent, 1),
        'G' => (theme.Good, 1),
        'V' => (theme.Violet, 1),
        'W' => (theme.Warn, 1),
        'I' => (theme.Info, 1),
        'i' => (theme.Info, 0.75),
        'T' => (theme.TextPrimary, 1),
        'S' => (theme.TextMuted, 0.85),
        's' => (theme.TextMuted, 0.45),
        'E' => (theme.Error, 1),
        'e' => (theme.Error, 0.35),
        _ => (theme.TextMuted, 1)
    };

    private void Sync()
    {
        if (animate && IsLoaded && Visibility == Visibility.Visible) Start();
        else Stop();
    }

    private void Start()
    {
        if (running) return;
        running = true;
        PixelClock.Join(this);
    }

    private void Stop()
    {
        if (!running) return;
        running = false;
        PixelClock.Leave(this);
        Show(frames.Still);
    }

    internal void Tick(long beat) => Show((int)((beat + phase) % frames.Frames.Count));

    private void Show(int index)
    {
        if (index == shown) return;
        shown = index;
        var geometry = cache[index] ??= Draw(frames.Frames[index]);
        for (var i = 0; i < paths.Length; i++) paths[i].Data = geometry[i];
    }

    /// <summary>One geometry per ink for a frame: each run of an ink along a row becomes one rectangle.</summary>
    private Geometry?[] Draw(string[] rows)
    {
        var groups = new GeometryGroup?[inks.Length];
        for (var y = 0; y < rows.Length; y++)
        {
            var row = rows[y];
            for (var x = 0; x < row.Length; x++)
            {
                var ink = row[x];
                if (ink == '.') continue;
                var start = x;
                while (x + 1 < row.Length && row[x + 1] == ink) x++;
                var slot = Array.IndexOf(inks, ink);
                (groups[slot] ??= new GeometryGroup { FillRule = FillRule.Nonzero }).Children.Add(
                    new RectangleGeometry { Rect = new Windows.Foundation.Rect(start * Cell, y * Cell, (x - start + 1) * Cell, Cell) });
            }
        }
        return groups;
    }

    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

/// <summary>The one timer every visible <see cref="PixelSprite"/> steps on. It runs only while at least one sprite is showing.</summary>
internal static class PixelClock
{
    private static readonly List<PixelSprite> sprites = [];
    private static DispatcherQueueTimer? timer;
    private static long beat;

    public static void Join(PixelSprite sprite)
    {
        if (sprites.Contains(sprite)) return;
        sprites.Add(sprite);
        sprite.Tick(beat);
        if (timer is null)
        {
            if (sprite.DispatcherQueue is not { } queue) return;
            timer = queue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(70);
            timer.Tick += (_, _) =>
            {
                beat++;
                foreach (var each in sprites.ToArray()) each.Tick(beat);
            };
        }
        if (!timer.IsRunning) timer.Start();
    }

    public static void Leave(PixelSprite sprite)
    {
        sprites.Remove(sprite);
        if (sprites.Count == 0) timer?.Stop();
    }
}
