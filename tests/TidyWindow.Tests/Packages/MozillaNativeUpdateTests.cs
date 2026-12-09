using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Firefox and Thunderbird update themselves with <c>--backgroundtask backgroundupdate</c> (Mozilla's update service; its Maintenance Service applies a Program Files installation without a prompt).
/// A copy in the person's own profile is trusted by Mozilla's signature, never by its location, and never when TidyWindow has administrator rights. The task's exit codes say why nothing was updated.
/// </summary>
public sealed class MozillaNativeUpdateTests : IDisposable
{
    private const string PF = @"C:\Program Files";
    private const string X86 = @"C:\Program Files (x86)";
    private const string Local = @"C:\Users\x\AppData\Local";

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => Task.FromResult(ClosedPrograms.None);
        public string ReadHead(string path, int bytes) => "";
    }

    private sealed class Recorder(int exitCode = 0) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(new CommandResult(exitCode, "", ""));
        }
    }

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-mozilla-" + Guid.NewGuid().ToString("N"));
    public MozillaNativeUpdateTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private static NativeUpdate Native(IEnumerable<string> existing, Recorder? runner = null, (InstallerSignature, string)? signature = null, bool admin = false, Func<string, bool>? link = null) =>
        new(runner ?? new Recorder(), new Host { IsAdministrator = admin })
        {
            ProgramFiles = PF, ProgramFilesX86 = X86, CommonProgramFiles = PF + @"\Common Files", LocalAppData = Local,
            FileExists = existing.ToHashSet(StringComparer.OrdinalIgnoreCase).Contains, FolderExists = _ => true, SubFolders = _ => [],
            // Only Program Files is a place the account cannot change; the profile and any other drive are not.
            ProtectedProblem = path => path.StartsWith(PF, StringComparison.OrdinalIgnoreCase) ? null : "it is in a folder this account can change.",
            IsLink = link ?? (_ => false), Verify = _ => signature ?? (InstallerSignature.Valid, "Mozilla Corporation")
        };

    private static ManagedPackage App(string id, string? location = null) => new(ManagerKind.Winget, id, id, "160.0", InstallLocation: location);

    [Theory]
    [InlineData("Mozilla.Firefox", true)]
    [InlineData("Mozilla.Firefox.Beta", true)]
    [InlineData("Mozilla.Firefox.DeveloperEdition", true)]
    [InlineData("Mozilla.Firefox.ESR", true)]
    [InlineData("Mozilla.Firefox.de", true)]
    [InlineData("Mozilla.Firefox.ESR.en-GB", true)]
    [InlineData("Mozilla.Thunderbird", true)]
    [InlineData("Mozilla.Thunderbird.Beta", true)]
    [InlineData("Mozilla.Thunderbird.ESR", true)]
    [InlineData("Mozilla.Thunderbird.fr", true)]
    [InlineData("Mozilla.Thunderbird.DeveloperEdition", false)]
    [InlineData("Mozilla.Firefox.Nightly", false)]
    [InlineData("Mozilla.Sunbird", false)]
    [InlineData("Microsoft.VisualStudioCode", true)]
    [InlineData("Microsoft.VisualStudioCode.Insiders", true)]
    [InlineData("Microsoft.VisualStudioCode.Other", false)]
    public void FirefoxThunderbirdAndVsCodeAreKnownByTheirWingetIds(string id, bool expected) => Assert.Equal(expected, NativeUpdate.Handles(id));

    [Theory]
    [InlineData("Mozilla.Firefox", PF + @"\Mozilla Firefox\firefox.exe")]
    [InlineData("Mozilla.Firefox.de", PF + @"\Mozilla Firefox\firefox.exe")]
    [InlineData("Mozilla.Firefox.ESR", X86 + @"\Mozilla Firefox\firefox.exe")]
    [InlineData("Mozilla.Firefox.DeveloperEdition", PF + @"\Firefox Developer Edition\firefox.exe")]
    [InlineData("Mozilla.Firefox.Beta", PF + @"\Mozilla Firefox Beta\firefox.exe")]
    [InlineData("Mozilla.Thunderbird", PF + @"\Mozilla Thunderbird\thunderbird.exe")]
    [InlineData("Mozilla.Thunderbird.Beta", X86 + @"\Mozilla Thunderbird\thunderbird.exe")]
    [InlineData("Mozilla.Thunderbird.ESR", PF + @"\Mozilla Thunderbird\thunderbird.exe")]
    public async Task AProgramFilesCopyIsUpdatedByItsBackgroundTaskWithoutAnyPromptOrSignatureCheck(string id, string file)
    {
        var runner = new Recorder();
        // A signature that would be refused anywhere else is not asked about: only administrators can change Program Files.
        var native = Native([file], runner, (InstallerSignature.Unsigned, ""));

        var (plan, note) = await native.PlanAsync(App(id), interactive: false, default);

        Assert.Null(note);
        Assert.NotNull(plan);
        Assert.Equal(file, plan.FileName);
        Assert.Equal(["--backgroundtask", "backgroundupdate"], plan.Arguments);
        Assert.False(plan.Elevate);
        // The task hands the download to a background service and may exit before the new version is there.
        Assert.True(plan.Background);
        Assert.False(plan.InProcessWaits);
        Assert.Null(plan.SignedBy);
        var result = await plan.InProcess!(null, default);
        Assert.Equal(0, result!.ExitCode);
        var command = Assert.Single(runner.Commands);
        Assert.Equal((file, false), (command.FileName, command.Elevate));
        Assert.Equal(["--backgroundtask", "backgroundupdate"], command.Arguments);
    }

    [Theory]
    [InlineData("Mozilla.Firefox.Beta", new[] { PF + @"\Mozilla Firefox\firefox.exe" }, PF + @"\Mozilla Firefox\firefox.exe")]
    [InlineData("Mozilla.Firefox.Beta", new[] { PF + @"\Mozilla Firefox\firefox.exe", PF + @"\Mozilla Firefox Beta\firefox.exe" }, PF + @"\Mozilla Firefox Beta\firefox.exe")]
    [InlineData("Mozilla.Firefox", new[] { X86 + @"\Mozilla Firefox\firefox.exe", PF + @"\Firefox Developer Edition\firefox.exe" }, X86 + @"\Mozilla Firefox\firefox.exe")]
    [InlineData("Mozilla.Firefox.DeveloperEdition", new[] { PF + @"\Mozilla Firefox\firefox.exe" }, null)]
    public async Task EachEditionLooksInItsOwnFolders(string id, string[] existing, string? expected)
    {
        var (plan, note) = await Native(existing).PlanAsync(App(id), false, default);

        Assert.Equal(expected, plan?.FileName);
        if (expected is null) Assert.Contains("was not found", note);
    }

    [Fact]
    public async Task TheFolderTheRegistryNamesIsUsedBeforeTheStandardFolders()
    {
        const string Named = @"D:\Apps\Firefox\firefox.exe";
        var (plan, _) = await Native([PF + @"\Mozilla Firefox\firefox.exe", Named]).PlanAsync(App("Mozilla.Firefox", @"D:\Apps\Firefox"), false, default);

        Assert.Equal(Named, plan!.FileName);
        // Outside the protected folders it is trusted by its signature, so it is held and checked again.
        Assert.Equal("Mozilla Corporation", plan.SignedBy);
        var (relative, _) = await Native([PF + @"\Mozilla Firefox\firefox.exe", @"Apps\firefox.exe"]).PlanAsync(App("Mozilla.Firefox", "Apps"), false, default);
        Assert.Equal(PF + @"\Mozilla Firefox\firefox.exe", relative!.FileName);
    }

    [Theory]
    [InlineData("Mozilla.Firefox", "Mozilla Firefox", "firefox.exe")]
    [InlineData("Mozilla.Firefox.DeveloperEdition", "Firefox Developer Edition", "firefox.exe")]
    [InlineData("Mozilla.Thunderbird", "Mozilla Thunderbird", "thunderbird.exe")]
    public async Task APerUserCopyMustBeSignedByMozillaAndIsHeldWhileItRuns(string id, string product, string exe)
    {
        var file = Path.Combine(folder, "Local", product, exe);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "x");
        var native = new NativeUpdate(new Recorder(), new Host())
        {
            LocalAppData = Path.Combine(folder, "Local"), ProgramFiles = PF, ProgramFilesX86 = X86, ProtectedProblem = _ => "it is in a folder this account can change.",
            // Only the copy this test creates exists; a real Firefox in Program Files on the machine must not be seen.
            FileExists = path => string.Equals(path, file, StringComparison.OrdinalIgnoreCase),
            Verify = _ => (InstallerSignature.Valid, "Mozilla Corporation")
        };

        var (plan, note) = await native.PlanAsync(App(id), false, default);

        Assert.Null(note);
        Assert.Equal((file, "Mozilla Corporation"), (plan!.FileName, plan.SignedBy));
        var (hold, problem) = native.Hold(plan);
        Assert.Null(problem);
        using (hold)
        {
            // Held open: nobody can change, replace or delete the program while it runs.
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(file, "y"));
            Assert.ThrowsAny<IOException>(() => File.Delete(file));
        }
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "Mozilla Corporation", false, "not signed")]
    [InlineData(InstallerSignature.Invalid, "Mozilla Corporation", false, "does not accept")]
    [InlineData(InstallerSignature.Revoked, "Mozilla Corporation", false, "revoked")]
    [InlineData(InstallerSignature.Valid, "Somebody Else Ltd", false, "not by Mozilla Corporation")]
    [InlineData(InstallerSignature.Valid, "Mozilla Corporation", true, "running as administrator")]
    public async Task APerUserFirefoxThatIsNotMozillasOrIsRunWithAdministratorRightsIsRefused(InstallerSignature signature, string signer, bool admin, string reason)
    {
        var file = Local + @"\Mozilla Firefox\firefox.exe";

        var (plan, note) = await Native([file], signature: (signature, signer), admin: admin).PlanAsync(App("Mozilla.Firefox"), false, default);

        Assert.Null(plan);
        Assert.Contains(reason, note);
        Assert.Contains("WinGet", note);
    }

    [Fact]
    public async Task APerUserFirefoxThatIsALinkIsRefusedAndASignatureThatChangedStopsItBeforeItStarts()
    {
        var file = Local + @"\Mozilla Firefox\firefox.exe";
        var (plan, note) = await Native([file], link: _ => true).PlanAsync(App("Mozilla.Firefox"), false, default);
        Assert.Null(plan);
        Assert.Contains("link", note);

        // Signed when planned, swapped before it was held.
        var real = Path.Combine(folder, "firefox.exe");
        File.WriteAllText(real, "x");
        var native = new NativeUpdate(new Recorder(), new Host()) { Verify = _ => (InstallerSignature.Invalid, "") };
        var (hold, changed) = native.Hold(new NativeUpdatePlan("Firefox", real, [], false, true, SignedBy: "Mozilla Corporation"));
        Assert.Null(hold);
        Assert.Contains("changed", changed);
    }

    [Theory]
    [InlineData("MZLA Technologies Corporation")]
    [InlineData("Mozilla Corporation")]
    public async Task ThunderbirdMayBeSignedByMozillaOrByItsOwnCompany(string signer)
    {
        var file = Local + @"\Mozilla Thunderbird\thunderbird.exe";

        var (plan, note) = await Native([file], signature: (InstallerSignature.Valid, signer)).PlanAsync(App("Mozilla.Thunderbird"), false, default);

        Assert.Null(note);
        Assert.Equal(file, plan!.FileName);
        Assert.Equal(signer, plan.SignedBy);
    }

    [Fact]
    public async Task AFirefoxIsOnlyEverMozillasOwn()
    {
        var (firefox, refused) = await Native([Local + @"\Mozilla Firefox\firefox.exe"], signature: (InstallerSignature.Valid, "MZLA Technologies Corporation")).PlanAsync(App("Mozilla.Firefox"), false, default);
        Assert.Null(firefox);
        Assert.Contains("not by Mozilla Corporation", refused);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, null)]
    [InlineData(21, "Firefox is currently open, so its background updater could not apply the update. Close Firefox and try again.")]
    [InlineData(11, "Firefox’s background updater could not access the default profile (exit 11). Open Firefox once or update it directly.")]
    [InlineData(12, "Firefox’s background updater could not access the default profile (exit 12). Open Firefox once or update it directly.")]
    [InlineData(13, "Firefox’s background updater could not access the default profile (exit 13). Open Firefox once or update it directly.")]
    public async Task TheBackgroundTasksExitCodeSaysWhyNothingWasUpdated(int exit, string? error)
    {
        var file = PF + @"\Mozilla Firefox\firefox.exe";
        var (plan, _) = await Native([file], new Recorder(exit)).PlanAsync(App("Mozilla.Firefox"), false, default);

        var result = await plan!.InProcess!(null, default);

        Assert.Equal(exit, result!.ExitCode);
        Assert.Equal(error ?? "", result.Error);
        // Exit 0 may only have started the download: the update is not final, so it is not called a failure when the version has not changed yet.
        Assert.True(plan.Background);
        Assert.False(plan.InProcessWaits);
    }

    [Fact]
    public async Task ThunderbirdsExitCodeIsExplainedWithItsOwnName()
    {
        var (plan, _) = await Native([PF + @"\Mozilla Thunderbird\thunderbird.exe"], new Recorder(21)).PlanAsync(App("Mozilla.Thunderbird"), false, default);
        var result = await plan!.InProcess!(null, default);
        Assert.Equal("Thunderbird is currently open, so its background updater could not apply the update. Close Thunderbird and try again.", result!.Error);
    }
}
