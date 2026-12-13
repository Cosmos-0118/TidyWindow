using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace TidyWindow.Next.Desktop;

public enum RowGlowTone { Accent, Good, Warn }

/// <summary>
/// Ambient full-row highlight for featured cards and rows in Settings: a subtle left accent bar and ambient wash paired with a slow,
/// GPU-composited light sheen and 1px top hairline gleam that glides across the row and rests calmly between passes.
/// Respects Windows animation and High Contrast settings, and stops cleanly when hidden or unloaded.
/// </summary>
public sealed class LatestRowGlow : UserControl
{
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(RowGlowTone), typeof(LatestRowGlow), new PropertyMetadata(RowGlowTone.Accent, OnToneChanged));

    public RowGlowTone Tone
    {
        get => (RowGlowTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    private static readonly TimeSpan Cycle = TimeSpan.FromMilliseconds(3900);

    private readonly Grid root = new() { IsHitTestVisible = false };
    private readonly Border ambientWash = new() { IsHitTestVisible = false };
    private readonly Border edgeBar = new()
    {
        Width = 2.5,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Stretch,
        Margin = new Thickness(0, 7, 0, 7),
        CornerRadius = new CornerRadius(0, 2, 2, 0),
        IsHitTestVisible = false
    };
    private readonly Grid sweepBand = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Stretch,
        IsHitTestVisible = false,
        Opacity = 0
    };
    private readonly Border sweepBody = new() { IsHitTestVisible = false };
    private readonly Border sweepEdge = new()
    {
        Height = 1,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false
    };

    private Vector3KeyFrameAnimation? sweepAnimation;
    private ScalarKeyFrameAnimation? pulseAnimation;
    private double animatedWidth;
    private long visibilityToken;
    private bool listening;

    public LatestRowGlow()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        sweepBand.Children.Add(sweepBody);
        sweepBand.Children.Add(sweepEdge);
        root.Children.Add(ambientWash);
        root.Children.Add(sweepBand);
        root.Children.Add(edgeBar);
        Content = root;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!listening)
        {
            ThemeEngine.Changed += OnThemeChanged;
            visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
            listening = true;
        }
        Paint();
        UpdateClip();
        SyncAnimation();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (listening)
        {
            ThemeEngine.Changed -= OnThemeChanged;
            if (visibilityToken != 0)
            {
                UnregisterPropertyChangedCallback(VisibilityProperty, visibilityToken);
                visibilityToken = 0;
            }
            listening = false;
        }
        StopAnimation();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateClip();
        if (Math.Abs(e.NewSize.Width - animatedWidth) > 24) SyncAnimation();
    }

    private static void OnToneChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is LatestRowGlow glow && glow.IsLoaded) glow.Paint();
    }

    private void OnThemeChanged(AppTheme _)
    {
        Paint();
        SyncAnimation();
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        UpdateClip();
        SyncAnimation();
    }

    private void UpdateClip()
    {
        if (ActualWidth > 0 && ActualHeight > 0)
            root.Clip = new RectangleGeometry { Rect = new Rect(0, 0, ActualWidth, ActualHeight) };
    }

    private void Paint()
    {
        var theme = ThemeEngine.Effective;
        var accent = ThemeEngine.ToColor(Tone switch
        {
            RowGlowTone.Good => theme.Good,
            RowGlowTone.Warn => theme.Warn,
            _ => theme.Accent
        });
        var light = theme.IsLight;

        edgeBar.Background = new SolidColorBrush(accent);
        if (SystemUi.HighContrast)
        {
            ambientWash.Background = null;
            sweepBody.Background = null;
            sweepEdge.Background = null;
            return;
        }

        // Subtle left-anchored ambient wash so the row still reads as "latest" between passes or with motion off.
        ambientWash.Background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops =
            {
                Stop(WithAlpha(accent, light ? (byte)18 : (byte)24), 0.0),
                Stop(WithAlpha(accent, light ? (byte)7 : (byte)10), 0.34),
                Stop(WithAlpha(accent, 0), 0.72)
            }
        };

        // Silky angled light sheen that glides across the row.
        sweepBody.Background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.2),
            EndPoint = new Point(1, 0.8),
            GradientStops =
            {
                Stop(WithAlpha(accent, 0), 0.0),
                Stop(WithAlpha(accent, light ? (byte)12 : (byte)16), 0.28),
                Stop(WithAlpha(accent, light ? (byte)28 : (byte)38), 0.50),
                Stop(WithAlpha(accent, light ? (byte)12 : (byte)16), 0.72),
                Stop(WithAlpha(accent, 0), 1.0)
            }
        };

        // Crisp 1px specular gleam riding the top hairline in sync with the body sheen.
        sweepEdge.Background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops =
            {
                Stop(WithAlpha(accent, 0), 0.0),
                Stop(WithAlpha(accent, light ? (byte)110 : (byte)155), 0.50),
                Stop(WithAlpha(accent, 0), 1.0)
            }
        };
    }

    private void SyncAnimation()
    {
        StopAnimation();

        if (!IsLoaded || Visibility != Visibility.Visible || ActualWidth <= 0 || SystemUi.HighContrast || !SystemUi.AnimationsEnabled)
        {
            edgeBar.Opacity = 0.85;
            sweepBand.Opacity = 0;
            return;
        }

        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        if (compositor is null)
        {
            edgeBar.Opacity = 0.85;
            sweepBand.Opacity = 0;
            return;
        }

        var width = ActualWidth;
        var bandWidth = Math.Clamp(width * 0.30, 180, 360);
        sweepBand.Width = bandWidth;
        sweepBand.Opacity = 1;
        animatedWidth = width;

        var startX = (float)-bandWidth;
        var endX = (float)(width + bandWidth);
        var glideEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.35f, 0f), new Vector2(0.25f, 1f));
        var softEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(0.2f, 1f));

        // 1.65s silky glide left-to-right, followed by ~2.25s calm rest.
        var sweep = compositor.CreateVector3KeyFrameAnimation();
        sweep.Target = "Translation";
        sweep.Duration = Cycle;
        sweep.IterationBehavior = AnimationIterationBehavior.Forever;
        sweep.InsertKeyFrame(0f, new Vector3(startX, 0, 0));
        sweep.InsertKeyFrame(0.42f, new Vector3(endX, 0, 0), glideEase);
        sweep.InsertKeyFrame(1f, new Vector3(endX, 0, 0));

        // The left accent bar wakes gently as each pass launches, then settles back to a quiet glow.
        var pulse = compositor.CreateScalarKeyFrameAnimation();
        pulse.Target = "Opacity";
        pulse.Duration = Cycle;
        pulse.IterationBehavior = AnimationIterationBehavior.Forever;
        pulse.InsertKeyFrame(0f, 0.55f);
        pulse.InsertKeyFrame(0.12f, 1f, softEase);
        pulse.InsertKeyFrame(0.48f, 0.55f, softEase);
        pulse.InsertKeyFrame(1f, 0.55f);

        sweepAnimation = sweep;
        pulseAnimation = pulse;
        try
        {
            sweepBand.StartAnimation(sweep);
            edgeBar.StartAnimation(pulse);
        }
        catch { }
    }

    private void StopAnimation()
    {
        if (sweepAnimation is not null)
        {
            try { sweepBand.StopAnimation(sweepAnimation); } catch { }
            sweepAnimation = null;
        }
        if (pulseAnimation is not null)
        {
            try { edgeBar.StopAnimation(pulseAnimation); } catch { }
            pulseAnimation = null;
        }
        sweepBand.Opacity = 0;
        sweepBand.Translation = Vector3.Zero;
        edgeBar.Opacity = 0.85;
        animatedWidth = 0;
    }

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
    private static GradientStop Stop(Color color, double offset) => new() { Color = color, Offset = offset };
}
