using System.ComponentModel;
using System.Diagnostics;

namespace TidyWindow.Next.Core;

/// <summary>How a question to Git ended.</summary>
/// <remarks><see cref="Unavailable"/>: Git is not installed, so there is nothing to ask. <see cref="Failed"/>: Git is there but did not answer (an error, or too slow), which must never be read as "nothing is tracked".</remarks>
public enum GitTrackedStatus { Checked, Unavailable, Failed }

/// <param name="TrackedFiles">Files Git tracks inside the folders asked about, as Git prints them: relative to the repository, with forward slashes. Only meaningful when the status is <see cref="GitTrackedStatus.Checked"/>.</param>
public sealed record GitTrackedResult(GitTrackedStatus Status, IReadOnlyList<string> TrackedFiles)
{
    public static GitTrackedResult Unavailable { get; } = new(GitTrackedStatus.Unavailable, []);
    public static GitTrackedResult Failed { get; } = new(GitTrackedStatus.Failed, []);
}

/// <summary>Which files under <paramref name="relativeFolders"/> (relative to <paramref name="repositoryRoot"/>, forward slashes) the repository's index tracks.</summary>
public delegate GitTrackedResult GitTrackedCheck(string repositoryRoot, IReadOnlyList<string> relativeFolders, CancellationToken cancellationToken);

/// <summary>
/// Asks Git which files of a repository are tracked, so a folder with even one tracked file is never treated as a throw-away build output (some projects commit
/// their <c>bin</c>, <c>dist</c> or vendored <c>node_modules</c> on purpose). It runs <c>git ls-files</c>, which only reads the index: nothing in the repository changes.
/// </summary>
public static class GitTrackedGuard
{
    /// <summary>Folders asked about in one Git call; a command line has a limit, and a few small calls beat one that can stall.</summary>
    internal const int BatchSize = 80;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public static GitTrackedResult Check(string repositoryRoot, IReadOnlyList<string> relativeFolders, CancellationToken cancellationToken)
    {
        var tracked = new List<string>();
        for (var start = 0; start < relativeFolders.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = relativeFolders.Skip(start).Take(BatchSize);
            var result = ListFiles(repositoryRoot, batch, cancellationToken);
            if (result.Status != GitTrackedStatus.Checked) return result;
            tracked.AddRange(result.TrackedFiles);
        }
        return new GitTrackedResult(GitTrackedStatus.Checked, tracked);
    }

    private static GitTrackedResult ListFiles(string repositoryRoot, IEnumerable<string> folders, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        // safe.directory=* keeps an elevated run from failing on "dubious ownership" of a repository the person's own account created.
        foreach (var argument in new[] { "-c", "safe.directory=*", "-C", repositoryRoot, "ls-files", "-z", "--" }) start.ArgumentList.Add(argument);
        // ":(literal)" makes a folder named like a pattern (a bracket, an asterisk) mean exactly that folder.
        foreach (var folder in folders) start.ArgumentList.Add(":(literal)" + folder);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException("git did not start."); }
        // "File not found" is Git missing from this PC. Any other reason it would not start (access denied, a blocked program) is not an answer, so it counts as a failure.
        catch (Win32Exception ex) { return ex.NativeErrorCode is 2 or 3 ? GitTrackedResult.Unavailable : GitTrackedResult.Failed; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { return GitTrackedResult.Failed; }
        using (process)
        {
            try
            {
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                // Draining the error stream too keeps a chatty Git from filling its pipe and waiting on us.
                _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(Timeout);
                try { process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException)
                {
                    Kill(process);
                    cancellationToken.ThrowIfCancellationRequested();
                    return GitTrackedResult.Failed;
                }
                if (process.ExitCode != 0) return GitTrackedResult.Failed;
                // The output stream ends when Git does; a short wait is enough, and a stall is a failure rather than a guess.
                if (!output.Wait(Timeout, cancellationToken)) return GitTrackedResult.Failed;
                return new GitTrackedResult(GitTrackedStatus.Checked, output.Result.Split('\0', StringSplitOptions.RemoveEmptyEntries));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or AggregateException) { Kill(process); return GitTrackedResult.Failed; }
        }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
    }
}
