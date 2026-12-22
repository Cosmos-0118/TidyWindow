namespace TidyWindow.Next.Core;

/// <summary>Moving translation files in and out of the person's own locales folder.</summary>
public static class LocaleFiles
{
    /// <summary>
    /// Checks a translation file and copies it into <paramref name="customDirectory"/> as "code.json". The name comes from the file's
    /// own _meta.code, which must be a plain language code, so nothing in the file can choose where it lands.
    /// </summary>
    /// <returns>The language code that was installed.</returns>
    /// <exception cref="LocaleFormatException">The file cannot be used; nothing was written.</exception>
    public static string Import(string sourcePath, string customDirectory)
    {
        var content = LocaleLoader.ReadCapped(sourcePath);
        var pack = new LocalePack { Code = Bcp47Fallback.English, Source = LocaleSource.Custom };
        LocaleLoader.Read(pack, LocaleLoader.UiName, content);
        if (!Bcp47Fallback.IsValid(pack.MetaCode)) throw new LocaleFormatException(LocaleFault.BadCode, pack.MetaCode ?? "");
        if (pack.Ui.Count == 0) throw new LocaleFormatException(LocaleFault.Empty);
        var code = Bcp47Fallback.Normalize(pack.MetaCode!);
        Directory.CreateDirectory(customDirectory);
        var target = Path.Combine(customDirectory, code + ".json");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, target, true);
        return code;
    }

    /// <summary>Writes the built-in English interface file, the starting point for a new translation.</summary>
    public static void ExportEnglishTemplate(string destinationPath)
    {
        using var source = typeof(LocaleFiles).Assembly.GetManifestResourceStream("locales.en.ui.json")
            ?? throw new InvalidOperationException("The English text is missing from the app.");
        using var target = File.Create(destinationPath);
        source.CopyTo(target);
    }
}
