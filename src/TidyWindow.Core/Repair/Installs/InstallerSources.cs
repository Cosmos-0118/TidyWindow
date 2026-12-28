using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// What the person allowed for one repair: fetching the original installer from WinGet, and folders to look in for it.
/// <paramref name="RestoreOnly"/> never gives up on a program that is still on the PC by removing its record: it either puts back what that record needs or leaves it alone.
/// </summary>
/// <param name="RemoveProgramFolders">When a program's record is removed, also set aside the program's own folder (under Program Files or the per-user Programs folder). Off unless the person asks: the folder may hold their own files.</param>
public sealed record RepairOptions(bool Download = false, IReadOnlyList<string>? Folders = null, bool RestoreOnly = false, bool RemoveProgramFolders = false);

/// <summary>A package WinGet itself matched to a program that is installed, at the version that is installed; an empty version is the newest one.</summary>
/// <param name="Portable">Only WinGet's unpacked kind of it will do: the same package may also come as an installer, which would put a second copy on the PC.</param>
/// <param name="Machine">Installed for everyone (true) or for this account (false), which is what the new copy has to be as well; null when it does not matter.</param>
/// <param name="Architecture">x64 or x86 when only that one will do.</param>
/// <param name="Source">WinGet's own list (winget) or the Microsoft Store (msstore).</param>
public sealed record WingetMatch(string Id, string Name, string Version, bool Portable = false, bool? Machine = null, string? Architecture = null, string Source = "winget");

/// <summary>Gets the original installer of a program whose own copy is gone. Every file it returns is checked against the program before it is used.</summary>
public interface IInstallerFetcher
{
    /// <summary>The WinGet package for an installed program, only when WinGet lists that exact name at that exact version.</summary>
    WingetMatch? Match(string name, string version, CancellationToken cancellationToken = default);
    /// <summary>The package a Store-style app that is installed comes from, in its newest version; Windows ties the two together exactly, by the app's family.</summary>
    WingetMatch? MatchStoreApp(string title, CancellationToken cancellationToken = default) => null;
    /// <summary>Downloads that exact version into <paramref name="folder"/> and returns the files. WinGet checks them against the hash in its manifest.</summary>
    IReadOnlyList<string> Download(WingetMatch match, string folder, string? architecture, CancellationToken cancellationToken);
    /// <summary>Runs that version's own installer over the installed one, which gives programs such as Inno Setup and NSIS ones their uninstaller back.</summary>
    RunResult Reinstall(WingetMatch match, CancellationToken cancellationToken);
}

