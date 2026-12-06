namespace TidyWindow.Next.Desktop;

/// <summary>
/// The built-in themes. Colours are taken from Vireo's theme list (the same editor and terminal palettes people already know), reduced to the
/// colours this app uses; <see cref="AppTheme.Build"/> derives the rest. Plain .NET, so the tests can check every palette.
/// </summary>
internal static class ThemeCatalog
{
    public const string DefaultDarkId = "tokyo-night";
    public const string DefaultLightId = "github-light";

    /// <summary>Popular dark themes, popular light themes, then the originals, each group in the order the pickers show them.</summary>
    public static IReadOnlyList<AppTheme> All { get; } = Create();

    public static AppTheme DefaultDark { get; } = All.First(t => t.Id == DefaultDarkId);
    public static AppTheme DefaultLight { get; } = All.First(t => t.Id == DefaultLightId);

    public static AppTheme? Find(string? id) => id is null ? null : All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The theme with this id, or the default of the given kind when the id is missing or unknown (a theme removed in a later version).</summary>
    public static AppTheme Get(string? id, bool light) => Find(id) ?? (light ? DefaultLight : DefaultDark);

    public static IEnumerable<AppTheme> In(ThemeGroup group) => All.Where(t => t.Group == group);

    public static string Title(ThemeGroup group) => group switch { ThemeGroup.Dark => "Popular Dark", ThemeGroup.Light => "Popular Light", _ => "Originals" };

