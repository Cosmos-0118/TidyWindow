namespace TidyWindow.Next.Core;

/// <summary>One app of the curated starter list. <see cref="Source"/> is <c>winget</c> (WinGet's own catalog) or <c>msstore</c> (the Microsoft Store, by its product id).</summary>
public sealed record StarterApp(string Id, string Name, string Category, string Source = "winget")
{
    /// <summary>The package the Install page shows and installs: the same one a search for it would give, so it shares the installed badge, the queue and the batch install.</summary>
    public Package ToPackage() => new(ManagerKind.Winget, Id, Name, "", Source);
}

/// <summary>
/// A short list of well-known apps for the Install page to show before anything is searched: no network and no search, so the page is useful the moment it opens. Every id is a WinGet
/// package id or a Microsoft Store product id that was checked against the catalog it comes from; the list never changes what a search finds.
/// </summary>
public static class StarterCatalog
{
    public const string Browsers = "Browsers", Utilities = "Utilities", Media = "Media", Developer = "Developer", Communication = "Communication", Store = "Store essentials";

    /// <summary>The category names in the order the page offers them.</summary>
    public static IReadOnlyList<string> Categories { get; } = [Browsers, Utilities, Media, Developer, Communication, Store];

    public static IReadOnlyList<StarterApp> Apps { get; } =
    [
        new("Google.Chrome", "Google Chrome", Browsers),
        new("Mozilla.Firefox", "Mozilla Firefox", Browsers),
        new("Brave.Brave", "Brave", Browsers),
        new("Vivaldi.Vivaldi", "Vivaldi", Browsers),
        new("Opera.Opera", "Opera", Browsers),

        new("7zip.7zip", "7-Zip", Utilities),
        new("voidtools.Everything", "Everything", Utilities),
        new("Microsoft.PowerToys", "PowerToys", Utilities),
        new("ShareX.ShareX", "ShareX", Utilities),
        new("Notepad++.Notepad++", "Notepad++", Utilities),
        new("WinDirStat.WinDirStat", "WinDirStat", Utilities),
        new("Bitwarden.Bitwarden", "Bitwarden", Utilities),

        new("VideoLAN.VLC", "VLC media player", Media),
        new("Spotify.Spotify", "Spotify", Media),
        new("OBSProject.OBSStudio", "OBS Studio", Media),
        new("Audacity.Audacity", "Audacity", Media),
        new("HandBrake.HandBrake", "HandBrake", Media),

        new("Git.Git", "Git", Developer),
        new("Microsoft.VisualStudioCode", "Visual Studio Code", Developer),
        new("Microsoft.WindowsTerminal", "Windows Terminal", Developer),
        new("Python.Python.3.13", "Python 3.13", Developer),
        new("OpenJS.NodeJS.LTS", "Node.js (LTS)", Developer),
        new("GitHub.GitHubDesktop", "GitHub Desktop", Developer),
        new("Microsoft.PowerShell", "PowerShell", Developer),

        new("Discord.Discord", "Discord", Communication),
        new("Zoom.Zoom", "Zoom Workplace", Communication),
        new("SlackTechnologies.Slack", "Slack", Communication),
        new("Telegram.TelegramDesktop", "Telegram Desktop", Communication),
        new("OpenWhisperSystems.Signal", "Signal", Communication),

        new("9NKSQGP7F2NH", "WhatsApp", Store, "msstore"),
        new("9NBLGGH516XP", "EarTrumpet", Store, "msstore"),
        new("9PF4KZ2VN4W9", "TranslucentTB", Store, "msstore"),
        new("9WZDNCRFJ3TJ", "Netflix", Store, "msstore"),
        new("9PFHDD62MXS1", "Apple Music", Store, "msstore"),
        new("9NM4T8B9JQZ1", "Apple TV", Store, "msstore"),
        new("9PKTQ5699M62", "iCloud", Store, "msstore"),
        new("9MV0B5HZVK9Z", "Xbox", Store, "msstore")
    ];

    /// <summary>The apps of <paramref name="category"/>, or all of them when it is null or not one of <see cref="Categories"/>.</summary>
    public static IReadOnlyList<Package> Packages(string? category = null) =>
        [.. Apps.Where(x => category is null || !Categories.Contains(category) || x.Category == category).Select(x => x.ToPackage())];
}
