using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// WinGet compares versions as text, so it lists the stable <c>0.1.14</c> as an update for <c>0.1.14-nightly.20261205.5748</c>. Installing it would replace a newer pre-release
/// build with an older release. A pre-release is only offered something whose numbers are higher.
/// </summary>
public static partial class PreReleaseGuard
{
    [GeneratedRegex(@"^v?(\d+(?:\.\d+)*)(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Parts();

    [GeneratedRegex(@"^[-._ ]?(?:alpha|beta|rc|preview|pre|canary|nightly|dev|insiders?|snapshot|edge|next|unstable)(?![a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex Tag();

    /// <summary>
    /// True when <paramref name="installed"/> is a pre-release (<c>-nightly</c>, <c>-beta</c>, <c>-rc</c>…) whose numbers are the same as or higher than the stable
    /// <paramref name="available"/> version, so the "update" would be a downgrade.
    /// </summary>
    public static bool WouldDowngrade(string? installed, string? available)
    {
        if (string.IsNullOrWhiteSpace(installed) || string.IsNullOrWhiteSpace(available)) return false;
        var have = Parts().Match(installed.Trim()); var offered = Parts().Match(available.Trim());
        if (!have.Success || !offered.Success) return false;
        if (!Tag().IsMatch(have.Groups[2].Value) || Tag().IsMatch(offered.Groups[2].Value)) return false;
        return Compare(have.Groups[1].Value, offered.Groups[1].Value) >= 0;
    }

    private static int Compare(string a, string b)
    {
        var x = a.Split('.'); var y = b.Split('.');
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var left = i < x.Length ? Number(x[i]) : 0; var right = i < y.Length ? Number(y[i]) : 0;
            if (left != right) return left.CompareTo(right);
        }
        return 0;
    }

    private static System.Numerics.BigInteger Number(string digits) => System.Numerics.BigInteger.TryParse(digits, out var n) ? n : 0;
}
