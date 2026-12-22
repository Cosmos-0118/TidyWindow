using System.Globalization;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// Fills {name} placeholders in one pass. Translations are untrusted input, so this never throws and never reads a value twice:
/// an unknown name, a stray brace or a format specifier stays on screen as written. "{{" and "}}" give a literal brace.
/// </summary>
public static class SafeTemplateFormatter
{
    public static string Format(string template, IReadOnlyList<(string Key, object? Value)> args, IFormatProvider? provider = null)
    {
        if (template.AsSpan().IndexOfAny('{', '}') < 0) return template;
        provider ??= CultureInfo.CurrentCulture;
        var result = new StringBuilder(template.Length + 16);
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c is '{' or '}' && i + 1 < template.Length && template[i + 1] == c) { result.Append(c); i++; continue; }
            if (c == '{' && NameAt(template, i, out var end) && TryFind(args, template.AsSpan(i + 1, end - i - 1), out var value))
            {
                result.Append(Convert.ToString(value, provider));
                i = end;
                continue;
            }
            result.Append(c);
        }
        return result.ToString();
    }

    /// <summary>The placeholder names a template asks for.</summary>
    public static IReadOnlySet<string> Placeholders(string template)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] is '{' or '}' && i + 1 < template.Length && template[i + 1] == template[i]) { i++; continue; }
            if (template[i] != '{' || !NameAt(template, i, out var end)) continue;
            names.Add(template[(i + 1)..end]);
            i = end;
        }
        return names;
    }

    // True when template[open] starts a {name}; end is then the closing brace.
    private static bool NameAt(string template, int open, out int end)
    {
        end = open + 1;
        while (end < template.Length && (char.IsAsciiLetterOrDigit(template[end]) || template[end] == '_')) end++;
        return end < template.Length && end > open + 1 && template[end] == '}';
    }

    private static bool TryFind(IReadOnlyList<(string Key, object? Value)> args, ReadOnlySpan<char> name, out object? value)
    {
        foreach (var (key, candidate) in args)
        {
            if (name.SequenceEqual(key)) { value = candidate; return true; }
        }
        value = null;
        return false;
    }
}
