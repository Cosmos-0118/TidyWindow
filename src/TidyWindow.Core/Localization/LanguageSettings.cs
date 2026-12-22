using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>Which language the person picked. While <see cref="FollowSystem"/> is on, the app speaks Windows' display language.</summary>
public sealed record LanguagePreference(bool FollowSystem, string? LanguageCode)
{
    public static LanguagePreference Default { get; } = new(true, null);

    /// <summary>Drops a code that could not be a language, so nothing read from disk is ever used as a path.</summary>
    public LanguagePreference Normalized() => this with
    {
        LanguageCode = Bcp47Fallback.IsValid(LanguageCode) ? Bcp47Fallback.Normalize(LanguageCode!) : null
    };
}

/// <summary>The language choice, kept on disk next to the other preferences.</summary>
public sealed class LanguageSettings(string path)
{
    public static readonly string DefaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "language.json");

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    /// <summary>A missing or unreadable file means following Windows.</summary>
    public LanguagePreference Load()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return LanguagePreference.Default;
            var root = document.RootElement;
            var follow = !root.TryGetProperty("followSystem", out var f) || f.ValueKind != JsonValueKind.False;
            var code = root.TryGetProperty("languageCode", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            return new LanguagePreference(follow, code).Normalized();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return LanguagePreference.Default;
        }
    }

    /// <summary>Writes a temporary file and moves it over the old one, so a half written choice is never read.</summary>
    public void Save(LanguagePreference preference)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(preference.Normalized(), Options));
        File.Move(temporary, path, true);
    }
}
