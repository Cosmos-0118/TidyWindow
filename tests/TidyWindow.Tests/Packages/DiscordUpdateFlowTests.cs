using System.Diagnostics;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Discord is updated by starting it cold (its own launcher asks updates.discord.com with this PC's install_id). A running Discord, even one in the tray, is never started again, never closed and never handed to WinGet,
/// which would install a version the PC's rollout has not reached; the person is told to quit it. A refusal before anything started is reported as that, not as an installer's exit code.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DiscordUpdateFlowTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-discord-" + Guid.NewGuid().ToString("N")[..8]);
    public DiscordUpdateFlowTests() => Directory.CreateDirectory(folder);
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
        public bool IsAdministrator => false;
        public Func<string, IReadOnlyList<string>> Running { get; set; } = _ => [];
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => throw new InvalidOperationException("Nothing may be closed: Discord would drop a voice call.");
        public string ReadHead(string path, int bytes) => "";
        public IReadOnlyList<string> RunningProgramsIn(string folder) => Running(folder);
    }

    /// <summary>WinGet that lists Discord at 1.0.9271, and a launcher that does nothing; every command is kept.</summary>
    private sealed class Pc(string launcher) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            lock (Commands) Commands.Add(command);
            if (command.FileName == launcher) return Task.FromResult(new CommandResult(0, "", ""));
            var verb = command.Arguments.Count > 0 ? command.Arguments[0] : "";
            return Task.FromResult(verb == "list"
                ? new CommandResult(0, "Name     Id               Version   Source\r\n----------------------------------------------\r\nDiscord  Discord.Discord  1.0.9271  winget\r\n", "")
                : new CommandResult(1, "unexpected command", ""));
        }
        public bool Ran(string verb) => Commands.Any(x => x.FileName == "winget.exe" && x.Arguments.Count > 0 && x.Arguments[0] == verb);
        public bool LauncherRan => Commands.Any(x => x.FileName == launcher);
    }

    private (InstallationService Service, Pc Runner, SkippedUpdates Skipped, string Launcher) Setup(Func<string, IReadOnlyList<string>> running)
    {
        var launcher = Path.Combine(folder, "Discord", "Discord.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
        File.WriteAllText(launcher, "launcher");
        var runner = new Pc(launcher);
        var host = new Host { Running = running };
        var native = new NativeUpdate(runner, host) { LocalAppData = folder, Verify = _ => (InstallerSignature.Valid, "Discord Inc.") };
        var skipped = new SkippedUpdates(Path.Combine(folder, "skipped.json"));
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), skipped, null, null, new UpdateRecovery(new FakePc(), host, runner, null, native))
        { VerifyDelays = [], LateVerifyDelays = [] };
        return (service, runner, skipped, launcher);
    }

    private static ManagedPackage Queued() => new ManagedPackage(ManagerKind.Winget, "Discord.Discord", "Discord", "1.0.9271") with { AvailableVersion = "1.0.9272" };

    [Fact]
    public async Task ARunningDiscordFailsWithTheAdviceToQuitItAndNothingElseIsTried()
    {
        var (service, runner, skipped, _) = Setup(_ => ["Discord.exe", "Update.exe"]);

        var watch = Stopwatch.StartNew();
        var result = await service.RunAsync(Ready(), Queued(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Equal("Couldn’t update Discord", result.Message);
        Assert.Contains("Did not start Discord’s own updater: Discord is currently running (including in the system tray). Quit Discord completely from the tray icon and try updating again.", result.Detail);
        // A refusal before anything started is not an installer's exit code.
        Assert.DoesNotContain("Installer failed with exit code", result.Detail);
        Assert.DoesNotContain("reported error", result.Detail);
        Assert.DoesNotContain("it returned -1", result.Detail);
        // No launcher, and no WinGet fallback: it would install a version this PC's rollout has not reached.
        Assert.False(runner.LauncherRan);
        Assert.False(runner.Ran("upgrade"));
        Assert.False(runner.Ran("install"));
        // The version is not given up on: it is offered again, and no settling wait follows a start that never happened.
        Assert.False(skipped.IsSkipped(Queued(), "1.0.9272"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ADiscordThatIsNotRunningIsStartedThroughItsLauncherAndWingetIsNotUsed()
    {
        var (service, runner, skipped, launcher) = Setup(_ => []);

        var result = await service.RunAsync(Ready(), Queued(), PackageAction.Update);

        Assert.NotEqual(ActionOutcome.Failed, result.Outcome);
        Assert.Contains("Discord’s own updater", result.Detail);
        Assert.Single(runner.Commands, x => x.FileName == launcher);
        Assert.True(runner.LauncherRan);
        Assert.False(runner.Ran("upgrade"));
        Assert.False(runner.Ran("install"));
        Assert.False(skipped.IsSkipped(Queued(), "1.0.9272"));
    }

    [Fact]
    public void TheWindowsHostListsWhatRunsFromInsideAFolderWithoutEndingIt()
    {
        var root = Path.Combine(folder, "Discord");
        var sibling = Path.Combine(folder, "DiscordPTB");
        var exe = Path.Combine(root, "app-1.0.9272", "Discord.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        Directory.CreateDirectory(sibling);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
        using var process = Process.Start(new ProcessStartInfo(exe, "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var host = new WindowsUninstallHost();
            IReadOnlyList<string> found = [];
            for (var i = 0; i < 50 && found.Count == 0; i++) { found = host.RunningProgramsIn(root); if (found.Count == 0) Thread.Sleep(100); }

            Assert.Equal(["Discord.exe"], found);
            // A sibling channel's folder (a longer name with the same start), a shorter name and a folder with nothing running are not it.
            Assert.Empty(host.RunningProgramsIn(sibling));
            Assert.Empty(host.RunningProgramsIn(Path.Combine(folder, "Disc")));
            Assert.Empty(host.RunningProgramsIn(Path.Combine(folder, "Missing")));
            Assert.False(process.HasExited);
        }
        finally { try { process.Kill(true); process.WaitForExit(3000); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } }
    }
}
