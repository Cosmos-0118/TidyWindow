using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// What the administrator helper for package operations accepts: fields, never a command line, which it checks and turns into the one command it runs itself, from programs it finds
/// itself in places only administrators can change.
/// </summary>
public sealed class PackagePlannerTests : IDisposable
{
    private const string Powershell = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
    private const string Winget = @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe\winget.exe";
    private const string Community = "--source=https://community.chocolatey.org/api/v2/";

    private readonly string folder = Path.Combine(Path.GetTempPath(), "TidyWindow-PackageHost-Tests", Guid.NewGuid().ToString("N"));
    private string ChocolateyRoot => Path.Combine(folder, "choco");
    private string RecoveryRoot => Path.Combine(folder, "recovery");
    public PackagePlannerTests() { Directory.CreateDirectory(ChocolateyRoot); Directory.CreateDirectory(RecoveryRoot); }
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private PackagePlanner Planner(Func<string, string?>? problem = null, string? account = null, string? winget = Winget, string? wingetProblem = null) =>
        new(() => new(ChocolateyRoot, ""), problem ?? (_ => null), () => account, () => winget, file => (file, wingetProblem), Powershell, RecoveryRoot);

    private static PackageRequest Choco(PackageHostAction action = PackageHostAction.Install, string id = "git") => new(ManagerKind.Chocolatey, action, id);
    private static PackageRequest Winget_(PackageHostAction action = PackageHostAction.Install, string id = "Git.Git", string? source = "winget") => new(ManagerKind.Winget, action, id, source);

    [Fact]
    public void EveryAllowedOperationBecomesExactlyTheArgumentListTheAppRunsUnelevated()
    {
        var agreements = "--accept-package-agreements --accept-source-agreements";
        (PackageRequest Request, string Expected)[] cases =
        [
            (Choco(), $"install git --yes --no-progress {Community}"),
            (Choco(PackageHostAction.Upgrade), "upgrade git --yes --no-progress"),
            (Choco(PackageHostAction.Uninstall), "uninstall git --yes --no-progress"),
            (Winget_(), $"install --id Git.Git --exact --source winget {agreements} --disable-interactivity"),
            (Winget_(source: "msstore") with { Force = true }, $"install --id Git.Git --exact --source msstore --force {agreements} --disable-interactivity"),
            (Winget_(source: "msstore") with { Interactive = true }, $"install --id Git.Git --exact --source msstore {agreements} --disable-interactivity --interactive"),
            (Winget_(PackageHostAction.Upgrade) with { IncludeUnknown = true }, $"upgrade --id Git.Git --exact --source winget --include-unknown {agreements} --disable-interactivity"),
            (Winget_(PackageHostAction.Upgrade, source: "msstore"), $"upgrade --id Git.Git --exact --source msstore {agreements} --disable-interactivity"),
            (Winget_(PackageHostAction.Uninstall), "uninstall --id Git.Git --exact --source winget --accept-source-agreements --disable-interactivity"),
            (Winget_(PackageHostAction.Uninstall, source: null), "uninstall --id Git.Git --exact --accept-source-agreements --disable-interactivity"),
            (Winget_(PackageHostAction.Uninstall) with { Version = "2.50.1" }, "uninstall --id Git.Git --exact --source winget --version 2.50.1 --accept-source-agreements --disable-interactivity"),
            (Winget_(PackageHostAction.Uninstall) with { AllVersions = true, Interactive = true }, "uninstall --id Git.Git --exact --source winget --all-versions --accept-source-agreements --interactive"),
            (new PackageRequest(ManagerKind.Winget, PackageHostAction.Uninstall, "Git.Git", ProductCode: "{3B7E1A52-6C0D-4E8F-9A21-5D4C7B8E9F01}"), "uninstall --product-code {3B7E1A52-6C0D-4E8F-9A21-5D4C7B8E9F01} --accept-source-agreements --disable-interactivity"),
            (new PackageRequest(ManagerKind.Winget, PackageHostAction.Uninstall, @"ARP\Machine\X64\Some App 1.0"), "uninstall --id ARP\\Machine\\X64\\Some App 1.0 --exact --accept-source-agreements --disable-interactivity")
        ];
        foreach (var (request, expected) in cases) Assert.Equal(expected, string.Join(' ', PackagePlanner.Arguments(request)));
    }

    [Fact]
    public void ChocolateyCompanionsAreNamedRightAfterThePackageSoChocolateyNeverAsksToRemoveThem()
    {
        var all = Choco(PackageHostAction.Uninstall, "7zip") with { Companions = ["7zip.install", "7zip.portable", "7zip.commandline"] };
        Assert.Equal("uninstall 7zip 7zip.install 7zip.portable 7zip.commandline --yes --no-progress", string.Join(' ', PackagePlanner.Arguments(all)));
        Assert.Equal("uninstall 7zip 7zip.INSTALL --yes --no-progress", string.Join(' ', PackagePlanner.Arguments(Choco(PackageHostAction.Uninstall, "7zip") with { Companions = ["7zip.INSTALL"] })));
        // None, or an empty list, is the plain uninstall.
        Assert.Equal("uninstall 7zip --yes --no-progress", string.Join(' ', PackagePlanner.Arguments(Choco(PackageHostAction.Uninstall, "7zip") with { Companions = [] })));
        Assert.Equal("uninstall 7zip --yes --no-progress", string.Join(' ', PackagePlanner.Arguments(Choco(PackageHostAction.Uninstall, "7zip") with { Companions = null })));
        var request = Choco(PackageHostAction.Uninstall, "7zip") with { Companions = ["7zip.install"] };
        Assert.Equal(request, PackagePlanner.Matching(request, ["uninstall", "7zip", "7zip.install", "--yes", "--no-progress"]));
        Assert.Null(PackagePlanner.Matching(request, ["uninstall", "7zip", "--yes", "--no-progress"]));
    }

