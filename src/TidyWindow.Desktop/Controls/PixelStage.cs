using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The Lab's big pixel screen: a grid of square pixels as big as the space it is given, playing a scene for the test that is running, with a row
/// of pixels underneath that fills as the check goes. Runs only while active, loaded and visible; holds a still frame when Windows animations are off.
/// </summary>
/// <remarks>
/// The pixels are composition visuals, not XAML elements, and each one only swaps between a handful of shared brushes, so a frame is a few hundred
/// pointer writes with no layout. The scene advances by the clock rather than by ticks, so when the check's all-core test keeps the processor busy
/// and a tick arrives late, the screen catches up instead of stalling.
/// </remarks>
public sealed class PixelStage : UserControl
{
    // The pixels grow with the space: about this many columns across, each between the smallest and largest size, so a wide window gets a big, chunky screen.
    private const int TargetColumns = 48;
    private const double MinCell = 8;
    private const double MaxCell = 28;
    private const double FrameMs = 80;
    private const int MaxCatchUp = 3;

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(nameof(IsActive), typeof(bool), typeof(PixelStage), new PropertyMetadata(false, (s, _) => ((PixelStage)s).Sync()));
    public static readonly DependencyProperty SceneProperty = DependencyProperty.Register(nameof(Scene), typeof(PixelSceneKind), typeof(PixelStage), new PropertyMetadata(PixelSceneKind.Ready));
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(nameof(Progress), typeof(double), typeof(PixelStage), new PropertyMetadata(0.0, (s, _) => ((PixelStage)s).PaintProgress()));
    /// <summary>0 fills the height the stage is given.</summary>
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(nameof(Rows), typeof(int), typeof(PixelStage), new PropertyMetadata(0, (s, _) => ((PixelStage)s).Build(force: true)));
    public static readonly DependencyProperty ShowProgressProperty = DependencyProperty.Register(nameof(ShowProgress), typeof(bool), typeof(PixelStage), new PropertyMetadata(true, (s, _) => ((PixelStage)s).Build(force: true)));
    public static readonly DependencyProperty CalmProperty = DependencyProperty.Register(nameof(Calm), typeof(bool), typeof(PixelStage), new PropertyMetadata(false, (s, _) => ((PixelStage)s).Sync()));

    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public PixelSceneKind Scene { get => (PixelSceneKind)GetValue(SceneProperty); set => SetValue(SceneProperty, value); }
    /// <summary>0 to 100.</summary>
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public int Rows { get => (int)GetValue(RowsProperty); set => SetValue(RowsProperty, value); }
    public bool ShowProgress { get => (bool)GetValue(ShowProgressProperty); set => SetValue(ShowProgressProperty, value); }
    /// <summary>A still screen, for people who asked not to see flashing: only the bottom row moves, as the check goes.</summary>
    public bool Calm { get => (bool)GetValue(CalmProperty); set => SetValue(CalmProperty, value); }

    private readonly Grid host = new() { Background = null };
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private readonly DispatcherQueueTimer? timer;
    private readonly Random random = new();
    private readonly Stopwatch clock = new();
    private readonly Compositor compositor;
    private readonly ContainerVisual root;
    /// <summary>One brush for each brightness step, shared by every pixel; a theme change recolours these few and nothing else.</summary>
    private readonly CompositionColorBrush[] shades;
    private SpriteVisual[] pixels = [];
    private SpriteVisual[] bar = [];
    private int[] painted = [], barPainted = [];
    private double[] cells = [];
    private int columns, rows, frame;
    private double cell = MinCell, gap = 3;
    private bool ticking;

