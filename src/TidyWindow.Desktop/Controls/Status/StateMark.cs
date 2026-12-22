using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>Which pixel picture a <see cref="StateMark"/> draws.</summary>
public enum StateGlyph { Bolt, ShieldCheck, ShieldWarn, Comeback }

/// <summary>The colour family of a <see cref="StateMark"/>. Colour only ever backs up the picture, never replaces it.</summary>
public enum StateTone { Good, Warn, Muted }

/// <summary>
/// A small still pixel-art mark for a setting's state, in the same family as <see cref="RunningBolt"/> and
/// <see cref="KeptOffMark"/>: a handful of whole-pixel rectangles drawn at exactly 2x, so every edge lands on a device
/// pixel and stays sharp. The shield has its check or exclamation cut out of it, so the shape alone says "protected"
/// or "attention" even without colour. It follows the theme and the High Contrast colours. The row that hosts it
/// supplies the tooltip and the automation name.
/// </summary>
public sealed class StateMark : UserControl
{
    // '#' is a filled pixel. Each picture is one small grid; runs of '#' in a row become one rectangle.
    private static readonly string[] Bolt =
    [
        "...####",
        "..####.",
        ".####..",
        "#######",
        "..####.",
        "..###..",
        ".###...",
        ".##....",
        "##....."
    ];

    private static readonly string[] ShieldCheck =
    [
        ".######.",
        "########",
        "######.#",
        "#.###.##",
        "##.#.###",
        ".##.###.",
        ".######.",
        "..####..",
        "...##..."
    ];

    private static readonly string[] ShieldWarn =
    [
        ".######.",
        "########",
        "###..###",
        "###..###",
        "###..###",
        ".######.",
        ".##..##.",
        "..####..",
        "...##..."
    ];

    // A circling arrow: the item came back on by itself.
    private static readonly string[] Comeback =
    [
        "..####.#",
        ".##..###",
        "##..####",
        "##......",
        "##......",
        "##....##",
        "##....##",
        ".##..##.",
        "..####.."
    ];

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(StateGlyph), typeof(StateMark), new PropertyMetadata(StateGlyph.Bolt, (d, _) => ((StateMark)d).Draw()));

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(StateTone), typeof(StateMark), new PropertyMetadata(StateTone.Good, (d, _) => ((StateMark)d).ApplyTheme()));

    public StateGlyph Glyph { get => (StateGlyph)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public StateTone Tone { get => (StateTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    private readonly Path shape = new() { Stretch = Stretch.None, UseLayoutRounding = true };
    private readonly Viewbox box = new();

    public StateMark()
    {
        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
        box.Child = shape;
        Content = box;
        Draw();

        Loaded += (_, _) => { ThemeEngine.Changed += ThemeChanged; ApplyTheme(); };
        Unloaded += (_, _) => ThemeEngine.Changed -= ThemeChanged;
        ActualThemeChanged += (_, _) => ApplyTheme();
    }

    private void ThemeChanged(AppTheme _) => ApplyTheme();

    private void Draw()
    {
        var art = Glyph switch { StateGlyph.ShieldCheck => ShieldCheck, StateGlyph.ShieldWarn => ShieldWarn, StateGlyph.Comeback => Comeback, _ => Bolt };
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        for (var y = 0; y < art.Length; y++)
        {
            var row = art[y];
            for (var x = 0; x < row.Length; x++)
            {
                if (row[x] != '#') continue;
                var start = x;
                while (x + 1 < row.Length && row[x + 1] == '#') x++;
                group.Children.Add(new RectangleGeometry { Rect = new Windows.Foundation.Rect(start, y, x - start + 1, 1) });
            }
        }
        shape.Data = group;

        // 2x the grid keeps every pixel on a whole device pixel at 100% scale. Same height as the running bolt.
        box.Width = art[0].Length * 2;
        box.Height = art.Length * 2;
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        var theme = ThemeEngine.Effective;
        Brush fill = SystemUi.HighContrast
            ? new SolidColorBrush(SystemUi.Color(Windows.UI.ViewManagement.UIColorType.Foreground, Microsoft.UI.Colors.White))
            : BrushCache.Of(Tone switch { StateTone.Warn => theme.Warn, StateTone.Muted => theme.TextMuted, _ => theme.Good });
        shape.Fill = fill;
    }
}
