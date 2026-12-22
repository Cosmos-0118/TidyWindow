namespace TidyWindow.Next.Core;

/// <summary>Where a language's text came from. A later source overrides an earlier one, key by key.</summary>
public enum LocaleSource { Embedded, Bundled, Custom }

/// <summary>One language as the picker shows it.</summary>
public sealed record LocaleMetadata(
    string Code,
    string NativeName,
    string EnglishName,
    string Direction,
    IReadOnlyList<string> Authors,
    int SchemaVersion,
    LocaleSource Source,
    int UiTranslatedCount,
    int UiTotalCount,
    int CatalogTranslatedCount,
    int CatalogTotalCount,
    string? LoadError = null,
    string? FilePath = null)
{
    public bool IsRightToLeft => Direction.Equals("rtl", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whole percent of the interface text that is translated. Rounded down, so 100 means every string.</summary>
    public int UiPercent => UiTotalCount == 0 ? 100 : (int)(UiTranslatedCount * 100L / UiTotalCount);
}
