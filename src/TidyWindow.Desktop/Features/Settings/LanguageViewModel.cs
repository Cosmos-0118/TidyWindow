using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>One language in the picker.</summary>
public sealed record LanguageChoice(string Code, string Label)
{
    public override string ToString() => Label;
}

/// <summary>The Language card on the Settings page: which language is in use, and the tools a translator needs.</summary>
public sealed class LanguageViewModel : ObservableState
{
    private IReadOnlyList<LanguageChoice> choices = [];
    private string status = "";

    public LanguageViewModel() => Refresh();

    public bool FollowSystem => LocalizationEngine.Preference.FollowSystem;
    public IReadOnlyList<LanguageChoice> Choices => choices;
    public LanguageChoice? Selected => choices.FirstOrDefault(c => c.Code.Equals(L.Current.ActiveLocale, StringComparison.OrdinalIgnoreCase));

    public string Subtitle
    {
        get
        {
            var name = L.Current.Active?.NativeName ?? "English";
            if (!FollowSystem) return L.Format("settings.language.using", ("language", name));
            var matched = L.Current.ActiveLocale == PseudoLocalizer.Code || Bcp47Fallback.Language(L.Current.ActiveLocale) == Bcp47Fallback.Language(LocalizationEngine.SystemCode);
            return matched
                ? L.Format("settings.language.matched", ("language", name))
                : L.Format("settings.language.fallback", ("language", name), ("system", LocalizationEngine.SystemCode));
        }
    }

    /// <summary>What an import, export or reload came to, and any language file that could not be read.</summary>
    public string Status
    {
        get
        {
            var broken = L.Current.AvailableLocales.Where(l => l.LoadError is not null).Select(l => L.Format("settings.language.broken", ("language", l.NativeName), ("error", l.LoadError)));
            return string.Join(Environment.NewLine, broken.Prepend(status).Where(x => x.Length > 0));
        }
    }
    public Visibility StatusVisibility => Status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Who translated the language in use; empty for English.</summary>
    public IReadOnlyList<string> Authors => L.Current.Active is { Code: not Bcp47Fallback.English } active ? [.. active.Authors] : [];
    public string Attribution => Authors.Count > 0 ? L.Format("settings.language.translated_by", ("authors", string.Join(", ", Authors))) : "";

    public void SetFollowSystem(bool follow)
    {
        if (follow == FollowSystem) return;
        status = "";
        // Turning it off keeps the language on screen.
        LocalizationEngine.Apply(new LanguagePreference(follow, follow ? LocalizationEngine.Preference.LanguageCode : L.Current.ActiveLocale));
    }

    public void Pick(LanguageChoice choice)
    {
        if (!FollowSystem && choice.Code.Equals(L.Current.ActiveLocale, StringComparison.OrdinalIgnoreCase)) return;
        status = "";
        LocalizationEngine.Apply(new LanguagePreference(false, choice.Code));
    }

    public void Reload() => Try(() =>
    {
        LocalizationEngine.Reload();
        status = L.Get("settings.language.reloaded");
    });

    public void Import(string path) => Try(() =>
    {
        var code = LocalizationEngine.ImportLocaleFile(path);
        status = L.Format("settings.language.imported", ("code", code));
    });

    public void Export(string path) => Try(() =>
    {
        LocalizationEngine.ExportEnglishTemplate(path);
        status = L.Format("settings.language.exported", ("path", path));
    });

    public void OpenFolder() => Try(LocalizationEngine.OpenCustomLocalesFolder);

    /// <summary>Reads the list of languages and every sentence on the card again.</summary>
    public void Refresh()
    {
        choices = L.Current.AvailableLocales.Select(l => new LanguageChoice(l.Code, Describe(l))).ToList();
        if (L.Current.ActiveLocale == PseudoLocalizer.Code) choices = [.. choices, new LanguageChoice(PseudoLocalizer.Code, "Pseudo (qps-ploc)")];
        NotifyAllChanged();
    }

    private static string Describe(LocaleMetadata locale)
    {
        var label = locale.NativeName.Equals(locale.EnglishName, StringComparison.OrdinalIgnoreCase) ? locale.NativeName : $"{locale.NativeName} ({locale.EnglishName})";
        if (locale.Percent < 100) label += " · " + L.Format("settings.language.percent", ("percent", locale.Percent));
        if (locale.Source == LocaleSource.Custom) label += " · " + L.Get("settings.language.custom");
        if (locale.LoadError is not null) label += " · " + L.Get("settings.language.error_badge");
        return label;
    }

    private void Try(Action action)
    {
        try { action(); }
        catch (LocaleFormatException ex) { status = L.Format("settings.language.import_failed", ("reason", L.Format("settings.language.fault." + Key(ex.Fault), ("detail", ex.Detail)))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            status = L.Format("settings.language.failed", ("reason", ex.Message));
        }
        Refresh();
    }

    private static string Key(LocaleFault fault) => fault switch
    {
        LocaleFault.TooLarge => "too_large",
        LocaleFault.NotUtf8 => "not_utf8",
        LocaleFault.NotJson => "not_json",
        LocaleFault.DuplicateKey => "duplicate_key",
        LocaleFault.BadCode => "bad_code",
        LocaleFault.Empty => "empty",
        _ => "not_object"
    };
}
