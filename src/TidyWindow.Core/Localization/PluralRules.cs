namespace TidyWindow.Next.Core;

public enum PluralCategory { Zero, One, Two, Few, Many, Other }

/// <summary>The CLDR cardinal plural rules for whole numbers. A language that is not listed counts like English.</summary>
public static class PluralRules
{
    public static PluralCategory Category(string code, long count)
    {
        var n = count == long.MinValue ? long.MaxValue : Math.Abs(count);
        var ten = n % 10;
        var hundred = n % 100;
        var parts = code.Split('-');
        switch (parts[0].ToLowerInvariant())
        {
            case "ja" or "zh" or "ko" or "vi" or "th" or "id" or "ms" or "lo" or "my" or "km" or "jv" or "su" or "yo" or "ig" or "wo" or "bo" or "dz":
                return PluralCategory.Other;
            case "fr":
                return n <= 1 ? PluralCategory.One : Million(n);
            case "pt":
                // Brazil counts zero as singular; Portugal does not.
                return n == 1 || (n == 0 && !parts.Skip(1).Contains("pt", StringComparer.OrdinalIgnoreCase)) ? PluralCategory.One : Million(n);
            case "es" or "it" or "ca":
                return n == 1 ? PluralCategory.One : Million(n);
            case "hi" or "bn" or "fa" or "gu" or "kn" or "mr" or "zu" or "am" or "as" or "hy" or "kab":
                return n <= 1 ? PluralCategory.One : PluralCategory.Other;
            case "ru" or "uk" or "be":
                if (ten == 1 && hundred != 11) return PluralCategory.One;
                return ten is >= 2 and <= 4 && hundred is < 12 or > 14 ? PluralCategory.Few : PluralCategory.Many;
            case "sr" or "hr" or "bs" or "sh":
                if (ten == 1 && hundred != 11) return PluralCategory.One;
                return ten is >= 2 and <= 4 && hundred is < 12 or > 14 ? PluralCategory.Few : PluralCategory.Other;
            case "pl":
                if (n == 1) return PluralCategory.One;
                return ten is >= 2 and <= 4 && hundred is < 12 or > 14 ? PluralCategory.Few : PluralCategory.Many;
            case "cs" or "sk":
                return n == 1 ? PluralCategory.One : n is >= 2 and <= 4 ? PluralCategory.Few : PluralCategory.Other;
            case "sl":
                return hundred == 1 ? PluralCategory.One : hundred == 2 ? PluralCategory.Two : hundred is 3 or 4 ? PluralCategory.Few : PluralCategory.Other;
            case "lt":
                if (ten == 1 && hundred is < 11 or > 19) return PluralCategory.One;
                return ten >= 2 && hundred is < 11 or > 19 ? PluralCategory.Few : PluralCategory.Other;
            case "lv":
                if (ten == 0 || hundred is >= 11 and <= 19) return PluralCategory.Zero;
                return ten == 1 ? PluralCategory.One : PluralCategory.Other;
            case "ro" or "mo":
                return n == 1 ? PluralCategory.One : n == 0 || hundred is >= 1 and <= 19 ? PluralCategory.Few : PluralCategory.Other;
            case "ar":
                if (n <= 2) return (PluralCategory)n;
                return hundred is >= 3 and <= 10 ? PluralCategory.Few : hundred >= 11 ? PluralCategory.Many : PluralCategory.Other;
            case "he" or "iw":
                return n == 1 ? PluralCategory.One : n == 2 ? PluralCategory.Two : PluralCategory.Other;
            case "ga":
                return n == 1 ? PluralCategory.One : n == 2 ? PluralCategory.Two : n is >= 3 and <= 6 ? PluralCategory.Few : n is >= 7 and <= 10 ? PluralCategory.Many : PluralCategory.Other;
            case "cy":
                return n switch { 0 => PluralCategory.Zero, 1 => PluralCategory.One, 2 => PluralCategory.Two, 3 => PluralCategory.Few, 6 => PluralCategory.Many, _ => PluralCategory.Other };
            case "mt":
                if (n == 1) return PluralCategory.One;
                if (n == 2) return PluralCategory.Two;
                return n == 0 || hundred is >= 3 and <= 10 ? PluralCategory.Few : hundred is >= 11 and <= 19 ? PluralCategory.Many : PluralCategory.Other;
            case "is" or "mk":
                return ten == 1 && hundred != 11 ? PluralCategory.One : PluralCategory.Other;
            case "fil" or "tl":
                return n is 1 or 2 or 3 || ten is not (4 or 6 or 9) ? PluralCategory.One : PluralCategory.Other;
            default:
                return n == 1 ? PluralCategory.One : PluralCategory.Other;
        }
    }

    private static PluralCategory Million(long n) => n != 0 && n % 1_000_000 == 0 ? PluralCategory.Many : PluralCategory.Other;

    public static string Suffix(PluralCategory category) => category switch
    {
        PluralCategory.Zero => "zero",
        PluralCategory.One => "one",
        PluralCategory.Two => "two",
        PluralCategory.Few => "few",
        PluralCategory.Many => "many",
        _ => "other"
    };
}