    [Fact]
    public void CompanionsThatAreNotTheOwnOfTheUninstalledChocolateyPackageAreRefused()
    {
        PackageRequest Uninstall(params string?[] companions) => Choco(PackageHostAction.Uninstall, "7zip") with { Companions = companions! };
        PackageRequest[] refused =
        [
            Uninstall("git"),
            Uninstall("git.install"),
            Uninstall("7zip"),
            Uninstall("7zip.extension"),
            Uninstall("7zip.install.install"),
            Uninstall("all"),
            Uninstall("ALL"),
            Uninstall((string?)null),
            Uninstall("7zip.install", "7ZIP.INSTALL"),
            Uninstall("7zip.install", "7zip.portable", "7zip.commandline", "7zip.install"),
            Uninstall("7zip.install; calc"),
            Uninstall("7zip.install --source=evil"),
            Uninstall("-y"),
            Choco(PackageHostAction.Uninstall, "7zip") with { Companions = ["7zip.install", "7zip.portable", "7zip.commandline", "7zip.extra"] },
            Choco(PackageHostAction.Install, "7zip") with { Companions = ["7zip.install"] },
            Choco(PackageHostAction.Upgrade, "7zip") with { Companions = ["7zip.install"] },
            Winget_(PackageHostAction.Uninstall, "7zip.7zip") with { Companions = ["7zip.7zip.install"] },
            Winget_(PackageHostAction.Install, "7zip.7zip") with { Companions = ["7zip.7zip.install"] }
        ];
        foreach (var request in refused) Assert.Throws<PackageHostException>(() => PackagePlanner.Arguments(request));
    }

    [Fact]
    public void AnUninstallRequestWithCompanionsSurvivesTheHelperPipeAsFields()
    {
        var request = Choco(PackageHostAction.Uninstall, "7zip") with { Companions = ["7zip.install", "7zip.portable"] };
        var message = JsonSerializer.Deserialize<PackageMessage>(JsonSerializer.Serialize(new PackageMessage("package", request), PackageHost.Json), PackageHost.Json)!;
        Assert.Equal(["7zip.install", "7zip.portable"], message.Package!.Companions);
        Assert.Equal("uninstall 7zip 7zip.install 7zip.portable --yes --no-progress", string.Join(' ', PackagePlanner.Arguments(message.Package)));
        Assert.Null(JsonSerializer.Deserialize<PackageMessage>(JsonSerializer.Serialize(new PackageMessage("package", Choco()), PackageHost.Json), PackageHost.Json)!.Package!.Companions);
    }

    [Fact]
    public void AnythingThatIsNotAnAllowedFieldOrValueIsRefusedBeforeAnythingRuns()
    {
        PackageRequest[] refused =
        [
            new(ManagerKind.Scoop, PackageHostAction.Install, "git"),
            new((ManagerKind)9, PackageHostAction.Install, "git"),
            Choco() with { Id = null! },
            Choco() with { Id = "" },
            Choco() with { Id = "all" },
            Choco(id: "ALL"),
            Choco(id: "git; calc"),
            Choco(id: "git && calc"),
            Choco(id: "-y"),
            Choco(id: "git --source=evil"),
            Choco(id: "..\\git"),
            Choco(id: new string('a', 300)),
            Choco(PackageHostAction.Install, @"ARP\Machine\X64\Not Installable"),
            Choco(action: (PackageHostAction)7),
            Choco() with { Source = "winget" },
            Choco() with { Source = "https://evil.example/" },
            Choco() with { Version = "1.0" },
            Choco() with { Interactive = true },
            Choco() with { Force = true },
            Winget_(source: null),
            Winget_(source: "https://evil.example/feed"),
            Winget_(source: "winget --override \"calc\""),
            Winget_(id: "Git.Git --override calc"),
            Winget_(id: "Git.Git\nmore"),
            Winget_(PackageHostAction.Upgrade) with { Version = "1.0" },
            Winget_(PackageHostAction.Uninstall) with { Version = "1.0; calc" },
            Winget_(PackageHostAction.Uninstall) with { Version = "-1.0" },
            Winget_(PackageHostAction.Uninstall) with { Version = "Unknown" },
            Winget_(PackageHostAction.Uninstall) with { Version = "1.0", AllVersions = true },
            Winget_(PackageHostAction.Uninstall) with { ProductCode = "-x" },
            Winget_(PackageHostAction.Uninstall) with { ProductCode = "{A}; calc" },
            Winget_(PackageHostAction.Uninstall) with { ProductCode = "{A}\"" },
            Winget_(PackageHostAction.Uninstall) with { ProductCode = new string('A', 129) },
            Winget_(PackageHostAction.Uninstall, source: null) with { ProductCode = "{A}", Version = "1.0" },
            Winget_(PackageHostAction.Install) with { ProductCode = "{A}" },
            Winget_(PackageHostAction.Install) with { AllVersions = true },
            Winget_(PackageHostAction.Install) with { IncludeUnknown = true },
            Winget_(PackageHostAction.Upgrade) with { Force = true },
            Winget_(PackageHostAction.Uninstall) with { Force = true },
            Winget_(PackageHostAction.Uninstall) with { IncludeUnknown = true }
        ];
        foreach (var request in refused) Assert.Throws<PackageHostException>(() => PackagePlanner.Arguments(request));
    }

    [Fact]
    public void ChocolateyIsFoundByTheHelperUnderThePcWideFolderAndOnlyRunsWhereAdministratorsAloneCanChangeIt()
    {
        var asked = new List<string>();
        var plan = Planner(path => { asked.Add(path); return null; }).Package(Choco(), 0);
        var program = Path.Combine(ChocolateyRoot, "bin", "choco.exe");
        Assert.Equal(program, plan.FileName);
        Assert.Equal([program], asked);
        Assert.Equal(PackagePlanner.MaxOperation, plan.Timeout);

        var refused = Assert.Throws<PackageHostException>(() => Planner(_ => "it is in a folder anyone can change.").Package(Choco(), 0));
        Assert.Contains("anyone can change", refused.Message);
        // A ChocolateyInstall setting of this account's own, which would send choco.exe's helpers to a folder it controls.
        var account = Assert.Throws<PackageHostException>(() => Planner(account: "A ChocolateyInstall setting for this account points Chocolatey elsewhere.").Package(Choco(), 0));
        Assert.Contains("ChocolateyInstall", account.Message);
        Assert.Throws<PackageHostException>(() => new PackagePlanner(() => new(Path.GetPathRoot(folder)!, ""), _ => null, () => null, () => Winget, f => (f, null), Powershell, RecoveryRoot).Package(Choco(), 0));
    }

