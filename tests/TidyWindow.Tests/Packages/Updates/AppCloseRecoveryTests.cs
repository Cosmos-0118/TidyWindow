using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>An update that Windows refuses because the app is in use (0x80073D02): what is in the way is found, the person is asked when TidyWindow cannot close it alone, and nothing fails silently.</summary>
[SupportedOSPlatform("windows")]
public sealed class AppCloseRecoveryTests
{
    private const string ClaudeFull = "Claude_18.57950.2.0_x64__pzs8sxrjxfjjc";
    private const string ClaudeFolder = @"C:\Packages\" + ClaudeFull;
    private static readonly ManagedPackage Claude = new(ManagerKind.Winget, "Anthropic.Claude", "Claude", "1.0.0.0", "2.0.0.0", Source: "winget");
    private static readonly BlockingService Cowork = new("CoworkVMService", "Claude", true);

    private static CommandResult InUse(bool deferred = false) => new(unchecked((int)0x8A150006),
        "Installer failed with exit code: 0x80073d02\nUnable to install because the following apps need to be closed " + ClaudeFull + "." + (deferred ? "\nRestart the application to complete the upgrade." : ""), "");

    private static readonly CommandResult Worked = new(0, "Successfully installed", "");

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator => true;
        public RunningBlockers Blockers = RunningBlockers.None;
        public Func<string, ClosedPrograms> Closing = _ => ClosedPrograms.None;
        public List<string> ClosedIn = [];
        public List<string> Events = [];
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) { ClosedIn.Add(folder); Events.Add("close"); return Task.FromResult(Closing(folder)); }
        public string ReadHead(string path, int bytes) => "";
        public RunningBlockers InspectBlockers(IReadOnlyList<string> folders, IReadOnlyList<string> packageFullNames) => Blockers;
    }

    private sealed class Prompt(Host host, params AppCloseDecision[] script) : IAppClosePrompt
    {
        private readonly Queue<AppCloseDecision> queue = new(script);
        public List<AppClosePromptRequest> Requests { get; } = [];
        public Task<AppCloseDecision> AskAsync(AppClosePromptRequest request, CancellationToken token)
        {
            Requests.Add(request); host.Events.Add("ask");
            return Task.FromResult(queue.Count > 0 ? queue.Dequeue() : AppCloseDecision.Skip);
        }
    }

    private sealed class Services(Host host) : IPackageServiceController
    {
        public List<IReadOnlyList<string>> Stops { get; } = [];
        public List<(IReadOnlyList<string> Packages, IReadOnlyList<string> Names)> Starts { get; } = [];
        public PackageServiceReply StopReply = new([Cowork], []);
        public bool Stopped;
        public Task<PackageServiceReply> StopPackageServicesAsync(IReadOnlyList<string> packageFullNames, CancellationToken token)
        {
            Stops.Add(packageFullNames); host.Events.Add("stop"); Stopped = true;
            return Task.FromResult(StopReply);
        }
        public Task<PackageServiceReply> StartPackageServicesAsync(IReadOnlyList<string> packageFullNames, IReadOnlyList<string> serviceNames, CancellationToken token)
        {
            Starts.Add((packageFullNames, serviceNames));
            return Task.FromResult(new PackageServiceReply([.. serviceNames.Select(x => new BlockingService(x, x, true))], []));
        }
    }

    private sealed class Quiet : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => Task.FromResult(new CommandResult(0, "", ""));
    }

    private static FakePc Pc() => new() { Folders = { ClaudeFolder } };

    private static async Task<(UpdateLadderResult Ladder, int Runs)> Run(Host host, IAppClosePrompt? prompt, IPackageServiceController? services, Func<int, CommandResult> rerun, CommandResult? first = null, bool folderKnown = true)
    {
        var runs = 0;
        var recovery = new UpdateRecovery(Pc(), host, new Quiet(), null, null, null, prompt, services)
        {
            Delay = (_, _) => Task.CompletedTask,
            PackageFolder = name => folderKnown && name == ClaudeFull ? ClaudeFolder : null
        };
        var ladder = await recovery.RecoverAsync(Claude, first ?? InUse(), _ => Task.FromResult(rerun(++runs)), () => Task.FromResult(new CommandResult(0, "Done", "")), null, CancellationToken.None);
        return (ladder, runs);
    }

    // ---- A packaged Windows service (Claude's CoworkVMService) ----

    [Fact]
    public async Task APackagedServiceThatBlocksTheUpdateIsNamedAskedAboutStoppedAndTheUpdateThenWorks()
    {
        var host = new Host { Blockers = new([], [], [], [Cowork]) };
        var services = new Services(host);
        var prompt = new Prompt(host, AppCloseDecision.CloseAndRetry);
        var (ladder, runs) = await Run(host, prompt, services, _ => services.Stopped ? Worked : InUse());

        Assert.Equal(0, ladder.Result.ExitCode);
        Assert.Equal(1, runs);
        var request = Assert.Single(prompt.Requests);
        Assert.Equal("Claude", request.AppName);
        Assert.Equal(["CoworkVMService"], request.Services.Select(x => x.ServiceName));
        Assert.True(request.CanAutoClose);
        Assert.NotNull(request.StillBlocked);
        Assert.Equal([ClaudeFull], Assert.Single(services.Stops));
        Assert.Empty(services.Starts);
        Assert.Contains(ladder.Trail, x => x.Contains("Stopped the background service CoworkVMService"));
        // The person was asked before anything was stopped.
        Assert.Equal(["ask", "close", "stop"], host.Events);
    }

    [Fact]
    public async Task AServiceThatWasStoppedIsStartedAgainWhenTheUpdateStillFailsButOnlyIfItStartsByItself()
    {
        var manual = new BlockingService("HelperService", "Helper", false);
        var host = new Host { Blockers = new([], [], [], [Cowork, manual]) };
        var services = new Services(host) { StopReply = new([Cowork, manual], []) };
        var (ladder, runs) = await Run(host, new Prompt(host, AppCloseDecision.CloseAndRetry), services, _ => InUse());

        Assert.Equal(1, runs);
        Assert.NotEqual(0, ladder.Result.ExitCode);
        var (packages, names) = Assert.Single(services.Starts);
        Assert.Equal([ClaudeFull], packages);
        Assert.Equal(["CoworkVMService"], names);
        Assert.Contains(ladder.Trail, x => x.Contains("Started CoworkVMService again"));
    }

    [Fact]
    public async Task AServiceIsLeftStoppedWhenTheUpdateWorks()
    {
        var host = new Host { Blockers = new([], [], [], [Cowork]) };
        var services = new Services(host);
        await Run(host, new Prompt(host, AppCloseDecision.CloseAndRetry), services, _ => Worked);
        Assert.Empty(services.Starts);
    }

    // ---- An open window ----

    [Fact]
    public async Task AnOpenWindowIsAskedAboutAndThenClosedByTheAnswerNotBefore()
    {
        var host = new Host { Blockers = new(["Claude.exe"], [], [], []), Closing = _ => new(["Claude.exe"], []) };
        var prompt = new Prompt(host, AppCloseDecision.CloseAndRetry);
        var (ladder, runs) = await Run(host, prompt, null, _ => Worked);

        Assert.Equal(0, ladder.Result.ExitCode);
        Assert.Equal(1, runs);
        Assert.Equal(["Claude.exe"], Assert.Single(prompt.Requests).WindowedProcesses);
        Assert.Equal(["ask", "close"], host.Events);
        Assert.Equal([ClaudeFolder], host.ClosedIn);
    }

    [Fact]
    public async Task AWindowThatRefusesToCloseIsAskedAboutAgainAndTheAnswerIsFollowed()
    {
        var host = new Host { Blockers = new(["Claude.exe"], [], [], []) };
        var closings = 0;
        host.Closing = _ => ++closings == 1 ? new([], ["Claude.exe"]) : ClosedPrograms.None;
        var prompt = new Prompt(host, AppCloseDecision.CloseAndRetry, AppCloseDecision.Retry);
        var (ladder, runs) = await Run(host, prompt, null, _ => Worked);

        Assert.Equal(0, ladder.Result.ExitCode);
        Assert.Equal(1, runs);
        Assert.Equal(2, prompt.Requests.Count);
        Assert.False(prompt.Requests[0].RetriedAfterWindowStayedOpen);
        Assert.True(prompt.Requests[1].RetriedAfterWindowStayedOpen);
        Assert.Contains(ladder.Trail, x => x.Contains("stayed open"));
    }

    [Fact]
    public async Task AWindowThatStaysOpenTwiceEndsTheAskingWithAClearReasonAndNoRetry()
    {
        var host = new Host { Blockers = new(["Claude.exe"], [], [], []), Closing = _ => new([], ["Claude.exe"]) };
        var prompt = new Prompt(host, AppCloseDecision.CloseAndRetry, AppCloseDecision.CloseAndRetry);
        var (ladder, runs) = await Run(host, prompt, null, _ => Worked);

        Assert.Equal(0, runs);
        Assert.Equal(2, prompt.Requests.Count);
        Assert.NotEqual(0, ladder.Result.ExitCode);
        Assert.Contains(ladder.Trail, x => x.Contains("Claude.exe is still open"));
    }

    [Fact]
    public async Task SkippingNamesWhatWasInTheWayAndWhetherTheUpdateWasStaged()
    {
        var host = new Host { Blockers = new(["Claude.exe"], [], [], [Cowork]) };
        var services = new Services(host);
        var (ladder, runs) = await Run(host, new Prompt(host, AppCloseDecision.Skip), services, _ => Worked, InUse(deferred: true));

        Assert.Equal(0, runs);
        Assert.Empty(host.ClosedIn);
        Assert.Empty(services.Stops);
        var line = Assert.Single(ladder.Trail, x => x.StartsWith("You skipped updating Claude"));
        Assert.Contains("Claude.exe", line);
        Assert.Contains("CoworkVMService", line);
        Assert.Contains("staged", line);
        Assert.NotEqual(0, ladder.Result.ExitCode);
    }

    [Fact]
    public async Task SkippingWithoutAStagedUpdateSaysNothingWasChanged()
    {
        var host = new Host { Blockers = new(["Claude.exe"], [], [], []) };
        var (ladder, _) = await Run(host, new Prompt(host, AppCloseDecision.Skip), null, _ => Worked);
        Assert.Contains(ladder.Trail, x => x.Contains("Claude was not changed"));
    }

    [Fact]
    public async Task AnAppTheCloserSawBeingClosedByThePersonRetriesWithoutClosingAnything()
    {
        var host = new Host { Blockers = new(["Claude.exe"], [], [], []) };
        var (ladder, runs) = await Run(host, new Prompt(host, AppCloseDecision.ClosedByUser), null, _ => Worked);
        Assert.Equal(0, ladder.Result.ExitCode);
        Assert.Equal(1, runs);
        Assert.Empty(host.ClosedIn);
    }

    // ---- Nothing that can be named ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnidentifiedFailureAsksWithRetryAndSkipInsteadOfSayingNothingWasRunning(bool folderKnown)
    {
        var host = new Host();
        var prompt = new Prompt(host, AppCloseDecision.Retry);
        var (ladder, runs) = await Run(host, prompt, null, _ => Worked, folderKnown: folderKnown);

        Assert.Equal(0, ladder.Result.ExitCode);
        Assert.Equal(1, runs);
        var request = Assert.Single(prompt.Requests);
        Assert.False(request.CanAutoClose);
        Assert.Null(request.StillBlocked);
        Assert.Empty(request.WindowedProcesses);
        Assert.DoesNotContain(ladder.Trail, x => x.Contains("Nothing was running"));
    }

    // ---- Quiet background programs ----

    [Fact]
    public async Task OnlyBackgroundProgramsAreClosedAtOnceWithoutAskingAnyone()
    {
        var host = new Host { Blockers = new([], ["claude.exe"], [], []), Closing = _ => new(["claude.exe"], []) };
        var prompt = new Prompt(host);
        var (ladder, runs) = await Run(host, prompt, null, _ => Worked);

        Assert.Equal(0, ladder.Result.ExitCode);
        Assert.Equal(1, runs);
        Assert.Empty(prompt.Requests);
        Assert.Contains(ladder.Trail, x => x.StartsWith("Closed claude.exe"));
    }

    // ---- No one to ask ----

    [Fact]
    public async Task WithoutAPromptABlockingServiceIsNamedInsteadOfNothingWasRunning()
    {
        var host = new Host { Blockers = new([], [], ["cowork-svc.exe"], [Cowork]) };
        var (ladder, runs) = await Run(host, null, null, _ => Worked);

        Assert.Equal(0, runs);
        Assert.NotEqual(0, ladder.Result.ExitCode);
        var line = Assert.Single(ladder.Trail, x => x.Contains("CoworkVMService"));
        Assert.Contains("cowork-svc.exe", line);
        Assert.DoesNotContain(ladder.Trail, x => x.Contains("Nothing was running"));
    }

    [Fact]
    public async Task WithoutAPromptNothingDetectableStillSaysSoAndNoWindowIsAskedAbout()
    {
        var host = new Host();
        var (ladder, runs) = await Run(host, null, null, _ => Worked);
        Assert.Equal(0, runs);
        Assert.Contains(ladder.Trail, x => x.Contains("Nothing was running from the folders Claude said were in use."));
    }

    [Fact]
    public async Task WithoutAPromptAWindowThatClosesStillRetriesLikeBefore()
    {
        var host = new Host { Blockers = new(["Claude.exe"], [], [], []), Closing = _ => new(["Claude.exe"], []) };
        var (ladder, runs) = await Run(host, null, null, _ => Worked);
        Assert.Equal(0, ladder.Result.ExitCode);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void BlockersAreDescribedInPlainWords()
    {
        Assert.Equal("", RunningBlockers.None.Describe());
        Assert.False(RunningBlockers.None.Any);
        var all = new RunningBlockers(["a.exe"], ["b.exe"], ["c.exe"], [Cowork]);
        Assert.True(all.HasUserFacingOrPrivileged);
        Assert.Equal("the open window of a.exe, b.exe running in the background, the administrator program c.exe and the background service CoworkVMService", all.Describe());
        Assert.False(new RunningBlockers([], ["b.exe"], [], []).HasUserFacingOrPrivileged);
    }

    [Fact]
    public async Task ANonStoreServiceDoesNotClaimAutoCloseAndNeverCallsThePackageServiceHelper()
    {
        var tool = new ManagedPackage(ManagerKind.Winget, "Vendor.Tool", "Tool", "1.0.0.0", "2.0.0.0", Source: "winget");
        var pc = new FakePc { Programs = [new UninstallEntry(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Tool", "Tool", "1.0.0.0", "Vendor", "", "", @"C:\Apps\Tool", "", false, false, false, false)], Folders = { @"C:\Apps\Tool" } };
        var host = new Host { Blockers = new([], [], [], [new BlockingService("ToolSvc", "Tool Service", true)]) };
        var services = new Services(host);
        var prompt = new Prompt(host, AppCloseDecision.Retry);
        var recovery = new UpdateRecovery(pc, host, new Quiet(), null, null, null, prompt, services) { Delay = (_, _) => Task.CompletedTask };
        var runs = 0;
        var ladder = await recovery.RecoverAsync(tool, new(unchecked((int)0x8A150006), "Installer failed with exit code: 32", ""), _ => Task.FromResult(++runs == 1 ? Worked : InUse()), () => Task.FromResult(new CommandResult(0, "Done", "")), null, CancellationToken.None);

        Assert.Equal(0, ladder.Result.ExitCode);
        var request = Assert.Single(prompt.Requests);
        Assert.False(request.CanAutoClose);
        Assert.Empty(services.Stops);
    }
}
