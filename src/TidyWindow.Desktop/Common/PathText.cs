namespace TidyWindow.Next.Desktop;

/// <summary>Shortens a Windows path for a list row without losing where it lives: the drive and first folder stay, the middle becomes an ellipsis and the last folders stay.</summary>
internal static class PathText
{
    private const string Ellipsis = "…";

    /// <summary>
    /// The path as it is when it fits, otherwise something like <c>C:\Users\…\CacheData\Data\Dynamic</c>. The drive (or <c>\\server\share</c>) and the first folder are kept,
    /// then as many of the last folders as fit, and never fewer than two when two can be shown. A name too long for even that is cut with an ellipsis instead.
    /// </summary>
    public static string Compact(string? path, int maxLength = 48)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        maxLength = Math.Max(1, maxLength);
        if (path.Length <= maxLength) return path;

        var separator = path.Contains('\\') || !path.Contains('/') ? '\\' : '/';
        var (root, rest) = SplitRoot(path);
        var segments = rest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return Clip(path, maxLength);

        // Keep the first folder next to the root, then the root alone; in each case the longest tail that fits, down to two folders, then one.
        foreach (var floor in new[] { 2, 1 })
            foreach (var keepFirst in new[] { true, false })
            {
                var most = segments.Length - (keepFirst ? 2 : 1);   // at least one folder is left out, or there would be nothing to shorten
                for (var tail = most; tail >= Math.Max(1, Math.Min(floor, most)); tail--)
                {
                    var text = Build(root, keepFirst ? segments[0] : null, segments[^tail..], separator);
                    if (text.Length <= maxLength) return text;
                }
            }

        // Not even the last folder fits beside the root: keep the root and cut the last name.
        var lead = Build(root, null, [], separator);
        var room = maxLength - lead.Length - 1;
        return room >= 4 ? lead + separator + Clip(segments[^1], room) : Clip(path, maxLength);
    }

    private static string Build(string root, string? first, string[] tail, char separator)
    {
        var parts = new List<string>(tail.Length + 3);
        if (root.Length > 0) parts.Add(root);
        if (first is not null) parts.Add(first);
        parts.Add(Ellipsis);
        parts.AddRange(tail);
        return string.Join(separator, parts);
    }

    /// <summary>The drive (<c>C:</c>) or share (<c>\\server\share</c>) and what follows it.</summary>
    private static (string Root, string Remainder) SplitRoot(string path)
    {
        if (path.Length >= 2 && (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)))
        {
            var parts = path[2..].Split(['\\', '/'], 3, StringSplitOptions.RemoveEmptyEntries);
            var share = string.Concat(@"\\", string.Join('\\', parts.Take(2)));
            return (share, parts.Length > 2 ? parts[2] : "");
        }
        if (path.Length >= 2 && path[1] == ':') return (path[..2], path[2..]);
        return ("", path);
    }

    private static string Clip(string text, int maxLength) => maxLength <= 1 ? Ellipsis : text[..(maxLength - 1)] + Ellipsis;
}
