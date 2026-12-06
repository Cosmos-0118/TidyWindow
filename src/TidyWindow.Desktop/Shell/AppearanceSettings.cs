using System.Text.Json;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Which theme the person picked. When <see cref="FollowSystem"/> is on, the window wears <see cref="DarkThemeId"/> while Windows is dark and
/// <see cref="LightThemeId"/> while it is light; otherwise it wears <see cref="ThemeId"/> whatever Windows does. The dark and light choices are
/// remembered separately, so turning "follow Windows" back on returns to the themes picked last.
/// </summary>
internal sealed record ThemePreference(bool FollowSystem, string ThemeId, string DarkThemeId, string LightThemeId)
{
    public static ThemePreference Default { get; } = new(true, ThemeCatalog.DefaultDarkId, ThemeCatalog.DefaultDarkId, ThemeCatalog.DefaultLightId);

    /// <summary>The theme to wear now. <paramref name="systemIsLight"/> is what Windows is using; it only matters while following Windows.</summary>
    public AppTheme Resolve(bool systemIsLight) => FollowSystem
        ? ThemeCatalog.Get(systemIsLight ? LightThemeId : DarkThemeId, systemIsLight)
        : ThemeCatalog.Get(ThemeId, false);

    /// <summary>Picking a theme turns "follow Windows" off and remembers it as the dark or the light favourite, whichever it is.</summary>
    public ThemePreference Pick(AppTheme theme) => this with
    {
        FollowSystem = false,
        ThemeId = theme.Id,
        DarkThemeId = theme.IsLight ? DarkThemeId : theme.Id,
        LightThemeId = theme.IsLight ? theme.Id : LightThemeId
    };

    /// <summary>Turning "follow Windows" on keeps the remembered themes; turning it off keeps whichever theme Windows is showing.</summary>
    public ThemePreference WithFollowSystem(bool follow, AppTheme current) => follow ? this with { FollowSystem = true } : Pick(current);

    /// <summary>Replaces anything that is not a known theme with the default of its kind.</summary>
    public ThemePreference Normalized() => new(
        FollowSystem,
        ThemeCatalog.Get(ThemeId, false).Id,
        ThemeCatalog.Find(DarkThemeId) is { IsLight: false } dark ? dark.Id : ThemeCatalog.DefaultDarkId,
        ThemeCatalog.Find(LightThemeId) is { IsLight: true } light ? light.Id : ThemeCatalog.DefaultLightId);
}

/// <summary>Which theme the person picked, kept on disk. This file is also compiled into the tests, so it uses nothing from WinUI; the part that does is in AppearanceTheme.cs.</summary>
internal sealed partial class AppearanceSettings(string path)
{
    public static readonly string DefaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "appearance.json");

    /// <summary>
    /// Reads the saved choice. Older versions saved a bare number (0 Windows, 1 light, 2 dark); those open as following Windows, GitHub Light
    /// and Tokyo Night. A missing or unreadable file means following Windows with the default themes.
    /// </summary>
    public ThemePreference Load()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            switch (root.ValueKind)
            {
                case JsonValueKind.Number when root.TryGetInt32(out var legacy):
                    return legacy switch
                    {
                        1 => ThemePreference.Default with { FollowSystem = false, ThemeId = ThemeCatalog.DefaultLightId },
                        2 => ThemePreference.Default with { FollowSystem = false, ThemeId = ThemeCatalog.DefaultDarkId },
                        _ => ThemePreference.Default
                    };
                case JsonValueKind.Object:
                    var saved = root.Deserialize<ThemePreference>(Options);
                    return saved is null ? ThemePreference.Default : saved.Normalized();
                default:
                    return ThemePreference.Default;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return ThemePreference.Default; }
    }

    public void Save(ThemePreference preference)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(preference.Normalized(), Options));
        File.Move(temporary, path, true);
    }

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
}
