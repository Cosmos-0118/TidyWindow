using System.Net;
using System.Text;

namespace TidyWindow.Next.Desktop;

/// <summary>The kind of GitHub alert (<c>&gt; [!NOTE]</c>) a block quote is, or <see cref="None"/> for an ordinary quote.</summary>
public enum CalloutKind { None, Note, Tip, Important, Warning, Caution }

public abstract record MarkdownInline;
public sealed record TextInline(string Text) : MarkdownInline;
public sealed record BoldInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;
public sealed record ItalicInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;
public sealed record BoldItalicInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;
public sealed record StrikeInline(IReadOnlyList<MarkdownInline> Children) : MarkdownInline;
public sealed record CodeInline(string Code) : MarkdownInline;
/// <summary>A link whose address is always an absolute http or https one; anything else is kept as plain text.</summary>
public sealed record LinkInline(string Label, string Url) : MarkdownInline;
public sealed record LineBreakInline : MarkdownInline;

public abstract record MarkdownBlock;
public sealed record HeadingBlock(int Level, IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;
public sealed record ParagraphBlock(IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;
/// <param name="IndentLevel">0 for a top-level item, 1 for one nested inside it, and so on.</param>
/// <param name="Number">The number an ordered item was written with; null for a bullet.</param>
/// <param name="Checked">For a GitHub task item (<c>- [x]</c>, <c>- [ ]</c>), whether it is ticked; null for an ordinary item.</param>
public sealed record MarkdownListItem(int IndentLevel, int? Number, bool? Checked, IReadOnlyList<MarkdownInline> Inlines);
public sealed record ListBlock(bool Ordered, IReadOnlyList<MarkdownListItem> Items) : MarkdownBlock;
public sealed record CodeBlock(string Language, string Code) : MarkdownBlock;
public sealed record QuoteBlock(CalloutKind Callout, IReadOnlyList<MarkdownInline> Inlines) : MarkdownBlock;
public sealed record RuleBlock : MarkdownBlock;
public sealed record TableBlock(IReadOnlyList<IReadOnlyList<MarkdownInline>> Headers, IReadOnlyList<IReadOnlyList<IReadOnlyList<MarkdownInline>>> Rows) : MarkdownBlock;

/// <summary>
/// GitHub-flavoured Markdown, as release notes use it, parsed into plain blocks and inlines with no UI types. Every step moves forward through the text
/// (no regular expressions, no backtracking), and anything unclosed or malformed simply stays as the text it was written as, so a broken release body
/// can neither hang nor throw. Input longer than <see cref="MaxLength"/> is cut there.
/// </summary>
public sealed class MarkdownDocument
{
    public const int MaxLength = 100_000;

    public static MarkdownDocument Empty { get; } = new([]);

    private MarkdownDocument(IReadOnlyList<MarkdownBlock> blocks) => Blocks = blocks;

    public IReadOnlyList<MarkdownBlock> Blocks { get; }
    public bool IsEmpty => Blocks.Count == 0;

    public static MarkdownDocument Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return Empty;
        var text = markdown.Length > MaxLength ? markdown[..MaxLength] : markdown;
        text = StripComments(text);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++) lines[i] = ExpandLeadingTabs(lines[i]);
        var blocks = BlockParser.Parse(lines);
        return blocks.Count == 0 ? Empty : new MarkdownDocument(blocks);
    }

    /// <summary>The text of some inlines with no formatting, as a link's label or a tooltip would show it.</summary>
    public static string PlainText(IEnumerable<MarkdownInline> inlines)
    {
        var builder = new StringBuilder();
        AppendPlain(builder, inlines);
        return builder.ToString();
    }

    private static void AppendPlain(StringBuilder builder, IEnumerable<MarkdownInline> inlines)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextInline text: builder.Append(text.Text); break;
                case CodeInline code: builder.Append(code.Code); break;
                case LinkInline link: builder.Append(link.Label); break;
                case LineBreakInline: builder.Append(' '); break;
                case BoldInline bold: AppendPlain(builder, bold.Children); break;
                case ItalicInline italic: AppendPlain(builder, italic.Children); break;
                case BoldItalicInline both: AppendPlain(builder, both.Children); break;
                case StrikeInline strike: AppendPlain(builder, strike.Children); break;
            }
        }
    }

    /// <summary>Removes <c>&lt;!-- ... --&gt;</c> comments, which GitHub hides and release templates are full of.</summary>
    private static string StripComments(string text)
    {
        var first = text.IndexOf("<!--", StringComparison.Ordinal);
        if (first < 0) return text;
        var builder = new StringBuilder(text.Length);
        var position = 0;
        while (first >= 0)
        {
            builder.Append(text, position, first - position);
            var end = text.IndexOf("-->", first + 4, StringComparison.Ordinal);
            if (end < 0) { position = text.Length; break; }
            position = end + 3;
            first = text.IndexOf("<!--", position, StringComparison.Ordinal);
        }
        if (position < text.Length) builder.Append(text, position, text.Length - position);
        return builder.ToString();
    }

    private static string ExpandLeadingTabs(string line)
    {
        if (line.Length == 0 || line[0] != '\t' && !line.Contains('\t')) return line;
        var count = 0;
        while (count < line.Length && (line[count] == '\t' || line[count] == ' ')) count++;
        if (!line.AsSpan(0, count).Contains('\t')) return line;
        var builder = new StringBuilder(line.Length + 8);
        for (var i = 0; i < count; i++) builder.Append(line[i] == '\t' ? "    " : " ");
        builder.Append(line, count, line.Length - count);
        return builder.ToString();
    }

    // ---- blocks ----

    private static class BlockParser
    {
        private readonly record struct Marker(int Indent, bool Ordered, int Number, string Text);

        public static List<MarkdownBlock> Parse(string[] lines)
        {
            var blocks = new List<MarkdownBlock>();
            var i = 0;
            while (i < lines.Length)
            {
                var line = lines[i];
                if (IsBlank(line)) { i++; continue; }
                if (TryFence(lines, ref i, blocks)) continue;
                if (TryHeading(line, out var level, out var headingText))
                {
                    blocks.Add(new HeadingBlock(level, InlineParser.Parse(headingText)));
                    i++;
                    continue;
                }
                if (IsRule(line)) { blocks.Add(new RuleBlock()); i++; continue; }
                if (IsTableStart(lines, i)) { blocks.Add(ParseTable(lines, ref i)); continue; }
                if (IsQuote(line)) { blocks.Add(ParseQuote(lines, ref i)); continue; }
                if (TryMarker(line, out _)) { var list = ParseList(lines, ref i); if (list is not null) blocks.Add(list); continue; }
                blocks.Add(ParseParagraph(lines, ref i));
            }
            return blocks;
        }

        private static bool IsBlank(string line) => string.IsNullOrWhiteSpace(line);

        private static int IndentOf(string line)
        {
            var count = 0;
            while (count < line.Length && line[count] == ' ') count++;
            return count;
        }

        // ---- code fences ----

        private static bool TryFenceOpen(string line, out char fence, out int length, out string info, out int indent)
        {
            fence = '\0'; length = 0; info = ""; indent = IndentOf(line);
            if (indent >= line.Length) return false;
            var c = line[indent];
            if (c != '`' && c != '~') return false;
            var run = 0;
            while (indent + run < line.Length && line[indent + run] == c) run++;
            if (run < 3) return false;
            var rest = line[(indent + run)..].Trim();
            // ```code``` on one line is an inline span, not a fence.
            if (c == '`' && rest.Contains('`')) return false;
            fence = c; length = run; info = rest;
            return true;
        }

        private static bool TryFence(string[] lines, ref int i, List<MarkdownBlock> blocks)
        {
            if (!TryFenceOpen(lines[i], out var fence, out var length, out var info, out var indent)) return false;
            var language = info.Length == 0 ? "" : info.Split([' ', '\t', '{'], 2)[0];
            var code = new List<string>();
            var j = i + 1;
            for (; j < lines.Length; j++)
            {
                var candidate = lines[j].TrimStart(' ');
                var run = 0;
                while (run < candidate.Length && candidate[run] == fence) run++;
                if (run >= length && candidate[run..].Trim().Length == 0) { j++; break; }
                var strip = Math.Min(indent, IndentOf(lines[j]));
                code.Add(lines[j][strip..]);
            }
            blocks.Add(new CodeBlock(language, string.Join('\n', code)));
            i = j;
            return true;
        }

        // ---- headings and rules ----

        private static bool TryHeading(string line, out int level, out string text)
        {
            level = 0; text = "";
            var indent = IndentOf(line);
            if (indent > 3 || indent >= line.Length || line[indent] != '#') return false;
            var run = 0;
            while (indent + run < line.Length && line[indent + run] == '#') run++;
            if (run > 6) return false;
            var after = indent + run;
            if (after < line.Length && line[after] != ' ' && line[after] != '\t') return false;
            var body = line[after..].Trim();
            // A closing run of # is decoration, when it is set apart from the text.
            var end = body.Length;
            while (end > 0 && body[end - 1] == '#') end--;
            if (end == 0) body = "";
            else if (end < body.Length && (body[end - 1] == ' ' || body[end - 1] == '\t')) body = body[..end].TrimEnd();
            level = run; text = body;
            return true;
        }

        private static bool IsRule(string line)
        {
            var mark = '\0';
            var count = 0;
            foreach (var c in line)
            {
                if (c == ' ' || c == '\t') continue;
                if (c != '-' && c != '*' && c != '_') return false;
                if (mark == '\0') mark = c; else if (c != mark) return false;
                count++;
            }
            return count >= 3;
        }

        // ---- tables ----

        private static bool IsTableStart(string[] lines, int i)
        {
            if (i + 1 >= lines.Length || !lines[i].Contains('|')) return false;
            var separator = SplitCells(lines[i + 1]);
            if (separator.Count == 0 || !separator.TrueForAll(IsSeparatorCell)) return false;
            return SplitCells(lines[i]).Count == separator.Count;
        }

        private static bool IsSeparatorCell(string cell)
        {
            var span = cell.AsSpan().Trim();
            if (span.Length > 0 && span[0] == ':') span = span[1..];
            if (span.Length > 0 && span[^1] == ':') span = span[..^1];
            if (span.Length == 0) return false;
            foreach (var c in span) if (c != '-') return false;
            return true;
        }

        private static List<string> SplitCells(string line)
        {
            var text = line.Trim();
            if (text.Length == 0) return [];
            if (text[0] == '|') text = text[1..];
            if (text.Length > 0 && text[^1] == '|' && (text.Length < 2 || text[^2] != '\\')) text = text[..^1];
            var cells = new List<string>();
            var cell = new StringBuilder();
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == '|') { cell.Append('|'); i++; }
                else if (text[i] == '|') { cells.Add(cell.ToString().Trim()); cell.Clear(); }
                else cell.Append(text[i]);
            }
            cells.Add(cell.ToString().Trim());
            return cells;
        }

        private static TableBlock ParseTable(string[] lines, ref int i)
        {
            var headers = SplitCells(lines[i]);
            var columns = headers.Count;
            var rows = new List<IReadOnlyList<IReadOnlyList<MarkdownInline>>>();
            var j = i + 2;
            while (j < lines.Length && !IsBlank(lines[j]) && lines[j].Contains('|') && !TryFenceOpen(lines[j], out _, out _, out _, out _) && !TryHeading(lines[j], out _, out _))
            {
                var cells = SplitCells(lines[j]);
                var row = new List<IReadOnlyList<MarkdownInline>>(columns);
                for (var column = 0; column < columns; column++) row.Add(InlineParser.Parse(column < cells.Count ? cells[column] : ""));
                rows.Add(row);
                j++;
            }
            i = j;
            return new TableBlock(headers.Select(InlineParser.Parse).ToList(), rows);
        }

        // ---- quotes and callouts ----

        private static bool IsQuote(string line)
        {
            var indent = IndentOf(line);
            return indent <= 3 && indent < line.Length && line[indent] == '>';
        }

        private static QuoteBlock ParseQuote(string[] lines, ref int i)
        {
            var quoted = new List<string>();
            while (i < lines.Length && IsQuote(lines[i]))
            {
                var line = lines[i].TrimStart(' ')[1..];
                if (line.StartsWith(' ')) line = line[1..];
                quoted.Add(line);
                i++;
            }
            var callout = CalloutKind.None;
            if (quoted.Count > 0 && TryCallout(quoted[0], out var kind)) { callout = kind; quoted.RemoveAt(0); }
            var text = new StringBuilder();
            var hard = false;
            foreach (var raw in quoted)
            {
                if (IsBlank(raw))
                {
                    if (text.Length > 0 && text[^1] != '\n') text.Append("\n\n");
                    hard = false;
                    continue;
                }
                var line = raw.Trim();
                if (TryMarker(raw, out var marker))
                {
                    if (text.Length > 0 && text[^1] != '\n') text.Append('\n');
                    line = (marker.Ordered ? marker.Number + ". " : "• ") + marker.Text;
                    hard = false;
                }
                else
                {
                    if (text.Length > 0 && text[^1] != '\n') text.Append(hard ? '\n' : ' ');
                    hard = false;
                }
                AppendLine(text, line, raw, ref hard);
            }
            return new QuoteBlock(callout, InlineParser.Parse(text.ToString().Trim('\n', ' ')));
        }

        private static bool TryCallout(string line, out CalloutKind kind)
        {
            kind = CalloutKind.None;
            var text = line.Trim();
            if (text.Length < 5 || !text.StartsWith("[!", StringComparison.Ordinal) || text[^1] != ']') return false;
            var name = text[2..^1];
            kind = name.ToUpperInvariant() switch
            {
                "NOTE" => CalloutKind.Note,
                "TIP" => CalloutKind.Tip,
                "IMPORTANT" => CalloutKind.Important,
                "WARNING" => CalloutKind.Warning,
                "CAUTION" => CalloutKind.Caution,
                _ => CalloutKind.None
            };
            return kind != CalloutKind.None;
        }

        // ---- paragraphs ----

        private static bool StartsNonListBlock(string[] lines, int i)
        {
            var line = lines[i];
            return TryFenceOpen(line, out _, out _, out _, out _) || TryHeading(line, out _, out _) || IsRule(line) || IsQuote(line) || IsTableStart(lines, i);
        }

        private static ParagraphBlock ParseParagraph(string[] lines, ref int i)
        {
            var text = new StringBuilder();
            var hard = false;
            var first = true;
            while (i < lines.Length)
            {
                var raw = lines[i];
                if (IsBlank(raw)) break;
                if (!first && (StartsNonListBlock(lines, i) || StartsList(raw))) break;
                if (!first) text.Append(hard ? '\n' : ' ');
                hard = false;
                AppendLine(text, raw.Trim(), raw, ref hard);
                first = false;
                i++;
            }
            return new ParagraphBlock(InlineParser.Parse(text.ToString()));
        }

        // A list may interrupt a paragraph: any bullet, or an ordered list that starts at 1.
        private static bool StartsList(string line) => TryMarker(line, out var marker) && (!marker.Ordered || marker.Number == 1) && marker.Text.Length > 0;

        /// <summary>Adds a line's text, without a trailing backslash, and remembers whether it ends with a hard line break (two spaces or a backslash).</summary>
        private static void AppendLine(StringBuilder text, string trimmed, string raw, ref bool hard)
        {
            hard = raw.EndsWith("  ", StringComparison.Ordinal) && raw.Trim().Length > 0 || trimmed.Length > 1 && trimmed.EndsWith('\\') && !trimmed.EndsWith("\\\\", StringComparison.Ordinal);
            text.Append(hard && trimmed.EndsWith('\\') ? trimmed[..^1] : trimmed);
        }

        // ---- lists ----

        private static bool TryMarker(string line, out Marker marker)
        {
            marker = default;
            var indent = IndentOf(line);
            if (indent >= line.Length) return false;
            var c = line[indent];
            if (c is '-' or '*' or '+')
            {
                var next = indent + 1;
                if (next < line.Length && line[next] != ' ') return false;
                marker = new Marker(indent, false, 0, Rest(line, next));
                return true;
            }
            if (!char.IsAsciiDigit(c)) return false;
            var end = indent;
            while (end < line.Length && char.IsAsciiDigit(line[end])) end++;
            if (end - indent > 9 || end >= line.Length || line[end] is not ('.' or ')')) return false;
            var after = end + 1;
            if (after < line.Length && line[after] != ' ') return false;
            marker = new Marker(indent, true, int.Parse(line.AsSpan(indent, end - indent), System.Globalization.CultureInfo.InvariantCulture), Rest(line, after));
            return true;
        }

        private static string Rest(string line, int markerEnd) => markerEnd + 1 >= line.Length ? "" : line[(markerEnd + 1)..].Trim();

        private sealed class ItemDraft(int level, int? number, StringBuilder text)
        {
            public int Level { get; } = level;
            public int? Number { get; } = number;
            public StringBuilder Text { get; } = text;
            public bool Hard;
        }

        private static ListBlock? ParseList(string[] lines, ref int i)
        {
            TryMarker(lines[i], out var first);
            var ordered = first.Ordered;
            var drafts = new List<ItemDraft>();
            var indents = new Stack<int>();
            while (i < lines.Length)
            {
                var line = lines[i];
                if (IsBlank(line))
                {
                    // A blank line only separates items of a loose list; anything else ends it.
                    var next = i + 1;
                    while (next < lines.Length && IsBlank(lines[next])) next++;
                    if (next < lines.Length && !IsRule(lines[next]) && TryMarker(lines[next], out var upcoming) && (upcoming.Indent > 0 || upcoming.Ordered == ordered)) { i = next; continue; }
                    break;
                }
                if (IsRule(line) || TryFenceOpen(line, out _, out _, out _, out _) || TryHeading(line, out _, out _) || IsQuote(line)) break;
                if (TryMarker(line, out var marker))
                {
                    while (indents.Count > 0 && indents.Peek() > marker.Indent) indents.Pop();
                    if (indents.Count == 0 || indents.Peek() < marker.Indent) indents.Push(marker.Indent);
                    var level = indents.Count - 1;
                    if (level == 0 && marker.Ordered != ordered && drafts.Count > 0) break;
                    drafts.Add(new ItemDraft(level, marker.Ordered ? marker.Number : null, new StringBuilder(marker.Text)));
                    drafts[^1].Hard = line.EndsWith("  ", StringComparison.Ordinal);
                    i++;
                    continue;
                }
                if (drafts.Count == 0 || IsTableStart(lines, i)) break;
                // A line that carries on the item's text.
                var last = drafts[^1];
                var hard = false;
                if (last.Text.Length > 0) last.Text.Append(last.Hard ? '\n' : ' ');
                AppendLine(last.Text, line.Trim(), line, ref hard);
                last.Hard = hard;
                i++;
            }
            var items = new List<MarkdownListItem>(drafts.Count);
            foreach (var draft in drafts)
            {
                var text = draft.Text.ToString().Trim();
                bool? isChecked = null;
                if (text.StartsWith("[ ]", StringComparison.Ordinal) && (text.Length == 3 || text[3] == ' ')) { isChecked = false; text = text[3..].TrimStart(); }
                else if ((text.StartsWith("[x]", StringComparison.Ordinal) || text.StartsWith("[X]", StringComparison.Ordinal)) && (text.Length == 3 || text[3] == ' ')) { isChecked = true; text = text[3..].TrimStart(); }
                if (text.Length == 0 && isChecked is null) continue;
                items.Add(new MarkdownListItem(draft.Level, draft.Number, isChecked, InlineParser.Parse(text)));
            }
            return items.Count == 0 ? null : new ListBlock(ordered, items);
        }
    }

    // ---- inlines ----

    private sealed class InlineParser
    {
        private const int MaxDepth = 6;
        // How far a link's label or address may reach; a bracket that has no partner within this is plain text.
        private const int LinkReach = 1000;

        private readonly string s;
        // Where a search for a backtick run of some length (within some end) came up empty: nothing later can match either.
        private readonly Dictionary<(int Length, int End), int> tickMisses = [];

        private InlineParser(string text) => s = text;

        public static IReadOnlyList<MarkdownInline> Parse(string text) => text.Length == 0 ? [] : new InlineParser(text).ParseRange(0, text.Length, 0);

        private List<MarkdownInline> ParseRange(int start, int end, int depth)
        {
            var result = new List<MarkdownInline>();
            var text = new StringBuilder();
            HashSet<(char, int)>? misses = null;

            void Flush()
            {
                if (text.Length == 0) return;
                var value = text.ToString();
                text.Clear();
                if (value.Contains('&')) value = WebUtility.HtmlDecode(value);
                result.Add(new TextInline(value));
            }

            var i = start;
            while (i < end)
            {
                var c = s[i];
                if (c == '\\')
                {
                    if (i + 1 < end && char.IsAsciiLetterOrDigit(s[i + 1]) is false && s[i + 1] > ' ' && s[i + 1] < 127) { text.Append(s[i + 1]); i += 2; }
                    else { text.Append('\\'); i++; }
                }
                else if (c == '\n') { Flush(); result.Add(new LineBreakInline()); i++; }
                else if (c == '`')
                {
                    var length = RunLength(i, end, '`');
                    var close = FindTickClose(i + length, end, length);
                    if (close < 0) { text.Append('`', length); i += length; continue; }
                    Flush();
                    var code = s.Substring(i + length, close - i - length).Replace('\n', ' ');
                    if (code.Length > 2 && code[0] == ' ' && code[^1] == ' ' && code.Trim().Length > 0) code = code[1..^1];
                    result.Add(new CodeInline(code));
                    i = close + length;
                }
                else if (c is '*' or '_' or '~')
                {
                    var run = RunLength(i, end, c);
                    var allowed = c == '~' ? run == 2 : run <= 3;
                    var next = i + run < end ? s[i + run] : '\0';
                    var previous = i > 0 ? s[i - 1] : '\0';
                    var canOpen = allowed && depth < MaxDepth && next != '\0' && !char.IsWhiteSpace(next) && !(c == '_' && IsWord(previous));
                    if (canOpen && misses?.Contains((c, run)) != true)
                    {
                        var close = FindCloser(i + run, end, c, run);
                        if (close < 0) (misses ??= []).Add((c, run));
                        else
                        {
                            var children = ParseRange(i + run, close, depth + 1);
                            if (children.Count > 0)
                            {
                                Flush();
                                result.Add(c == '~' ? new StrikeInline(children) : run == 1 ? new ItalicInline(children) : run == 2 ? new BoldInline(children) : new BoldItalicInline(children));
                                i = close + run;
                                continue;
                            }
                        }
                    }
                    text.Append(c, run);
                    i += run;
                }
                else if (c == '[' || c == '!' && i + 1 < end && s[i + 1] == '[')
                {
                    var image = c == '!';
                    if (TryLink(i + (image ? 1 : 0), end, depth, image, out var label, out var url, out var after))
                    {
                        if (url is null) text.Append(label);
                        else { Flush(); result.Add(new LinkInline(label, url)); }
                        i = after;
                    }
                    else { text.Append(c); i++; }
                }
                else if (c == '<')
                {
                    if (TryAngle(i, end, out var angled, out var lineBreak, out var after))
                    {
                        Flush();
                        result.Add(lineBreak ? new LineBreakInline() : new LinkInline(angled!, angled!));
                        i = after;
                    }
                    else { text.Append('<'); i++; }
                }
                else if (c == 'h' && (i == 0 || !char.IsLetterOrDigit(s[i - 1])) && TryBareUrl(i, end, out var address))
                {
                    Flush();
                    result.Add(new LinkInline(address, address));
                    i += address.Length;
                }
                else { text.Append(c); i++; }
            }
            Flush();
            return result;
        }

        private static bool IsWord(char c) => char.IsLetterOrDigit(c);

        private int RunLength(int at, int end, char c)
        {
            var length = 0;
            while (at + length < end && s[at + length] == c) length++;
            return length;
        }

        // ---- code spans ----

        /// <summary>The index of the next backtick run of exactly <paramref name="length"/> at or after <paramref name="from"/>, or -1.</summary>
        private int FindTickClose(int from, int end, int length)
        {
            if (tickMisses.TryGetValue((length, end), out var missedFrom) && from >= missedFrom) return -1;
            var j = from;
            while (j < end)
            {
                if (s[j] != '`') { j++; continue; }
                var run = RunLength(j, end, '`');
                if (run == length) return j;
                j += run;
            }
            tickMisses[(length, end)] = from;
            return -1;
        }

        /// <summary>Steps over a code span starting at <paramref name="j"/>, or over just its backticks when it never closes.</summary>
        private int SkipCodeSpan(int j, int end)
        {
            var length = RunLength(j, end, '`');
            var close = FindTickClose(j + length, end, length);
            return close < 0 ? j + length : close + length;
        }

        // ---- emphasis ----

        private int FindCloser(int from, int end, char c, int run)
        {
            var j = from;
            while (j < end)
            {
                var ch = s[j];
                if (ch == '\\') { j += 2; continue; }
                if (ch == '`') { j = SkipCodeSpan(j, end); continue; }
                if (ch != c) { j++; continue; }
                var length = RunLength(j, end, c);
                if (length == run && j > from && !char.IsWhiteSpace(s[j - 1]) && !(c == '_' && j + length < end && IsWord(s[j + length]))) return j;
                j += length;
            }
            return -1;
        }

        // ---- links ----

        /// <summary>
        /// A <c>[label](address)</c> at <paramref name="open"/>. When it is one, <paramref name="url"/> is the address, or null when the address is not an http(s) one
        /// and only the label's text should be kept.
        /// </summary>
        private bool TryLink(int open, int end, int depth, bool image, out string label, out string? url, out int after)
        {
            label = ""; url = null; after = open;
            var limit = Math.Min(end, open + LinkReach);
            var close = -1;
            var nesting = 0;
            for (var j = open; j < limit; j++)
            {
                var ch = s[j];
                if (ch == '\\') { j++; continue; }
                if (ch == '`') { j = SkipCodeSpan(j, limit) - 1; continue; }
                if (ch == '[') nesting++;
                else if (ch == ']' && --nesting == 0) { close = j; break; }
            }
            if (close < 0 || close + 1 >= end || s[close + 1] != '(') return false;
            var parenLimit = Math.Min(end, close + 2 + LinkReach);
            var depthOfParens = 1;
            var parenClose = -1;
            for (var j = close + 2; j < parenLimit; j++)
            {
                if (s[j] == '\\') { j++; continue; }
                if (s[j] == '(') depthOfParens++;
                else if (s[j] == ')' && --depthOfParens == 0) { parenClose = j; break; }
            }
            if (parenClose < 0) return false;
            var address = s.Substring(close + 2, parenClose - close - 2).Trim();
            if (address.StartsWith('<') && address.IndexOf('>') is var angle and > 0) address = address[1..angle];
            else
            {
                var space = address.IndexOfAny([' ', '\t', '\n']);
                if (space >= 0) address = address[..space];
            }
            var inner = depth >= MaxDepth ? [new TextInline(s.Substring(open + 1, close - open - 1))] : ParseRange(open + 1, close, depth + 1);
            label = PlainText(inner);
            if (label.Length == 0 && image) label = "Image";
            url = IsWebAddress(address) ? address : null;
            if (label.Length == 0) label = url ?? "";
            after = parenClose + 1;
            return true;
        }

        private bool TryAngle(int open, int end, out string? address, out bool lineBreak, out int after)
        {
            address = null; lineBreak = false; after = open;
            var limit = Math.Min(end, open + LinkReach);
            var close = s.IndexOf('>', open + 1, limit - open - 1);
            if (close < 0) return false;
            var inner = s.Substring(open + 1, close - open - 1);
            if (inner.Equals("br", StringComparison.OrdinalIgnoreCase) || inner.Equals("br/", StringComparison.OrdinalIgnoreCase) || inner.Equals("br /", StringComparison.OrdinalIgnoreCase))
            {
                lineBreak = true; after = close + 1;
                return true;
            }
            if (inner.Any(char.IsWhiteSpace) || !IsWebAddress(inner)) return false;
            address = inner; after = close + 1;
            return true;
        }

        private bool TryBareUrl(int at, int end, out string address)
        {
            address = "";
            var span = s.AsSpan(at, end - at);
            if (!span.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !span.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
            var length = 0;
            while (length < span.Length && !char.IsWhiteSpace(span[length]) && span[length] != '<') length++;
            // Punctuation that ends the sentence rather than the address, and a closing bracket the address never opened.
            while (length > 0)
            {
                var last = span[length - 1];
                if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"') length--;
                else if (last is ')' or ']' && Count(span[..length], last == ')' ? '(' : '[') < Count(span[..length], last)) length--;
                else break;
            }
            var candidate = span[..length].ToString();
            if (!IsWebAddress(candidate)) return false;
            address = candidate;
            return true;
        }

        private static int Count(ReadOnlySpan<char> span, char c)
        {
            var count = 0;
            foreach (var x in span) if (x == c) count++;
            return count;
        }

        private static bool IsWebAddress(string address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Host.Length > 0;
    }
}