[SupportedOSPlatform("windows")]
public sealed partial class WingetFetcher : IInstallerFetcher
{
    public WingetMatch? Match(string name, string version, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var result = Run(TimeSpan.FromSeconds(60), cancellationToken, "list", "--name", name, "--exact", "--source", "winget", "--accept-source-agreements", "--disable-interactivity");
        // WinGet fills the Id column only for a program it has matched to a package, and its Version column is the version it worked out
        // for the installed program (Python's entry says 3.13.16150.0, WinGet says 3.13.16), which is the one its package list uses.
        // It exits non-zero when it has no such installed program, which is when the search below is the only way to a package.
        foreach (var row in result.ExitCode == 0 ? PackageOutputParser.Parse(ManagerKind.Winget, result.Output, 20) : [])
            if (PackageOutputParser.IsSafeId(row.Id) && PackageOutputParser.IsSafeId(row.Version) && string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase))
                return new(row.Id, row.Name, row.Version);
        // The search needs the installed version to tell the package's versions apart; a program that lists none can only be matched by the list above.
        return string.IsNullOrWhiteSpace(version) ? null : Search(name, version, cancellationToken);
    }

    public WingetMatch? MatchStoreApp(string title, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var result = Run(TimeSpan.FromSeconds(60), cancellationToken, "list", "--name", title, "--exact", "--accept-source-agreements", "--disable-interactivity");
        if (result.ExitCode != 0) return null;
        var rows = PackageOutputParser.Parse(ManagerKind.Winget, result.Output, 20, windowsApps: true).Where(x => x.Source is "winget" or "msstore" && PackageOutputParser.IsSafeId(x.Id) && string.Equals(x.Name, title, StringComparison.OrdinalIgnoreCase)).ToList();
        // Two installed programs of one name (a Store app and an ordinary one) cannot be told apart here.
        return rows.Count == 1 ? new(rows[0].Id, rows[0].Name, "", Source: rows[0].Source) : null;
    }

    /// <summary>
    /// WinGet does not always tie an installed program to its package (a bundle run from python.org's setup is listed as "Python 3.12.8 (64-bit)", the package is "Python 3.12").
    /// Looks for a package whose exact name is the program's name with its architecture, patch or version dropped, and takes it only if that package has the installed version.
    /// </summary>
    private static WingetMatch? Search(string name, string version, CancellationToken cancellationToken)
    {
        var wanted = VersionToken().Match(name) is { Success: true } token ? token.Value : version;
        if (!PackageOutputParser.IsSafeId(wanted)) return null;
        foreach (var query in Queries(name))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = Run(TimeSpan.FromSeconds(60), cancellationToken, "search", "--name", query, "--exact", "--source", "winget", "--accept-source-agreements", "--disable-interactivity");
            if (found.ExitCode != 0) continue;
            foreach (var row in PackageOutputParser.Parse(ManagerKind.Winget, found.Output, 20))
            {
                if (!PackageOutputParser.IsSafeId(row.Id) || !string.Equals(row.Name, query, StringComparison.OrdinalIgnoreCase)) continue;
                cancellationToken.ThrowIfCancellationRequested();
                var versions = Run(TimeSpan.FromSeconds(60), cancellationToken, "show", "--id", row.Id, "--exact", "--source", "winget", "--versions", "--accept-source-agreements", "--disable-interactivity");
                if (versions.ExitCode != 0) continue;
                // The version WinGet lists is the one its download takes, so that spelling is kept ("6.7" for an entry that says 6.7.0.0).
                if (versions.Output.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => PackageOutputParser.IsSafeId(x) && SameVersion(x, wanted)) is { } listed)
                    return new(row.Id, row.Name, listed);
            }
        }
        return null;
    }

    /// <summary>Whether two version texts are the same version: trailing ".0" parts do not count, so 6.7.0.0 is 6.7.</summary>
    internal static bool SameVersion(string left, string right) => PackageOutputParser.SameVersion(left, right);

    /// <summary>
    /// The name without its version when it carries an architecture ("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33135" is a package named "... Redistributable (x64)"),
    /// then the name without its "(64-bit)", then with the last version part dropped one at a time, and then the last word. A dash or colon left at the end by a dropped version goes too.
    /// </summary>
    internal static IEnumerable<string> Queries(string name)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ArchitectureTag().IsMatch(name))
        {
            var unversioned = Tidy(string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(x => !WholeVersion().IsMatch(x))));
            if (unversioned.Length > 0 && seen.Add(unversioned)) yield return unversioned;
        }
        var words = ParenthesisPart().Replace(name, "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0)
        {
            var query = Tidy(string.Join(' ', words));
            if (query.Length > 0 && seen.Add(query)) yield return query;
            var last = words[^1];
            if (VersionToken().IsMatch(last) && last.LastIndexOf('.') is > 0 and var dot) words[^1] = last[..dot];
            else words.RemoveAt(words.Count - 1);
        }
    }

    private static string Tidy(string text) => text.Trim().TrimEnd('-', '–', ':', ',', ' ');

    [System.Text.RegularExpressions.GeneratedRegex(@"\((?:x64|x86|arm64|arm)\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ArchitectureTag();

    [System.Text.RegularExpressions.GeneratedRegex(@"^v?\d+(?:\.\d+)+$")]
    private static partial System.Text.RegularExpressions.Regex WholeVersion();

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+(?:\.\d+)+")]
    private static partial System.Text.RegularExpressions.Regex VersionToken();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*\([^)]*\)")]
    private static partial System.Text.RegularExpressions.Regex ParenthesisPart();

    public IReadOnlyList<string> Download(WingetMatch match, string folder, string? architecture, CancellationToken cancellationToken) => DownloadWith("winget.exe", match, folder, architecture, cancellationToken);

    internal static IReadOnlyList<string> DownloadWith(string program, WingetMatch match, string folder, string? architecture, CancellationToken cancellationToken)
    {
        if (!PackageOutputParser.IsSafeId(match.Id) || !PackageOutputParser.IsSafeId(match.Version)) return [];
        Directory.CreateDirectory(folder);
        var arguments = new List<string> { "download", "--id", match.Id, "--version", match.Version, "--exact", "--source", "winget", "--download-directory", folder, "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" };
        if (architecture is "x64" or "x86" or "arm64") arguments.AddRange(["--architecture", architecture]);
        var result = RunProgram(program, TimeSpan.FromMinutes(15), cancellationToken, [.. arguments]);
        if (result.ExitCode != 0) return [];
        return Directory.EnumerateFiles(folder).Where(x => Path.GetExtension(x).ToLowerInvariant() is ".msi" or ".exe" or ".msix" or ".zip").ToList();
    }

    public RunResult Reinstall(WingetMatch match, CancellationToken cancellationToken)
    {
        return Install("winget.exe", match, cancellationToken);
    }

    /// <summary>WinGet's answer when none of the package's installers fits what was asked for.</summary>
    internal const int NoInstallerFits = unchecked((int)0x8A150010);

    /// <summary>
    /// Runs the package's installer. A package may have one installer for everyone and one for a single account, and WinGet picks whichever it prefers: asked for the wrong one it puts a second copy on the PC and leaves
    /// the broken one as it was. So the kind that is installed is asked for first. Many packages do not say which kind theirs is, and only then is WinGet left to choose.
    /// </summary>
    internal static RunResult Install(string program, WingetMatch match, CancellationToken cancellationToken)
    {
        if (InstallArguments(match, scope: true) is not { } arguments) return new(87, "That package id is not safe to pass on.");
        var result = RunProgram(program, TimeSpan.FromMinutes(20), cancellationToken, arguments);
        return result.ExitCode == NoInstallerFits && match.Machine is not null && !match.Portable && !cancellationToken.IsCancellationRequested
            ? RunProgram(program, TimeSpan.FromMinutes(20), cancellationToken, InstallArguments(match, scope: false)!) : result;
    }

    internal static string[]? InstallArguments(WingetMatch match, bool scope) =>
        !PackageOutputParser.IsSafeId(match.Id) || (match.Version.Length > 0 && !PackageOutputParser.IsSafeId(match.Version)) || match.Architecture is not (null or "x64" or "x86") || match.Source is not ("winget" or "msstore") ? null
        : ["install", "--id", match.Id, .. match.Version.Length > 0 ? new[] { "--version", match.Version } : [], "--exact", "--source", match.Source,
            .. match.Portable ? new[] { "--installer-type", "portable" } : [], .. scope && match.Machine is { } machine ? new[] { "--scope", machine ? "machine" : "user" } : [],
            .. match.Architecture is { } architecture ? new[] { "--architecture", architecture } : [],
            "--force", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"];

    private static RunResult Run(TimeSpan timeout, CancellationToken cancellationToken, params string[] arguments) => RunProgram("winget.exe", timeout, cancellationToken, arguments);

    private static RunResult RunProgram(string program, TimeSpan timeout, CancellationToken cancellationToken, string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            // Held until WinGet has ended, so closing the app waits for one that was just stopped.
            using var lease = ChildProcesses.Begin();
            using var process = Process.Start(start);
            if (process is null) return new(1, "WinGet could not be started.");
            ProcessJob.TryAttach(process);
            var output = process.StandardOutput.ReadToEndAsync();
            using var stop = cancellationToken.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(entireProcessTree: true); process.WaitForExit(2000); } catch (InvalidOperationException) { }
                return new(1460, "WinGet did not finish in time.");
            }
            return new(process.ExitCode, output.GetAwaiter().GetResult());
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return new(1, "WinGet is not available: " + ex.Message); }
    }
}
