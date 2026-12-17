using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>What an MSI installer's own log says went wrong, in the words a person can act on.</summary>
/// <param name="Summary">The cause in one plain sentence ("Windows Installer’s saved copy of the older version is missing…"), or the installer's own first error when it is none of the known ones.</param>
/// <param name="ErrorCode">The Windows Installer error the cause was read from (<c>1714</c>), or null.</param>
/// <param name="NeedsAdministrator">The installer lacked the rights to do what it was asked (errors 1925, 1922, 1923, 1303): running it with administrator permission can work.</param>
/// <param name="InUse">Files or a service the installer had to replace were in use (error 1921, "being held in use"): closing what holds them can work.</param>
/// <param name="InUseBy">The service or program that holds them, when the log names it.</param>
/// <param name="PriorInstallMissing">Windows Installer's saved copy of the installed version is missing or damaged (errors 1706, 1612, 1714): the old version cannot be removed to make room, so trying again cannot work until it is repaired or removed.</param>
/// <param name="File">The log file this was read from, by name.</param>
public sealed record MsiLogFindings(string Summary, string? ErrorCode, bool NeedsAdministrator, bool InUse, string? InUseBy, bool PriorInstallMissing, string File);

/// <summary>Reads the log an MSI installer left, which WinGet names in its output (<c>Installer log is available at: …</c>).</summary>
public interface IMsiLogReader
{
    /// <summary>What the log WinGet's <paramref name="wingetOutput"/> names says went wrong, or null when it names none, the log cannot be read safely, or it holds nothing recognizable.</summary>
    MsiLogFindings? Read(string wingetOutput);
}

/// <summary>
/// Windows Installer's error 1603 only says "a fatal error during installation"; the verbose log the installer wrote says which. WinGet keeps that log in its own diagnostics folder and prints where. The path is taken from
/// WinGet's output, so it is not trusted: it has to be a real file (no link) of a sensible size inside WinGet's diagnostics folder or the temporary folder, and it is only read, never run.
/// </summary>
public static partial class MsiLogDiagnosis
{
    /// <summary>The largest log that is read: a verbose log of a big product is a few megabytes.</summary>
    public const long MaxLogBytes = 16L * 1024 * 1024;

    /// <summary>The read of the log file named in WinGet's output, from WinGet's diagnostics folder or the temporary folder (or the folders given).</summary>
    public static IMsiLogReader Files(IReadOnlyList<string>? allowedFolders = null) => new FileReader(allowedFolders ?? [WingetDiagLog.DefaultFolder, Path.GetTempPath()]);

    /// <summary>The path WinGet's output names as its installer log, as written (the last one when there are several), or null.</summary>
    public static string? LogPath(string output)
    {
        var path = LogLine().Matches(output).LastOrDefault()?.Groups["path"].Value.Trim().Trim('"');
        return string.IsNullOrEmpty(path) ? null : path;
    }

