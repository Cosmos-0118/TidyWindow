using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// <c>git update-git-for-windows --yes</c> exits 0 when Git is already current, 2 when an update was found and its installer started, and 1 when it was declined or failed. Exit 2 is a success, and the installer it started
/// goes on after <c>git.exe</c> has ended.
/// </summary>
public sealed class GitNativeUpdateTests
{
    private const string PF = @"C:\Program Files";
    private const string Local = @"C:\Users\x\AppData\Local";
    private const string GitExe = PF + @"\Git\cmd\git.exe";
    private const string Curl = "#=#=#                                                                         \r##O#-#                                                                         \r######################################################################## 100.0%\r\n";

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => Task.FromResult(ClosedPrograms.None);
        public string ReadHead(string path, int bytes) => "";
    }

    private sealed class Recorder(CommandResult result) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) { Commands.Add(command); return Task.FromResult(result); }
    }

    private static NativeUpdate Native(ICommandRunner runner, string file = GitExe, bool admin = false) => new(runner, new Host { IsAdministrator = admin })
    {
        ProgramFiles = PF, ProgramFilesX86 = @"C:\Program Files (x86)", LocalAppData = Local, FileExists = x => x == file, FolderExists = _ => true,
        ProtectedProblem = path => path.StartsWith(PF, StringComparison.OrdinalIgnoreCase) ? null : "it is in a folder this account can change.", IsLink = _ => false,
        Verify = _ => (InstallerSignature.Valid, "Johannes Schindelin")
    };

    private static readonly ManagedPackage Git = new(ManagerKind.Winget, "Git.Git", "Git", "2.56.0", "2.57.0");

    [Fact]
    public async Task GitIsRunInThisProcessAndDoesNotWaitForTheInstallerItStarts()
    {
        var (plan, note) = await Native(new Recorder(new(2, "", ""))).PlanAsync(Git, false, default);

        Assert.Null(note);
        Assert.NotNull(plan);
        Assert.Equal(GitExe, plan.FileName);
        Assert.Equal(["update-git-for-windows", "--yes"], plan.Arguments);
        Assert.NotNull(plan.InProcess);
        // The installer it starts keeps working after git.exe ends, so a version that has not changed yet is not a failure.
        Assert.False(plan.InProcessWaits);
        Assert.True(plan.Background);
        Assert.False(plan.Elevate);
        Assert.Null(plan.SignedBy);
    }

    [Fact]
    public async Task ExitCodeTwoMeansTheInstallerWasStartedAndIsASuccess()
    {
        var runner = new Recorder(new(2, "Git for Windows 2.57.0 is available.\n" + Curl, ""));
        var (plan, _) = await Native(runner).PlanAsync(Git, false, default);

        var result = await plan!.InProcess!(null, default);

        var command = Assert.Single(runner.Commands);
        Assert.Equal(GitExe, command.FileName);
        Assert.Equal(["update-git-for-windows", "--yes"], command.Arguments);
        Assert.Equal(0, result!.ExitCode);
        Assert.False(result.NoUpdateOffered);
        Assert.Contains("started its installer", result.Output);
        Assert.DoesNotContain("#=#=#", result.Output);
        Assert.Null(InstallFailure.Explain(result));
    }

    [Fact]
    public async Task ExitCodeZeroMeansGitConfirmedItIsCurrentSoNothingIsWaitedFor()
    {
        var (plan, _) = await Native(new Recorder(new(0, "Git for Windows is up to date.", ""))).PlanAsync(Git, false, default);
        var result = await plan!.InProcess!(null, default);
        Assert.Equal(0, result!.ExitCode);
        Assert.True(result.NoUpdateOffered);
    }

    [Fact]
    public async Task AnyOtherExitCodeIsAFailureWithAClearReasonAndNoProgressBar()
    {
        var (plan, _) = await Native(new Recorder(new(1, "", Curl + "curl: (6) Could not resolve host: github.com\r\n"))).PlanAsync(Git, false, default);

        var result = await plan!.InProcess!(null, default);

        Assert.Equal(1, result!.ExitCode);
        Assert.Contains("curl: (6) Could not resolve host", result.Error);
        Assert.Contains("without starting an installer", result.Error);
        Assert.DoesNotContain("#=#=#", result.Error);
        Assert.DoesNotContain("100.0%", result.Error);
    }

    [Fact]
    public void ExitCodeTwoIsNeverReportedAsAMissingFileOrBadOption()
    {
        // The raw code, left alone, would be told as "a missing file or bad option"; the mapping turns it into the success it is.
        Assert.Contains("missing file", InstallFailure.Explain(new(1, "Installer failed with exit code: 2", ""))!);
        var mapped = NativeUpdate.GitResult(new(2, "", ""));
        Assert.Equal(0, mapped.ExitCode);
        Assert.Null(InstallFailure.Explain(mapped));
    }

    [Theory]
    [InlineData("#=#=#")]
    [InlineData("######################################################################## 100.0%")]
    [InlineData("  0.1%")]
    [InlineData("##O#-#      ")]
    public void CurlsProgressBarIsDroppedWhateverItsShape(string bar)
    {
        Assert.Equal("Downloading Git\nDone.", NativeUpdate.WithoutProgressBars($"Downloading Git\r{bar}\r\n{bar}\rDone.\r\n"));
    }

    [Fact]
    public void OrdinaryLinesThatMerelyMentionAPercentageOrAHashAreKept()
    {
        const string Text = "50% of the disk is free\n# Not a progress bar, a comment\nVersion 2.57.0";
        Assert.Equal(Text, NativeUpdate.WithoutProgressBars(Text));
    }

    [Fact]
    public async Task APerUserGitIsTrustedBySignatureAndHeldWhileItRuns()
    {
        var file = Local + @"\Programs\Git\cmd\git.exe";
        var (plan, note) = await Native(new Recorder(new(2, "", "")), file).PlanAsync(Git, false, default);
        Assert.Null(note);
        Assert.Equal("Johannes Schindelin", plan!.SignedBy);
        Assert.False(plan.InProcessWaits);

        // Never run while TidyWindow has administrator rights: the copy is one anyone running as this account could replace.
        var admin = await Native(new Recorder(new(2, "", "")), file, admin: true).PlanAsync(Git, false, default);
        Assert.Null(admin.Plan);
        Assert.Contains("administrator", admin.Note);
    }

    [Fact]
    public async Task GitThatIsNotWhereItIsKnownToBeIsLeftToWinget()
    {
        var (plan, note) = await Native(new Recorder(new(0, "", "")), @"D:\somewhere\git.exe").PlanAsync(Git, false, default);
        Assert.Null(plan);
        Assert.Contains("was not found", note);
        Assert.Contains("WinGet", note);
    }
}
