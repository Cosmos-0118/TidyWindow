using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Tier 1 for apps that keep themselves current from the person's own profile (Roblox, a per-user Chrome): trusted by Authenticode signature and signer, never by location,
/// and never when TidyWindow has administrator rights. Updaters that run with administrator rights still have to be in a folder only administrators can change.
/// </summary>
public sealed class NativeUserUpdateTests : IDisposable
{
    private const string Local = @"C:\Users\x\AppData\Local";
    private const string Versions = Local + @"\Roblox\Versions";
    private const string Folder = Versions + @"\version-abc123";
    private const string X86 = @"C:\Program Files (x86)";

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

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-native-" + Guid.NewGuid().ToString("N"));
    public NativeUserUpdateTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private static NativeUpdate Native(IEnumerable<string> existing, (InstallerSignature, string)? signature = null, bool admin = false, Func<string, bool>? link = null, Func<string, IEnumerable<string>>? subFolders = null) =>
        new(new NoRunner(), new Host { IsAdministrator = admin })
        {
            ProgramFiles = @"C:\Program Files", ProgramFilesX86 = X86, CommonProgramFiles = @"C:\Program Files\Common Files", LocalAppData = Local,
            FileExists = existing.ToHashSet(StringComparer.OrdinalIgnoreCase).Contains, FolderExists = _ => true,
            // Only Program Files is a place the account cannot change; the profile is not.
            ProtectedProblem = path => path.StartsWith(@"C:\Program Files", StringComparison.OrdinalIgnoreCase) ? null : "it is in a folder this account can change.",
            SubFolders = subFolders ?? (parent => parent.Equals(Versions, StringComparison.OrdinalIgnoreCase) ? [Folder] : []),
            IsLink = link ?? (_ => false), Verify = _ => signature ?? (InstallerSignature.Valid, "Roblox Corporation"),
            // The real GoogleUpdate.exe of the PC running the tests is not what these paths mean: these are Omaha 3 updaters.
            IsOmaha4 = _ => false
        };

    private static readonly string[] RobloxFiles = [Folder + @"\RobloxPlayerBeta.exe", Folder + @"\RobloxPlayerInstaller.exe"];
    private static ManagedPackage Player(string id = "Roblox.Roblox", string? location = null) => new(ManagerKind.Winget, id, "Roblox Player", "0.749.0.7491426", InstallLocation: location);

    [Theory]
    [InlineData("Roblox.Roblox", true)]
    [InlineData("Roblox.RobloxStudio", true)]
    [InlineData(@"ARP\User\X64\roblox-player", true)]
    [InlineData(@"ARP\User\X86\roblox-studio", true)]
    [InlineData(@"ARP\User\X64\roblox-playground", false)]
    [InlineData("Roblox.Other", false)]
    [InlineData("Google.Chrome", true)]
    public void RobloxIsKnownByItsWingetIdOrItsRegistryKey(string id, bool expected) => Assert.Equal(expected, NativeUpdate.Handles(id));

    [Fact]
    public async Task RobloxPlayerIsUpdatedByItsOwnSignedBootstrapperWithoutAdministratorRights()
    {
        var (plan, note) = await Native(RobloxFiles).PlanAsync(Player(), interactive: false, default);

        Assert.Null(note);
        Assert.NotNull(plan);
        Assert.Equal(Folder + @"\RobloxPlayerInstaller.exe", plan.FileName);
        Assert.False(plan.Elevate);
        // The bootstrapper's child process finishes after it exits 0, so the late verification must wait for it.
        Assert.True(plan.Background);
        Assert.Equal("Roblox Corporation", plan.SignedBy);
        Assert.Equal(["-background"], plan.Arguments);
        var (interactive, _) = await Native(RobloxFiles).PlanAsync(Player(), interactive: true, default);
        Assert.Empty(interactive!.Arguments);
    }

    [Fact]
    public async Task TheFolderTheRegistryNamesIsUsedBeforeTheNewestVersionFolder()
    {
        const string other = Versions + @"\version-registered";
        var (plan, _) = await Native([.. RobloxFiles, other + @"\RobloxPlayerBeta.exe", other + @"\RobloxPlayerInstaller.exe"]).PlanAsync(Player(location: other), false, default);
        Assert.Equal(other + @"\RobloxPlayerInstaller.exe", plan!.FileName);
    }

