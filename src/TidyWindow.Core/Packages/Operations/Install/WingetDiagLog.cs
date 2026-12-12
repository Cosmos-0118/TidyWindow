using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>What WinGet's own diagnostic log says went wrong with one package.</summary>
/// <param name="InstallerCode">The code the installer or Windows' package system reported (<c>0x80073d02</c>, <c>1603</c>), or null.</param>
/// <param name="Errors">Every <c>error 0x…</c> line the log holds, as written, in order.</param>
/// <param name="BlockingPackages">Package full names Windows says must be closed before the update can go on.</param>
/// <param name="HashMismatch">WinGet rejected the downloaded installer because its checksum differs from the catalog's.</param>
/// <param name="File">The log file this was read from, by name.</param>
public sealed record WingetDiagFindings(string? InstallerCode, IReadOnlyList<string> Errors, IReadOnlyList<string> BlockingPackages, bool HashMismatch, string File)
{
    public bool HasFailure => HashMismatch || InstallerCode is not null || BlockingPackages.Count > 0;
}

/// <summary>Reads the log WinGet leaves for each run. An elevated run's own output cannot be captured, but its log can be read afterwards.</summary>
public interface IWingetDiagnostics
{
    /// <summary>What the newest log started at or after <paramref name="since"/> and naming one of <paramref name="packageIds"/> says went wrong, or null when there is no such log or it records no failure.</summary>
    WingetDiagFindings? Read(DateTimeOffset since, IReadOnlyList<string> packageIds);
}

public static partial class WingetDiagLog
{
    /// <summary>Where App Installer keeps WinGet's logs for this account.</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Packages", "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", "LocalState", "DiagOutputDir");

    /// <summary>The read of the log files in <see cref="DefaultFolder"/> (or the folder given).</summary>
    public static IWingetDiagnostics Folder(string? folder = null) => new FolderReader(folder ?? DefaultFolder);

    /// <summary>Parses one log's text. Returns null when it records nothing that went wrong.</summary>
    public static WingetDiagFindings? Parse(string text, string file = "")
    {
        var errors = new List<string>();
        foreach (Match m in ErrorLine().Matches(text)) errors.Add($"error {m.Groups[1].Value}: {m.Groups[2].Value.Trim()}".TrimEnd(' ', ':'));
        foreach (Match m in TerminatingContext().Matches(text)) errors.Add($"WinGet stopped with {m.Groups[1].Value}");
        string? installer = null;
        foreach (Match m in InstallerFailed().Matches(text)) installer = m.Groups[1].Value;
        // A deployment error from Windows' package system (0x80073Cxx, 0x80073Dxx) is the cause even when WinGet only logged its own wrapper code. Other logged errors are
        // not trusted: a run that worked can log harmless ones.
        if (installer is null)
            foreach (Match m in ErrorLine().Matches(text))
                if (AppxDeploymentCode().IsMatch(m.Groups[1].Value)) installer = m.Groups[1].Value;
        var blocking = BlockingPackageNames(text);
        // "Need to be closed" is Windows' message for 0x80073D02 even when the log does not repeat the code.
        if (blocking.Count > 0) installer ??= "0x80073d02";
        var hash = HashFailed().IsMatch(text);
        var found = new WingetDiagFindings(installer, errors, blocking, hash, file);
        return found.HasFailure ? found : null;
    }

    /// <summary>The package full names a "need to be closed" message lists, from any text.</summary>
    public static IReadOnlyList<string> BlockingPackageNames(string text)
    {
        var names = new List<string>();
        foreach (Match line in NeedClosed().Matches(text))
            foreach (Match name in PackageFullName().Matches(line.Groups[1].Value))
                if (!names.Contains(name.Value, StringComparer.OrdinalIgnoreCase)) names.Add(name.Value);
        return names;
    }

