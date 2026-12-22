using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Dispatching;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Puts a language on the whole app while it runs, the way <see cref="ThemeEngine"/> does a theme: it builds the words for the saved
/// choice, swaps them into <see cref="L"/> and tells the interface to read again.
/// </summary>
internal static class LocalizationEngine
{
    private static readonly LanguageSettings Settings = new(LanguageSettings.DefaultPath);
    private static DispatcherQueue? dispatcher;

    /// <summary>Windows' display language, read before the app sets any culture of its own.</summary>
    public static string SystemCode { get; private set; } = CultureInfo.CurrentUICulture.Name;

    public static LanguagePreference Preference { get; private set; } = LanguagePreference.Default;

    public static string CustomDirectory => LocaleLoader.DefaultCustomDirectory;

    /// <summary>Raised on the interface thread after the words changed.</summary>
    public static event EventHandler? Changed;

    /// <summary>Reads the saved choice. Runs before the interface starts, so that even a refusal to start speaks the right language.</summary>
    public static void Initialize()
    {
        SystemCode = CultureInfo.CurrentUICulture.Name;
        Preference = Settings.Load();
        Use();
    }

    public static void Attach(DispatcherQueue queue) => dispatcher = queue;

    /// <summary>Switches language and remembers the choice. A choice that cannot be saved still applies until the app closes.</summary>
    public static void Apply(LanguagePreference preference)
    {
        Preference = preference.Normalized();
        try { Settings.Save(Preference); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.TraceWarning("The language choice was not saved: " + ex.Message); }
        Reload();
    }

    /// <summary>Reads the locale files from disk again, so a translator sees an edit without restarting.</summary>
    public static void Reload()
    {
        Use();
        if (dispatcher is null || dispatcher.HasThreadAccess) Announce();
        else dispatcher.TryEnqueue(Announce);
    }

    private static void Announce()
    {
        ObservableState.RelocalizeAll();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Installs a translation file into the person's folder and switches to it.</summary>
    /// <returns>The language code that was installed.</returns>
    public static string ImportLocaleFile(string sourcePath)
    {
        var code = LocaleFiles.Import(sourcePath, CustomDirectory);
        Apply(new LanguagePreference(false, code));
        return code;
    }

    public static void ExportEnglishTemplate(string destinationPath) => LocaleFiles.ExportEnglishTemplate(destinationPath);

    public static void OpenCustomLocalesFolder()
    {
        Directory.CreateDirectory(CustomDirectory);
        using var _ = Process.Start(new ProcessStartInfo(CustomDirectory) { UseShellExecute = true });
    }

    private static void Use()
    {
        var packs = LocaleLoader.Load(LocaleLoader.DefaultBundledDirectory, CustomDirectory);
        var localizer = Localizer.Create(packs, Preference.FollowSystem ? SystemCode : Preference.LanguageCode, PseudoLocalizer.Requested);
        CultureInfo.DefaultThreadCurrentUICulture = localizer.Culture;
        CultureInfo.CurrentUICulture = localizer.Culture;
        L.Use(localizer);
    }
}
