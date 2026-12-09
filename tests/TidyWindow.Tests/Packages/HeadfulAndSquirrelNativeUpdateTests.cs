using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// The apps that update themselves in the person's own profile: Squirrel.Windows apps (<c>Update.exe --processStart</c>; Discord, GitHub Desktop, Slack, Postman, Figma by their WinGet ids, any other by its
/// <c>Update.exe --uninstall</c> entry) and the headful self-updaters (Vivaldi, Spotify, Signal, Notion, Telegram, Obsidian, Bitwarden, Zoom, 1Password, Git for Windows). A program outside Program Files is trusted by its
/// signature, never by its location, and never while TidyWindow has administrator rights.
/// </summary>
public sealed class HeadfulAndSquirrelNativeUpdateTests
{
    private const string PF = @"C:\Program Files";
    private const string X86 = @"C:\Program Files (x86)";
    private const string Local = @"C:\Users\x\AppData\Local";
    private const string Roaming = @"C:\Users\x\AppData\Roaming";

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public Func<string, IReadOnlyList<string>> Running { get; set; } = _ => [];
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => throw new InvalidOperationException("Nothing may be closed: Discord would drop a voice call.");
        public string ReadHead(string path, int bytes) => "";
        public IReadOnlyList<string> RunningProgramsIn(string folder) => Running(folder);
    }

    private sealed class Recorder(int exitCode = 0) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(new CommandResult(exitCode, "started", ""));
        }
    }

    private sealed class NoRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Planning must not run anything.");
    }

    private static readonly Dictionary<string, string[]> Nothing = [];

    private static NativeUpdate Native(IEnumerable<string> existing, Func<string, (InstallerSignature, string)>? verify = null, bool admin = false, Func<string, bool>? link = null,
        Dictionary<string, string[]>? subFolders = null, Dictionary<string, string[]>? files = null, ICommandRunner? runner = null, Func<string, IReadOnlyList<string>>? running = null)
    {
        var folders = new Dictionary<string, string[]>(subFolders ?? Nothing, StringComparer.OrdinalIgnoreCase);
        var programs = new Dictionary<string, string[]>(files ?? Nothing, StringComparer.OrdinalIgnoreCase);
        return new(runner ?? new NoRunner(), new Host { IsAdministrator = admin, Running = running ?? (_ => []) })
        {
            ProgramFiles = PF, ProgramFilesX86 = X86, CommonProgramFiles = PF + @"\Common Files", LocalAppData = Local, AppData = Roaming,
            FileExists = existing.ToHashSet(StringComparer.OrdinalIgnoreCase).Contains, FolderExists = _ => true,
            SubFolders = folder => folders.TryGetValue(folder, out var found) ? found : [],
            Files = folder => programs.TryGetValue(folder, out var found) ? found : [],
            // Only Program Files is a place the account cannot change; the profile and any other drive are not.
            ProtectedProblem = path => path.StartsWith(PF, StringComparison.OrdinalIgnoreCase) ? null : "it is in a folder this account can change.",
            IsLink = link ?? (_ => false),
            Verify = verify ?? (_ => (InstallerSignature.Valid, "Someone"))
        };
    }

    private static Func<string, (InstallerSignature, string)> SignedBy(string signer, InstallerSignature signature = InstallerSignature.Valid) => _ => (signature, signer);

    private static ManagedPackage App(string id, string? location = null, string? uninstall = null, string? publisher = null, string name = "")
        => new(ManagerKind.Winget, id, name.Length > 0 ? name : id, "1.0.0", InstallLocation: location, Publisher: publisher, UninstallString: uninstall);

    // ---- Which apps have an updater of their own ----

    [Theory]
    [InlineData("Discord.Discord")]
    [InlineData("Discord.Discord.PTB")]
    [InlineData("Discord.Discord.Canary")]
    [InlineData("GitHub.GitHubDesktop")]
    [InlineData("SlackTechnologies.Slack")]
    [InlineData("Postman.Postman")]
    [InlineData("Figma.Figma")]
    [InlineData("Vivaldi.Vivaldi")]
    [InlineData("Vivaldi.Vivaldi.Snapshot")]
    [InlineData("Spotify.Spotify")]
    [InlineData("OpenWhisperSystems.Signal")]
    [InlineData("Notion.Notion")]
    [InlineData("Telegram.TelegramDesktop")]
    [InlineData("Obsidian.Obsidian")]
    [InlineData("Bitwarden.Bitwarden")]
    [InlineData("Zoom.Zoom")]
    [InlineData("AgileBits.1Password")]
    [InlineData("Git.Git")]
    [InlineData("Anysphere.Cursor")]
    [InlineData("Codeium.Windsurf")]
    public void TheKnownSelfUpdatingAppsAreMatchedByTheirWingetIdAlone(string id)
    {
        Assert.True(NativeUpdate.Handles(id));
        Assert.True(NativeUpdate.Handles(App(id)));
        Assert.True(App(id).HasNativeUpdater);
    }

    [Theory]
    [InlineData("Discord.Discord.Nightly")]
    [InlineData("Spotify.Spotify.Beta")]
    [InlineData("Git.Git.Preview")]
    [InlineData("Linear.Linear")]
    public void AnythingElseIsNotKnownByItsIdAlone(string id)
    {
        Assert.False(NativeUpdate.Handles(id));
        Assert.False(NativeUpdate.Handles(App(id)));
    }

    [Theory]
    [InlineData(@"""C:\Users\x\AppData\Local\Linear\Update.exe"" --uninstall -s", true)]
    [InlineData(@"""C:\Users\x\AppData\Local\Linear\update.exe"" --UNINSTALL", true)]
    [InlineData(@"C:\Users\x\AppData\Local\Loom\Update.exe --uninstall -s", true)]
    [InlineData(@"C:\Users\x\AppData\Local\My Tool\Update.exe --uninstall", true)]
    [InlineData(@"""C:\Users\x\AppData\Local\Linear\Update.exe"" --processStart Linear.exe", false)]
    [InlineData(@"""C:\Users\x\AppData\Local\Linear\Update.exe""", false)]
    [InlineData(@"""C:\Users\x\AppData\Local\Linear\unins000.exe"" /SILENT", false)]
    [InlineData(@"C:\Users\x\AppData\Local\Linear\NotUpdate.exe --uninstall", false)]
    [InlineData(@"""C:\Users\x\AppData\Local\Linear\Update.exe --uninstall", false)]
    [InlineData(@"C:\Users\x\AppData\Local\Linear\Update.exe.bak --uninstall", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AnySquirrelAppIsRecognisedByTheUpdateExeCommandOfItsUninstallEntry(string? uninstall, bool expected)
    {
        var app = App(@"ARP\User\X64\Linear", uninstall: uninstall);
        Assert.Equal(expected, NativeUpdate.IsSquirrel(app));
        Assert.Equal(expected, NativeUpdate.Handles(app));
        Assert.Equal(expected, app.HasNativeUpdater);
    }

    [Fact]
    public void OnlyAWingetListedProgramThatIsNeitherAStoreAppNorPortableCountsAsASquirrelApp()
    {
        const string Uninstall = @"""C:\Users\x\AppData\Local\Linear\Update.exe"" --uninstall -s";
        Assert.True(App("Linear.Linear", uninstall: Uninstall).HasNativeUpdater);
        Assert.False(new ManagedPackage(ManagerKind.Chocolatey, "linear", "Linear", "1", UninstallString: Uninstall).HasNativeUpdater);
        Assert.False(new ManagedPackage(ManagerKind.Scoop, "linear", "Linear", "1", UninstallString: Uninstall).HasNativeUpdater);
        Assert.False(App(@"MSIX\Linear_1.0_x64__abc", uninstall: Uninstall).HasNativeUpdater);
        Assert.False(App(@"PORTABLE\Linear", uninstall: Uninstall).HasNativeUpdater);
        Assert.False(App("Linear.Linear").HasNativeUpdater);
    }

    [Fact]
    public async Task AnAppThatIsNotASquirrelAppAndHasNoKnownUpdaterGetsNoPlanAndNoNote()
    {
        var (plan, note) = await Native([]).PlanAsync(App("Some.App", uninstall: @"""C:\Some\unins000.exe"" /SILENT"), false, default);
        Assert.Null(plan);
        Assert.Null(note);
    }

    // ---- Squirrel apps TidyWindow knows by id ----

    [Theory]
    [InlineData("GitHub.GitHubDesktop", "GitHubDesktop", "GitHubDesktop.exe", "GitHub, Inc.", "GitHub")]
    [InlineData("SlackTechnologies.Slack", "slack", "slack.exe", "Slack Technologies, LLC", "Slack Technologies")]
    [InlineData("SlackTechnologies.Slack", "slack", "slack.exe", "Salesforce, Inc.", "Salesforce")]
    [InlineData("Postman.Postman", "Postman", "Postman.exe", "Postman, Inc.", "Postman")]
    [InlineData("Figma.Figma", "Figma", "Figma.exe", "Figma, Inc.", "Figma")]
    public async Task AKnownSquirrelAppIsUpdatedByItsOwnSignedUpdateExeThatThenStartsIt(string id, string folder, string exe, string signer, string publisher)
    {
        var update = $@"{Local}\{folder}\Update.exe";
        var (plan, note) = await Native([update], SignedBy(signer)).PlanAsync(App(id), interactive: false, default);

        Assert.Null(note);
        Assert.NotNull(plan);
        Assert.Equal(update, plan.FileName);
        Assert.Equal(["--processStart", exe], plan.Arguments);
        Assert.False(plan.Elevate);
        Assert.True(plan.Background);
        // In the person's profile, so the signature is held and checked again right before it starts.
        Assert.Equal(publisher, plan.SignedBy);
        Assert.Null(plan.InProcess);
    }

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Discord\app-1.0.9272", @"C:\Users\x\AppData\Local\Discord\Update.exe")]
    [InlineData(@"C:\Users\x\AppData\Local\Discord\app-1.0.9272\", @"C:\Users\x\AppData\Local\Discord\Update.exe")]
    [InlineData(@"""D:\Apps\Discord\app-1.0.9272""", @"D:\Apps\Discord\Update.exe")]
    [InlineData(@"D:\Apps\Discord", @"D:\Apps\Discord\Update.exe")]
    public async Task TheFolderTheRegistryNamesOrItsParentHoldsUpdateExe(string location, string update)
    {
        // Only the one Update.exe exists: the entry often names app-1.0.xxxx, and Update.exe is in the folder above it.
        var (plan, note) = await Native([update], SignedBy("Discord Inc.")).PlanAsync(App("Discord.Discord", location), false, default);

        Assert.Null(note);
        Assert.Equal(update, plan!.FileName);
        Assert.Equal(["--processStart", "Discord.exe"], plan.Arguments);
    }

    [Fact]
    public async Task UpdateExeNextToTheRegistryFolderIsPreferredOverTheStandardFolder()
    {
        var own = @"D:\Apps\Discord\Update.exe";
        var (plan, _) = await Native([own, $@"{Local}\Discord\Update.exe"], SignedBy("Discord Inc.")).PlanAsync(App("Discord.Discord", @"D:\Apps\Discord\app-1.0.9272"), false, default);
        Assert.Equal(own, plan!.FileName);
    }

    [Fact]
    public async Task AMissingUpdateExeLeavesTheKnownSquirrelAppToWinget()
    {
        var (plan, note) = await Native([]).PlanAsync(App("SlackTechnologies.Slack"), false, default);
        Assert.Null(plan);
        Assert.Contains("Slack", note);
        Assert.Contains("was not found", note);
        Assert.Contains("WinGet", note);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "")]
    [InlineData(InstallerSignature.Revoked, "Discord Inc.")]
    [InlineData(InstallerSignature.Unchecked, "Discord Inc.")]
    [InlineData(InstallerSignature.Invalid, "Discord Inc.")]
    [InlineData(InstallerSignature.Valid, "Somebody Else Ltd.")]
    [InlineData(InstallerSignature.Valid, "")]
    public async Task AKnownSquirrelUpdaterThatIsNotValidlySignedByTheAppsPublisherIsNeverRun(InstallerSignature signature, string signer)
    {
        var update = $@"{Local}\Discord\Update.exe";
        var (plan, note) = await Native([update], SignedBy(signer, signature)).PlanAsync(App("Discord.Discord"), false, default);
        Assert.Null(plan);
        Assert.Contains("TidyWindow did not run", note);
        Assert.Contains("WinGet instead", note);
    }

    [Fact]
    public async Task AKnownSquirrelUpdaterInTheProfileIsNeverRunByAnAdministratorOrWhenItIsALink()
    {
        var update = $@"{Local}\Discord\Update.exe";
        Assert.Null((await Native([update], SignedBy("Discord Inc."), admin: true).PlanAsync(App("Discord.Discord"), false, default)).Plan);
        var (plan, note) = await Native([update], SignedBy("Discord Inc."), link: path => path == update).PlanAsync(App("Discord.Discord"), false, default);
        Assert.Null(plan);
        Assert.Contains("link", note);
    }

    // ---- Discord: updated by being started cold ----

    private static readonly string[] DiscordIds = ["Discord.Discord", "Discord.Discord.PTB", "Discord.Discord.Canary", "Discord.Discord.x86", "Discord.Discord.x64", "Discord.Discord.arm64", "Discord.Discord.PTB.arm64",
        @"ARP\User\X64\Discord", @"ARP\User\X64\DiscordPTB", @"ARP\Machine\X86\DiscordCanary"];

    [Fact]
    public void EveryDiscordIdIsHandledAndNothingLikeItIs()
    {
        foreach (var id in DiscordIds) { Assert.True(NativeUpdate.Handles(id), id); Assert.True(App(id).HasNativeUpdater, id); }
        foreach (var id in new[] { "Discord.Discord.Nightly", "Discord.Discord.PTB.Canary", "Discord.Discord.PTB.Nightly", @"ARP\User\X64\DiscordNightly", @"ARP\User\X64\Discord Helper", "Discord.Other" })
        { Assert.False(NativeUpdate.Handles(id), id); Assert.False(App(id).HasNativeUpdater, id); }
    }

    [Theory]
    [InlineData("Discord.Discord", "Discord", "Discord.exe", "Discord’s own updater")]
    [InlineData("Discord.Discord.PTB", "DiscordPTB", "DiscordPTB.exe", "Discord PTB’s own updater")]
    [InlineData("Discord.Discord.Canary", "DiscordCanary", "DiscordCanary.exe", "Discord Canary’s own updater")]
    [InlineData("Discord.Discord.x86", "Discord", "Discord.exe", "Discord’s own updater")]
    [InlineData("Discord.Discord.PTB.arm64", "DiscordPTB", "DiscordPTB.exe", "Discord PTB’s own updater")]
    [InlineData(@"ARP\User\X64\Discord", "Discord", "Discord.exe", "Discord’s own updater")]
    [InlineData(@"ARP\User\X64\DiscordPTB", "DiscordPTB", "DiscordPTB.exe", "Discord PTB’s own updater")]
    [InlineData(@"ARP\Machine\X86\DiscordCanary", "DiscordCanary", "DiscordCanary.exe", "Discord Canary’s own updater")]
    public async Task DiscordsLauncherInTheChannelsFolderIsPreferredToUpdateExeAndStartedWithoutArguments(string id, string folderName, string exe, string engine)
    {
        var launcher = $@"{Local}\{folderName}\{exe}";
        var (plan, note) = await Native([$@"{Local}\{folderName}\Update.exe", launcher], SignedBy("Discord Inc.")).PlanAsync(App(id), interactive: false, default);

        Assert.Null(note);
        Assert.NotNull(plan);
        Assert.Equal((engine, launcher), (plan.Engine, plan.FileName));
        Assert.Empty(plan.Arguments);
        Assert.False(plan.Elevate);
        Assert.True(plan.Background);
        // Started cold, it updates in the background and the window shows: the version has not changed when the launcher returns.
        Assert.False(plan.InProcessWaits);
        Assert.NotNull(plan.InProcess);
        // In the person's profile, so the signature is held and checked again right before it starts.
        Assert.Equal("Discord Inc.", plan.SignedBy);
    }

    [Theory]
    [InlineData("Discord.Discord", "Discord", "Discord.exe")]
    [InlineData("Discord.Discord.PTB", "DiscordPTB", "DiscordPTB.exe")]
    [InlineData("Discord.Discord.Canary", "DiscordCanary", "DiscordCanary.exe")]
    public async Task WithoutALauncherInTheFolderDiscordIsStartedThroughSquirrelsUpdateExe(string id, string folderName, string exe)
    {
        var update = $@"{Local}\{folderName}\Update.exe";
        var (plan, note) = await Native([update], SignedBy("Discord Inc.")).PlanAsync(App(id), false, default);

        Assert.Null(note);
        Assert.Equal(update, plan!.FileName);
        Assert.Equal(["--processStart", exe], plan.Arguments);
        Assert.Equal("Discord Inc.", plan.SignedBy);
        Assert.NotNull(plan.InProcess);
        Assert.False(plan.InProcessWaits);
    }

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Discord\app-1.0.9272", @"C:\Users\x\AppData\Local\Discord")]
    [InlineData(@"C:\Users\x\AppData\Local\Discord\app-1.0.9272\", @"C:\Users\x\AppData\Local\Discord")]
    [InlineData(@"""D:\Apps\Discord\app-1.0.9272""", @"D:\Apps\Discord")]
    [InlineData(@"D:\Apps\Discord", @"D:\Apps\Discord")]
    public async Task TheLauncherIsInTheFolderTheRegistryNamesOrAboveItsVersionFolderNeverInsideIt(string location, string root)
    {
        // The client itself (Discord.exe in app-<version>) is not the launcher: started, it only hands over to a running copy or opens the version it is.
        var launcher = root + @"\Discord.exe";
        var (plan, note) = await Native([launcher, root + @"\app-1.0.9272\Discord.exe", root + @"\app-1.0.9272\Update.exe"], SignedBy("Discord Inc.")).PlanAsync(App("Discord.Discord", location), false, default);

        Assert.Null(note);
        Assert.Equal(launcher, plan!.FileName);
        Assert.Empty(plan.Arguments);
    }

    [Fact]
    public async Task ALauncherNextToTheRegistryFolderIsPreferredOverTheStandardFolder()
    {
        var own = @"D:\Apps\Discord\Discord.exe";
        var (plan, _) = await Native([own, $@"{Local}\Discord\Discord.exe"], SignedBy("Discord Inc.")).PlanAsync(App("Discord.Discord", @"D:\Apps\Discord\app-1.0.9272"), false, default);
        Assert.Equal(own, plan!.FileName);
    }

    [Fact]
    public async Task WithNeitherALauncherNorUpdateExeDiscordIsLeftToWinget()
    {
        // Only the client inside a version folder exists.
        var (plan, note) = await Native([$@"{Local}\Discord\app-1.0.9272\Discord.exe"]).PlanAsync(App("Discord.Discord"), false, default);
        Assert.Null(plan);
        Assert.Contains("Discord", note);
        Assert.Contains("was not found", note);
        Assert.Contains("WinGet", note);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "")]
    [InlineData(InstallerSignature.Revoked, "Discord Inc.")]
    [InlineData(InstallerSignature.Unchecked, "Discord Inc.")]
    [InlineData(InstallerSignature.Invalid, "Discord Inc.")]
    [InlineData(InstallerSignature.Valid, "Somebody Else Ltd.")]
    [InlineData(InstallerSignature.Valid, "")]
    public async Task ADiscordLauncherThatIsNotValidlySignedByDiscordIsNeverRun(InstallerSignature signature, string signer)
    {
        var (plan, note) = await Native([$@"{Local}\Discord\Discord.exe"], SignedBy(signer, signature)).PlanAsync(App("Discord.Discord"), false, default);
        Assert.Null(plan);
        Assert.Contains("TidyWindow did not run", note);
        Assert.Contains("WinGet instead", note);
    }

    [Fact]
    public async Task ADiscordLauncherInTheProfileIsNeverRunByAnAdministratorOrWhenItIsALink()
    {
        var launcher = $@"{Local}\Discord\Discord.exe";
        Assert.Null((await Native([launcher], SignedBy("Discord Inc."), admin: true).PlanAsync(App("Discord.Discord"), false, default)).Plan);
        var (plan, note) = await Native([launcher], SignedBy("Discord Inc."), link: path => path == launcher).PlanAsync(App("Discord.Discord"), false, default);
        Assert.Null(plan);
        Assert.Contains("link", note);
    }

    [Fact]
    public async Task DiscordThatIsRunningIsNotStartedAgainAndNothingIsClosed()
    {
        // A second start only hands over to the running copy (which never looks for an update), so it would change nothing; the tray icon counts as running.
        var runner = new Recorder();
        var asked = new List<string>();
        var native = Native([$@"{Local}\Discord\Discord.exe"], SignedBy("Discord Inc."), runner: runner, running: folder => { asked.Add(folder); return ["Discord.exe", "Discord.exe"]; });
        var (plan, _) = await native.PlanAsync(App("Discord.Discord", $@"{Local}\Discord\app-1.0.9272"), false, default);

        var result = await plan!.InProcess!(null, default);

        Assert.Equal(-1, result!.ExitCode);
        Assert.Equal("", result.Output);
        Assert.Contains("Discord is currently running (including in the system tray)", result.Error);
        Assert.Contains("Quit Discord completely from the tray icon and try updating again.", result.Error);
        Assert.Empty(runner.Commands);
        // The folder asked about is the channel's own, not the version folder inside it.
        Assert.Equal([$@"{Local}\Discord"], asked);
    }

    [Theory]
    [InlineData("Discord.Discord", "Discord", "DiscordPTB")]
    [InlineData("Discord.Discord.PTB", "DiscordPTB", "DiscordCanary")]
    [InlineData("Discord.Discord.Canary", "DiscordCanary", "Discord")]
    public async Task OnlyTheSameChannelsRunningCopyBlocksTheUpdate(string id, string folderName, string otherFolder)
    {
        var runner = new Recorder();
        var channelRoot = $@"{Local}\{folderName}";
        Func<string, IReadOnlyList<string>> running = folder => folder.Equals($@"{Local}\{otherFolder}", StringComparison.OrdinalIgnoreCase) ? ["Other.exe"] : [];
        var (plan, _) = await Native([$@"{channelRoot}\{(folderName + ".exe")}"], SignedBy("Discord Inc."), runner: runner, running: running).PlanAsync(App(id), false, default);

        var result = await plan!.InProcess!(null, default);

        Assert.Equal(0, result!.ExitCode);
        Assert.Equal(channelRoot + @"\" + folderName + ".exe", Assert.Single(runner.Commands).FileName);
    }

    [Fact]
    public async Task DiscordThatIsNotRunningIsStartedColdThroughItsLauncher()
    {
        var runner = new Recorder();
        var launcher = $@"{Local}\Discord\Discord.exe";
        var (plan, _) = await Native([launcher], SignedBy("Discord Inc."), runner: runner).PlanAsync(App("Discord.Discord"), false, default);
        var progress = new Progress<CommandOutput>();

        var result = await plan!.InProcess!(progress, default);

        Assert.Equal(0, result!.ExitCode);
        var command = Assert.Single(runner.Commands);
        Assert.Equal(launcher, command.FileName);
        Assert.Empty(command.Arguments);
        Assert.True(command.MayShowInstaller);
        Assert.False(command.Elevate);
        Assert.Same(progress, command.Progress);
    }

    [Fact]
    public async Task DiscordThatIsNotRunningIsStartedThroughUpdateExeWhenThatIsAllThereIs()
    {
        var runner = new Recorder();
        var update = $@"{Local}\DiscordPTB\Update.exe";
        var (plan, _) = await Native([update], SignedBy("Discord Inc."), runner: runner).PlanAsync(App("Discord.Discord.PTB"), false, default);

        await plan!.InProcess!(null, default);

        var command = Assert.Single(runner.Commands);
        Assert.Equal(update, command.FileName);
        Assert.Equal(["--processStart", "DiscordPTB.exe"], command.Arguments);
    }

    // ---- Any other Squirrel app, found by its uninstall entry ----

    private const string LinearRoot = Local + @"\Linear";
    private const string LinearUpdate = LinearRoot + @"\Update.exe";
    private const string LinearNewest = LinearRoot + @"\app-1.0.12";
    private const string LinearUninstall = @"""" + LinearUpdate + @""" --uninstall -s";

    private static ManagedPackage Linear(string? publisher = "Linear Orbit, Inc.", string uninstall = LinearUninstall) =>
        App(@"ARP\User\X64\Linear", uninstall: uninstall, publisher: publisher, name: "Linear");

    private static Dictionary<string, string[]> LinearFolders() => new() { [LinearRoot] = [LinearRoot + @"\app-1.0.5", LinearNewest, LinearRoot + @"\packages"] };

    private static Dictionary<string, string[]> Programs(params string[] names) => new() { [LinearNewest] = [.. names.Select(x => LinearNewest + @"\" + x)] };

    [Fact]
    public async Task AnyOtherSquirrelAppIsUpdatedThroughUpdateExeStartingTheProgramOfItsNewestVersionFolder()
    {
        var (plan, note) = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(), files: Programs("Linear.exe"))
            .PlanAsync(Linear(), interactive: false, default);

        Assert.Null(note);
        Assert.NotNull(plan);
        Assert.Equal("Linear’s own updater", plan.Engine);
        Assert.Equal(LinearUpdate, plan.FileName);
        Assert.Equal(["--processStart", "Linear.exe"], plan.Arguments);
        Assert.False(plan.Elevate);
        Assert.True(plan.Background);
        Assert.Equal("Linear Orbit, Inc.", plan.SignedBy);
    }

    [Fact]
    public async Task TheNewestVersionFolderIsTheOneByNumberNotByName()
    {
        // 1.0.12 is newer than 1.0.5 although "app-1.0.5" sorts after "app-1.0.12" as text.
        var looked = new List<string>();
        var native = Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(), files: Programs("Linear.exe"));
        var spying = new NativeUpdate(new NoRunner(), new Host())
        {
            ProgramFiles = PF, LocalAppData = Local, AppData = Roaming, FileExists = native.FileExists, FolderExists = _ => true, SubFolders = native.SubFolders,
            Files = folder => { looked.Add(folder); return native.Files(folder); }, ProtectedProblem = native.ProtectedProblem, IsLink = _ => false, Verify = native.Verify
        };
        var (plan, _) = await spying.PlanAsync(Linear(), false, default);
        Assert.NotNull(plan);
        Assert.Equal([LinearNewest], looked);
    }

    [Fact]
    public async Task HelperProgramsAreSkippedAndTheOneNamedLikeTheAppIsStarted()
    {
        var (plan, _) = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(),
            files: Programs("Update.exe", "Squirrel.exe", "unins000.exe", "crashpad_handler.exe", "LinearHelper.exe", "elevate.exe", "chrome_stub.exe", "linear-updater.exe", "Linear.exe", "other.exe"))
            .PlanAsync(Linear(), false, default);
        Assert.Equal(["--processStart", "Linear.exe"], plan!.Arguments);
    }

    [Fact]
    public async Task TheOnlyProgramLeftAfterTheHelpersAreSkippedIsTheAppEvenWithAnotherName()
    {
        var (plan, _) = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(), files: Programs("Update.exe", "crashpad_handler.exe", "Lin-Ear App.exe"))
            .PlanAsync(Linear(), false, default);
        Assert.Equal(["--processStart", "Lin-Ear App.exe"], plan!.Arguments);
    }

    [Fact]
    public async Task TheFolderNameOfTheSquirrelInstallStandsInWhenTheEntrysNameDiffers()
    {
        var app = App(@"ARP\User\X64\Linear Desktop", uninstall: LinearUninstall, publisher: "Linear Orbit, Inc.", name: "Linear Desktop Beta");
        var (plan, _) = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(), files: Programs("linear.exe", "tool.exe")).PlanAsync(app, false, default);
        Assert.Equal(["--processStart", "linear.exe"], plan!.Arguments);
    }

    [Theory]
    [InlineData(new string[0], "No program of Linear")]
    [InlineData(new[] { "alpha.exe", "beta.exe" }, "could not be told apart")]
    [InlineData(new[] { "Update.exe", "crashpad_handler.exe" }, "No program of Linear")]
    public async Task NoProgramOrSeveralThatCannotBeToldApartLeavesTheAppToWinget(string[] names, string reason)
    {
        var (plan, note) = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(), files: Programs(names)).PlanAsync(Linear(), false, default);
        Assert.Null(plan);
        Assert.Contains(reason, note);
        Assert.Contains("WinGet", note);
    }

    [Fact]
    public async Task WithoutAVersionFolderOrWithoutUpdateExeOnDiskTheAppIsLeftToWinget()
    {
        var (none, noFolder) = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc.")).PlanAsync(Linear(), false, default);
        Assert.Null(none);
        Assert.Contains("app-<version>", noFolder);

        var (missing, noUpdate) = await Native([], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(), files: Programs("Linear.exe")).PlanAsync(Linear(), false, default);
        Assert.Null(missing);
        Assert.Contains("was not found", noUpdate);

        var (relative, _) = await Native([@"Linear\Update.exe"], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(), files: Programs("Linear.exe"))
            .PlanAsync(Linear(uninstall: @"""Linear\Update.exe"" --uninstall -s"), false, default);
        Assert.Null(relative);
    }

    [Theory]
    [InlineData("update-unsigned", "not signed")]
    [InlineData("app-unsigned", "Linear.exe is not trusted")]
    [InlineData("app-revoked", "revoked")]
    [InlineData("different-signers", "is signed by")]
    [InlineData("update-blank", "could not be read")]
    [InlineData("not-the-publisher", "the publisher of Linear")]
    public async Task BothFilesMustBeValidlySignedByTheSameCompanyThatTheEntryNames(string problem, string expected)
    {
        Func<string, (InstallerSignature, string)> verify = problem switch
        {
            "update-unsigned" => path => path.EndsWith("Update.exe") ? (InstallerSignature.Unsigned, "") : (InstallerSignature.Valid, "Linear Orbit, Inc."),
            "app-unsigned" => path => path.EndsWith("Update.exe") ? (InstallerSignature.Valid, "Linear Orbit, Inc.") : (InstallerSignature.Unsigned, ""),
            "app-revoked" => path => path.EndsWith("Update.exe") ? (InstallerSignature.Valid, "Linear Orbit, Inc.") : (InstallerSignature.Revoked, "Linear Orbit, Inc."),
            "different-signers" => path => path.EndsWith("Update.exe") ? (InstallerSignature.Valid, "Linear Orbit, Inc.") : (InstallerSignature.Valid, "Mallory Software"),
            "update-blank" => path => path.EndsWith("Update.exe") ? (InstallerSignature.Valid, "") : (InstallerSignature.Valid, "Linear Orbit, Inc."),
            // Both files signed by the same company, but not the one the uninstall entry names as the app's publisher.
            _ => path => (InstallerSignature.Valid, "Mallory Software")
        };
        var (plan, note) = await Native([LinearUpdate], verify, subFolders: LinearFolders(), files: Programs("Linear.exe")).PlanAsync(Linear(), false, default);
        Assert.Null(plan);
        Assert.Contains(expected, note);
        Assert.Contains("WinGet instead", note);
    }

    [Fact]
    public async Task WithoutAPublisherInTheEntryTheTwoFilesAgreeingWithEachOtherIsEnough()
    {
        foreach (var publisher in new string?[] { null, "", "  ", "N/A" })
        {
            var (plan, note) = await Native([LinearUpdate], SignedBy("Whoever Inc."), subFolders: LinearFolders(), files: Programs("Linear.exe")).PlanAsync(Linear(publisher), false, default);
            Assert.Null(note);
            Assert.Equal("Whoever Inc.", plan!.SignedBy);
        }
    }

    [Fact]
    public async Task AGenericSquirrelCopyInTheProfileIsNeverRunByAnAdministratorOrWhenEitherFileIsALink()
    {
        Dictionary<string, string[]> folders = LinearFolders(), programs = Programs("Linear.exe");
        var admin = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), admin: true, subFolders: folders, files: programs).PlanAsync(Linear(), false, default);
        Assert.Null(admin.Plan);
        Assert.Contains("administrator", admin.Note);

        var updateLink = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), link: path => path == LinearUpdate, subFolders: folders, files: programs).PlanAsync(Linear(), false, default);
        Assert.Null(updateLink.Plan);
        Assert.Contains("link", updateLink.Note);

        var appLink = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), link: path => path.EndsWith("Linear.exe"), subFolders: folders, files: programs).PlanAsync(Linear(), false, default);
        Assert.Null(appLink.Plan);
        Assert.Contains("Linear.exe is a link", appLink.Note);
    }

    [Fact]
    public async Task AGenericSquirrelAppInAProtectedFolderIsTrustedByItsPlaceAfterBothSignaturesAgree()
    {
        var update = PF + @"\Linear\Update.exe";
        var newest = PF + @"\Linear\app-2.0.0";
        var folders = new Dictionary<string, string[]> { [PF + @"\Linear"] = [newest] };
        var programs = new Dictionary<string, string[]> { [newest] = [newest + @"\Linear.exe"] };
        var app = Linear(uninstall: $@"""{update}"" --uninstall -s");

        // Neither the administrator rule nor the link rule applies there, and nothing has to be held.
        var (plan, note) = await Native([update], SignedBy("Linear Orbit, Inc."), admin: true, link: _ => true, subFolders: folders, files: programs).PlanAsync(app, false, default);
        Assert.Null(note);
        Assert.Equal(update, plan!.FileName);
        Assert.Null(plan.SignedBy);
        // The signatures are still compared.
        Func<string, (InstallerSignature, string)> mixed = path => (InstallerSignature.Valid, path.EndsWith("Update.exe") ? "Linear Orbit, Inc." : "Mallory Software");
        Assert.Null((await Native([update], mixed, subFolders: folders, files: programs).PlanAsync(app, false, default)).Plan);
    }

    [Fact]
    public async Task AHeldGenericSquirrelUpdaterThatHasGoneCannotBeLockedAndIsNotRun()
    {
        var (plan, _) = await Native([LinearUpdate], SignedBy("Linear Orbit, Inc."), subFolders: LinearFolders(), files: Programs("Linear.exe")).PlanAsync(Linear(), false, default);
        // The file is in the profile, so it is held while it runs; a file that is not there cannot be locked.
        var (hold, problem) = Native([]).Hold(plan!);
        Assert.Null(hold);
        Assert.NotNull(problem);
    }

    // ---- Headful self-updaters ----

    [Theory]
    [InlineData("Vivaldi.Vivaldi", PF + @"\Vivaldi\Application\update_notifier.exe", "Vivaldi Technologies AS", "--auto-check", false)]
    [InlineData("Vivaldi.Vivaldi", Local + @"\Vivaldi\Application\update_notifier.exe", "Vivaldi Technologies AS", "--auto-check", true)]
    [InlineData("Vivaldi.Vivaldi.Snapshot", PF + @"\Vivaldi Snapshot\Application\update_notifier.exe", "Vivaldi Technologies AS", "--auto-check", false)]
    [InlineData("Vivaldi.Vivaldi.Snapshot", Local + @"\Vivaldi Snapshot\Application\update_notifier.exe", "Vivaldi Technologies AS", "--auto-check", true)]
    [InlineData("Spotify.Spotify", Roaming + @"\Spotify\Spotify.exe", "Spotify AB", "", true)]
    [InlineData("OpenWhisperSystems.Signal", Local + @"\Programs\signal-desktop\Signal.exe", "Signal Messenger, LLC", "", true)]
    [InlineData("Notion.Notion", Local + @"\Programs\Notion\Notion.exe", "Notion Labs, Inc.", "", true)]
    [InlineData("Telegram.TelegramDesktop", Roaming + @"\Telegram Desktop\Telegram.exe", "Telegram FZ-LLC", "", true)]
    [InlineData("Telegram.TelegramDesktop", PF + @"\Telegram Desktop\Telegram.exe", "Telegram FZ-LLC", "", false)]
    [InlineData("Obsidian.Obsidian", Local + @"\Programs\Obsidian\Obsidian.exe", "Dynalist Inc.", "", true)]
    [InlineData("Obsidian.Obsidian", Local + @"\Obsidian\Obsidian.exe", "Obsidian", "", true)]
    [InlineData("Obsidian.Obsidian", PF + @"\Obsidian\Obsidian.exe", "Dynalist Inc.", "", false)]
    [InlineData("Bitwarden.Bitwarden", Local + @"\Programs\Bitwarden\Bitwarden.exe", "Bitwarden Inc.", "", true)]
    [InlineData("Zoom.Zoom", Roaming + @"\Zoom\bin\Zoom.exe", "Zoom Communications, Inc.", "", true)]
    [InlineData("Zoom.Zoom", Roaming + @"\Zoom\bin\Zoom.exe", "Zoom Video Communications, Inc.", "", true)]
    [InlineData("Zoom.Zoom", PF + @"\Zoom\bin\Zoom.exe", "Zoom Video Communications, Inc.", "", false)]
    [InlineData("Zoom.Zoom", X86 + @"\Zoom\bin\Zoom.exe", "Zoom Video Communications, Inc.", "", false)]
    [InlineData("AgileBits.1Password", Local + @"\1Password\app\8\1Password.exe", "AgileBits Inc.", "", true)]
    [InlineData("AgileBits.1Password", PF + @"\1Password\app\8\1Password.exe", "AgileBits Inc.", "", false)]
    [InlineData("Git.Git", PF + @"\Git\cmd\git.exe", "Johannes Schindelin", "update-git-for-windows --yes", false)]
    [InlineData("Git.Git", Local + @"\Programs\Git\cmd\git.exe", "Johannes Schindelin", "update-git-for-windows --yes", true)]
    [InlineData("Git.Git", Local + @"\Programs\Git\cmd\git.exe", "Git for Windows", "update-git-for-windows --yes", true)]
    public async Task AHeadfulSelfUpdaterIsRunWithItsOwnSwitchesAndAProfileCopyIsTrustedBySignatureOnly(string id, string file, string signer, string arguments, bool inProfile)
    {
        // An unsigned file would be refused anywhere but a protected folder: Program Files needs no signature at all.
        var verify = inProfile ? SignedBy(signer) : SignedBy("", InstallerSignature.Unsigned);
        var (plan, note) = await Native([file], verify).PlanAsync(App(id), interactive: false, default);

        Assert.Null(note);
        Assert.NotNull(plan);
        Assert.Equal(file, plan.FileName);
        Assert.Equal(arguments, string.Join(' ', plan.Arguments));
        Assert.False(plan.Elevate);
        Assert.True(plan.Background);
        Assert.Null(plan.InProcess);
        if (inProfile) Assert.True(NativeUpdate.SamePublisher(signer, plan.SignedBy!));
        else Assert.Null(plan.SignedBy);
    }

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Programs\Git", @"cmd\git.exe", "Git.Git")]
    [InlineData(@"D:\Tools\Vivaldi", @"Application\update_notifier.exe", "Vivaldi.Vivaldi")]
    [InlineData(@"D:\Tools\Vivaldi\Application", "update_notifier.exe", "Vivaldi.Vivaldi")]
    [InlineData(@"D:\Chat\Telegram", "Telegram.exe", "Telegram.TelegramDesktop")]
    [InlineData(@"D:\Meet\Zoom", @"bin\Zoom.exe", "Zoom.Zoom")]
    [InlineData(@"D:\Meet\Zoom\bin", "Zoom.exe", "Zoom.Zoom")]
    public async Task TheFolderTheRegistryNamesIsLookedInFirst(string location, string relative, string id)
    {
        var file = Path.Combine(location, relative);
        var (plan, note) = await Native([file], SignedBy("Vivaldi Technologies AS Johannes Schindelin Telegram FZ-LLC Zoom Communications")).PlanAsync(App(id, location), false, default);
        Assert.Null(note);
        Assert.Equal(file, plan!.FileName);
    }

    [Fact]
    public async Task TheRegistryFolderComesBeforeTheStandardFolderWhenBothHoldTheProgram()
    {
        var chosen = @"D:\Chat\Telegram\Telegram.exe";
        var (plan, _) = await Native([chosen, Roaming + @"\Telegram Desktop\Telegram.exe"], SignedBy("Telegram FZ-LLC")).PlanAsync(App("Telegram.TelegramDesktop", @"D:\Chat\Telegram"), false, default);
        Assert.Equal(chosen, plan!.FileName);
    }

    [Theory]
    [InlineData("Spotify.Spotify")]
    [InlineData("OpenWhisperSystems.Signal")]
    public async Task AHeadfulAppThatIsNotInstalledWhereItIsKnownToBeIsLeftToWinget(string id)
    {
        var (plan, note) = await Native([]).PlanAsync(App(id), false, default);
        Assert.Null(plan);
        Assert.Contains("was not found", note);
        Assert.Contains("WinGet", note);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "")]
    [InlineData(InstallerSignature.Revoked, "Spotify AB")]
    [InlineData(InstallerSignature.Invalid, "Spotify AB")]
    [InlineData(InstallerSignature.Valid, "Mallory Software")]
    [InlineData(InstallerSignature.Valid, "")]
    public async Task AProfileCopyThatIsNotValidlySignedByTheAppsCompanyIsNeverRun(InstallerSignature signature, string signer)
    {
        var file = Roaming + @"\Spotify\Spotify.exe";
        var (plan, note) = await Native([file], SignedBy(signer, signature)).PlanAsync(App("Spotify.Spotify"), false, default);
        Assert.Null(plan);
        Assert.Contains("TidyWindow did not run", note);
        Assert.Contains("WinGet instead", note);
    }

    [Fact]
    public async Task AProfileCopyIsNeverRunByAnAdministratorOrWhenItIsALinkButProgramFilesIs()
    {
        var file = Local + @"\Programs\Notion\Notion.exe";
        var admin = await Native([file], SignedBy("Notion Labs, Inc."), admin: true).PlanAsync(App("Notion.Notion"), false, default);
        Assert.Null(admin.Plan);
        Assert.Contains("administrator", admin.Note);
        var link = await Native([file], SignedBy("Notion Labs, Inc."), link: _ => true).PlanAsync(App("Notion.Notion"), false, default);
        Assert.Null(link.Plan);
        Assert.Contains("link", link.Note);

        var protectedFile = PF + @"\Git\cmd\git.exe";
        var (plan, _) = await Native([protectedFile], SignedBy("", InstallerSignature.Unsigned), admin: true, link: _ => true).PlanAsync(App("Git.Git"), false, default);
        Assert.Equal(protectedFile, plan!.FileName);
    }

    [Fact]
    public async Task AHeadfulAppsHeldCopyIsCheckedOnceMoreRightBeforeItStarts()
    {
        var file = Path.Combine(Path.GetTempPath(), "tw-headful-" + Guid.NewGuid().ToString("N")[..8], "Spotify.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "x");
        try
        {
            var signer = "Spotify AB";
            var native = new NativeUpdate(new NoRunner(), new Host())
            {
                ProgramFiles = PF, LocalAppData = Local, AppData = Path.GetDirectoryName(Path.GetDirectoryName(file))!, FileExists = File.Exists, FolderExists = _ => true,
                ProtectedProblem = _ => "it is in a folder this account can change.", IsLink = _ => false, Verify = _ => (InstallerSignature.Valid, signer)
            };
            // Spotify's folder is "<AppData>\Spotify": the registry says where the temporary copy is.
            var (plan, note) = await native.PlanAsync(App("Spotify.Spotify", Path.GetDirectoryName(file)), false, default);
            Assert.Null(note);
            Assert.Equal("Spotify AB", plan!.SignedBy);

            var (hold, problem) = native.Hold(plan);
            Assert.Null(problem);
            Assert.NotNull(hold);
            // Nobody can change or delete the file while it is held.
            Assert.ThrowsAny<IOException>(() => File.Delete(file));
            hold.Dispose();

            // Swapped for something signed by someone else after it was chosen: the hold refuses it.
            signer = "Mallory Software";
            var (swapped, why) = native.Hold(plan);
            Assert.Null(swapped);
            Assert.Contains("signature or signer changed", why);
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(file)!, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task AnAppOnAnotherPackageManagerOrFromTheStoreIsNeverGivenTheseUpdaters()
    {
        var native = Native([Roaming + @"\Spotify\Spotify.exe", $@"{Local}\Discord\Update.exe"], SignedBy("Spotify AB Discord Inc."));
        Assert.Null((await native.PlanAsync(new(ManagerKind.Chocolatey, "Spotify.Spotify", "Spotify", "1"), false, default)).Plan);
        Assert.Null((await native.PlanAsync(new(ManagerKind.Winget, @"MSIX\SpotifyAB.SpotifyMusic_1.0_x64__zpdnekdrzrea0", "Spotify", "1"), false, default)).Plan);
        Assert.Null((await native.PlanAsync(App(@"PORTABLE\Discord"), false, default)).Plan);
    }
}
