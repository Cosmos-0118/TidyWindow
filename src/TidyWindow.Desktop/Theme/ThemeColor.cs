using System.Globalization;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// One colour of a theme. Plain .NET on purpose: this file is also compiled into the tests, so the palettes and their contrast can be checked
/// without WinUI. The window layer turns it into a Windows.UI.Color.
/// </summary>
internal readonly record struct ThemeColor(byte A, byte R, byte G, byte B)
{
    public static ThemeColor FromRgb(int rgb) => new(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>Reads #RGB, #RRGGBB or #AARRGGBB.</summary>
    public static ThemeColor Parse(string hex)
    {
        var digits = hex.TrimStart('#');
        if (digits.Length == 3) digits = string.Concat(digits.Select(c => new string(c, 2)));
        if (!uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) || digits.Length is not (6 or 8))
            throw new FormatException($"'{hex}' is not a colour.");
        return digits.Length == 8
            ? new ThemeColor((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value)
            : FromRgb((int)value);
    }

    public int Rgb => (R << 16) | (G << 8) | B;

    /// <summary>#RRGGBB when opaque, otherwise #AARRGGBB (the order XAML reads).</summary>
    public string Hex => A == 255 ? $"#{R:X2}{G:X2}{B:X2}" : $"#{A:X2}{R:X2}{G:X2}{B:X2}";

    /// <summary>WCAG relative luminance, 0 (black) to 1 (white). Alpha is ignored.</summary>
    public double Luminance
    {
        get
        {
            static double Linear(byte channel)
            {
                var v = channel / 255.0;
                return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(R) + 0.7152 * Linear(G) + 0.0722 * Linear(B);
        }
    }

    /// <summary>WCAG contrast ratio, 1 (identical) to 21 (black on white).</summary>
    public static double Contrast(ThemeColor first, ThemeColor second)
    {
        var a = first.Luminance;
        var b = second.Luminance;
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>This colour moved <paramref name="amount"/> (0..1) of the way to <paramref name="other"/>, alpha included.</summary>
    public ThemeColor Mix(ThemeColor other, double amount)
    {
        static byte Step(byte from, byte to, double t) => (byte)Math.Clamp(Math.Round(from + (to - from) * t), 0, 255);
        return new(Step(A, other.A, amount), Step(R, other.R, amount), Step(G, other.G, amount), Step(B, other.B, amount));
    }

    public ThemeColor WithAlpha(byte alpha) => this with { A = alpha };

    /// <summary>Hue in degrees (0 to 360), saturation and lightness (0 to 1) of this colour.</summary>
    public (double Hue, double Saturation, double Lightness) ToHsl()
    {
        double r = R / 255.0, g = G / 255.0, b = B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), delta = max - min, l = (max + min) / 2;
        if (delta < 1e-9) return (0, 0, l);
        var s = delta / (1 - Math.Abs(2 * l - 1));
        var h = max == r ? ((g - b) / delta) % 6 : max == g ? (b - r) / delta + 2 : (r - g) / delta + 4;
        return (h * 60 < 0 ? h * 60 + 360 : h * 60, Math.Clamp(s, 0, 1), l);
    }

    /// <summary>The opaque colour of a hue in degrees (any number, it wraps), a saturation and a lightness, both 0 to 1.</summary>
    public static ThemeColor FromHsl(double hue, double saturation, double lightness)
    {
        hue = (hue % 360 + 360) % 360;
        saturation = Math.Clamp(saturation, 0, 1); lightness = Math.Clamp(lightness, 0, 1);
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        var m = lightness - chroma / 2;
        var (r, g, b) = (int)(hue / 60) switch { 0 => (chroma, x, 0d), 1 => (x, chroma, 0d), 2 => (0d, chroma, x), 3 => (0d, x, chroma), 4 => (x, 0d, chroma), _ => (chroma, 0d, x) };
        static byte Channel(double v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
        return new(255, Channel(r + m), Channel(g + m), Channel(b + m));
    }

    /// <summary>The distance between two hues in degrees, 0 to 180, going the short way round the wheel.</summary>
    public static double HueDistance(double first, double second)
    {
        var d = Math.Abs(first - second) % 360;
        return d > 180 ? 360 - d : d;
    }

    /// <summary>The solid colour this one gives when it sits over <paramref name="background"/>.</summary>
    public ThemeColor Over(ThemeColor background) => background.Mix(this with { A = 255 }, A / 255.0) with { A = 255 };

    public override string ToString() => Hex;
}
