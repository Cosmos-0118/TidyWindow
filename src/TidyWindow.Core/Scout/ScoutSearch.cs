using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

public enum ScoutItemKind { All, Files, Folders }
/// <param name="IsReparse">A symbolic link, junction or mount point, which folder discovery never follows. A cloud placeholder (OneDrive) is a reparse point too, but not a link, so it is walked like any folder.</param>
/// <param name="RunCount">How many times Everything has seen the item opened (its run history); 0 when unknown.</param>
public sealed record ScoutEntry(string FullPath, bool IsFolder, long? Size, DateTimeOffset? Modified, bool IsReparse = false, int RunCount = 0)
{
    public string Name => Path.GetFileName(FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    private string? searchName;
    [System.Text.Json.Serialization.JsonIgnore] public string SearchName => searchName ??= ScoutQuery.Normalize(Name);
    private string? searchPath; private bool searchPathKnown;
    /// <summary>The full path folded like <see cref="SearchName"/>, kept only for paths with letters outside ASCII (Café, full-width names); null when plain case-insensitive matching is already exact.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? SearchPath
    {
        get
        {
            if (!searchPathKnown) { searchPath = Ascii.IsValid(FullPath) ? null : ScoutQuery.Normalize(FullPath); searchPathKnown = true; }
            return searchPath;
        }
    }
}
/// <param name="Offset">How many matches to skip, so the next page follows the last one shown.</param>
/// <param name="Limit">How many matches one page holds.</param>
public sealed record ScoutRequest(string Query, string? Root, ScoutItemKind Kind = ScoutItemKind.All, int Offset = 0, int Limit = 150);
/// <param name="Limited">The matches were ranked from a capped set of candidates, so a better one may exist that was never considered. False for a globally sorted page.</param>
/// <param name="HasMore">More matches follow this page.</param>
/// <param name="EngineVersion">The version of Everything that answered, such as 1.4.1.</param>
/// <param name="IndexedItems">Everything in the index, files and folders.</param>
/// <param name="FastSort">Everything keeps the name, date and size orders ready, so sorted pages are quick.</param>
public sealed record ScoutReply(bool Ready, IReadOnlyList<ScoutEntry> Entries, long Total = 0, bool Limited = false, string? Error = null, bool Indexing = false,
    long TotalFiles = 0, long TotalFolders = 0, int ElapsedMs = 0, bool HasMore = false, string? EngineVersion = null, long IndexedItems = 0, bool FastSort = false);
/// <param name="Error">Why the search failed; the page treats it as a problem that needs attention.</param>
/// <param name="Notice">Something worth knowing about an otherwise good result, such as changes the folder index could not track. Shown quietly, never as a problem.</param>
public sealed record ScoutResult(IReadOnlyList<ScoutEntry> Entries, string Engine, long Checked, int Skipped, bool Complete, bool Limited = false, string? Error = null, string? Notice = null,
    long TotalFiles = 0, long TotalFolders = 0, int ElapsedMs = 0, bool HasMore = false, string? EngineVersion = null, long IndexedItems = 0, bool FastSort = false);

/// <summary>How far a search for close matches goes: swapped neighbouring letters only (quick, no noise), or every one-letter edit and abbreviation too.</summary>
public enum ScoutSmartTier { Swaps, Full }

public sealed partial class ScoutQuery
{
    public const int ExactScore = 20000;
    public string Text { get; }
    // An array, so that going through the words for every entry makes no enumerator to throw away.
    private readonly string[] termList;
    public IReadOnlyList<string> Terms => termList;
    /// <summary>The filters typed with the words (kind:image, size:&gt;1gb, -draft…). Terms are only what is left.</summary>
    public ScoutFilter Filter { get; }
    private readonly string whole;
    private readonly Dictionary<string, Regex> globs = new();
    private readonly string? home;
    private readonly DateTimeOffset rankNow;
    /// <param name="home">The user's profile folder. Files there rank above equally good matches in system folders.</param>
    /// <param name="now">What "today" means for date filters.</param>
    public ScoutQuery(string text, string? home = null, DateTimeOffset? now = null)
    {
        // A drive root keeps its separator in TrimEndingDirectorySeparator; trimming it by hand makes "C:" + "\" line up with every path on that drive.
        this.home = string.IsNullOrWhiteSpace(home) ? null : home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        rankNow = now ?? DateTimeOffset.Now;
        Text = text.Trim();
        if (Text.Length is < 1 or > 200 || Text.Any(char.IsControl)) throw new ArgumentException("Enter a name or path between 1 and 200 characters.");
        Filter = ScoutFilter.Parse(Text, now);
        termList = Words().Matches(Filter.Plain).Select(x => Normalize(x.Value.Trim('"'))).Where(x => x.Length > 0).Select(Shorthand).ToArray();
        foreach (var term in Terms)
        {
            if (term.AsSpan().IndexOfAny('*', '?') < 0) continue;
            // A wildcard term goes to Everything unquoted, so the characters it reads as commands (functions, OR, grouping, NOT) must not be in it. None but ! can be in a file name anyway.
            if (term.AsSpan().IndexOfAny(":|<>") >= 0 || term[0] == '!') throw new ArgumentException("A wildcard term can use * and ?, but not : | < > or a leading !, which the index would read as search commands.");
            globs[term] = new Regex("^" + GlobPattern(term) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        }
        if (Terms.Count > 12) throw new ArgumentException("Enter between 1 and 12 search terms; quote a phrase to keep it together.");
        if (Terms.Count == 0 && !Filter.Narrows) throw new ArgumentException(Filter.IsEmpty ? "Enter between 1 and 12 search terms; quote a phrase to keep it together." : "Add a name, or a filter such as kind:image or size:>100mb, to say what to look for.");
        whole = Normalize(Filter.Plain.Trim('"'));
    }
    /// <summary>Whether matches are looked for in whole paths, because the search asks for a folder (in:downloads).</summary>
    public bool NeedsPathMatch => Filter.RequiredPaths.Count > 0;
    /// <summary>The order the index should return candidates in, so the limit on candidates keeps the ones the person wants most.</summary>
    public uint NativeSort => Filter.Sort switch
    {
        ScoutSort.Newest => 14, ScoutSort.Oldest => 13, ScoutSort.Largest => 6, ScoutSort.Smallest => 5, ScoutSort.Name => 1, ScoutSort.Frequent => 20,
        _ => Terms.Count == 0 || Filter.HasDates ? 14u : 1u
    };
    /// <summary>A bare extension such as .png means every file ending that way.</summary>
    private static string Shorthand(string term) =>
        term.Length is >= 2 and <= 9 && term[0] == '.' && term.Skip(1).All(char.IsLetterOrDigit) ? "*" + term : term;
    private static string GlobPattern(string glob) => Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".");
    public bool HasWildcards => globs.Count > 0;
    public static string Normalize(string text) => string.Concat(text.Normalize(NormalizationForm.FormKD).EnumerateRunes()
        .Where(x => Rune.GetUnicodeCategory(x) != UnicodeCategory.NonSpacingMark).Select(x => Rune.ToLowerInvariant(x).ToString())).Normalize(NormalizationForm.FormC);
    private static string Prefix(ScoutItemKind kind) => kind == ScoutItemKind.Files ? "file:" : kind == ScoutItemKind.Folders ? "folder:" : "";
    // File names cannot contain a quote, so dropping one never loses a match and keeps user text from escaping its quotes.
    private static string Literal(string term) => "\"" + term.Replace("\"", "") + "\"";
    // Written the way the helper builds its own prefix filter, so a drive root becomes C:\ and not C:\\.
    private static string Scope(string? root) => root is null ? "" : Literal(Path.GetFullPath(root).TrimEnd('\\') + "\\");

