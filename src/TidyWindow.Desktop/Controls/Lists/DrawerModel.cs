namespace TidyWindow.Next.Desktop;

/// <summary>The colour of a line's icon. The words always say the same thing, so nothing rests on colour alone.</summary>
public enum DrawerTone { Muted, Good, Warn, Bad }

/// <summary>
/// One line of an opened row: an icon and a sentence, shown in full, with a shorter version behind "Short description". A <c>**lead**</c> at the start of either is shown bold.
/// </summary>
/// <param name="Icon">A name from <c>FixIconPaths</c> or <c>StorageIconPaths</c>.</param>
/// <param name="Text">The short version. Empty for a line that only the full description has.</param>
/// <param name="Full">The full version. Null when it is the same as the short one; empty for a line the full description leaves out.</param>
/// <param name="Left">How much of its time is left, from 1 to 0. Draws a countdown ring instead of the icon.</param>
/// <param name="Code">What follows the lead is a script or a command, set in the code font.</param>
public sealed record DrawerLine(string Icon, DrawerTone Tone, string Text, string? Full = null, bool Code = false, double? Left = null)
{
    /// <summary>The line about something that is kept for a while: a ring that empties as the time runs out, and turns amber for the last three days.</summary>
    public static DrawerLine Countdown(string text, DateTimeOffset from, DateTimeOffset until, DateTimeOffset now) =>
        new("Clock", until - now <= TimeSpan.FromDays(3) ? DrawerTone.Warn : DrawerTone.Muted, text, Left: until > from ? Math.Clamp((until - now) / (until - from), 0, 1) : 0);

    public bool HasMore => Full is not null && Full != Text;
    public string Shown(bool full) => full ? Full ?? Text : Text;

    /// <summary>Takes the bold lead off the front. A sentence without one comes back whole as the rest.</summary>
    public static (string Lead, string Tail) Split(string text)
    {
        const string mark = "**";
        if (!text.StartsWith(mark, StringComparison.Ordinal)) return ("", text);
        var end = text.IndexOf(mark, mark.Length, StringComparison.Ordinal);
        return end < 0 ? ("", text) : (text[mark.Length..end], text[(end + mark.Length)..]);
    }
}

/// <summary>
/// One thing an opened row is made of: a service, a setting, a package, a file. The name and its state are always there; where it lives shows while the pointer or the keyboard is on it.
/// </summary>
/// <param name="Kind">What it is, in a word, beside the name.</param>
/// <param name="Where">The folder, key or process behind the name.</param>
/// <param name="State">What stands at the right: "Running", "Off", a size, or the value a setting has or gets.</param>
/// <param name="Before">The value a setting has now, when <paramref name="State"/> is the one it would get.</param>
/// <param name="Good">Paints the state green, for something that is running.</param>
/// <param name="Copy">What the copy button takes. Empty for no button.</param>
public sealed record DrawerPart(string Icon, string Name, string Kind = "", string Where = "", string State = "", string Before = "", bool Good = false, string Copy = "", DrawerTone Tone = DrawerTone.Muted)
{
    public string AutomationName => string.Join(", ", new[] { Name, Kind, Where, Before.Length > 0 ? $"{Before} → {State}" : State }.Where(x => x.Length > 0));

    /// <summary>A path or registry key as its last name and the place that holds it.</summary>
    /// <param name="parent">Keeps the name of the holder too ("Compatibility Assistant\Store"), for keys whose own name says little.</param>
    public static (string Name, string Where) SplitPath(string path, bool parent = false)
    {
        var trimmed = path.TrimEnd('\\');
        var at = trimmed.LastIndexOf('\\');
        if (parent && at > 0 && trimmed.LastIndexOf('\\', at - 1) is > 0 and var above) at = above;
        return at < 0 || at == trimmed.Length - 1 ? (path, "") : (trimmed[(at + 1)..], trimmed[..(at + 1)]);
    }
}