    [Fact]
    public void WingetIsTheOneInsideTheAppInstallerPackageAndNothingTheAppNames()
    {
        var plan = Planner().Package(Winget_(), 0);
        Assert.Equal(Winget, plan.FileName);
        Assert.Equal("install", plan.Arguments[0]);
        var missing = Assert.Throws<PackageHostException>(() => Planner(winget: null).Package(Winget_(), 0));
        Assert.Contains("App Installer", missing.Message);
        var unsafeProgram = Assert.Throws<PackageHostException>(() => Planner(wingetProblem: "winget.exe is installed in a folder that any program could change.").Package(Winget_(), 0));
        Assert.Contains("any program could change", unsafeProgram.Message);
    }

    [Fact]
    public void AnOperationsTimeLimitIsTheAppsButNeverLongerThanTwoHoursOrShorterThanASecond()
    {
        var planner = Planner();
        Assert.Equal(TimeSpan.FromMinutes(5), planner.Package(Choco(), 300_000).Timeout);
        Assert.Equal(TimeSpan.FromHours(2), planner.Package(Choco(), int.MaxValue).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(1), planner.Package(Choco(), 5).Timeout);
        Assert.Equal(TimeSpan.FromHours(2), planner.Package(Choco(), -1).Timeout);
    }

    private string NewJob(string? name = null)
    {
        var job = Path.Combine(RecoveryRoot, name ?? DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        return job;
    }

    [Theory]
    [InlineData(ManagerKind.Chocolatey, false, ManagerProblem.NotInstalled, true)]
    [InlineData(ManagerKind.Chocolatey, false, ManagerProblem.Executable, true)]
    [InlineData(ManagerKind.Chocolatey, true, ManagerProblem.None, true)]
    [InlineData(ManagerKind.Winget, false, ManagerProblem.Source, true)]
    [InlineData(ManagerKind.Winget, true, ManagerProblem.Source, false)]
    [InlineData(ManagerKind.Winget, false, ManagerProblem.Executable, false)]
    [InlineData(ManagerKind.Winget, true, ManagerProblem.None, false)]
    [InlineData(ManagerKind.Scoop, false, ManagerProblem.Executable, false)]
    [InlineData(ManagerKind.Scoop, true, ManagerProblem.None, false)]
    [InlineData((ManagerKind)9, false, ManagerProblem.Source, false)]
    [InlineData(ManagerKind.Chocolatey, false, (ManagerProblem)99, false)]
    public void OnlyTheRecoveriesThatNeedAdministratorRightsAreRun(ManagerKind kind, bool update, ManagerProblem problem, bool allowed)
    {
        var request = new RecoveryRequest(kind, update, problem, NewJob());
        if (!allowed) { Assert.Throws<PackageHostException>(() => Planner().Recover(request)); return; }
        var plan = Planner().Recover(request);
        Assert.Equal(Powershell, plan.FileName);
        Assert.Equal(PackagePlanner.RecoveryTimeout, plan.Timeout);
        Assert.Equal(["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-EncodedCommand"], plan.Arguments.Take(6));
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(plan.Arguments[^1]));
        // The helper builds the script from its own copy: the hardening for administrator rights goes first, and the variables are the ones it worked out.
        Assert.Contains($"$problem='{(update ? "Update" : problem.ToString())}'", script);
        Assert.Contains("$PSModuleAutoLoadingPreference = 'None'", script);
        Assert.Contains($"$job='{request.Job}'", script);
        Assert.Contains($"$powershell='{Powershell}'", script);
        if (kind == ManagerKind.Chocolatey) Assert.Contains($"$root='{ChocolateyRoot}'", script);
        Assert.True(script.IndexOf("$PSModuleAutoLoadingPreference = 'None'", StringComparison.Ordinal) < script.IndexOf("Add-Type", StringComparison.Ordinal));
    }

    [Fact]
    public void TheHelperUsesItsOwnChocolateyProgramAndNeverOneThatItDoesNotTrust()
    {
        // choco.exe may not exist yet (an install creates it). When it does and is not trustworthy it is not handed to the script as the program to use.
        Directory.CreateDirectory(Path.Combine(ChocolateyRoot, "bin")); File.WriteAllText(Path.Combine(ChocolateyRoot, "bin", "choco.exe"), "x");
        string Executable(Func<string, string?> problem) =>
            System.Text.RegularExpressions.Regex.Match(Encoding.Unicode.GetString(Convert.FromBase64String(Planner(problem).Recover(new(ManagerKind.Chocolatey, false, ManagerProblem.Executable, NewJob())).Arguments[^1])), @"\$executable='([^']*)'").Groups[1].Value;
        Assert.Equal(Path.Combine(ChocolateyRoot, "bin", "choco.exe"), Executable(_ => null));
        Assert.Equal("", Executable(_ => "anyone can change this folder."));
        Assert.Throws<PackageHostException>(() => Planner(account: "points elsewhere").Recover(new(ManagerKind.Chocolatey, false, ManagerProblem.Executable, NewJob())));
    }

    [Fact]
    public void TheJobFolderMustBeOneTheAppMadeDirectlyUnderThisAccountsRecoveryFolder()
    {
        var planner = Planner();
        RecoveryRequest Request(string job) => new(ManagerKind.Chocolatey, false, ManagerProblem.Executable, job);
        var good = NewJob();
        Assert.NotNull(planner.Recover(Request(good)));
        // The bare folder name is enough, and means the same folder.
        Assert.Contains($"$job='{good}'", Encoding.Unicode.GetString(Convert.FromBase64String(planner.Recover(Request(Path.GetFileName(good))).Arguments[^1])));

        var elsewhere = Path.Combine(folder, "elsewhere", Path.GetFileName(good)); Directory.CreateDirectory(elsewhere);
        var nested = Path.Combine(good, Path.GetFileName(good)); Directory.CreateDirectory(nested);
        var junk = Path.Combine(RecoveryRoot, "not-a-job"); Directory.CreateDirectory(junk);
        foreach (var bad in new[] { "", "   ", elsewhere, nested, junk, RecoveryRoot, Path.GetPathRoot(folder)!, Path.Combine(RecoveryRoot, "..", "recovery", "..", "elsewhere", Path.GetFileName(good)),
            Path.Combine(RecoveryRoot, "20261210-101500-" + new string('f', 32)), "..\\" + Path.GetFileName(good), "bad|name", @"\\server\share\20261210-101500-" + new string('a', 32) })
            Assert.Throws<PackageHostException>(() => planner.Recover(Request(bad)));
        Assert.Throws<PackageHostException>(() => planner.Recover(null));
        Assert.Throws<PackageHostException>(() => planner.Package(null));
    }

