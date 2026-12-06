using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// How far one test moved, as a bar from a centre line: right is better, left is worse, whichever way the test's numbers run. A shaded band
/// around the centre is the normal wobble, so a bar that stays inside it reads as noise at a glance. Every row shares one scale.
/// </summary>
public sealed class DeltaBar : UserControl
{
    private const double BarHeight = 10;

    public static readonly DependencyProperty PercentProperty = Register(nameof(Percent), typeof(double), 0.0);
    public static readonly DependencyProperty RangeProperty = Register(nameof(Range), typeof(double), 10.0);
    public static readonly DependencyProperty NoiseProperty = Register(nameof(Noise), typeof(double), 0.0);
    public static readonly DependencyProperty KindProperty = Register(nameof(Kind), typeof(ChangeKind), ChangeKind.None);
    public static readonly DependencyProperty GoodBrushProperty = Register(nameof(GoodBrush), typeof(Brush), null);
    public static readonly DependencyProperty BadBrushProperty = Register(nameof(BadBrush), typeof(Brush), null);
    public static readonly DependencyProperty NeutralBrushProperty = Register(nameof(NeutralBrush), typeof(Brush), null);
    public static readonly DependencyProperty TrackBrushProperty = Register(nameof(TrackBrush), typeof(Brush), null);

    /// <summary>Positive is better, negative worse, in percent.</summary>
    public double Percent { get => (double)GetValue(PercentProperty); set => SetValue(PercentProperty, value); }
    /// <summary>The percent that reaches either end, shared by every row so their bars can be compared.</summary>
    public double Range { get => (double)GetValue(RangeProperty); set => SetValue(RangeProperty, value); }
    /// <summary>The percent a change must pass to count; drawn as the band around the centre.</summary>
    public double Noise { get => (double)GetValue(NoiseProperty); set => SetValue(NoiseProperty, value); }
    public ChangeKind Kind { get => (ChangeKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public Brush? GoodBrush { get => (Brush?)GetValue(GoodBrushProperty); set => SetValue(GoodBrushProperty, value); }
    public Brush? BadBrush { get => (Brush?)GetValue(BadBrushProperty); set => SetValue(BadBrushProperty, value); }
    public Brush? NeutralBrush { get => (Brush?)GetValue(NeutralBrushProperty); set => SetValue(NeutralBrushProperty, value); }
    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    private static DependencyProperty Register(string name, Type type, object? fallback) =>
        DependencyProperty.Register(name, type, typeof(DeltaBar), new PropertyMetadata(fallback, (s, _) => ((DeltaBar)s).Place()));

    private readonly Canvas canvas = new() { Height = 18 };
    private readonly Rectangle track = new() { Height = 2 };
    private readonly Rectangle band = new() { Height = 18, RadiusX = 3, RadiusY = 3, Opacity = 0.55 };
    private readonly Rectangle centre = new() { Width = 2, Height = 18 };
    private readonly Rectangle bar = new() { Height = BarHeight, RadiusX = BarHeight / 2, RadiusY = BarHeight / 2 };

    public DeltaBar()
    {
        IsTabStop = false;
        Content = canvas;
        canvas.Children.Add(band);
        canvas.Children.Add(track);
        canvas.Children.Add(bar);
        canvas.Children.Add(centre);
        Canvas.SetTop(track, 8);
        Canvas.SetTop(bar, (18 - BarHeight) / 2);
        SizeChanged += (_, _) => Place();
    }

    private void Place()
    {
        var width = ActualWidth;
        if (width <= 0) return;
        var half = width / 2;
        var scale = Math.Max(Range, 0.1);
        double At(double percent) => Math.Clamp(percent / scale, -1, 1) * half;

        track.Width = width; track.Fill = TrackBrush;
        centre.Fill = NeutralBrush; Canvas.SetLeft(centre, half - 1);

        var noise = Math.Abs(At(Noise));
        band.Width = noise * 2; band.Fill = TrackBrush; Canvas.SetLeft(band, half - noise);

        var end = At(Percent);
        // Even a tiny move shows as a nub, so "no change" still reads as a measured answer rather than a missing one.
        var length = Math.Max(Math.Abs(end), BarHeight);
        bar.Width = length;
        Canvas.SetLeft(bar, end >= 0 ? half : half - length);
        bar.Fill = Kind switch { ChangeKind.Better => GoodBrush, ChangeKind.Worse => BadBrush, _ => NeutralBrush };
        bar.Opacity = Kind == ChangeKind.None ? 0.55 : 1;
    }
}
