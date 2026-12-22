using System.Globalization;

namespace TidyWindow.Next.Core;

/// <summary>
/// The words of one language, frozen. Each lookup walks from the chosen language through its fallbacks to English; within a language
/// the person's own file wins over the shipped one, key by key.
/// </summary>
public sealed class Localizer
{
    private sealed record Layer(string Code, Dictionary<string, string> Ui, Dictionary<string, Dictionary<string, string>> Catalogs);

    private readonly List<Layer> layers = [];
    private readonly bool pseudo;

    private Localizer(IReadOnlyList<LocalePack> packs, string code, bool pseudo)
    {
        this.pseudo = pseudo;
        var merged = Merge(packs);
        foreach (var candidate in Bcp47Fallback.Chain(code))
        {
            if (merged.TryGetValue(candidate, out var layer)) layers.Add(layer);
        }
        ActiveLocale = pseudo ? PseudoLocalizer.Code : layers.Count > 0 ? layers[0].Code : Bcp47Fallback.English;
        Culture = CultureFor(pseudo ? Bcp47Fallback.English : ActiveLocale);
        AvailableLocales = Describe(packs, merged);
        IsRightToLeft = Active?.IsRightToLeft ?? false;
    }

    /// <summary>Builds a snapshot showing <paramref name="code"/>. A code nothing provides falls back to English.</summary>
    public static Localizer Create(IReadOnlyList<LocalePack> packs, string? code, bool pseudo = false) =>
        new(packs, code ?? Bcp47Fallback.English, pseudo || string.Equals(code, PseudoLocalizer.Code, StringComparison.OrdinalIgnoreCase));

    /// <summary>English from the built-in files alone.</summary>
    public static Localizer BuiltIn() => Create([LocaleLoader.LoadEmbedded()], Bcp47Fallback.English);

    /// <summary>The language on screen, which may differ from the one asked for when that one is not available.</summary>
    public string ActiveLocale { get; }
    /// <summary>For numbers and dates shown to the person. Stored values, logs and command lines stay invariant.</summary>
    public CultureInfo Culture { get; }
    public bool IsRightToLeft { get; }
    public IReadOnlyList<LocaleMetadata> AvailableLocales { get; }
    public LocaleMetadata? Active => AvailableLocales.FirstOrDefault(l => l.Code.Equals(ActiveLocale, StringComparison.OrdinalIgnoreCase));

    /// <summary>The text for a key, or the key itself when no language has it.</summary>
    public string Get(string key) => Finish(Find(key) ?? key);

    public bool Has(string key) => Find(key) is not null;

    public string Format(string key, params (string Key, object? Value)[] args) => SafeTemplateFormatter.Format(Get(key), args, Culture);

    /// <summary>Picks the plural form for <paramref name="count"/>; {count} is filled in unless the caller supplies it.</summary>
    public string Plural(string baseKey, long count, params (string Key, object? Value)[] args)
    {
        string? template = null;
        foreach (var layer in layers)
        {
            if ((count == 0 && layer.Ui.TryGetValue(baseKey + ".zero", out template))
                || layer.Ui.TryGetValue(baseKey + "." + PluralRules.Suffix(PluralRules.Category(layer.Code, count)), out template)
                || layer.Ui.TryGetValue(baseKey + ".other", out template)) break;
        }
        if (args.All(a => a.Key != "count")) args = [.. args, ("count", count)];
        return SafeTemplateFormatter.Format(Finish(template ?? baseKey), args, Culture);
    }

    /// <summary>The translated prose for a catalog entry, or <paramref name="english"/> (the catalog's own words) when there is none.</summary>
    public string Catalog(string catalog, string key, string english)
    {
        if (english.Length == 0) return english;
        foreach (var layer in layers)
        {
            if (layer.Catalogs.TryGetValue(catalog, out var values) && values.TryGetValue(key, out var value)) return Finish(value);
        }
        return Finish(english);
    }

    private string? Find(string key)
    {
        foreach (var layer in layers)
        {
            if (layer.Ui.TryGetValue(key, out var value)) return value;
        }
        return null;
    }

    private string Finish(string text) => pseudo ? PseudoLocalizer.Transform(text) : text;