    [Fact]
    public void AJobFolderThatIsALinkIsNotUsed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(folder, "target"); Directory.CreateDirectory(target);
        var link = Path.Combine(RecoveryRoot, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return; }
        try { Assert.Throws<PackageHostException>(() => Planner().Recover(new(ManagerKind.Chocolatey, false, ManagerProblem.Executable, link))); }
        finally { Directory.Delete(link); }
    }

    // ---- The app builds its commands its own way; the helper must read each as the same operation ----

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "manager.exe";
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    private sealed class Silent : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Nothing runs while a command is being built.");
    }

    private static ManagerStatus Ready(ManagerKind kind) => new(ManagerDefinition.All.Single(x => x.Kind == kind), ManagerHealth.Ready, "1", "manager.exe", "Ready");
    private static InstallationService Service() => new(new PackageService(new Silent(), new Locator()), new Silent(), new Locator());

    [Fact]
    public void TheAppsOwnCommandsCarryTheFieldsTheHelperTurnsBackIntoTheSameArguments()
    {
        var service = Service();
        var winget = Ready(ManagerKind.Winget); var choco = Ready(ManagerKind.Chocolatey);
        var git = new ManagedPackage(ManagerKind.Winget, "Git.Git", "Git", "2.50", "2.51", Source: "winget");

        var update = service.ActionCommand(winget, git, PackageAction.Update);
        Assert.Equal(new PackageRequest(ManagerKind.Winget, PackageHostAction.Upgrade, "Git.Git", "winget", IncludeUnknown: true), update.Package);
        Assert.Equal(update.Arguments, PackagePlanner.Arguments(update.Package!));
        var interactive = service.ActionCommand(winget, git, PackageAction.Update, interactive: true);
        Assert.Equal(update.Package! with { Interactive = true }, interactive.Package);

        var uninstall = service.ActionCommand(winget, git, PackageAction.Uninstall);
        Assert.Equal(new PackageRequest(ManagerKind.Winget, PackageHostAction.Uninstall, "Git.Git", "winget"), uninstall.Package);
        Assert.Equal(uninstall.Arguments, PackagePlanner.Arguments(uninstall.Package!));
        Assert.Null(service.ActionCommand(winget, git, PackageAction.Uninstall, withoutSource: true).Package!.Source);
        Assert.Equal("2.50", service.ActionCommand(winget, git, PackageAction.Uninstall, version: "2.50").Package!.Version);
        Assert.True(service.ActionCommand(winget, git, PackageAction.Uninstall, allVersions: true).Package!.AllVersions);
        var coded = service.ActionCommand(winget, git, PackageAction.Uninstall, productCode: "{3B7E1A52-6C0D-4E8F-9A21-5D4C7B8E9F01}");
        Assert.Equal(new PackageRequest(ManagerKind.Winget, PackageHostAction.Uninstall, "Git.Git", ProductCode: "{3B7E1A52-6C0D-4E8F-9A21-5D4C7B8E9F01}"), coded.Package);
        Assert.Equal(coded.Arguments, PackagePlanner.Arguments(coded.Package!));

        // A program WinGet never installed is updated through its catalog package, by install.
        var registry = new ManagedPackage(ManagerKind.Winget, @"ARP\Machine\X64\Foo", "Foo", "1.0", "2.0", CatalogId: "Foo.Foo");
        var viaInstall = service.ActionCommand(winget, registry, PackageAction.Update, install: true);
        Assert.Equal(new PackageRequest(ManagerKind.Winget, PackageHostAction.Install, "Foo.Foo", "winget"), viaInstall.Package);
        Assert.Equal(viaInstall.Arguments, PackagePlanner.Arguments(viaInstall.Package!));

        var package = new ManagedPackage(ManagerKind.Chocolatey, "git", "git", "2.50", "2.51");
        var upgrade = service.ActionCommand(choco, package, PackageAction.Update);
        Assert.True(upgrade.Elevate);
        Assert.Equal(new PackageRequest(ManagerKind.Chocolatey, PackageHostAction.Upgrade, "git"), upgrade.Package);
        Assert.Equal(upgrade.Arguments, PackagePlanner.Arguments(upgrade.Package!));
        var remove = service.ActionCommand(choco, package, PackageAction.Uninstall);
        Assert.Equal(new PackageRequest(ManagerKind.Chocolatey, PackageHostAction.Uninstall, "git"), remove.Package);

        // Scoop for all users is not something the helper runs: no fields, so it keeps its separate window.
        var scoop = service.ActionCommand(Ready(ManagerKind.Scoop), new ManagedPackage(ManagerKind.Scoop, "git", "git", "1", "2", Global: true), PackageAction.Update);
        Assert.True(scoop.Elevate);
        Assert.Null(scoop.Package);
    }

    [Fact]
    public void TheAppsInstallCommandsCarryTheirFieldsToo()
    {
        var packages = new PackageService(new Silent(), new Locator());
        var winget = Ready(ManagerKind.Winget); var choco = Ready(ManagerKind.Chocolatey);

        var install = packages.InstallCommand(choco, new Package(ManagerKind.Chocolatey, "git", "git", "2.50", "chocolatey"));
        Assert.True(install.Elevate);
        Assert.Equal(new PackageRequest(ManagerKind.Chocolatey, PackageHostAction.Install, "git"), install.Package);
        Assert.Equal(install.Arguments, PackagePlanner.Arguments(install.Package!));

        var viaWinget = packages.InstallCommand(winget, new Package(ManagerKind.Winget, "Git.Git", "Git", "2.50", "winget"));
        Assert.False(viaWinget.Elevate);
        Assert.Equal(new PackageRequest(ManagerKind.Winget, PackageHostAction.Install, "Git.Git", "winget"), viaWinget.Package);
        Assert.Equal(viaWinget.Arguments, PackagePlanner.Arguments(viaWinget.Package!));

        var store = packages.InstallCommand(winget, new Package(ManagerKind.Winget, "9NBLGGH4NNS1", "App", "Unknown", "msstore"), interactive: true);
        Assert.Equal(new PackageRequest(ManagerKind.Winget, PackageHostAction.Install, "9NBLGGH4NNS1", "msstore", Interactive: true), store.Package);
        Assert.Equal(store.Arguments, PackagePlanner.Arguments(store.Package!));

        Assert.Null(packages.InstallCommand(Ready(ManagerKind.Scoop), new Package(ManagerKind.Scoop, "git", "git", "1", "main")).Package);
    }

    [Fact]
    public void AnAppCommandTheHelperWouldReadDifferentlyIsLeftWithoutFields()
    {
        var request = new PackageRequest(ManagerKind.Chocolatey, PackageHostAction.Upgrade, "git");
        Assert.Equal(request, PackagePlanner.Matching(request, ["upgrade", "git", "--yes", "--no-progress"]));
        Assert.Null(PackagePlanner.Matching(request, ["upgrade", "git", "--yes"]));
        Assert.Null(PackagePlanner.Matching(request with { Id = "git; calc" }, ["upgrade", "git; calc", "--yes", "--no-progress"]));
    }
}

