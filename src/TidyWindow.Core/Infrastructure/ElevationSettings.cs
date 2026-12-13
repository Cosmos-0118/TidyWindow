using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>Whether TidyWindow asks Windows for administrator permission once, when it opens, instead of once per tool. Off until the person turns it on.</summary>
public sealed record ElevationPreference(bool ElevateAtLaunch)
{
    public static ElevationPreference Default { get; } = new(false);
}

/// <summary>The "elevate once at launch" choice, kept on disk. A missing or unreadable file means it is off.</summary>
public sealed class ElevationSettings(string path)
{
    public static readonly string DefaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "elevation.json");

    /// <summary>Reads the saved choice. Never throws: anything that cannot be read is the default, which is off.</summary>
    public ElevationPreference Load()
    {
        try
        {
            return JsonSerializer.Deserialize<ElevationPreference>(File.ReadAllText(path), Options) ?? ElevationPreference.Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException) { return ElevationPreference.Default; }
    }

    public void Save(ElevationPreference preference)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(preference, Options));
        File.Move(temporary, path, true);
    }

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
}
