using System.ComponentModel;
using System.Net;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

public enum GitHubStarCheckResult { Starred, NotStarred, Unavailable }

/// <summary>Asks GitHub, without ever opening a window or a prompt, whether the person has starred TidyWindow, and stars it for them.</summary>
public interface IGitHubStarClient
{
    /// <summary>Whether the signed-in GitHub account has starred the repository. Unavailable when no sign-in can be used quietly or GitHub cannot be reached.</summary>
    Task<GitHubStarCheckResult> CheckStarredAsync(CancellationToken cancellationToken = default);

    /// <summary>Stars the repository. False when it could not be done quietly; nothing is thrown for that, only when <paramref name="cancellationToken"/> is cancelled.</summary>
    Task<bool> StarAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Stars TidyWindow with a sign-in the person already has, and only one that is handed over openly: a GH_TOKEN or GITHUB_TOKEN variable, or the official
/// GitHub CLI (<c>gh api</c>), which keeps its own token to itself. Browser cookies and stored Windows credentials are never read.
/// </summary>
public sealed partial class GitHubStarClient : IGitHubStarClient
{
    public const string Repository = "Cosmos-0118/TidyWindow";
    public const string RepositoryUrl = "https://github.com/Cosmos-0118/TidyWindow";
    public const string StarApiUrl = "https://api.github.com/user/starred/Cosmos-0118/TidyWindow";
    private const string StarApiPath = "/user/starred/" + Repository;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(8), StarTimeout = TimeSpan.FromSeconds(10);
    private static readonly HttpClient SharedHttp = new();
    // gh must never stop to ask something nobody can answer.
    private static readonly IReadOnlyDictionary<string, string> QuietEnvironment = new Dictionary<string, string>
    {
        ["GH_PROMPT_DISABLED"] = "1", ["GIT_TERMINAL_PROMPT"] = "0", ["NO_COLOR"] = "1"
    };

    private readonly HttpClient http;
    private readonly ICommandRunner runner;
    private readonly Func<string, string?> variable;
    private readonly Func<string?> findCli;

    /// <param name="http">Sends the token request; null uses a shared client.</param>
    /// <param name="runner">Runs gh; null starts real processes.</param>
    /// <param name="variable">Reads an environment variable by name; null reads the process's own.</param>
    /// <param name="findCli">The full path of gh.exe, or null when it is not installed; null here looks in PATH and the usual install folders.</param>
    public GitHubStarClient(HttpClient? http = null, ICommandRunner? runner = null, Func<string, string?>? variable = null, Func<string?>? findCli = null)
    {
        this.http = http ?? SharedHttp;
        this.runner = runner ?? new ProcessRunner();
        this.variable = variable ?? Environment.GetEnvironmentVariable;
        this.findCli = findCli ?? (() => GitHubCli.Find());
    }

    public async Task<GitHubStarCheckResult> CheckStarredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = Token();
        if (token is not null)
        {
            var (status, networkFailed) = await SendAsync(token, HttpMethod.Get, CheckTimeout, cancellationToken).ConfigureAwait(false);
            if (status == HttpStatusCode.NoContent) return GitHubStarCheckResult.Starred;
            if (status == HttpStatusCode.NotFound) return GitHubStarCheckResult.NotStarred;
            if (networkFailed) return GitHubStarCheckResult.Unavailable;
        }
        var cli = await RunCliAsync("GET", CheckTimeout, cancellationToken).ConfigureAwait(false);
        return cli.Status switch
        {
            204 => GitHubStarCheckResult.Starred,
            404 => GitHubStarCheckResult.NotStarred,
            _ => GitHubStarCheckResult.Unavailable
        };
    }

    public async Task<bool> StarAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = Token();
        if (token is not null)
        {
            var (status, networkFailed) = await SendAsync(token, HttpMethod.Put, StarTimeout, cancellationToken).ConfigureAwait(false);
            if (status == HttpStatusCode.NoContent) return true;
            if (networkFailed) return false;
        }
        var cli = await RunCliAsync("PUT", StarTimeout, cancellationToken).ConfigureAwait(false);
        return cli.Status == 204 || cli is { Status: null, ExitCode: 0 };
    }

    private string? Token() => new[] { variable("GH_TOKEN"), variable("GITHUB_TOKEN") }.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();

    /// <returns>The status GitHub answered with (null when there was no answer), and whether the failure was the network or a timeout, where trying gh as well would only wait again.</returns>
    private async Task<(HttpStatusCode? Status, bool NetworkFailed)> SendAsync(string token, HttpMethod method, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(method, StarApiUrl);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            // GitHub refuses an empty PUT that does not say it is empty; an empty body makes the request carry Content-Length: 0.
            if (method == HttpMethod.Put) request.Content = new ByteArrayContent([]);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            return (response.StatusCode, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        // A timeout cancels the linked token without the caller's, and is as good as no network.
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException) { return (null, true); }
    }

    private static string UserAgent { get; } = "TidyWindow/" + (typeof(GitHubStarClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0");

    /// <summary>Runs <c>gh api -i</c> so the answer's status line is printed whether or not it is an error.</summary>
    private async Task<(int? Status, int ExitCode)> RunCliAsync(string method, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var cli = findCli();
        if (string.IsNullOrWhiteSpace(cli)) return (null, -1);
        var command = new CommandSpec(cli, ["api", "-i", "--method", method, StarApiPath], timeout)
        {
            Environment = QuietEnvironment,
            CloseStandardInput = true
        };
        try
        {
            var result = await runner.RunAsync(command, cancellationToken).ConfigureAwait(false);
            var match = StatusLine().Match(result.Output);
            return (match.Success ? int.Parse(match.Groups[1].Value) : null, result.ExitCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException) { return (null, -1); }
    }

    [GeneratedRegex(@"HTTP/\S+\s+(\d{3})")]
    private static partial Regex StatusLine();
}

/// <summary>Finds the official GitHub CLI.</summary>
internal static class GitHubCli
{
    /// <summary>The first gh.exe in PATH (the process's, then the person's, then the machine's) or in the folders it installs to.</summary>
    public static string? Find() => Find(
        [
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)
        ],
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GitHub CLI"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "GitHub CLI"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims")
        ],
        File.Exists);

    internal static string? Find(IEnumerable<string?> pathLists, IEnumerable<string> installFolders, Func<string, bool> exists)
    {
        var folders = pathLists
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .SelectMany(x => x!.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Concat(installFolders);
        foreach (var folder in folders)
        {
            try
            {
                var candidate = Path.Combine(folder.Trim('"'), "gh.exe");
                if (Path.IsPathRooted(candidate) && exists(candidate)) return candidate;
            }
            // A PATH entry that is not a valid folder name is skipped.
            catch (ArgumentException) { }
        }
        return null;
    }
}
