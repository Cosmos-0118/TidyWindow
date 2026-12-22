using System.Globalization;
using System.Text;
using System.Text.Json;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class LocalizationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "tidy-l10n-" + Guid.NewGuid().ToString("N"));

    public LocalizationTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, true); }
        catch (IOException) { }
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static LocalePack Pack(string code, LocaleSource source, string json)
    {
        var pack = new LocalePack { Code = code, Source = source };
        LocaleLoader.Read(pack, LocaleLoader.UiName, Encoding.UTF8.GetBytes(json));
        return pack;
    }

    [Theory]
    [InlineData("en", true)]
    [InlineData("pt-BR", true)]
    [InlineData("zh-Hans-CN", true)]
    [InlineData("es-419", true)]
    [InlineData("qps-ploc", true)]
    [InlineData("", false)]
    [InlineData("e", false)]
    [InlineData("..", false)]
    [InlineData("../en", false)]
    [InlineData("en/..", false)]
    [InlineData("en\\x", false)]
    [InlineData("C:en", false)]
    [InlineData("en.json", false)]
    [InlineData("en ", false)]
    [InlineData("en\n", false)]
    [InlineData("con", false)]
    public void Language_codes_are_validated(string code, bool valid) => Assert.Equal(valid, Bcp47Fallback.IsValid(code));

    [Theory]
    [InlineData("pt-BR", "pt-BR,pt,en")]
    [InlineData("PT-br", "pt-BR,pt,en")]
    [InlineData("zh-Hans-CN", "zh-Hans-CN,zh-Hans,zh-CN,en")]
    [InlineData("zh-Hant-TW", "zh-Hant-TW,zh-Hant,zh-TW,en")]
    [InlineData("zh-HK", "zh-HK,zh-Hant,zh-TW,en")]
    [InlineData("en-GB", "en-GB,en")]
    [InlineData("../x", "en")]
    public void Fallback_chains(string code, string chain) => Assert.Equal(chain, string.Join(',', Bcp47Fallback.Chain(code)));

    [Theory]
    [InlineData("en", 0, "other")]
    [InlineData("en", 1, "one")]
    [InlineData("en", 2, "other")]
    [InlineData("fr", 0, "one")]
    [InlineData("fr", 1000000, "many")]
    [InlineData("pt-BR", 0, "one")]
    [InlineData("pt-PT", 0, "other")]
    [InlineData("pl", 1, "one")]
    [InlineData("pl", 22, "few")]
    [InlineData("pl", 12, "many")]
    [InlineData("pl", 21, "many")]
    [InlineData("ru", 21, "one")]
    [InlineData("ru", 3, "few")]
    [InlineData("ru", 11, "many")]
    [InlineData("ar", 0, "zero")]
    [InlineData("ar", 1, "one")]
    [InlineData("ar", 2, "two")]
    [InlineData("ar", 103, "few")]
    [InlineData("ar", 111, "many")]
    [InlineData("ar", 100, "other")]
    [InlineData("ja", 1, "other")]
    public void Plural_categories(string code, long count, string category) => Assert.Equal(category, PluralRules.Suffix(PluralRules.Category(code, count)));

    [Theory]
    [InlineData("Hi {name}!", "Hi Ada!")]
    [InlineData("{{name}} is {name}", "{name} is Ada")]
    [InlineData("{missing} {name:N0} {0} { } {", "{missing} {name:N0} {0} { } {")]
    [InlineData("}} {{ }", "} { }")]
    public void Templates_never_throw(string template, string expected) => Assert.Equal(expected, SafeTemplateFormatter.Format(template, [("name", "Ada")], CultureInfo.InvariantCulture));

    [Fact]
    public void Templates_do_not_expand_values() =>
        Assert.Equal("{b} 2", SafeTemplateFormatter.Format("{a} {b}", [("a", "{b}"), ("b", 2)], CultureInfo.InvariantCulture));

    [Fact]
    public void Pseudo_localization_keeps_placeholders()
    {
        var text = PseudoLocalizer.Transform("Remove {count} files from {{here}}");
        Assert.StartsWith("[", text);
        Assert.EndsWith("]", text);
        Assert.Contains("{count}", text);
        Assert.Contains("{{", text);
        Assert.DoesNotContain("Remove", text);
    }

    [Fact]
    public void Built_in_english_answers_without_any_files()
    {
        var english = Localizer.BuiltIn();
        Assert.Equal("en", english.ActiveLocale);
        Assert.False(english.IsRightToLeft);
        Assert.Equal("Loading…", english.Get("common.loading"));
        Assert.Equal("no.such.key", english.Get("no.such.key"));
        Assert.Equal(100, english.Active!.UiPercent);
    }

    [Fact]
    public void Plurals_fall_back_to_other_and_then_english()
    {
        var packs = new[]
        {
            Pack("en", LocaleSource.Embedded, """{"a.one":"{count} file","a.other":"{count} files","a.zero":"No files","b.other":"{count} rows"}"""),
            Pack("ru", LocaleSource.Bundled, """{"a.one":"{count} файл","a.other":"{count} файла(ов)"}""")
        };
        var russian = Localizer.Create(packs, "ru-RU");
        Assert.Equal("21 файл", russian.Plural("a", 21));
        Assert.Equal("5 файла(ов)", russian.Plural("a", 5));
        Assert.Equal("5 rows", russian.Plural("b", 5));
        Assert.Equal("No files", Localizer.Create(packs, "en").Plural("a", 0));
    }

    [Fact]
    public void The_translated_percentage_counts_catalogs_as_well_as_the_interface()
    {
        Write("bundled/en/ui.json", """{"a":"A"}""");
        Write("bundled/en/fixes.json", """{"items":{"x":{"name":"X","summary":"S","effect":"E"}}}""");
        Write("bundled/fr/ui.json", """{"a":"Â"}""");
        var english = LocaleLoader.LoadDirectory(Path.Combine(root, "bundled"), LocaleSource.Embedded).Single(p => p.Code == "en");
        var french = LocaleLoader.LoadDirectory(Path.Combine(root, "bundled"), LocaleSource.Bundled).Single(p => p.Code == "fr");
        var status = Localizer.Create([english, french], "fr").Active!;
        Assert.Equal((100, 0, 25), (status.UiPercent, status.CatalogPercent, status.Percent));
    }
    [Fact]
    public void Custom_files_override_shipped_ones_key_by_key()
    {
        Write("bundled/fr/ui.json", """{"a":"livré","b":"livré"}""");
        Write("custom/fr.json", """{"_meta":{"name":"Français","authors":["Ada"]},"a":"à moi"}""");
        var packs = new[] { Pack("en", LocaleSource.Embedded, """{"a":"A","b":"B","c":"C"}""") }
            .Concat(LocaleLoader.LoadDirectory(Path.Combine(root, "bundled"), LocaleSource.Bundled))
            .Concat(LocaleLoader.LoadDirectory(Path.Combine(root, "custom"), LocaleSource.Custom)).ToList();
        var french = Localizer.Create(packs, "FR-fr");
        Assert.Equal(["à moi", "livré", "C"], new[] { french.Get("a"), french.Get("b"), french.Get("c") });
        Assert.Equal(LocaleSource.Custom, french.Active!.Source);
        Assert.Equal(66, french.Active.UiPercent);
        Assert.Equal(66, french.Active.Percent);
        Assert.Equal(["Ada"], french.Active.Authors);
    }

    [Fact]
    public void A_folder_and_a_single_file_both_load_and_a_broken_file_only_marks_its_language()
    {
        Write("custom/de/ui.json", """{"a":"Ordner"}""");
        Write("custom/de/fixes.json", """{"items":{"x":{"name":"Name"}}}""");
        Write("custom/it.json", "{ not json");
        Write("custom/es.json", """{"a":"uno","a":"dos"}""");
        Write("custom/not a code.json", "{}");
        var packs = LocaleLoader.LoadDirectory(Path.Combine(root, "custom"), LocaleSource.Custom).ToDictionary(p => p.Code);
        Assert.Equal(["de", "es", "it"], packs.Keys.Order());
        Assert.Equal("Ordner", packs["de"].Ui["a"]);
        Assert.Equal("Name", packs["de"].Catalogs["fixes"]["items.x.name"]);
        Assert.Contains("line 1", packs["it"].LoadError);
        Assert.Contains("appears twice", packs["es"].LoadError);
        Assert.Empty(packs["es"].Ui);
    }

    [Fact]
    public void Oversized_deep_and_non_utf8_files_are_refused()
    {
        var pack = new LocalePack { Code = "en", Source = LocaleSource.Custom };
        LocaleFault Fault(byte[] content) => Assert.Throws<LocaleFormatException>(() => LocaleLoader.Read(pack, LocaleLoader.UiName, content)).Fault;
        Assert.Equal(LocaleFault.TooLarge, Fault(new byte[LocaleLoader.MaxFileBytes + 1]));
        Assert.Equal(LocaleFault.NotJson, Fault(Encoding.UTF8.GetBytes("{\"a\":" + new string('[', 20) + new string(']', 20) + "}")));
        Assert.Equal(LocaleFault.NotUtf8, Fault([0x7B, 0xFF, 0x7D]));
        Assert.Equal(LocaleFault.NotObject, Fault(Encoding.UTF8.GetBytes("[]")));
        Assert.Empty(pack.Ui);
    }

    [Fact]
    public void Catalog_overlays_carry_prose_only()
    {
        var pack = new LocalePack { Code = "fr", Source = LocaleSource.Custom };
        LocaleLoader.Read(pack, "fixes", Encoding.UTF8.GetBytes("""
            {"groups":{"g":"G"},"paths":["C:\\"],"items":{"x":{"name":"N","paths":["C:\\"],"file":"cmd.exe","args":["/c"],"processes":["a"],"registry":"HKLM","packages":["p"],"targets":[],
              "options":{"o":{"label":"L","detail":"D","default":true,"id":"z"}},"steps":{"s":{"title":"T","file":"cmd.exe","args":["/c"]}}}}}
            """));
        Assert.Equal(["groups.g", "items.x.name", "items.x.options.o.detail", "items.x.options.o.label", "items.x.steps.s.title"], pack.Catalogs["fixes"].Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Import_names_the_file_from_its_code_and_refuses_paths()
    {
        var custom = Path.Combine(root, "locales");
        Assert.Equal("pt-BR", LocaleFiles.Import(Write("in.json", """{"_meta":{"code":"pt-br"},"a":"b"}"""), custom));
        Assert.True(File.Exists(Path.Combine(custom, "pt-BR.json")));
        foreach (var (json, fault) in new[]
        {
            ("""{"_meta":{"code":"../../evil"},"a":"b"}""", LocaleFault.BadCode),
            ("""{"a":"b"}""", LocaleFault.BadCode),
            ("""{"_meta":{"code":"fr"}}""", LocaleFault.Empty)
        })
            Assert.Equal(fault, Assert.Throws<LocaleFormatException>(() => LocaleFiles.Import(Write("bad.json", json), custom)).Fault);
        Assert.Single(Directory.GetFiles(custom));
    }

    [Fact]
    public void The_exported_template_imports_back()
    {
        var template = Path.Combine(root, "xx.json");
        LocaleFiles.ExportEnglishTemplate(template);
        Assert.Equal("en", LocaleFiles.Import(template, Path.Combine(root, "locales")));
    }

    [Fact]
    public void The_language_choice_is_saved_and_a_damaged_file_means_following_windows()
    {
        var settings = new LanguageSettings(Path.Combine(root, "p", "language.json"));
        Assert.Equal(LanguagePreference.Default, settings.Load());
        settings.Save(new LanguagePreference(false, "pt-br"));
        Assert.Equal(new LanguagePreference(false, "pt-BR"), settings.Load());
        Assert.Single(Directory.GetFiles(Path.Combine(root, "p")));
        foreach (var damaged in new[] { "{", "[]", "null", """{"followSystem":"yes","languageCode":5}""" })
        {
            Write("p/language.json", damaged);
            Assert.Equal(LanguagePreference.Default, settings.Load());
        }
        Write("p/language.json", """{"followSystem":false,"languageCode":"../x"}""");
        Assert.Equal(new LanguagePreference(false, null), settings.Load());
    }

    [Fact]
    public void Localizable_text_renders_plain_formatted_and_plural_keys()
    {
        Assert.Equal("That item is not on this PC.", LocalizableText.Get("reply.item_not_on_pc").Render());
        Assert.Equal("\u201cMapsBroker\u201d is not on this PC.", LocalizableText.Format("reply.named_not_on_pc", ("name", "MapsBroker")).Render());
        Assert.Equal(" \u00b7 stopped it once", LocalizableText.Plural("startup.lock.stopped_it", 1).Render());
        Assert.Equal(" \u00b7 stopped it 4 times", LocalizableText.Plural("startup.lock.stopped_it", 4).Render());
    }

    [Fact]
    public void Localizable_text_survives_the_helper_pipe_and_old_replies_still_read()
    {
        var sent = new TuneOutcome(false, "x") { ErrorKey = LocalizableText.Format("reply.named_not_on_pc", ("name", "a")) };
        var read = JsonSerializer.Deserialize<TuneOutcome>(JsonSerializer.Serialize(sent))!;
        Assert.Equal(sent.ErrorKey.Render(), read.ErrorKey!.Render());
        var counted = JsonSerializer.Deserialize<LocalizableText>(JsonSerializer.Serialize(LocalizableText.Plural("startup.lock.stopped_it", 3)))!;
        Assert.Equal((3L, "startup.lock.stopped_it"), (counted.Count!.Value, counted.Key));
        Assert.Null(JsonSerializer.Deserialize<TuneOutcome>("""{"Ok":false,"Error":"x"}""")!.ErrorKey);
    }

    [Fact]
    public void An_exception_keeps_its_english_message_beside_its_key()
    {
        var error = LocalizableText.Attach(new IOException("english"), LocalizableText.Get("helper.stopped"));
        Assert.Equal("english", error.Message);
        Assert.Equal("The administrator helper stopped. Try again.", LocalizableText.Describe(error));
        Assert.Equal("plain", LocalizableText.Describe(new IOException("plain")));
    }

    [Fact]
    public void Every_scout_kind_has_a_name_to_show() =>
        Assert.All(ScoutCategories.All, x => Assert.Equal(x.Label, x.DisplayLabel));
}