[Collection("Processes")]
public sealed class PackageHostTests : IDisposable
{
    private static readonly PackageRequest Install = new(ManagerKind.Chocolatey, PackageHostAction.Install, "git");

    private readonly string folder = Path.Combine(Path.GetTempPath(), "TidyWindow-PackageHost-Tests", Guid.NewGuid().ToString("N"));
    public PackageHostTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    /// <summary>Answers each command from a script. Output reported through the command's progress is what the helper streams back.</summary>
    private sealed class Script(Func<CommandSpec, CancellationToken, Task<CommandResult>> run) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) { lock (Commands) Commands.Add(command); return run(command, cancellationToken); }
    }

    /// <summary>A planner whose plans do not need a Chocolatey or WinGet on this PC, and that still checks every request exactly as the real one does.</summary>
    private PackagePlanner Planner() => new(() => new(Path.Combine(folder, "choco"), ""), _ => null, () => null, () => @"C:\winget.exe", f => (f, null), @"C:\powershell.exe", Path.Combine(folder, "recovery"));

    private PackageSession Session(PackagePlanner planner, ICommandRunner runner, bool admin = true, TimeSpan? idle = null, List<Task<int>>? hosts = null) =>
        new(pipe => { var host = PackageHost.RunAsync([PackageHost.Command, pipe], planner, runner, () => admin, idle ?? TimeSpan.FromSeconds(30)); hosts?.Add(host); return host; });

    private static CommandSpec Spec(PackageRequest request, IProgress<CommandOutput>? progress = null, TimeSpan? timeout = null) =>
        new("choco.exe", ["ignored", "because", "the", "helper", "builds", "its", "own"], timeout ?? TimeSpan.FromMinutes(5), Elevate: true) { Package = request, Progress = progress };

    [Fact]
    public async Task ARequestRunsAsAHiddenCommandBuiltByTheHelperAndItsOutputArrivesBeforeTheResult()
    {
        var firstSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new Script(async (command, _) =>
        {
            command.Progress!.Report(new("Installing git...\n", CommandOutputKind.Output));
            await release.Task;
            command.Progress.Report(new("careful\n", CommandOutputKind.Error));
            return new(0, "Installing git...\nDone\n", "careful\n");
        });
        using var session = Session(Planner(), runner);
        await session.OpenAsync();
        var progress = new RecordedProgress();
        var running = session.RunAsync(Spec(Install, new LiveProgress(progress, firstSeen)));

        // The first line is on the app's side while the command is still running: output is live, not collected.
        await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(running.IsCompleted);
        release.SetResult();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Installing git...\nDone\n", result.Output);
        Assert.Equal("careful\n", result.Error);
        Assert.Equal([("Installing git...\n", CommandOutputKind.Output), ("careful\n", CommandOutputKind.Error)], progress.Lines.Select(x => (x.Text, x.Kind)));

        // What the helper ran: its own arguments (not the app's), no administrator window, nothing to read, in a folder no ordinary account can change.
        var ran = Assert.Single(runner.Commands);
        Assert.Equal(Path.Combine(folder, "choco", "bin", "choco.exe"), ran.FileName);
        Assert.Equal(["install", "git", "--yes", "--no-progress", "--source=https://community.chocolatey.org/api/v2/"], ran.Arguments);
        Assert.False(ran.Elevate);
        Assert.False(ran.ShellExecute);
        Assert.True(ran.CloseStandardInput);
        Assert.Equal(Environment.SystemDirectory, ran.WorkingDirectory);
        Assert.Null(ran.Package);
        Assert.Equal(TimeSpan.FromMinutes(5), ran.Timeout);
    }

    [Fact]
    public async Task ACompanionUninstallRunsAsOneChocolateyCommandThatNamesTheCompanionsAndStillClosesStandardInput()
    {
        var runner = new Script((_, _) => Task.FromResult(new CommandResult(0, "done", "")));
        using var session = Session(Planner(), runner);
        await session.OpenAsync();
        var request = new PackageRequest(ManagerKind.Chocolatey, PackageHostAction.Uninstall, "7zip", Companions: ["7zip.install"]);
        Assert.Equal(0, (await session.RunAsync(Spec(request))).ExitCode);
        var ran = Assert.Single(runner.Commands);
        Assert.Equal(["uninstall", "7zip", "7zip.install", "--yes", "--no-progress"], ran.Arguments);
        Assert.True(ran.CloseStandardInput);
        // A companion that is not the package's own is refused by the helper itself, and nothing runs.
        await Assert.ThrowsAnyAsync<Exception>(() => session.RunAsync(Spec(request with { Companions = ["git.install"] })));
        Assert.Single(runner.Commands);
    }

    private sealed class LiveProgress(RecordedProgress inner, TaskCompletionSource first) : IProgress<CommandOutput>
    {
        public void Report(CommandOutput value) { inner.Report(value); first.TrySetResult(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3010)]
    [InlineData(1641)]
    [InlineData(-1073741510)]
    [InlineData(unchecked((int)0x8A15002B))]
    public async Task TheCommandsExitCodeAndBothOutputsComeBackAsTheyWere(int code)
    {
        using var session = Session(Planner(), new Script((_, _) => Task.FromResult(new CommandResult(code, "out", "err"))));
        await session.OpenAsync();
        Assert.Equal(new CommandResult(code, "out", "err"), await session.RunAsync(Spec(Install)));
    }

    [Fact]
    public async Task ARequestWithAnythingButAnAllowedValueIsRefusedAndNothingIsRun()
    {
        var runner = new Script((_, _) => Task.FromResult(new CommandResult(0, "ran", "")));
        using var session = Session(Planner(), runner);
        await session.OpenAsync();
        foreach (var bad in new[]
        {
            Install with { Id = "git; calc" }, Install with { Id = "all" }, Install with { Manager = ManagerKind.Scoop }, Install with { Source = "https://evil.example/" },
            new PackageRequest(ManagerKind.Winget, PackageHostAction.Install, "Git.Git", "elsewhere")
        })
            await Assert.ThrowsAsync<PackageHostException>(() => session.RunAsync(Spec(bad)));
        Assert.Empty(runner.Commands);
        // The helper is still there, and still answers a good request.
        Assert.Equal(0, (await session.RunAsync(Spec(Install))).ExitCode);
        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task ARecoveryOutsideTheAccountsRecoveryFolderIsRefusedAndNothingIsRun()
    {
        var runner = new Script((_, _) => Task.FromResult(new CommandResult(0, "ran", "")));
        using var session = Session(Planner(), runner);
        await session.OpenAsync();
        var command = new CommandSpec("powershell.exe", ["-EncodedCommand", "AAAA"], TimeSpan.FromMinutes(10), Elevate: true) { Recovery = new(ManagerKind.Chocolatey, false, ManagerProblem.Executable, Path.Combine(folder, "20261210-101500-" + new string('a', 32))) };
        var refused = await Assert.ThrowsAsync<PackageHostException>(() => session.RunAsync(command));
        Assert.Contains("recovery folder", refused.Message);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ARecoveryRunsThePowerShellScriptTheHelperBuiltFromItsOwnResources()
    {
        var recovery = Path.Combine(folder, "recovery"); var job = Path.Combine(recovery, "20261210-101500-" + new string('a', 32)); Directory.CreateDirectory(job);
        var runner = new Script((_, _) => Task.FromResult(new CommandResult(0, "", "")));
        using var session = Session(Planner(), runner);
        await session.OpenAsync();
        // What the app sends in the arguments is of no interest to the helper: a different script there is never run.
        var command = new CommandSpec("powershell.exe", ["-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes("Remove-Item C:\\ -Recurse"))], TimeSpan.FromMinutes(10), Elevate: true)
        { Recovery = new(ManagerKind.Chocolatey, true, ManagerProblem.None, job) };
        await session.RunAsync(command);

        var ran = Assert.Single(runner.Commands);
        Assert.Equal(@"C:\powershell.exe", ran.FileName);
        Assert.Equal(TimeSpan.FromMinutes(10), ran.Timeout);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(ran.Arguments[^1]));
        Assert.DoesNotContain("Remove-Item C:", script);
        Assert.Contains("$problem='Update'", script);
        Assert.Contains("Download-Official 'https://community.chocolatey.org/api/v2/package/chocolatey'", script);
        Assert.Contains("Downloading the latest Chocolatey package...", script);
        Assert.Contains("Running Chocolatey setup...", script);
    }

    [Fact]
    public async Task AStopFromTheAppReachesTheRunningCommandAndTheOperationEndsAsStopped()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var sawStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var runner = new Script(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return new(0, "", "");
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { sawStop.SetResult(true); throw; }
            return new(0, "", "");
        });
        using var session = Session(Planner(), runner);
        await session.OpenAsync();
        using var stop = new CancellationTokenSource();
        var running = session.RunAsync(Spec(Install), stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(await sawStop.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        // The helper is free for the next operation.
        Assert.True(session.IsOpen);
        Assert.Equal(0, (await session.RunAsync(Spec(Install with { Id = "node" }))).ExitCode);
    }

    [Fact]
    public async Task ACommandThatRunsOutOfTimeIsReportedAsTimedOutNotAsFailed()
    {
        using var session = Session(Planner(), new Script((_, _) => throw new TimeoutException()));
        await session.OpenAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => session.RunAsync(Spec(Install)));
    }

    [Fact]
    public async Task ACommandThatCannotBeStartedIsReportedWithItsReasonAndTheHelperStaysUp()
    {
        var attempts = 0;
        using var session = Session(Planner(), new Script((_, _) => ++attempts == 1 ? throw new System.ComponentModel.Win32Exception(2, "The system cannot find the file specified.") : Task.FromResult(new CommandResult(0, "", ""))));
        await session.OpenAsync();
        var failed = await Assert.ThrowsAsync<PackageHostException>(() => session.RunAsync(Spec(Install)));
        Assert.Contains("cannot find the file", failed.Message);
        Assert.Equal(0, (await session.RunAsync(Spec(Install))).ExitCode);
    }

    [Fact]
    public async Task AHelperThatDidNotGetAdministratorRightsIsNeverUsed()
    {
        var runner = new Script((_, _) => Task.FromResult(new CommandResult(0, "", "")));
        using var session = Session(Planner(), runner, admin: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.OpenAsync());
        Assert.False(session.IsOpen);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task DecliningTheWindowsPromptEndsAsACancelledOpenAndNothingRuns()
    {
        using var session = new PackageSession(_ => throw new OperationCanceledException("declined"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.OpenAsync());
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task OneHelperServesAWholeQueueSoTheWindowsPromptIsShownOnce()
    {
        var launches = 0;
        var runner = new Script((_, _) => Task.FromResult(new CommandResult(0, "", "")));
        using var session = new PackageSession(pipe => { launches++; return PackageHost.RunAsync([PackageHost.Command, pipe], Planner(), runner, () => true, TimeSpan.FromSeconds(30)); });
        for (var i = 0; i < 4; i++)
        {
            await session.OpenAsync();
            await session.RunAsync(Spec(Install with { Id = "package" + i }));
        }
        Assert.Equal(1, launches);
        Assert.Equal(4, runner.Commands.Count);
    }

    [Fact]
    public async Task AHelperThatLeftAfterBeingIdleIsReplacedOnTheNextOpenAndNotDiscoveredByTheOperation()
    {
        var launches = 0;
        var runner = new Script((_, _) => Task.FromResult(new CommandResult(0, "", "")));
        using var session = new PackageSession(pipe => { launches++; return PackageHost.RunAsync([PackageHost.Command, pipe], Planner(), runner, () => true, launches == 1 ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(30)); });
        await session.OpenAsync();
        await session.RunAsync(Spec(Install));
        await Task.Delay(900);
        await session.OpenAsync();
        Assert.Equal(2, launches);
        Assert.Equal(0, (await session.RunAsync(Spec(Install))).ExitCode);
    }

    [Fact]
    public async Task ClosingTheSessionTellsTheHelperToLeave()
    {
        var hosts = new List<Task<int>>();
        var session = Session(Planner(), new Script((_, _) => Task.FromResult(new CommandResult(0, "", ""))), hosts: hosts);
        await session.OpenAsync();
        session.Close();
        Assert.Equal(0, await hosts.Single().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(session.IsOpen);
        session.Dispose();
    }

    [Fact]
    public async Task ASessionThatIsNotOpenRefusesToRun()
    {
        using var session = Session(Planner(), new Script((_, _) => Task.FromResult(new CommandResult(0, "", ""))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(Spec(Install)));
        await Assert.ThrowsAsync<ArgumentException>(() => session.RunAsync(new("choco.exe", ["x"], TimeSpan.FromMinutes(1), Elevate: true)));
    }

    // ---- What the helper does with messages that are not the ones it expects ----

    [Fact]
    public async Task TheHelperAnswersNothingButItsOwnOperationsEvenToAMessageNamingACommand()
    {
        var runner = new Script((_, _) => Task.FromResult(new CommandResult(0, "ran", "")));
        var name = HelperPipe.NewName("package-test");
        await using var server = HelperPipe.CreateServer(name);
        var host = PackageHost.RunAsync([PackageHost.Command, name], Planner(), runner, () => true, TimeSpan.FromSeconds(30));
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var reader = new PipeLineReader(server);
        var writer = new StreamWriter(server) { AutoFlush = true };
        async Task<FixEvent> Ask(string line)
        {
            await writer.WriteLineAsync(line);
            return JsonSerializer.Deserialize<FixEvent>((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!, PackageHost.Json)!;
        }

        // Before it has been greeted it does nothing at all.
        Assert.Equal("fail", (await Ask("""{"Op":"package","Package":{"Manager":"Chocolatey","Action":"Install","Id":"git"}}""")).Type);
        Assert.Equal("ok", (await Ask("""{"Op":"hello"}""")).Type);
        foreach (var line in new[]
        {
            """{"Op":"exec","FileName":"cmd.exe","Arguments":["/c","calc"]}""",
            """{"Op":"run","Command":"cmd /c calc"}""",
            """{"Op":"package","FileName":"cmd.exe","Arguments":["/c","calc"]}""",
            """{"Op":"package","Package":{"Manager":"Scoop","Action":"Install","Id":"git"}}""",
            """{"Op":"package","Package":{"Manager":"Chocolatey","Action":"Install","Id":"git","Source":"https://evil.example/"}}""",
            """{"Op":"package","Package":{"Manager":"Chocolatey","Action":"Install","Id":"git & calc"}}""",
            """{"Op":"package","Package":{"Manager":"Chocolatey","Action":"Format","Id":"git"}}""",
            """{"Op":"package"}""",
            """{"Op":"recover","Recovery":{"Manager":"Scoop","Update":false,"Problem":"Executable","Job":"x"}}""",
            """{"Op":"recover","Recovery":{"Manager":"Winget","Update":true,"Problem":"Source","Job":"x"}}""",
            """{"Op":"recover"}""",
            "not json", "[]", "null", """{"Op":""}"""
        })
            Assert.Equal("fail", (await Ask(line)).Type);
        Assert.Empty(runner.Commands);

        // A good request still works afterwards, on the same pipe.
        var good = await Ask("""{"Op":"package","Package":{"Manager":"Chocolatey","Action":"Upgrade","Id":"git"}}""");
        while (good.Type == "out") good = JsonSerializer.Deserialize<FixEvent>((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!, PackageHost.Json)!;
        Assert.Equal("done", good.Type);
        Assert.Equal("ran", good.Text);
        Assert.Equal(["upgrade", "git", "--yes", "--no-progress"], Assert.Single(runner.Commands).Arguments);
        await writer.WriteLineAsync("""{"Op":"bye"}""");
        Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- Real programs, started the way the helper starts them ----

    /// <summary>A planner that plans whatever program the test wants, to show what the helper's runner does with a real child.</summary>
    private sealed class Fixed(Func<PackagePlan> plan) : PackagePlanner
    {
        public override PackagePlan Package(PackageRequest? request, int timeoutMs = 0) => plan();
    }

    private static PackagePlan Cmd(string line, TimeSpan? timeout = null) => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", line], timeout ?? TimeSpan.FromSeconds(60));

    private PackageSession Real(PackagePlan plan) => Session(new Fixed(() => plan), new ProcessRunner());

    [Fact]
    public async Task ARealChildsOutputIsStreamedAndItsExitCodeAndBothStreamsComeBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = Real(Cmd("echo hello& echo oops 1>&2& exit /b 7"));
        await session.OpenAsync();
        var progress = new RecordedProgress();
        var result = await session.RunAsync(Spec(Install, progress)).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(7, result.ExitCode);
        Assert.Contains("hello", result.Output);
        Assert.Contains("oops", result.Error);
        Assert.Contains(progress.Lines, x => x.Text.Contains("hello") && x.Kind == CommandOutputKind.Output);
        Assert.Contains(progress.Lines, x => x.Text.Contains("oops") && x.Kind == CommandOutputKind.Error);
    }

    [Fact]
    public async Task ACommandThatWaitsForAnAnswerEndsInsteadOfHangingBecauseItsInputIsClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = Real(Cmd("set /p answer=Continue? & echo finished"));
        await session.OpenAsync();
        var result = await session.RunAsync(Spec(Install)).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Contains("finished", result.Output);
    }

    private static string PowerShellSleep(string pidFile) => $"Set-Content -LiteralPath '{pidFile}' -Value $PID; Start-Sleep -Seconds 120";

    private static PackagePlan Sleeper(string pidFile, TimeSpan? timeout = null) =>
        new(ElevatedProgram.WindowsPowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", PowerShellSleep(pidFile)], timeout ?? TimeSpan.FromMinutes(5));

    /// <summary>Waits for the child to write its id. A cold Windows PowerShell on a busy CI runner can take far longer than 20 s, so the wait is generous; but if the run itself ends first, its real error is surfaced instead of a bare timeout.</summary>
    private static async Task<int> WaitForPidAsync(string pidFile, Task? running = null)
    {
        for (var i = 0; i < 600; i++)
        {
            try { if (int.TryParse(File.ReadAllText(pidFile).Trim(), out var id)) return id; } catch (IOException) { }
            if (running is { IsCompleted: true }) { await running; throw new InvalidOperationException("The command ended before the child wrote its process id."); }
            await Task.Delay(100);
        }
        throw new TimeoutException("The child never wrote its process id.");
    }

    private static async Task AssertGoneAsync(int id)
    {
        for (var i = 0; i < 100; i++)
        {
            try { using var process = Process.GetProcessById(id); if (process.HasExited) return; }
            catch (ArgumentException) { return; }
            await Task.Delay(100);
        }
        Assert.Fail($"Process {id} was still running.");
    }

    [Fact]
    public async Task AStopFromTheAppEndsTheRealChildBecauseTheHelperRunsWithTheRightsToDoIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pidFile = Path.Combine(folder, "pid.txt");
        using var session = Real(Sleeper(pidFile));
        await session.OpenAsync();
        using var stop = new CancellationTokenSource();
        var running = session.RunAsync(Spec(Install), stop.Token);
        var child = await WaitForPidAsync(pidFile, running);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(60)));
        await AssertGoneAsync(child);
    }

    [Fact]
    public async Task ACommandThatRunsOutOfTimeIsEndedAndReportedAsTimedOut()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pidFile = Path.Combine(folder, "pid.txt");
        using var session = Real(Sleeper(pidFile, TimeSpan.FromSeconds(15)));
        await session.OpenAsync();
        var running = session.RunAsync(Spec(Install));
        await Assert.ThrowsAsync<TimeoutException>(() => running.WaitAsync(TimeSpan.FromSeconds(60)));
        await AssertGoneAsync(await WaitForPidAsync(pidFile));
    }

    // ---- The runner that decides who runs a command ----

    private sealed class Inner : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public CommandResult Answer { get; set; } = new(0, "inner", "");
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) { Commands.Add(command); return Task.FromResult(Answer); }
    }

    [Fact]
    public async Task OnlyAnElevatedCommandWithFieldsGoesToTheHelperAndEverythingElseRunsAsBefore()
    {
        var helper = new Script((_, _) => Task.FromResult(new CommandResult(0, "helper", "")));
        var inner = new Inner();
        using var session = Session(Planner(), helper);
        var runner = new ElevatedPackageRunner(inner, session);

        Assert.Equal("helper", (await runner.RunAsync(Spec(Install))).Output);
        Assert.Single(helper.Commands); Assert.Empty(inner.Commands);

        // Not elevated, or elevated with no fields (an app's own installer, Scoop for all users): the way it always ran.
        Assert.Equal("inner", (await runner.RunAsync(Spec(Install) with { Elevate = false })).Output);
        Assert.Equal("inner", (await runner.RunAsync(new CommandSpec("setup.exe", ["/S"], TimeSpan.FromMinutes(1), Elevate: true))).Output);
        Assert.Equal("inner", (await runner.RunAsync(new CommandSpec("winget.exe", ["list"], TimeSpan.FromMinutes(1)))).Output);
        Assert.Equal(3, inner.Commands.Count); Assert.Single(helper.Commands);
    }

    [Fact]
    public async Task DecliningTheWindowsPromptReportsTheSameFailureAsBeforeAndStartsNothing()
    {
        var inner = new Inner();
        using var session = new PackageSession(_ => throw new OperationCanceledException("declined"));
        var progress = new RecordedProgress();
        var result = await new ElevatedPackageRunner(inner, session).RunAsync(Spec(Install, progress));
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("Administrator permission was declined. Nothing was started.", result.Error);
        Assert.Contains(progress.Lines, x => x.Kind == CommandOutputKind.Notice && x.Text.Contains("declined"));
        Assert.Empty(inner.Commands);
    }

    [Fact]
    public async Task StoppingWhileWaitingForThePromptIsAStopNotADecline()
    {
        using var session = new PackageSession(async _ => await Task.Delay(Timeout.Infinite));
        using var stop = new CancellationTokenSource();
        var running = new ElevatedPackageRunner(new Inner(), session).RunAsync(Spec(Install), stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task AHelperThatCannotBeStartedLeavesTheOperationToTheSeparateAdministratorWindow()
    {
        var inner = new Inner();
        using var session = new PackageSession(_ => throw new IOException("The administrator helper is missing from this installation."));
        var progress = new RecordedProgress();
        var result = await new ElevatedPackageRunner(inner, session).RunAsync(Spec(Install, progress));
        Assert.Equal("inner", result.Output);
        Assert.Single(inner.Commands);
        Assert.Contains(progress.Lines, x => x.Kind == CommandOutputKind.Notice && x.Text.Contains("separate administrator window"));
    }

    [Fact]
    public async Task AHelperThatRefusesARequestIsReportedNotRunAgainInAWindow()
    {
        var inner = new Inner();
        using var session = Session(Planner(), new Script((_, _) => Task.FromResult(new CommandResult(0, "helper", ""))));
        await Assert.ThrowsAsync<PackageHostException>(() => new ElevatedPackageRunner(inner, session).RunAsync(Spec(Install with { Id = "all" })));
        Assert.Empty(inner.Commands);
    }
}
