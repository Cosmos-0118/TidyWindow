using System.Diagnostics;
using System.Text.RegularExpressions;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The managers' health check from their files on disk: no process, and a fall-back to the manager itself for anything that is not plainly fine.</summary>
public sealed class ManagerFastHealthTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-fast-health-" + Guid.NewGuid().ToString("N"));

    public ManagerFastHealthTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private static ManagerStatus Ready(ManagerKind kind, string path) => new(ManagerDefinition.All.Single(x => x.Kind == kind), ManagerHealth.Ready, "", path, "Ready");
    private static Task<string?> NoVersion(CancellationToken _) => throw new InvalidOperationException("the manager must not be started");

    private static ManagerFastHealth Quiet(string? cache = null, Func<string, string, object?>? policy = null, Func<string, bool>? keyExists = null) =>
        new(cache) { Policy = policy ?? ((_, _) => null), PolicyKeyExists = keyExists ?? (_ => false), ScoopConfig = null };

    // ── Chocolatey ─────────────────────────────────────────────────────────────────────────────────────

    private string ChocolateyAt(string config = "<chocolatey><config /></chocolatey>")
    {
        var root = Path.Combine(folder, "chocolatey");
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateDirectory(Path.Combine(root, "config"));
        Directory.CreateDirectory(Path.Combine(root, "lib", "git"));
        File.WriteAllText(Path.Combine(root, "bin", "choco.exe"), "shim");
        // Chocolatey's own executable (not the shim) carries its version.
        File.Copy(typeof(object).Assembly.Location, Path.Combine(root, "choco.exe"), overwrite: true);
        File.WriteAllText(Path.Combine(root, "config", "chocolatey.config"), config);
        File.WriteAllText(Path.Combine(root, "lib", "git", "git.nuspec"), "<package><metadata><id>git</id><version>2.50.0</version></metadata></package>");
        return Path.Combine(root, "bin", "choco.exe");
    }

    [Fact]
    public async Task ChocolateyIsReadyFromItsOwnVersionItsConfigurationAndItsPackagesFolder()
    {
        var path = ChocolateyAt();
        var result = await Quiet().TryAsync(ManagerKind.Chocolatey, path, Ready(ManagerKind.Chocolatey, path), NoVersion, default);

        var (status, installed) = result!.Value;
        Assert.Equal(ManagerHealth.Ready, status.Health);
        Assert.Equal(Regex.Match(FileVersionInfo.GetVersionInfo(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "choco.exe")).ProductVersion!, @"v?\d+\.\d+(?:\.[\w.-]+)*").Value, status.Version);
        var git = Assert.Single(installed!.Apps);
        Assert.Equal(("git", "2.50.0"), (git.Id, git.Version));
    }

    [Theory]
    [InlineData("<chocolatey><config>")]       // not well-formed
    [InlineData("<other />")]                  // not Chocolatey's file
    [InlineData("")]
    public async Task ADamagedChocolateyConfigurationSendsTheCheckToChocolateyItself(string config)
    {
        var path = ChocolateyAt(config);
        Assert.Null(await Quiet().TryAsync(ManagerKind.Chocolatey, path, Ready(ManagerKind.Chocolatey, path), NoVersion, default));
    }

    [Fact]
    public async Task AChocolateyWithoutItsOwnExecutableOrPackagesFolderIsAskedAboutItself()
    {
        var path = ChocolateyAt();
        var root = Path.GetDirectoryName(Path.GetDirectoryName(path))!;
        File.Delete(Path.Combine(root, "choco.exe"));
        Assert.Null(await Quiet().TryAsync(ManagerKind.Chocolatey, path, Ready(ManagerKind.Chocolatey, path), NoVersion, default));
        File.Copy(typeof(object).Assembly.Location, Path.Combine(root, "choco.exe"));
        Directory.Delete(Path.Combine(root, "lib"), true);
        Assert.Null(await Quiet().TryAsync(ManagerKind.Chocolatey, path, Ready(ManagerKind.Chocolatey, path), NoVersion, default));
        // A path that is not even a file on this PC, or not a full path, is never judged from disk.
        Assert.Null(await Quiet().TryAsync(ManagerKind.Chocolatey, @"C:\nowhere\choco.exe", Ready(ManagerKind.Chocolatey, "x"), NoVersion, default));
        Assert.Null(await Quiet().TryAsync(ManagerKind.Chocolatey, "choco.exe", Ready(ManagerKind.Chocolatey, "choco.exe"), NoVersion, default));
    }

    // ── Scoop ──────────────────────────────────────────────────────────────────────────────────────────

    private string ScoopAt(string changelog = "# Changelog\n\n## [v0.6.0](https://example.test/compare) - 2026-09-30\n\n## [v0.5.3](https://example.test) - 2025-01-01\n")
    {
        var root = Path.Combine(folder, "scoop");
        Directory.CreateDirectory(Path.Combine(root, "shims"));
        Directory.CreateDirectory(Path.Combine(root, "apps", "scoop", "current"));
        Directory.CreateDirectory(Path.Combine(root, "apps", "jq", "current"));
        File.WriteAllText(Path.Combine(root, "shims", "scoop.ps1"), "# scoop");
        File.WriteAllText(Path.Combine(root, "apps", "scoop", "current", "CHANGELOG.md"), changelog);
        File.WriteAllText(Path.Combine(root, "apps", "jq", "current", "manifest.json"), """{"version":"1.8.2"}""");
        File.WriteAllText(Path.Combine(root, "apps", "jq", "current", "install.json"), """{"bucket":"main"}""");
        return Path.Combine(root, "shims", "scoop.ps1");
    }

    [Fact]
    public async Task ScoopIsReadyFromTheReleaseItsChangelogOpensWith()
    {
        var path = ScoopAt();
        var (status, installed) = (await Quiet().TryAsync(ManagerKind.Scoop, path, Ready(ManagerKind.Scoop, path), NoVersion, default))!.Value;

        Assert.Equal("v0.6.0", status.Version);
        Assert.Contains(installed!.Apps, x => x.Id == "jq" && x.Version == "1.8.2");
    }

    [Fact]
    public async Task ScoopOnAnotherBranchOrUnderAPowerShellPolicyOrWithNoChangelogIsAskedAboutItself()
    {
        var path = ScoopAt();
        var branch = Path.Combine(folder, "scoop-config.json");
        File.WriteAllText(branch, """{"SCOOP_BRANCH":"develop"}""");
        Assert.Null(await new ManagerFastHealth { Policy = (_, _) => null, PolicyKeyExists = _ => false, ScoopConfig = branch }.TryAsync(ManagerKind.Scoop, path, Ready(ManagerKind.Scoop, path), NoVersion, default));
        File.WriteAllText(branch, """{"SCOOP_BRANCH":"master"}""");
        Assert.NotNull(await new ManagerFastHealth { Policy = (_, _) => null, PolicyKeyExists = _ => false, ScoopConfig = branch }.TryAsync(ManagerKind.Scoop, path, Ready(ManagerKind.Scoop, path), NoVersion, default));

        // Group policy that turns scripts off, or demands signed ones, is for PowerShell itself to report.
        Assert.Null(await Quiet(policy: (key, name) => name == "EnableScripts" ? 0 : null).TryAsync(ManagerKind.Scoop, path, Ready(ManagerKind.Scoop, path), NoVersion, default));
        Assert.Null(await Quiet(policy: (key, name) => key.StartsWith("HKCU") && name == "ExecutionPolicy" ? "AllSigned" : null).TryAsync(ManagerKind.Scoop, path, Ready(ManagerKind.Scoop, path), NoVersion, default));

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "apps", "scoop", "current", "CHANGELOG.md"), "nothing like a heading");
        Assert.Null(await Quiet().TryAsync(ManagerKind.Scoop, path, Ready(ManagerKind.Scoop, path), NoVersion, default));
        File.WriteAllText(path, "");
        Assert.Null(await Quiet().TryAsync(ManagerKind.Scoop, path, Ready(ManagerKind.Scoop, path), NoVersion, default));
    }

    // ── WinGet ─────────────────────────────────────────────────────────────────────────────────────────

    private sealed record WingetFiles(string Executable, string Package, string Index, string State);

    private WingetFiles WingetAt(bool installedDatabase = true)
    {
        var package = Path.Combine(folder, "WindowsApps", "Microsoft.DesktopAppInstaller_1.30.320.0_x64__8wekyb3d8bbwe");
        Directory.CreateDirectory(package);
        var executable = Path.Combine(package, "winget.exe");
        File.WriteAllText(executable, "winget");
        var index = Path.Combine(folder, "index.db");
        using (var db = SqliteDb.Create(index))
            db.Execute("""
                CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2');
                CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
                """);
        var state = Path.Combine(folder, "LocalState");
        var source = Path.Combine(state, "Microsoft.Winget.Source_8wekyb3d8bbwe");
        Directory.CreateDirectory(source);
        if (installedDatabase)
            using (var db = SqliteDb.Create(Path.Combine(source, "installed.db"))) db.Execute("CREATE TABLE manifest(rowid INTEGER PRIMARY KEY, id INT64)");
        return new(executable, package, index, state);
    }

    private ManagerFastHealth Winget(WingetFiles files, string? cache = null, Func<string, string, object?>? policy = null, Func<string, bool>? keyExists = null) =>
        new(cache) { Policy = policy ?? ((_, _) => null), PolicyKeyExists = keyExists ?? (_ => false), WingetPackageFolder = () => files.Package, WingetIndex = () => files.Index, WingetState = files.State };

    [Fact]
    public async Task WingetsVersionIsAskedOnceForAPackageAndThenRememberedOnDisk()
    {
        var files = WingetAt();
        var cache = Path.Combine(folder, "winget-version.json");
        var asked = 0;
        Task<string?> Version(CancellationToken _) { asked++; return Task.FromResult<string?>("v1.30.320\r\n"); }
        var status = Ready(ManagerKind.Winget, files.Executable);

        var first = (await Winget(files, cache).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default))!.Value;
        Assert.Equal("v1.30.320", first.Status.Version);
        Assert.Equal(1, asked);
        // A new run (a new process) knows it from the file; a new package (an update of WinGet) is asked again.
        Assert.Equal("v1.30.320", (await Winget(files, cache).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default))!.Value.Status.Version);
        Assert.Equal(1, asked);
        var updated = files with { Package = Path.Combine(folder, "WindowsApps", "Microsoft.DesktopAppInstaller_1.31.0.0_x64__8wekyb3d8bbwe") };
        Directory.CreateDirectory(updated.Package);
        File.WriteAllText(Path.Combine(updated.Package, "winget.exe"), "winget");
        await Winget(updated, cache).TryAsync(ManagerKind.Winget, Path.Combine(updated.Package, "winget.exe"), status, Version, default);
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task WingetThatCannotTellItsVersionOrIsNotTheRealOneIsAskedAboutItself()
    {
        var files = WingetAt();
        var status = Ready(ManagerKind.Winget, files.Executable);
        Assert.Null(await Winget(files).TryAsync(ManagerKind.Winget, files.Executable, status, _ => Task.FromResult<string?>(null), default));
        Assert.Null(await Winget(files).TryAsync(ManagerKind.Winget, files.Executable, status, _ => Task.FromResult<string?>("no number here"), default));
        // Some other file called winget.exe is never judged from WinGet's package.
        var planted = Path.Combine(folder, "winget.exe");
        File.WriteAllText(planted, "planted");
        Assert.Null(await Winget(files).TryAsync(ManagerKind.Winget, planted, Ready(ManagerKind.Winget, planted), _ => Task.FromResult<string?>("v1.0.0"), default));
    }

    [Fact]
    public async Task APolicyThatRestrictsWingetOrAddsASourceIsLeftToWingetItselfToReport()
    {
        var files = WingetAt();
        var status = Ready(ManagerKind.Winget, files.Executable);
        Task<string?> Version(CancellationToken _) => Task.FromResult<string?>("v1.30.320");
        foreach (var name in new[] { "EnableAppInstaller", "EnableWinGet", "EnableWindowsPackageManagerCommandLineInterfaces" })
            Assert.Null(await Winget(files, policy: (_, value) => value == name ? 0 : null).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default));
        Assert.Null(await Winget(files, keyExists: key => key.EndsWith("AdditionalSources", StringComparison.Ordinal)).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default));
        Assert.Null(await Winget(files, keyExists: key => key.EndsWith("AllowedSources", StringComparison.Ordinal)).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default));
        // A policy that says "enabled" changes nothing.
        Assert.NotNull(await Winget(files, policy: (_, _) => 1).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default));
    }

    [Fact]
    public async Task ABrokenIndexOrInstalledDatabaseSendsTheCheckToWingetSoBrokenWingetIsStillFound()
    {
        var files = WingetAt();
        var status = Ready(ManagerKind.Winget, files.Executable);
        Task<string?> Version(CancellationToken _) => Task.FromResult<string?>("v1.30.320");

        File.WriteAllText(Path.Combine(files.State, "Microsoft.Winget.Source_8wekyb3d8bbwe", "installed.db"), "this is not a database");
        Assert.Null(await Winget(files).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default));
        // A PC that never installed anything with WinGet has no installed database at all, which is fine.
        File.Delete(Path.Combine(files.State, "Microsoft.Winget.Source_8wekyb3d8bbwe", "installed.db"));
        Assert.NotNull(await Winget(files).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default));

        File.WriteAllText(files.Index, "corrupt");
        Assert.Null(await Winget(files).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default));
        File.Delete(files.Index);
        Assert.Null(await Winget(files).TryAsync(ManagerKind.Winget, files.Executable, status, Version, default));
    }

    // ── Through the health service ─────────────────────────────────────────────────────────────────────

    private sealed class Counting : ICommandRunner
    {
        public int Commands;
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Commands);
            return Task.FromResult(new CommandResult(0, "v2.8.0\r\nName Id Version\r\n---------------\r\n", ""));
        }
    }

    private sealed class Locator(string path) : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => path;
        public string PowerShell => "powershell.exe";
    }

    [Fact]
    public async Task TheHealthCheckStartsNothingWhenTheFilesProveTheManagerReadyAndEverythingWhenTheSourceIsChecked()
    {
        var path = ChocolateyAt();
        var runner = new Counting();
        var locator = new Locator(path);
        var health = new ManagerHealthService(new PackageService(runner, locator), runner, locator, (_, _) => null, Quiet());

        var (status, installed) = await health.CheckWithInventoryAsync(ManagerKind.Chocolatey);

        Assert.Equal(ManagerHealth.Ready, status.Health);
        Assert.Equal(0, runner.Commands);
        Assert.Equal("git", Assert.Single(installed!.Apps).Id);

        // Checking the source is a question only the manager can answer.
        await health.CheckAsync(ManagerKind.Chocolatey, checkSource: true);
        Assert.True(runner.Commands > 0);

        // Without the fast check (as in the tests of the command-line path) the manager is asked.
        var before = runner.Commands;
        await new ManagerHealthService(new PackageService(runner, locator), runner, locator, (_, _) => null).CheckAsync(ManagerKind.Chocolatey);
        Assert.True(runner.Commands > before);
    }
}
