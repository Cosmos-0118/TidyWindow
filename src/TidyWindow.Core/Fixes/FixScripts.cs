using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// The PowerShell of the fixes: one readable .ps1 file per step, compiled into the app. A script starts with a comment that says what it does,
/// and may name shared helpers from Scripts/lib with a line such as <c>#use say, devices</c>; those are written in, so what runs is one fixed text.
/// </summary>
public static class FixScripts
{
    private const string Prefix = "fixes/scripts/";
    private static readonly Lazy<Dictionary<string, string>> Files = new(ReadAll);

    /// <summary>Every script by its name without the extension, for example "reset-dns/show-the-dns-servers-now" or "lib/say".</summary>
    public static IReadOnlyCollection<string> Names => Files.Value.Keys;

    /// <summary>The complete text a step runs: its opening comment, the helpers it uses, then the script itself.</summary>
    public static string Load(string name)
    {
        var lines = Raw(name).Split('\n').ToList();
        var opening = lines.TakeWhile(x => x.StartsWith('#')).Count();
        var used = new List<string>();
        foreach (var line in lines.Take(opening).Where(IsUse))
            foreach (var library in Libraries(line)) Add(library, used);
        var text = new StringBuilder();
        foreach (var line in lines.Take(opening).Where(x => !IsUse(x))) text.Append(line).Append('\n');
        // Comments that take a whole line are for whoever edits the helper; leaving them out keeps the command short.
        foreach (var library in used) text.AppendJoin('\n', Raw("lib/" + library).Split('\n').Where(x => x.Trim() is { Length: > 0 } line && line[0] != '#')).Append('\n');
        text.AppendJoin('\n', lines.Skip(opening));
        return text.ToString().Trim('\n');
    }

    /// <summary>
    /// The same text as <see cref="Load"/>, taken apart for a person to read: what it does (its opening comment as sentences), the script itself,
    /// and the helpers that are written in before it.
    /// </summary>
    public static (string About, string Code, string Helpers) Parts(string name)
    {
        var lines = Raw(name).Split('\n');
        var opening = lines.TakeWhile(x => x.StartsWith('#')).ToList();
        var about = string.Join(' ', opening.Where(x => !IsUse(x)).Select(x => x.TrimStart('#').Trim()).Where(x => x.Length > 0));
        var head = string.Join('\n', opening.Where(x => !IsUse(x)));
        var code = string.Join('\n', lines.Skip(opening.Count)).Trim('\n');
        var whole = Load(name);
        var helpers = whole[head.Length..^code.Length].Trim('\n');
        return (about, code, helpers);
    }

    /// <summary>A script as it is in its file, before its helpers are written in.</summary>
    public static string Raw(string name) => Files.Value.TryGetValue(name, out var text) ? text : throw new InvalidOperationException($"The fix script “{name}” is missing from the app.");

    // A helper may itself build on another ("#use say"); that one goes first, and each goes in once.
    private static void Add(string library, List<string> used, int depth = 0)
    {
        if (depth > 5) throw new InvalidOperationException($"The fix helper “{library}” uses itself.");
        if (used.Contains(library)) return;
        foreach (var line in Raw("lib/" + library).Split('\n').Where(IsUse))
            foreach (var needed in Libraries(line)) Add(needed, used, depth + 1);
        used.Add(library);
    }

    private static bool IsUse(string line) => line.StartsWith("#use ", StringComparison.Ordinal);
    private static string[] Libraries(string line) => line[5..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static Dictionary<string, string> ReadAll()
    {
        var assembly = typeof(FixScripts).Assembly;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var name = resource.Replace('\\', '/');
            if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(".ps1", StringComparison.Ordinal)) continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!, Encoding.UTF8);
            files[name[Prefix.Length..^4]] = reader.ReadToEnd().Replace("\r\n", "\n").Trim('\n');
        }
        return files;
    }

    /// <summary>
    /// The parts of a script that PowerShell runs: comments and the words of quoted text are left out, but what a double-quoted text runs with
    /// <c>$( )</c> is kept. The guard looks for commands in this, so a dash in a sentence is never taken for one and a command is never missed.
    /// </summary>
    public static string Code(string script)
    {
        var code = new StringBuilder(script.Length);
        var at = 0;
        Read(script, ref at, code, nested: false);
        return code.ToString();
    }

    private static void Read(string text, ref int at, StringBuilder code, bool nested)
    {
        var depth = 0;
        while (at < text.Length)
        {
            var c = text[at];
            if (c == '`' && at + 1 < text.Length) { code.Append(c).Append(text[at + 1]); at += 2; continue; }
            if (c == '\'')
            {
                for (at++; at < text.Length; at++)
                {
                    if (text[at] != '\'') continue;
                    if (at + 1 < text.Length && text[at + 1] == '\'') { at++; continue; }
                    break;
                }
                at++; code.Append("''"); continue;
            }
            if (c == '"')
            {
                at++; code.Append('"');
                while (at < text.Length && text[at] != '"')
                {
                    if (text[at] == '`') { at += 2; continue; }
                    if (text[at] == '$' && at + 1 < text.Length && text[at + 1] == '(') { at += 2; code.Append("$("); Read(text, ref at, code, nested: true); code.Append(')'); continue; }
                    at++;
                }
                at++; code.Append('"'); continue;
            }
            if (c == '<' && at + 1 < text.Length && text[at + 1] == '#')
            {
                var end = text.IndexOf("#>", at + 2, StringComparison.Ordinal);
                at = end < 0 ? text.Length : end + 2; code.Append(' '); continue;
            }
            // A # only starts a comment where a new word could start; inside a word it is part of it.
            if (c == '#' && (at == 0 || char.IsWhiteSpace(text[at - 1]) || text[at - 1] is ';' or '(' or ')' or '{' or '}')) { while (at < text.Length && text[at] != '\n') at++; continue; }
            if (nested && c == '(') depth++;
            if (nested && c == ')' && depth-- == 0) { at++; return; }
            code.Append(c); at++;
        }
    }
}
