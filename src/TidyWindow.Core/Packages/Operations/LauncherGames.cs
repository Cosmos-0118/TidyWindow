using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Games that Windows lists as programs but that a game launcher installs and updates: Steam registers each as <c>Steam App 730</c>, the Riot Client as <c>Riot Game valorant.live</c>,
/// Ubisoft Connect as <c>Uplay Install 3539</c>, GOG Galaxy as an Inno Setup key (<c>1207658924_is1</c>) and Battle.net's games through <c>Blizzard Uninstaller.exe</c>. The Epic Games Launcher keeps its games out of the uninstall list altogether; <see cref="EpicGamesInventory"/> reads its manifests and gives each game an id starting <c>EPIC\</c>.
/// WinGet knows nothing of them, and a game must never be tied to an unrelated catalog package that happens to share its name, so these entries are left out of catalog matching and
/// their update path is the launcher's.
/// </summary>
public static partial class LauncherGames
{
    [GeneratedRegex(@"^Steam App \d+$", RegexOptions.IgnoreCase)]
    private static partial Regex Steam();

    [GeneratedRegex(@"^Riot Game .+$", RegexOptions.IgnoreCase)]
    private static partial Regex Riot();

    [GeneratedRegex(@"^Uplay Install \d+$", RegexOptions.IgnoreCase)]
    private static partial Regex Ubisoft();

    // An Inno Setup key is every installer's shape, so on its own it proves nothing: GOG's publisher or its Galaxy\Games folder has to say so too.
    [GeneratedRegex(@"^\d+_is1$", RegexOptions.IgnoreCase)]
    private static partial Regex Gog();

    /// <summary>The launcher that installs and updates the program with this uninstall-list key or full id (<c>ARP\Machine\X86\Steam App 730</c>), or null when it is not a launcher's game.</summary>
    public static string? UpdatedBy(string? keyOrId) => UpdatedBy(keyOrId, null, null, null);

    /// <summary>
    /// As <see cref="UpdatedBy(string?)"/>, with what the uninstall list also records about the program, which is what tells GOG's games (a generic <c>…_is1</c> key) and Battle.net's
    /// games (no key of their own) apart from any other program. Nothing here touches the disk.
    /// </summary>
    public static string? UpdatedBy(string? keyOrId, string? publisher = null, string? installLocation = null, string? uninstallString = null)
    {
        if (!string.IsNullOrWhiteSpace(keyOrId))
        {
            var key = keyOrId.Trim();
            if (key.StartsWith(@"EPIC\", StringComparison.OrdinalIgnoreCase) && key.Length > 5) return "Epic Games Launcher";
            var slash = key.LastIndexOf('\\');
            if (slash >= 0) key = key[(slash + 1)..];
            if (Steam().IsMatch(key)) return "Steam";
            if (Riot().IsMatch(key)) return "Riot Client";
            if (Ubisoft().IsMatch(key)) return "Ubisoft Connect";
            if (Gog().IsMatch(key) && (IsGogPublisher(publisher) || Has(installLocation, @"\GOG Galaxy\Games\"))) return "GOG Galaxy";
        }
        // Battle.net's own entry also removes itself through the Blizzard Uninstaller (--uid=battlenet): that one is the launcher, not a game it installed.
        if ((Has(uninstallString, "Blizzard Uninstaller.exe") || Has(uninstallString, @"\Battle.net\Agent\")) && !Has(uninstallString, "--uid=battlenet")) return "Battle.net";
        return null;
    }

    private static bool IsGogPublisher(string? publisher) => publisher is not null && publisher.Trim().Equals("GOG.com", StringComparison.OrdinalIgnoreCase);

    private static bool Has(string? text, string part) => text is { Length: > 0 } && text.Contains(part, StringComparison.OrdinalIgnoreCase);
}
