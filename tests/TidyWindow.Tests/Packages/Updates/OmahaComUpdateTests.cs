using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>An Omaha app bundle that walks through a script of states, one per question, and then stays on the last.</summary>
internal sealed class FakeOmahaBundle(params OmahaState[] script) : IOmahaBundle
{
    private int next;
    public int Checks, Installs, Disposals;
    public Action? OnInstall;
    public void CheckForUpdate() => Checks++;
    public void Install() { Installs++; OnInstall?.Invoke(); }
    public OmahaState State() => script[Math.Min(next++, script.Length - 1)];
    public void Dispose() => Disposals++;
}

internal sealed class RecordedProgress : IProgress<CommandOutput>
{
    public List<CommandOutput> Lines = [];
    public void Report(CommandOutput value) => Lines.Add(value);
}

/// <summary>
/// Chrome, Edge and Brave are updated through their updater's on-demand COM interface when it is there (it waits for the update and skips the scheduler's cooldown),
/// and through its command line when it is not: <c>/ua</c> for Omaha 3, <c>--wake</c> for the Chromium Updater (Omaha 4), which no longer knows <c>/ua</c>.
/// </summary>
public sealed class OmahaComUpdateTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Local = @"C:\Users\x\AppData\Local";
    private const string X86 = @"C:\Program Files (x86)";
    private const string ChromeGuid = "{8A69D345-D564-463C-AFF1-A69D9E530F96}";
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(1);

    private static OmahaState State(int value, string version = "159.0.8154.59", long done = 0, long total = 0, int install = 0, int error = 0, string message = "") =>
        new(value, version, done, total, install, error, message);

    private static Task<CommandResult?> Run(FakeOmahaBundle bundle, RecordedProgress? progress = null, TimeSpan? timeout = null, CancellationToken token = default) =>
        OmahaComUpdater.RunAsync(() => bundle, timeout ?? TimeSpan.FromSeconds(30), Fast, progress, token);

    // Asks the real Chrome updater on this PC whether an update exists. It only checks: nothing is ever installed. Opt in with TIDYWINDOW_LIVE_TESTS=1.
    [LiveFact]
    public async Task LiveChromeUpdaterAnswersACheckWithoutInstallingAnything()
    {
        var state = await Task.Run(() =>
        {
            using var bundle = OmahaComUpdater.OpenBundle("GoogleUpdate.Update3WebMachine", ChromeGuid);
            bundle.CheckForUpdate();
            var seen = bundle.State();
            for (var i = 0; i < 60 && seen.Value is not (4 or 16 or 17); i++) { Thread.Sleep(500); seen = bundle.State(); }
            return seen;
        });
        output.WriteLine(state.ToString());
        Assert.Contains(state.Value, new[] { 4, 16, 17 });
    }

    [Fact]
    public async Task AnUpdateIsCheckedStartedOnceAndReportedUntilTheUpdaterSaysItIsInstalled()
    {
        var bundle = new FakeOmahaBundle(State(3, ""), State(3, ""), State(4), State(7, done: 50, total: 100), State(7, done: 50, total: 100), State(7, done: 100, total: 100), State(13, install: 30), State(13, install: 30), State(14));
        var progress = new RecordedProgress();

        var result = await Run(bundle, progress);

        Assert.Equal(0, result!.ExitCode);
        Assert.Equal(1, bundle.Checks);
        Assert.Equal(1, bundle.Installs);
        Assert.Equal(1, bundle.Disposals);
        // Each line once, however often the updater was asked.
        Assert.Equal(["Checking for updates…", "Update 159.0.8154.59 found.", "Downloading 159.0.8154.59 (50%)…", "Downloading 159.0.8154.59 (100%)…", "Installing 159.0.8154.59 (30%)…", "The update to 159.0.8154.59 was installed."], progress.Lines.Select(x => x.Text));
        Assert.All(progress.Lines, line => Assert.Equal(CommandOutputKind.Notice, line.Kind));
        Assert.Contains("was installed", result.Output);
    }

    [Fact]
    public async Task NoUpdateForThisPcIsAnAnswerNotAFailure()
    {
        var bundle = new FakeOmahaBundle(State(3, ""), State(16, ""));

        var result = await Run(bundle);

        Assert.Equal(0, result!.ExitCode);
        Assert.Equal(0, bundle.Installs);
        Assert.Contains("no update is available", result.Output);
        // The caller is told it was the updater's own answer, not an installer that ran without changing anything.
        Assert.True(result.NoUpdateOffered);
        Assert.False((await Run(new FakeOmahaBundle(State(3, ""), State(4), State(14))))!.NoUpdateOffered);
    }

    [Fact]
    public async Task AnErrorStateReturnsTheUpdatersCodeAndMessage()
    {
        var code = unchecked((int)0x80042001);
        var result = await Run(new FakeOmahaBundle(State(3, ""), State(17, "", error: code, message: "Update failed.")));

        Assert.Equal(code, result!.ExitCode);
        Assert.Contains("Update failed.", result.Error);
        Assert.Contains("0x80042001", result.Error);

        var silent = await Run(new FakeOmahaBundle(State(17, "")));
        Assert.Equal(1, silent!.ExitCode);
    }

    [Fact]
    public async Task AnInterfaceThatIsNotThereLeavesTheWayOpenForTheCommandLine()
    {
        Assert.Null(await OmahaComUpdater.RunAsync(() => throw new InvalidOperationException("not registered"), TimeSpan.FromSeconds(1), Fast, null, default));
        var broken = new BrokenCheck();
        Assert.Null(await OmahaComUpdater.RunAsync(() => broken, TimeSpan.FromSeconds(1), Fast, null, default));
        Assert.Equal(1, broken.Disposals);
    }

    private sealed class BrokenCheck : IOmahaBundle
    {
        public int Disposals;
        public void CheckForUpdate() => throw new System.Runtime.InteropServices.COMException("0x80070002");
        public void Install() { }
        public OmahaState State() => throw new InvalidOperationException();
        public void Dispose() => Disposals++;
    }

    private static readonly int ServiceDisabled = unchecked((int)0x80070422);

    private sealed class DisabledCheck : IOmahaBundle
    {
        public int Disposals;
        public void CheckForUpdate() => throw new System.Runtime.InteropServices.COMException("The service cannot be started, either because it is disabled.", unchecked((int)0x80070422));
        public void Install() { }
        public OmahaState State() => throw new InvalidOperationException();
        public void Dispose() => Disposals++;
    }

    [Fact]
    public async Task ADisabledUpdaterServiceIsAnAnswerFromTheInterfaceNotAReasonToTryTheCommandLine()
    {
        // The interface could not even start the service: the command line goes through the same service, so the result is returned instead of null.
        var comFailure = await OmahaComUpdater.RunAsync(() => throw new System.Runtime.InteropServices.COMException("disabled", ServiceDisabled), TimeSpan.FromSeconds(1), Fast, null, default);
        Assert.Equal(ServiceDisabled, comFailure!.ExitCode);
        Assert.True(OmahaComUpdater.IsServiceDisabled(comFailure));
        Assert.Contains("0x80070422", comFailure.Error);

        // Activator.CreateInstance wraps what the class factory throws.
        var wrapped = await OmahaComUpdater.RunAsync(() => throw new System.Reflection.TargetInvocationException(new System.Runtime.InteropServices.COMException("disabled", ServiceDisabled)), TimeSpan.FromSeconds(1), Fast, null, default);
        Assert.Equal(ServiceDisabled, wrapped!.ExitCode);

        var check = new DisabledCheck();
        var atCheck = await OmahaComUpdater.RunAsync(() => check, TimeSpan.FromSeconds(1), Fast, null, default);
        Assert.Equal(ServiceDisabled, atCheck!.ExitCode);
        Assert.Equal(1, check.Disposals);

        // Any other failure still leaves the way open for the command line.
        Assert.Null(await OmahaComUpdater.RunAsync(() => throw new System.Runtime.InteropServices.COMException("other", unchecked((int)0x80004005)), TimeSpan.FromSeconds(1), Fast, null, default));
    }

    [Theory]
    [InlineData(0, "::CoCreateInstance failed: {3B8F6E2D-0A5C-4F0B-9F37-2D2F0A6D8A11}: 80070422", true)]
    [InlineData(0, "Failed to start the service: 0x80070422", true)]
    [InlineData(0, "hr = 0X80070422.", true)]
    [InlineData(unchecked((int)0x80070422), "", true)]
    [InlineData(0, "Access is denied (0x5) writing updater_history.jsonl", false)]
    [InlineData(0, "An update to 159.0.1 was installed.", false)]
    [InlineData(0, "error 0x800704220 is something else", false)]
    [InlineData(1, "", false)]
    public void TheCommandLinesOwnDisabledServiceMessageIsRecognisedEvenWhenItExitsWithZero(int exit, string output, bool disabled) =>
        Assert.Equal(disabled, OmahaComUpdater.IsServiceDisabled(new CommandResult(exit, output, "")));

    [Fact]
    public async Task APlannedBrowserUpdateThroughADisabledServiceReturnsTheDisabledResultFromItsInProcessWay()
    {
        var native = Native([Machine], open: (_, _) => throw new System.Runtime.InteropServices.COMException("disabled", ServiceDisabled));
        var (plan, _) = await native.PlanAsync(Chrome(), false, default);
        var result = await plan!.InProcess!(null, default);
        Assert.True(OmahaComUpdater.IsServiceDisabled(result!));
    }

    [Fact]
    public async Task AnUpdaterThatNeverFinishesEndsWithAFailureAndCancellationStillCancels()
    {
        var stuck = new FakeOmahaBundle(State(3, ""));
        var late = await Run(stuck, timeout: TimeSpan.FromMilliseconds(50));
        Assert.Equal(1, late!.ExitCode);
        Assert.Contains("did not finish", late.Error);
        Assert.Equal(1, stuck.Disposals);

        using var cancel = new CancellationTokenSource();
        var running = Run(new FakeOmahaBundle(State(3, "")), token: cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    // ---- which updater, which scope, which command line ----

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => Task.FromResult(ClosedPrograms.None);
        public string ReadHead(string path, int bytes) => "";
    }

    private sealed class NoRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No command should run while planning.");
    }

    private static readonly string Machine = X86 + @"\Google\Update\GoogleUpdate.exe";
    private static readonly string User = Local + @"\Google\Update\GoogleUpdate.exe";

    private static NativeUpdate Native(string[] files, Func<bool, bool>? registered = null, Func<string, string?>? server = null, bool omaha4 = false, (InstallerSignature, string)? signature = null,
        Func<string, string, IOmahaBundle>? open = null) =>
        new(new NoRunner(), new Host())
        {
            ProgramFiles = @"C:\Program Files", ProgramFilesX86 = X86, CommonProgramFiles = @"C:\Program Files\Common Files", LocalAppData = Local,
            FileExists = files.ToHashSet(StringComparer.OrdinalIgnoreCase).Contains, FolderExists = _ => true,
            ProtectedProblem = path => path.StartsWith(@"C:\Program Files", StringComparison.OrdinalIgnoreCase) ? null : "it is in a folder this account can change.",
            IsLink = _ => false, Verify = _ => signature ?? (InstallerSignature.Valid, "Google LLC"), IsOmaha4 = _ => omaha4,
            OpenOmaha = open ?? ((_, _) => new FakeOmahaBundle(State(16, ""))),
            ClientRegistered = (machine, _, _) => (registered ?? (_ => true))(machine),
            ComServer = server ?? (_ => User)
        };

    private static ManagedPackage Chrome(string id = "Google.Chrome", string? location = null) => new(ManagerKind.Winget, id, "Google Chrome", "158.0.1.1", InstallLocation: location);

    [Theory]
    [InlineData("Google.Chrome", "GoogleUpdate.Update3WebMachine", "{8A69D345-D564-463C-AFF1-A69D9E530F96}")]
    [InlineData("Google.Chrome.EXE", "GoogleUpdate.Update3WebMachine", "{8A69D345-D564-463C-AFF1-A69D9E530F96}")]
    [InlineData("Google.Chrome.Beta", "GoogleUpdate.Update3WebMachine", "{8237E44A-0054-442C-B6B6-EA0509993955}")]
    [InlineData("Google.Chrome.Dev.EXE", "GoogleUpdate.Update3WebMachine", "{401C381F-E0DE-4B85-8BD8-3F3F14FBDA57}")]
    [InlineData("Google.Chrome.Canary", "GoogleUpdate.Update3WebMachine", "{4EA16AC7-FD5A-47C3-875B-DBF4A2008C20}")]
    [InlineData("Microsoft.Edge", "MicrosoftEdgeUpdate.Update3WebMachine", "{56EB18F8-B008-4CBD-B6D2-8C97FE7E9062}")]
    [InlineData("Microsoft.Edge.Canary", "MicrosoftEdgeUpdate.Update3WebMachine", "{65C35B14-6C1D-4122-AC46-7148CC9D6497}")]
    [InlineData("Brave.Brave", "BraveUpdate.Update3WebMachine", "{AFE6A462-C574-4B8A-AF43-4CC60DF4563B}")]
    [InlineData("Brave.Brave.Nightly", "BraveUpdate.Update3WebMachine", "{C6CB981E-DB30-4876-8639-109F8933582C}")]
    public async Task APcWideBrowserIsAskedThroughItsMachineUpdaterWithItsOwnApplicationId(string id, string progId, string guid)
    {
        var opened = new List<(string, string)>();
        var folder = id.StartsWith("Microsoft") ? @"\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe" : id.StartsWith("Brave") ? @"\BraveSoftware\Update\BraveUpdate.exe" : @"\Google\Update\GoogleUpdate.exe";
        var bundle = new FakeOmahaBundle(State(14));
        var native = Native([X86 + folder], open: (p, g) => { opened.Add((p, g)); return bundle; });

        var (plan, note) = await native.PlanAsync(new(ManagerKind.Winget, id, id, "1"), false, default);

        Assert.Null(note);
        Assert.Equal(X86 + folder, plan!.FileName);
        Assert.False(plan.Elevate);
        Assert.Null(plan.SignedBy);
        var result = await plan.InProcess!(null, default);
        Assert.Equal(0, result!.ExitCode);
        Assert.Equal([(progId, guid)], opened);
    }

    [Fact]
    public async Task WithoutTheInterfaceWiredInOnlyTheCommandLineIsPlanned()
    {
        var plain = new NativeUpdate(new NoRunner(), new Host()) { ProgramFilesX86 = X86, FileExists = f => f == Machine, ProtectedProblem = _ => null, IsOmaha4 = _ => false, ClientRegistered = (_, _, _) => true };
        var (plan, _) = await plain.PlanAsync(Chrome(), false, default);
        Assert.Null(plan!.InProcess);
        Assert.Equal(["/ua", "/installsource", "scheduler"], plan.Arguments);
    }

    [Fact]
    public async Task AnAppTheUpdaterDoesNotKnowIsLeftToTheCommandLine()
    {
        var (plan, _) = await Native([Machine], registered: _ => false).PlanAsync(Chrome(), false, default);
        Assert.Null(plan!.InProcess);
        Assert.Equal(Machine, plan.FileName);
    }

    [Fact]
    public async Task AUpdaterInAFolderThatAnyoneCanChangeIsNeverAskedForThePcWideScope()
    {
        // The PC-wide updater sits in a folder this account can change: refused, and the COM class it would serve is not used for it.
        var weak = new NativeUpdate(new NoRunner(), new Host()) { ProgramFilesX86 = X86, LocalAppData = Local, FileExists = f => f == Machine, ProtectedProblem = _ => "anyone can change this folder.", OpenOmaha = (_, _) => throw new InvalidOperationException("must not open"),
            ClientRegistered = (_, _, _) => true, IsOmaha4 = _ => false };
        var (plan, note) = await weak.PlanAsync(Chrome(), false, default);
        Assert.Null(plan);
        Assert.Contains("anyone can change this folder", note);
    }

    [Fact]
    public async Task APerUserBrowserIsAskedThroughItsUserUpdaterOnlyWhenTheClassIsServedByTheVerifiedFile()
    {
        var opened = new List<string>();
        var native = Native([User], registered: machine => !machine, server: _ => User, open: (progId, _) => { opened.Add(progId); return new FakeOmahaBundle(State(14)); });

        var (plan, note) = await native.PlanAsync(Chrome(), false, default);

        Assert.Null(note);
        Assert.Equal(User, plan!.FileName);
        Assert.Equal("Google LLC", plan.SignedBy);
        await plan.InProcess!(null, default);
        Assert.Equal(["GoogleUpdate.Update3WebUser"], opened);
        // Per-user Omaha 4 registers updater.exe under Google\GoogleUpdater\<version>\ instead of Google\Update\GoogleUpdate.exe:
        // when it is present and signed by Google LLC, planning accepts it; an unsigned or foreign server is refused.
        var omaha4Server = Local + @"\Google\GoogleUpdater\159.0.8140.0\updater.exe";
        var (omaha4Plan, _) = await Native([User, omaha4Server], registered: machine => !machine, server: _ => omaha4Server, omaha4: true).PlanAsync(Chrome(), false, default);
        Assert.NotNull(omaha4Plan!.InProcess);

        // A class that points somewhere else, or nowhere, is not trusted: the signed updater's command line runs instead.
        foreach (var other in new Func<string, string?>[] { _ => Local + @"\Evil\GoogleUpdate.exe", _ => null })
        {
            var (command, _) = await Native([User], registered: machine => !machine, server: other).PlanAsync(Chrome(), false, default);
            Assert.Null(command!.InProcess);
            Assert.Equal(User, command.FileName);
        }
    }

    [Fact]
    public async Task APerUserUpdaterThatIsNotSignedByTheBrowsersPublisherIsRefusedAndNeverAsked()
    {
        var (plan, note) = await Native([User], registered: machine => !machine, signature: (InstallerSignature.Valid, "Someone Else")).PlanAsync(Chrome(), false, default);
        Assert.Null(plan);
        Assert.Contains("not by Google LLC", note);
    }

    [Theory]
    [InlineData(@"ARP\Machine\X86\Google Chrome", null, true)]
    [InlineData(@"ARP\User\X64\Google Chrome", null, false)]
    [InlineData("Google.Chrome", @"C:\Users\x\AppData\Local\Google\Chrome\Application", false)]
    [InlineData("Google.Chrome", @"C:\Program Files\Google\Chrome\Application", true)]
    [InlineData("Google.Chrome", null, true)]
    public async Task TheScopeIsTheOneTheRegistryAndTheInstallFolderPointTo(string id, string? location, bool machine)
    {
        var native = Native([Machine, User], server: _ => User);
        var app = new ManagedPackage(ManagerKind.Winget, id, "Google Chrome", "1", CatalogId: id.StartsWith("ARP") ? "Google.Chrome" : null, InstallLocation: location);

        var (plan, _) = await native.PlanAsync(app, false, default);

        Assert.Equal(machine ? Machine : User, plan!.FileName);
        Assert.NotNull(plan.InProcess);
    }

    [Fact]
    public async Task WhenOnlyOneScopeIsRegisteredThatOneIsUsedWhateverTheIdSuggests()
    {
        var (user, _) = await Native([Machine, User], registered: machine => !machine, server: _ => User).PlanAsync(Chrome(), false, default);
        Assert.Equal(User, user!.FileName);
        var (pc, _) = await Native([Machine, User], registered: machine => machine).PlanAsync(Chrome(), false, default);
        Assert.Equal(Machine, pc!.FileName);
    }

    [Theory]
    [InlineData(false, true, new[] { "/ua", "/installsource", "scheduler" })]
    [InlineData(false, false, new[] { "/ua", "/installsource", "scheduler" })]
    [InlineData(true, true, new[] { "--wake", "--system" })]
    [InlineData(true, false, new[] { "--wake" })]
    public async Task TheCommandLineFallbackMatchesTheUpdatersGeneration(bool omaha4, bool machine, string[] expected)
    {
        var native = Native(machine ? [Machine] : [User], omaha4: omaha4, registered: scope => scope == machine, server: _ => User);

        var (plan, _) = await native.PlanAsync(Chrome(), false, default);

        Assert.Equal(expected, plan!.Arguments);
        Assert.True(plan.Background);
    }
}