    // All user input is quoted literal text or a wildcard checked by the constructor, never an Everything operator.
    private IEnumerable<string> Pieces(bool inPath) => Terms.Select(term => globs.ContainsKey(term)
        ? (inPath ? "nopath:" : "") + term.Replace("\"", "")
        : "nowildcards:" + Literal(term));

    /// <summary>The folders a result must be in (in:downloads), as terms matched against whole paths.</summary>
    private IEnumerable<string> PathPieces() => Filter.RequiredPaths.Select(choices => choices.Count == 1
        ? "nowildcards:" + Literal(choices[0])
        : "<" + string.Join("|", choices.Select(x => "nowildcards:" + Literal(x))) + ">");

    private string Compose(ScoutItemKind kind, IEnumerable<string> pieces, string? root, bool withPaths)
    {
        var parts = new List<string>();
        if (Prefix(kind) is { Length: > 0 } prefix) parts.Add(prefix);
        parts.AddRange(pieces);
        if (withPaths) parts.AddRange(PathPieces());
        if (Filter.Native() is { Length: > 0 } filters) parts.Add(filters);
        if (Scope(root) is { Length: > 0 } scope) parts.Add(scope);
        return string.Join(" ", parts);
    }

    /// <summary>Matches in file and folder names. The quickest query, and the one most searches need. A search for a folder (in:) matches whole paths instead.</summary>
    public string NameExpression(ScoutItemKind kind, string? root) => Compose(kind, Pieces(NeedsPathMatch), root, NeedsPathMatch);