    // Column order: id, name, tagline, light?, group, then titleBar, sidebar, canvas, panel, elevated, hover, active, input, border, text, muted, dim,
    // accent, accentHover, accentFg, good, warn, error, info (terminal blue), violet (terminal magenta), keyword, string.
    private static IReadOnlyList<AppTheme> Create() =>
    [
        AppTheme.Build("tokyo-night", "Tokyo Night", "Neon-lit Tokyo after dark.", false, ThemeGroup.Dark,
            "#11121a", "#15161f", "#1a1b26", "#15161f", "#23273a", "#252a3f", "#2f354f", "#13141d", "#2b3048", "#d5dcf8", "#9aa5ce", "#6e78a4", "#7aa2f7", "#8eb0fb", "#11121a", "#9ece6a", "#e0af68", "#f7768e", "#7aa2f7", "#bb9af7", "#bb9af7", "#9ece6a"),
        AppTheme.Build("catppuccin-mocha", "Catppuccin Mocha", "Soothing pastels on a warm dark base.", false, ThemeGroup.Dark,
            "#11111b", "#181825", "#1e1e2e", "#181825", "#2a2b3d", "#2e3044", "#383a52", "#141421", "#33354a", "#dce2fa", "#a6adc8", "#7c819a", "#cba6f7", "#d7b9fa", "#11111b", "#a6e3a1", "#f9e2af", "#f38ba8", "#89b4fa", "#f5c2e7", "#cba6f7", "#a6e3a1"),
        AppTheme.Build("dracula", "Dracula", "Vivid purples and pinks on charcoal.", false, ThemeGroup.Dark,
            "#191a21", "#21222c", "#282a36", "#21222c", "#2f3241", "#343746", "#44475a", "#1e1f29", "#3a3c4e", "#f8f8f2", "#b2b6cc", "#7480ad", "#bd93f9", "#caa8fb", "#191a21", "#50fa7b", "#f1fa8c", "#ff5555", "#bd93f9", "#ff79c6", "#ff79c6", "#f1fa8c"),
        AppTheme.Build("nord", "Nord", "Cool, muted arctic blues.", false, ThemeGroup.Dark,
            "#262b35", "#2a303b", "#2e3440", "#2a303b", "#353c4a", "#3b4252", "#434c5e", "#272c36", "#3e4554", "#eceff4", "#aeb6c5", "#7b8598", "#88c0d0", "#9fcfdc", "#2e3440", "#a3be8c", "#ebcb8b", "#d0737c", "#81a1c1", "#b48ead", "#81a1c1", "#a3be8c"),
        AppTheme.Build("one-dark-pro", "One Dark Pro", "The classic editor palette, in dark.", false, ThemeGroup.Dark,
            "#181a1f", "#1d2026", "#23272e", "#1d2026", "#2b303a", "#2e3440", "#383f4d", "#191c22", "#343a46", "#cfd6e2", "#939ba8", "#717988", "#61afef", "#78bcf2", "#181a1f", "#98c379", "#e5c07b", "#e06c75", "#61afef", "#c678dd", "#c678dd", "#98c379"),
        AppTheme.Build("gruvbox-dark", "Gruvbox Dark", "Retro warm tones, easy on the eyes.", false, ThemeGroup.Dark,
            "#181a1b", "#1d2021", "#282828", "#1d2021", "#32302f", "#3c3836", "#504945", "#202020", "#38342f", "#ebdbb2", "#bdae93", "#928374", "#d79921", "#fabd2f", "#1d2021", "#b8bb26", "#fabd2f", "#fb4934", "#83a598", "#d3869b", "#fb4934", "#b8bb26"),
        AppTheme.Build("rose-pine", "Rosé Pine", "Soft dusk, rose and gold.", false, ThemeGroup.Dark,
            "#121019", "#16141f", "#191724", "#16141f", "#1f1d2e", "#26233a", "#403d52", "#14121c", "#2a273f", "#e0def4", "#908caa", "#6e6a86", "#c4a7e7", "#d2bcee", "#191724", "#9ccfd8", "#f6c177", "#eb6f92", "#9ccfd8", "#c4a7e7", "#3e8fb0", "#f6c177"),
        AppTheme.Build("monokai-pro", "Monokai Pro", "High-energy colour on warm charcoal.", false, ThemeGroup.Dark,
            "#19181a", "#221f22", "#2d2a2e", "#221f22", "#363337", "#3a373b", "#454246", "#1f1c20", "#403e41", "#fcfcfa", "#c1c0c0", "#939293", "#ffd866", "#ffe28a", "#2d2a2e", "#a9dc76", "#fc9867", "#ff6188", "#fc9867", "#ab9df2", "#ff6188", "#ffd866"),
        AppTheme.Build("kanagawa-wave", "Kanagawa Wave", "Ink-wash blues under the great wave.", false, ThemeGroup.Dark,
            "#16161d", "#1a1a22", "#1f1f28", "#1a1a22", "#2a2a37", "#2a2a37", "#363646", "#16161d", "#2e2e3c", "#dcd7ba", "#a8a48e", "#727169", "#7e9cd8", "#93aee0", "#16161d", "#98bb6c", "#dca561", "#e46876", "#7e9cd8", "#957fb8", "#957fb8", "#98bb6c"),
        AppTheme.Build("everforest-dark", "Everforest Dark", "Calm forest greens.", false, ThemeGroup.Dark,
            "#232a2e", "#272e33", "#2d353b", "#272e33", "#343f44", "#3d484d", "#475258", "#232a2e", "#3a4449", "#d3c6aa", "#9da9a0", "#7a8478", "#a7c080", "#b8cd96", "#232a2e", "#a7c080", "#dbbc7f", "#e67e80", "#7fbbb3", "#d699b6", "#e67e80", "#83c092"),
        AppTheme.Build("github-dark-dimmed", "GitHub Dark Dimmed", "GitHub dark, a little softer.", false, ThemeGroup.Dark,
            "#161b22", "#1c2128", "#22272e", "#1c2128", "#2b3139", "#2d333b", "#373e47", "#191e24", "#373e47", "#cdd9e5", "#8b949e", "#6c7682", "#539bf5", "#6cb6ff", "#ffffff", "#57ab5a", "#daaa3f", "#f47067", "#539bf5", "#b083f0", "#f47067", "#96d0ff"),
        AppTheme.Build("solarized-dark", "Solarized Dark", "Precise colour on deep teal.", false, ThemeGroup.Dark,
            "#001f27", "#00252f", "#002b36", "#00252f", "#073642", "#073642", "#0a4050", "#00212a", "#0b3d49", "#93a1a1", "#839496", "#62777e", "#268bd2", "#3d9be0", "#fdf6e3", "#859900", "#b58900", "#dc322f", "#268bd2", "#d33682", "#859900", "#2aa198"),
        AppTheme.Build("vscode-dark-plus", "VS Code Dark+", "The familiar editor default.", false, ThemeGroup.Dark,
            "#131417", "#18191c", "#1e1f22", "#16171a", "#26282e", "#2a2d35", "#323743", "#141518", "#2e3139", "#e4e7ee", "#9da5b4", "#727a88", "#2f81f7", "#4b93f8", "#ffffff", "#4ade80", "#fbbf24", "#f87171", "#3b8eea", "#d670d6", "#569cd6", "#ce9178"),
        AppTheme.Build("github-light", "GitHub Light", "Clean, crisp and familiar.", true, ThemeGroup.Light,
            "#eef1f5", "#f6f8fa", "#ffffff", "#f6f8fa", "#ffffff", "#eaeef2", "#dde3ea", "#ffffff", "#d0d7de", "#1f2328", "#57606a", "#76808b", "#0969da", "#0550ae", "#ffffff", "#1a7f37", "#9a6700", "#cf222e", "#0969da", "#8250df", "#cf222e", "#0a3069"),
        AppTheme.Build("catppuccin-latte", "Catppuccin Latte", "Creamy pastels on light.", true, ThemeGroup.Light,
            "#dce0e8", "#e6e9ef", "#eff1f5", "#e6e9ef", "#f5f6f9", "#dce0e8", "#ccd0da", "#f5f6f9", "#ccd0da", "#4c4f69", "#6c6f85", "#8c8fa1", "#8839ef", "#7428d8", "#ffffff", "#40a02b", "#df8e1d", "#d20f39", "#1e66f5", "#ea76cb", "#8839ef", "#40a02b"),
        AppTheme.Build("rose-pine-dawn", "Rosé Pine Dawn", "Morning light, soft rose.", true, ThemeGroup.Light,
            "#f2e9e1", "#f5eee6", "#faf4ed", "#f5eee6", "#fffaf3", "#f2e9e1", "#dfdad9", "#fffaf3", "#e6ddd5", "#575279", "#797593", "#9893a5", "#907aa9", "#7d669a", "#fffaf3", "#3d7f8a", "#c98522", "#b4637a", "#56949f", "#907aa9", "#286983", "#c98522"),
        AppTheme.Build("solarized-light", "Solarized Light", "Warm paper, precise contrast.", true, ThemeGroup.Light,
            "#eee8d5", "#f5efdc", "#fdf6e3", "#f5efdc", "#fffbf0", "#eee8d5", "#e4dcc4", "#fffbf0", "#e0d8c0", "#4f6369", "#657b83", "#93a1a1", "#268bd2", "#1a73b5", "#fdf6e3", "#6f8000", "#b58900", "#dc322f", "#268bd2", "#d33682", "#859900", "#2aa198"),
        AppTheme.Build("abyssal", "Abyssal", "Bioluminescence at four thousand meters.", false, ThemeGroup.Originals,
            "#060a10", "#080d14", "#0a1018", "#080d14", "#121b27", "#14202d", "#1b2b3c", "#070b11", "#17232f", "#cfe3f0", "#8aa3b8", "#5b7489", "#3ee6d0", "#6befdc", "#04131a", "#4ee6a0", "#ffc66b", "#ff6b8b", "#62b6ff", "#a78bfa", "#a78bfa", "#7ee0a8"),
        AppTheme.Build("ember", "Ember", "Coals after midnight. Warm, low-glare, kind to tired eyes.", false, ThemeGroup.Originals,
            "#120f0c", "#171310", "#1c1714", "#171310", "#272019", "#2b231c", "#382d23", "#14110e", "#30271f", "#f0e2d0", "#b8a48e", "#857360", "#ff8a3d", "#ffa060", "#1c1714", "#b9c76a", "#ffc24b", "#ff5f4a", "#8fb3d9", "#d59ac4", "#ff7a45", "#c8cf7e"),
        AppTheme.Build("orchid-dusk", "Orchid Dusk", "The ten minutes after sunset, on loop.", false, ThemeGroup.Originals,
            "#130f19", "#18131f", "#1d1726", "#18131f", "#272033", "#2b2338", "#372d48", "#151019", "#2f263d", "#ece2f5", "#b0a1c4", "#7e7094", "#ff7eb6", "#ff99c6", "#1d1726", "#7ee2b8", "#ffd38a", "#ff6b81", "#8fb8ff", "#ff7eb6", "#ff7eb6", "#ffd38a"),
        AppTheme.Build("red-eyed", "Red-Eyed Vireo", "Olive plumage, crimson eye.", false, ThemeGroup.Originals,
            "#121510", "#161a14", "#1a1e18", "#161a14", "#232a21", "#262e24", "#30392d", "#13160f", "#2b3328", "#e3e7d6", "#a4ad94", "#76806a", "#b5cc5c", "#c6db72", "#121510", "#8fc46a", "#e6c15c", "#ef5a6f", "#7fa8c9", "#c48bc9", "#ef5a6f", "#b5cc5c"),
        AppTheme.Build("risograph", "Risograph", "Two-color print on cream stock: pink ink, teal ink.", true, ThemeGroup.Originals,
            "#e8e0cf", "#efe8da", "#f7f2e8", "#efe8da", "#fcf9f2", "#e9e1d1", "#ded4bf", "#fcf9f2", "#ddd3bf", "#2a2833", "#5f5a66", "#8d8678", "#d62e7a", "#bb2268", "#ffffff", "#1a8a6e", "#b06d00", "#d0342c", "#3b4cc0", "#d62e7a", "#d62e7a", "#0f7f8c"),
        AppTheme.Build("morning-fog", "Morning Fog", "A coastal morning before the sun burns through.", true, ThemeGroup.Originals,
            "#e4e8ed", "#eceff3", "#f4f6f8", "#eceff3", "#ffffff", "#e3e8ee", "#d6dde6", "#ffffff", "#d5dce4", "#26303b", "#56636f", "#8592a0", "#3f8a74", "#337160", "#ffffff", "#2f8a52", "#a86b12", "#c2414b", "#2b6cb0", "#9a4a8a", "#5b5fc7", "#3f8a74")
    ];
}
