using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace TidyWindow.Next.Tests;

[Collection("Processes")]
public sealed class ManagerRecoveryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task WorkingManagerIsVerifiedWithoutRunningAnyRepair()
    {
        using var fixture = new Fixture();
        var result = await fixture.Recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.True(result.Success); Assert.False(result.Changed); Assert.Null(result.LogDirectory);
        Assert.Equal(0, fixture.Runner.Repairs);
    }

    [Fact]
    public async Task MissingManagerInstallsThenVerifiesRealState()
    {
        using var fixture = new Fixture();
        fixture.Locator.Path = null;
        var result = await fixture.Recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.True(result.Success); Assert.True(result.Changed);
        Assert.Equal(ManagerHealth.Ready, result.Status.Health);
        Assert.Equal(1, fixture.Runner.Repairs);
    }

    [Fact]
    public async Task BrokenManagerPreservesPackageRecordsBeforeRepair()
    {
        using var fixture = new Fixture();
        fixture.Runner.Broken = true;
        var records = Path.Combine(fixture.Root, "lib", "git"); Directory.CreateDirectory(records);
        var record = Path.Combine(records, "git.nuspec"); File.WriteAllText(record, "<package>existing record</package>");
        var config = Path.Combine(fixture.Root, "config"); Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "chocolatey.config"), "<chocolatey />");
        var result = await fixture.Recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.True(result.Success);
        Assert.Equal(File.ReadAllText(record), File.ReadAllText(Path.Combine(result.LogDirectory!, "records", "git", "git.nuspec")));
        Assert.Equal("<chocolatey />", File.ReadAllText(Path.Combine(result.LogDirectory!, "config-chocolatey.config")));
    }

    [Fact]
    public async Task SuccessfulExitAloneCannotReportSuccessfulRepair()
    {
        using var fixture = new Fixture(); fixture.Runner.Broken = true; fixture.Runner.RepairWorks = false;
        var result = await fixture.Recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success); Assert.Equal(ManagerHealth.Unavailable, result.Status.Health);
    }

    [Fact]
    public async Task OfflineSourceDoesNotTriggerReinstallation()
    {
        using var fixture = new Fixture(); fixture.Runner.SourceError = "Network unreachable";
        var result = await fixture.Recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success); Assert.Equal(ManagerHealth.ConnectionIssue, result.Status.Health);
        Assert.Equal(0, fixture.Runner.Repairs);
    }

    [Fact]
    public async Task PolicyRestrictionDoesNotTriggerReinstallation()
    {
        using var fixture = new Fixture(); fixture.Runner.SourceError = "Operation blocked by Group Policy";
        var result = await fixture.Recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success); Assert.Equal(ManagerHealth.Restricted, result.Status.Health);
        Assert.Equal(0, fixture.Runner.Repairs);
    }

    [Fact]
    public async Task CorruptInventoryCannotBeReportedHealthy()
    {
        using var fixture = new Fixture(); fixture.Runner.Inventory = "Unrecognized output from a broken configuration";
        var health = new ManagerHealthService(fixture.Packages, fixture.Runner, fixture.Locator, (_, _) => null);
        var result = await health.CheckAsync(ManagerKind.Chocolatey);
        Assert.Equal(ManagerHealth.Unavailable, result.Health);
        Assert.Equal(ManagerProblem.Configuration, result.Problem);
    }

    [Fact]
    public async Task TheScriptsOwnErrorIsReportedFromTheJobFolderOrTheProtectedOne()
    {
        using var fixture = new Fixture(); fixture.Runner.Broken = true; fixture.Runner.RepairWorks = false;
        // An elevated run that could not write to the job folder leaves its result in its own folder under ProgramData, named after the job.
        fixture.Runner.OnRepair = job => { var mine = Path.Combine(fixture.ProtectedRoot, "Recovery", Path.GetFileName(job)); Directory.CreateDirectory(mine); File.WriteAllText(Path.Combine(mine, "result.json"), """{"exitCode":1,"error":"choco.exe does not carry a valid signature from Chocolatey Software (NotSigned), so it was not run."}"""); return new(1, "", ""); };
        var result = await fixture.Recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success);
        Assert.Contains("valid signature", result.Status.Detail);
    }

    [Fact]
    public async Task AnElevatedRepairThatOutlivesItsTimeKeepsTheGateUntilItEnds()
    {
        using var fixture = new Fixture(); fixture.Runner.Broken = true;
        string? job = null;
        fixture.Runner.OnRepair = folder => { job = folder; throw new InvalidOperationException("The installer is still running in its own window. Check that window before trying again."); };
        var recovery = new ManagerRecoveryService(fixture.Packages, fixture.Runner, fixture.Locator, _ => new(fixture.Root, ""), Path.Combine(fixture.DirectoryPath, "jobs"), (_, _) => null, fixture.ProtectedRoot)
        { LingerPoll = TimeSpan.FromMilliseconds(50), LingerLimit = TimeSpan.FromSeconds(20) };
        var result = await recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success);
        Assert.Contains("still running", result.Message);
        Assert.NotNull(recovery.Lingering);
        // Nothing else may start beside the administrator window: not another repair, not an install, not a bucket.
        Assert.False(await fixture.Packages.OperationGate.WaitAsync(0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.RecoverAsync(ManagerKind.Chocolatey));
        File.WriteAllText(Path.Combine(job!, "result.json"), """{"exitCode":0,"error":null}""");
        await recovery.Lingering.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(await fixture.Packages.OperationGate.WaitAsync(0));
        fixture.Packages.OperationGate.Release();
    }

    [Theory]
    [InlineData(ManagerKind.Winget, ManagerProblem.Executable, false)]
    [InlineData(ManagerKind.Winget, ManagerProblem.Source, true)]
    [InlineData(ManagerKind.Chocolatey, ManagerProblem.NotInstalled, true)]
    [InlineData(ManagerKind.Scoop, ManagerProblem.Executable, false)]
    public async Task RecoveryScriptsParseAndElevateOnlyRequiredOperations(ManagerKind kind, ManagerProblem problem, bool elevate)
    {
        using var fixture = new Fixture();
        var definition = ManagerDefinition.All.Single(x => x.Kind == kind);
        var command = fixture.Recovery.CreateCommand(new(definition, ManagerHealth.Unavailable, "", "manager.exe", "broken", problem), new(fixture.Root, ""), fixture.Root);
        Assert.Equal(elevate, command.Elevate);
        // Only hosts that administrators alone can change: an elevated run executes whatever file the path names.
        Assert.Equal(kind == ManagerKind.Scoop ? new ExecutableLocator().PowerShell : ElevatedProgram.WindowsPowerShell, command.FileName);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.Arguments[^1]));
        Assert.DoesNotContain("Remove-Item", script);
        // Nothing is unpacked by a module that could be planted in a profile. A script that runs with administrator rights never names a moving branch: what it fetches is
        // either hash-pinned or checked against the vendor's signature before it runs. Scoop is the account's own and never elevated, so it may take the latest of its official installer.
        Assert.DoesNotContain("Expand-Archive", script);
        if (elevate) Assert.DoesNotContain("master", script);
        Assert.Equal(kind == ManagerKind.Scoop, script.Contains("Install/master/install.ps1"));
        Assert.DoesNotContain("Invoke-WebRequest", script);
        // A run with administrator rights loads modules only from Windows' own folders and works in an administrator-only folder; the hardening comes before anything else runs.
        Assert.Equal(elevate, script.Contains("$PSModuleAutoLoadingPreference = 'None'"));
        if (elevate) Assert.True(script.IndexOf("$PSModuleAutoLoadingPreference = 'None'", StringComparison.Ordinal) < script.IndexOf("Add-Type", StringComparison.Ordinal));
        if (elevate) Assert.Contains("Use-ProtectedWorkspace", script);
        if (kind != ManagerKind.Winget) Assert.Contains("[IO.Compression.ZipFile]::ExtractToDirectory", script);
        output.WriteLine($"{kind}/{problem}: command line {command.Arguments.Sum(x => x.Length + 3)} characters");
        Assert.True(command.Arguments.Sum(x => x.Length + 3) < 30000, "Recovery command exceeds the Windows command-line limit.");
        var scriptFile = Path.Combine(fixture.Root, "parse-target.ps1"); File.WriteAllText(scriptFile, script);
        var parseScript = "$tokens=$null; $errors=$null; [Management.Automation.Language.Parser]::ParseFile('" + scriptFile.Replace("'", "''") + "',[ref]$tokens,[ref]$errors) | Out-Null; if($errors.Count) { $errors | ForEach-Object { [Console]::Error.WriteLine($_.Message) }; exit 1 }";
        var parsed = await new ProcessRunner().RunAsync(new(new ExecutableLocator().PowerShell,
            ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(parseScript))], TimeSpan.FromSeconds(10)));
        Assert.True(parsed.ExitCode == 0, parsed.Error);
    }

    [Fact]
    public void RootDirectoryCannotBeUsedAsAnAutomaticRepairTarget()
    {
        Assert.Throws<InvalidOperationException>(() => ManagerLocations.ValidateRoot(Path.GetPathRoot(Environment.SystemDirectory)!));
        Assert.Throws<InvalidOperationException>(() => ManagerLocations.ValidateRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        Assert.Throws<InvalidOperationException>(() => ManagerLocations.ValidateRoot("relative/path"));
    }

    // The scripts run for real here, in Windows PowerShell as in production, without administrator rights and with the download replaced by a stub
    // or a local server. The pinned downloads themselves are not fetched: tests must not depend on the network.
    private static string Literal(string value) => "'" + value.Replace("'", "''") + "'";

    private static async Task<CommandResult> RunScriptAsync(string host, string variables, string kind, string overrides)
    {
        var script = variables + ManagerRecoveryService.Resource("Common") + "\n" + overrides + "\n" + ManagerRecoveryService.Resource(kind) + "\n" + ManagerRecoveryService.Resource("Complete");
        return await new ProcessRunner().RunAsync(new(host, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], TimeSpan.FromSeconds(90)));
    }

    private static string Variables(string root, string job, string problem, string host, string configuration = "") =>
        $"$root={Literal(root)}; $configuration={Literal(configuration)}; $job={Literal(job)}; $problem={Literal(problem)}; $executable=''; $powershell={Literal(host)};\n";

    private static string ResultError(string job) =>
        System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(job, "result.json"))).RootElement.GetProperty("error").GetString() ?? "";

    [Fact]
    public async Task AnUnsignedChocolateyPackageIsNeverRun()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var marker = Path.Combine(fixture.DirectoryPath, "installer-ran.txt");
        // A package that looks right in every way except that nobody signed it: its installer would leave a marker if it ran.
        var staging = Path.Combine(fixture.DirectoryPath, "staging"); Directory.CreateDirectory(Path.Combine(staging, "tools", "chocolateyInstall"));
        File.WriteAllText(Path.Combine(staging, "tools", "chocolateyInstall.ps1"), $"Set-Content -LiteralPath '{marker}' -Value ran");
        File.WriteAllText(Path.Combine(staging, "tools", "chocolateysetup.psm1"), "function Initialize-Chocolatey {}");
        File.WriteAllBytes(Path.Combine(staging, "tools", "chocolateyInstall", "choco.exe"), [0x4D, 0x5A, 0, 0]);
        var fake = Path.Combine(fixture.DirectoryPath, "fake.nupkg"); ZipFile.CreateFromDirectory(staging, fake);
        var stub = $"function Download-Official([string]$uri, [string]$destination, [string]$sha256) {{ Copy-Item -LiteralPath {Literal(fake)} -Destination $destination }}";
        var result = await RunScriptAsync(ElevatedProgram.WindowsPowerShell, Variables(fixture.Root, job, "Executable", ElevatedProgram.WindowsPowerShell), "Chocolatey", stub);
        output.WriteLine(result.Output + result.Error);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("signature", ResultError(job));
        Assert.False(File.Exists(marker), "The unsigned installer ran.");
        Assert.False(File.Exists(Path.Combine(fixture.Root, "bin", "choco.exe")));
        Assert.True(File.Exists(Path.Combine(job, "operation.log")));
    }

    [Fact]
    public async Task ChocolateysOwnSignedFilesPassTheSignatureCheck()
    {
        var choco = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin", "choco.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(choco)) return;
        using var fixture = new Fixture();
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var script = Variables(fixture.Root, job, "Executable", ElevatedProgram.WindowsPowerShell) + ManagerRecoveryService.Resource("Common") + $"\nAssert-ChocolateySigned {Literal(choco)}\n" + ManagerRecoveryService.Resource("Complete");
        var result = await new ProcessRunner().RunAsync(new(ElevatedProgram.WindowsPowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], TimeSpan.FromSeconds(60)));
        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
    }

    [Fact]
    public async Task DownloadsFollowRedirectsOnlyToOfficialHostsAndKeepOnlyTheExpectedBytes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var payload = Encoding.ASCII.GetBytes("hello from the official source");
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        using var listener = new HttpListener();
        var port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                var path = context.Request.Url!.AbsolutePath;
                if (path == "/good") { context.Response.StatusCode = 302; context.Response.RedirectLocation = $"http://127.0.0.1:{port}/file"; }
                else if (path == "/elsewhere") { context.Response.StatusCode = 302; context.Response.RedirectLocation = $"http://localhost:{port}/file"; }
                else if (path == "/file") { context.Response.StatusCode = 200; await context.Response.OutputStream.WriteAsync(payload); }
                else context.Response.StatusCode = 404;
                context.Response.Close();
            }
        });
        try
        {
            // The test's own server stands in for the official hosts; the rule itself (every hop checked, bytes checked) is what runs.
            var overrides = "function Test-OfficialAddress([uri]$uri) { return $uri.Host -eq '127.0.0.1' }";
            var body = $$"""
                Download-Official 'http://127.0.0.1:{{port}}/good' (Join-Path $job 'a.bin') '{{hash}}'
                $caught = ''
                try { Download-Official 'http://127.0.0.1:{{port}}/elsewhere' (Join-Path $job 'b.bin') '{{hash}}' } catch { $caught = $_.Exception.Message }
                if ($caught -notlike 'Unexpected download address*') { throw "A redirect to another host was followed: $caught" }
                $caught = ''
                try { Download-Official 'http://127.0.0.1:{{port}}/file' (Join-Path $job 'c.bin') '{{new string('0', 64)}}' } catch { $caught = $_.Exception.Message }
                if ($caught -notlike '*expects*') { throw "Unexpected bytes were accepted: $caught" }
                """;
            var script = Variables(fixture.Root, job, "Executable", ElevatedProgram.WindowsPowerShell) + ManagerRecoveryService.Resource("Common") + "\n" + overrides + "\n" + body + "\n" + ManagerRecoveryService.Resource("Complete");
            var result = await new ProcessRunner().RunAsync(new(ElevatedProgram.WindowsPowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], TimeSpan.FromSeconds(60)));
            Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
            Assert.Equal(payload, File.ReadAllBytes(Path.Combine(job, "a.bin")));
            Assert.False(File.Exists(Path.Combine(job, "b.bin")));
        }
        finally { listener.Stop(); listener.Close(); await serving.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }); }
    }

    [Fact]
    public async Task ADownloadWithoutAHashIsKeptAndTheLatestAddressIsReadWithoutFollowingIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var payload = Encoding.ASCII.GetBytes("whatever the official source serves today");
        using var listener = new HttpListener();
        var port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                var path = context.Request.Url!.AbsolutePath;
                if (path == "/latest") { context.Response.StatusCode = 302; context.Response.RedirectLocation = $"http://127.0.0.1:{port}/tag/v9.9.9"; }
                else if (path == "/tag/v9.9.9") { context.Response.StatusCode = 200; await context.Response.OutputStream.WriteAsync(payload); }
                else context.Response.StatusCode = 404;
                context.Response.Close();
            }
        });
        try
        {
            var body = $$"""
                function Test-OfficialAddress([uri]$uri) { return $uri.Host -eq '127.0.0.1' }
                $next = Get-Redirect 'http://127.0.0.1:{{port}}/latest'
                if ($next -ne 'http://127.0.0.1:{{port}}/tag/v9.9.9') { throw "Wrong address: $next" }
                $caught = ''
                try { Get-Redirect 'http://127.0.0.1:{{port}}/tag/v9.9.9' | Out-Null } catch { $caught = $_.Exception.Message }
                if ($caught -notlike '*did not point to a newer address*') { throw "A page that is not a redirect was accepted: $caught" }
                $caught = ''
                try { Get-Redirect 'https://example.com/latest' | Out-Null } catch { $caught = $_.Exception.Message }
                if ($caught -notlike 'Unexpected download address*') { throw "An unofficial address was asked: $caught" }
                Download-Official $next (Join-Path $job 'kept.bin')
                """;
            var script = Variables(fixture.Root, job, "Executable", ElevatedProgram.WindowsPowerShell) + ManagerRecoveryService.Resource("Common") + "\n" + body + "\n" + ManagerRecoveryService.Resource("Complete");
            var result = await new ProcessRunner().RunAsync(new(ElevatedProgram.WindowsPowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], TimeSpan.FromSeconds(60)));
            Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
            Assert.Equal(payload, File.ReadAllBytes(Path.Combine(job, "kept.bin")));
        }
        finally { listener.Stop(); listener.Close(); await serving.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }); }
    }

    [Fact]
    public async Task AScoopReleaseAddressThatIsNotAVersionTagIsRefused()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        var core = Path.Combine(root, "apps", "scoop", "current");
        Directory.CreateDirectory(Path.Combine(core, "bin")); File.WriteAllText(Path.Combine(core, "bin", "scoop.ps1"), "throw 'Deliberately broken core'");
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var stub = "function Get-Redirect([string]$uri) { 'https://github.com/evil/Scoop/releases/tag/v0.6.0' }\nfunction Download-Official { throw 'Nothing may be downloaded' }";
        var result = await RunScriptAsync(host, Variables(root, job, "Executable", host), "Scoop", stub);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("did not name a Scoop release", ResultError(job));
        Assert.Contains("Deliberately broken core", File.ReadAllText(Path.Combine(core, "bin", "scoop.ps1")));
    }

    // Chocolatey's own package, as it sits on this PC if Chocolatey is installed: every file in it that can run must pass the package-wide check, and one more file must not.
    [Fact]
    public async Task ChocolateysOwnPackagePassesThePackageCheckAndAnExtraUnsignedProgramDoesNot()
    {
        var package = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "lib", "chocolatey", "chocolatey.nupkg");
        if (!OperatingSystem.IsWindows() || !File.Exists(package)) return;
        using var fixture = new Fixture();
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var unpacked = Path.Combine(fixture.DirectoryPath, "package");
        ZipFile.ExtractToDirectory(package, unpacked);
        string Script(string body) => Variables(fixture.Root, job, "Executable", ElevatedProgram.WindowsPowerShell) + ManagerRecoveryService.Resource("Common") + "\n" + body + "\n" + ManagerRecoveryService.Resource("Complete");
        async Task<CommandResult> Run(string body) => await new ProcessRunner().RunAsync(new(ElevatedProgram.WindowsPowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script(body)))], TimeSpan.FromSeconds(120)));

        var genuine = await Run($"Assert-ChocolateyPackageSigned {Literal(unpacked)}");
        Assert.True(genuine.ExitCode == 0, genuine.Output + genuine.Error + ResultError(job));

        File.WriteAllBytes(Path.Combine(unpacked, "tools", "chocolateyInstall", "tools", "planted.dll"), [0x4D, 0x5A, 0, 0]);
        var tampered = await Run($"Assert-ChocolateyPackageSigned {Literal(unpacked)}");
        Assert.Equal(1, tampered.ExitCode);
        Assert.Contains("planted.dll", ResultError(job));
    }

    private static int FreePort()
    {
        using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    [Fact]
    public async Task ABrokenScoopCoreIsReplacedFromThePinnedArchiveAndEverythingElseIsKept()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        var core = Path.Combine(root, "apps", "scoop", "current");
        Directory.CreateDirectory(Path.Combine(core, "bin")); File.WriteAllText(Path.Combine(core, "bin", "scoop.ps1"), "throw 'Deliberately broken core'");
        var keep = Path.Combine(root, "buckets", "custom", "bucket", "keep.json"); Directory.CreateDirectory(Path.GetDirectoryName(keep)!); File.WriteAllText(keep, """{"version":"1"}""");
        var persisted = Path.Combine(root, "persist", "keep.txt"); Directory.CreateDirectory(Path.GetDirectoryName(persisted)!); File.WriteAllText(persisted, "user data must survive");
        // A stand-in for the release archive, with the top folder the real one has.
        var staging = Path.Combine(fixture.DirectoryPath, "staging", "Scoop-0.6.0", "bin"); Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "scoop.ps1"), "Write-Output 'Current Scoop version:'; Write-Output 'v0.6.0 - Released at 2026-01-01'");
        var fake = Path.Combine(fixture.DirectoryPath, "fake.zip"); ZipFile.CreateFromDirectory(Path.Combine(fixture.DirectoryPath, "staging"), fake);
        var stub = "function Get-Redirect([string]$uri) { if ($uri -ne 'https://github.com/ScoopInstaller/Scoop/releases/latest') { throw \"unexpected $uri\" }; 'https://github.com/ScoopInstaller/Scoop/releases/tag/v0.6.0' }\n" + $"function Download-Official([string]$uri, [string]$destination, [string]$sha256 = '') {{ if ($uri -ne 'https://github.com/ScoopInstaller/Scoop/archive/refs/tags/v0.6.0.zip' -or $sha256) {{ throw \"unexpected $uri\" }}; Copy-Item -LiteralPath {Literal(fake)} -Destination $destination }}";
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var result = await RunScriptAsync(host, Variables(root, job, "Executable", host), "Scoop", stub);
        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        Assert.Contains("v0.6.0", File.ReadAllText(Path.Combine(core, "bin", "scoop.ps1")));
        Assert.NotEmpty(Directory.EnumerateDirectories(Path.GetDirectoryName(core)!, "current.tidywindow-backup-*"));
        Assert.Contains("Join-Path", File.ReadAllText(Path.Combine(root, "shims", "scoop.ps1")));
        Assert.True(File.Exists(Path.Combine(root, "shims", "scoop.cmd")));
        Assert.Equal("user data must survive", File.ReadAllText(persisted));
        Assert.True(File.Exists(keep));

        // A link where the core should be is not something the repair moves: whatever it points at is left alone.
        var linked = Path.Combine(fixture.DirectoryPath, "linked"); var elsewhere = Path.Combine(fixture.DirectoryPath, "elsewhere"); Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(Path.Combine(linked, "apps", "scoop"));
        var link = await new ProcessRunner().RunAsync(new(host, ["-NoProfile", "-NonInteractive", "-Command", $"New-Item -ItemType Junction -Path {Literal(Path.Combine(linked, "apps", "scoop", "current"))} -Target {Literal(elsewhere)} | Out-Null"], TimeSpan.FromSeconds(30)));
        Assert.True(link.ExitCode == 0, link.Error);
        var job2 = Path.Combine(fixture.DirectoryPath, "job2"); Directory.CreateDirectory(job2);
        var refused = await RunScriptAsync(host, Variables(linked, job2, "Executable", host), "Scoop", stub);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("link", ResultError(job2));
        Assert.True(Directory.Exists(elsewhere));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        // A junction is removed on its own (not recursively), so that its target is never touched through it.
        Directory.Delete(Path.Combine(linked, "apps", "scoop", "current"));
    }

    [Fact]
    public async Task UpdatingAWorkingManagerRunsTheScriptAndReportsTheVersionItEndsOn()
    {
        using var fixture = new Fixture();
        fixture.Runner.OnRepair = job => { fixture.Runner.Version = "2.8.0"; return new(0, "Updated", ""); };
        var progress = new List<string>();
        var result = await fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey, new Progress<string>(progress.Add));
        Assert.True(result.Success); Assert.True(result.Changed);
        Assert.Equal(1, fixture.Runner.Repairs);
        Assert.Equal("2.8.0", result.Status.Version);
        Assert.Contains("2.7.5", result.Message); Assert.Contains("2.8.0", result.Message);
        // The same backups as a repair are taken before the manager is touched.
        Assert.NotNull(result.LogDirectory); Assert.True(File.Exists(Path.Combine(result.LogDirectory!, "before.json")));
        Assert.True(await fixture.Packages.OperationGate.WaitAsync(0), "The gate was not released.");
        fixture.Packages.OperationGate.Release();
    }

    [Fact]
    public async Task AnUpdateThatLeavesTheVersionAloneSaysSoInsteadOfClaimingAChange()
    {
        using var fixture = new Fixture();
        var result = await fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey);
        Assert.True(result.Success);
        Assert.Contains("still reports version 2.7.5", result.Message);
    }

    [Fact]
    public async Task ABrokenManagerIsRepairedBeforeItIsUpdatedNotInstead()
    {
        using var fixture = new Fixture();
        fixture.Runner.Broken = true;
        var result = await fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success); Assert.False(result.Changed);
        Assert.Equal(0, fixture.Runner.Repairs);
        Assert.Contains("repair", result.Message, StringComparison.OrdinalIgnoreCase);

        fixture.Locator.Path = null;
        var missing = await fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey);
        Assert.False(missing.Success); Assert.Equal(0, fixture.Runner.Repairs);
    }

    [Fact]
    public async Task AnOfflineManagerIsNotUpdatedAndIsLeftAlone()
    {
        using var fixture = new Fixture(); fixture.Runner.SourceError = "Network unreachable";
        var result = await fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success); Assert.Equal(0, fixture.Runner.Repairs);
        Assert.Equal(ManagerHealth.ConnectionIssue, result.Status.Health);
    }

    [Fact]
    public async Task AFailedUpdateOfAManagerThatStillWorksDoesNotMarkItAsNeedingRepair()
    {
        using var fixture = new Fixture();
        fixture.Runner.OnRepair = job =>
        {
            File.WriteAllText(Path.Combine(job, "result.json"), """{"exitCode":1,"error":"The download from the release address answered 503."}""");
            return new(1, "", "");
        };
        var result = await fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success); Assert.True(result.Changed);
        Assert.Equal(ManagerHealth.Ready, result.Status.Health);
        Assert.Contains("503", result.Status.Detail);
        Assert.Contains("update could not be completed", result.Message);
        // A repair that fails does still mark it, as before.
        using var repair = new Fixture(); repair.Runner.Broken = true; repair.Runner.RepairWorks = false;
        Assert.Equal(ManagerHealth.Unavailable, (await repair.Recovery.RecoverAsync(ManagerKind.Chocolatey)).Status.Health);
    }

    [Fact]
    public async Task AnUpdateAndARepairNeverRunTogether()
    {
        using var fixture = new Fixture();
        Assert.True(await fixture.Packages.OperationGate.WaitAsync(0));
        try { await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey)); }
        finally { fixture.Packages.OperationGate.Release(); }
    }

    [Theory]
    [InlineData(ManagerKind.Winget, false)]
    [InlineData(ManagerKind.Chocolatey, true)]
    [InlineData(ManagerKind.Scoop, false)]
    public async Task UpdateScriptsParseAndOnlyChocolateyAsksForAdministratorRights(ManagerKind kind, bool elevate)
    {
        using var fixture = new Fixture();
        var definition = ManagerDefinition.All.Single(x => x.Kind == kind);
        // The status is a working one: a source problem on a working manager must not turn an update into the elevated source repair.
        var command = fixture.Recovery.CreateCommand(new(definition, ManagerHealth.Ready, "1.0.0", "manager.exe", "Ready"), new(fixture.Root, ""), fixture.Root, update: true);
        Assert.Equal(elevate, command.Elevate);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.Arguments[^1]));
        Assert.Contains("$problem='Update'", script);
        Assert.DoesNotContain("Remove-Item", script);
        Assert.DoesNotContain("Invoke-WebRequest", script);
        if (elevate) Assert.DoesNotContain("master", script);
        Assert.Equal(elevate, script.Contains("$PSModuleAutoLoadingPreference = 'None'"));
        if (kind == ManagerKind.Winget) { Assert.Contains("Add-AppxPackage -Path", script); Assert.Contains("-ForceApplicationShutdown", script); Assert.DoesNotContain("winget upgrade", script); }
        if (kind == ManagerKind.Scoop) Assert.Contains(" update", script);
        output.WriteLine($"{kind}/Update: command line {command.Arguments.Sum(x => x.Length + 3)} characters");
        Assert.True(command.Arguments.Sum(x => x.Length + 3) < 30000, "Update command exceeds the Windows command-line limit.");
        var scriptFile = Path.Combine(fixture.Root, "parse-target.ps1"); File.WriteAllText(scriptFile, script);
        var parseScript = "$tokens=$null; $errors=$null; [Management.Automation.Language.Parser]::ParseFile('" + scriptFile.Replace("'", "''") + "',[ref]$tokens,[ref]$errors) | Out-Null; if($errors.Count) { $errors | ForEach-Object { [Console]::Error.WriteLine($_.Message) }; exit 1 }";
        var parsed = await new ProcessRunner().RunAsync(new(new ExecutableLocator().PowerShell,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(parseScript))], TimeSpan.FromSeconds(10)));
        Assert.True(parsed.ExitCode == 0, parsed.Error);
    }

    [Fact]
    public async Task AWorkingScoopWithGitIsUpdatedByItsOwnUpdaterAndItsCoreIsKept()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        var core = Path.Combine(root, "apps", "scoop", "current");
        var marker = Path.Combine(fixture.DirectoryPath, "updated.txt");
        Directory.CreateDirectory(Path.Combine(core, "bin"));
        File.WriteAllText(Path.Combine(core, "bin", "scoop.ps1"), $"if ($args[0] -eq 'update') {{ Set-Content -LiteralPath {Literal(marker)} -Value updated; exit 0 }}\nWrite-Output 'Current Scoop version:'; Write-Output 'v0.5.0'");
        // Git is found beside Scoop's own shims even when it is on no PATH.
        Directory.CreateDirectory(Path.Combine(root, "shims")); File.WriteAllBytes(Path.Combine(root, "shims", "git.exe"), [0x4D, 0x5A, 0, 0]);
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var result = await RunScriptAsync(host, Variables(root, job, "Update", host), "Scoop", "function Download-Official { throw 'Nothing may be downloaded when Scoop can update itself' }");
        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        Assert.True(File.Exists(marker), "Scoop's own updater did not run.");
        Assert.Empty(Directory.EnumerateDirectories(Path.GetDirectoryName(core)!, "current.tidywindow-backup-*"));
    }

    [Fact]
    public async Task AFailingScoopUpdaterFailsTheUpdateInsteadOfHidingIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        var core = Path.Combine(root, "apps", "scoop", "current");
        Directory.CreateDirectory(Path.Combine(core, "bin"));
        File.WriteAllText(Path.Combine(core, "bin", "scoop.ps1"), "if ($args[0] -eq 'update') { exit 1 }\nWrite-Output 'v0.5.0'");
        Directory.CreateDirectory(Path.Combine(root, "shims")); File.WriteAllBytes(Path.Combine(root, "shims", "git.exe"), [0x4D, 0x5A, 0, 0]);
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var result = await RunScriptAsync(host, Variables(root, job, "Update", host), "Scoop", "");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Updating Scoop and its buckets", ResultError(job));
    }

    [Fact]
    public async Task AWorkingScoopWithoutGitHasOnlyItsCoreReplacedFromTheOfficialRelease()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        var core = Path.Combine(root, "apps", "scoop", "current");
        var marker = Path.Combine(fixture.DirectoryPath, "updated.txt");
        Directory.CreateDirectory(Path.Combine(core, "bin"));
        File.WriteAllText(Path.Combine(core, "bin", "scoop.ps1"), $"if ($args[0] -eq 'update') {{ Set-Content -LiteralPath {Literal(marker)} -Value updated; exit 0 }}\nWrite-Output 'v0.5.0'");
        var keep = Path.Combine(root, "buckets", "custom", "bucket", "keep.json"); Directory.CreateDirectory(Path.GetDirectoryName(keep)!); File.WriteAllText(keep, """{"version":"1"}""");
        var persisted = Path.Combine(root, "persist", "keep.txt"); Directory.CreateDirectory(Path.GetDirectoryName(persisted)!); File.WriteAllText(persisted, "user data must survive");
        var staging = Path.Combine(fixture.DirectoryPath, "staging", "Scoop-0.6.0", "bin"); Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "scoop.ps1"), "Write-Output 'Current Scoop version:'; Write-Output 'v0.6.0 - Released at 2026-01-01'");
        var fake = Path.Combine(fixture.DirectoryPath, "fake.zip"); ZipFile.CreateFromDirectory(Path.Combine(fixture.DirectoryPath, "staging"), fake);
        // No Git anywhere: not on the PATH of this script and not among Scoop's shims.
        var stub = "$env:PATH = Join-Path $env:SystemRoot 'System32'\n"
            + "function Get-Redirect([string]$uri) { 'https://github.com/ScoopInstaller/Scoop/releases/tag/v0.6.0' }\n"
            + $"function Download-Official([string]$uri, [string]$destination, [string]$sha256 = '') {{ Copy-Item -LiteralPath {Literal(fake)} -Destination $destination }}";
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var result = await RunScriptAsync(host, Variables(root, job, "Update", host), "Scoop", stub);
        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        Assert.False(File.Exists(marker), "Scoop's updater needs Git and must not have been run without it.");
        Assert.Contains("v0.6.0", File.ReadAllText(Path.Combine(core, "bin", "scoop.ps1")));
        Assert.NotEmpty(Directory.EnumerateDirectories(Path.GetDirectoryName(core)!, "current.tidywindow-backup-*"));
        Assert.Equal("user data must survive", File.ReadAllText(persisted));
        Assert.True(File.Exists(keep));
    }

    private const string Microsoft = "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US";

    /// <summary>Runs WinGet's update script with the release, the install and Microsoft's recovery module replaced by stubs that write down what they were asked.</summary>
    private static async Task<(CommandResult Result, string[] Calls, string Job)> RunWingetUpdateAsync(Fixture fixture, string name, string? identity, string digestFile = "{digest}  Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle\r\n")
    {
        var digest = new string('a', 32) + new string('B', 32);
        var job = Path.Combine(fixture.DirectoryPath, "job-" + name); Directory.CreateDirectory(job);
        var staging = Path.Combine(fixture.DirectoryPath, "bundle-" + name); Directory.CreateDirectory(Path.Combine(staging, "AppxMetadata"));
        if (identity is null) File.WriteAllText(Path.Combine(staging, "readme.txt"), "x");
        else File.WriteAllText(Path.Combine(staging, "AppxMetadata", "AppxBundleManifest.xml"), $"""<?xml version="1.0" encoding="utf-8"?><Bundle xmlns="http://schemas.microsoft.com/appx/2013/bundle" SchemaVersion="6.0.0.0">{identity}<Packages /></Bundle>""");
        var bundle = Path.Combine(fixture.DirectoryPath, name + ".msixbundle"); ZipFile.CreateFromDirectory(staging, bundle);
        var digests = Path.Combine(fixture.DirectoryPath, name + ".txt"); File.WriteAllText(digests, digestFile.Replace("{digest}", digest));
        var log = Path.Combine(fixture.DirectoryPath, name + "-calls.txt");
        const string release = "https://github.com/microsoft/winget-cli/releases/download/v9.9.999/Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
        var stub = $$"""
            function Get-Redirect([string]$uri) { if ($uri -ne 'https://github.com/microsoft/winget-cli/releases/latest') { throw "unexpected $uri" }; 'https://github.com/microsoft/winget-cli/releases/tag/v9.9.999' }
            function Download-Official([string]$uri, [string]$destination, [string]$sha256 = '') {
                Add-Content -LiteralPath {{Literal(log)}} -Value "download $uri hash=$sha256"
                if ($uri -eq '{{release}}.txt') { Copy-Item -LiteralPath {{Literal(digests)}} -Destination $destination }
                elseif ($uri -eq '{{release}}.msixbundle') { Copy-Item -LiteralPath {{Literal(bundle)}} -Destination $destination }
                else { throw "unexpected $uri" }
            }
            function Add-AppxPackage { [CmdletBinding()] param([Parameter(Mandatory)][string]$Path, [switch]$ForceApplicationShutdown); Add-Content -LiteralPath {{Literal(log)}} -Value "install shutdown=$ForceApplicationShutdown file=$(Split-Path -Leaf $Path)" }
            function Import-Module { }
            function Get-Module { [pscustomobject]@{ Version = [version]'1.0' } }
            function Repair-WinGetPackageManager { Add-Content -LiteralPath {{Literal(log)}} -Value 'microsoft-recovery' }
            """;
        var result = await RunScriptAsync(ElevatedProgram.WindowsPowerShell, Variables(fixture.Root, job, "Update", ElevatedProgram.WindowsPowerShell), "WingetUpdate", stub);
        return (result, File.Exists(log) ? File.ReadAllLines(log) : [], job);
    }

    [Fact]
    public async Task TheWingetUpdateInstallsTheReleaseBundleOnlyOnceItsPublishedHashAndIdentityHaveBeenChecked()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var (result, calls, job) = await RunWingetUpdateAsync(fixture, "genuine", $"""<Identity Name="Microsoft.DesktopAppInstaller" Publisher="{Microsoft}" Version="2026.1.1.0" />""");
        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        var digest = new string('a', 32) + new string('B', 32);
        const string release = "https://github.com/microsoft/winget-cli/releases/download/v9.9.999/Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
        // The bundle is downloaded against the hash the release published beside it, and only then installed, out of winget.exe's own process.
        Assert.Contains($"download {release}.msixbundle hash={digest}", calls);
        Assert.Contains("install shutdown=True file=AppInstaller.msixbundle", calls);
        Assert.True(Array.FindIndex(calls, x => x.StartsWith("install")) > Array.FindIndex(calls, x => x.Contains(".msixbundle hash=")));
        Assert.DoesNotContain("microsoft-recovery", calls);
    }

    [Theory]
    [InlineData("other-app", """<Identity Name="Contoso.Tool" Publisher="CN=Microsoft Corporation, O=Microsoft Corporation, C=US" Version="1.0.0.0" />""")]
    [InlineData("other-publisher", """<Identity Name="Microsoft.DesktopAppInstaller" Publisher="CN=Contoso Ltd, O=Contoso Ltd, C=US" Version="1.0.0.0" />""")]
    [InlineData("lookalike", """<Identity Name="Microsoft.DesktopAppInstaller" Publisher="CN=Microsoft Corporation Fake, O=Evil" Version="1.0.0.0" />""")]
    [InlineData("no-manifest", null)]
    public async Task ABundleThatIsNotMicrosoftsAppInstallerIsNeverInstalledAndMicrosoftsOwnRecoveryTakesOver(string name, string? identity)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var (result, calls, job) = await RunWingetUpdateAsync(fixture, name, identity);
        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        Assert.DoesNotContain(calls, x => x.StartsWith("install"));
        Assert.Contains("microsoft-recovery", calls);
        Assert.Contains("did not work", result.Output);
    }

    [Fact]
    public async Task AReleaseThatPublishesNoHashIsNeverInstalled()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var (result, calls, job) = await RunWingetUpdateAsync(fixture, "no-hash", $"""<Identity Name="Microsoft.DesktopAppInstaller" Publisher="{Microsoft}" Version="1.0.0.0" />""", "not a digest\r\n");
        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        Assert.DoesNotContain(calls, x => x.StartsWith("install"));
        Assert.DoesNotContain(calls, x => x.Contains(".msixbundle hash="));
        Assert.Contains("microsoft-recovery", calls);
    }

    /// <summary>
    /// The WinGet update script as it ships, against the real release: the real redirect, the real download from the official host checked against the hash the release
    /// publishes, the real manifest check and the real install. Only Microsoft's PSGallery recovery module is stood in for, so that a refused install is reported
    /// instead of quietly turning into a module install and a repair.
    /// </summary>
    [LiveFact(LiveGate.Live, LiveGate.Download)]
    public async Task LiveWingetUpdateDownloadsChecksAndInstallsTheRealReleaseBundle()
    {
        using var fixture = new Fixture();
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);
        var calls = Path.Combine(fixture.DirectoryPath, "calls.txt");
        var before = new ExecutableLocator().Find(ManagerKind.Winget);
        output.WriteLine("winget before: " + before);
        var stub = $$"""
            function Get-Module { [pscustomobject]@{ Version = [version]'1.0' } }
            function Repair-WinGetPackageManager { Add-Content -LiteralPath {{Literal(calls)}} -Value 'microsoft-recovery' }
            """;
        var script = Variables(fixture.Root, job, "Update", ElevatedProgram.WindowsPowerShell) + ManagerRecoveryService.Resource("Common") + "\n" + stub + "\n"
            + ManagerRecoveryService.Resource("WingetUpdate") + "\n" + ManagerRecoveryService.Resource("Complete");
        var result = await new ProcessRunner().RunAsync(new(ElevatedProgram.WindowsPowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], TimeSpan.FromMinutes(10)));
        output.WriteLine($"exit {result.ExitCode}\n{result.Output}\n{result.Error}");
        output.WriteLine("result.json: " + File.ReadAllText(Path.Combine(job, "result.json")));
        output.WriteLine("calls: " + (File.Exists(calls) ? File.ReadAllText(calls) : "(none)"));
        output.WriteLine("work folder: " + string.Join(", ", Directory.EnumerateFiles(job).Select(x => Path.GetFileName(x) + " " + new FileInfo(x).Length)));
        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        // WinGet still answers after the update, from the same or a newer App Installer package.
        var version = await new ProcessRunner().RunAsync(new(new ExecutableLocator().Find(ManagerKind.Winget)!, ["--version"], TimeSpan.FromSeconds(20)));
        output.WriteLine("winget after: " + version.Output.Trim());
        Assert.Equal(0, version.ExitCode);
    }

    [LiveFact]
    public async Task LiveManagersAreHealthyAndRecoveryIsIdempotentWhenExplicitlyEnabled()
    {
        var runner = new ProcessRunner(); var locator = new ExecutableLocator(); var packages = new PackageService(runner, locator);
        var health = new ManagerHealthService(packages, runner, locator);
        var recovery = new ManagerRecoveryService(packages, runner, locator);
        foreach (var manager in ManagerDefinition.All)
        {
            var status = await health.CheckAsync(manager.Kind, true);
            output.WriteLine($"{manager.Name}: {status.Health} {status.Version}. {status.Detail}");
            Assert.Equal(ManagerHealth.Ready, status.Health);
            var result = await recovery.RecoverAsync(manager.Kind);
            Assert.True(result.Success, result.Status.Detail);
            Assert.False(result.Changed);
        }
    }

    // ---- an update that fails without a word, and what Scoop does when git will not open its folders ----

    [Theory]
    [InlineData(-1073741510, "The administrator window was closed before the operation finished.")]
    [InlineData(5, "The command exited with code 5 without reporting an error.")]
    public async Task AnUpdateThatFailsWithoutAnythingToSayNeverBlamesTheHealthyManagersOwnDescription(int exit, string expected)
    {
        using var fixture = new Fixture();
        fixture.Runner.OnRepair = _ => new(exit, "", "");
        var result = await fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success);
        // A manager that still works afterwards is still working; what it must not do is give "…verified." as the reason.
        Assert.Equal(ManagerHealth.Ready, result.Status.Health);
        Assert.Contains(expected, result.Status.Detail);
        Assert.DoesNotContain("verified", result.Status.Detail);
    }

    [Fact]
    public async Task ARepairThatFailsWithoutAnythingToSayStillReportsWhatIsWrongWithTheManager()
    {
        using var fixture = new Fixture(); fixture.Runner.Broken = true; fixture.Runner.RepairWorks = false;
        fixture.Runner.OnRepair = _ => new(1, "", "");
        var result = await fixture.Recovery.RecoverAsync(ManagerKind.Chocolatey);
        Assert.False(result.Success);
        Assert.Equal(ManagerHealth.Unavailable, result.Status.Health);
        Assert.False(string.IsNullOrWhiteSpace(result.Status.Detail));
    }

    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class Immediate<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public async Task TheScriptsOwnMilestonesAndTheRunnersNoticesReachTheProgressButErrorsDoNot()
    {
        using var fixture = new Fixture();
        fixture.Runner.Spy = command =>
        {
            command.Progress!.Report(new("Approve the Windows administrator prompt. Output will appear here.", CommandOutputKind.Notice));
            command.Progress.Report(new("Downloading the latest Chocolatey package...\r\n", CommandOutputKind.Output));
            command.Progress.Report(new("   \n", CommandOutputKind.Output));
            command.Progress.Report(new("a stderr line", CommandOutputKind.Error));
        };
        var lines = new List<string>();
        // Progress<T> posts to the thread pool when there is no context, so reports could land after the asserts. A context that runs them inline makes the order and the timing fixed.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineContext());
        try { await fixture.Recovery.UpdateAsync(ManagerKind.Chocolatey, new Immediate<string>(lines.Add)); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Assert.Contains("Approve the Windows administrator prompt. Output will appear here.", lines);
        Assert.Contains("Downloading the latest Chocolatey package...", lines);
        Assert.DoesNotContain("a stderr line", lines);
        Assert.DoesNotContain(lines, x => x.Trim().Length == 0);
    }

    [Fact]
    public void AnElevatedRecoveryAlsoSaysWhatItIsAsFieldsForTheAdministratorHelper()
    {
        using var fixture = new Fixture();
        var job = Path.Combine(fixture.DirectoryPath, "jobs", "20261210-101500-" + new string('a', 32));
        ManagerStatus Status(ManagerKind kind, ManagerProblem problem) => new(ManagerDefinition.All.Single(x => x.Kind == kind), ManagerHealth.Unavailable, "", "manager.exe", "broken", problem);

        var choco = fixture.Recovery.CreateCommand(Status(ManagerKind.Chocolatey, ManagerProblem.Executable), new(fixture.Root, ""), job);
        Assert.True(choco.Elevate);
        Assert.Equal(new RecoveryRequest(ManagerKind.Chocolatey, false, ManagerProblem.Executable, job), choco.Recovery);
        var update = fixture.Recovery.CreateCommand(Status(ManagerKind.Chocolatey, ManagerProblem.None), new(fixture.Root, ""), job, update: true);
        Assert.Equal(new RecoveryRequest(ManagerKind.Chocolatey, true, ManagerProblem.None, job), update.Recovery);
        Assert.Equal(new RecoveryRequest(ManagerKind.Winget, false, ManagerProblem.Source, job), fixture.Recovery.CreateCommand(Status(ManagerKind.Winget, ManagerProblem.Source), new(fixture.Root, ""), job).Recovery);
        // Nothing that is not elevated, and nothing the helper would refuse, is described as a request.
        Assert.Null(fixture.Recovery.CreateCommand(Status(ManagerKind.Winget, ManagerProblem.Executable), new(fixture.Root, ""), job).Recovery);
        Assert.Null(fixture.Recovery.CreateCommand(Status(ManagerKind.Scoop, ManagerProblem.Executable), new(fixture.Root, ""), job).Recovery);
    }

    private static string FakeGit(string folder, bool remembers)
    {
        Directory.CreateDirectory(folder);
        // Refuses a repository with git's own words (and exit code 128) until it has been told, with `config --global --add safe.directory`, that the folder is safe.
        var script = """
            @echo off
            setlocal enabledelayedexpansion
            set "store=%~dp0safe.txt"
            if /i "%~1"=="-C" (
              set "repo=%~2"
              set "repo=!repo:\=/!"
              if exist "%store%" (findstr /x /i /c:"!repo!" "%store%" >nul && exit /b 0)
              echo fatal: detected dubious ownership in repository at '!repo!' 1>&2
              exit /b 128
            )
            if /i "%~1"=="config" (
              if /i "%~3"=="--get-all" (
                if exist "%store%" (type "%store%" & exit /b 0)
                exit /b 1
              )
              if /i "%~3"=="--add" (
                REMEMBER
                exit /b 0
              )
            )
            exit /b 0
            """.Replace("REMEMBER", remembers ? "(echo %~5)>>\"%store%\"" : "rem not remembered");
        File.WriteAllText(Path.Combine(folder, "git.cmd"), script.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        return folder;
    }

    // A Scoop core whose entry point, like the real bin\scoop.ps1, runs git and ends without exit $LASTEXITCODE.
    private static void FakeScoop(string root, params string[] buckets)
    {
        var core = Path.Combine(root, "apps", "scoop", "current");
        Directory.CreateDirectory(Path.Combine(core, "bin")); Directory.CreateDirectory(Path.Combine(core, ".git"));
        File.WriteAllText(Path.Combine(core, "bin", "scoop.ps1"),
            "$core = Split-Path -Parent $PSScriptRoot\n$out = & git -C $core rev-parse --git-dir 2>&1\nif ($LASTEXITCODE -ne 0) { Write-Output \"$out\"; return }\nWrite-Output 'Current Scoop version:'; Write-Output 'v0.5.0'");
        foreach (var bucket in buckets) Directory.CreateDirectory(Path.Combine(root, "buckets", bucket));
    }

    private const string NoDownloads = "function Get-Redirect { throw 'REDIRECT-REACHED' }\nfunction Download-Official { throw 'DOWNLOAD-REACHED' }";

    [Fact]
    public async Task ScoopFoldersGitRefusesAsDubiousAreAllowedOneByOneAndTheCoreIsThenFoundWorking()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        FakeScoop(root, "main", "extras", "notarepo");
        Directory.CreateDirectory(Path.Combine(root, "buckets", "main", ".git")); Directory.CreateDirectory(Path.Combine(root, "buckets", "extras", ".git"));
        var bin = FakeGit(Path.Combine(fixture.DirectoryPath, "bin"), remembers: true);
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);

        var result = await RunScriptAsync(host, Variables(root, job, "Executable", host), "Scoop", $"$env:PATH = {Literal(bin)} + ';' + $env:PATH\n{NoDownloads}");

        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        var safe = File.ReadAllLines(Path.Combine(bin, "safe.txt")).Select(x => x.Trim()).ToArray();
        string Forward(string path) => path.Replace('\\', '/');
        Assert.Equal(3, safe.Length);
        Assert.Contains(Forward(Path.Combine(root, "apps", "scoop", "current")), safe, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Forward(Path.Combine(root, "buckets", "main")), safe, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Forward(Path.Combine(root, "buckets", "extras")), safe, StringComparer.OrdinalIgnoreCase);
        // Only Scoop's own folders: never everything, and never a folder that is not a repository.
        Assert.DoesNotContain("*", safe);
        Assert.DoesNotContain(safe, x => x.Contains("notarepo"));
        // The core was found working, so nothing was downloaded to replace it.
        Assert.Contains("Current Scoop version", File.ReadAllText(Path.Combine(root, "apps", "scoop", "current", "bin", "scoop.ps1")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root, "apps", "scoop"), "current.tidywindow-backup-*"));
        Assert.Contains("Allowed Git to use", result.Output);
    }

    [Fact]
    public async Task AFolderAlreadyAllowedIsNotAddedAgain()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        FakeScoop(root);
        var bin = FakeGit(Path.Combine(fixture.DirectoryPath, "bin"), remembers: true);
        var core = Path.Combine(root, "apps", "scoop", "current").Replace('\\', '/');
        File.WriteAllText(Path.Combine(bin, "safe.txt"), core + "\r\n");
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);

        var result = await RunScriptAsync(host, Variables(root, job, "Executable", host), "Scoop", $"$env:PATH = {Literal(bin)} + ';' + $env:PATH\n{NoDownloads}");

        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        Assert.Equal([core], File.ReadAllLines(Path.Combine(bin, "safe.txt")).Select(x => x.Trim()).Where(x => x.Length > 0));
        Assert.DoesNotContain("Allowed Git to use", result.Output);
    }

    [Fact]
    public async Task AScoopEntryPointWhoseGitFailedIsNotTakenForWorkingJustBecauseItsHostExitedWithZero()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        FakeScoop(root);
        // Git that never accepts the folder: the entry point prints git's refusal and, like the real one, simply ends. Run with -File that is exit code 0.
        var bin = FakeGit(Path.Combine(fixture.DirectoryPath, "bin"), remembers: false);
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);

        var result = await RunScriptAsync(host, Variables(root, job, "Executable", host), "Scoop", $"$env:PATH = {Literal(bin)} + ';' + $env:PATH\n{NoDownloads}");

        // The core was judged broken, so the script went to replace it (the stand-in for the release lookup is what stopped it).
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("REDIRECT-REACHED", ResultError(job));
        Assert.Contains("dubious ownership", result.Output);
    }

    [Fact]
    public async Task AnEntryPointThatPrintsGitsRefusalButEndsNormallyIsStillABrokenCore()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        var core = Path.Combine(root, "apps", "scoop", "current");
        Directory.CreateDirectory(Path.Combine(core, "bin"));
        File.WriteAllText(Path.Combine(core, "bin", "scoop.ps1"), "Write-Output 'fatal: detected dubious ownership in repository at ''C:/x'''");
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);

        var result = await RunScriptAsync(host, Variables(root, job, "Executable", host), "Scoop", NoDownloads);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("REDIRECT-REACHED", ResultError(job));
    }

    [Fact]
    public async Task AWorkingScoopStillReportsItsVersionAndIsLeftAlone()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var host = new ExecutableLocator().PowerShell;
        var root = Path.Combine(fixture.DirectoryPath, "scoop");
        var core = Path.Combine(root, "apps", "scoop", "current");
        Directory.CreateDirectory(Path.Combine(core, "bin"));
        File.WriteAllText(Path.Combine(core, "bin", "scoop.ps1"), "Write-Output 'Current Scoop version:'; Write-Output 'v0.5.0'");
        var job = Path.Combine(fixture.DirectoryPath, "job"); Directory.CreateDirectory(job);

        var result = await RunScriptAsync(host, Variables(root, job, "Executable", host), "Scoop", NoDownloads);

        Assert.True(result.ExitCode == 0, result.Output + result.Error + ResultError(job));
        Assert.Contains("v0.5.0", result.Output);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root, "apps", "scoop"), "current.tidywindow-backup-*"));
    }

    private sealed class Fixture : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "TidyWindow-Recovery-Tests", Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(DirectoryPath, "manager");
        public string ProtectedRoot => Path.Combine(DirectoryPath, "protected");
        public Locator Locator { get; } = new();
        public FakeRunner Runner { get; }
        public PackageService Packages { get; }
        public ManagerRecoveryService Recovery { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Runner = new(Locator); Packages = new(Runner, Locator);
            // Tests work in temporary folders, which the elevated-program rule would refuse, so the rule is stood down here and tested on its own.
            Recovery = new(Packages, Runner, Locator, _ => new(Root, ""), Path.Combine(DirectoryPath, "jobs"), (_, _) => null, ProtectedRoot);
        }
        public void Dispose()
        {
            var expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TidyWindow-Recovery-Tests")) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(DirectoryPath).StartsWith(expected, StringComparison.OrdinalIgnoreCase)) try { Directory.Delete(DirectoryPath, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
    private sealed class Locator : IExecutableLocator
    {
        public string? Path { get; set; } = "choco.exe";
        public string? Find(ManagerKind manager) => Path;
        public string PowerShell => new ExecutableLocator().PowerShell;
    }
    private sealed class FakeRunner(Locator locator) : ICommandRunner
    {
        public bool Broken { get; set; }
        public string Version { get; set; } = "2.7.5";
        public bool RepairWorks { get; set; } = true;
        public string Inventory { get; set; } = "git|2.50";
        public string? SourceError { get; set; }
        public int Repairs { get; private set; }
        /// <summary>Stands in for the script: receives the job folder (read from the encoded command) and answers for it.</summary>
        public Func<string, CommandResult>? OnRepair { get; set; }
        /// <summary>Sees the recovery command before it is answered: what a runner would be given, including where its output goes.</summary>
        public Action<CommandSpec>? Spy { get; set; }
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            if (command.Arguments.Contains("-EncodedCommand"))
            {
                Repairs++;
                Spy?.Invoke(command);
                if (OnRepair is not null)
                {
                    var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.Arguments[^1]));
                    var job = System.Text.RegularExpressions.Regex.Match(script, @"\$job='([^']*)'").Groups[1].Value;
                    return Task.FromResult(OnRepair(job));
                }
                if (RepairWorks) { Broken = false; locator.Path = "choco.exe"; }
                return Task.FromResult(new CommandResult(0, "Recovery ran", ""));
            }
            var first = command.Arguments[0];
            return Task.FromResult(first switch
            {
                "--version" => Broken ? new(1, "", "Executable is damaged") : new CommandResult(0, Version, ""),
                "list" => new(0, Inventory, ""),
                "search" => SourceError is null ? new(0, "7zip|26.05", "") : new(1, "", SourceError),
                _ => throw new InvalidOperationException("Unexpected command")
            });
        }
    }
}
