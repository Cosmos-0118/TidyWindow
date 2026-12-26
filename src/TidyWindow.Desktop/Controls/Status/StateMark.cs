using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>Which picture a <see cref="StateMark"/> draws.</summary>
public enum StateGlyph { Bolt, Lock, Warning, ShieldCheck, ShieldWarn, Comeback, Wake, Partly, Info }

/// <summary>The colour family of a <see cref="StateMark"/>. Colour only ever backs up the picture, never replaces it.</summary>
public enum StateTone { Good, Warn, Accent, Muted }

/// <summary>
/// A small still mark for a row's or a setting's state, in the same family as <see cref="RunningBolt"/>: a crisp 1.5px outline over
/// a soft tint of the same colour, with solid detail. Every picture is drawn at its real size, one unit to a pixel on an 18 x 18
/// grid, with the outer edges of its straight lines on whole pixels so they stay sharp. It follows the theme and the High Contrast
/// colours. The row that hosts it supplies the tooltip and the automation name.
/// </summary>
public sealed class StateMark : UserControl
{
    internal const double Size = 18;
    internal const string BoltShape = "M10.5,1.75 L3.5,10 H8.25 L7.5,16.25 L14.5,8 H9.75 Z";
    /// <summary>The bolt's upper face, lit a little brighter than the rest.</summary>
    internal const string BoltFacet = "M10.5,1.75 L3.5,10 H8.25 L9.75,8 Z";

    private const string LockBody = "M5.75,7.75 H12.25 A2,2 0 0 1 14.25,9.75 V13.25 A2,2 0 0 1 12.25,15.25 H5.75 A2,2 0 0 1 3.75,13.25 V9.75 A2,2 0 0 1 5.75,7.75 Z";
    private const string Triangle = "M7.7,3 L1.95,13 A1.5,1.5 0 0 0 3.25,15.25 H14.75 A1.5,1.5 0 0 0 16.05,13 L10.3,3 A1.5,1.5 0 0 0 7.7,3 Z";
    private const string Shield = "M9,1.75 C10.8,3.1 12.7,3.75 15.25,3.9 V8.6 C15.25,12.4 12.8,15 9,16.25 C5.2,15 2.75,12.4 2.75,8.6 V3.9 C5.3,3.75 7.2,3.1 9,1.75 Z";
    private const string Disc = "M2.75,9 A6.25,6.25 0 1 0 15.25,9 A6.25,6.25 0 1 0 2.75,9 Z";
    private const string Sun = "M5.75,9 A3.25,3.25 0 1 0 12.25,9 A3.25,3.25 0 1 0 5.75,9 Z";

