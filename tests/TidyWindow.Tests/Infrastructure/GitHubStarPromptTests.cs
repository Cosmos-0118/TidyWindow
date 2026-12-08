using System.ComponentModel;
using System.Net;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class GitHubStarPromptTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-star-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(folder)) Directory.Delete(folder, true); }

    private static GitHubStarPromptState Used(int sessions = 3, int days = 2, int actions = 3) => new(Sessions: sessions, ActiveDays: days, SuccessfulActions: actions);

    // ----- State -----

    [Fact]
    public void FreshStateIsNotEligible() => Assert.False(new GitHubStarPromptState().IsEligible(Now));

    [Fact]
    public void SessionOnANewDayCountsADayAndSameDayDoesNot()
    {
        var state = new GitHubStarPromptState().RecordSession(new DateOnly(2026, 3, 9));
        Assert.Equal((1, 1, "2026-03-09"), (state.Sessions, state.ActiveDays, state.LastSeenDate));
        state = state.RecordSession(new DateOnly(2026, 3, 9));
        Assert.Equal((2, 1), (state.Sessions, state.ActiveDays));
        state = state.RecordSession(new DateOnly(2026, 3, 10));
        Assert.Equal((3, 2, "2026-03-10"), (state.Sessions, state.ActiveDays, state.LastSeenDate));
    }

    [Fact]
    public void SuccessesAreCountedUntilTheRequestIsAnswered()
    {
        var state = new GitHubStarPromptState().RecordSuccess().RecordSuccess();
        Assert.Equal(2, state.SuccessfulActions);
        Assert.Equal(2, state.MarkDismissed().RecordSuccess().SuccessfulActions);
        Assert.Equal(2, state.MarkStarred().RecordSuccess().SuccessfulActions);
    }

    [Theory]
    [InlineData(3, 2, 3, true)]
    [InlineData(2, 2, 3, false)]
    [InlineData(3, 1, 3, false)]
    [InlineData(3, 2, 2, false)]
    [InlineData(10, 9, 40, true)]
    public void EligibleOnlyWhenEveryThresholdIsMet(int sessions, int days, int actions, bool expected) =>
        Assert.Equal(expected, Used(sessions, days, actions).IsEligible(Now));

    [Fact]
    public void DismissedOrStarredIsNeverEligible()
    {
        Assert.False(Used().MarkDismissed().IsEligible(Now));
        var starred = Used().MarkStarred();
        Assert.True(starred.Starred && starred.Dismissed);
        Assert.False(starred.IsEligible(Now.AddYears(5)));
    }

    [Fact]
    public void ImpressionsWaitAWeekAndStopAfterTwo()
    {
        var shown = Used().RecordImpression(Now);
        Assert.Equal((1, Now), (shown.IgnoredImpressions, shown.LastPromptedUtc!.Value));
        Assert.False(shown.IsEligible(Now.AddDays(6).AddHours(23)));
        Assert.True(shown.IsEligible(Now.AddDays(7)));
        var twice = shown.RecordImpression(Now.AddDays(7));
        Assert.False(twice.IsEligible(Now.AddDays(365)));
    }

    // ----- Store -----

    [Fact]
    public void MissingFileLoadsAFreshState() => Assert.Equal(new GitHubStarPromptState(), new GitHubStarPromptStore(Path.Combine(folder, "none.json")).Load());

    [Fact]
    public void SavedStateComesBackAsItWasAndLeavesNoTemporaryFile()
    {
        var path = Path.Combine(folder, "nested", "state.json");
        var store = new GitHubStarPromptStore(path);
        var state = Used().RecordSession(new DateOnly(2026, 3, 9)).RecordImpression(Now).MarkDismissed();
        Assert.True(store.Save(state));
        Assert.Equal(state, store.Load());
        Assert.Contains("\"ignoredImpressions\": ", File.ReadAllText(path).Replace("\":", "\": "));
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.True(store.Save(state.MarkStarred()));
        Assert.True(store.Load()!.Starred);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("")]
    public void UnreadableFileLoadsNullSoNobodyIsNagged(string content)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "bad.json");
        File.WriteAllText(path, content);
        Assert.Null(new GitHubStarPromptStore(path).Load());
    }

    [Fact]
    public void LockedFileLoadsNullAndSaveReportsFailure()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "locked.json");
        File.WriteAllText(path, "{}");
        using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var store = new GitHubStarPromptStore(path);
        Assert.Null(store.Load());
        Assert.False(store.Save(new GitHubStarPromptState()));
    }

    // ----- Client: token -----

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<long?> ContentLengths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            ContentLengths.Add(request.Content?.Headers.ContentLength);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class FakeRunner(Func<CommandSpec, CommandResult> respond) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(respond(command));
        }
    }

    private sealed class ThrowingRunner(Exception error) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => throw error;
    }

    private static CommandResult Gh(int status, int exit = 0) => new(exit, $"HTTP/2.0 {status} Whatever\r\nContent-Type: application/json\r\n\r\n", "");
    private static Func<string, string?> Env(string? ghToken = null, string? githubToken = null) =>
        name => name switch { "GH_TOKEN" => ghToken, "GITHUB_TOKEN" => githubToken, _ => null };

    private static GitHubStarClient Client(FakeHandler? handler = null, ICommandRunner? runner = null, Func<string, string?>? env = null, string? cli = @"C:\tools\gh.exe") =>
        new(new HttpClient(handler ?? new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))), runner ?? new FakeRunner(_ => Gh(404)), env ?? Env(), () => cli);

    [Theory]
    [InlineData(HttpStatusCode.NoContent, GitHubStarCheckResult.Starred)]
    [InlineData(HttpStatusCode.NotFound, GitHubStarCheckResult.NotStarred)]
    public async Task TokenCheckReadsTheStatus(HttpStatusCode status, GitHubStarCheckResult expected)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(status));
        var runner = new FakeRunner(_ => Gh(500));
        Assert.Equal(expected, await Client(handler, runner, Env(githubToken: "t0k")).CheckStarredAsync());
        Assert.Empty(runner.Commands);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(GitHubStarClient.StarApiUrl, request.RequestUri!.ToString());
    }

    [Fact]
    public async Task TokenRequestCarriesTheGitHubHeadersAndGhTokenWins()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await Client(handler, env: Env("first", "second")).CheckStarredAsync();
        var headers = handler.Requests[0].Headers;
        Assert.Equal("Bearer first", headers.GetValues("Authorization").Single());
        Assert.Equal("application/vnd.github+json", headers.GetValues("Accept").Single());
        Assert.Equal("2022-11-28", headers.GetValues("X-GitHub-Api-Version").Single());
        Assert.StartsWith("TidyWindow/", headers.GetValues("User-Agent").Single());
    }

    [Fact]
    public async Task BlankTokensAreIgnoredAndSecondVariableIsUsed()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await Client(handler, env: Env("  ", "second")).CheckStarredAsync();
        Assert.Equal("Bearer second", handler.Requests[0].Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task StarPutsAnEmptyBodyWithContentLengthZero()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        Assert.True(await Client(handler, env: Env("t0k")).StarAsync());
        Assert.Equal(HttpMethod.Put, handler.Requests[0].Method);
        Assert.Equal(0L, handler.ContentLengths[0]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RefusedTokenFallsThroughToTheCli(HttpStatusCode status)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(status));
        var runner = new FakeRunner(_ => Gh(204));
        Assert.Equal(GitHubStarCheckResult.Starred, await Client(handler, runner, Env("bad")).CheckStarredAsync());
        Assert.Single(runner.Commands);
        var starRunner = new FakeRunner(_ => Gh(204));
        Assert.True(await Client(handler, starRunner, Env("bad")).StarAsync());
        Assert.Equal("PUT", starRunner.Commands[0].Arguments[3]);
    }

    [Fact]
    public async Task RefusedTokenWithNoCliIsUnavailable()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var client = Client(handler, env: Env("bad"), cli: null);
        Assert.Equal(GitHubStarCheckResult.Unavailable, await client.CheckStarredAsync());
        Assert.False(await client.StarAsync());
    }

    [Fact]
    public async Task NetworkFailureWithATokenDoesNotAlsoTryTheCli()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException("offline"));
        var runner = new FakeRunner(_ => Gh(204));
        var client = Client(handler, runner, Env("t0k"));
        Assert.Equal(GitHubStarCheckResult.Unavailable, await client.CheckStarredAsync());
        Assert.False(await client.StarAsync());
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task CancellationByTheCallerIsNotSwallowed()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler, env: Env("t0k")).CheckStarredAsync(cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(runner: new ThrowingRunner(new OperationCanceledException(cancelled.Token))).StarAsync(cancelled.Token));
    }

    // ----- Client: gh -----

    [Theory]
    [InlineData(204, 0, GitHubStarCheckResult.Starred)]
    [InlineData(404, 1, GitHubStarCheckResult.NotStarred)]
    [InlineData(401, 1, GitHubStarCheckResult.Unavailable)]
    [InlineData(403, 1, GitHubStarCheckResult.Unavailable)]
    [InlineData(500, 1, GitHubStarCheckResult.Unavailable)]
    public async Task CliCheckReadsTheStatusLine(int status, int exit, GitHubStarCheckResult expected)
    {
        var runner = new FakeRunner(_ => Gh(status, exit));
        Assert.Equal(expected, await Client(runner: runner).CheckStarredAsync());
        var command = Assert.Single(runner.Commands);
        Assert.Equal(@"C:\tools\gh.exe", command.FileName);
        Assert.Equal(["api", "-i", "--method", "GET", "/user/starred/Cosmos-0118/TidyWindow"], command.Arguments);
        Assert.Equal(TimeSpan.FromSeconds(8), command.Timeout);
    }

    [Fact]
    public async Task CliRunsQuietlyWithStdinClosed()
    {
        var runner = new FakeRunner(_ => Gh(204));
        await Client(runner: runner).StarAsync();
        var command = runner.Commands[0];
        Assert.Equal("PUT", command.Arguments[3]);
        Assert.Equal(TimeSpan.FromSeconds(10), command.Timeout);
        Assert.True(command.CloseStandardInput);
        Assert.False(command.Elevate || command.ShellExecute);
        Assert.Equal("1", command.Environment!["GH_PROMPT_DISABLED"]);
        Assert.Equal("0", command.Environment["GIT_TERMINAL_PROMPT"]);
        Assert.Equal("1", command.Environment["NO_COLOR"]);
    }

    [Theory]
    [InlineData(204, 0, true)]
    [InlineData(403, 1, false)]
    [InlineData(404, 1, false)]
    [InlineData(401, 4, false)]
    public async Task CliStarSucceedsOnlyOn204(int status, int exit, bool expected) =>
        Assert.Equal(expected, await Client(runner: new FakeRunner(_ => Gh(status, exit))).StarAsync());

    [Fact]
    public async Task CliWithoutAStatusLineStarsOnlyWhenItExitedCleanly()
    {
        Assert.True(await Client(runner: new FakeRunner(_ => new(0, "", ""))).StarAsync());
        Assert.False(await Client(runner: new FakeRunner(_ => new(1, "", "gh: To get started with GitHub CLI, please run: gh auth login"))).StarAsync());
        Assert.Equal(GitHubStarCheckResult.Unavailable, await Client(runner: new FakeRunner(_ => new(1, "", "not logged in"))).CheckStarredAsync());
    }

    [Fact]
    public async Task MissingCliIsUnavailableWithoutRunningAnything()
    {
        var runner = new FakeRunner(_ => Gh(204));
        var client = Client(runner: runner, cli: null);
        Assert.Equal(GitHubStarCheckResult.Unavailable, await client.CheckStarredAsync());
        Assert.False(await client.StarAsync());
        Assert.Empty(runner.Commands);
    }

    public static TheoryData<Exception> RunnerFailures => new()
    {
        new TimeoutException(), new Win32Exception(2), new IOException("pipe"), new InvalidOperationException(), new UnauthorizedAccessException(), new OperationCanceledException()
    };

    [Theory]
    [MemberData(nameof(RunnerFailures))]
    public async Task CliFailuresNeverThrow(Exception error)
    {
        var client = Client(runner: new ThrowingRunner(error));
        Assert.Equal(GitHubStarCheckResult.Unavailable, await client.CheckStarredAsync());
        Assert.False(await client.StarAsync());
    }

    // ----- Finding gh -----

    [Fact]
    public void CliIsFoundInPathBeforeTheInstallFolders()
    {
        var found = GitHubCli.Find([@"C:\a;C:\b", null, @"C:\c"], [@"C:\Program Files\GitHub CLI"], p => p is @"C:\b\gh.exe" or @"C:\Program Files\GitHub CLI\gh.exe");
        Assert.Equal(@"C:\b\gh.exe", found);
    }

    [Fact]
    public void CliIsFoundInTheUserPathAndInstallFolders()
    {
        Assert.Equal(@"C:\u\gh.exe", GitHubCli.Find(["", @"""C:\u""", null], [], p => p == @"C:\u\gh.exe"));
        Assert.Equal(@"C:\Users\me\scoop\shims\gh.exe", GitHubCli.Find([@"C:\a"], [@"C:\Program Files\GitHub CLI", @"C:\Users\me\scoop\shims"], p => p.Contains("scoop")));
        Assert.Null(GitHubCli.Find([@"C:\a", "relative", "bad|<path"], [], _ => false));
    }

    [Fact]
    public void RelativePathEntriesAreNeverRun() => Assert.Null(GitHubCli.Find(["tools;."], [], _ => true));

    [Fact]
    public void ConstantsPointAtTheRepository()
    {
        Assert.Equal("Cosmos-0118/TidyWindow", GitHubStarClient.Repository);
        Assert.Equal("https://github.com/Cosmos-0118/TidyWindow", GitHubStarClient.RepositoryUrl);
        Assert.Equal("https://api.github.com/user/starred/Cosmos-0118/TidyWindow", GitHubStarClient.StarApiUrl);
    }
}
