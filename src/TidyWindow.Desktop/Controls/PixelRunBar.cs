using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A compact, crisp pixel-matrix activity animation for running or queued fixes.
/// Runs only while active and visible, respects the OS animation setting, and follows the active theme.
/// </summary>
public sealed class PixelRunBar : UserControl
{
    private const int Columns = 14;
    private const int Rows = 3;
    private const double PixelSize = 3;
    private const double Gap = 2;

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(PixelRunBar),
        new PropertyMetadata(false, (sender, _) => ((PixelRunBar)sender).Sync()));

    public static readonly DependencyProperty IsQueuedProperty = DependencyProperty.Register(
        nameof(IsQueued), typeof(bool), typeof(PixelRunBar),
        new PropertyMetadata(false, (sender, _) => ((PixelRunBar)sender).QueuedChanged()));

    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public bool IsQueued { get => (bool)GetValue(IsQueuedProperty); set => SetValue(IsQueuedProperty, value); }

    private readonly Rectangle[,] pixels = new Rectangle[Rows, Columns];
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private readonly DispatcherQueueTimer? timer;
    private int frame;
    private bool ticking;

    public PixelRunBar()
    {
        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;

        var width = Columns * PixelSize + (Columns - 1) * Gap;
        var height = Rows * PixelSize + (Rows - 1) * Gap;
        var canvas = new Canvas { Width = width, Height = height };

        for (var r = 0; r < Rows; r++)
        {
            for (var c = 0; c < Columns; c++)
            {
                var rect = new Rectangle { Width = PixelSize, Height = PixelSize, Opacity = 0.12 };
                Canvas.SetLeft(rect, c * (PixelSize + Gap));
                Canvas.SetTop(rect, r * (PixelSize + Gap));
                canvas.Children.Add(rect);
                pixels[r, c] = rect;
            }
        }

        Content = canvas;
        ApplyTheme();

        if (DispatcherQueue is { } queue)
        {
            timer = queue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(75);
            timer.Tick += (_, _) => { frame++; Render(); };
        }

        Loaded += (_, _) => { ThemeEngine.Changed += ThemeChanged; ApplyTheme(); Sync(); };
        Unloaded += (_, _) => { ThemeEngine.Changed -= ThemeChanged; Stop(); };
        ActualThemeChanged += (_, _) => ApplyTheme();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Sync());
    }

    private void ThemeChanged(AppTheme _) => ApplyTheme();

    private void ApplyTheme()
    {
        Brush fill = SystemUi.HighContrast
            ? new SolidColorBrush(SystemUi.Color(Windows.UI.ViewManagement.UIColorType.Accent, Microsoft.UI.Colors.Yellow))
            : BrushCache.Of(ThemeEngine.Effective.Accent);
        for (var r = 0; r < Rows; r++)
            for (var c = 0; c < Columns; c++)
                pixels[r, c].Fill = fill;
    }

    private void QueuedChanged()
    {
        if (timer is not null)
            timer.Interval = TimeSpan.FromMilliseconds(IsQueued ? 160 : 75);
        Render();
    }

    private void Sync()
    {
        if (IsActive && IsLoaded && Visibility == Visibility.Visible) Start();
        else Stop();
    }

    private void Start()
    {
        Render();
        if (!animate || ticking || timer is null) return;
        timer.Interval = TimeSpan.FromMilliseconds(IsQueued ? 160 : 75);
        timer.Start();
        ticking = true;
    }

    private void Stop()
    {
        if (!ticking) return;
        timer?.Stop();
        ticking = false;
    }

    private void Render()
    {
        if (!animate)
        {
            // Still frame when OS animations are disabled: a calm lit center cluster.
            for (var r = 0; r < Rows; r++)
                for (var c = 0; c < Columns; c++)
                    pixels[r, c].Opacity = c is >= 5 and <= 8 ? (r == 1 ? 0.85 : 0.45) : 0.12;
            return;
        }

        if (IsQueued)
        {
            // Slow gentle pixel pulse across the center row while waiting in queue.
            var head = frame % Columns;
            for (var r = 0; r < Rows; r++)
            {
                for (var c = 0; c < Columns; c++)
                {
                    if (r != 1) { pixels[r, c].Opacity = 0.08; continue; }
                    var dist = (head - c + Columns) % Columns;
                    pixels[r, c].Opacity = dist switch { 0 => 0.65, 1 => 0.38, 2 => 0.20, _ => 0.10 };
                }
            }
            return;
        }

        // Crisp ping-pong pixel wave with subtle diagonal stagger across the 3x14 matrix.
        var span = (Columns - 1) * 2;
        var pos = frame % span;
        var wave = pos < Columns ? pos : span - pos;

        for (var r = 0; r < Rows; r++)
        {
            // Slight 1-pixel diagonal lag per row gives a clean, lively pixelated shimmer.
            var rowCenter = wave + (r - 1) * 0.7;
            for (var c = 0; c < Columns; c++)
            {
                var d = Math.Abs(c - rowCenter);
                var op = d < 0.8 ? 1.0
                    : d < 1.8 ? 0.68
                    : d < 2.8 ? 0.36
                    : d < 3.8 ? 0.18
                    : 0.10;
                // Subtle center-row emphasis keeps the silhouette sleek.
                if (r != 1 && op < 0.9) op *= 0.78;
                pixels[r, c].Opacity = op;
            }
        }
    }
}
