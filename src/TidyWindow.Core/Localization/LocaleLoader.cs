using System.Text;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>One language from one source: its interface strings and its catalog overlays, already flattened and filtered.</summary>
public sealed class LocalePack
{
    public required string Code { get; init; }
    public required LocaleSource Source { get; init; }
    public Dictionary<string, string> Ui { get; } = new(StringComparer.Ordinal);
    /// <summary>Catalog name ("cleanup", "fixes" and so on) to "items.user-temp.name" style keys.</summary>
    public Dictionary<string, Dictionary<string, string>> Catalogs { get; } = new(StringComparer.Ordinal);
    /// <summary>What the file says its own code is. Only an import trusts it; a loaded pack is named by its file.</summary>
    public string? MetaCode { get; set; }
    public string? NativeName { get; set; }
    public string? EnglishName { get; set; }
    public string? Direction { get; set; }
    public IReadOnlyList<string> Authors { get; set; } = [];
    public int SchemaVersion { get; set; } = 1;
    public string? LoadError { get; set; }
    public string? FilePath { get; set; }
}

/// <summary>Why a locale file cannot be used.</summary>
public enum LocaleFault { TooLarge, NotUtf8, NotJson, NotObject, DuplicateKey, BadCode, Empty }

/// <summary>A locale file that could not be used. <see cref="Detail"/> is the line number or the repeated key.</summary>
public sealed class LocaleFormatException(LocaleFault fault, string detail = "") : Exception(Describe(fault, detail))
{
    public LocaleFault Fault { get; } = fault;
    public string Detail { get; } = detail;

    private static string Describe(LocaleFault fault, string detail) => fault switch
    {
        LocaleFault.TooLarge => "The file is larger than 2 MB.",
        LocaleFault.NotUtf8 => "The file is not UTF-8 text.",
        LocaleFault.NotJson => $"Not valid JSON (line {detail}).",
        LocaleFault.DuplicateKey => $"The key \"{detail}\" appears twice.",
        LocaleFault.BadCode => "_meta.code must be a language code such as \"fr\" or \"pt-BR\".",
        LocaleFault.Empty => "The file holds no translated text.",
        _ => "The file must hold one JSON object."
    };
}

/// <summary>
/// Reads the built-in English, the languages shipped beside the app and the person's own. A file that cannot be read marks its own
/// language with the reason and leaves every other language working.
/// </summary>
public static class LocaleLoader
{
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxDepth = 16;
    public const string UiName = "ui";
    public static readonly IReadOnlyList<string> CatalogNames = ["cleanup", "background", "tune", "fixes", "debloat", "unstick"];

