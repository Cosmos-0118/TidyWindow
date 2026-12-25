using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The dial of a running check: one gradient ring that fills as the check goes, with the test running now in the middle. It moves with a
/// composition animation, so the compositor plays it and the processor is left to the test being measured.
/// </summary>
public sealed partial class LabGauge : UserControl
{
    private const float Side = 320, Middle = Side / 2, Ring = 150, Thickness = 12;

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(nameof(Progress), typeof(double), typeof(LabGauge), new PropertyMetadata(0.0, (s, _) => ((LabGauge)s).PaintProgress(glide: true)));
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(LabGauge), new PropertyMetadata("", (s, _) => ((LabGauge)s).PaintGlyph()));
    public static readonly DependencyProperty ShowNumberProperty = DependencyProperty.Register(nameof(ShowNumber), typeof(bool), typeof(LabGauge), new PropertyMetadata(true, (s, _) => ((LabGauge)s).PaintProgress(glide: false)));

    /// <summary>0 to 100.</summary>
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public bool ShowNumber { get => (bool)GetValue(ShowNumberProperty); set => SetValue(ShowNumberProperty, value); }

    private readonly bool animate = SystemUi.AnimationsEnabled;
    private readonly Compositor compositor;
    private readonly CompositionColorBrush track;
    private readonly CompositionColorGradientStop from, to;
    private readonly CompositionEllipseGeometry arc;

    public LabGauge()
    {
        InitializeComponent();
        compositor = ElementCompositionPreview.GetElementVisual(Art).Compositor;
        track = compositor.CreateColorBrush();
        var sweep = compositor.CreateLinearGradientBrush();
        sweep.StartPoint = Vector2.Zero;
        sweep.EndPoint = Vector2.One;
        from = compositor.CreateColorGradientStop(0, default);
        to = compositor.CreateColorGradientStop(1, default);
        sweep.ColorStops.Add(from);
        sweep.ColorStops.Add(to);

        var rest = Circle(track, out _);
        var ring = Circle(sweep, out arc);
        // The ellipse starts at three o'clock; the ring starts at twelve.
        ring.RotationAngleInDegrees = -90;
        var art = compositor.CreateContainerVisual();
        art.Children.InsertAtTop(rest);
        art.Children.InsertAtTop(ring);
        ElementCompositionPreview.SetElementChildVisual(Art, art);

        Loaded += (_, _) => { ThemeEngine.Changed += ThemeChanged; ApplyTheme(); PaintGlyph(); PaintProgress(glide: false); };
        Unloaded += (_, _) => ThemeEngine.Changed -= ThemeChanged;
        ActualThemeChanged += (_, _) => ApplyTheme();
    }

    private void ThemeChanged(AppTheme _) => ApplyTheme();

    private void ApplyTheme()
    {
        var accent = SystemUi.HighContrast
            ? SystemUi.Color(Windows.UI.ViewManagement.UIColorType.Accent, Microsoft.UI.Colors.Yellow)
            : BrushCache.Of(ThemeEngine.Effective.Accent).Color;
        static byte Toward(byte value) => (byte)(value + (255 - value) * 0.45);
        track.Color = Color.FromArgb(32, accent.R, accent.G, accent.B);
        from.Color = accent;
        to.Color = Color.FromArgb(255, Toward(accent.R), Toward(accent.G), Toward(accent.B));
    }

    private void PaintProgress(bool glide)
    {
        var part = (float)Math.Clamp(Progress / 100, 0, 1);
        Number.Text = $"{Math.Floor(Progress):0}%";
        Number.Visibility = ShowNumber ? Visibility.Visible : Visibility.Collapsed;
        // A fall back to nothing (a new check) is not glided.
        if (!glide || !animate || part == 0)
        {
            arc.StopAnimation("TrimEnd");
            arc.TrimEnd = part;
            return;
        }
        var move = compositor.CreateScalarKeyFrameAnimation();
        move.InsertKeyFrame(1, part, compositor.CreateCubicBezierEasingFunction(new Vector2(0.25f, 0.1f), new Vector2(0.15f, 1)));
        move.Duration = TimeSpan.FromMilliseconds(900);
        arc.StartAnimation("TrimEnd", move);
    }

    private void PaintGlyph()
    {
        Icon.Glyph = Glyph ?? "";
        if (!IsLoaded || !animate) return;
        var visual = ElementCompositionPreview.GetElementVisual(Icon);
        var appear = compositor.CreateScalarKeyFrameAnimation();
        appear.InsertKeyFrame(0, 0);
        appear.InsertKeyFrame(1, 1);
        appear.Duration = TimeSpan.FromMilliseconds(250);
        visual.StartAnimation("Opacity", appear);
    }

    private ShapeVisual Circle(CompositionBrush brush, out CompositionEllipseGeometry geometry)
    {
        geometry = compositor.CreateEllipseGeometry();
        geometry.Center = new Vector2(Middle);
        geometry.Radius = new Vector2(Ring);
        var shape = compositor.CreateSpriteShape(geometry);
        shape.StrokeBrush = brush;
        shape.StrokeThickness = Thickness;
        shape.StrokeStartCap = shape.StrokeEndCap = CompositionStrokeCap.Round;
        var visual = compositor.CreateShapeVisual();
        visual.Size = new Vector2(Side);
        visual.CenterPoint = new Vector3(Middle, Middle, 0);
        visual.Shapes.Add(shape);
        return visual;
    }
}
