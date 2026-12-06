using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>One theme as the sidebar menu shows it: its name and a four-colour swatch drawn in that theme's own colours.</summary>
public sealed class ThemeOption : ObservableState
{
    private bool selected;
    internal ThemeOption(AppTheme theme) => Theme = theme;
    internal AppTheme Theme { get; }

    public string Name => Theme.Name;
    public string Kind => Theme.IsLight ? "Light" : "Dark";
    public bool IsSelected => selected;
    public Visibility SelectedVisibility => selected ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => selected ? $"{Name}, {Kind.ToLowerInvariant()} theme, in use" : $"{Name}, {Kind.ToLowerInvariant()} theme";

    internal void SetSelected(bool value)
    {
        if (selected == value) return;
        selected = value;
        Changed(nameof(IsSelected)); Changed(nameof(SelectedVisibility)); Changed(nameof(AutomationName));
    }

    // The four dots of the swatch
    public Brush SwatchCanvas => BrushCache.Of(Theme.SwatchCanvas);
    public Brush SwatchPrimary => BrushCache.Of(Theme.SwatchPrimary);
    public Brush SwatchGood => BrushCache.Of(Theme.SwatchGood);
    public Brush SwatchAccent => BrushCache.Of(Theme.SwatchAccent);
}

public sealed class ThemeOptionGroup(string title, IReadOnlyList<ThemeOption> items)
{
    public string Title { get; } = title;
    public IReadOnlyList<ThemeOption> Items { get; } = items;
}

/// <summary>
/// What the sidebar's theme menu shows: every theme, which one is on, and whether Windows picks between the favourite dark and light themes.
/// Choices are raised as events and handled by the window, which applies and saves them, then calls <see cref="Refresh"/>.
/// </summary>
public sealed class ThemeChooser : ObservableState
{
    private readonly ThemeOption[] options = ThemeCatalog.All.Select(t => new ThemeOption(t)).ToArray();
    private bool follow = ThemePreference.Default.FollowSystem;
    private string paired = "";

    public ThemeChooser()
    {
        Groups = [.. Enum.GetValues<ThemeGroup>().Select(g => new ThemeOptionGroup(ThemeCatalog.Title(g), options.Where(o => o.Theme.Group == g).ToArray()))];
    }

    /// <summary>The themes in their three groups, for the compact menu.</summary>
    public IReadOnlyList<ThemeOptionGroup> Groups { get; }

    /// <summary>"Dark: Nord · Light: GitHub Light" while following Windows, so it is clear what each Windows mode will show.</summary>
    public string PairedText => paired;
    public Visibility PairedVisibility => paired.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool FollowSystem
    {
        get => follow;
        set { if (follow == value) return; follow = value; Changed(); FollowRequested?.Invoke(value); }
    }

    internal event Action<AppTheme>? Picked;
    internal event Action<bool>? FollowRequested;

    public void Choose(ThemeOption option) => Picked?.Invoke(option.Theme);

    /// <summary>Shows which theme is on and what the saved choice is.</summary>
    internal void Refresh(ThemePreference preference, AppTheme theme)
    {
        foreach (var option in options) option.SetSelected(option.Theme.Id == theme.Id);
        paired = preference.FollowSystem
            ? $"Dark: {ThemeCatalog.Get(preference.DarkThemeId, false).Name} · Light: {ThemeCatalog.Get(preference.LightThemeId, true).Name}"
            : "";
        Changed(nameof(PairedText)); Changed(nameof(PairedVisibility));
        if (follow != preference.FollowSystem) { follow = preference.FollowSystem; Changed(nameof(FollowSystem)); }
    }
}
