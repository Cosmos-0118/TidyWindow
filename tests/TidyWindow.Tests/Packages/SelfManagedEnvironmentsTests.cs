using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Environments that update themselves (MSYS2, Cygwin, Conda, Rustup, TeX) are never handed to a fresh-only installer, and a refusal to install over an existing folder is remembered.</summary>
[SupportedOSPlatform("windows")]
public sealed class SelfManagedEnvironmentsTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-selfmanaged-" + Guid.NewGuid().ToString("N")[..8]);
    public SelfManagedEnvironmentsTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private const string AptUpdate = "sudo apt update && sudo apt upgrade";
    private const string MsysNote = "MSYS2 is a rolling release updated with pacman -Syu, not its installer.";
    private static ManagerStatus Ready() => new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1", "winget.exe", "Ready");
    private static ManagedPackage Winget(string id, string name, string version = "1.0", string? available = null) => new(ManagerKind.Winget, id, name, version, available, Source: "winget");

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "winget.exe";
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    /// <summary>WinGet that lists one app, offers it a newer version, and answers every upgrade of it with a script.</summary>
    private sealed class Winget1(string id, string name, string version, string available, Func<CommandSpec, CommandResult> upgrade) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public IEnumerable<CommandSpec> Installs => Commands.Where(x => x.Arguments.Count > 0 && x.Arguments[0] == "install");
        public IEnumerable<CommandSpec> TargetedUpgrades => Commands.Where(x => x.Arguments.Count > 0 && x.Arguments[0] == "upgrade" && x.Arguments.Contains("--id"));

        private string Table(bool withAvailable)
        {
            string[] head = withAvailable ? ["Name", "Id", "Version", "Available", "Source"] : ["Name", "Id", "Version", "Source"];
            string[] row = withAvailable ? [name, id, version, available, "winget"] : [name, id, version, "winget"];
            var widths = head.Select((h, i) => Math.Max(h.Length, row[i].Length) + 2).ToArray();
            string Line(string[] cells) => string.Concat(cells.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd();
            return Line(head) + "\n" + new string('-', widths.Sum()) + "\n" + Line(row) + "\n";
        }

        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            var verb = command.Arguments.Count > 0 ? command.Arguments[0] : "";
            if (verb == "list") return Task.FromResult(new CommandResult(0, Table(false), ""));
            if (verb == "source") return Task.FromResult(new CommandResult(0, "Done", ""));
            if (verb == "upgrade" && !command.Arguments.Contains("--id")) return Task.FromResult(new CommandResult(0, Table(true), ""));
            return Task.FromResult(upgrade(command));
        }
    }

    private InstallationService Service(ICommandRunner runner, SkippedUpdates? skipped = null) =>
        new(new PackageService(runner, new Locator()), runner, new Locator(), skipped ?? new SkippedUpdates(Path.Combine(folder, "skipped.json"))) { VerifyDelays = [], LateVerifyDelays = [] };

    // ---- Recognizing the environments ----

    [Theory]
    [InlineData("MSYS2.MSYS2", "pacman", "pacman -Syu")]
    [InlineData("Cygwin.Cygwin", "Cygwin Setup", null)]
    [InlineData("Anaconda.Anaconda3", "conda", "conda update --all")]
    [InlineData("Anaconda.Miniconda3", "conda", "conda update --all")]
    [InlineData("CondaForge.Miniforge3", "conda", "conda update --all")]
    [InlineData("CondaForge.Mambaforge", "conda", "conda update --all")]
    [InlineData("Rustlang.Rustup", "rustup", "rustup update")]
    [InlineData("MiKTeX.MiKTeX", "TeX package manager", null)]
    [InlineData("TeXLive.TeXLive", "TeX package manager", null)]
    [InlineData("texlive.Something", "TeX package manager", null)]
    [InlineData("Git.SDK", "pacman", "pacman -Syu")]
    [InlineData("Cygwin.CygwinSetup", "Cygwin Setup", null)]
    [InlineData("CondaForge.Miniforge3.PyPy3", "conda", "conda update --all")]
    [InlineData("CondaForge.Mambaforge.PyPy3", "conda", "conda update --all")]
    [InlineData("Canonical.Ubuntu", "WSL Linux package manager", AptUpdate)]
    [InlineData("Canonical.Ubuntu.2404", "WSL Linux package manager", AptUpdate)]
    [InlineData("canonical.ubuntu.2204", "WSL Linux package manager", AptUpdate)]
    [InlineData("Debian.Debian", "WSL Linux package manager", AptUpdate)]
    [InlineData("KaliLinux.KaliLinux", "WSL Linux package manager", AptUpdate)]
    [InlineData("OpenSUSE.Leap.15.6", "WSL Linux package manager", null)]
    [InlineData("SUSE.SLES.15-SP6", "WSL Linux package manager", null)]
    [InlineData("WhitewaterFoundry.Fedora", "WSL Linux package manager", null)]
    [InlineData("Valve.Steam", "Steam", null)]
    [InlineData("EpicGames.EpicGamesLauncher", "Epic Games Launcher", null)]
    [InlineData("Blizzard.BattleNet", "Battle.net", null)]
    [InlineData("Ubisoft.Connect", "Ubisoft Connect", null)]
    [InlineData("ElectronicArts.EADesktop", "EA app", null)]
    [InlineData("ElectronicArts.Origin", "EA app", null)]
    [InlineData("GOG.Galaxy", "GOG Galaxy", null)]
    [InlineData("RiotGames.RiotClient", "Riot Client", null)]
    [InlineData("RiotGames.Valorant.EU", "Riot Client", null)]
    public void EachKnownEnvironmentIsRecognizedByItsWingetId(string id, string engine, string? command)
    {
        var found = SelfManagedEnvironments.FindById(id);
        Assert.NotNull(found);
        Assert.Equal((engine, command), (found.Engine, found.Command));
        Assert.Equal(found, SelfManagedEnvironments.Find(Winget(id, "Anything")));
    }

    [Theory]
    [InlineData("Git.Git")]
    [InlineData("Rustlang.Rust.MSVC")]
    [InlineData("Canonical.Multipass")]
    [InlineData("Canonical.UbuntuPro")]
    [InlineData("Valve.SteamVR")]
    [InlineData("Google.Chrome")]
    [InlineData("JetBrains.IntelliJIDEA.Ultimate")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherPackagesAreNotEnvironments(string? id) => Assert.Null(SelfManagedEnvironments.FindById(id));

    [Theory]
    [InlineData("Canonical.Ubuntu.2404")]
    [InlineData("Debian.Debian")]
    [InlineData("KaliLinux.KaliLinux")]
    [InlineData("OpenSUSE.Leap.15.6")]
    [InlineData("WhitewaterFoundry.Fedora")]
    public void ALinuxDistributionOnWslSaysItUpdatesInsideLinux(string id) =>
        Assert.Equal("Linux distributions on WSL update inside their Linux shell, not through a Windows installer.", SelfManagedEnvironments.Find(Winget(id, "Distro"))!.Note);

    [Theory]
    [InlineData("Valve.Steam", "Steam updates itself automatically when opened.")]
    [InlineData("EpicGames.EpicGamesLauncher", "Epic Games Launcher updates itself automatically when opened.")]
    [InlineData("Blizzard.BattleNet", "Battle.net updates itself automatically when opened.")]
    [InlineData("Ubisoft.Connect", "Ubisoft Connect updates itself automatically when opened.")]
    [InlineData("ElectronicArts.EADesktop", "EA app updates itself automatically when opened.")]
    [InlineData("ElectronicArts.Origin", "EA app updates itself automatically when opened.")]
    [InlineData("GOG.Galaxy", "GOG Galaxy updates itself automatically when opened.")]
    [InlineData("RiotGames.RiotClient", "Riot games update automatically through Riot Client.")]
    public void AGameLauncherSaysItUpdatesItselfAndOffersNoCommand(string id, string note)
    {
        var found = SelfManagedEnvironments.Find(Winget(id, "Launcher", "2.10.91.91", available: "3.0"))!;
        Assert.Equal(note, found.Note);
        Assert.Null(found.Command);
    }

    [Fact]
    public void OnlyWingetsPackagesAreEnvironmentsNotAScoopOrChocolateyOnesOfTheSameName()
    {
        foreach (var manager in new[] { ManagerKind.Scoop, ManagerKind.Chocolatey })
        {
            Assert.Null(SelfManagedEnvironments.Find(new(manager, "Valve.Steam", "Steam", "1.0")));
            Assert.Null(SelfManagedEnvironments.Find(new(manager, "Debian.Debian", "Debian", "1.0")));
            Assert.Null(SelfManagedEnvironments.Find(new(manager, "ide", "IDE", "1.0", InstallLocation: @"C:\Users\x\AppData\Local\JetBrains\Toolbox\apps\IDEA-U\ch-0\251")));
        }
    }

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\JetBrains\Toolbox\apps\IDEA-U\ch-0\251.23774.435")]
    [InlineData(@"c:\users\x\appdata\local\jetbrains\toolbox\apps\pycharm-p\ch-0\251.1")]
    [InlineData(@"D:\Tools\JetBrains\Toolbox\apps\WebStorm\ch-0\251.1")]
    public void AnIdeJetBrainsToolboxManagesIsUpdatedInToolboxWhateverItsId(string location)
    {
        // By its WinGet id, and as a registry-only entry; the install folder alone says so.
        foreach (var id in new[] { "JetBrains.IntelliJIDEA.Ultimate", @"ARP\User\X64\IntelliJ IDEA 2025.1" })
        {
            var ide = Winget(id, "IntelliJ IDEA", "2025.1", available: "2025.2") with { InstallLocation = location };
            var found = SelfManagedEnvironments.Find(ide)!;
            Assert.Equal(("JetBrains Toolbox", null), (found.Engine, found.Command));
            Assert.Equal("Managed by JetBrains Toolbox. Update it in JetBrains Toolbox so WinGet doesn’t install a second copy.", found.Note);
        }
    }

    [Theory]
    [InlineData(@"C:\Program Files\JetBrains\IntelliJ IDEA 2025.1")]
    [InlineData(@"C:\Users\x\AppData\Local\JetBrains\Toolbox\bin")]
    [InlineData(@"C:\Users\x\AppData\Local\JetBrains\Toolbox\apps")]
    [InlineData("")]
    public void AnIdeInstalledOnItsOwnIsNotManagedByToolbox(string location) =>
        Assert.Null(SelfManagedEnvironments.Find(Winget("JetBrains.IntelliJIDEA.Ultimate", "IntelliJ IDEA") with { InstallLocation = location }));

    [Fact]
    public void MsysIsRecognizedByItsUninstallListNameItsVerifiedCatalogIdOrItsPacmanFolder()
    {
        var arp = Winget(@"ARP\User\X64\{4F7D}", "MSYS2", "20260611");
        Assert.Equal(MsysNote, SelfManagedEnvironments.Find(arp)!.Note);
        Assert.NotNull(SelfManagedEnvironments.FindById(null, "MSYS2 Installer"));
        Assert.Equal("Cygwin Setup", SelfManagedEnvironments.FindById(@"ARP\Machine\X64\Cygwin", "Cygwin")!.Engine);
        Assert.NotNull(SelfManagedEnvironments.Find(Winget(@"ARP\User\X64\{4F7D}", "Something") with { CatalogId = "MSYS2.MSYS2" }));
        Assert.Null(SelfManagedEnvironments.Find(Winget(@"ARP\User\X64\Other", "Other Tool")));

        var pacman = @"C:\msys64\usr\bin\pacman.exe";
        Assert.NotNull(SelfManagedEnvironments.FindById(@"ARP\User\X64\Odd", "Odd", @"C:\msys64", path => path == pacman));
        Assert.Null(SelfManagedEnvironments.FindById(@"ARP\User\X64\Odd", "Odd", @"C:\msys64", _ => false));
        // A relative folder is never asked about.
        Assert.Null(SelfManagedEnvironments.FindById(@"ARP\User\X64\Odd", "Odd", @"msys64", _ => true));
    }

    [Theory]
    [InlineData("MSYS2.MSYS2")]
    [InlineData("Cygwin.Cygwin")]
    [InlineData("Anaconda.Miniconda3")]
    [InlineData("Rustlang.Rustup")]
    [InlineData("MiKTeX.MiKTeX")]
    public void AnEnvironmentIsNeverUpdatableQueuedOrRunThroughTheInstaller(string id)
    {
        var app = Winget(id, "Env", "1.0", "2.0");
        Assert.False(app.Updatable);
        Assert.False(app.CanQueueUpdate);
        Assert.Empty(InstalledViews.Updatable([app]));
        var service = Service(new Winget1(id, "Env", "1.0", "2.0", _ => new(0, "", "")));
        var error = Assert.Throws<InvalidOperationException>(() => service.ActionCommand(Ready(), app, PackageAction.Update));
        Assert.Equal(SelfManagedEnvironments.FindById(id)!.Note, error.Message);
    }

    // ---- What the inventory offers ----

    [Theory]
    [InlineData("MSYS2.MSYS2", "MSYS2", "20260611", "20260927")]
    [InlineData("Cygwin.Cygwin", "Cygwin", "3.5.0", "3.6.0")]
    [InlineData("Rustlang.Rustup", "Rustup", "1.27.0", "1.28.0")]
    public async Task WingetsNewerInstallerIsNeverShownForAnEnvironmentItTracksNatively(string id, string name, string version, string offered)
    {
        var runner = new Winget1(id, name, version, offered, _ => new(1, "must not run", ""));
        var inventory = await Service(runner).ReadAsync(Ready());

        var app = Assert.Single(inventory.Packages, x => x.Id == id);
        Assert.Null(app.AvailableVersion);
        Assert.Equal(SelfManagedEnvironments.FindById(id)!.Note, app.Note);
        Assert.Equal(PackageNoteKind.SelfManaged, app.NoteKind);
        Assert.False(app.CanQueueUpdate);
        Assert.Empty(runner.TargetedUpgrades);
    }

    [Fact]
    public void ACatalogMatchToAnEnvironmentNeverBecomesAnUpdate()
    {
        var match = new CatalogMatch("MSYS2.MSYS2", "MSYS2", "20260927", "name");
        var arp = Winget(@"ARP\User\X64\{4F7D}", "MSYS2", "20260611");

        var linked = LocalInventory.Correlated(arp, match);

        Assert.Null(linked.AvailableVersion);
        Assert.Equal("MSYS2.MSYS2", linked.CatalogId);
        Assert.Equal(MsysNote, linked.Note);
        Assert.Equal(PackageNoteKind.SelfManaged, linked.NoteKind);
        Assert.False(linked.CanQueueUpdate);
        // Without a catalog match the note is still given; an ordinary program still gets its update.
        Assert.Equal((MsysNote, PackageNoteKind.SelfManaged), (LocalInventory.Correlated(arp, null).Note, LocalInventory.Correlated(arp, null).NoteKind));
        var tool = Winget(@"ARP\User\X64\Tool", "Tool", "1.0");
        Assert.Equal("2.0", LocalInventory.Correlated(tool, new CatalogMatch("Vendor.Tool", "Tool", "2.0", "name")).AvailableVersion);
    }

    [Fact]
    public async Task AnEnvironmentIsNeverFallenBackToAFreshInstall()
    {
        var runner = new Winget1("MSYS2.MSYS2", "MSYS2", "20260611", "20260927", _ => new(unchecked((int)0x8A150014), "", ""));
        var app = Winget(@"ARP\User\X64\{4F7D}", "MSYS2", "20260611", "20260927") with { CatalogId = "MSYS2.MSYS2" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(runner).RunAsync(Ready(), app, PackageAction.Update));
        Assert.Empty(runner.Installs);
        Assert.Empty(runner.TargetedUpgrades);
    }

    // ---- Why a fresh-only installer failed ----

    [Fact]
    public void AnUpgradeThatTheCatalogForbidsIsExplainedAndNeverRetried()
    {
        var denied = new CommandResult(unchecked((int)0x8A150114), "", "");
        Assert.Equal("This app can’t be upgraded through WinGet. Update it using the app’s own updater or package manager.", InstallFailure.Explain(denied));
        Assert.True(InstallFailure.UpdateCannotBeApplied(unchecked((int)0x8A150114)));
        Assert.True(InstallFailure.UpdateCannotBeApplied(unchecked((int)0x8A15008E)));
        Assert.True(InstallFailure.UpdateCannotBeApplied(denied));
        Assert.False(InstallFailure.UpdateCannotBeApplied(1));
    }

    [Theory]
    [InlineData("The folder you selected already exists. Please select a new one.")]
    [InlineData("Error: Target directory already exists")]
    [InlineData("This package cannot be upgraded using WinGet.")]
    public void AnInstallerThatRefusesTheExistingFolderIsExplainedAndNeverRetried(string output)
    {
        var refused = new CommandResult(1, output, "");
        Assert.Equal("This installer can’t install over the existing folder. Update the app from inside itself, or uninstall the older version first.", InstallFailure.Explain(refused));
        Assert.True(InstallFailure.UpdateCannotBeApplied(refused));
        // Uninstalling is a different failure, and a success that mentions the words is not a refusal.
        Assert.NotEqual(InstallFailure.Explain(refused), InstallFailure.Explain(refused, uninstall: true));
        Assert.False(InstallFailure.UpdateCannotBeApplied(new CommandResult(0, output, "")));
        Assert.False(InstallFailure.UpdateCannotBeApplied(new CommandResult(1, "Installer failed with exit code: 1603", "")));
    }

    [Theory]
    [InlineData(unchecked((int)0x8A150114), "")]
    [InlineData(1, "The folder you selected already exists")]
    public async Task ARefusedUpdateIsRememberedSoThatVersionIsNotOfferedAgain(int exitCode, string output)
    {
        var skipped = new SkippedUpdates(Path.Combine(folder, "skip-" + exitCode + ".json"));
        var runner = new Winget1("Vendor.Tool", "Tool", "1.0", "2.0", _ => new(exitCode, output, ""));
        var app = Winget("Vendor.Tool", "Tool", "1.0", "2.0");

        var result = await Service(runner, skipped).RunAsync(Ready(), app, PackageAction.Update);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Single(runner.TargetedUpgrades);
        Assert.True(skipped.IsSkipped(app, "2.0"));
        Assert.Contains("won’t offer version 2.0 again", result.Detail);
    }
}
