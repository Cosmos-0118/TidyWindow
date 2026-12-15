using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>The sections a profile can carry, in the order the app shows them.</summary>
public enum ProfileSection { Tune, Quiet, Debloat, Packages, ScoopBuckets, Paths, Terminal }

/// <summary>Where a profile was made. Informational only: nothing about the PC it is applied to is decided from it.</summary>
public sealed record ProfileSource(string? Windows, int Build, int Revision);

/// <summary>A package a profile wants installed. The manager says which program installs it; the id is that manager's own id.</summary>
public sealed record ProfilePackage(ManagerKind Manager, string Id, string? Name = null)
{
    /// <summary>The package as the Install page would queue it.</summary>
    public Package ToPackage() => new(Manager, Id, string.IsNullOrWhiteSpace(Name) ? Id : Name, "",
        Manager == ManagerKind.Winget ? ManagedPackage.IsStoreProductId(Id) ? "msstore" : "winget" : Manager == ManagerKind.Chocolatey ? "chocolatey" : "");

    /// <summary>Two spellings of one package match (case, and the bucket in front of a Scoop name, do not matter).</summary>
    public string Key => $"{Manager}:{(Manager == ManagerKind.Scoop ? Id.Split('/')[^1] : Id).ToUpperInvariant()}";
}

/// <summary>
/// A TidyWindow profile (.tidywindow): what a person wants their Windows to look like, as ids and names only. It never carries a registry path, a command line or a
/// script: every id is looked up in TidyWindow's own catalogs when the profile is read, and anything unknown is skipped. Every section is optional; a section that is
/// <c>null</c> was not in the file. See docs/profile-format.md.
/// </summary>
public sealed class TidyProfile
{
    public const string FormatName = "tidywindow-profile";
    public const int CurrentSchema = 1;
    public const string Extension = ".tidywindow";

    public string Format { get; init; } = FormatName;
    public int SchemaVersion { get; init; } = CurrentSchema;
    public string? Name { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? ExportedAt { get; init; }
    public string? AppVersion { get; init; }
    public ProfileSource? Source { get; init; }
    public IReadOnlyList<string>? Tune { get; init; }
    public IReadOnlyList<string>? Quiet { get; init; }
    public IReadOnlyList<string>? Debloat { get; init; }
    public IReadOnlyList<ProfilePackage>? Packages { get; init; }
    public IReadOnlyList<string>? ScoopBuckets { get; init; }
    /// <summary>The folders for the person's own PATH ("paths.user"), written with %USERPROFILE% for anything under their profile.</summary>
    public IReadOnlyList<string>? UserPaths { get; init; }
    /// <summary>The terminal kit was set up on the PC this was made on ("terminal.configured"); null when the section is absent.</summary>
    public bool? TerminalConfigured { get; init; }

    /// <summary>How many entries a section holds (the terminal counts as one when it is set up).</summary>
    public int Count(ProfileSection section) => section switch
    {
        ProfileSection.Tune => Tune?.Count ?? 0,
        ProfileSection.Quiet => Quiet?.Count ?? 0,
        ProfileSection.Debloat => Debloat?.Count ?? 0,
        ProfileSection.Packages => Packages?.Count ?? 0,
        ProfileSection.ScoopBuckets => ScoopBuckets?.Count ?? 0,
        ProfileSection.Paths => UserPaths?.Count ?? 0,
        _ => TerminalConfigured == true ? 1 : 0
    };

    /// <summary>Whether the file has the section at all (an empty list still counts).</summary>
    public bool Has(ProfileSection section) => section switch
    {
        ProfileSection.Tune => Tune is not null,
        ProfileSection.Quiet => Quiet is not null,
        ProfileSection.Debloat => Debloat is not null,
        ProfileSection.Packages => Packages is not null,
        ProfileSection.ScoopBuckets => ScoopBuckets is not null,
        ProfileSection.Paths => UserPaths is not null,
        _ => TerminalConfigured is not null
    };
}

/// <summary>What reading a profile gave: the profile when it is usable, every reason it is not, and everything that was skipped on the way.</summary>
public sealed record ProfileParse(TidyProfile? Profile, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool Ok => Profile is not null && Errors.Count == 0;
}

/// <summary>Reads and writes the JSON of a profile. Reading is forgiving about spelling and case and strict about what may be in it.</summary>
public static partial class TidyProfileJson
{
    public const int MaxItems = 5000;
    public const int MaxFileBytes = 2 * 1024 * 1024;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$")]
    private static partial Regex CatalogId();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-/@]{0,199}$")]
    private static partial Regex PackageId();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex BucketName();

    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    { "$schema", "format", "schemaVersion", "name", "description", "exportedAt", "appVersion", "source", "tune", "quiet", "debloat", "packages", "scoopBuckets", "paths", "terminal" };

