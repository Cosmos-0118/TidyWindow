using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>Turns package manager exit codes into a reason a person can act on, and recognizes the few that are not failures.</summary>
public static partial class InstallFailure
{
    // WinGet's documented return codes (winget-cli doc/windows/package-manager/winget/returnCodes.md).
    private static readonly Dictionary<uint, string> WinGet = new()
    {
        [0x8A150101] = "The app is open. Close it and try again.",
        [0x8A150102] = "Another installation is running. Try again when it finishes.",
        [0x8A150103] = "Some of the app’s files are in use. Close the app and try again.",
        [0x8A150104] = "A required dependency is missing from this computer.",
        [0x8A150105] = "The disk is out of space. Free some space and try again.",
        [0x8A150106] = "There isn’t enough memory. Close other apps and try again.",
        [0x8A150107] = "The installer needs an internet connection.",
        [0x8A15010A] = "The installation needs a restart before it can be retried.",
        [0x8A15010C] = "The installation was cancelled.",
        [0x8A15010D] = "A different version of this app is already installed.",
        [0x8A15010E] = "A newer version of this app is already installed.",
        [0x8A15010F] = "Your organization’s policy blocks this installation.",
        [0x8A150110] = "A dependency of this app could not be installed.",
        [0x8A150113] = "This app is not supported on this computer.",
        [0x8A15002B] = "No applicable update is available from WinGet right now. The app may already be up to date, or the newer version is not in WinGet yet.",
        [0x800704C7] = "Administrator permission was declined or the installation was cancelled.",
        [0x8A150011] = "The installer file changed after WinGet recorded its checksum, which usually means the vendor updated it in place. Update it from the app itself or the vendor’s website.",
        [0x8A150019] = "Administrator rights are required.",
        [0x8A15003A] = "Group Policy blocks this operation.",
        [0x8A15008E] = "WinGet can’t update this app because the newer version installs a different way. Update it from the app itself.",
        [0x8A150114] = "This app can’t be upgraded through WinGet. Update it using the app’s own updater or package manager.",
        [0x8A150049] = "The MSI installer failed.",
        [0x8A150008] = "WinGet could not download the installer. Check your internet connection and try again.",
        // What Windows' Store install service and package system answer directly (not through WinGet).
        [0x80073D02] = "The app, or a background helper of it, is still running and blocks the update. Close it and try again.",
        [0x80073D28] = "Administrator rights are required.",
        [0x80073CF6] = "Windows could not register the updated app package. Close the app if it is running and try again.",
        [0x80070422] = "The Microsoft Store install service is disabled on this computer.",
        [0x803F6107] = "The Microsoft Store could not verify the license for this app. Open it in the Microsoft Store to update.",
        [0x8A150051] = "The Microsoft Store is blocked by Windows policy.",
        [0x8A150052] = "This Microsoft Store app is blocked by Windows policy.",
        [0x80070005] = "Access was denied.",
        // Windows' own internet errors (WinINet 0x80072Exx, WinHTTP 0x8019xxxx), which WinGet passes on as its exit code when a download fails.
        [0x80072EE7] = "WinGet could not find the download server: its name could not be resolved (DNS). Check your internet connection, VPN or DNS settings and try again.",
        [0x80072EE2] = "The download server did not answer in time. Check your internet connection and try again.",
        [0x80072EFD] = "WinGet could not connect to the download server. Check your internet connection, VPN or firewall and try again.",
        [0x80072EFE] = "The connection to the download server was dropped. Check your internet connection and try again.",
        [0x80072EFF] = "The connection to the download server was reset. Check your internet connection and try again.",
        [0x80072F78] = "The download server sent an answer WinGet could not understand. Try again in a few minutes.",
        [0x801901F6] = "The download server reported a bad gateway (HTTP 502). It is usually temporary: try again in a few minutes.",
        [0x801901F7] = "The download server is unavailable (HTTP 503). It is usually temporary: try again in a few minutes.",
        [0x801901F8] = "The download server timed out (HTTP 504). It is usually temporary: try again in a few minutes."
    };

    // The connection and server errors that a second try, a moment later, often gets past. Everything else that goes wrong with a download (a missing file, a changed checksum) would fail the same way again.
    private static readonly HashSet<uint> TransientNetworkCodes =
    [
        0x80072EE7, 0x80072EE2, 0x80072EFD, 0x80072EFE, 0x80072EFF, 0x80072F78, 0x801901F6, 0x801901F7, 0x801901F8
    ];