    /// <summary>Matches anywhere in the full path, so terms may fall in folder names. Slower; used for several words or when names alone find little.</summary>
    public string PathExpression(ScoutItemKind kind, string? root) => Compose(kind, Pieces(true), root, true);

    /// <summary>The whole text as one exact file or folder name; null when the text cannot be a name.</summary>
    public string? ExactExpression(ScoutItemKind kind) =>
        globs.Count > 0 || Terms.Count == 0 || Filter.Plain.Contains('"') ? null : Compose(kind, ["wholefilename:" + Literal(Filter.Plain.Trim('"'))], null, false);

    /// <summary>The whole text as a file name with any one extension, so readme fetches readme.txt. Everything's broad name passes are capped, filled in
    /// name order, and cannot be told to put such a name first, so without this pass a person's own readme.txt can hide behind a thousand README.md.
    /// Null when the text cannot be such a name.</summary>
    public string? ExactStemExpression(ScoutItemKind kind) =>
        globs.Count > 0 || Terms.Count == 0 || Filter.Plain.Contains('"') || RegexLiteral(Filter.Plain.Trim()) is not { } literal ? null : (Prefix(kind) is { Length: > 0 } prefix ? prefix + " " : "") + "regex:\"^" + literal + "([.][^.]+)?$\"";

    private static readonly char[] UnsafeInExact = ['"', '*', '?', '|', '<', '>', '!', ':', '\\', '/'];

    /// <summary>
    /// One native name pass for "exactly this name, or this name with any extension" (readme, readme.txt, readme.tar.gz), in place of an exact pass and a regular-expression pass.
    /// It honours the folder and the filters, which the regular expression could not, and costs a few milliseconds instead of dozens.
    /// Null unless the text is plain: no wildcards, and none of the characters the index would read as a command.
    /// </summary>
    public string? ExactAndStemExpression(ScoutItemKind kind, string? root)
    {
        if (globs.Count > 0 || Terms.Count == 0) return null;
        var plain = Filter.Plain.Trim();
        if (plain.Length == 0 || plain.IndexOfAny(UnsafeInExact) >= 0 || plain.Any(char.IsControl)) return null;
        return Compose(kind, ["<wfn:" + Literal(plain) + "|wfn:" + Literal(plain + ".*") + ">"], root, false);
    }

    /// <summary>Names that begin with the one word typed, so the most recent of them reach the ranking even when a broad pass is cut off alphabetically. Null for anything but one plain word.</summary>
    public string? StartWithExpression(ScoutItemKind kind, string? root) =>
        Terms.Count != 1 || globs.Count > 0 || NeedsPathMatch ? null : Compose(kind, ["startwith:" + Literal(Terms[0])], root, false);

    /// <summary>
    /// For two or three words: the last word in the file name and the others anywhere in the path, then the first word in the name and the rest in the path.
    /// The index narrows by file name first, so this costs a fraction of matching every word against whole paths.
    /// </summary>
    public IReadOnlyList<string> SplitNameExpressions(ScoutItemKind kind, string? root)
    {
        if (NeedsPathMatch || globs.Count > 0 || Terms.Count is < 2 or > 3) return [];
        static string InName(string term) => "nowildcards:" + Literal(term);
        static string InPath(string term) => "path:nowildcards:" + Literal(term);
        var last = Terms.Count - 1;
        return
        [
            Compose(kind, new[] { InName(Terms[last]) }.Concat(Terms.Take(last).Select(InPath)), root, false),
            Compose(kind, new[] { InName(Terms[0]) }.Concat(Terms.Skip(1).Select(InPath)), root, false)
        ];
    }