    private static Dictionary<string, Layer> Merge(IReadOnlyList<LocalePack> packs)
    {
        var merged = new Dictionary<string, Layer>(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in packs.OrderBy(p => p.Source))
        {
            if (!merged.TryGetValue(pack.Code, out var layer))
                merged[pack.Code] = layer = new Layer(pack.Code, new(StringComparer.Ordinal), new(StringComparer.Ordinal));
            foreach (var (key, value) in pack.Ui) layer.Ui[key] = value;
            foreach (var (catalog, values) in pack.Catalogs)
            {
                if (!layer.Catalogs.TryGetValue(catalog, out var target)) layer.Catalogs[catalog] = target = new(StringComparer.Ordinal);
                foreach (var (key, value) in values) target[key] = value;
            }
        }
        return merged;
    }

    private static List<LocaleMetadata> Describe(IReadOnlyList<LocalePack> packs, Dictionary<string, Layer> merged)
    {
        var english = packs.FirstOrDefault(p => p.Source == LocaleSource.Embedded);
        var uiTotal = english?.Ui.Count ?? 0;
        var catalogTotal = english?.Catalogs.Values.Sum(c => c.Count) ?? 0;
        var result = new List<LocaleMetadata>();
        foreach (var group in packs.GroupBy(p => p.Code, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group.OrderByDescending(p => p.Source).ToList();
            var layer = merged[group.Key];
            var translated = english is null ? layer.Ui.Count : english.Ui.Keys.Count(k => Translated(layer.Ui, k));
            var catalogs = english?.Catalogs.Sum(c => layer.Catalogs.TryGetValue(c.Key, out var values) ? c.Value.Keys.Count(values.ContainsKey) : 0) ?? 0;
            string? First(Func<LocalePack, string?> read) => ordered.Select(read).FirstOrDefault(v => v is not null);
            var code = ordered[0].Code;
            result.Add(new LocaleMetadata(
                code,
                First(p => p.NativeName) ?? CultureName(code, native: true),
                First(p => p.EnglishName) ?? CultureName(code, native: false),
                First(p => p.Direction) ?? "ltr",
                ordered.Select(p => p.Authors).FirstOrDefault(a => a.Count > 0) ?? [],
                ordered[0].SchemaVersion,
                ordered[0].Source,
                translated,
                uiTotal,
                catalogs,
                catalogTotal,
                First(p => p.LoadError),
                ordered[0].FilePath));
        }
        return [.. result.OrderBy(l => l.Code != Bcp47Fallback.English).ThenBy(l => l.EnglishName, StringComparer.OrdinalIgnoreCase)];
    }

    // A language without a plural's "one" or "zero" form, such as Japanese, has still translated it when it has "other".
    private static bool Translated(Dictionary<string, string> ui, string key) =>
        ui.ContainsKey(key)
        || ((key.EndsWith(".zero", StringComparison.Ordinal) || key.EndsWith(".one", StringComparison.Ordinal)) && ui.ContainsKey(key[..key.LastIndexOf('.')] + ".other"));

    private static CultureInfo CultureFor(string code)
    {
        // Keep the person's own number and date habits (en-GB, de-AT) when Windows is set to the language being shown.
        var own = CultureInfo.CurrentCulture;
        if (own.TwoLetterISOLanguageName.Equals(Bcp47Fallback.Language(code), StringComparison.OrdinalIgnoreCase)) return own;
        try { return CultureInfo.GetCultureInfo(code); }
        catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; }
    }

    private static string CultureName(string code, bool native)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            return native ? culture.NativeName : culture.EnglishName;
        }
        catch (CultureNotFoundException) { return code; }
    }
}

/// <summary>The language the app is speaking now. Tests build their own <see cref="Localizer"/> and leave this one alone.</summary>
public static class L
{
    private static Localizer? current;

    /// <summary>Raised after <see cref="Use"/>, on the thread that called it.</summary>
    public static event EventHandler? Changed;

    public static Localizer Current => Volatile.Read(ref current) ?? Initialize();

    public static CultureInfo Culture => Current.Culture;

    public static void Use(Localizer next)
    {
        Interlocked.Exchange(ref current, next);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static string Get(string key) => Current.Get(key);
    public static string Format(string key, params (string Key, object? Value)[] args) => Current.Format(key, args);
    public static string Plural(string baseKey, long count, params (string Key, object? Value)[] args) => Current.Plural(baseKey, count, args);

    private static Localizer Initialize()
    {
        Interlocked.CompareExchange(ref current, Localizer.BuiltIn(), null);
        return Volatile.Read(ref current)!;
    }
}