    public PixelStage()
    {
        IsTabStop = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Content = host;
        var visual = ElementCompositionPreview.GetElementVisual(host);
        compositor = visual.Compositor;
        root = compositor.CreateContainerVisual();
        ElementCompositionPreview.SetElementChildVisual(host, root);
        shades = PixelScene.Shades.Select(_ => compositor.CreateColorBrush()).ToArray();

        if (DispatcherQueue is { } queue)
        {
            timer = queue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(FrameMs / 2);
            timer.Tick += (_, _) => Tick();
        }
        SizeChanged += (_, _) => Build(force: false);
        Loaded += (_, _) => { ThemeEngine.Changed += ThemeChanged; ApplyTheme(); Build(force: false); Sync(); };
        Unloaded += (_, _) => { ThemeEngine.Changed -= ThemeChanged; Stop(); };
        ActualThemeChanged += (_, _) => ApplyTheme();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Sync());
    }

    private void ThemeChanged(AppTheme _) => ApplyTheme();

    private void ApplyTheme()
    {
        var accent = SystemUi.HighContrast
            ? SystemUi.Color(Windows.UI.ViewManagement.UIColorType.Accent, Microsoft.UI.Colors.Yellow)
            : BrushCache.Of(ThemeEngine.Effective.Accent).Color;
        for (var i = 0; i < shades.Length; i++)
            shades[i].Color = Color.FromArgb((byte)Math.Round(accent.A * PixelScene.Shades[i]), accent.R, accent.G, accent.B);
    }

    /// <summary>
    /// Lays the grid out again when the pixels that fit change. With a set number of rows the height follows them; with <see cref="Rows"/> at 0
    /// the stage fills whatever height it is given, so it can take the whole page.
    /// </summary>
    private void Build(bool force)
    {
        var width = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsNaN(width) || width <= 0) return;
        var stretch = Rows <= 0;
        var height = ActualHeight;
        if (stretch && (double.IsNaN(height) || height <= 0)) return;

        var size = Math.Clamp(Math.Floor(width / TargetColumns * 0.75), MinCell, MaxCell);
        var space = Math.Max(3, Math.Round(size / 4));
        var barHeight = ShowProgress ? space * 3 + size : 0;
        var fit = Math.Max(1, (int)((width + space) / (size + space)));
        var tall = stretch ? Math.Max(4, (int)((height - barHeight + space) / (size + space))) : Rows;
        var gridHeight = tall * (size + space) - space + barHeight;
        if (!stretch) host.Height = gridHeight;
        if (fit == columns && tall == rows && size == cell && !force) return;

        columns = fit; rows = tall; cell = size; gap = space;
        root.Children.RemoveAll();
        var left = Math.Max(0, (width - (columns * (cell + gap) - gap)) / 2);
        var top = stretch ? Math.Max(0, (height - gridHeight) / 2) : 0;

        pixels = new SpriteVisual[columns * rows];
        painted = new int[pixels.Length];
        cells = new double[pixels.Length];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < columns; c++)
                pixels[r * columns + c] = Add(left + c * (cell + gap), top + r * (cell + gap));

        bar = [];
        barPainted = [];
        if (ShowProgress)
        {
            bar = new SpriteVisual[columns];
            barPainted = new int[columns];
            var barTop = top + rows * (cell + gap) - gap + gap * 3;
            for (var c = 0; c < columns; c++) bar[c] = Add(left + c * (cell + gap), barTop);
        }

        // A still frame to start from, so the stage is never blank: the busy meter, caught mid-swing.
        var still = new Random(7);
        for (var i = 0; i < 12; i++) PixelScene.Step(cells, columns, rows, PixelSceneKind.Work, 20 + i, still);
        Paint();
        PaintProgress();
    }

    private SpriteVisual Add(double x, double y)
    {
        var pixel = compositor.CreateSpriteVisual();
        pixel.Size = new Vector2((float)cell);
        pixel.Offset = new Vector3((float)x, (float)y, 0);
        pixel.Brush = shades[0];
        root.Children.InsertAtTop(pixel);
        return pixel;
    }

    private void Sync()
    {
        if (IsActive && !Calm && IsLoaded && Visibility == Visibility.Visible) Start();
        else Stop();
    }

    private void Start()
    {
        if (!animate || ticking || timer is null) return;
        clock.Restart();
        frame = 0;
        timer.Start();
        ticking = true;
    }

    private void Stop()
    {
        if (!ticking) return;
        timer?.Stop();
        clock.Stop();
        ticking = false;
    }

    /// <summary>Steps the scene to where the clock says it should be. A late tick runs a few steps at once; a very late one skips ahead.</summary>
    private void Tick()
    {
        if (columns == 0 || rows == 0) return;
        var due = (int)(clock.Elapsed.TotalMilliseconds / FrameMs);
        if (due <= frame) return;
        if (due - frame > MaxCatchUp) frame = due - MaxCatchUp;
        while (frame < due)
        {
            frame++;
            PixelScene.Step(cells, columns, rows, Scene, frame, random);
        }
        Paint();
        PaintProgress();
    }

    private void Paint()
    {
        for (var i = 0; i < pixels.Length; i++)
        {
            var shade = PixelScene.Shade(cells[i]);
            if (painted[i] == shade) continue;
            painted[i] = shade;
            pixels[i].Brush = shades[shade];
        }
    }

    /// <summary>The bottom row fills from the left as the check goes; the next pixel to fill blinks.</summary>
    private void PaintProgress()
    {
        if (bar.Length == 0) return;
        var lit = (int)Math.Floor(Math.Clamp(Progress, 0, 100) / 100 * bar.Length);
        for (var c = 0; c < bar.Length; c++)
        {
            var shade = c < lit ? PixelScene.Shades.Count - 1 : c == lit && ticking && frame / 4 % 2 == 0 ? 2 : 0;
            if (barPainted[c] == shade) continue;
            barPainted[c] = shade;
            bar[c].Brush = shades[shade];
        }
    }
}