    // Written without a backslash: Everything takes one in a term as a path separator. A character class stands in for each escape; the few characters
    // that would still need one cannot be in a file name or are too rare to matter.
    private static string? RegexLiteral(string text)
    {
        var builder = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c is '\\' or '/' or '^') return null;
            if (c == ']') builder.Append("[]]");
            else if (".*+?()[{}|$#".Contains(c)) builder.Append('[').Append(c).Append(']');
            else builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>Close matches: missing, extra, wrong or swapped letters, and abbreviations. Null when the query is not suited to it.
    /// Variants are native wildcards, which Everything evaluates far faster than one large pattern.</summary>
    public string? SmartExpression(ScoutItemKind kind, string? root) => SmartExpression(kind, root, ScoutSmartTier.Full);

    /// <summary>The first tier tries swapped neighbouring letters only, the commonest typo, which is quick and finds no noise; null when no word is long enough to swap.</summary>
    public string? SmartExpression(ScoutItemKind kind, string? root, ScoutSmartTier tier)
    {
        if (globs.Count > 0 || Terms.Count is < 1 or > 3 || Terms.Any(term => term.Length is < 3 or > 24 || term.IndexOfAny(['"', '<', '>', '|', '!', '*', '?']) >= 0)) return null;
        if (tier == ScoutSmartTier.Swaps && Terms.All(term => term.Length < 4)) return null;
        var groups = Terms.Select(term => "<" + string.Join("|", SmartVariants(term, tier == ScoutSmartTier.Swaps)) + ">");
        return Compose(kind, groups, root, false);
    }

    private static IEnumerable<string> SmartVariants(string term, bool swapsOnly = false)
    {
        var variants = new List<string> { "*" + term + "*" };
        if (swapsOnly)
        {
            for (var i = 0; i + 1 < term.Length && term.Length >= 4; i++) variants.Add("*" + term[..i] + term[i + 1] + term[i] + term[(i + 2)..] + "*");
            return variants.Distinct();
        }
        // Abbreviation: the letters appear in order, as in rdme for readme.
        variants.Add("regex:\"" + Regex.Escape(term[..1]) + string.Concat(term.Skip(1).Select(c => "(?>[^" + Regex.Escape(c.ToString()).Replace("]", "\\]").Replace("-", "\\-") + "]*)" + Regex.Escape(c.ToString()))) + "\"");
        if (term.Length >= 4)
        {
            // Swapped neighbours are the commonest typo, so they are always tried; the other edits only for short terms, where each costs little.
            for (var i = 0; i + 1 < term.Length; i++) variants.Add("*" + term[..i] + term[i + 1] + term[i] + term[(i + 2)..] + "*");
            if (term.Length <= 10)
                for (var i = 0; i < term.Length; i++)
                {
                    variants.Add("*" + term.Remove(i, 1) + "*");
                    variants.Add("*" + term[..i] + "?" + term[(i + 1)..] + "*");
                    variants.Add("*" + term[..i] + "?" + term[i..] + "*");
                }
        }
        return variants.Distinct();
    }
    public int Score(ScoutEntry entry)
    {
        var view = ScoutView.Of(entry);
        return Score(in view);
    }

    internal int Score(in ScoutView entry)
    {
        var name = entry.SearchName; var stem = Path.GetFileNameWithoutExtension(name);
        if (name.SequenceEqual(whole) || !entry.IsFolder && stem.SequenceEqual(whole)) return ExactScore + Bonus(entry.FullPath) + Activity(in entry);
        var score = 0;
        foreach (var term in termList)
        {
            if (globs.TryGetValue(term, out var glob))
            {
                if (!glob.IsMatch(name)) return -1;
                score += 900; continue;
            }
            var at = name.IndexOf(term, StringComparison.Ordinal);
            if (at >= 0) { score += at == 0 ? 1000 : at > 0 && !char.IsLetterOrDigit(name[at - 1]) ? 800 : 600; continue; }
            if (entry.PathContains(term)) { score += 100; continue; }
            if (term.Length >= 3 && IsSubsequence(term, stem)) { score += 60; continue; }
            if (term.Length >= 4 && stem.Length <= 80 && TypoWord(term, stem)) { score += 40; continue; }
            return -1;
        }
        return score + Bonus(entry.FullPath) + Activity(in entry);
    }

    /// <summary>What is opened often, or changed lately, comes before an equally good match that sits untouched. Small enough never to lift a worse name match over a better one.</summary>
    private int Activity(in ScoutView entry)
    {
        var boost = entry.RunCount > 0 ? Math.Min(250, 40 + (int)(Math.Log2(entry.RunCount + 1) * 45)) : 0;
        if (entry.Modified is { } modified)
        {
            var age = rankNow - modified;
            boost += age <= TimeSpan.FromDays(7) ? 25 : age <= TimeSpan.FromDays(30) ? 12 : 0;
        }
        return boost;
    }