    /// <summary>The profile as indented UTF-8 JSON text, camelCase, with every absent section left out.</summary>
    public static string Write(TidyProfile profile)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("format", profile.Format);
            json.WriteNumber("schemaVersion", profile.SchemaVersion);
            if (!string.IsNullOrWhiteSpace(profile.Name)) json.WriteString("name", profile.Name);
            if (!string.IsNullOrWhiteSpace(profile.Description)) json.WriteString("description", profile.Description);
            if (profile.ExportedAt is { } at) json.WriteString("exportedAt", at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(profile.AppVersion)) json.WriteString("appVersion", profile.AppVersion);
            if (profile.Source is { } source)
            {
                json.WriteStartObject("source");
                if (!string.IsNullOrWhiteSpace(source.Windows)) json.WriteString("windows", source.Windows);
                json.WriteNumber("build", source.Build);
                json.WriteNumber("revision", source.Revision);
                json.WriteEndObject();
            }
            Strings(json, "tune", profile.Tune);
            Strings(json, "quiet", profile.Quiet);
            Strings(json, "debloat", profile.Debloat);
            if (profile.Packages is { } packages)
            {
                json.WriteStartArray("packages");
                foreach (var package in packages)
                {
                    json.WriteStartObject();
                    json.WriteString("manager", package.Manager.ToString().ToLowerInvariant());
                    json.WriteString("id", package.Id);
                    if (!string.IsNullOrWhiteSpace(package.Name) && package.Name != package.Id) json.WriteString("name", package.Name);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            Strings(json, "scoopBuckets", profile.ScoopBuckets);
            if (profile.UserPaths is { } paths)
            {
                json.WriteStartObject("paths");
                Strings(json, "user", paths);
                json.WriteEndObject();
            }
            if (profile.TerminalConfigured is { } configured)
            {
                json.WriteStartObject("terminal");
                json.WriteBoolean("configured", configured);
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        return new UTF8Encoding(false).GetString(stream.ToArray()) + Environment.NewLine;
    }

    private static void Strings(Utf8JsonWriter json, string name, IReadOnlyList<string>? values)
    {
        if (values is null) return;
        json.WriteStartArray(name);
        foreach (var value in values) json.WriteStringValue(value);
        json.WriteEndArray();
    }

    /// <summary>Reads profile text. A problem that makes the file unusable is an error; an entry that is merely wrong is skipped with a warning, so one typo never costs the rest.</summary>
    public static ProfileParse Parse(string text)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return Fail("The file is empty.");
        JsonDocument document;
        try { document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException ex) { return Fail($"This is not valid JSON{(ex.LineNumber is { } line ? $" (line {line + 1})" : "")}: {ex.Message.Split('.')[0].Trim()}."); }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("A profile is a JSON object, but this file holds something else.");
            var props = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in root.EnumerateObject())
            {
                if (!Known.Contains(property.Name)) warnings.Add($"Ignored the unknown property \"{Short(property.Name)}\".");
                props[property.Name] = property.Value;
            }

            if (!props.TryGetValue("format", out var format) || format.ValueKind != JsonValueKind.String)
                errors.Add($"This is not a TidyWindow profile: \"format\" is missing (it should be \"{TidyProfile.FormatName}\").");
            else if (!string.Equals(format.GetString()?.Trim(), TidyProfile.FormatName, StringComparison.OrdinalIgnoreCase))
                errors.Add($"This is not a TidyWindow profile: \"format\" is \"{Short(format.GetString())}\", not \"{TidyProfile.FormatName}\".");

            var schema = TidyProfile.CurrentSchema;
            if (!props.TryGetValue("schemaVersion", out var version) || version.ValueKind == JsonValueKind.Null)
                warnings.Add($"\"schemaVersion\" is missing, so version {TidyProfile.CurrentSchema} is assumed.");
            else if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out schema) || schema < 1)
                errors.Add("\"schemaVersion\" must be a whole number, 1 or more.");
            else if (schema > TidyProfile.CurrentSchema)
                errors.Add($"This profile uses schemaVersion {schema}, which is newer than this TidyWindow understands (it reads up to {TidyProfile.CurrentSchema}). Update TidyWindow to use it.");
            if (errors.Count > 0) return new(null, errors, warnings);

            var tune = Ids(props, "tune", warnings, errors);
            var quiet = Ids(props, "quiet", warnings, errors);
            var debloat = Ids(props, "debloat", warnings, errors);
            var packages = Packages(props, warnings, errors);
            var buckets = Strings(props, "scoopBuckets", BucketName(), "a Scoop bucket name", warnings, errors);
            var paths = UserPaths(props, warnings, errors);
            var terminal = Terminal(props, warnings, errors);
            if (errors.Count > 0) return new(null, errors, warnings);

            var profile = new TidyProfile
            {
                SchemaVersion = Math.Min(schema, TidyProfile.CurrentSchema),
                Name = Text(props, "name", 120, warnings),
                Description = Text(props, "description", 500, warnings),
                ExportedAt = Moment(props, warnings),
                AppVersion = Text(props, "appVersion", 40, warnings),
                Source = Source(props, warnings),
                Tune = tune, Quiet = quiet, Debloat = debloat, Packages = packages, ScoopBuckets = buckets, UserPaths = paths, TerminalConfigured = terminal
            };
            return new(profile, errors, warnings);
        }

        ProfileParse Fail(string message) => new(null, [message], warnings);
    }

    private static string Short(string? text) => text is null ? "" : text.Length <= 40 ? text : text[..40] + "…";

    private static string? Text(Dictionary<string, JsonElement> props, string name, int max, List<string> warnings)
    {
        if (!props.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) { warnings.Add($"Ignored \"{name}\": it should be text."); return null; }
        var text = value.GetString()?.Trim() ?? "";
        if (text.Length > max) { warnings.Add($"\"{name}\" was cut to {max} characters."); text = text[..max]; }
        return text.Length == 0 ? null : text;
    }

    private static DateTimeOffset? Moment(Dictionary<string, JsonElement> props, List<string> warnings)
    {
        if (!props.TryGetValue("exportedAt", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)) return at;
        warnings.Add("Ignored \"exportedAt\": it should be a date and time such as 2026-12-15T12:30:00+05:30.");
        return null;
    }

    private static ProfileSource? Source(Dictionary<string, JsonElement> props, List<string> warnings)
    {
        if (!props.TryGetValue("source", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object) { warnings.Add("Ignored \"source\": it should be an object."); return null; }
        var inner = Props(value);
        string? windows = inner.TryGetValue("windows", out var w) && w.ValueKind == JsonValueKind.String ? Short(w.GetString()) : null;
        return new(windows, Number(inner, "build"), Number(inner, "revision"));
    }

    private static int Number(Dictionary<string, JsonElement> props, string name) => props.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= 0 ? n : 0;

    private static Dictionary<string, JsonElement> Props(JsonElement element)
    {
        var props = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject()) props[property.Name] = property.Value;
        return props;
    }

    private static List<string>? Ids(Dictionary<string, JsonElement> props, string name, List<string> warnings, List<string> errors) =>
        Strings(props, name, CatalogId(), "an item id", warnings, errors);

    /// <summary>A list of short names. The list is absent (null) when the section is missing or null; a list of the wrong kind is an error.</summary>
    private static List<string>? Strings(Dictionary<string, JsonElement> props, string name, Regex valid, string what, List<string> warnings, List<string> errors)
    {
        if (!props.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Array) { errors.Add($"\"{name}\" must be a list of text values."); return null; }
        if (value.GetArrayLength() > MaxItems) { errors.Add($"\"{name}\" has more than {MaxItems} entries."); return null; }
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in value.EnumerateArray())
        {
            var text = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : null;
            if (text is null || !valid.IsMatch(text)) { warnings.Add($"\"{name}\": skipped {(item.ValueKind == JsonValueKind.String ? $"\"{Short(text)}\"" : "an entry that is not text")}, which is not {what}."); continue; }
            if (seen.Add(text)) list.Add(text);
        }
        return list;
    }

    private static List<ProfilePackage>? Packages(Dictionary<string, JsonElement> props, List<string> warnings, List<string> errors)
    {
        if (!props.TryGetValue("packages", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Array) { errors.Add("\"packages\" must be a list of { \"manager\", \"id\" } entries."); return null; }
        if (value.GetArrayLength() > MaxItems) { errors.Add($"\"packages\" has more than {MaxItems} entries."); return null; }
        var list = new List<ProfilePackage>();
        var seen = new HashSet<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) { warnings.Add("\"packages\": skipped an entry that is not an object."); continue; }
            var entry = Props(item);
            var manager = entry.TryGetValue("manager", out var m) && m.ValueKind == JsonValueKind.String ? ManagerOf(m.GetString()) : null;
            var id = entry.TryGetValue("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString()?.Trim() : null;
            if (manager is null) { warnings.Add($"\"packages\": skipped \"{Short(id)}\" because its manager is missing or unknown (use winget, chocolatey or scoop)."); continue; }
            if (id is null || !PackageId().IsMatch(id)) { warnings.Add($"\"packages\": skipped \"{Short(id)}\" ({manager.ToString()!.ToLowerInvariant()}), which is not a package id."); continue; }
            var name = entry.TryGetValue("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim() : null;
            if (name is { Length: > 120 }) name = name[..120];
            var package = new ProfilePackage(manager.Value, id, string.IsNullOrEmpty(name) ? null : name);
            if (seen.Add(package.Key)) list.Add(package);
        }
        return list;
    }

    private static ManagerKind? ManagerOf(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "winget" => ManagerKind.Winget,
        "chocolatey" or "choco" => ManagerKind.Chocolatey,
        "scoop" => ManagerKind.Scoop,
        _ => null
    };

    private static List<string>? UserPaths(Dictionary<string, JsonElement> props, List<string> warnings, List<string> errors)
    {
        if (!props.TryGetValue("paths", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object) { errors.Add("\"paths\" must be an object such as { \"user\": [ … ] }."); return null; }
        var inner = Props(value);
        foreach (var key in inner.Keys.Where(x => !string.Equals(x, "user", StringComparison.OrdinalIgnoreCase))) warnings.Add($"\"paths\": ignored \"{Short(key)}\". Only \"user\" is read.");
        if (!inner.TryGetValue("user", out var user) || user.ValueKind == JsonValueKind.Null) return [];
        if (user.ValueKind != JsonValueKind.Array) { errors.Add("\"paths.user\" must be a list of folders."); return null; }
        if (user.GetArrayLength() > MaxItems) { errors.Add($"\"paths.user\" has more than {MaxItems} entries."); return null; }
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in user.EnumerateArray())
        {
            var text = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim().Trim('"').Trim() : null;
            if (string.IsNullOrEmpty(text) || text.Length > 400 || text.Contains(';') || text.Any(char.IsControl)) { warnings.Add($"\"paths.user\": skipped \"{Short(text)}\", which is not a single folder."); continue; }
            if (seen.Add(text)) list.Add(text);
        }
        return list;
    }

    private static bool? Terminal(Dictionary<string, JsonElement> props, List<string> warnings, List<string> errors)
    {
        if (!props.TryGetValue("terminal", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
        if (value.ValueKind != JsonValueKind.Object) { errors.Add("\"terminal\" must be an object such as { \"configured\": true }."); return null; }
        var inner = Props(value);
        foreach (var key in inner.Keys.Where(x => !string.Equals(x, "configured", StringComparison.OrdinalIgnoreCase))) warnings.Add($"\"terminal\": ignored \"{Short(key)}\". Only \"configured\" is read.");
        return inner.TryGetValue("configured", out var configured) && configured.ValueKind == JsonValueKind.True;
    }
}

/// <summary>Reading and writing profile files. A file is never trusted to be small, text or well formed.</summary>
public static class TidyProfileFile
{
    /// <summary>Reads a profile file; a file that cannot be opened or is too large is reported as an error, never thrown.</summary>
    public static async Task<ProfileParse> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return new(null, ["That file does not exist."], []);
            if (info.Length > TidyProfileJson.MaxFileBytes) return new(null, [$"That file is larger than {TidyProfileJson.MaxFileBytes / 1024 / 1024} MB, which is far too big for a profile."], []);
            var text = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            return TidyProfileJson.Parse(text.TrimStart('\uFEFF'));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(null, [$"That file could not be read: {ex.Message}"], []);
        }
    }

    /// <summary>Writes the profile next to its final name first and moves it into place, so a failure never leaves half a file.</summary>
    public static async Task WriteAsync(string path, TidyProfile profile, CancellationToken cancellationToken = default)
    {
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, TidyProfileJson.Write(profile), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>Turns folders into the portable spelling a profile uses and back. Only a few variables are ever expanded.</summary>
public static class ProfilePaths
{
    private const string Home = "%USERPROFILE%";

    /// <summary>"C:\Users\me\.cargo\bin" becomes "%USERPROFILE%\.cargo\bin"; anything outside the profile folder is left as it is.</summary>
    public static string Portable(string folder, string userProfile)
    {
        folder = Tidy(folder);
        var home = Tidy(userProfile);
        if (home.Length == 0) return folder;
        if (string.Equals(folder, home, StringComparison.OrdinalIgnoreCase)) return Home;
        return folder.StartsWith(home + @"\", StringComparison.OrdinalIgnoreCase) ? Home + folder[home.Length..] : folder;
    }

    /// <summary>
    /// The real folder for an entry, or null when it cannot be one: only %USERPROFILE%, %LOCALAPPDATA% and %APPDATA% are filled in, the result must be a whole local path,
    /// and a network path or a device path is never accepted.
    /// </summary>
    public static string? Expand(string entry, Func<string, string?> variable)
    {
        var text = Tidy(entry);
        foreach (var name in new[] { "USERPROFILE", "LOCALAPPDATA", "APPDATA" })
        {
            var token = $"%{name}%";
            if (!text.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            if (variable(name) is not { Length: > 0 } value) return null;
            text = Regex.Replace(text, Regex.Escape(token), value.Replace("$", "$$"), RegexOptions.IgnoreCase);
        }
        text = Tidy(text);
        if (text.Contains('%') || text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal)) return null;
        return Path.IsPathFullyQualified(text) && text.Length > 2 && text[1] == ':' ? text : null;
    }

    private static string Tidy(string folder)
    {
        folder = folder.Trim().Trim('"').Replace('/', '\\');
        return folder.Length > 3 ? folder.TrimEnd('\\') : folder;
    }
}
