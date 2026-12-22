using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// The "qps-ploc" test language: English with accents, about a third longer, inside brackets. Text that shows up without brackets
/// was never externalized, and text that is cut off has no room for a longer translation. Placeholders are left alone.
/// </summary>
public static class PseudoLocalizer
{
    public const string Code = "qps-ploc";
    public const string EnvironmentVariable = "TIDYWINDOW_PSEUDOLOC";

    private const string Plain = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Accented = "áƀçðéƒĝĥíĵķļɱñóþɋŕšţúṽŵẋýžÁƁÇÐÉƑĜĤÍĴĶĻṀÑÓÞǪŔŠŢÚṼŴẊÝŽ";

    public static bool Requested => Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";

    public static string Transform(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = new StringBuilder(text.Length * 2).Append('[');
        var letters = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '{' or '}')
            {
                if (i + 1 < text.Length && text[i + 1] == c) { result.Append(c).Append(c); i++; continue; }
                var end = c == '{' ? text.IndexOf('}', i + 1) : -1;
                if (end > i) { result.Append(text, i, end - i + 1); i = end; continue; }
            }
            var index = Plain.IndexOf(c, StringComparison.Ordinal);
            if (index < 0) { result.Append(c); continue; }
            result.Append(Accented[index]);
            letters++;
        }
        if (letters >= 3) result.Append(' ').Append('~', letters / 3);
        return result.Append(']').ToString();
    }
}
