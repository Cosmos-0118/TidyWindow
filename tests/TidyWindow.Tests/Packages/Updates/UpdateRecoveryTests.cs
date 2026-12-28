using System.Net;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>What happens after WinGet fails to update an app: each failure gets the remedy it points to, an update that works is left alone.</summary>
[SupportedOSPlatform("windows")]
public sealed class UpdateRecoveryTests : IDisposable
{
    private const string ClaudeFull = "Claude_8.19396.0.0_x64__pzs8sxrjxfjjc";
    private const string ClaudeFolder = @"C:\Packages\" + ClaudeFull;
    private static readonly ManagedPackage Claude = new(ManagerKind.Winget, "Anthropic.Claude", "Claude", "1.0.0.0", "2.0.0.0", Source: "winget");
    private static readonly ManagedPackage Aida = new(ManagerKind.Winget, "FinalWire.AIDA64.Extreme", "AIDA64 Extreme", "1.0.0.0", "2.0.0.0", Source: "winget");

    // The two real WinGet runs behind the Claude failure: unelevated it needs administrator rights; elevated it exits 0 although a tray helper blocks the install.
    private const string NeedsAdmin = "Found Claude [Anthropic.Claude]\nStarting package install...\nInstaller failed with exit code: 0x80073d28 : Administrator privileges required to install packaged service";
    private const string ClaudeLog = """
        2026-12-05 10:00:00.100 [CLI ] Found Claude [Anthropic.Claude]
        2026-12-05 10:00:01.200 [FAIL] error 0x80073D02: Unable to install because the following apps need to be closed Claude_8.19396.0.0_x64__pzs8sxrjxfjjc.
        2026-12-05 10:00:01.300 [FAIL] Terminating context: 0x8a150006
        2026-12-05 10:00:01.400 [CLI ] Leaf command succeeded: root:upgrade
        """;

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-update-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static ManagerStatus Ready() => new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1", "winget.exe", "Ready");

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "winget.exe";
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public Func<string, ClosedPrograms> Closing = _ => ClosedPrograms.None;
        public List<string> ClosedIn = [];
        /// <summary>What is seen running from the folders asked about; none by default.</summary>
        public Func<IReadOnlyList<string>, RunningBlockers> Inspecting = _ => RunningBlockers.None;
        public List<IReadOnlyList<string>> Inspected = [];
        public RunningBlockers InspectBlockers(IReadOnlyList<string> folders, IReadOnlyList<string> packageFullNames) { Inspected.Add(folders); return Inspecting(folders); }
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) { ClosedIn.Add(folder); return Task.FromResult(Closing(folder)); }
        public string ReadHead(string path, int bytes) => "";
    }

    /// <summary>A WinGet that lists the app at <see cref="Version"/> and answers each upgrade from a script. Any other program is answered by <see cref="Other"/>.</summary>
    private sealed class Winget(Func<CommandSpec, int, CommandResult> upgrade) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public string Id = "Anthropic.Claude", Name = "Claude", Version = "1.0.0.0", Source = "winget";
        public Func<CommandSpec, CommandResult?>? Other;
        public IEnumerable<CommandSpec> Upgrades => Commands.Where(x => x.FileName == "winget.exe" && x.Arguments.Count > 0 && x.Arguments[0] == "upgrade");
        public CommandResult Done(string newVersion = "2.0.0.0") { Version = newVersion; return new(0, "Successfully installed", ""); }

        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            if (Other?.Invoke(command) is { } other) return Task.FromResult(other);
            if (command.Arguments.Count > 0 && command.Arguments[0] == "list") return Task.FromResult(new CommandResult(0, Table(Name, Id, Version, Source), ""));
            if (command.Arguments.Count > 0 && command.Arguments[0] == "source") return Task.FromResult(new CommandResult(0, "Done", ""));
            return Task.FromResult(upgrade(command, Upgrades.Count()));
        }
    }

    private static string Table(string name, string id, string version, string source)
    {
        string[] head = ["Name", "Id", "Version", "Source"], row = [name, id, version, source];
        var widths = head.Select((h, i) => Math.Max(h.Length, row[i].Length) + 2).ToArray();
        string Line(string[] cells) => string.Concat(cells.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd();
        return Line(head) + "\n" + new string('-', widths.Sum()) + "\n" + Line(row) + "\n";
    }

    private sealed class Diag(params WingetDiagFindings?[] script) : IWingetDiagnostics
    {
        private readonly Queue<WingetDiagFindings?> queue = new(script);
        public int Reads { get; private set; }
        public WingetDiagFindings? Read(DateTimeOffset since, IReadOnlyList<string> packageIds) { Reads++; return queue.Count > 0 ? queue.Dequeue() : null; }
    }

    private sealed class BusyPc(Func<bool> busy) : IInstallSystem
    {
        private readonly FakePc inner = new();
        public IReadOnlyList<UninstallEntry> Entries() => inner.Entries();
        public IReadOnlyList<MsiProduct> Products() => inner.Products();
        public int ProductState(string code) => inner.ProductState(code);
        public bool FileExists(string path) => false;
        public bool FolderExists(string path) => false;
        public bool DriveAvailable(string path) => true;
        public string? FindOnPath(string fileName) => null;
        public string Expand(string text) => text;
        public bool InstallLockExists() => false;
        public bool InstallerBusy() => busy();
        public IReadOnlyList<RunningInstaller> Installers() => [];
        public IReadOnlyList<string> PendingRestart() => [];
        public bool EndProcess(int id) => false;
    }

    private static FakePc Pc() => new() { Folders = { ClaudeFolder } };

    private static CommandResult Fail(string text, uint code = 0x8A150006) => new(unchecked((int)code), text, "");
    private static CommandResult InstallerFailed(string code) => Fail($"Found Claude [Anthropic.Claude]\nStarting package install...\nInstaller failed with exit code: {code}");

    private static UpdateRecovery Recovery(IInstallSystem pc, Host host, Winget runner, IWingetDiagnostics? diag = null, NativeUpdate? native = null) =>
        new(pc, host, runner, diag, native) { Delay = (_, _) => Task.CompletedTask, PackageFolder = name => name == ClaudeFull ? ClaudeFolder : null };

    private InstallationService Service(Winget runner, UpdateRecovery? recovery, SkippedUpdates? skipped = null) =>
        new(new PackageService(runner, new Locator()), runner, new Locator(), skipped ?? new SkippedUpdates(Path.Combine(folder, "skipped.json")), null, null, recovery) { VerifyDelays = [], LateVerifyDelays = [] };

    // ---- Reading what failed ----

    [Fact]
    public void TheNewWinGetCodesAreExplainedInPlainLanguage()
    {
        Assert.Contains("vendor", InstallFailure.Explain(new(unchecked((int)0x8A150011), "", ""))!);
        Assert.Contains("checksum", InstallFailure.Explain(new(-1978335215, "", ""))!);
        Assert.Contains("Administrator rights", InstallFailure.Explain(new(-1978335207, "", ""))!);
        var running = InstallFailure.Explain(new(unchecked((int)0x8A150006), "Installer failed with exit code: 0x80073d02", ""))!;
        Assert.Contains("0x80073d02", running);
        Assert.Contains("still running", running);
        Assert.True(InstallFailure.HashMismatch(new(-1978335215, "", "")));
        Assert.True(InstallFailure.AppIsRunning(new(unchecked((int)0x8A150006), "Installer failed with exit code: 0x80073d02", "")));
        Assert.False(InstallFailure.AppIsRunning(new(1, "nothing", "")));
        Assert.True(InstallFailure.NeedsAdministrator(new(-1978335207, "", "")));
    }

    // ---- WinGet's own log ----

    [Fact]
    public void TheDiagnosticLogGivesTheRealErrorAndTheAppThatBlocksTheUpdate()
    {
        var found = WingetDiagLog.Parse(ClaudeLog, "WinGet-1.log")!;
        Assert.Equal("0x80073D02", found.InstallerCode, ignoreCase: true);
        Assert.Equal([ClaudeFull], found.BlockingPackages);
        Assert.Contains(found.Errors, x => x.Contains("Terminating") || x.Contains("0x8a150006", StringComparison.OrdinalIgnoreCase));
        Assert.False(found.HashMismatch);
    }

    [Fact]
    public void AnElevatedRunThatExitedZeroIsAFailureWithTheTrueError()
    {
        // The elevated window's output cannot be captured, so what the first, unelevated run said (0x80073d28) must not stand in for it.
        var stale = new CommandResult(0, NeedsAdmin, "");
        var fixedResult = WingetDiagLog.Apply(stale, WingetDiagLog.Parse(ClaudeLog, "WinGet-1.log"));
        Assert.NotEqual(0, fixedResult.ExitCode);
        Assert.Equal(unchecked((int)0x80073D02), InstallFailure.InnerExitCode(fixedResult));
        Assert.DoesNotContain("0x80073d28", fixedResult.Output, StringComparison.OrdinalIgnoreCase);
        Assert.True(InstallFailure.AppIsRunning(fixedResult));
        Assert.Equal([ClaudeFull], WingetDiagLog.BlockingPackageNames(fixedResult.Output));
    }

    [Fact]
    public void AHashFailureInTheLogIsAHashMismatchEvenWhenWinGetExitedZero()
    {
        var found = WingetDiagLog.Parse("[FAIL] Package hash verification failed\n[CLI ] Leaf command succeeded", "x.log");
        Assert.True(found!.HashMismatch);
        Assert.True(InstallFailure.HashMismatch(WingetDiagLog.Apply(new(0, "", ""), found)));
    }

    [Fact]
    public void ALogOfARunThatWorkedRecordsNoFailure()
    {
        Assert.Null(WingetDiagLog.Parse("[CLI ] Starting package install...\n[SQL ] error 0x80070002: file not found while checking the cache\n[CLI ] Leaf command succeeded", "ok.log"));
        var result = new CommandResult(0, "Successfully installed", "");
        Assert.Equal(result, WingetDiagLog.Apply(result, null));
    }

    [Fact]
    public void TheNewestLogOfThisRunThatNamesThePackageIsTheOneRead()
    {
        Directory.CreateDirectory(folder);
        var now = DateTime.UtcNow;
        void Log(string name, string text, DateTime written) { var path = Path.Combine(folder, name); File.WriteAllText(path, text); File.SetLastWriteTimeUtc(path, written); }
        Log("WinGet-old.log", "Anthropic.Claude\nInstaller failed with exit code: 0x80073d28", now.AddHours(-3));
        Log("WinGet-other.log", "Other.App\nInstaller failed with exit code: 1603", now);
        Log("WinGet-new.log", ClaudeLog, now.AddSeconds(-1));
        Log("notes.txt", "Anthropic.Claude Installer failed with exit code: 5", now);
        var found = WingetDiagLog.Folder(folder).Read(new DateTimeOffset(now.AddMinutes(-1)), ["Anthropic.Claude"]);
        Assert.Equal("WinGet-new.log", found!.File);
        Assert.Null(WingetDiagLog.Folder(folder).Read(new DateTimeOffset(now.AddMinutes(-1)), ["Missing.App"]));
        Assert.Null(WingetDiagLog.Folder(Path.Combine(folder, "nowhere")).Read(DateTimeOffset.UtcNow.AddMinutes(-1), ["Anthropic.Claude"]));
    }

    // ---- The ladder, one failure at a time ----

    [Fact]
    public async Task AnUpdateThatWorksTheFirstTimeRunsOneCommandAndNothingElse()
    {
        Winget? runner = null;
        runner = new Winget((_, _) => runner!.Done());
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag())).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Single(runner.Upgrades);
        Assert.DoesNotContain("What TidyWindow tried", result.Detail);
    }

    [Fact]
    public async Task ClaudesTwoStepFailureIsAdminThenARunningTrayHelperThenClosedAndRetried()
    {
        Winget? runner = null;
        runner = new Winget((command, attempt) => attempt switch
        {
            1 => Fail(NeedsAdmin),                                   // unelevated: administrator rights needed
            2 => new(0, "", ""),                                     // elevated: exit 0, output not captured, 0x80073D02 only in WinGet's log
            _ => runner!.Done()                                      // the tray helper is closed: it installs
        });
        var host = new Host { Closing = _ => new(["claude.exe"], []) };
        var diag = new Diag(WingetDiagLog.Parse(ClaudeLog, "WinGet-1.log"), null);
        var result = await Service(runner, Recovery(Pc(), host, runner, diag)).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal([false, true, true], runner.Upgrades.Select(x => x.Elevate));
        Assert.Equal([ClaudeFolder], host.ClosedIn);
        Assert.Contains("What TidyWindow tried:", result.Detail);
        Assert.Contains("Closed claude.exe", result.Detail);
    }

    [Fact]
    public async Task ARunningWindowIsNeverClosedForThePersonAndTheTrueErrorIsReported()
    {
        var runner = new Winget((_, attempt) => attempt == 1 ? Fail(NeedsAdmin) : new(0, "", ""));
        var host = new Host { Closing = _ => new([], ["claude.exe"]) };
        var diag = new Diag(WingetDiagLog.Parse(ClaudeLog, "WinGet-1.log"));
        var result = await Service(runner, Recovery(Pc(), host, runner, diag)).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Equal(2, runner.Upgrades.Count());   // not run a third time into the open window
        Assert.Contains("claude.exe is still open", result.Detail);
        Assert.Contains("Save your work", result.Detail);
        // The real reason, not the stale one from the first run.
        Assert.Contains("0x80073d02", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("still running", result.Detail);
        Assert.DoesNotContain("Exit code: 0\n", result.Detail);
    }

    [Fact]
    public async Task AnUpdateBlockedByARunningAppWithoutALogFindsItsFolderFromTheInstallEntry()
    {
        Winget? runner = null;
        runner = new Winget((_, attempt) => attempt == 1 ? Fail("Starting package install...\nInstaller failed with exit code: 32") : runner!.Done()) { Id = "Vendor.Tool", Name = "Tool" };
        var pc = new FakePc { Programs = [new UninstallEntry(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Tool", "Tool", "1.0.0.0", "Vendor", "", "", @"C:\Apps\Tool", "", false, false, false, false)], Folders = { @"C:\Apps\Tool" } };
        var host = new Host { IsAdministrator = true, Closing = _ => new(["tool.exe"], []) };
        var tool = new ManagedPackage(ManagerKind.Winget, "Vendor.Tool", "Tool", "1.0.0.0", "2.0.0.0", Source: "winget");
        var result = await Service(runner, Recovery(pc, host, runner, new Diag())).RunAsync(Ready(), tool, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal([@"C:\Apps\Tool"], host.ClosedIn);
        Assert.Equal(2, runner.Upgrades.Count());
    }

    [Fact]
    public async Task AChangedInstallerRefreshesTheCatalogOnceAndRetriesWithoutEverTurningOffTheHashCheck()
    {
        Winget? runner = null;
        runner = new Winget((_, attempt) => attempt == 1 ? new(unchecked((int)0x8A150011), "Installer hash does not match; this cannot be overridden without the --ignore-security-hash option.", "") : runner!.Done()) { Id = Aida.Id, Name = Aida.Name };
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag())).RunAsync(Ready(), Aida, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var order = runner.Commands.Where(x => x.Arguments.Count > 0 && x.Arguments[0] is "upgrade" or "source").Select(x => x.Arguments[0]).ToArray();
        Assert.Equal(["upgrade", "source", "upgrade"], order);
        var refresh = runner.Commands.Single(x => x.Arguments.Count > 0 && x.Arguments[0] == "source");
        Assert.Equal(["source", "update", "--name", "winget", "--disable-interactivity"], refresh.Arguments);
        Assert.DoesNotContain(runner.Commands, x => x.Arguments.Contains("--ignore-security-hash"));
        Assert.Contains("Refreshed WinGet’s catalog", result.Detail);
    }

    [Fact]
    public async Task AInstallerThatStillDoesNotMatchIsReportedPlainlyAndNotOverridden()
    {
        var runner = new Winget((_, _) => new(unchecked((int)0x8A150011), "Installer hash does not match", "")) { Id = Aida.Id, Name = Aida.Name };
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag())).RunAsync(Ready(), Aida, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Equal(2, runner.Upgrades.Count());
        Assert.DoesNotContain(runner.Commands, x => x.Arguments.Contains("--ignore-security-hash"));
        Assert.Contains("checksum", result.Detail);
        Assert.Contains("does not turn off WinGet’s checksum check", result.Detail);
        Assert.Contains("vendor", result.Detail);
    }

    [Fact]
    public async Task AnInstallerThatIsBusyIsWaitedForAndThenTheUpdateRunsAgain()
    {
        var busy = 3;
        var waits = 0;
        Winget? runner = null;
        runner = new Winget((_, attempt) => attempt == 1 ? InstallerFailed("1618") : runner!.Done());
        var pc = new BusyPc(() => busy-- > 0);
        var recovery = new UpdateRecovery(pc, new Host(), runner, new Diag()) { Delay = (_, _) => { waits++; return Task.CompletedTask; } };
        var result = await Service(runner, recovery).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.True(waits >= 1);
        Assert.Equal(2, runner.Upgrades.Count());
        Assert.Contains("Waited for the other Windows Installer task", result.Detail);
    }

    [Fact]
    public async Task AGenericInstallerFailureIsRetriedOnceWithTheInstallersOwnWindow()
    {
        Winget? runner = null;
        runner = new Winget((command, attempt) => command.Arguments.Contains("--interactive") ? runner!.Done() : InstallerFailed("1603"));
        var result = await Service(runner, Recovery(Pc(), new Host { IsAdministrator = true }, runner, new Diag())).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal([false, true], runner.Upgrades.Select(x => x.Arguments.Contains("--interactive")));
        Assert.Contains("with the installer’s own window", result.Detail);
    }

    [Theory]
    [InlineData("1602")]   // the person cancelled the installer
    [InlineData("1223")]
    public async Task ACancelledInstallerIsNotRetried(string code)
    {
        var runner = new Winget((_, _) => InstallerFailed(code));
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag())).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Single(runner.Upgrades);
    }

    [Fact]
    public async Task WinGetNeedingAdministratorRightsByItsOwnCodeIsRunAgainAsAdministratorOnce()
    {
        Winget? runner = null;
        runner = new Winget((command, _) => command.Elevate ? runner!.Done() : new(unchecked((int)0x8A150019), "", ""));
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag())).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal([false, true], runner.Upgrades.Select(x => x.Elevate));
    }

    [Fact]
    public async Task AnAdministratorTidyWindowNeverAsksForAdministratorRightsAgain()
    {
        var runner = new Winget((_, _) => Fail(NeedsAdmin));
        var result = await Service(runner, Recovery(Pc(), new Host { IsAdministrator = true }, runner, new Diag())).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.DoesNotContain(runner.Upgrades, x => x.Elevate);
    }

    [Fact]
    public async Task AnInstallerThatInstallsADifferentWayIsTriedFromTheStoreWhenItsProductIsKnownElseSkipped()
    {
        Winget? runner = null;
        runner = new Winget((command, _) => command.Arguments.Contains("msstore") ? runner!.Done() : new(unchecked((int)0x8A15008E), "", ""));
        var app = Claude with { StoreProductId = "9PLM9XGG6VKS" };
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag())).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var store = runner.Upgrades.Last();
        Assert.Contains("9PLM9XGG6VKS", store.Arguments);
        Assert.Contains("--include-unknown", store.Arguments);

        var skipped = new SkippedUpdates(Path.Combine(folder, "skip.json"));
        var plain = new Winget((_, _) => new(unchecked((int)0x8A15008E), "", ""));
        var failed = await Service(plain, Recovery(Pc(), new Host(), plain, new Diag()), skipped).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, failed.Outcome);
        Assert.Single(plain.Upgrades);
        Assert.True(skipped.IsSkipped(Claude with { Version = "1.0.0.0" }, "2.0.0.0"));
        Assert.Contains("installs a different way", failed.Detail);
    }

    [Fact]
    public async Task WithoutARecoveryLadderTheUpdateBehavesAsItAlwaysDid()
    {
        var runner = new Winget((_, _) => InstallerFailed("1603"));
        var result = await Service(runner, null).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Single(runner.Upgrades);
    }

    [Fact]
    public async Task AStoreUpdateIsQueuedByItsProductIdAndNeverHidesTheStoreSource()
    {
        Winget? runner = null;
        runner = new Winget((_, _) => runner!.Done("26.1103.4239.0")) { Id = "OpenAI.ChatGPT", Name = "ChatGPT", Version = "26.1103.3517.0" };
        var app = new ManagedPackage(ManagerKind.Winget, "OpenAI.ChatGPT", "ChatGPT", "26.1103.3517.0", Source: "winget", StoreVersion: "26.1103.4239.0", StoreProductId: "9PLM9XGG6VKS");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag())).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var upgrade = Assert.Single(runner.Upgrades);
        Assert.Equal(["upgrade", "--id", "9PLM9XGG6VKS", "--exact", "--source", "msstore", "--include-unknown", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], upgrade.Arguments);
    }

    // ---- Tier 1: the app's own updater ----

    private const string VsWhere = """[{"productId":"Microsoft.VisualStudio.Product.Community","installationPath":"C:\\VS\\Community","displayName":"Visual Studio Community 2026","isPrerelease":false,"catalog":{"productLineVersion":"2026"}},{"productId":"Microsoft.VisualStudio.Product.Enterprise","installationPath":"C:\\VS\\Enterprise","displayName":"Visual Studio Enterprise 2022","isPrerelease":false,"catalog":{"productLineVersion":"2022"}}]""";
    private const string X86 = @"C:\Program Files (x86)";
    private const string Setup = X86 + @"\Microsoft Visual Studio\Installer\setup.exe";

    private static NativeUpdate Native(ICommandRunner runner, bool admin = false, Func<string, bool>? exists = null, Func<string, string?>? problem = null) =>
        new(runner, new Host { IsAdministrator = admin })
        {
            ProgramFiles = @"C:\Program Files", ProgramFilesX86 = X86, CommonProgramFiles = @"C:\Program Files\Common Files",
            FileExists = exists ?? (_ => true), FolderExists = _ => true, ProtectedProblem = problem ?? (_ => null), IsOmaha4 = _ => false
        };

    private static Winget VsRunner(Action? onSetup = null)
    {
        var runner = new Winget((_, _) => new(1, "winget must not be used", ""));
        runner.Other = command =>
        {
            if (command.FileName.EndsWith("vswhere.exe")) return new(0, VsWhere, "");
            if (command.FileName.EndsWith("setup.exe")) { onSetup?.Invoke(); return runner.Done("18.1.0"); }
            return null;
        };
        runner.Id = "Microsoft.VisualStudio.Community"; runner.Name = "Visual Studio Community 2026"; runner.Version = "18.0.0";
        return runner;
    }

    [Fact]
    public async Task VisualStudioIsUpdatedByItsOwnInstallerFoundThroughVswhere()
    {
        var runner = VsRunner();
        var (plan, note) = await Native(runner).PlanAsync(new(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "VS", "1"), false, default);
        Assert.Null(note);
        Assert.NotNull(plan);
        Assert.Equal(Setup, plan.FileName);
        Assert.Equal(["update", "--installPath", @"C:\VS\Community", "--passive", "--norestart", "--wait"], plan.Arguments);
        Assert.True(plan.Elevate);
        var vswhere = runner.Commands.Single();
        Assert.Equal(X86 + @"\Microsoft Visual Studio\Installer\vswhere.exe", vswhere.FileName);
        Assert.Equal(["-products", "*", "-format", "json", "-utf8"], vswhere.Arguments);
    }

    [Fact]
    public async Task AnAdministratorTidyWindowRunsTheVisualStudioInstallerWithoutAnotherPromptAndInteractiveDropsPassive()
    {
        var (plan, _) = await Native(VsRunner(), admin: true).PlanAsync(new(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "VS", "1"), true, default);
        Assert.False(plan!.Elevate);
        Assert.DoesNotContain("--passive", plan.Arguments);
    }

    [Theory]
    [InlineData("Microsoft.VisualStudio.Enterprise", true)]
    [InlineData("Microsoft.VisualStudio.2022.Enterprise", true)]
    [InlineData("Microsoft.VisualStudio.2026.Community", true)]
    [InlineData("Microsoft.VisualStudio.Professional", false)]    // not installed
    [InlineData("Microsoft.VisualStudio.BuildTools", false)]
    [InlineData("Microsoft.VisualStudio.2022.Community", false)]  // Community is installed, but as 2026
    public async Task OnlyTheInstalledEditionAndYearIsUpdated(string id, bool found)
    {
        var (plan, note) = await Native(VsRunner()).PlanAsync(new(ManagerKind.Winget, id, "VS", "1"), false, default);
        Assert.Null(note);
        Assert.NotNull(plan);
        // An edition the installer does not list is not updated with WinGet either: the plan only refuses, and starts nothing.
        Assert.Equal(found, plan.FileName.Length > 0);
        if (!found) Assert.True((await plan.InProcess!(null, default))!.ExitCode < 0);
    }

    private const string InsidersWhere = """[{"productId":"Microsoft.VisualStudio.Product.Community","installationPath":"C:\\VS\\Insiders","displayName":"Visual Studio Community 2026 Insiders","isPrerelease":true,"catalog":{"productLineVersion":"2026"}}]""";

    [Theory]
    [InlineData("Microsoft.VisualStudio.Community.Insiders")]
    [InlineData("Microsoft.VisualStudio.2026.Community.Insiders")]
    [InlineData("Microsoft.VisualStudio.Community.Preview")]
    public async Task AnInsidersOrPreviewVisualStudioIsUpdatedByItsOwnInstallerAndVswhereIsAskedForPrereleases(string id)
    {
        var runner = VsRunner(); runner.Other = c => c.FileName.EndsWith("vswhere.exe") ? new(0, InsidersWhere, "") : null;
        var (plan, note) = await Native(runner).PlanAsync(new(ManagerKind.Winget, id, "VS", "1"), false, default);
        Assert.Null(note);
        Assert.Equal(["update", "--installPath", @"C:\VS\Insiders", "--passive", "--norestart", "--wait"], plan!.Arguments);
        Assert.Equal(["-products", "*", "-prerelease", "-format", "json", "-utf8"], runner.Commands.Single().Arguments);
    }

    private static string TwoCommunities(string a, string b)
    {
        string One(string path) => """{"productId":"Microsoft.VisualStudio.Product.Community","installationPath":"PATH","displayName":"Visual Studio Community 2026","isPrerelease":false,"catalog":{"productLineVersion":"2026"}}""".Replace("PATH", path.Replace("\\", "\\\\"));
        return $"[{One(a)},{One(b)}]";
    }

    [Fact]
    public async Task SeveralMatchingInstallationsAreToldApartByTheFolderTheEntryNames()
    {
        var runner = VsRunner(); runner.Other = c => c.FileName.EndsWith("vswhere.exe") ? new(0, TwoCommunities(@"C:\VS\A", @"C:\VS\B"), "") : null;
        var (plan, _) = await Native(runner).PlanAsync(new(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "VS", "1", InstallLocation: @"C:\VS\B\"), false, default);
        Assert.Equal(@"C:\VS\B", plan!.Arguments[2]);
        // Without a folder to go by, or with one that matches neither, nothing is guessed and WinGet is used.
        var (none, note) = await Native(runner).PlanAsync(new(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "VS", "1"), false, default);
        Assert.Null(none);
        Assert.Contains("More than one", note);
        Assert.Null((await Native(runner).PlanAsync(new(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "VS", "1", InstallLocation: @"C:\VS\C"), false, default)).Plan);
    }

    [Fact]
    public async Task AnAnswerFromVswhereThatIsNotAListSaysNothingAboutWhatIsInstalledSoWinGetIsUsed()
    {
        var runner = VsRunner(); runner.Other = c => c.FileName.EndsWith("vswhere.exe") ? new(0, "", "") : null;
        var (plan, note) = await Native(runner).PlanAsync(new(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "VS", "1"), false, default);
        Assert.Null(plan);
        Assert.Contains("WinGet", note);
    }

    [Fact]
    public async Task AVisualStudioEntryTheInstallerHasNoInstallationForIsRefusedWithoutWinGetOrAnInteractiveRetry()
    {
        var runner = VsRunner(); runner.Other = c => c.FileName.EndsWith("vswhere.exe") ? new(0, "[]", "") : c.FileName.EndsWith("setup.exe") ? new(1, "setup must not run", "") : null;
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "Visual Studio Community 2026", "18.13.0", "18.13.1", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag(), Native(runner))).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Empty(runner.Upgrades);
        Assert.DoesNotContain(runner.Commands, x => x.FileName.EndsWith("setup.exe"));
        Assert.DoesNotContain(runner.Commands, x => x.FileName == "winget.exe" && x.Arguments.Count > 0 && x.Arguments[0] is "install" or "upgrade");
        Assert.Contains("no matching installation", result.Detail);
        Assert.Contains("Repair or Uninstall", result.Detail);
        Assert.DoesNotContain("What TidyWindow tried:\n• Ran", result.Detail);
    }

    [Fact]
    public async Task VisualStudioFallsBackToWinGetWhenItsInstallerIsMissingOrNotInAProtectedFolder()
    {
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "VS", "1");
        var (none, missing) = await Native(VsRunner(), exists: path => !path.EndsWith("vswhere.exe")).PlanAsync(app, false, default);
        Assert.Null(none);
        Assert.Contains("Visual Studio Installer", missing);
        var checkedPaths = new List<string>();
        var (refused, why) = await Native(VsRunner(), problem: path => { checkedPaths.Add(path); return path.EndsWith("setup.exe") ? "anyone can change this folder." : null; }).PlanAsync(app, false, default);
        Assert.Null(refused);
        Assert.Contains("anyone can change this folder", why);
        Assert.Contains(Setup, checkedPaths);
        // Two Visual Studio installs that match are not guessed between.
        var twin = VsRunner(); twin.Other = c => c.FileName.EndsWith("vswhere.exe") ? new(0, VsWhere.Replace("Enterprise", "Community"), "") : null;
        Assert.Null((await Native(twin).PlanAsync(app, false, default)).Plan);
    }

    [Fact]
    public async Task OfficeAndTheChromiumBrowsersUseTheirOwnUpdaterFromTheirProtectedFolder()
    {
        var native = Native(new Winget((_, _) => new(0, "", "")));
        var (office, _) = await native.PlanAsync(new(ManagerKind.Winget, "Microsoft.Office", "Microsoft 365", "1"), false, default);
        Assert.Equal(@"C:\Program Files\Common Files\Microsoft Shared\ClickToRun\OfficeC2RClient.exe", office!.FileName);
        Assert.Equal(["/update", "user", "displaylevel=false", "forceappshutdown=false"], office.Arguments);
        Assert.Contains("displaylevel=true", (await native.PlanAsync(new(ManagerKind.Winget, "Microsoft.Office", "Microsoft 365", "1"), true, default)).Plan!.Arguments);
        Assert.False(office.Elevate);

        foreach (var (id, file) in new[] { ("Microsoft.Edge", @"\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe"), ("Google.Chrome", @"\Google\Update\GoogleUpdate.exe"), ("Brave.Brave", @"\BraveSoftware\Update\BraveUpdate.exe") })
        {
            var (plan, _) = await native.PlanAsync(new(ManagerKind.Winget, id, id, "1"), false, default);
            Assert.Equal(X86 + file, plan!.FileName);
            Assert.Equal(["/ua", "/installsource", "scheduler"], plan.Arguments);
            Assert.True(plan.Background);
        }
        // Firefox's own background task is run, but a nightly build (no installer of the same kind, no feed) is not.
        Assert.Equal(["--backgroundtask", "backgroundupdate"], (await native.PlanAsync(new(ManagerKind.Winget, "Mozilla.Firefox", "Firefox", "1"), false, default)).Plan!.Arguments);
        Assert.Null((await native.PlanAsync(new(ManagerKind.Winget, "Mozilla.Firefox.Nightly", "Firefox Nightly", "1"), false, default)).Plan);
        Assert.Null((await native.PlanAsync(new(ManagerKind.Winget, @"ARP\Machine\X64\Edge", "Edge", "1"), false, default)).Plan);
        Assert.Null((await native.PlanAsync(new(ManagerKind.Chocolatey, "Microsoft.Edge", "Edge", "1"), false, default)).Plan);
    }

    [Fact]
    public async Task AnUpdaterInAFolderAnyProgramCouldChangeIsNeverRunByTidyWindow()
    {
        // The real rule (ElevatedProgram), not a stand-in: a program under the temporary folder is refused.
        var updater = Path.Combine(folder, @"Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(updater)!);
        File.WriteAllText(updater, "x");
        var native = new NativeUpdate(new Winget((_, _) => new(0, "", "")), new Host()) { ProgramFilesX86 = folder };
        var (plan, note) = await native.PlanAsync(new(ManagerKind.Winget, "Microsoft.Edge", "Edge", "1"), false, default);
        Assert.Null(plan);
        Assert.Contains("TidyWindow did not run", note);
        Assert.Contains("WinGet instead", note);
        Assert.False(ElevatedProgram.IsProtectedLocation(updater));
    }

    [Fact]
    public async Task VisualStudioIsUpdatedByItsInstallerAndWinGetIsNotUsed()
    {
        var runner = VsRunner();
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "Visual Studio Community 2026", "18.0.0", "18.1.0", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag(), Native(runner))).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Empty(runner.Upgrades);
        var setup = runner.Commands.Single(x => x.FileName == Setup);
        Assert.True(setup.Elevate);
        Assert.Contains("--installPath", setup.Arguments);
        Assert.Contains("Ran the Visual Studio Installer", result.Detail);
    }

    [Fact]
    public async Task VisualStudioFallsBackToWinGetWhenThereIsNoInstallerAndSaysWhy()
    {
        Winget? runner = null;
        runner = new Winget((_, _) => runner!.Done("18.1.0")) { Id = "Microsoft.VisualStudio.Community", Name = "Visual Studio Community 2026", Version = "18.0.0" };
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "Visual Studio Community 2026", "18.0.0", "18.1.0", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag(), Native(runner, exists: _ => false))).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Single(runner.Upgrades);
        Assert.Contains("was not found, so TidyWindow used WinGet", result.Detail);
    }

    [Fact]
    public async Task AFailedNativeUpdaterIsReportedWithItsOwnCodeAndWinGetIsNotTriedBehindIt()
    {
        var runner = VsRunner(); runner.Other = c => c.FileName.EndsWith("vswhere.exe") ? new(0, VsWhere, "") : c.FileName.EndsWith("setup.exe") ? new(5007, "", "") : null;
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "Visual Studio Community 2026", "18.0.0", "18.1.0", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag(), Native(runner))).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Empty(runner.Upgrades);
        Assert.Contains("5007", result.Detail);
    }

    [Fact]
    public async Task ABrowserUpdaterThatReturnsAtOnceIsReportedHonestlyNotAsAFailure()
    {
        var runner = new Winget((_, _) => new(1, "winget must not be used", "")) { Id = "Microsoft.Edge", Name = "Microsoft Edge", Version = "140.0" };
        runner.Other = c => c.FileName.EndsWith("MicrosoftEdgeUpdate.exe") ? new(0, "", "") : null;
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.Edge", "Microsoft Edge", "140.0", "141.0", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag(), Native(runner))).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("still working", result.Message);
        Assert.Empty(runner.Upgrades);
    }

    [Theory]
    [InlineData("Mozilla.Firefox", "Mozilla Firefox", "firefox.exe")]
    [InlineData("Mozilla.Thunderbird", "Mozilla Thunderbird", "thunderbird.exe")]
    public async Task AMozillaBackgroundTaskThatExitsCleanlyWithoutANewVersionYetIsUnverifiedNotAFailure(string id, string name, string exe)
    {
        var runner = new Winget((_, _) => new(1, "winget must not be used", "")) { Id = id, Name = name, Version = "140.0" };
        runner.Other = c => c.FileName.EndsWith(exe) ? new(0, "", "") : null;
        var app = new ManagedPackage(ManagerKind.Winget, id, name, "140.0", "141.0", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag(), Native(runner))).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("still working", result.Message);
        Assert.Contains(runner.Commands, x => x.FileName.EndsWith(exe) && x.Arguments.SequenceEqual(["--backgroundtask", "backgroundupdate"]));
        Assert.Empty(runner.Upgrades);
    }

    /// <summary>A VS Code updater whose service cannot be used: its plan has no program to run, and its in-process way answers nothing.</summary>
    private sealed class UnusableCode(ICommandRunner runner, IUninstallHost host) : VsCodeUpdater(runner, host)
    {
        public int Asked;
        public override (NativeUpdatePlan? Plan, string? Note) Plan(ManagedPackage app, bool interactive) =>
            (new NativeUpdatePlan("Visual Studio Code’s official update service", "", [], false, Background: false)
            {
                InProcessMethod = "its official update service",
                InProcess = (_, _) => { Asked++; return Task.FromResult<CommandResult?>(null); }
            }, null);
    }

    [Fact]
    public async Task AnInProcessOnlyUpdaterThatCannotBeUsedFallsThroughToWinGetWithoutRunningAnEmptyProgram()
    {
        Winget? runner = null;
        runner = new Winget((_, _) => runner!.Done("2.0.0")) { Id = "Microsoft.VisualStudioCode", Name = "Visual Studio Code", Version = "1.0.0" };
        var host = new Host();
        var code = new UnusableCode(runner, host);
        var native = new NativeUpdate(runner, host) { VsCode = code, FileExists = _ => true, FolderExists = _ => true, ProtectedProblem = _ => null };
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.VisualStudioCode", "Visual Studio Code", "1.0.0", "2.0.0", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), host, runner, new Diag(), native)).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(1, code.Asked);
        Assert.Single(runner.Upgrades);
        Assert.DoesNotContain(runner.Commands, x => string.IsNullOrEmpty(x.FileName));
        Assert.Contains("has no program to run", result.Detail);
    }

    /// <summary>An updater of its own that answers, in process, that nothing is offered to this PC (a staged rollout that has not reached it).</summary>
    private sealed class NothingOffered(ICommandRunner runner, IUninstallHost host) : VsCodeUpdater(runner, host)
    {
        public override (NativeUpdatePlan? Plan, string? Note) Plan(ManagedPackage app, bool interactive) =>
            (new NativeUpdatePlan("Visual Studio Code’s official update service", "", [], false, Background: true)
            {
                InProcessMethod = "its official update service",
                InProcess = (_, _) => Task.FromResult<CommandResult?>(new CommandResult(0, "The updater reports that no update is available for this PC and release channel yet.", "") { NoUpdateOffered = true })
            }, null);
    }

    [Theory]
    [InlineData("2.0.0", ActionOutcome.Unverified, "Visual Studio Code: no update offered for this PC yet")]
    [InlineData(null, ActionOutcome.Completed, "Visual Studio Code is up to date")]
    public async Task AnUpdaterThatSaysNothingIsOfferedHerePassesThatOnWithoutWaitingForAVersionChange(string? advertised, ActionOutcome outcome, string message)
    {
        var runner = new Winget((_, _) => new(1, "winget must not be used", "")) { Id = "Microsoft.VisualStudioCode", Name = "Visual Studio Code", Version = "1.0.0" };
        var host = new Host();
        var native = new NativeUpdate(runner, host) { VsCode = new NothingOffered(runner, host), FileExists = _ => true, FolderExists = _ => true, ProtectedProblem = _ => null };
        var skippedPath = Path.Combine(folder, "nothing-offered.json");
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.VisualStudioCode", "Visual Studio Code", "1.0.0", advertised, Source: "winget");
        var service = Service(runner, Recovery(Pc(), host, runner, new Diag(), native), new SkippedUpdates(skippedPath));
        var result = await service.RunAsync(Ready(), app, PackageAction.Update);

        Assert.Equal((outcome, message), (result.Outcome, result.Message));
        // The list is read once, before the update: nothing is read again to wait for a version that cannot change.
        Assert.Single(runner.Commands, x => x.Arguments.Count > 0 && x.Arguments[0] == "list");
        Assert.DoesNotContain("Follow any installer window", result.Detail);
        Assert.Null(result.UpdatedPackage);
        Assert.Empty(runner.Upgrades);
        // Not an update that was refused: nothing is hidden from the list.
        Assert.False(File.Exists(skippedPath));
    }

    /// <summary>An updater whose own service has only an older version than WinGet; it keeps the version it was told is offered.</summary>
    private sealed class BehindWinget(ICommandRunner runner, IUninstallHost host) : VsCodeUpdater(runner, host)
    {
        public string? Offered;
        public override (NativeUpdatePlan? Plan, string? Note) Plan(ManagedPackage app, bool interactive)
        {
            Offered = app.AvailableVersion;
            return (new NativeUpdatePlan("Cursor’s official update service", "", [], false, Background: false)
            {
                InProcess = (_, _) => Task.FromResult<CommandResult?>(new CommandResult(0, "The service is behind WinGet.", "") { LeaveToWinget = true })
            }, null);
        }
    }

    [Fact]
    public async Task AnUpdaterWhoseServiceIsBehindWinGetIsFollowedByWinGetAndSaysWhy()
    {
        Winget? runner = null;
        runner = new Winget((_, _) => runner!.Done("3.36.16")) { Id = "Anysphere.Cursor", Name = "Cursor (User)", Version = "3.36.4" };
        var host = new Host();
        var behind = new BehindWinget(runner, host);
        var native = new NativeUpdate(runner, host) { VsCode = behind, FileExists = _ => true, FolderExists = _ => true, ProtectedProblem = _ => null };
        var app = new ManagedPackage(ManagerKind.Winget, "Anysphere.Cursor", "Cursor (User)", "3.36.4", "3.36.16", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), host, runner, new Diag(), native)).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal("3.36.16", behind.Offered);
        Assert.Single(runner.Upgrades);
        Assert.Contains("The service is behind WinGet.", result.Detail);
        Assert.DoesNotContain("has no program to run", result.Detail);
    }

    [Fact]
    public async Task AnAppWithANativeUpdaterIsNotHiddenBecauseWinGetOnceRejectedItsUpdate()
    {
        var skipped = new SkippedUpdates(Path.Combine(folder, "edge.json"));
        var edge = new ManagedPackage(ManagerKind.Winget, "Microsoft.Edge", "Microsoft Edge", "140.0", Source: "winget");
        skipped.Skip(edge, "141.0");
        const string updates = "Name           Id              Version Available Source\n------------------------------------------------------\nMicrosoft Edge Microsoft.Edge  140.0   141.0     winget\n1 upgrades available.\n";
        var runner = new Winget((_, _) => new(0, "", "")) { Id = "Microsoft.Edge", Name = "Microsoft Edge", Version = "140.0" };
        runner.Other = c => c.Arguments.Contains("--include-unknown") ? new(0, updates, "") : null;
        var without = await Service(runner, Recovery(Pc(), new Host(), runner, native: Native(runner)), skipped).ReadAsync(Ready());
        Assert.Equal("141.0", Assert.Single(without.Packages).AvailableVersion);
        var legacy = await Service(runner, null, skipped).ReadAsync(Ready());
        Assert.Null(Assert.Single(legacy.Packages).AvailableVersion);
    }

    // ---- Pre-release builds are not offered a downgrade ----

    [Theory]
    [InlineData("0.1.14-nightly.20261205.5748", "0.1.14", true)]
    [InlineData("0.1.14-nightly.20261205.5748", "0.1.13", true)]
    [InlineData("1.2.3-beta.4", "1.2.3", true)]
    [InlineData("2.0.0-rc1", "1.9.9", true)]
    [InlineData("1.0-alpha", "1.0.0", true)]
    [InlineData("3.1.0-preview", "3.1.0", true)]
    [InlineData("3.1.0-canary.7", "3.1.0", true)]
    [InlineData("3.1.0-dev", "3.0.9", true)]
    [InlineData("3.1.0-insiders", "3.1.0", true)]
    [InlineData("0.1.14-nightly.20261205.5748", "0.1.15", false)]  // a real newer release is still offered
    [InlineData("0.1.13", "0.1.14", false)]                        // a stable build is updated as usual
    [InlineData("0.1.14", "0.1.14", false)]
    [InlineData("0.1.14-nightly.1", "0.1.15-nightly.2", false)]    // a newer pre-release is not a downgrade
    [InlineData("1.2.3+build5", "1.2.3", false)]                   // build metadata is not a pre-release tag
    [InlineData("Unknown", "1.0", false)]
    [InlineData("", "1.0", false)]
    public void AStableReleaseIsNeverOfferedForAPreReleaseOfTheSameOrANewerNumber(string installed, string available, bool downgrade) =>
        Assert.Equal(downgrade, PreReleaseGuard.WouldDowngrade(installed, available));

    [Fact]
    public async Task ANightlyBuildIsNotOfferedTheStableReleaseAsAnUpdate()
    {
        const string updates = "Name    Id               Version                       Available Source\n--------------------------------------------------------------------\nT3 Code T3Tools.T3Code   0.1.14-nightly.20261205.5748  0.1.14    winget\n1 upgrades available.\n";
        var runner = new Winget((_, _) => new(0, "", "")) { Id = "T3Tools.T3Code", Name = "T3 Code", Version = "0.1.14-nightly.20261205.5748" };
        runner.Other = c => c.Arguments.Contains("--include-unknown") ? new(0, updates, "") : null;
        var app = Assert.Single((await Service(runner, null).ReadAsync(Ready())).Packages);
        Assert.Null(app.AvailableVersion);
        Assert.Contains("pre-release", app.Note);
        Assert.Equal(PackageNoteKind.PreRelease, app.NoteKind);
        Assert.DoesNotContain("--ignore", app.Note);

        runner.Version = "0.1.13";
        var stable = Assert.Single((await Service(runner, null).ReadAsync(Ready())).Packages);
        Assert.Equal("0.1.14", stable.AvailableVersion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVisualStudioEntryLeftOverFromARemovedInstallationIsNotOfferedTheUpdateWinGetListsForIt(bool leftover)
    {
        const string updates = "Name                         Id                              Version  Available Source\n------------------------------------------------------------------------------------\nVisual Studio Community 2026 Microsoft.VisualStudio.Community 18.13.0  18.13.1   winget\n1 upgrades available.\n";
        var runner = new Winget((_, _) => new(0, "", "")) { Id = "Microsoft.VisualStudio.Community", Name = "Visual Studio Community 2026", Version = "18.13.0" };
        runner.Other = c => c.Arguments.Contains("--include-unknown") ? new(0, updates, "") : null;
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), new SkippedUpdates(Path.Combine(folder, "skipped.json"))) { VerifyDelays = [], LateVerifyDelays = [], IsVisualStudioLeftover = _ => leftover };

        var app = Assert.Single((await service.ReadAsync(Ready())).Packages);

        Assert.Equal(!leftover, app.AvailableVersion == "18.13.1");
        Assert.Equal(!leftover, app.CanQueueUpdate);
        if (!leftover) return;
        Assert.Equal(PackageNoteKind.Attention, app.NoteKind);
        Assert.Contains("left over from a removed installation", app.Note);
        Assert.Contains("Repair or Uninstall", app.Note);
    }

    // ---- A vendor's installer run directly when WinGet's catalog is behind (SignedInstallerUpdate) ----

    private const string AidaUrl = "https://download.aida64.com/aida64extreme850.exe";
    private const string Declined = "Administrator permission was declined. Nothing was started.";

    private sealed record SignedOptions
    {
        public string Type { get; init; } = "inno";
        public string Url { get; init; } = AidaUrl;
        public (InstallerSignature, string) Installed { get; init; } = (InstallerSignature.Valid, "FinalWire Kft.");
        public (InstallerSignature, string) Downloaded { get; init; } = (InstallerSignature.Valid, "FinalWire Kft.");
        public string Details { get; init; } = "AIDA64 Extreme FinalWire Ltd. AIDA64 Setup";
        public string Publisher { get; init; } = "FinalWire Ltd.";
        public bool Admin { get; init; }
        public Func<HttpRequestMessage, HttpResponseMessage>? Respond { get; init; }
        public Func<CommandSpec, CommandResult>? Install { get; init; }
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Signed
    {
        public required Winget Runner { get; init; }
        public required UpdateRecovery Recovery { get; init; }
        public required FakeHttp Http { get; init; }
        public required string TempRoot { get; init; }
        public List<CommandSpec> Installs { get; } = [];
        public string? Run;
        public bool HeldDuringVerify, HeldDuringRun, DetailsRead;
        public bool TempClean => !Directory.Exists(TempRoot) || Directory.GetFileSystemEntries(TempRoot).Length == 0;
    }

    /// <summary>True when nothing can write to, rename or delete the file: the hold the installer is checked and run under.</summary>
    private static bool Held(string path)
    {
        try { using var _ = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); return false; } catch (IOException) { }
        try { File.Delete(path); return false; } catch (IOException) { }
        try { File.Move(path, path + ".moved"); return false; } catch (IOException) { }
        return File.Exists(path);
    }

    private Signed Arrange(SignedOptions o)
    {
        var install = Path.Combine(folder, "AIDA64 Extreme");
        Directory.CreateDirectory(install);
        File.WriteAllBytes(Path.Combine(install, "aida64.exe"), [1]);
        File.WriteAllBytes(Path.Combine(install, "unins000.exe"), [1]);
        const string key = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AIDA64 Extreme_is1";
        var pc = new FakePc { Folders = { install }, Programs = [new UninstallEntry(key, "AIDA64 Extreme", "1.0.0.0", o.Publisher, "", "", install, Path.Combine(install, "aida64.exe"), false, false, false, false)] };
        var http = new FakeHttp(o.Respond ?? (_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) }));
        var state = (Signed?)null;
        Winget? runner = null;
        runner = new Winget((_, _) => new(unchecked((int)0x8A150011), "Installer hash does not match", "")) { Id = Aida.Id, Name = Aida.Name };
        runner.Other = c =>
        {
            if (c.FileName == "winget.exe")
                return c.Arguments.Count > 0 && c.Arguments[0] == "show"
                    ? new CommandResult(0, $"Found AIDA64 Extreme [FinalWire.AIDA64.Extreme]\nVersion: 8.50.8100\nInstaller:\n  Installer Type: {o.Type}\n  Installer Locale: en-US\n  Installer Url: {o.Url}\n  Installer SHA256: ABCD\n", "")
                    : null;
            state!.Installs.Add(c);
            state.Run = c.ShellExecute ? c.FileName : c.Arguments[1];
            state.HeldDuringRun = Held(state.Run);
            return (o.Install ?? (_ => runner!.Done()))(c);
        };
        var host = new Host { IsAdministrator = o.Admin };
        (InstallerSignature, string) Verify(string path)
        {
            if (Path.GetFileName(path) == "aida64.exe") return o.Installed;
            state!.HeldDuringVerify = Held(path);
            return o.Downloaded;
        }
        var update = new SignedInstallerUpdate(pc, host, runner, new Locator())
        {
            TempRoot = Path.Combine(folder, "downloads"), Handler = () => http, Verify = Verify,
            Details = _ => { state!.DetailsRead = true; return o.Details; }
        };
        var recovery = new UpdateRecovery(pc, host, runner, new Diag(), null, update) { Delay = (_, _) => Task.CompletedTask, PackageFolder = _ => null };
        return state = new Signed { Runner = runner, Recovery = recovery, Http = http, TempRoot = update.TempRoot };
    }

    private async Task<(Signed State, PackageActionResult Result)> UpdateAsync(SignedOptions o)
    {
        var state = Arrange(o);
        var result = await Service(state.Runner, state.Recovery).RunAsync(Ready(), Aida, PackageAction.Update);
        return (state, result);
    }

    private async Task<Signed> RefusedAsync(SignedOptions o, string reason)
    {
        var (state, result) = await UpdateAsync(o);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Empty(state.Installs);
        Assert.Equal(2, state.Runner.Upgrades.Count());
        Assert.DoesNotContain(state.Runner.Commands, x => x.Arguments.Contains("--ignore-security-hash"));
        Assert.Contains("Did not run the downloaded installer directly", result.Detail);
        Assert.Contains(reason, result.Detail);
        Assert.Contains("does not turn off WinGet’s checksum check", result.Detail);
        Assert.True(state.TempClean);
        return state;
    }

    [Fact]
    public async Task AChangedInstallerSignedByTheInstalledAppsPublisherIsRunDirectlyWhileHeldAndThenCleanedUp()
    {
        var (state, result) = await UpdateAsync(new());
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        // WinGet is asked twice (the refresh retry and the original), never a third time, and never with the hash check off.
        Assert.Equal(2, state.Runner.Upgrades.Count());
        Assert.DoesNotContain(state.Runner.Commands, x => x.Arguments.Contains("--ignore-security-hash"));
        Assert.Equal([new Uri(AidaUrl)], state.Http.Requests);
        var install = Assert.Single(state.Installs);
        Assert.EndsWith("aida64extreme850.exe", install.FileName);
        Assert.True(install.ShellExecute);
        Assert.False(install.Elevate);
        Assert.Equal(["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"], install.Arguments);
        Assert.True(state.HeldDuringVerify);
        Assert.True(state.HeldDuringRun);
        Assert.True(state.DetailsRead);
        Assert.False(File.Exists(state.Run));
        Assert.True(state.TempClean);
        Assert.Contains("Downloaded the installer directly, verified its FinalWire Kft. signature matches the installed app, and ran it (Inno Setup)", result.Detail);
    }

    [Fact]
    public async Task ARedirectThatStaysOnHttpsIsFollowed()
    {
        var (state, result) = await UpdateAsync(new()
        {
            Respond = request => request.RequestUri!.Host == "download.aida64.com"
                ? new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://cdn.example.com/aida64extreme850.exe") } }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }
        });
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(2, state.Http.Requests.Count);
    }

    [Theory]
    [InlineData("nullsoft", "/S")]
    [InlineData("nsis", "/S")]
    [InlineData("burn", "/quiet /norestart")]
    [InlineData("wix", "/quiet /norestart")]
    public async Task EachKnownInstallerKindIsRunWithItsOwnSilentSwitchesAndNothingElse(string type, string switches)
    {
        var (state, result) = await UpdateAsync(new() { Type = type });
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var install = Assert.Single(state.Installs);
        Assert.True(install.ShellExecute);
        Assert.Equal(switches.Split(' '), install.Arguments);
    }

    [Fact]
    public async Task AnInstallerThatIsNotServedOverHttpsIsNeverDownloaded()
    {
        var state = await RefusedAsync(new() { Url = "http://download.aida64.com/aida64extreme850.exe" }, "not HTTPS");
        Assert.Empty(state.Http.Requests);
    }

    [Fact]
    public async Task ARedirectToHttpStopsTheDownload()
    {
        var state = await RefusedAsync(new() { Respond = _ => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://evil.example.com/aida64extreme850.exe") } } }, "not HTTPS");
        Assert.Single(state.Http.Requests);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "is not signed")]
    [InlineData(InstallerSignature.Revoked, "revoked")]
    [InlineData(InstallerSignature.Invalid, "does not accept")]
    [InlineData(InstallerSignature.Unchecked, "could not be checked for revocation")]
    public async Task ADownloadWhoseSignatureWindowsDoesNotFullyVouchForIsNeverRun(InstallerSignature signature, string reason) =>
        await RefusedAsync(new() { Downloaded = (signature, "") }, reason);

    [Fact]
    public async Task ADownloadSignedBySomeoneElseThanTheInstalledAppIsNeverRun() =>
        await RefusedAsync(new() { Downloaded = (InstallerSignature.Valid, "Other Corp") }, "signed by Other Corp, but the installed AIDA64 Extreme is signed by FinalWire Kft.");

    [Fact]
    public async Task ADownloadNotSignedByThePublisherTheAppsRecordNamesIsNeverRun() =>
        await RefusedAsync(new() { Publisher = "Other Corp" }, "not by Other Corp, which the installed app’s record names as its publisher");

    [Fact]
    public async Task AnInstalledAppThatIsNotSignedGivesNothingToCompareWithAndNothingIsDownloaded()
    {
        var state = await RefusedAsync(new() { Installed = (InstallerSignature.Unsigned, "") }, "no verified publisher to compare the download with");
        Assert.Empty(state.Http.Requests);
    }

    [Fact]
    public async Task AnInstallerThatDoesNotNameTheAppIsNeverRunEvenWhenTheSameCompanySignedIt() =>
        await RefusedAsync(new() { Details = "Some Other Product FinalWire Setup" }, "do not name AIDA64 Extreme");

    [Fact]
    public async Task AnInstallerKindWithNoKnownSilentSwitchesIsNeverGuessedAt()
    {
        var state = await RefusedAsync(new() { Type = "exe" }, "has no silent switches TidyWindow knows for certain");
        Assert.Empty(state.Http.Requests);
    }

    [Fact]
    public async Task APermissionPromptThatIsDeclinedEndsTheUpdateWithoutAskingAgain()
    {
        var (state, result) = await UpdateAsync(new() { Install = _ => new(-1, "", Declined) });
        Assert.NotEqual(ActionOutcome.Completed, result.Outcome);
        Assert.Single(state.Installs);
        Assert.Equal(2, state.Runner.Upgrades.Count());
        Assert.DoesNotContain(state.Runner.Commands, x => x.Arguments.Contains("--ignore-security-hash"));
        Assert.Contains("Did not run the downloaded installer directly: Administrator permission was declined", result.Detail);
        Assert.True(state.TempClean);
    }

    [Fact]
    public async Task AWindowsInstallerPackageIsCheckedBySignatureAloneAndRunThroughMsiexec()
    {
        var (state, result) = await UpdateAsync(new() { Type = "msi", Url = "https://download.aida64.com/aida64extreme850.msi", Details = "" });
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.False(state.DetailsRead);
        var install = Assert.Single(state.Installs);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), install.FileName);
        Assert.Equal(["/i", state.Run!, "/qn", "/norestart", "REBOOT=ReallySuppress"], install.Arguments);
        Assert.EndsWith(".msi", state.Run);
        Assert.False(install.ShellExecute);
        // An app installed for the whole PC is updated with administrator rights when TidyWindow has none; the package is held while it runs.
        Assert.True(install.Elevate);
        Assert.True(state.HeldDuringVerify);
        Assert.True(state.HeldDuringRun);
        Assert.True(state.TempClean);
        Assert.Contains("Windows Installer package", result.Detail);
    }

    [Fact]
    public void AFileHeldWithReadSharingCanStillHaveItsSignatureAndVersionDetailsRead()
    {
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(folder, "held.dll");
        File.Copy(typeof(UpdateRecoveryTests).Assembly.Location, copy);
        var before = InstallerTrust.Verify(copy);
        var product = System.Diagnostics.FileVersionInfo.GetVersionInfo(copy).ProductName;
        Assert.False(string.IsNullOrEmpty(product));
        using var hold = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.True(Held(copy));
        Assert.Equal(before, InstallerTrust.Verify(copy));
        Assert.Equal(product, System.Diagnostics.FileVersionInfo.GetVersionInfo(copy).ProductName);
    }

    [Fact]
    public async Task AWindowsInstallerPackageIsNotElevatedWhenTidyWindowAlreadyHasAdministratorRights()
    {
        var (state, _) = await UpdateAsync(new() { Type = "msi", Url = "https://download.aida64.com/aida64extreme850.msi", Admin = true });
        Assert.False(Assert.Single(state.Installs).Elevate);
    }

    // ---- the audit of real logs: a declined permission prompt, a disabled updater service, Edge as a Store package ----

    [Fact]
    public void ADeclinedPermissionPromptAndAnUpdateWinGetDoesNotHaveAreExplained()
    {
        Assert.Contains("declined", InstallFailure.Explain(new(unchecked((int)0x800704C7), "", ""))!);
        Assert.Contains("No applicable update is available from WinGet right now. The app may already be up to date, or the newer version is not in WinGet yet.", InstallFailure.Explain(new(unchecked((int)0x8A15002B), "", ""))!);
        // The code can also arrive from the installer WinGet ran.
        Assert.Contains("the administrator prompt was declined or the operation was cancelled", InstallFailure.Explain(Fail("Starting package install...\nInstaller failed with exit code: 0x800704c7"))!);
    }

    [Theory]
    [InlineData(unchecked((int)0x800704C7), "")]
    [InlineData(unchecked((int)0x8A150006), "Starting package install...\nInstaller failed with exit code: 0x800704c7")]
    public async Task AUpdateTheNewPermissionPromptWasCancelledForIsNeverRetriedAndNeverAsksAgain(int exit, string output)
    {
        var runner = new Winget((_, _) => new(exit, output, ""));
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag())).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        // One run: no administrator variant, no interactive one, nothing else.
        Assert.Single(runner.Upgrades);
        Assert.DoesNotContain(runner.Upgrades, x => x.Elevate);
    }

    private static ManagedPackage StoreEdgePackage() =>
        new ManagedPackage(ManagerKind.Winget, @"MSIX\Microsoft.MicrosoftEdge.Stable_153.0.4234.48_neutral__8wekyb3d8bbwe", "Microsoft Edge", "153.0.4234.48", "154.0.1.1", Source: "winget") with { CatalogId = "Microsoft.Edge" };

    [Fact]
    public async Task EdgeListedAsAStorePackageIsPlannedForItsOwnUpdaterLikeEveryOtherEdgeButNoOtherStoreApp()
    {
        var native = Native(new Winget((_, _) => new(0, "", "")));
        var edge = StoreEdgePackage();
        Assert.Equal(AppOrigin.StoreApp, edge.Origin);
        var (plan, note) = await native.PlanAsync(edge, false, default);
        Assert.Null(note);
        Assert.Equal(X86 + @"\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe", plan!.FileName);
        Assert.True(plan.Background);
        // Any other Store app is the Store's to update.
        var chrome = new ManagedPackage(ManagerKind.Winget, @"MSIX\Google.Chrome_158.0.1.1_neutral__abc", "Google Chrome", "158.0.1.1") with { CatalogId = "Google.Chrome" };
        Assert.Null((await native.PlanAsync(chrome, false, default)).Plan);
    }

    [Fact]
    public async Task ABrowserWhoseUpdaterServiceIsDisabledIsNotReportedAsStillWorkingAndTheReasonStaysWhenWinGetHasNothing()
    {
        var runner = new Winget((_, _) => new(unchecked((int)0x8A15002B), "No available upgrade found.", "")) { Id = "Google.Chrome", Name = "Google Chrome", Version = "158.0.1.1" };
        // What GoogleUpdater's --wake printed in the real log: the service cannot be started, yet the program ends with 0.
        runner.Other = c => c.FileName.EndsWith("GoogleUpdate.exe") ? new(0, "::CoCreateInstance failed: {C9C1DF28-5E4D-4A6E-9B9D-6C0A7E0A5A11}: 80070422\nAccess is denied (0x5) updater_history.jsonl", "") : null;
        var app = new ManagedPackage(ManagerKind.Winget, "Google.Chrome", "Google Chrome", "158.0.1.1", "159.0.1.1", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag(), Native(runner))).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.DoesNotContain("still working", result.Message);
        Assert.NotEmpty(runner.Upgrades);
        Assert.Contains("update service is disabled (0x80070422)", result.Detail);
        Assert.Contains("Windows Services", result.Detail);
        Assert.Contains("No applicable update is available from WinGet right now", result.Detail);
    }

    // ---- A network hiccup ----

    private const string NoDns = "InternetOpenUrl() failed. 0x80072ee7 : The server name or address could not be resolved";
    private static readonly ManagedPackage Lazygit = new(ManagerKind.Winget, "JesseDuffield.lazygit", "lazygit", "0.50.0", "0.51.0", Source: "winget");

    [Fact]
    public async Task ANameThatWouldNotResolveIsRetriedOnceAfterTheDelayAndThenWorks()
    {
        Winget? runner = null;
        runner = new Winget((_, attempt) => attempt == 1 ? new(-2147012889, NoDns, "") : runner!.Done()) { Id = Lazygit.Id, Name = Lazygit.Name, Version = "0.50.0" };
        var delays = new List<TimeSpan>();
        var recovery = new UpdateRecovery(Pc(), new Host(), runner, new Diag()) { Delay = (time, _) => { delays.Add(time); return Task.CompletedTask; }, NetworkRetryDelay = TimeSpan.FromSeconds(7) };

        var result = await Service(runner, recovery).RunAsync(Ready(), Lazygit, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(2, runner.Upgrades.Count());
        Assert.Equal([TimeSpan.FromSeconds(7)], delays);
        Assert.Contains("network problem", result.Detail);
        Assert.Contains("waited 7 seconds", result.Detail);
    }

    [Fact]
    public async Task ANetworkErrorThatPersistsIsRetriedOnlyOnceAndSaysWhatItWas()
    {
        var runner = new Winget((_, _) => new(-2147012889, NoDns, "")) { Id = Lazygit.Id, Name = Lazygit.Name, Version = "0.50.0" };
        var recovery = new UpdateRecovery(Pc(), new Host(), runner, new Diag()) { Delay = (_, _) => Task.CompletedTask, NetworkRetryDelay = TimeSpan.Zero };

        var result = await Service(runner, recovery).RunAsync(Ready(), Lazygit, PackageAction.Update);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Equal(2, runner.Upgrades.Count());
        Assert.Contains("(DNS)", result.Detail);
    }

    [Theory]
    [InlineData(0x80072EE2u)]
    [InlineData(0x80072EFDu)]
    [InlineData(0x801901F7u)]
    public async Task OtherConnectionAndServerErrorsGetTheSameSingleRetry(uint code)
    {
        Winget? runner = null;
        runner = new Winget((_, attempt) => attempt == 1 ? new(unchecked((int)code), "", "") : runner!.Done());
        var recovery = new UpdateRecovery(Pc(), new Host(), runner, new Diag()) { Delay = (_, _) => Task.CompletedTask, NetworkRetryDelay = TimeSpan.Zero };
        Assert.Equal(ActionOutcome.Completed, (await Service(runner, recovery).RunAsync(Ready(), Claude, PackageAction.Update)).Outcome);
        Assert.Equal(2, runner.Upgrades.Count());
    }

    [Fact]
    public async Task AFailureThatIsNotTheNetworkIsNeverWaitedFor()
    {
        var waited = false;
        var runner = new Winget((_, _) => new(unchecked((int)0x8A150008), "Download failed.", ""));
        var recovery = new UpdateRecovery(Pc(), new Host(), runner, new Diag()) { Delay = (_, _) => { waited = true; return Task.CompletedTask; } };
        await Service(runner, recovery).RunAsync(Ready(), Claude, PackageAction.Update);
        Assert.False(waited);
        Assert.Single(runner.Upgrades);
    }

    // ---- An MSI that fails with 1603 ----

    private const string Gone = "Starting package install...\nInstaller failed with exit code: 1603\nInstaller log is available at: %USERPROFILE%\\AppData\\Local\\Packages\\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\\LocalState\\DiagOutputDir\\Microsoft.Tool.1.0.log";
    private static readonly ManagedPackage Tool = new(ManagerKind.Winget, "Vendor.Tool", "Tool", "1.0.0.0", "2.0.0.0", Source: "winget");

    private sealed class MsiLogs(params MsiLogFindings?[] script) : IMsiLogReader
    {
        private readonly Queue<MsiLogFindings?> queue = new(script);
        public List<string> Asked { get; } = [];
        public MsiLogFindings? Read(string wingetOutput) { Asked.Add(wingetOutput); return queue.Count > 0 ? queue.Dequeue() : null; }
    }

    private static MsiLogFindings Finding(string summary, string? code = null, bool admin = false, bool inUse = false, string? by = null, bool missing = false, string file = "Microsoft.Tool.1.0.log") =>
        new(summary, code, admin, inUse, by, missing, file);

    private static FakePc ToolPc() => new() { Programs = [new UninstallEntry(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Tool", "Tool", "1.0.0.0", "Vendor", "", "", @"C:\Program Files\Tool", "", false, false, false, false)], Folders = { @"C:\Program Files\Tool" } };

    private static UpdateRecovery MsiRecovery(IInstallSystem pc, Host host, Winget runner, IMsiLogReader reader) =>
        new(pc, host, runner, new Diag(), null, null, null, null, reader) { Delay = (_, _) => Task.CompletedTask, PackageFolder = _ => null };

    private static Winget ToolRunner(Func<CommandSpec, int, CommandResult> upgrade) => new(upgrade) { Id = "Vendor.Tool", Name = "Tool" };

    [Fact]
    public async Task AnMsiThatFailsWithAFatalErrorAndWhoseLogSaysPrivilegesIsRunAgainAsAdministrator()
    {
        Winget? runner = null;
        runner = ToolRunner((command, _) => command.Elevate ? runner!.Done() : Fail(Gone));
        var logs = new MsiLogs(Finding("Windows Installer was not allowed to finish (error 1925): it needs administrator permission.", "1925", admin: true));

        var result = await Service(runner, MsiRecovery(ToolPc(), new Host(), runner, logs)).RunAsync(Ready(), Tool, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal([false, true], runner.Upgrades.Select(x => x.Elevate));
        Assert.Contains("Windows Installer’s own log says: Windows Installer was not allowed to finish (error 1925)", result.Detail);
        // WinGet's own words, with the log's path, were what the reader was asked about.
        Assert.Contains("Installer log is available at:", Assert.Single(logs.Asked));
    }

    [Fact]
    public async Task AnMsiWhoseLogSaysFilesAreInUseClosesWhatRunsBeforeAnythingElseIsTried()
    {
        Winget? runner = null;
        runner = ToolRunner((command, attempt) => command.Arguments.Contains("--interactive") ? new(1, "the installer’s window must not be opened", "") : attempt == 1 ? Fail(Gone) : runner!.Done());
        var host = new Host { IsAdministrator = true, Inspecting = _ => new([], ["gameinput.exe"], [], []), Closing = _ => new(["gameinput.exe"], []) };
        var logs = new MsiLogs(Finding("Windows Installer could not replace files that are in use by gameinput.exe.", "1603", inUse: true, by: "gameinput.exe"));

        var result = await Service(runner, MsiRecovery(ToolPc(), host, runner, logs)).RunAsync(Ready(), Tool, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal([@"C:\Program Files\Tool"], host.ClosedIn);
        Assert.DoesNotContain(runner.Upgrades, x => x.Arguments.Contains("--interactive"));
        Assert.Contains("Closed gameinput.exe", result.Detail);
    }

    [Fact]
    public async Task ABare1603WithAProgramRunningFromTheAppsFolderClosesItBeforeTheInstallersOwnWindow()
    {
        Winget? runner = null;
        runner = ToolRunner((command, attempt) => command.Arguments.Contains("--interactive") ? new(1, "the installer’s window must not be opened", "") : attempt == 1 ? Fail(Gone) : runner!.Done());
        var host = new Host { IsAdministrator = true, Inspecting = _ => new([], ["toolhelper.exe"], [], []), Closing = _ => new(["toolhelper.exe"], []) };

        var result = await Service(runner, MsiRecovery(ToolPc(), host, runner, new MsiLogs())).RunAsync(Ready(), Tool, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal([@"C:\Program Files\Tool"], host.ClosedIn);
        Assert.Equal(2, runner.Upgrades.Count());
        Assert.Contains("toolhelper.exe running in the background ran from its folder", result.Detail);
    }

    [Fact]
    public async Task ABare1603WithNothingRunningStillFallsBackToTheInstallersOwnWindowAsBefore()
    {
        Winget? runner = null;
        runner = ToolRunner((command, _) => command.Arguments.Contains("--interactive") ? runner!.Done() : Fail(Gone));
        var host = new Host { IsAdministrator = true };

        var result = await Service(runner, MsiRecovery(ToolPc(), host, runner, new MsiLogs())).RunAsync(Ready(), Tool, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Empty(host.ClosedIn);
        Assert.Equal([false, true], runner.Upgrades.Select(x => x.Arguments.Contains("--interactive")));
    }

    [Fact]
    public async Task AServiceOfTheAppThatHoldsItsFilesIsNamedAndNeverStoppedWithoutThePermissionToDoSo()
    {
        var runner = ToolRunner((command, _) => command.Arguments.Contains("--interactive") ? new(1, "the installer’s window is the last resort", "") : Fail(Gone));
        var service = new BlockingService("GameInputSvc", "Microsoft GameInput Service", true);
        var host = new Host { IsAdministrator = true, Inspecting = _ => new([], [], [], [service]) };
        var controller = new ServiceController();
        var recovery = new UpdateRecovery(ToolPc(), host, runner, new Diag(), null, null, null, controller, new MsiLogs(Finding("Windows Installer could not replace files that are in use by GameInputSvc.", "1921", inUse: true, by: "GameInputSvc"))) { Delay = (_, _) => Task.CompletedTask, PackageFolder = _ => null };

        var result = await Service(runner, recovery).RunAsync(Ready(), Tool, PackageAction.Update);

        // A service that runs from a folder (not from a Store package) is not one the service helper may stop: it is reported, and nothing is stopped.
        Assert.Equal(0, controller.Stops);
        Assert.Contains("GameInputSvc", result.Detail);
        Assert.Contains("does not stop", result.Detail);
    }

    private sealed class ServiceController : IPackageServiceController
    {
        public int Stops { get; private set; }
        public Task<PackageServiceReply> StopPackageServicesAsync(IReadOnlyList<string> packageFullNames, CancellationToken token) { Stops++; return Task.FromResult(PackageServiceReply.Empty); }
        public Task<PackageServiceReply> StartPackageServicesAsync(IReadOnlyList<string> packageFullNames, IReadOnlyList<string> serviceNames, CancellationToken token) => Task.FromResult(PackageServiceReply.Empty);
    }

    [Fact]
    public async Task AMissingSavedCopyOfTheInstalledVersionIsNamedAndTheInstallersWindowIsNotWastedOnIt()
    {
        var runner = ToolRunner((command, _) => command.Arguments.Contains("--interactive") ? new(1, "the installer’s window must not be opened", "") : Fail(Gone));
        var logs = new MsiLogs(Finding("Windows Installer’s saved copy of the version installed now is missing or damaged (error 1714), so it cannot remove that version to put the new one in. Repair or uninstall the installed copy, then update again.", "1714", missing: true));

        var result = await Service(runner, MsiRecovery(ToolPc(), new Host { IsAdministrator = true }, runner, logs)).RunAsync(Ready(), Tool, PackageAction.Update);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Single(runner.Upgrades);
        Assert.Contains("saved copy", result.Detail);
        Assert.Contains("Repair or uninstall Tool", result.Detail);
        Assert.Contains("would fail the same way", result.Detail);
        // The real reason is also in what the person reads below WinGet's bare error.
        Assert.Contains("error 1714", result.Detail);
        Assert.Contains("fatal error during installation", result.Detail);
    }

    [Fact]
    public async Task TheLogIsOnlyAskedAboutForAnMsiThatFailedWithAFatalError()
    {
        var runner = ToolRunner((_, _) => InstallerFailed("1618"));
        var logs = new MsiLogs(Finding("x"));
        await Service(runner, MsiRecovery(ToolPc(), new Host { IsAdministrator = true }, runner, logs)).RunAsync(Ready(), Tool, PackageAction.Update);
        Assert.Empty(logs.Asked);
    }

    [Fact]
    public async Task AnUpdaterThatRanButPrintedNothingAboutAServiceStillCountsAsWorkingInTheBackground()
    {
        var runner = new Winget((_, _) => new(1, "winget must not be used", "")) { Id = "Google.Chrome", Name = "Google Chrome", Version = "158.0.1.1" };
        runner.Other = c => c.FileName.EndsWith("GoogleUpdate.exe") ? new(0, "", "") : null;
        var app = new ManagedPackage(ManagerKind.Winget, "Google.Chrome", "Google Chrome", "158.0.1.1", "159.0.1.1", Source: "winget");
        var result = await Service(runner, Recovery(Pc(), new Host(), runner, new Diag(), Native(runner))).RunAsync(Ready(), app, PackageAction.Update);
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("still working", result.Message);
        Assert.Empty(runner.Upgrades);
    }
}
