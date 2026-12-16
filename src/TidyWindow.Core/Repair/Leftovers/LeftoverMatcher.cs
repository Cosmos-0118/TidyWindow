using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>Where a name that a folder or key may be called came from, which decides how much a match to it is worth.</summary>
public enum TokenSource { Name, NameWithoutPublisher, InstallFolder, PackageId, Executable }

public sealed record NameToken(string Compact, string Spaced, TokenSource Source);

/// <summary>What is known about one removed app, reduced to the plain names a folder or key could carry.</summary>
public sealed record AppTokens(IReadOnlyList<NameToken> Names, string Publisher, string ProductCode, string Compact)
{
    public bool HasNames => Names.Count > 0;
}

/// <summary>
/// Turns an app's name into the spellings its leftovers go by, and says how close a folder or key name is to them. All of it is plain string work: nothing here reads the PC.
/// </summary>
public static partial class LeftoverMatcher
{
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "data", "config", "cache", "temp", "tmp", "logs", "log", "bin", "lib", "libs", "app", "apps", "common", "shared", "default", "defaults", "system", "local", "roaming", "public", "users", "user",
        "install", "installer", "setup", "settings", "setting", "update", "updates", "updater", "backup", "backups", "media", "video", "videos", "audio", "music", "games", "game", "tools", "tool", "utils",
        "util", "files", "file", "store", "cloud", "sync", "client", "server", "driver", "drivers", "runtime", "runtimes", "sdk", "core", "base", "studio", "player", "viewer", "editor", "reader",
        "manager", "browser", "service", "services", "desktop", "program", "programs", "software", "resources", "assets", "plugins", "plugin", "extensions", "launcher", "helper", "agent", "web", "windows",
        "microsoft", "office", "document", "documents", "download", "downloads", "image", "images", "photo", "photos", "docs", "doc", "help", "support", "package", "packages", "package cache"
    };

    // Words that end a product's name for its kind or channel ("Epic Games Launcher", "Opera GX Stable"), though its folders and keys go by the name before them.
    private static readonly HashSet<string> SuffixWords = new(StringComparer.OrdinalIgnoreCase) { "launcher", "stable", "beta", "nightly", "canary", "browser", "updater" };

    // Words a product name carries that no folder is named for.
    private static readonly string[] NoiseWords =
    [
        "setup", "installer", "install", "edition", "desktop", "client", "app", "for windows", "x64", "x86", "arm64", "32-bit", "64-bit", "32 bit", "64 bit", "32bit", "64bit", "win32", "win64", "windows"
    ];

    private static readonly string[] LegalWords = ["inc", "llc", "ltd", "limited", "corp", "corporation", "gmbh", "software", "technologies", "technology", "systems", "studios", "studio", "interactive", "foundation", "co", "company", "ag", "sa", "oy", "bv", "plc"];

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex Brackets();
    [GeneratedRegex(@"(?<![A-Za-z0-9])v?\d+(?:\.\d+)+(?:[-+][A-Za-z0-9.]+)?(?![A-Za-z0-9])|(?<![A-Za-z0-9])v\d+(?![A-Za-z0-9])|(?<![A-Za-z0-9])(?:19|20)\d{2}(?![A-Za-z0-9])|(?<=[A-Za-z])v?\d+(?:\.\d+)+(?![A-Za-z0-9])|(?<=[A-Za-z])(?:19|20)\d{2}(?:\.\d+)*(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Versions();
    [GeneratedRegex(@"[^A-Za-z0-9+#]+")]
    private static partial Regex Separators();
    [GeneratedRegex(@"^\{?[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}?$")]
    private static partial Regex GuidShape();

    public static bool IsGuid(string text) => GuidShape().IsMatch(text.Trim());
    public static string GuidOf(string text) => IsGuid(text) ? text.Trim().Trim('{', '}').ToUpperInvariant() : "";

    /// <summary>The name the way it is said aloud: no versions, no architecture or edition words, single spaces, lower case ("Python 3.13.9 (64-bit)" → "python").</summary>
    public static string Spaced(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var text = Brackets().Replace(name, " ");
        text = Versions().Replace(text, " ");
        text = Separators().Replace(text, " ").Trim().ToLowerInvariant();
        text = " " + text + " ";
        foreach (var word in NoiseWords) text = text.Replace(" " + word + " ", " ", StringComparison.Ordinal);
        // Replacing may leave a new match behind a removed one ("x64 setup").
        foreach (var word in NoiseWords) text = text.Replace(" " + word + " ", " ", StringComparison.Ordinal);
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    /// <summary>The same name with nothing between the letters, so "Visual Studio Code", "visual-studio-code" and "VisualStudioCode" are one thing.</summary>
    public static string Compact(string name) => Spaced(name).Replace(" ", "", StringComparison.Ordinal);

    /// <summary>A publisher with its company words dropped ("Acme Software, Inc." → "acme").</summary>
    public static string PublisherCompact(string publisher)
    {
        if (string.IsNullOrWhiteSpace(publisher)) return "";
        var words = Separators().Replace(Brackets().Replace(publisher, " "), " ").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && LegalWords.Contains(words[^1])) words.RemoveAt(words.Count - 1);
        return string.Concat(words);
    }

    // Publishers whose name leads their products' names though the list entry's publisher may be spelled differently ("Microsoft Corporation", "Google LLC", "Adobe Inc.").
    private static readonly string[] LeadingPublishers = ["microsoft", "google", "adobe"];

    /// <summary>
    /// The compact name with its leading publisher taken off ("microsoftvisualstudiocode" → "visualstudiocode"), or "" when it does not lead with one or what would be left is under four letters.
    /// The publisher is the entry's own, or one of the few that put their name first on every product.
    /// </summary>
    public static string WithoutPublisher(string nameCompact, string publisherCompact)
    {
        if (publisherCompact.Length >= 3 && nameCompact.StartsWith(publisherCompact, StringComparison.Ordinal) && nameCompact.Length - publisherCompact.Length >= 4) return nameCompact[publisherCompact.Length..];
        foreach (var lead in LeadingPublishers)
            if (nameCompact.StartsWith(lead, StringComparison.Ordinal) && nameCompact.Length - lead.Length >= 4) return nameCompact[lead.Length..];
        return "";
    }

    public static bool IsGeneric(string compact) => compact.Length == 0 || Generic.Contains(compact) || compact.All(char.IsDigit);

    /// <summary>The names a folder, key or shortcut of this app could carry. Names that would match anything (short or generic ones) are never among them.</summary>
    public static AppTokens TokensOf(UninstalledAppFingerprint app)
    {
        var tokens = new List<NameToken>();
        var publisher = PublisherCompact(app.Publisher);
        var leaf = LeafOf(app.InstallLocation);

        void Add(string text, TokenSource source)
        {
            var compact = Compact(text);
            var exactFolder = source == TokenSource.InstallFolder;
            // Four letters only count when they are the very folder the program was installed in.
            if (compact.Length <= 3 || (compact.Length == 4 && !exactFolder) || IsGeneric(compact)) return;
            if (tokens.Any(x => x.Compact == compact)) return;
            tokens.Add(new(compact, Spaced(text), source));
        }

        Add(app.Name, TokenSource.Name);
        // "Epic Games Launcher" leaves "Epic Games" behind, "Opera GX Stable" leaves "Opera GX": the name without its channel or kind word is a spelling of its own.
        var words = Spaced(app.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        for (var trimmed = 0; trimmed < 2 && words.Count > 1 && SuffixWords.Contains(words[^1]); trimmed++)
        {
            words.RemoveAt(words.Count - 1);
            Add(string.Join(' ', words), TokenSource.Name);
        }
        var nameCompact = Compact(app.Name);
        if (publisher.Length >= 3 && nameCompact.StartsWith(publisher, StringComparison.Ordinal) && nameCompact.Length - publisher.Length >= 5)
        {
            var spaced = Spaced(app.Name);
            var firstSpace = spaced.IndexOf(' ');
            Add(firstSpace > 0 && Compact(spaced[..firstSpace]) == publisher ? spaced[(firstSpace + 1)..] : nameCompact[publisher.Length..], TokenSource.NameWithoutPublisher);
        }
        if (leaf.Length > 0 && !IsGuid(leaf) && !IsVersionLike(leaf)) Add(leaf, TokenSource.InstallFolder);
        foreach (var segment in app.PackageId.Split(['.', '/', '\\', '_', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsGuid(segment) || segment.Length < 5) continue;
            Add(segment, TokenSource.PackageId);
        }
        foreach (var exe in app.ExecutableNames) if (exe.Length >= 5) Add(exe, TokenSource.Executable);
        return new(tokens, publisher, GuidOf(app.ProductCode), nameCompact);
    }

    public static string LeafOf(string path)
    {
        var trimmed = path.Trim().Trim('"').TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(['\\', '/']);
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    private static bool IsVersionLike(string text) => Versions().Replace(text, "").Trim(' ', '-', '_', '.').Length == 0;

    /// <summary>The best way a folder or key called <paramref name="candidate"/> matches one of the app's names, or null.</summary>
    public static (NameToken Token, ConfidenceSignal Signal)? BestMatch(string candidate, AppTokens tokens) => BestMatch(Compact(candidate), Spaced(candidate), tokens);

    /// <summary>The same, for a name already reduced to <paramref name="compact"/> and <paramref name="spaced"/>, so a scan that tries many apps against the same names reduces each name once.</summary>
    public static (NameToken Token, ConfidenceSignal Signal)? BestMatch(string compact, string spaced, AppTokens tokens)
    {
        if (compact.Length <= 3 && !IsExactInstallFolder(compact, tokens)) return null;
        (NameToken, ConfidenceSignal)? best = null;
        void Offer(NameToken token, ConfidenceSignal signal)
        {
            if (best is null || signal.Score > best.Value.Item2.Score) best = (token, signal);
        }
        foreach (var token in tokens.Names)
        {
            if (compact == token.Compact)
                Offer(token, token.Source == TokenSource.InstallFolder ? new(6, "Same name as the folder the app was installed in") : new(5, token.Source == TokenSource.Executable ? "Named after the app's program" : "Exact name match"));
            else if (token.Compact.Length >= 6 && compact.Length >= 6 && Distance(compact, token.Compact, 1) <= 1)
                Offer(token, new(4, "Almost the same name as the app"));
            else if (token.Compact.Length >= 5 && ContainsWholeWord(spaced, token.Spaced))
                Offer(token, new(2, "Has the app's name in it"));
        }
        return best;
    }

    private static bool IsExactInstallFolder(string compact, AppTokens tokens) =>
        tokens.Names.Any(x => x.Source == TokenSource.InstallFolder && x.Compact == compact);

    private static bool ContainsWholeWord(string haystack, string needle)
    {
        if (needle.Length == 0 || haystack.Length == 0) return false;
        var padded = " " + haystack + " ";
        return padded.Contains(" " + needle + " ", StringComparison.Ordinal);
    }

    /// <summary>Whether a folder or key is named after the publisher (the vendor level of Vendor\App).</summary>
    public static bool IsPublisher(string candidate, string publisherCompact) =>
        publisherCompact.Length >= 3 && IsPublisher(Compact(candidate), PublisherCompact(candidate), publisherCompact);

    /// <summary>The same, for a name already reduced to its <paramref name="compact"/> form and its <paramref name="plain"/> (company words dropped) form.</summary>
    public static bool IsPublisher(string compact, string plain, string publisherCompact)
    {
        if (publisherCompact.Length < 3) return false;
        return compact == publisherCompact || plain == publisherCompact || (publisherCompact.Length >= 6 && Distance(compact, publisherCompact, 1) <= 1);
    }

    /// <summary>Whether the name is too vague to prove anything on its own (a word from the generic list, a number, or something very short).</summary>
    public static bool IsQuestionable(string candidate)
    {
        var compact = Compact(candidate);
        return compact.Length <= 3 || IsGeneric(compact);
    }

    /// <summary>The number of single-letter edits between two names, or <paramref name="limit"/> + 1 as soon as it is certain to be more.</summary>
    public static int Distance(string a, string b, int limit)
    {
        if (Math.Abs(a.Length - b.Length) > limit) return limit + 1;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var rowBest = current[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                rowBest = Math.Min(rowBest, current[j]);
            }
            if (rowBest > limit) return limit + 1;
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    /// <summary>The stem of a program name: "C:\x\Foo.exe" and "foo.exe" are both "foo".</summary>
    public static string StemOf(string file) => Path.GetFileNameWithoutExtension(file.Trim().Trim('"'));
}
