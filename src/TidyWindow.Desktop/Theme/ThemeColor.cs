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

    // ---- OKLab / OKLCH (Björn Ottosson's reference matrices): equal steps in L, C and h look equal to the eye, which HSL's do not ----

    private static double ToLinear(byte channel)
    {
        var v = channel / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static double FromLinear(double v) => v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;

    /// <summary>Perceptual lightness (0 to 1) and the green-red (a) and blue-yellow (b) axes of this colour in OKLab. Alpha is ignored.</summary>
    public (double L, double A, double B) ToOklab()
    {
        double r = ToLinear(R), g = ToLinear(G), b = ToLinear(B);
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
                1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
                0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
    }

    /// <summary>The linear-light sRGB channels of an OKLab colour; they fall outside 0..1 when the colour is outside the sRGB gamut.</summary>
    private static (double R, double G, double B) OklabToLinear(double l, double a, double b)
    {
        var l_ = l + 0.3963377774 * a + 0.2158037573 * b;
        var m_ = l - 0.1055613458 * a - 0.0638541728 * b;
        var s_ = l - 0.0894841775 * a - 1.2914855480 * b;
        double lc = l_ * l_ * l_, mc = m_ * m_ * m_, sc = s_ * s_ * s_;
        return (4.0767416621 * lc - 3.3077115913 * mc + 0.2309699292 * sc,
                -1.2684380046 * lc + 2.6097574011 * mc - 0.3413193965 * sc,
                -0.0041960863 * lc - 0.7034186147 * mc + 1.7076147010 * sc);
    }

    private static bool InGamut((double R, double G, double B) rgb) =>
        rgb.R is >= -0.0005 and <= 1.0005 && rgb.G is >= -0.0005 and <= 1.0005 && rgb.B is >= -0.0005 and <= 1.0005;

    /// <summary>The opaque colour at an OKLab position. A position outside the sRGB gamut is clamped channel by channel; <see cref="FromOklch"/> reduces chroma instead, which keeps the hue.</summary>
    public static ThemeColor FromOklab(double l, double a, double b)
    {
        var (r, g, bl) = OklabToLinear(l, a, b);
        static byte Channel(double v) => (byte)Math.Clamp(Math.Round(FromLinear(Math.Clamp(v, 0, 1)) * 255), 0, 255);
        return new(255, Channel(r), Channel(g), Channel(bl));
    }

    /// <summary>Lightness (0 to 1), chroma (0 to about 0.4) and hue in degrees (0 to 360) of this colour in OKLCH. The hue of a grey is 0.</summary>
    public (double L, double C, double H) ToOklch()
    {
        var (l, a, b) = ToOklab();
        var chroma = Math.Sqrt(a * a + b * b);
        if (chroma < 1e-4) return (l, 0, 0);
        var hue = Math.Atan2(b, a) * 180 / Math.PI;
        return (l, chroma, hue < 0 ? hue + 360 : hue);
    }

    /// <summary>
    /// The opaque colour of an OKLCH lightness, chroma and hue (any number of degrees, it wraps). When the chroma is more than sRGB can show at that lightness and hue it is lowered
    /// until it fits, so the hue stays true instead of one channel clipping and tipping the colour toward another hue.
    /// </summary>
    public static ThemeColor FromOklch(double l, double c, double h)
    {
        l = Math.Clamp(l, 0, 1); c = Math.Max(0, c);
        if (l >= 0.99999) return new(255, 255, 255, 255);
        if (l <= 0.00001) return new(255, 0, 0, 0);
        var radians = (h % 360 + 360) % 360 * Math.PI / 180;
        double cos = Math.Cos(radians), sin = Math.Sin(radians);
        if (!InGamut(OklabToLinear(l, c * cos, c * sin)))
        {
            double low = 0, high = c;
            for (var i = 0; i < 24; i++)
            {
                var mid = (low + high) / 2;
                if (InGamut(OklabToLinear(l, mid * cos, mid * sin))) low = mid; else high = mid;
            }
            c = low;
        }
        return FromOklab(l, c * cos, c * sin);
    }

    /// <summary>This colour moved <paramref name="amount"/> (0..1) of the way to <paramref name="other"/> in OKLab: the blend stays clean and never dips through a muddy grey or brown, the way a straight RGB mix does. Alpha mixes linearly.</summary>
    public ThemeColor MixOklab(ThemeColor other, double amount)
    {
        var (l1, a1, b1) = ToOklab();
        var (l2, a2, b2) = other.ToOklab();
        var mixed = FromOklab(l1 + (l2 - l1) * amount, a1 + (a2 - a1) * amount, b1 + (b2 - b1) * amount);
        return mixed with { A = (byte)Math.Clamp(Math.Round(A + (other.A - A) * amount), 0, 255) };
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