    [Fact]
    public async Task ARegistryOnlyRobloxEntryHasTheSameUpdater()
    {
        var app = new ManagedPackage(ManagerKind.Winget, @"ARP\User\X64\roblox-player", "Roblox Player", "0.749.0.7491426");
        Assert.Equal(AppOrigin.WindowsProgram, app.Origin);
        Assert.True(app.Updatable);
        var (plan, _) = await Native(RobloxFiles).PlanAsync(app, false, default);
        Assert.NotNull(plan);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "Roblox Corporation", "not signed")]
    [InlineData(InstallerSignature.Invalid, "Roblox Corporation", "does not accept")]
    [InlineData(InstallerSignature.Revoked, "Roblox Corporation", "revoked")]
    [InlineData(InstallerSignature.Unchecked, "Roblox Corporation", "revocation")]
    [InlineData(InstallerSignature.Unknown, "", "could not be checked")]
    [InlineData(InstallerSignature.Valid, "Some Other Company Ltd", "not by Roblox Corporation")]
    [InlineData(InstallerSignature.Valid, "", "not by Roblox Corporation")]
    public async Task AnUpdaterWithoutAValidSignatureFromTheAppsPublisherIsRefusedAndWingetIsUsed(InstallerSignature signature, string signer, string reason)
    {
        var (plan, note) = await Native(RobloxFiles, (signature, signer)).PlanAsync(Player(), false, default);

        Assert.Null(plan);
        Assert.Contains(reason, note);
        Assert.Contains("WinGet", note);
    }

    [Fact]
    public async Task ALinkIsNeverRunAndNeitherIsAnythingWhileTidyWindowIsAdministrator()
    {
        var (linked, linkNote) = await Native(RobloxFiles, link: _ => true).PlanAsync(Player(), false, default);
        Assert.Null(linked);
        Assert.Contains("link", linkNote);

        // The updater would inherit TidyWindow's rights, and anything the account can write could be swapped in.
        var (elevated, adminNote) = await Native(RobloxFiles, admin: true).PlanAsync(Player(), false, default);
        Assert.Null(elevated);
        Assert.Contains("administrator", adminNote);
    }

    [Fact]
    public async Task RobloxStudioNeedsItsClientNotJustItsShortcutsInstaller()
    {
        var stubOnly = new[] { Folder + @"\RobloxStudioInstaller.exe", Folder + @"\RobloxPlayerBeta.exe" };
        var (none, note) = await Native(stubOnly).PlanAsync(new(ManagerKind.Winget, "Roblox.RobloxStudio", "Roblox Studio", "0.749"), false, default);
        Assert.Null(none);
        Assert.Contains("WinGet", note);

        var (plan, _) = await Native([.. stubOnly, Folder + @"\RobloxStudioBeta.exe"]).PlanAsync(new(ManagerKind.Winget, "Roblox.RobloxStudio", "Roblox Studio", "0.749"), false, default);
        Assert.Equal(Folder + @"\RobloxStudioInstaller.exe", plan!.FileName);
    }

    // ---- per-user Omaha browsers ----

    [Theory]
    [InlineData("Google.Chrome", @"\Google\Update\GoogleUpdate.exe", "Google LLC")]
    [InlineData("Brave.Brave", @"\BraveSoftware\Update\BraveUpdate.exe", "Brave Software, Inc.")]
    [InlineData("Microsoft.Edge", @"\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe", "Microsoft Corporation")]
    public async Task APerUserBrowserIsUpdatedByItsOwnSignedUpdaterInTheProfile(string id, string relative, string signer)
    {
        var updater = Local + relative;
        var (plan, note) = await Native([updater], (InstallerSignature.Valid, signer)).PlanAsync(new(ManagerKind.Winget, id, "Browser", "1.0"), false, default);

        Assert.Null(note);
        Assert.Equal(updater, plan!.FileName);
        Assert.False(plan.Elevate);
        Assert.True(plan.Background);
        Assert.Equal(["/ua", "/installsource", "scheduler"], plan.Arguments);
        Assert.NotNull(plan.SignedBy);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "")]
    [InlineData(InstallerSignature.Valid, "Evil Corp")]
    public async Task APerUserBrowserUpdaterThatIsUnsignedOrSignedBySomeoneElseIsRefused(InstallerSignature signature, string signer)
    {
        var (plan, note) = await Native([Local + @"\Google\Update\GoogleUpdate.exe"], (signature, signer)).PlanAsync(new(ManagerKind.Winget, "Google.Chrome", "Google Chrome", "1.0"), false, default);
        Assert.Null(plan);
        Assert.Contains("WinGet", note);
    }

    [Fact]
    public async Task TheMachineWideUpdaterIsStillPreferredAndNeedsNoSignatureCheck()
    {
        var machine = X86 + @"\Google\Update\GoogleUpdate.exe";
        var (plan, _) = await Native([machine, Local + @"\Google\Update\GoogleUpdate.exe"], (InstallerSignature.Unsigned, "")).PlanAsync(new(ManagerKind.Winget, "Google.Chrome", "Google Chrome", "1.0"), false, default);
        Assert.Equal(machine, plan!.FileName);
        Assert.Null(plan.SignedBy);
    }

    [Fact]
    public async Task AnUpdaterThatRunsElevatedStillHasToBeInAnAdministratorsOnlyFolderWhateverItsSignature()
    {
        // Microsoft 365's updater is run by the Office client in Common Files: a valid signature must not stand in for a protected folder.
        var client = @"C:\Program Files\Common Files\Microsoft Shared\ClickToRun\OfficeC2RClient.exe";
        var strict = Native([client], (InstallerSignature.Valid, "Microsoft Corporation"));
        var unprotected = new NativeUpdate(new NoRunner(), new Host())
        {
            CommonProgramFiles = @"C:\Program Files\Common Files", LocalAppData = Local, FileExists = path => path == client, FolderExists = _ => true,
            ProtectedProblem = _ => "it is in a folder this account can change.", Verify = _ => (InstallerSignature.Valid, "Microsoft Corporation")
        };
        var (allowed, _) = await strict.PlanAsync(new(ManagerKind.Winget, "Microsoft.Office", "Microsoft 365", "16.0"), false, default);
        var (refused, note) = await unprotected.PlanAsync(new(ManagerKind.Winget, "Microsoft.Office", "Microsoft 365", "16.0"), false, default);

        Assert.NotNull(allowed);
        Assert.Null(refused);
        Assert.Contains("can change", note);
    }

    // ---- every channel of Chrome, Edge and Brave ----

    [Theory]
    [InlineData("Google.Chrome")]
    [InlineData("Google.Chrome.EXE")]
    [InlineData("Google.Chrome.Beta")]
    [InlineData("Google.Chrome.Beta.EXE")]
    [InlineData("Google.Chrome.Dev")]
    [InlineData("Google.Chrome.Dev.EXE")]
    [InlineData("Google.Chrome.Canary")]
    [InlineData("Microsoft.Edge")]
    [InlineData("Microsoft.Edge.Beta")]
    [InlineData("Microsoft.Edge.Dev")]
    [InlineData("Microsoft.Edge.Canary")]
    [InlineData("Brave.Brave")]
    [InlineData("Brave.Brave.Beta")]
    [InlineData("Brave.Brave.Dev")]
    [InlineData("Brave.Brave.Nightly")]
    [InlineData("Opera.Opera")]
    [InlineData("Opera.OperaGX")]
    [InlineData("Opera.OperaAir")]
    [InlineData("Opera.Opera.Beta")]
    [InlineData("Opera.Opera.Dev")]
    public void EveryBrowserChannelHasAnUpdaterOfItsOwn(string id) => Assert.True(NativeUpdate.Handles(id));

    [Theory]
    [InlineData("Google.Chrome.Nightly")]
    [InlineData("Google.Chrome.Beta.Beta")]
    [InlineData("Google.ChromeRemoteDesktop")]
    [InlineData("Microsoft.Edge.Nightly")]
    [InlineData("Microsoft.EdgeWebView2Runtime")]
    [InlineData("Brave.Brave.Canary")]
    [InlineData("Opera.Neon")]
    [InlineData("Opera.OperaGX.Nightly")]
    public void OtherPackagesOfTheSamePublishersAreNotBrowsers(string id) => Assert.False(NativeUpdate.Handles(id));

    [Theory]
    [InlineData("Google.Chrome.EXE", @"\Google\Update\GoogleUpdate.exe", "Google LLC")]
    [InlineData("Google.Chrome.Beta", @"\Google\Update\GoogleUpdate.exe", "Google LLC")]
    [InlineData("Google.Chrome.Beta.EXE", @"\Google\Update\GoogleUpdate.exe", "Google LLC")]
    [InlineData("Google.Chrome.Dev.EXE", @"\Google\Update\GoogleUpdate.exe", "Google LLC")]
    [InlineData("Google.Chrome.Canary", @"\Google\Update\GoogleUpdate.exe", "Google LLC")]
    [InlineData("Microsoft.Edge.Beta", @"\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe", "Microsoft Corporation")]
    [InlineData("Microsoft.Edge.Dev", @"\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe", "Microsoft Corporation")]
    [InlineData("Microsoft.Edge.Canary", @"\Microsoft\EdgeUpdate\MicrosoftEdgeUpdate.exe", "Microsoft Corporation")]
    [InlineData("Brave.Brave.Beta", @"\BraveSoftware\Update\BraveUpdate.exe", "Brave Software, Inc.")]
    [InlineData("Brave.Brave.Dev", @"\BraveSoftware\Update\BraveUpdate.exe", "Brave Software, Inc.")]
    [InlineData("Brave.Brave.Nightly", @"\BraveSoftware\Update\BraveUpdate.exe", "Brave Software, Inc.")]
    public async Task EveryChannelOfABrowserIsUpdatedByTheSameSignedUpdater(string id, string relative, string signer)
    {
        var updater = Local + relative;
        var (plan, note) = await Native([updater], (InstallerSignature.Valid, signer)).PlanAsync(new(ManagerKind.Winget, id, "Browser", "1.0"), false, default);

        Assert.Null(note);
        Assert.Equal(updater, plan!.FileName);
        Assert.Equal(["/ua", "/installsource", "scheduler"], plan.Arguments);
        Assert.False(plan.Elevate);
        Assert.True(plan.Background);
        Assert.NotNull(plan.SignedBy);
        // The machine-wide updater of the same browser needs no signature at all.
        var machine = X86 + relative;
        var (wide, _) = await Native([machine], (InstallerSignature.Unsigned, "")).PlanAsync(new(ManagerKind.Winget, id, "Browser", "1.0"), false, default);
        Assert.Equal(machine, wide!.FileName);
        Assert.Null(wide.SignedBy);
    }

    // ---- Opera, Opera GX and Opera Air ----

    private const string OperaVersion = "120.0.5543.93";
    private static readonly string OperaFolder = Local + @"\Programs\Opera";
    private static ManagedPackage OperaApp(string id = "Opera.Opera", string? location = null) => new(ManagerKind.Winget, id, "Opera", "119.0", InstallLocation: location);
    private static Func<string, IEnumerable<string>> Versioned(string root, params string[] versions) => parent => parent.Equals(root, StringComparison.OrdinalIgnoreCase) ? versions.Select(x => root + @"\" + x) : [];

    [Theory]
    [InlineData("Opera Norway AS")]
    [InlineData("Opera Software AS")]
    public async Task OperaIsUpdatedByItsOwnSignedUpdaterInTheNewestVersionFolderWithoutAdministratorRights(string signer)
    {
        var file = OperaFolder + @"\" + OperaVersion + @"\opera_autoupdate.exe";
        var (plan, note) = await Native([file], (InstallerSignature.Valid, signer), subFolders: Versioned(OperaFolder, "118.0.1.1", OperaVersion)).PlanAsync(OperaApp(), false, default);

        Assert.Null(note);
        Assert.Equal(file, plan!.FileName);
        Assert.Equal(["--scheduledtask", "--bypasslauncher"], plan.Arguments);
        Assert.False(plan.Elevate);
        Assert.True(plan.Background);
        Assert.Equal("Opera’s own updater", plan.Engine);
        // In the person's profile it is trusted by its signature, so the file is held and checked again before it starts.
        Assert.NotNull(plan.SignedBy);
    }

    [Theory]
    [InlineData("Opera.OperaGX", "Opera GX", @"\autoupdate\opera_autoupdate.exe")]
    [InlineData("Opera.OperaGX", "Opera GX", @"\opera_autoupdate.exe")]
    [InlineData("Opera.OperaAir", "Opera Air", @"\autoupdate\opera_autoupdate.exe")]
    public async Task OperaGxAndAirAreFoundInTheFolderTheRegistryNamesInAnyOfOperasLayouts(string id, string name, string relative)
    {
        var location = Local + @"\Programs\" + name;
        var (plan, note) = await Native([location + relative], (InstallerSignature.Valid, "Opera Norway AS")).PlanAsync(OperaApp(id, location), false, default);
        Assert.Null(note);
        Assert.Equal(location + relative, plan!.FileName);
        Assert.Equal($"{name}’s own updater", plan.Engine);
    }

    [Fact]
    public async Task OperaInProgramFilesNeedsNoSignatureAndTheStandardFoldersAreSearched()
    {
        var file = @"C:\Program Files\Opera GX\opera_autoupdate.exe";
        var (plan, _) = await Native([file], (InstallerSignature.Unsigned, "")).PlanAsync(OperaApp("Opera.OperaGX"), false, default);
        Assert.Equal(file, plan!.FileName);
        Assert.Null(plan.SignedBy);
        // A registry-only entry (no WinGet id) that the catalog proved to be Opera is the same app.
        var (viaCatalog, _) = await Native([file], (InstallerSignature.Unsigned, "")).PlanAsync(OperaApp(@"ARP\User\X64\Opera GX") with { CatalogId = "Opera.OperaGX" }, false, default);
        Assert.Equal(file, viaCatalog!.FileName);
    }

    [Theory]
    [InlineData(InstallerSignature.Unsigned, "", "not signed")]
    [InlineData(InstallerSignature.Valid, "Evil Corp", "Evil Corp")]
    [InlineData(InstallerSignature.Revoked, "Opera Norway AS", "revoked")]
    [InlineData(InstallerSignature.Invalid, "Opera Norway AS", "does not accept")]
    public async Task AnOperaUpdaterInTheProfileThatIsUnsignedOrNotOperasIsRefusedAndWingetIsUsed(InstallerSignature signature, string signer, string reason)
    {
        var file = OperaFolder + @"\opera_autoupdate.exe";
        var (plan, note) = await Native([file], (signature, signer)).PlanAsync(OperaApp(), false, default);
        Assert.Null(plan);
        Assert.Contains(reason, note);
        Assert.Contains("WinGet", note);
    }

    [Fact]
    public async Task AnOperaUpdaterIsNeverRunThroughALinkOrWhileTidyWindowIsAdministratorOrWhenItIsMissing()
    {
        var file = OperaFolder + @"\opera_autoupdate.exe";
        Assert.Contains("link", (await Native([file], link: _ => true).PlanAsync(OperaApp(), false, default)).Note);
        Assert.Contains("administrator", (await Native([file], (InstallerSignature.Valid, "Opera Norway AS"), admin: true).PlanAsync(OperaApp(), false, default)).Note);
        var (none, missing) = await Native([]).PlanAsync(OperaApp(), false, default);
        Assert.Null(none);
        Assert.Contains("was not found", missing);
    }

    // ---- the file is held while it is run ----

    [Fact]
    public void AnUpdaterInTheProfileIsHeldAgainstChangesAndCheckedAgainOnTheHeldFile()
    {
        var file = Path.Combine(folder, "RobloxPlayerInstaller.exe");
        File.WriteAllText(file, "original");
        var plan = new NativeUpdatePlan("Roblox Player’s own updater", file, [], false, false, SignedBy: "Roblox Corporation");
        var native = Native([file]);

        var (held, problem) = native.Hold(plan);
        Assert.Null(problem);
        Assert.NotNull(held);
        Assert.Throws<IOException>(() => File.WriteAllText(file, "swapped"));
        Assert.Throws<IOException>(() => File.Move(file, file + ".old"));
        Assert.Throws<IOException>(() => File.Delete(file));
        Assert.Equal("original", File.ReadAllText(file));
        held.Dispose();
        File.WriteAllText(file, "free again");

        // A signature that no longer holds on the held file is a refusal, and nothing stays locked.
        var (none, changed) = Native([file], (InstallerSignature.Unsigned, "")).Hold(plan);
        Assert.Null(none);
        Assert.Contains("changed", changed);
        File.WriteAllText(file, "still free");
    }

    [Fact]
    public void AnAdministratorsOnlyUpdaterIsNotHeldAtAll()
    {
        var (held, problem) = Native([]).Hold(new NativeUpdatePlan("Edge", X86 + @"\x.exe", [], false, true));
        Assert.Null(held);
        Assert.Null(problem);
    }
}