    private static readonly string[] Junk = ["\\node_modules\\", "\\.git\\", "\\$Recycle.Bin\\", "\\Windows\\", "\\WinSxS\\", "\\Program Files", "\\ProgramData\\", "\\msys64\\", "\\site-packages\\", "\\.nuget\\", "\\.gradle\\", "\\__pycache__\\", "\\.cache\\"];
    /// <summary>Folders that mostly hold what a tool keeps for itself. Left alone once the search names them.</summary>
    private static readonly string[] Noise = ["\\cache\\", "\\caches\\", "\\scoop\\", "\\obj\\", "\\bin\\"];
    private static readonly string[] Personal = ["\\Desktop\\", "\\Documents\\", "\\Downloads\\", "\\Pictures\\", "\\Videos\\", "\\Music\\", "\\OneDrive"];
    /// <summary>Small adjustments that only separate matches of the same quality: your own folders first, system and tooling folders last, shallower before deeper.</summary>
    private int Bonus(ReadOnlySpan<char> path)
    {
        var bonus = 0;
        if (home is not null && path.StartsWith(home, StringComparison.OrdinalIgnoreCase) && path.Length > home.Length && path[home.Length] == Path.DirectorySeparatorChar)
        {
            bonus += 40;
            // Only the folders directly in the profile are the person's own; a documents folder deep inside a tool's cache is not.
            var rest = path[home.Length..];
            foreach (var folder in Personal) if (rest.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) { bonus += 30; break; }
            if (rest.Contains("\\AppData\\", StringComparison.OrdinalIgnoreCase)) bonus -= 40;
            // A hidden tool folder in the profile (.codex, .cargo, .vscode) is not where documents live, unless the search is for it.
            if (rest.Length > 2 && rest[1] == '.' && rest[2..].IndexOf(Path.DirectorySeparatorChar) is var dot and >= 0 && !Mentions(rest.Slice(2, dot))) bonus -= 60;
        }
        foreach (var folder in Junk) if (path.Contains(folder, StringComparison.OrdinalIgnoreCase)) { bonus -= 60; break; }
        foreach (var folder in Noise) if (path.Contains(folder, StringComparison.OrdinalIgnoreCase) && !Mentions(folder.AsSpan(1, folder.Length - 2))) { bonus -= 60; break; }
        var depth = 0; foreach (var c in path) if (c == Path.DirectorySeparatorChar) depth++;
        return bonus + Math.Max(0, 20 - depth);
    }
    /// <summary>Whether the search names a folder (a word that is, or is part of, its name), which then is what is wanted rather than noise.</summary>
    private bool Mentions(ReadOnlySpan<char> folder)
    {
        foreach (var raw in termList)
        {
            var term = raw.TrimStart('.');
            if (term.Length == 0) continue;
            if (folder.Equals(term, StringComparison.OrdinalIgnoreCase)) return true;
            if (term.Length >= 3 && folder.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
            if (folder.Length >= 3 && term.AsSpan().Contains(folder, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
    public IReadOnlyList<ScoutEntry> Rank(IEnumerable<ScoutEntry> entries, ScoutItemKind kind, int limit = 150, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (limit <= 0) return [];
        return Rank(new ScoutListSource(entries as IReadOnlyList<ScoutEntry> ?? entries.ToArray()), kind, limit, token);
    }

    /// <summary>The best <paramref name="limit"/> entries of a source, judged without making an object for any entry that is not in the result.</summary>
    internal IReadOnlyList<ScoutEntry> Rank(ScoutSource source, ScoutItemKind kind, int limit = 150, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (limit <= 0) return [];
        var scratch = new ScoutScratch();
        // Without words to rank by, or when the person chose an order, the filtered matches are simply put in that order (newest first by default).
        if (Terms.Count == 0 || Filter.Sort != ScoutSort.Best) return Ordered(source, scratch, kind, limit, token);
        var top = new PriorityQueue<(int Index, int Score), (int Score, int Order)>();
        var count = source.Count;
        for (var index = 0; index < count; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            if (!source.TryView(index, scratch, out var view)) continue;
            if (kind == ScoutItemKind.Files && view.IsFolder || kind == ScoutItemKind.Folders && !view.IsFolder) continue;
            if (!Filter.Allows(in view)) continue;
            var score = Score(in view); if (score < 0) continue;
            var item = (index, score); var priority = (score, -(index + 1));
            if (top.Count < limit) top.Enqueue(item, priority);
            else if (priority.CompareTo(top.PeekPriority()) > 0) { top.Dequeue(); top.Enqueue(item, priority); }
        }
        var byPath = Comparer<int>.Create((left, right) => source.ComparePath(left, right, scratch));
        return top.UnorderedItems.Select(x => x.Element).OrderByDescending(x => x.Score).ThenBy(x => x.Index, byPath).Select(x => source.Entry(x.Index)).ToArray();
    }

    /// <summary>What a match is sorted by, kept small so that choosing the best few of very many matches needs no object for the rest.</summary>
    private readonly record struct Match(int Index, int Score, long Key, string? Name);

    private IReadOnlyList<ScoutEntry> Ordered(ScoutSource source, ScoutScratch scratch, ScoutItemKind kind, int limit, CancellationToken token)
    {
        var sort = Filter.Sort;
        // Smaller keys come first: a descending order is the same key with its sign turned.
        int Compare(Match left, Match right)
        {
            var order = left.Key.CompareTo(right.Key);
            if (order == 0 && sort == ScoutSort.Name) order = string.CompareOrdinal(left.Name, right.Name);
            if (order == 0) order = right.Score.CompareTo(left.Score);
            return order != 0 ? order : source.ComparePath(left.Index, right.Index, scratch);
        }
        // The worst of the best so far sits on top, so it is the one to replace.
        var best = new PriorityQueue<Match, Match>(Comparer<Match>.Create((left, right) => Compare(right, left)));
        var count = source.Count;
        for (var index = 0; index < count; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            if (!source.TryView(index, scratch, out var view)) continue;
            if (kind == ScoutItemKind.Files && view.IsFolder || kind == ScoutItemKind.Folders && !view.IsFolder) continue;
            if (!Filter.Allows(in view)) continue;
            var score = Terms.Count == 0 ? 0 : Score(in view); if (score < 0) continue;
            var key = sort switch
            {
                ScoutSort.Oldest => (view.Modified ?? DateTimeOffset.MaxValue).UtcTicks,
                ScoutSort.Largest => -(view.Size ?? -1),
                ScoutSort.Smallest => view.Size ?? long.MaxValue,
                ScoutSort.Name => 0,
                ScoutSort.Frequent => -(long)view.RunCount,
                _ => -(view.Modified ?? DateTimeOffset.MinValue).UtcTicks
            };
            var match = new Match(index, score, key, sort == ScoutSort.Name ? view.SearchName.ToString() : null);
            if (best.Count < limit) best.Enqueue(match, match);
            else if (Compare(match, best.Peek()) < 0) { best.Dequeue(); best.Enqueue(match, match); }
        }
        var result = new ScoutEntry[best.Count];
        for (var i = result.Length - 1; i >= 0; i--) result[i] = source.Entry(best.Dequeue().Index);
        return result;
    }
    private static bool IsSubsequence(string needle, ReadOnlySpan<char> text)
    {
        var i = 0; foreach (var c in text) if (i < needle.Length && c == needle[i]) i++;
        return i == needle.Length;
    }
    private static bool TypoWord(string term, ReadOnlySpan<char> stem)
    {
        if (DistanceAtMostOne(term, stem)) return true;
        foreach (var range in stem.SplitAny(" ._-()[]"))
            if (DistanceAtMostOne(term, stem[range])) return true;
        return false;
    }
    private static bool DistanceAtMostOne(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (Math.Abs(left.Length - right.Length) > 1) return false;
        var i = 0; var j = 0; var edits = 0;
        while (i < left.Length && j < right.Length)
        {
            if (left[i] == right[j]) { i++; j++; continue; }
            if (++edits > 1) return false;
            if (i + 1 < left.Length && j + 1 < right.Length && left[i] == right[j + 1] && left[i + 1] == right[j]) { i += 2; j += 2; }
            else if (left.Length > right.Length) i++;
            else if (right.Length > left.Length) j++;
            else { i++; j++; }
        }
        return edits + (i < left.Length || j < right.Length ? 1 : 0) <= 1;
    }
    [GeneratedRegex("\"[^\"]+\"|\\S+")]
    private static partial Regex Words();
}

internal static class ScoutQueueExtensions
{
    public static TPriority PeekPriority<TElement, TPriority>(this PriorityQueue<TElement, TPriority> queue)
    { queue.TryPeek(out _, out var priority); return priority!; }
}