    /// <summary>
    /// The result of an elevated run, corrected by what the log says. WinGet can exit 0 while the package system refused the update (0x80073D02), and an elevated run's output is not
    /// captured, so the old unelevated output would otherwise stand in for it. A log that records a failure replaces that output; a result that already failed keeps its own exit code.
    /// </summary>
    public static CommandResult Apply(CommandResult result, WingetDiagFindings? findings)
    {
        if (findings is null || !findings.HasFailure) return result;
        var lines = new List<string>();
        var exit = result.ExitCode;
        if (findings.HashMismatch)
        {
            lines.Add("Package hash verification failed. The installer file does not match the checksum WinGet’s catalog recorded.");
            if (result.ExitCode is 0) exit = unchecked((int)0x8A150011);
        }
        if (findings.InstallerCode is { } code)
        {
            lines.Add($"Installer failed with exit code: {code}");
            if (result.ExitCode is 0 && !findings.HashMismatch) exit = unchecked((int)0x8A150006);
        }
        if (findings.BlockingPackages.Count > 0)
            lines.Add("Unable to install because the following apps need to be closed " + string.Join(" ", findings.BlockingPackages) + ".");
        foreach (var error in findings.Errors.TakeLast(3)) lines.Add(error);
        // WinGet's own words that the new version is staged and only the app's restart is missing are kept: the person is told when it is the case.
        if (InstallFailure.UpgradeDeferred(result)) lines.Add(InstallFailure.DeferredUpgradeText);
        if (findings.File.Length > 0) lines.Add($"(From WinGet’s own log, {findings.File}.)");
        return result with { ExitCode = exit, Output = string.Join("\n", lines), Error = "" };
    }

    private sealed class FolderReader(string folder) : IWingetDiagnostics
    {
        public WingetDiagFindings? Read(DateTimeOffset since, IReadOnlyList<string> packageIds)
        {
            try
            {
                if (!Directory.Exists(folder)) return null;
                var wanted = packageIds.Where(x => x.Length > 0).ToArray();
                if (wanted.Length == 0) return null;
                // Windows rounds file times; a log started a moment before the run began is still its log.
                var from = since.UtcDateTime.AddSeconds(-5);
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("WinGet-*.log").Where(x => x.LastWriteTimeUtc >= from).OrderByDescending(x => x.LastWriteTimeUtc))
                {
                    var text = ReadTail(file.FullName);
                    if (text is null || !wanted.Any(id => text.Contains(id, StringComparison.OrdinalIgnoreCase))) continue;
                    return Parse(text, file.Name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            return null;
        }

        private static string? ReadTail(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = (int)Math.Min(stream.Length, 3_000_000);
                stream.Seek(-length, SeekOrigin.End);
                var buffer = new byte[length];
                var read = stream.ReadAtLeast(buffer, length, throwOnEndOfStream: false);
                return Encoding.UTF8.GetString(buffer, 0, read);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    [GeneratedRegex(@"error (0x[0-9a-f]{8})\s*:?([^\r\n]*)", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"^0x80073[CD][0-9A-F]{2}$", RegexOptions.IgnoreCase)]
    private static partial Regex AppxDeploymentCode();

    [GeneratedRegex(@"Terminating context:\s*(0x[0-9a-f]+)", RegexOptions.IgnoreCase)]
    private static partial Regex TerminatingContext();

    [GeneratedRegex(@"(?:installer|uninstall(?:er)?) failed with exit code:?\s*(0x[0-9a-f]+|-?\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerFailed();

    [GeneratedRegex(@"hash verification failed|installer hash does not match|hash does not match", RegexOptions.IgnoreCase)]
    private static partial Regex HashFailed();

    [GeneratedRegex(@"need to be closed\s+([^\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex NeedClosed();

    [GeneratedRegex(@"[A-Za-z0-9.\-]+_\d+(?:\.\d+){1,3}_[A-Za-z0-9]+_[A-Za-z0-9]*_[a-z0-9]{13}", RegexOptions.IgnoreCase)]
    private static partial Regex PackageFullName();
}
