using System.Text;
using System.Text.RegularExpressions;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Holds the shipped language files and the source that names their keys to each other.</summary>
public sealed partial class LocalizationIntegrityTests
{
    private static readonly string Root = FindRoot();
    private static readonly string LocalesFolder = Path.Combine(Root, "locales");
    private static readonly LocalePack English = LocaleLoader.LoadDirectory(LocalesFolder, LocaleSource.Bundled).Single(p => p.Code == "en");

    [GeneratedRegex(@"local:Loc\.\w+=""([^""]*)""|Loc\.Set\w+\([^,()]+,\s*""([^""]*)""\)|\bStateKey = ""([a-z][^""]*)""")]
    private static partial Regex LocKey();
    [GeneratedRegex(@"\b(?:L|LocalizableText)\.(Get|Format|Plural)\(\s*""([^""]+)""(?=\s*[,)])")]
    private static partial Regex Lookup();
    [GeneratedRegex(@"\bRun\([^;]*?,\s*""([^""]+)""\)")]
    private static partial Regex Activity();
    [GeneratedRegex(@"\.(zero|one|two|few|many|other)$")]
    private static partial Regex PluralSuffix();

    private static string FindRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "TidyWindow.slnx"))) return folder.FullName;
        throw new InvalidOperationException("The repository root was not found above the tests.");
    }

    private static IEnumerable<(string Path, string Text)> Sources() =>
        Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".xaml", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(f => (System.IO.Path.GetRelativePath(Root, f), File.ReadAllText(f)));

    /// <summary>The table in locales/README.md is written from the same counts the app shows, so it cannot drift from the files.</summary>
    [Fact]
    public void The_translation_status_table_is_current()
    {
        const string start = "<!-- status:start -->", end = "<!-- status:end -->", update = "TIDYWINDOW_UPDATE_LOCALE_STATUS";
        var file = Path.Combine(LocalesFolder, "README.md");
        var text = File.ReadAllText(file);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var languages = Localizer.Create([LocaleLoader.LoadEmbedded(), .. LocaleLoader.LoadDirectory(LocalesFolder, LocaleSource.Bundled)], "en").AvailableLocales;
        var rows = languages.Select(l => $"| [{l.EnglishName}]({l.Code}/) | `{l.Code}` | {l.UiPercent}% | {l.CatalogPercent}% | **{l.Percent}%** |");
        var table = string.Join(newline, rows.Prepend("| --- | --- | ---: | ---: | ---: |").Prepend("| Language | Code | Interface | Catalogs | Overall |"));

        var from = text.IndexOf(start, StringComparison.Ordinal) + start.Length;
        var to = text.IndexOf(end, StringComparison.Ordinal);
        Assert.True(from >= start.Length && to >= from, $"{file}: the {start} and {end} markers are missing.");
        var wanted = text[..from] + newline + table + newline + text[to..];

        if (Environment.GetEnvironmentVariable(update) == "1") File.WriteAllText(file, wanted);
        else Assert.True(wanted == text, $"locales/README.md has an old translation status table. Run the localization tests with {update}=1 and commit the file.");
    }
    [Fact]
    public void Every_language_file_reads_cleanly_and_names_itself()
    {
        var files = Directory.EnumerateFiles(LocalesFolder, "*.json", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var folder = Path.GetFileName(Path.GetDirectoryName(file)!);
            var name = Path.GetFileNameWithoutExtension(file);
            Assert.True(Bcp47Fallback.IsValid(folder), $"{file}: the folder must be a language code.");
            Assert.True(name == LocaleLoader.UiName || LocaleLoader.CatalogNames.Contains(name), $"{file}: not a file the app reads.");
            var pack = new LocalePack { Code = folder, Source = LocaleSource.Bundled };
            LocaleLoader.Read(pack, name, File.ReadAllBytes(file));
            if (name != LocaleLoader.UiName) continue;
            Assert.Equal(folder, pack.MetaCode);
            Assert.False(string.IsNullOrWhiteSpace(pack.NativeName), $"{file}: _meta.name is missing.");
            Assert.False(string.IsNullOrWhiteSpace(pack.EnglishName), $"{file}: _meta.englishName is missing.");
            Assert.Equal(1, pack.SchemaVersion);
        }
    }

    [Fact]
    public void English_is_built_in_exactly_as_shipped()
    {
        var embedded = LocaleLoader.LoadEmbedded();
        Assert.Equal(English.Ui.OrderBy(x => x.Key, StringComparer.Ordinal), embedded.Ui.OrderBy(x => x.Key, StringComparer.Ordinal));
        Assert.Equal(LocaleLoader.CatalogNames.Order(), embedded.Catalogs.Keys.Order());
    }

    [Fact]
    public void Translations_use_the_same_placeholders_and_plural_forms_as_english()
    {
        var problems = new List<string>();
        foreach (var pack in LocaleLoader.LoadDirectory(LocalesFolder, LocaleSource.Bundled))
        foreach (var (key, value) in pack.Ui)
        {
            var plural = PluralSuffix().IsMatch(key) && English.Ui.ContainsKey(PluralSuffix().Replace(key, ".other"));
            if (!English.Ui.TryGetValue(key, out var source) && !(plural && English.Ui.TryGetValue(PluralSuffix().Replace(key, ".other"), out source)))
            {
                problems.Add($"{pack.Code}: {key} is not an English key.");
                continue;
            }
            var wanted = SafeTemplateFormatter.Placeholders(source!).ToHashSet();
            var found = SafeTemplateFormatter.Placeholders(value).ToHashSet();
            // A plural form may spell its number out ("one file") or use it where English did not.
            if (plural) { wanted.Remove("count"); found.Remove("count"); }
            if (!wanted.SetEquals(found)) problems.Add($"{pack.Code}: {key} needs {{{string.Join("}, {", wanted)}}} but has {{{string.Join("}, {", found)}}}.");
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void Every_key_the_source_names_exists_in_english()
    {
        var missing = new List<string>();
        var count = 0;
        foreach (var (path, text) in Sources())
        {
            foreach (Match match in LocKey().Matches(text))
            {
                var key = match.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value;
                count++;
                if (!English.Ui.ContainsKey(key)) missing.Add($"{path}: {key}");
            }
            foreach (Match match in Lookup().Matches(text))
            {
                var key = match.Groups[2].Value;
                if (match.Groups[1].Value == "Plural") key += ".other";
                count++;
                if (!English.Ui.ContainsKey(key)) missing.Add($"{path}: {key}");
            }
            if (!path.EndsWith(".cs", StringComparison.Ordinal) || !path.Contains("TidyWindow.Desktop", StringComparison.Ordinal)) continue;
            foreach (Match match in Activity().Matches(text))
            {
                var key = "doing." + CatalogLocalization.Slug(match.Groups[1].Value).Replace('-', '_');
                if (!English.Ui.ContainsKey(key)) missing.Add($"{path}: {key}");
            }
        }
        Assert.True(count > 2000, $"Only {count} keys were found; the patterns no longer match the source.");
        Assert.Empty(missing);
    }

    [Fact]
    public void Every_placeholder_in_english_is_filled_by_the_call_that_uses_it()
    {
        var problems = new List<string>();
        foreach (var (path, text) in Sources())
        foreach (Match match in Lookup().Matches(text))
        {
            var kind = match.Groups[1].Value;
            var key = match.Groups[2].Value;
            var templates = kind == "Plural"
                ? English.Ui.Where(x => PluralSuffix().Replace(x.Key, "") == key).Select(x => x.Value)
                : English.Ui.TryGetValue(key, out var value) ? [value] : [];
            var given = ArgumentNames(text, match.Index + match.Length);
            if (kind == "Plural") given.Add("count");
            foreach (var template in templates)
            {
                // Lookups without arguments are never formatted, so braces in them are shown as written.
                if (kind == "Get") continue;
                var unfilled = SafeTemplateFormatter.Placeholders(template).Where(p => !given.Contains(p)).ToList();
                if (unfilled.Count > 0) problems.Add($"{path}: {key} leaves {{{string.Join("}, {", unfilled)}}} unfilled.");
            }
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // The names in the ("name", value) pairs from here to the bracket that closes the call.
    private static HashSet<string> ArgumentNames(string text, int from)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var depth = 0;
        for (var i = from; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                var end = i + 1;
                while (end < text.Length && text[end] != '"') end += text[end] == '\\' ? 2 : 1;
                if (depth == 1 && i > 0 && text[i - 1] == '(' && end + 1 < text.Length && text[end + 1] == ',') names.Add(text[(i + 1)..end]);
                i = end;
            }
            else if (c == '(') depth++;
            else if (c == ')' && depth-- == 0) break;
        }
        return names;
    }

    [Fact]
    public void Every_english_key_is_used()
    {
        var literals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, text) in Sources())
            foreach (Match match in Regex.Matches(text, @"""([a-z][a-z0-9_]*(?:\.[a-z0-9_]+)+)""", RegexOptions.CultureInvariant)) literals.Add(match.Groups[1].Value);
        // Keys put together at run time.
        string[] built = ["settings.language.fault.", "crashes.code.", "doing."];
        var unused = English.Ui.Keys
            .Where(k => !literals.Contains(k) && !literals.Contains(PluralSuffix().Replace(k, "")) && !built.Any(p => k.StartsWith(p, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal).ToList();
        Assert.Empty(unused);
    }

    [Fact]
    public void The_crash_code_sentences_match_the_tables_they_translate()
    {
        var tables = CrashKnowledge.Translatable().ToDictionary(x => x.Key, x => x.English);
        Assert.Equal(tables.OrderBy(x => x.Key, StringComparer.Ordinal), English.Ui.Where(x => x.Key.StartsWith("crashes.code.", StringComparison.Ordinal)).OrderBy(x => x.Key, StringComparer.Ordinal));
    }

    /// <summary>An opened row shows these on one line each, so every item needs them and none may grow into a paragraph.</summary>
    [Fact]
    public void Every_item_has_short_lines_for_its_opened_row()
    {
        var lines = BackgroundCatalog.Load().SelectMany(x => new[] { (x.Id, Text: x.Brief), (x.Id, Text: x.EffectBrief) })
            .Concat(TuneCatalog.Load().SelectMany(x => new[] { (x.Id, Text: x.Gain), (x.Id, Text: x.Cost) }))
            .Concat(DebloatCatalog.Load().Select(x => (x.Id, Text: x.Lose)))
            .Concat(UnstickCatalog.All.SelectMany(x => new[] { (x.Id, Text: x.WhenBrief), (x.Id, Text: x.NoticeBrief) })).ToList();
        Assert.Empty(lines.Where(x => string.IsNullOrWhiteSpace(x.Text)).Select(x => x.Id));
        lines.AddRange(DebloatCatalog.Load().Select(x => (x.Id, Text: x.Keep)));
        Assert.Empty(lines.Where(x => x.Text.Length > 60 || x.Text.EndsWith('.') || x.Text.Contains("**", StringComparison.Ordinal)).Select(x => $"{x.Id}: {x.Text}"));
    }

    [Fact]
    public void The_english_overlays_match_the_catalogs()
    {
        static void Entry(Dictionary<string, string> into, string key, string value)
        {
            if (value.Length > 0) into[key] = value;
        }

        var expected = LocaleLoader.CatalogNames.ToDictionary(x => x, _ => new Dictionary<string, string>(StringComparer.Ordinal));
        foreach (var rule in CleanupCatalog.Load())
        {
            Entry(expected["cleanup"], "groups." + rule.Group, rule.Group);
            Entry(expected["cleanup"], $"items.{rule.Id}.name", rule.Name);
            Entry(expected["cleanup"], $"items.{rule.Id}.detail", rule.Detail);
        }
        void Item(string catalog, string id, string topic, string name, string summary, string effect)
        {
            if (topic.Length > 0) Entry(expected[catalog], "topics." + topic, topic);
            Entry(expected[catalog], $"items.{id}.name", name);
            Entry(expected[catalog], $"items.{id}.summary", summary);
            Entry(expected[catalog], $"items.{id}.effect", effect);
        }
        foreach (var x in BackgroundCatalog.Load())
        {
            Item("background", x.Id, x.Topic, x.Name, x.Summary, x.Effect);
            Entry(expected["background"], $"items.{x.Id}.brief", x.Brief);
            Entry(expected["background"], $"items.{x.Id}.effectBrief", x.EffectBrief);
        }
        foreach (var x in TuneCatalog.Load())
        {
            Item("tune", x.Id, x.Topic, x.Name, x.Summary, x.Effect);
            Entry(expected["tune"], $"items.{x.Id}.gain", x.Gain);
            Entry(expected["tune"], $"items.{x.Id}.cost", x.Cost);
        }
        foreach (var x in DebloatCatalog.Load())
        {
            Item("debloat", x.Id, x.Topic, x.Name, x.Summary, x.Effect);
            Entry(expected["debloat"], $"items.{x.Id}.lose", x.Lose);
            Entry(expected["debloat"], $"items.{x.Id}.keep", x.Keep);
        }
        foreach (var fix in FixCatalog.Load())
        {
            Item("fixes", fix.Id, "", fix.Name, fix.Summary, fix.Effect);
            Entry(expected["fixes"], $"items.{fix.Id}.short", fix.Short);
            Entry(expected["fixes"], $"items.{fix.Id}.does", fix.Does);
            Entry(expected["fixes"], $"items.{fix.Id}.lead", fix.Lead);
            Entry(expected["fixes"], $"items.{fix.Id}.brief", fix.Brief);
            Entry(expected["fixes"], $"items.{fix.Id}.work", fix.Work);
            Entry(expected["fixes"], $"items.{fix.Id}.note", fix.Note);
            foreach (var (list, points) in new[] { ("changes", fix.Changes), ("keeps", fix.Keeps) })
            {
                Assert.Equal(points.Length, points.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count());
                foreach (var point in points)
                {
                    Entry(expected["fixes"], $"items.{fix.Id}.{list}.{point.Key}.text", point.Text);
                    Entry(expected["fixes"], $"items.{fix.Id}.{list}.{point.Key}.detail", point.Detail);
                }
            }
            Entry(expected["fixes"], $"items.{fix.Id}.duration", fix.Duration);
            foreach (var option in fix.Options)
            {
                Entry(expected["fixes"], $"items.{fix.Id}.options.{option.Id}.label", option.Label);
                Entry(expected["fixes"], $"items.{fix.Id}.options.{option.Id}.detail", option.Detail);
            }
            Assert.All(fix.Steps, step => Assert.False(string.IsNullOrWhiteSpace(step.Id), $"{fix.Id}: \"{step.Title}\" needs an id."));
            Assert.Equal(fix.Steps.Length, fix.Steps.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count());
            foreach (var step in fix.Steps) Entry(expected["fixes"], $"items.{fix.Id}.steps.{step.Key}.title", step.Title);
        }

        foreach (var x in UnstickCatalog.All)
        {
            Entry(expected["unstick"], $"items.{x.Id}.name", x.Name);
            Entry(expected["unstick"], $"items.{x.Id}.button", x.Button);
            Entry(expected["unstick"], $"items.{x.Id}.when", x.When);
            Entry(expected["unstick"], $"items.{x.Id}.does", x.Does);
            Entry(expected["unstick"], $"items.{x.Id}.notice", x.Notice);
            Entry(expected["unstick"], $"items.{x.Id}.speed", x.Speed);
            Entry(expected["unstick"], $"items.{x.Id}.whenBrief", x.WhenBrief);
            Entry(expected["unstick"], $"items.{x.Id}.noticeBrief", x.NoticeBrief);
        }

        foreach (var (catalog, values) in expected)
            Assert.Equal(values.OrderBy(x => x.Key, StringComparer.Ordinal), English.Catalogs[catalog].OrderBy(x => x.Key, StringComparer.Ordinal));
    }
}