    /// <summary>The text of a log: msiexec writes UTF-16 (little endian, usually with a byte order mark), older Windows ANSI, and some tools UTF-8.</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        // UTF-16 text of English log lines has a zero byte after each letter, and no zero byte appears in UTF-8 or ANSI text.
        return bytes.Length > 1 && bytes[1] == 0 ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>What the text of one MSI log says went wrong, or null when it records no error.</summary>
    public static MsiLogFindings? Parse(string text, string file = "")
    {
        var codes = ErrorCode().Matches(text).Select(x => x.Groups["code"].Value).Distinct().ToList();
        var first = RepairService.WhyFromLog(text);
        var heldBy = HeldBy().Match(text) is { Success: true } held ? held.Groups["name"].Value.Trim() : null;
        string? service = null;
        if (StopFailed().Match(text) is { Success: true } stop)
            service = stop.Groups["name"].Value.Trim() is { Length: > 0 } serviceName ? serviceName : stop.Groups["display"].Value.Trim();
        var missing = codes.FirstOrDefault(x => x is "1706" or "1612" or "1714");
        var privileges = codes.FirstOrDefault(x => x is "1925" or "1922" or "1923" or "1303");
        var inUse = codes.Contains("1921") || heldBy is not null || ApplicationsUsingFiles().IsMatch(text);
        // A line of the dialog that offers to close programs shows up in logs of installs that went on; it only counts next to a failure.
        var failed = codes.Count > 0 || first is not null || text.Contains("Return value 3", StringComparison.Ordinal) || FailureStatus().IsMatch(text);
        if (!failed) return null;
        if (!inUse && FilesInUse().IsMatch(text) && (codes.Count > 0 || text.Contains("Return value 3", StringComparison.Ordinal))) inUse = true;

        var by = service ?? heldBy;
        string? code = missing ?? privileges ?? (codes.Contains("1921") ? "1921" : codes.FirstOrDefault());
        if (missing is not null)
            return new($"Windows Installer’s saved copy of the version installed now is missing or damaged (error {missing}), so it cannot remove that version to put the new one in. Repair or uninstall the installed copy, then update again.",
                missing, privileges is not null, inUse, by, PriorInstallMissing: true, file);
        if (privileges is not null)
            return new($"Windows Installer was not allowed to finish (error {privileges}): it needs administrator permission.", privileges, NeedsAdministrator: true, inUse, by, PriorInstallMissing: false, file);
        if (inUse)
            return new($"Windows Installer could not replace files that are in use{(by is null ? "" : $" by {by}")}{(codes.Contains("1921") ? " (error 1921: a service could not be stopped)" : "")}. Close the app and anything that runs from its folder, then update again.",
                code, NeedsAdministrator: false, InUse: true, by, PriorInstallMissing: false, file);
        if (first is not null) return new($"Windows Installer reported: {first.TrimEnd('.')}.", code, false, false, null, false, file);
        return codes.Count > 0 ? new($"Windows Installer reported error {codes[0]}.", codes[0], false, false, null, false, file) : null;
    }

    private sealed class FileReader(IReadOnlyList<string> folders) : IMsiLogReader
    {
        public MsiLogFindings? Read(string wingetOutput)
        {
            if (LogPath(wingetOutput) is not { } named) return null;
            try
            {
                var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(named));
                if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || !Inside(path)) return null;
                // Open it first, then ask whether it is a link: a link swapped in afterwards is not what was opened. Writers may still hold the file.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (IsLink(path) || stream.Length is 0 or > MaxLogBytes) return null;
                var bytes = new byte[stream.Length];
                var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                return Parse(Decode(bytes.AsSpan(0, read).ToArray()), Path.GetFileName(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException) { return null; }
        }

        private bool Inside(string path) =>
            folders.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => Path.TrimEndingDirectorySeparator(Path.GetFullPath(x)) + Path.DirectorySeparatorChar)
                .Any(x => path.StartsWith(x, StringComparison.OrdinalIgnoreCase) && path.Length > x.Length);
    }

    private static bool IsLink(string path)
    {
        try { var file = new FileInfo(path); return file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return true; }
    }

    // WinGet: "Installer log is available at: C:\Users\x\AppData\Local\Packages\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\LocalState\DiagOutputDir\Microsoft.GameInput.4.1.327.log".
    [GeneratedRegex(@"Installer log is available at:\s*(?<path>[^\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LogLine();

    // "Product: X -- Error 1714. The older version of X cannot be removed." and the dialog lines "Error 1925. You do not have sufficient privileges".
    [GeneratedRegex(@"\bError (?<code>\d{4})\.")]
    private static partial Regex ErrorCode();

    // "Error 1921. Service 'Microsoft GameInput Service' (GameInputSvc) could not be stopped. Verify that you have sufficient privileges to stop system services."
    [GeneratedRegex(@"Error 1921\. Service '(?<display>[^']*)' \((?<name>[^)\r\n]*)\) could not be stopped")]
    private static partial Regex StopFailed();

    // "Info 1603. The file C:\...\x.dll is being held in use by the following process: Name: GameInputSvc, Id: 4812, Window Title: '(not determined yet)'."
    [GeneratedRegex(@"being held in use by the following process:\s*Name:\s*(?<name>[^,\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex HeldBy();

    [GeneratedRegex(@"The following applications are using files that need to be updated by this setup", RegexOptions.IgnoreCase)]
    private static partial Regex ApplicationsUsingFiles();

    [GeneratedRegex(@"\bFilesInUse\b|\bFileInUse\b")]
    private static partial Regex FilesInUse();

    [GeneratedRegex(@"Installation (?:success or error )?status:\s*(?!0\b)\d+", RegexOptions.IgnoreCase)]
    private static partial Regex FailureStatus();
}