    public static readonly string DefaultCustomDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "locales");
    public static string DefaultBundledDirectory => Path.Combine(AppContext.BaseDirectory, "locales");

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static IReadOnlyList<LocalePack> Load(string? bundledDirectory, string? customDirectory)
    {
        var packs = new List<LocalePack> { LoadEmbedded() };
        packs.AddRange(LoadDirectory(bundledDirectory, LocaleSource.Bundled));
        packs.AddRange(LoadDirectory(customDirectory, LocaleSource.Custom));
        return packs;
    }

    /// <summary>English as compiled into this assembly, so the app has its words even if the locales folder is gone.</summary>
    public static LocalePack LoadEmbedded()
    {
        var assembly = typeof(LocaleLoader).Assembly;
        var pack = new LocalePack { Code = Bcp47Fallback.English, Source = LocaleSource.Embedded };
        foreach (var name in CatalogNames.Prepend(UiName))
        {
            using var stream = assembly.GetManifestResourceStream($"locales.en.{name}.json");
            if (stream is null) continue;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Read(pack, name, copy.ToArray());
        }
        return pack;
    }

    /// <summary>Takes "code/ui.json" (and the catalog files beside it) and "code.json", which counts as that language's ui.json.</summary>
    public static IReadOnlyList<LocalePack> LoadDirectory(string? directory, LocaleSource source)
    {
        var packs = new Dictionary<string, LocalePack>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(directory)) return [];

        LocalePack Pack(string code, string path)
        {
            if (!packs.TryGetValue(code, out var pack))
                packs[code] = pack = new LocalePack { Code = Bcp47Fallback.Normalize(code), Source = source, FilePath = path };
            return pack;
        }

        try
        {
            if (!Directory.Exists(directory)) return [];
            foreach (var folder in Directory.EnumerateDirectories(directory).Order(StringComparer.OrdinalIgnoreCase))
            {
                var code = Path.GetFileName(folder);
                if (!Bcp47Fallback.IsValid(code)) continue;
                foreach (var name in CatalogNames.Prepend(UiName))
                {
                    var file = Path.Combine(folder, name + ".json");
                    if (File.Exists(file)) ReadFile(Pack(code, folder), name, file);
                }
            }
            // A single file is read after the folder, so it wins where both say something.
            foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                var code = Path.GetFileNameWithoutExtension(file);
                if (Bcp47Fallback.IsValid(code)) ReadFile(Pack(code, file), UiName, file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder itself cannot be listed; the languages already read stay.
        }
        return [.. packs.Values];
    }

    private static void ReadFile(LocalePack pack, string name, string file)
    {
        try
        {
            Read(pack, name, ReadCapped(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocaleFormatException)
        {
            pack.LoadError ??= $"{Path.GetFileName(file)}: {ex.Message}";
        }
    }

    /// <summary>Reads a file of at most <see cref="MaxFileBytes"/>, without trusting the size the directory reports.</summary>
    public static byte[] ReadCapped(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var content = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            content.Write(buffer, 0, read);
            if (content.Length > MaxFileBytes) throw new LocaleFormatException(LocaleFault.TooLarge);
        }
        return content.ToArray();
    }

    /// <summary>Parses one file into the pack. Throws <see cref="LocaleFormatException"/> and leaves the pack's strings untouched on any fault.</summary>
    public static void Read(LocalePack pack, string name, byte[] content)
    {
        if (content.Length > MaxFileBytes) throw new LocaleFormatException(LocaleFault.TooLarge);
        string text;
        try
        {
            var skip = content is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
            text = StrictUtf8.GetString(content, skip, content.Length - skip);
        }
        catch (DecoderFallbackException)
        {
            throw new LocaleFormatException(LocaleFault.NotUtf8);
        }

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = MaxDepth });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new LocaleFormatException(LocaleFault.NotObject);
            RejectDuplicates(root);
            if (name == UiName) ReadUi(pack, root);
            else ReadCatalog(pack, name, root);
        }
        catch (JsonException ex)
        {
            throw new LocaleFormatException(LocaleFault.NotJson, $"{(ex.LineNumber ?? 0) + 1}");
        }
        catch (InvalidOperationException)
        {
            // Raised for a string holding half of a surrogate pair.
            throw new LocaleFormatException(LocaleFault.NotUtf8);
        }
    }

    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw new LocaleFormatException(LocaleFault.DuplicateKey, property.Name);
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) RejectDuplicates(item);
        }
    }

    private static void ReadUi(LocalePack pack, JsonElement root)
    {
        var values = new List<(string, string)>();
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name == "_meta") ReadMeta(pack, property.Value);
            else if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } value) values.Add((property.Name, value));
        }
        foreach (var (key, value) in values) pack.Ui[key] = value;
    }

    private static void ReadMeta(LocalePack pack, JsonElement meta)
    {
        if (meta.ValueKind != JsonValueKind.Object) return;
        string? Text(string key) => meta.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 100 } text ? text : null;
        pack.MetaCode = Text("code") ?? pack.MetaCode;
        pack.NativeName = Text("name") ?? pack.NativeName;
        pack.EnglishName = Text("englishName") ?? pack.EnglishName;
        pack.Direction = Text("direction") is { } direction ? (direction.Equals("rtl", StringComparison.OrdinalIgnoreCase) ? "rtl" : "ltr") : pack.Direction;
        if (meta.TryGetProperty("schemaVersion", out var version) && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number)) pack.SchemaVersion = number;
        if (meta.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
            pack.Authors = [.. authors.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).Where(a => a.Length is > 0 and <= 100).Take(30)];
    }

    /// <summary>
    /// Only prose is read from a catalog overlay. Anything else in the file (paths, packages, targets, programs, arguments, registry keys)
    /// is dropped here, and could not reach a catalog anyway: overlays are looked up by these keys and nowhere else.
    /// </summary>
    private static void ReadCatalog(LocalePack pack, string catalog, JsonElement root)
    {
        if (!pack.Catalogs.TryGetValue(catalog, out var values)) values = new Dictionary<string, string>(StringComparer.Ordinal);

        void Take(string key, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text) values[key] = text;
        }

        static IEnumerable<JsonProperty> Members(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object) yield break;
            foreach (var property in element.EnumerateObject()) yield return property;
        }

        foreach (var section in root.EnumerateObject())
        {
            if (section.Name is "groups" or "topics" or "takes")
            {
                foreach (var entry in Members(section.Value)) Take($"{section.Name}.{entry.Name}", entry.Value);
                continue;
            }
            if (section.Name != "items") continue;
            foreach (var item in Members(section.Value))
            foreach (var field in Members(item.Value))
            {
                var prefix = $"items.{item.Name}.{field.Name}";
                switch (field.Name)
                {
                    case "name" or "short" or "area" or "detail" or "summary" or "lead" or "effect" or "brief" or "note" or "work" or "duration" or "button" or "when" or "does" or "notice" or "speed"
                        or "gain" or "cost" or "lose" or "keep" or "effectBrief" or "whenBrief" or "noticeBrief":
                        Take(prefix, field.Value);
                        break;
                    case "options":
                        foreach (var option in Members(field.Value))
                        foreach (var part in Members(option.Value).Where(p => p.Name is "label" or "detail"))
                            Take($"{prefix}.{option.Name}.{part.Name}", part.Value);
                        break;
                    case "changes" or "keeps":
                        foreach (var point in Members(field.Value))
                        foreach (var part in Members(point.Value).Where(p => p.Name is "text" or "detail"))
                            Take($"{prefix}.{point.Name}.{part.Name}", part.Value);
                        break;
                    case "steps":
                        foreach (var step in Members(field.Value))
                        foreach (var part in Members(step.Value).Where(p => p.Name == "title"))
                            Take($"{prefix}.{step.Name}.{part.Name}", part.Value);
                        break;
                }
            }
        }
        pack.Catalogs[catalog] = values;
    }
}
