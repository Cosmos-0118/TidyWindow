using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The colours of the fix popup, taken from the theme in use: <c>Ink</c> for text and lines, <c>Soft</c> and <c>Edge</c> for an icon's tile and
/// <c>Rail</c> for the line between stages. As a converter it turns a <see cref="FixTone"/> into one of them.
/// </summary>
public sealed class FixTint : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => Of(value is FixTone tone ? tone : FixTone.Quiet, parameter as string ?? "Ink");
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();

    public static Brush Of(FixTone tone, string use)
    {
        var theme = ThemeEngine.Effective;
        var color = Color(theme, tone);
        if (use == "Ink") return BrushCache.Of(AppTheme.Readable(color, theme.IsLight, theme.Elevated));
        if (use == "Name") return BrushCache.Of(AppTheme.Readable(theme.TextMuted.Mix(color, 0.5), theme.IsLight, theme.Elevated));
        // High contrast knows no tints: tiles are outlined instead.
        if (SystemUi.HighContrast) return BrushCache.Of(use == "Soft" ? theme.Canvas : theme.TextPrimary);
        if (tone == FixTone.Quiet) return BrushCache.Of(use == "Soft" ? theme.Panel : theme.Border);
        return BrushCache.Of(theme.Elevated.Mix(color, use switch { "Soft" => 0.16, "Edge" => 0.30, _ => 0.40 }));
    }

    private static ThemeColor Color(AppTheme theme, FixTone tone) => tone switch
    {
        // Several themes use one colour for the accent and for violet or blue, and looking must not look like repairing.
        FixTone.Look => Distance(theme.Violet, theme.Accent) >= Distance(theme.Info, theme.Accent) ? theme.Violet : theme.Info,
        FixTone.Repair => theme.AccentText,
        FixTone.Good => theme.Good,
        FixTone.Strong => theme.Warn,
        FixTone.Bad => theme.Error,
        _ => theme.TextMuted
    };

    private static int Distance(ThemeColor a, ThemeColor b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    internal static Brush Of(FixCode.Part part)
    {
        var theme = ThemeEngine.Effective;
        var color = part switch
        {
            FixCode.Part.Comment or FixCode.Part.Switch => theme.TextMuted,
            FixCode.Part.Text => theme.Good,
            FixCode.Part.Variable => theme.AccentText,
            FixCode.Part.Keyword => Color(theme, FixTone.Look),
            FixCode.Part.Command => theme.Warn,
            _ => theme.TextPrimary
        };
        return BrushCache.Of(AppTheme.Readable(color, theme.IsLight, theme.CodeWell));
    }
}

/// <summary>Shows a line of PowerShell in a text block with its parts coloured.</summary>
public static class FixCodeText
{
    public static readonly DependencyProperty LineProperty = DependencyProperty.RegisterAttached("Line", typeof(string), typeof(FixCodeText), new PropertyMetadata(null, LineChanged));
    public static string? GetLine(DependencyObject element) => (string?)element.GetValue(LineProperty);
    public static void SetLine(DependencyObject element, string? value) => element.SetValue(LineProperty, value);

    private static void LineChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBlock block) return;
        block.Inlines.Clear();
        if (e.NewValue is not string line) return;
        foreach (var (text, kind) in FixCode.Split(line)) block.Inlines.Add(new Run { Text = text, Foreground = FixTint.Of(kind) });
    }
}
