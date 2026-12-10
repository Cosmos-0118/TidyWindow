using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Chocolatey asks "Would you like to uninstall 7zip.install as well?" and ignores --yes for that question. TidyWindow answers it by naming the companion in the same command,
/// and only calls an uninstall done when the metapackage and its companions are all gone.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ChocolateyCompanionUninstallTests
{
    private static ManagerStatus Ready() => new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Chocolatey), ManagerHealth.Ready, "1", "choco.exe", "Ready");

    // What the Installed page holds before the uninstall: only the parent, without the companions the live list adds.
    private static ManagedPackage Parent(string id = "7zip") => new(ManagerKind.Chocolatey, id, id, "24.9");

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "choco.exe";
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator => false;
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => Task.FromResult(ClosedPrograms.None);
        public string ReadHead(string path, int bytes) => "";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    /// <summary>A Chocolatey that lists what is installed and answers each uninstall from a script, which also says what that uninstall removed.</summary>
    private sealed class Choco(params string[] installed) : ICommandRunner
    {
        public HashSet<string> Installed { get; } = new(installed, StringComparer.OrdinalIgnoreCase);
        public List<CommandSpec> Commands { get; } = [];
        public Func<CommandSpec, int, CommandResult> Uninstall { get; init; } = (_, _) => new(0, "", "");
        public IReadOnlyList<CommandSpec> Uninstalls => [.. Commands.Where(x => x.Arguments[0] == "uninstall")];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            if (command.Arguments[0] == "list") return Task.FromResult(new CommandResult(0, Installed.Count == 0 ? "0 packages installed." : string.Join("\n", Installed.Select(x => x + "|24.9")), ""));
            return Task.FromResult(Uninstall(command, Uninstalls.Count));
        }
    }

    private static InstallationService Service(Choco runner, UninstallRecovery? recovery = null) =>
        new(new PackageService(runner, new Locator()), runner, new Locator(), null, recovery) { VerifyDelays = [], LateVerifyDelays = [] };

    /// <summary>Removes what the command names, as Chocolatey does.</summary>
    private static CommandResult Removed(Choco runner, CommandSpec command, string output = "Chocolatey uninstalled 1/1 packages.")
    {
        foreach (var id in command.Arguments.Skip(1).TakeWhile(x => !x.StartsWith('-'))) runner.Installed.Remove(id);
        return new(0, output, "");
    }

    [Fact]
    public async Task AMetapackageAndItsCompanionAreUninstalledByOneCommandThatNamesBoth()
    {
        Choco? choco = null;
        choco = new("7zip", "7zip.install") { Uninstall = (command, _) => Removed(choco!, command) };
        var result = await Service(choco).RunAsync(Ready(), Parent(), PackageAction.Uninstall);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var ran = Assert.Single(choco.Uninstalls);
        Assert.Equal(["uninstall", "7zip", "7zip.install", "--yes", "--no-progress"], ran.Arguments);
        Assert.True(ran.Elevate);
        // The same choices as fields for the administrator helper, which builds the identical command line itself.
        Assert.NotNull(ran.Package);
        Assert.Equal(["7zip.install"], ran.Package.Companions);
        Assert.Equal(ran.Arguments, PackagePlanner.Arguments(ran.Package));
        Assert.Contains("Also removed 7zip.install.", result.Detail);
        Assert.DoesNotContain(ran.Arguments, x => x is "-x" or "--remove-dependencies" or "--force");
    }

    [Fact]
    public async Task AllThreeCompanionsAreNamedInChocolateysOwnOrder()
    {
        Choco? choco = null;
        choco = new("7zip", "7zip.commandline", "7zip.portable", "7zip.install") { Uninstall = (command, _) => Removed(choco!, command) };
        var result = await Service(choco).RunAsync(Ready(), Parent(), PackageAction.Uninstall);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(["uninstall", "7zip", "7zip.install", "7zip.portable", "7zip.commandline", "--yes", "--no-progress"], Assert.Single(choco.Uninstalls).Arguments);
    }

    [Fact]
    public async Task APackageWithoutCompanionsIsUninstalledExactlyAsBefore()
    {
        Choco? choco = null;
        choco = new("git") { Uninstall = (command, _) => Removed(choco!, command) };
        var result = await Service(choco).RunAsync(Ready(), Parent("git"), PackageAction.Uninstall);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(["uninstall", "git", "--yes", "--no-progress"], Assert.Single(choco.Uninstalls).Arguments);
        Assert.DoesNotContain("Also removed", result.Detail);
    }

    [Fact]
    public void OnlyTheOwnCompanionsOfTheUninstalledPackageAreEverNamed()
    {
        var service = Service(new Choco());
        var app = Parent() with { Companions = ["git.install", "7zip.install", "7ZIP.INSTALL", "7zip.extension", "all"] };
        var uninstall = service.ActionCommand(Ready(), app, PackageAction.Uninstall);
        Assert.Equal(["uninstall", "7zip", "7zip.install", "--yes", "--no-progress"], uninstall.Arguments);
        Assert.Equal(["7zip.install"], uninstall.Package!.Companions);
        // An update never carries them.
        var update = service.ActionCommand(Ready(), app with { AvailableVersion = "25.0" }, PackageAction.Update);
        Assert.Equal(["upgrade", "7zip", "--yes", "--no-progress"], update.Arguments);
        Assert.Null(update.Package!.Companions);
    }

    [Fact]
    public async Task TheMetapackageGoingWhileACompanionStaysIsNeverReportedAsUninstalled()
    {
        Choco? choco = null;
        choco = new("7zip", "7zip.install") { Uninstall = (command, _) => { choco!.Installed.Remove("7zip"); return new(0, "Chocolatey uninstalled 1/1 packages.", ""); } };
        var result = await Service(choco).RunAsync(Ready(), Parent(), PackageAction.Uninstall);
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("7zip.install is still installed", result.Message);
    }

    [Fact]
    public async Task ChocolateysUnfinishedMetapackageWarningNeverBecomesACompletedUninstall()
    {
        const string warning = "Warnings:\n - 7zip.install - To finish removing 7zip, please also run the command: `choco uninstall 7zip.install`.";
        Choco? choco = null;
        // The companion was not offered by the list (a disk reader that missed it), so the command did not name it; Chocolatey says so afterwards.
        choco = new("7zip") { Uninstall = (command, _) => { choco!.Installed.Remove("7zip"); choco.Installed.Add("7zip.install"); return new(0, warning, ""); } };
        var result = await Service(choco).RunAsync(Ready(), Parent(), PackageAction.Uninstall);
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("7zip.install", result.Message);
    }

    [Fact]
    public async Task AnUnfinishedWarningThatNamesSomeOtherPackageIsNotCompleted()
    {
        Choco? choco = null;
        choco = new("7zip") { Uninstall = (command, _) => Removed(choco!, command, "To finish removing 7zip, please also run the command: `choco uninstall other.install`.") };
        Assert.Equal(ActionOutcome.Unverified, (await Service(choco).RunAsync(Ready(), Parent(), PackageAction.Uninstall)).Outcome);
    }

    [Fact]
    public async Task ARetryAfterAPartialUninstallNamesOnlyWhatIsStillInstalled()
    {
        Choco? choco = null;
        choco = new("7zip", "7zip.install")
        {
            // First: the metapackage is removed, then the app's installer is busy (Chocolatey prints the installer's code). Second: it finishes.
            Uninstall = (command, attempt) =>
            {
                if (attempt == 1) { choco!.Installed.Remove("7zip"); return new(1, "7zip has been uninstalled.\nExit code was '1618'.", ""); }
                return Removed(choco!, command);
            }
        };
        var recovery = new UninstallRecovery(new FakePc(), new Host(), choco) { Delay = (_, _) => Task.CompletedTask };
        var result = await Service(choco, recovery).RunAsync(Ready(), Parent(), PackageAction.Uninstall);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(2, choco.Uninstalls.Count);
        Assert.Equal(["uninstall", "7zip", "7zip.install", "--yes", "--no-progress"], choco.Uninstalls[0].Arguments);
        Assert.Equal(["uninstall", "7zip.install", "--yes", "--no-progress"], choco.Uninstalls[1].Arguments);
        Assert.NotNull(choco.Uninstalls[1].Package);
        Assert.Null(choco.Uninstalls[1].Package!.Companions);
    }

    // ---- What Chocolatey says when it skipped the app's own uninstaller ----

    [Fact]
    public async Task ASkippedNonSilentUninstallerIsNotACompletedUninstall()
    {
        const string output = "tool v1.0\nSkipping auto uninstaller - Installer type was not detected and no silent uninstall key exists.\n"
            + "If this is the case, please remove it from Programs and Features manually.\nChocolatey uninstalled 1/1 packages.";
        Choco? choco = null;
        choco = new("tool") { Uninstall = (command, _) => Removed(choco!, command, output) };
        var result = await Service(choco).RunAsync(Ready(), Parent("tool"), PackageAction.Uninstall);
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("app may still be installed", result.Message);
        Assert.Contains("Installed apps", result.Detail);
    }

    [Fact]
    public async Task ThePlainNoRegistrySnapshotNoticeIsStillACompletedUninstall()
    {
        Choco? choco = null;
        choco = new("7zip", "7zip.install") { Uninstall = (command, _) => Removed(choco!, command, "7zip v24.9\nSkipping auto uninstaller - No registry snapshot.\nChocolatey uninstalled 2/2 packages.") };
        Assert.Equal(ActionOutcome.Completed, (await Service(choco).RunAsync(Ready(), Parent(), PackageAction.Uninstall)).Outcome);
    }

    // ---- Reading Chocolatey's words ----

    [Fact]
    public void AChocolateyQuestionThatTimedOutIsExplainedInPlainWords()
    {
        foreach (var text in new[] { "Timeout or your choice of '' is not a valid selection.", "You must select an answer" })
        {
            var result = new CommandResult(1, "Would you like to uninstall 7zip.install as well?([Y]es/[N]o): " + text, "");
            Assert.True(InstallFailure.ChocolateyPromptTimedOut(result));
            Assert.Contains("ask a question that nobody could answer", InstallFailure.Explain(result, uninstall: true));
        }
        Assert.False(InstallFailure.ChocolateyPromptTimedOut(new(1, "Exit code was '1603'", "")));
        Assert.Null(InstallFailure.Explain(new(1, "nothing useful", ""), uninstall: true));
    }

    [Fact]
    public void ChocolateysSkippedUninstallerAndUnfinishedRemovalWarningsAreRecognized()
    {
        Assert.True(InstallFailure.SkippedNonSilentUninstaller(new(0, "Skipping auto uninstaller - Installer type was not detected and no silent uninstall key exists.", "")));
        Assert.True(InstallFailure.SkippedNonSilentUninstaller(new(0, "please remove it from Programs and Features manually.", "")));
        Assert.False(InstallFailure.SkippedNonSilentUninstaller(new(0, "Skipping auto uninstaller - No registry snapshot.", "")));
        Assert.Equal(["7zip.install", "7zip.portable"], InstallFailure.UnfinishedCompanions(new(0,
            "- 7zip.install - To finish removing 7zip, please also run the command: `choco uninstall 7zip.install`.\n- 7zip.portable - To finish removing 7zip, please also run the command: `choco uninstall 7zip.portable`.", "")));
        Assert.Empty(InstallFailure.UnfinishedCompanions(new(0, "Chocolatey uninstalled 1/1 packages.", "")));
        Assert.Empty(InstallFailure.UnfinishedCompanions(new(0, "Tip: run `choco uninstall foo --params '/Clean'` to wipe user settings.", "")));
    }
}