    /// <summary>One picture: the tinted area, the outline, and the parts filled with the full colour.</summary>
    private static (string Tint, string Line, string Solid) Art(StateGlyph glyph) => glyph switch
    {
        StateGlyph.Lock => (LockBody, LockBody + " M5.75,7.75 V5 A3.25,3.25 0 0 1 12.25,5 V7.75 M9,11.25 V12.75", "M7.8,11 A1.2,1.2 0 1 1 10.2,11 A1.2,1.2 0 1 1 7.8,11 Z"),
        StateGlyph.Warning => (Triangle, Triangle + " M9,6.75 V9.75", "M8.05,12.3 A0.95,0.95 0 1 1 9.95,12.3 A0.95,0.95 0 1 1 8.05,12.3 Z"),
        StateGlyph.ShieldCheck => (Shield, Shield + " M6.25,9 L8.25,11 L11.9,7.1", ""),
        StateGlyph.ShieldWarn => (Shield, Shield + " M9,5.75 V9", "M8.05,11.7 A0.95,0.95 0 1 1 9.95,11.7 A0.95,0.95 0 1 1 8.05,11.7 Z"),
        // A circling arrow: the item came back on by itself.
        StateGlyph.Comeback => (Disc, "M15.25,9 A6.25,6.25 0 1 1 13.1,4.28 L15.25,6.25 M15.25,2.75 V6.25 H11.75", ""),
        StateGlyph.Wake => (Sun, Sun + " M9,1.75 V2.75 M9,15.25 V16.25 M1.75,9 H2.75 M15.25,9 H16.25 M3.87,3.87 L4.6,4.6 M13.4,13.4 L14.13,14.13 M3.87,14.13 L4.6,13.4 M13.4,4.6 L14.13,3.87", ""),
        // Half full: some of it is on.
        StateGlyph.Partly => (Disc, Disc, "M9,5 A4,4 0 0 0 9,13 Z"),
        StateGlyph.Info => (Disc, Disc + " M9,8.75 V12", "M8.05,6.1 A0.95,0.95 0 1 1 9.95,6.1 A0.95,0.95 0 1 1 8.05,6.1 Z"),
        _ => ("", BoltShape, BoltShape)
    };

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(StateGlyph), typeof(StateMark), new PropertyMetadata(StateGlyph.Bolt, (d, _) => ((StateMark)d).Draw()));

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(StateTone), typeof(StateMark), new PropertyMetadata(StateTone.Good, (d, _) => ((StateMark)d).ApplyTheme()));

    public StateGlyph Glyph { get => (StateGlyph)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public StateTone Tone { get => (StateTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    private readonly Path tint = Layer(), line = Layer(), solid = Layer(), facet = Layer();

    public StateMark()
    {
        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
        tint.Opacity = 0.2;
        line.StrokeThickness = 1.5;
        Content = Box(tint, line, solid, facet);
        Draw();

        Loaded += (_, _) => { ThemeEngine.Changed += ThemeChanged; ApplyTheme(); };
        Unloaded += (_, _) => ThemeEngine.Changed -= ThemeChanged;
        ActualThemeChanged += (_, _) => ApplyTheme();
    }

    private void ThemeChanged(AppTheme _) => ApplyTheme();

    private void Draw()
    {
        var art = Art(Glyph);
        tint.Data = Shape(art.Tint);
        line.Data = Shape(art.Line);
        solid.Data = Shape(art.Solid);
        facet.Data = Shape(Glyph == StateGlyph.Bolt ? BoltFacet : "");
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        var theme = ThemeEngine.Effective;
        tint.Fill = line.Stroke = solid.Fill = Ink(Tone switch { StateTone.Warn => theme.WarnIcon, StateTone.Accent => theme.AccentIcon, StateTone.Muted => theme.TextMuted, _ => theme.GoodIcon });
        LightFacet(facet);
    }

    // ---- Shared with the running bolt ----

    /// <summary>One layer of a picture, on the same 18 x 18 grid as the others.</summary>
    internal static Path Layer() => new()
    {
        Width = Size, Height = Size, Stretch = Stretch.None, UseLayoutRounding = true,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
    };

    /// <summary>Stacks layers. The see-through background makes the whole box show the tooltip, not just the thin lines.</summary>
    internal static Grid Box(params UIElement[] layers)
    {
        // Shapes mirror with a right-to-left window; a check mark or a warning sign must not.
        var box = new Grid { Width = Size, Height = Size, Background = new SolidColorBrush(Colors.Transparent), FlowDirection = FlowDirection.LeftToRight };
        foreach (var layer in layers) box.Children.Add(layer);
        return box;
    }

    internal static Geometry? Shape(string data) => data.Length == 0 ? null : (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data);

    internal static Brush Ink(ThemeColor color) => SystemUi.HighContrast
        ? new SolidColorBrush(SystemUi.Color(Windows.UI.ViewManagement.UIColorType.Foreground, Colors.White))
        : BrushCache.Of(color);

    internal static void LightFacet(Path facet)
    {
        facet.Fill = new SolidColorBrush(Colors.White);
        facet.Opacity = SystemUi.HighContrast ? 0 : ThemeEngine.Effective.IsLight ? 0.28 : 0.4;
    }
}
