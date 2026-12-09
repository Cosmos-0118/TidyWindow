using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>Which Discord an installed app is: its channel, the folder it lives in, its launcher, and the processor its package id names (null when it names none).</summary>
internal sealed record DiscordTarget(string Channel, string Name, string Folder, string Exe, string? Arch);

/// <summary>
/// What the update check (<see cref="VendorUpdateCheck"/>) and the updater (<see cref="NativeUpdate"/>) both need to know about Discord, in one place so the ids they answer for cannot drift apart:
/// the WinGet ids (<c>Discord.Discord</c>, <c>.PTB</c>, <c>.Canary</c>, with an optional <c>.x86</c>, <c>.x64</c> or <c>.arm64</c>), the registry keys of an install WinGet never tied to a package
/// (<c>ARP\User\X64\Discord</c>, <c>…\DiscordPTB</c>, <c>…\DiscordCanary</c>), where Discord keeps its files, and the per-PC id its own updater sends with every update question.
/// </summary>
internal static partial class DiscordApp
{
    [GeneratedRegex(@"^Discord\.Discord(?:\.(?<channel>PTB|Canary))?(?:\.(?<arch>x86|x64|arm64))?$", RegexOptions.IgnoreCase)]
    private static partial Regex WingetId();

    [GeneratedRegex(@"^ARP\\[^\\]+\\[^\\]+\\Discord(?<channel>PTB|Canary)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ArpId();

    // Squirrel's per-version folder, which the registry often names instead of Discord's own folder.
    [GeneratedRegex(@"^app-\d", RegexOptions.IgnoreCase)]
    private static partial Regex VersionFolder();

    private static readonly string[] Architectures = ["x86", "x64", "arm64"];

    /// <summary>Whether a package id (WinGet's or the registry's) is one of Discord's.</summary>
    public static bool Handles(string id) => Match(id) is not null;

    /// <summary>The Discord a package is: by its package id, else by its own id (as an installed program WinGet never tied to a package has none but its registry key). Null for anything else.</summary>
    public static DiscordTarget? Match(ManagedPackage app) => Match(app.UpdateId) ?? Match(app.Id);

    public static DiscordTarget? Match(string id)
    {
        var winget = WingetId().Match(id);
        var m = winget.Success ? winget : ArpId().Match(id);
        if (!m.Success) return null;
        var arch = m.Groups["arch"].Success ? m.Groups["arch"].Value.ToLowerInvariant() : null;
        return (m.Groups["channel"].Success ? m.Groups["channel"].Value.ToLowerInvariant() : "stable") switch
        {
            "ptb" => new("ptb", "Discord PTB", "DiscordPTB", "DiscordPTB.exe", arch),
            "canary" => new("canary", "Discord Canary", "DiscordCanary", "DiscordCanary.exe", arch),
            _ => new("stable", "Discord", "Discord", "Discord.exe", arch)
        };
    }

    /// <summary>
    /// The folders Discord's own files (its launcher, <c>installer.db</c>) can be in, best first: the registry names either that folder or the <c>app-&lt;version&gt;</c> folder inside it (then the folder above it is meant),
    /// then the standard folder of the channel under <paramref name="localAppData"/>.
    /// </summary>
    public static IReadOnlyList<string> Roots(string? installLocation, DiscordTarget target, string localAppData)
    {
        var roots = new List<string>();
        if (installLocation?.Trim().Trim('"') is { Length: > 0 } where && Path.IsPathFullyQualified(where))
        {
            var trimmed = where.TrimEnd('\\', '/');
            if (trimmed.Length > 0)
            {
                // An app-<version> folder holds the client itself, never the launcher or installer.db: only the folder above it can.
                if (!VersionFolder().IsMatch(Path.GetFileName(trimmed))) roots.Add(trimmed);
                else if (Path.GetDirectoryName(trimmed) is { Length: > 0 } parent) roots.Add(parent);
            }
        }
        roots.Add(Path.Combine(localAppData, target.Folder));
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Reads Discord's <c>installer.db</c> (its updater's SQLite file, <c>key_values(key, value)</c>) without locking it: the <c>install_id</c> every update question carries (Discord rolls a release out to a share of those ids,
    /// so the answer depends on it), and the processor the channel is installed for (<c>host/app/&lt;channel&gt;/win/&lt;arch&gt;</c>). A value that is not what it should be is ignored. Each part is null when it is not there.
    /// </summary>
    /// <param name="preferredArch">Which one to take when the file names more than one.</param>
    public static (string? InstallId, string? Arch) ReadInstallState(string databasePath, string channel, string preferredArch)
    {
        try
        {
            using var db = SqliteDb.OpenImmutable(databasePath);
            if (db?.Query("SELECT key, value FROM key_values WHERE key = 'install_id' OR key LIKE 'host/app/%'") is not { } rows) return (null, null);
            string? installId = null;
            var architectures = new List<string>();
            var prefix = $"host/app/{channel}/win/";
            foreach (var row in rows)
            {
                if (row.Length < 2 || row[0] is not { } key) continue;
                if (key.Equals("install_id", StringComparison.Ordinal)) installId = InstallId(row[1]) ?? installId;
                else if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && key[prefix.Length..].ToLowerInvariant() is var arch && Architectures.Contains(arch) && !architectures.Contains(arch)) architectures.Add(arch);
            }
            var chosen = architectures.Contains(preferredArch) ? preferredArch : architectures.Count == 1 ? architectures[0] : null;
            return (installId, chosen);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { return (null, null); }
    }

    // The value is a JSON string holding a GUID: "e74b3eb7-45b0-472a-a692-b023b6e48c1c".
    private static string? InstallId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.String && Guid.TryParse(document.RootElement.GetString(), out var guid) ? guid.ToString("D") : null;
        }
        catch (JsonException) { return null; }
    }
}