    // What WinGet prints when it passes such an error on: "InternetOpenUrl() failed. 0x80072ee7 : The server name or address could not be resolved".
    [GeneratedRegex(@"\b0x(80072ee7|80072ee2|80072efd|80072efe|80072eff|80072f78|801901f6|801901f7|801901f8)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NetworkCodeText();

    /// <summary>The network error code a failed command reports: as its own exit code, as the code of the installer or download WinGet names, or as the 0x… code in what it printed. Null for a command that succeeded or failed for another reason.</summary>
    private static uint? NetworkCode(CommandResult result)
    {
        if (result.ExitCode == 0) return null;
        var code = unchecked((uint)result.ExitCode);
        if (TransientNetworkCodes.Contains(code)) return code;
        if (InnerExitCode(result) is { } inner && TransientNetworkCodes.Contains(unchecked((uint)inner))) return unchecked((uint)inner);
        return NetworkCodeText().Match(PackageOutputParser.Clean(result.Output + "\n" + result.Error)) is { Success: true } match
            ? Convert.ToUInt32(match.Groups[1].Value, 16) : null;
    }

    /// <summary>The command failed because the internet connection or the download server hiccuped (a name that would not resolve, a timeout, a dropped connection, a busy or overloaded server): trying again a moment later often works.</summary>
    public static bool IsTransientNetworkError(CommandResult result) => NetworkCode(result) is not null;

    // Common Windows Installer / installer-process codes.
    private static readonly Dictionary<int, string> Installer = new()
    {
        [1] = "an unspecified error",
        [2] = "a missing file or bad option",
        [5] = "access was denied",
        [1223] = "the administrator prompt was declined",
        [unchecked((int)0x800704C7)] = "the administrator prompt was declined or the operation was cancelled",
        [32] = "a file is in use by another program",
        [1602] = "the installation was cancelled",
        [1603] = "a fatal error during installation",
        [1605] = "Windows Installer no longer has this app registered",
        [1612] = "Windows Installer’s saved copy of the app’s installer is missing",
        [1614] = "Windows Installer already has this product marked as uninstalled",
        [1618] = "another installation is already in progress",
        [1638] = "another version of this app is already installed",
        [1714] = "an older update’s installer file is missing",
        [1925] = "administrator rights are required",
        [unchecked((int)0x80070005)] = "access was denied",
        [unchecked((int)0x80073D28)] = "administrator rights are required",
        [unchecked((int)0x80073D02)] = "the app, or a background helper of it, is still running and blocks the update"
    };

    /// <summary>A short reason for a failed command, or null when the code is not recognized.</summary>
    public static string? Explain(CommandResult result, bool uninstall = false)
    {
        // A connection error says more than WinGet's own "download failed" around it.
        var known = NetworkCode(result) is { } network ? WinGet[network] : WinGet.GetValueOrDefault(unchecked((uint)result.ExitCode));
        // A fresh-only installer (MSYS2’s) that finds the app’s folder already there says so in its own words; no WinGet code covers it.
        if (known is null && !uninstall && result.ExitCode != 0 && RefusesExistingFolder(result))
            return "This installer can’t install over the existing folder. Update the app from inside itself, or uninstall the older version first.";
        if (known is null && result.ExitCode != 0 && ChocolateyPromptTimedOut(result))
            return "Chocolatey stopped to ask a question that nobody could answer here, so it gave up. Try again, or finish removing the app from Windows’ Installed apps.";
        var inner = InnerCode().Match(PackageOutputParser.Clean(result.Output + "\n" + result.Error));
        if (inner.Success && TryParseCode(inner.Groups[1].Value, out var code))
        {
            var meaning = Installer.TryGetValue(code, out var text) ? text : null;
            var shown = inner.Groups[1].Value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? inner.Groups[1].Value : code.ToString();
            var reason = $"The {(uninstall ? "uninstaller" : "installer")} started but reported error {shown}" + (meaning is null ? "." : $" ({meaning}).")
                + (meaning is null && uninstall ? " That is the app’s own uninstaller failing, not WinGet: it often needs its own window, or the app is still open." : "");
            return known is null ? reason : known + " " + reason;
        }
        return MultipleVersions(result)
            ? "More than one version of this app is installed, and WinGet won’t choose between them."
            : known;
    }

    /// <summary>
    /// WinGet refused to uninstall because several installed versions match and no <c>--version</c> or <c>--all-versions</c> was given. It says so before any uninstaller runs.
    /// The sentence is translated, the two switch names are not, so they are what is matched.
    /// </summary>
    public static bool MultipleVersions(CommandResult result)
    {
        if (result.ExitCode == 0) return false;
        var text = PackageOutputParser.Clean(result.Output + "\n" + result.Error);
        return text.Contains("--all-versions", StringComparison.OrdinalIgnoreCase) && text.Contains("--version", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Multiple versions of this package are installed", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The code the installer or uninstaller itself reported, as WinGet prints it, or null when the output does not say.</summary>
    public static int? InnerExitCode(CommandResult result) =>
        InnerCode().Match(PackageOutputParser.Clean(result.Output + "\n" + result.Error)) is { Success: true } match && TryParseCode(match.Groups[1].Value, out var code) ? code : null;

    /// <summary>The code Chocolatey prints when an installer it ran failed: <c>Exit code was '1618'</c>.</summary>
    public static int? ManagerExitCode(CommandResult result) =>
        ChocolateyCode().Match(PackageOutputParser.Clean(result.Output + "\n" + result.Error)) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var code) ? code : null;

    private static bool TryParseCode(string value, out int code)
    {
        if (!value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return int.TryParse(value, out code);
        var parsed = uint.TryParse(value.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var bits);
        code = unchecked((int)bits);
        return parsed;
    }

    /// <summary>Codes that mean the app is present or will be after a restart, so they are not errors.</summary>
    public static ActionOutcome? NotAFailure(int exitCode) => unchecked((uint)exitCode) switch
    {
        0x8A15010D or 0x8A15010E => ActionOutcome.Completed,
        0x8A150109 or 0x8A15010B => ActionOutcome.RestartRequired,
        _ => null
    };

    /// <summary>
    /// Chocolatey skipped the app's own uninstaller because it could not tell how to run it silently (it asks "Uninstall may not be silent. Proceed?" and, unanswered, says no).
    /// It still removes its own record and exits 0, so the app itself may be installed. <c>Skipping auto uninstaller - No registry snapshot.</c> is normal for a package with no app of its own and is not this.
    /// </summary>
    public static bool SkippedNonSilentUninstaller(CommandResult result)
    {
        var text = PackageOutputParser.Clean(result.Output + "\n" + result.Error);
        return text.Contains("Skipping auto uninstaller - Installer type was not detected", StringComparison.OrdinalIgnoreCase)
            || text.Contains("please remove it from Programs and Features manually", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The companion packages Chocolatey says are still installed after removing a metapackage: <c>To finish removing 7zip, please also run the command: `choco uninstall 7zip.install`</c>.</summary>
    public static IReadOnlyList<string> UnfinishedCompanions(CommandResult result) =>
        [.. UnfinishedCompanion().Matches(PackageOutputParser.Clean(result.Output + "\n" + result.Error)).Select(x => x.Groups[1].Value.TrimEnd('.', ',', ';')).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Chocolatey asked a question nobody could answer: the helper has no keyboard, so the question timed out with an empty answer.</summary>
    public static bool ChocolateyPromptTimedOut(CommandResult result)
    {
        var text = PackageOutputParser.Clean(result.Output + "\n" + result.Error);
        return text.Contains("Timeout or your choice of '' is not a valid selection", StringComparison.OrdinalIgnoreCase)
            || text.Contains("You must select an answer", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"To finish removing [^\r\n]*?please also run the command:\s*`?choco(?:latey)? uninstall ([^\s`'""]+)", RegexOptions.IgnoreCase)]
    private static partial Regex UnfinishedCompanion();

    /// <summary>WinGet downloaded an installer whose checksum is not the one its catalog recorded (WinGet code 0x8A150011).</summary>
    public static bool HashMismatch(CommandResult result) =>
        unchecked((uint)result.ExitCode) == 0x8A150011 || InnerExitCode(result) == unchecked((int)0x8A150011);

    internal const string DeferredUpgradeText = "Restart the application to complete the upgrade.";

    /// <summary>WinGet staged the new version and says the app must be restarted to finish (what it prints, and exits 0, when Windows put the update off because the app is in use).</summary>
    public static bool UpgradeDeferred(CommandResult result) =>
        result.Output.Contains("Restart the application to complete the upgrade", StringComparison.OrdinalIgnoreCase) || result.Error.Contains("Restart the application to complete the upgrade", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Store package system refused because the app, or a helper of it, is still running (0x80073D02).</summary>
    public static bool AppIsRunning(CommandResult result) => InnerExitCode(result) == unchecked((int)0x80073D02) || unchecked((uint)result.ExitCode) == 0x80073D02
        || unchecked((uint)result.ExitCode) is 0x8A150101 or 0x8A150103 || InnerExitCode(result) == 32;

    /// <summary>WinGet lists the update but can never apply it, so retrying or re-listing it is pointless.</summary>
    /// <remarks>0x8A15008E: the newer version installs a different way. 0x8A150114: the package forbids upgrading (<c>UpgradeBehavior: deny</c>).</remarks>
    public static bool UpdateCannotBeApplied(int exitCode) => unchecked((uint)exitCode) is 0x8A15008E or 0x8A150114;

    /// <summary>The same, and also an installer that only installs fresh: it refuses to run over the app’s existing folder, so applying it again never works either.</summary>
    public static bool UpdateCannotBeApplied(CommandResult result) =>
        UpdateCannotBeApplied(result.ExitCode) || result.ExitCode != 0 && RefusesExistingFolder(result);

    private static readonly string[] ExistingFolderRefusals =
    [
        "folder you selected already exists", "target directory already exists", "directory already exists", "cannot be upgraded using winget"
    ];

    private static bool RefusesExistingFolder(CommandResult result)
    {
        var text = PackageOutputParser.Clean(result.Output + "\n" + result.Error);
        return ExistingFolderRefusals.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The installer reported that it needs administrator rights (Store packages that register a service do this, and so do some MSI installers).
    /// WinGet runs unelevated, so it can only report this; asking Windows for permission and trying once more is up to the caller.
    /// </summary>
    public static bool NeedsAdministrator(CommandResult result)
    {
        var text = PackageOutputParser.Clean(result.Output + "\n" + result.Error);
        // WinGet can exit 0 after printing "Installer failed with exit code: 0x80073d28" (it does for some Store packages). Only that exact line is trusted
        // when the exit code says success, so a successful run that merely mentions administrators is never run a second time.
        if (result.ExitCode == 0) return InstallerFailedForAdministrator().IsMatch(text);
        // WinGet's own code for "this command needs administrator rights" does not depend on the language it speaks; the words below only cover what an installer printed in English.
        if (unchecked((uint)result.ExitCode) is 0x8A150019 or 0x80073D28) return true;
        return AdministratorRequired().IsMatch(text);
    }

    [GeneratedRegex(@"(?:Installer|Uninstall) failed with exit code: 0x80073d28", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerFailedForAdministrator();

    /// <summary>
    /// Runs a WinGet command. If the installer says it needs administrator rights, tells the person and runs it once more through the Windows permission prompt, with the program
    /// <paramref name="locator"/> resolves for an elevated run (see <see cref="ElevatedProgram"/>). A program that must not run that way is not run again; the reason stays with the result.
    /// </summary>
    public static async Task<CommandResult> RunAsync(ICommandRunner runner, CommandSpec command, string name, CancellationToken token, IExecutableLocator? locator = null)
    {
        var result = await runner.RunAsync(command, token).ConfigureAwait(false);
        if (command.Elevate || !NeedsAdministrator(result)) return result;
        var (file, problem) = locator?.Elevated(command.FileName) ?? ElevatedProgram.Resolve(command.FileName);
        if (problem is not null)
        {
            try { command.Progress?.Report(new(problem, CommandOutputKind.Notice)); } catch { /* A display failure must not hide the reason. */ }
            return result with { Error = (result.Error + "\n" + $"{name} needs administrator permission, which was not asked for: " + problem).Trim() };
        }
        try { command.Progress?.Report(new($"{name} needs administrator permission. Asking Windows for it…", CommandOutputKind.Notice)); }
        catch { /* A display failure must not stop the retry. */ }
        var elevated = await runner.RunAsync(command with { FileName = file, Elevate = true }, token).ConfigureAwait(false);
        // The elevated window's output cannot be captured, so keep what the first attempt said alongside the new exit code.
        return elevated with { Output = result.Output + "\n" + elevated.Output };
    }

    [GeneratedRegex(@"0x80073d28|administrator privileges (?:are )?required", RegexOptions.IgnoreCase)]
    private static partial Regex AdministratorRequired();

    // Installers report the code in decimal ("exit code: 1603") or, for Store packages, in hex ("exit code: 0x80073d28").
    // An uninstall prints "Uninstall failed with exit code: 1605", not "Installer failed".
    [GeneratedRegex(@"exit code was '(-?\d+)'", RegexOptions.IgnoreCase)]
    private static partial Regex ChocolateyCode();

    [GeneratedRegex(@"(?:installer|install|uninstall(?:er)?) failed with exit code:?\s*(0x[0-9a-f]+|-?\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex InnerCode();
}
