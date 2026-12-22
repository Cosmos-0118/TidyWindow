using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Checks language codes and works out which languages stand in for one that is missing. A code becomes a file and folder name, so
/// <see cref="IsValid"/> accepts only the shape of a BCP-47 tag: letters, digits and hyphens, never a path.
/// </summary>
public static partial class Bcp47Fallback
{
    public const string English = "en";

    [GeneratedRegex(@"\A[A-Za-z]{2,3}(-[A-Za-z]{4})?(-([A-Za-z]{2}|[0-9]{3}))?(-([A-Za-z0-9]{5,8}|[0-9][A-Za-z0-9]{3}))*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    // Windows treats these as devices whatever the extension, so a file called "con.json" cannot exist.
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase) { "con", "prn", "aux", "nul" };

    public static bool IsValid(string? code) => code is { Length: >= 2 and <= 35 } && Tag().IsMatch(code) && !DeviceNames.Contains(code);

    /// <summary>The usual casing: language lower, script Title, region UPPER. An invalid code comes back unchanged.</summary>
    public static string Normalize(string code)
    {
        if (!IsValid(code)) return code;
        var parts = code.Split('-');
        parts[0] = parts[0].ToLowerInvariant();
        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            parts[i] = part.Length switch
            {
                2 => part.ToUpperInvariant(),
                4 when char.IsAsciiLetter(part[0]) && parts[0] != "qps" => char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant(),
                _ => part.ToLowerInvariant()
            };
        }
        return string.Join('-', parts);
    }

    public static string Language(string code)
    {
        var dash = code.IndexOf('-', StringComparison.Ordinal);
        return (dash < 0 ? code : code[..dash]).ToLowerInvariant();
    }

    /// <summary>The codes to try, best first, always ending in English: "pt-BR" gives pt-BR, pt, en.</summary>
    public static IReadOnlyList<string> Chain(string? code)
    {
        var chain = new List<string>();
        void Add(string candidate)
        {
            if (!chain.Contains(candidate, StringComparer.OrdinalIgnoreCase)) chain.Add(candidate);
        }

        if (IsValid(code))
        {
            var normal = Normalize(code!);
            var parts = normal.Split('-');
            if (parts[0] == "zh")
            {
                // Chinese falls back by writing system, not by dropping parts: Traditional readers must not be handed Simplified text.
                var script = parts.Length > 1 && parts[1].Length == 4 ? parts[1] : null;
                var region = parts.Length > 1 && parts[^1].Length == 2 ? parts[^1] : null;
                script ??= region is "TW" or "HK" or "MO" ? "Hant" : region is "CN" or "SG" ? "Hans" : null;
                Add(normal);
                if (script is not null)
                {
                    Add("zh-" + script);
                    Add(script == "Hant" ? "zh-TW" : "zh-CN");
                }
                else Add("zh");
            }
            else
            {
                for (var length = parts.Length; length > 0; length--) Add(string.Join('-', parts, 0, length));
            }
        }
        Add(English);
        return chain;
    }
}
