using System.Numerics;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// One way to decide whether a version is newer, shared by every update source. Versions in the wild are dotted numbers (1.0.9271), calendar numbers (20260611), semantic versions
/// with a pre-release tail (2.0.0-beta.3) and plain text; a string compare gets "1.10" and "1.9" wrong and a <see cref="Version"/> parse rejects most of them.
/// Anything that cannot be read as a version compares as "unknown" and is never offered as an update: guessing here would offer downgrades.
/// </summary>
public static partial class PackageVersionComparer
{
    [GeneratedRegex(@"^[vV]?(?<core>\d+(?:[.,_]\d+)*)(?<tail>[-+~ ]?[A-Za-z][0-9A-Za-z.\-+]*)?$")]
    private static partial Regex Shape();

    private sealed record Parsed(BigInteger[] Numbers, string Pre);

    /// <summary>Whether <paramref name="text"/> is a version this comparer can order: a usable number, not "Unknown", not a range, not cut off.</summary>
    public static bool IsComparable(string? text) => TryParse(text, out _);

    private static bool TryParse(string? text, out Parsed parsed)
    {
        parsed = new([], "");
        if (text?.Trim() is not { Length: > 0 and <= 64 } value) return false;
        var match = Shape().Match(value);
        if (!match.Success) return false;
        var numbers = match.Groups["core"].Value.Split('.', ',', '_').Select(BigInteger.Parse).ToList();
        // Trailing zero parts are the same version: 6.7.0.0 is 6.7.
        while (numbers.Count > 1 && numbers[^1].IsZero) numbers.RemoveAt(numbers.Count - 1);
        var tail = match.Groups["tail"].Value.TrimStart('-', '+', '~', ' ');
        // Build metadata after "+" never orders versions.
        var plus = tail.IndexOf('+');
        if (plus >= 0) tail = tail[..plus];
        parsed = new([.. numbers], tail);
        return true;
    }

    /// <summary>
    /// Negative when <paramref name="left"/> is older than <paramref name="right"/>, zero when they are the same, positive when newer.
    /// Returns null when either side cannot be read, so a caller never treats "unknown" as older.
    /// </summary>
    public static int? Compare(string? left, string? right)
    {
        if (!TryParse(left, out var a) || !TryParse(right, out var b)) return null;
        var length = Math.Max(a.Numbers.Length, b.Numbers.Length);
        for (var i = 0; i < length; i++)
        {
            var x = i < a.Numbers.Length ? a.Numbers[i] : BigInteger.Zero;
            var y = i < b.Numbers.Length ? b.Numbers[i] : BigInteger.Zero;
            if (x != y) return x < y ? -1 : 1;
        }
        // Same number: a release is newer than its own pre-release, and two pre-releases order by their identifiers.
        if (a.Pre.Length == 0 && b.Pre.Length == 0) return 0;
        if (a.Pre.Length == 0) return 1;
        if (b.Pre.Length == 0) return -1;
        return ComparePre(a.Pre, b.Pre);
    }

    private static int ComparePre(string left, string right)
    {
        var x = left.Split('.', '-');
        var y = right.Split('.', '-');
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var xn = BigInteger.TryParse(x[i], out var a);
            var yn = BigInteger.TryParse(y[i], out var b);
            var order = xn && yn ? a.CompareTo(b) : xn ? -1 : yn ? 1 : string.Compare(x[i], y[i], StringComparison.OrdinalIgnoreCase);
            if (order != 0) return Math.Sign(order);
        }
        return x.Length.CompareTo(y.Length);
    }

    /// <summary>
    /// True when <paramref name="available"/> is a real step forward from <paramref name="installed"/>. A downgrade, the same version, and anything unreadable are all false,
    /// and so is a stable release offered to a pre-release build of the same or a later number (<see cref="PreReleaseGuard"/>).
    /// </summary>
    public static bool IsNewer(string? installed, string? available)
    {
        if (Compare(installed, available) is not { } order || order >= 0) return false;
        return !PreReleaseGuard.WouldDowngrade(installed ?? "", available ?? "");
    }

    /// <summary>
    /// <see cref="IsNewer"/>, and also in the same kind of numbering. A catalog that lists a calendar version (2026.1) for a program whose installed version is a small number (26.1)
    /// is describing a different scheme, and the "update" would be wrong; so a version of four digits or more is only compared with another such one.
    /// </summary>
    public static bool IsPlausibleUpdate(string? installed, string? available)
    {
        if (!IsNewer(installed, available) || !TryParse(installed, out var a) || !TryParse(available, out var b)) return false;
        return (a.Numbers[0] >= 1000) == (b.Numbers[0] >= 1000);
    }

    /// <summary>The same version, ignoring trailing zero parts and a leading "v".</summary>
    public static bool Same(string? left, string? right) => Compare(left, right) == 0;
}
