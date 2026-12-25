using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

internal sealed class Collector : IProgress<CommandOutput>
{
    public readonly List<CommandOutput> Items = [];
    public void Report(CommandOutput value) { lock (Items) Items.Add(value); }
    public string Text { get { lock (Items) return string.Concat(Items.Select(x => x.Text)); } }
    public string[] Lines(CommandOutputKind kind) { lock (Items) return Items.Where(x => x.Kind == kind).Select(x => x.Text.TrimEnd()).ToArray(); }
}

/// <summary>Runs steps without starting anything: each step title maps to an exit code, and may print lines first or throw.</summary>
internal sealed class ScriptedExecutor : IFixStepExecutor
{
    public readonly List<string> Ran = [];
    public readonly Dictionary<string, int> Codes = [];
    public readonly Dictionary<string, Exception> Throws = [];
    public readonly Dictionary<string, string> Prints = [];
    public readonly Dictionary<string, CancellationToken> Tokens = [];
    /// <summary>Called with the step title as each step starts, before it prints, throws or returns.</summary>
    public Action<string>? Before;

    public Task<int> ExecuteAsync(FixStepContext context, IProgress<CommandOutput> progress, CancellationToken cancellationToken)
    {
        Ran.Add(context.Step.Title);
        Tokens[context.Step.Title] = cancellationToken;
        Before?.Invoke(context.Step.Title);
        if (Prints.TryGetValue(context.Step.Title, out var text)) progress.Report(new(text));
        if (Throws.TryGetValue(context.Step.Title, out var error)) throw error;
        return Task.FromResult(Codes.GetValueOrDefault(context.Step.Title, 0));
    }
}

public sealed class FixCatalogTests
{
    private static FixStep Run(string file, params string[] args) => new() { Title = "step", File = file, Args = args };
    private static FixItem Item(FixScope scope, params FixStep[] steps) => new() { Id = "item", Name = "Item", Group = FixGroup.Windows, Scope = scope, Summary = "s", Effect = "e", Steps = steps };
    private static List<string> Check(FixScope scope, params FixStep[] steps) => FixGuard.Validate([Item(scope, steps)]);

    [Fact]
    public void TheShippedCatalogIsValidAndReadyToUse()
    {
        var catalog = FixCatalog.Load();
        Assert.True(catalog.Count >= 39);
        Assert.Empty(FixGuard.Validate(catalog));
        foreach (var group in Enum.GetValues<FixGroup>()) Assert.Contains(catalog, x => x.Group == group);
        Assert.All(catalog, x => { Assert.NotEmpty(x.Summary); Assert.NotEmpty(x.Effect); Assert.NotEmpty(x.Sources); Assert.NotEmpty(x.Duration); });
    }

    [Fact]
    public void EveryServiceAFixStopsIsStartedAgainEvenIfAnEarlierStepFails()
    {
        static string? Stopped(FixStep x) => x.Kind == FixStepKind.StopService ? x.Service : x.File == "net.exe" && x.Args[0] == "stop" ? x.Args[1] : null;
        static string? Started(FixStep x) => x.Kind == FixStepKind.StartService ? x.Service : x.File == "net.exe" && x.Args[0] == "start" ? x.Args[1] : null;
        foreach (var item in FixCatalog.Load())
            for (var i = 0; i < item.Steps.Length; i++)
            {
                var stop = item.Steps[i];
                if (Stopped(stop) is not { } service) continue;
                // A fix that escalates stops a service twice, so every stop needs its own start, later on and under the same condition or none.
                Assert.True(item.Steps.Skip(i + 1).Any(x => x.Always && service.Equals(Started(x), StringComparison.OrdinalIgnoreCase) && (x.If.Length == 0 || x.If == stop.If)),
                    $"{item.Id} stops {service} but does not always start it again");
            }
        // Closing File Explorer is the same kind of thing.
        foreach (var item in FixCatalog.Load().Where(x => x.Steps.Any(s => s.Kind == FixStepKind.StopExplorer)))
            Assert.Contains(item.Steps, x => x.Kind == FixStepKind.StartExplorer && x.Always);
    }

    [Fact]
    public void TheDangerousThingsTheOldPageDidAreNotThere()
    {
        var text = string.Join('\n', FixCatalog.Load().SelectMany(x => x.Steps).SelectMany(x => x.Args.Append(x.File).Append(x.Path)));
        foreach (var gone in new[] { "bootrec", "bcdedit", "slmgr", "rearm", "Clear-Tpm", "manage-bde", "EnableLUA", "Enable-PSRemoting", "Set-ExecutionPolicy", "advfirewall", "resetrepository", "EmptyStandbyList", "SysMain", "pagefile", "oem", "regsvr32" })
            Assert.DoesNotContain(gone, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WindowsFilesAreRepairedWithDismFirstAndThenSfcAsMicrosoftSays()
    {
        var steps = FixCatalog.Load().Single(x => x.Id == "repair-windows-files").Steps;
        Assert.True(Array.FindIndex(steps, x => x.File == "dism.exe" && x.Args.Contains("/RestoreHealth")) < Array.FindIndex(steps, x => x.File == "sfc.exe"));
        // sfc writes UTF-16 to a pipe; reading it as anything else would show unreadable text.
        Assert.All(steps.Where(x => x.File == "sfc.exe"), x => Assert.Equal(FixEncoding.Utf16, x.Encoding));
        Assert.Contains(3010, steps.First(x => x.File == "dism.exe").Restart);
    }

    [Fact]
    public void WindowsUpdateAlsoStopsTheUpdateOrchestratorWhichKeepsTheDownloadFolderOpen()
    {
        var steps = FixCatalog.Load().Single(x => x.Id == "reset-windows-update").Steps;
        var stop = Array.FindIndex(steps, x => x.Kind == FixStepKind.StopService && x.Service == "UsoSvc");
        var rename = Array.FindIndex(steps, x => x.Kind == FixStepKind.RenameFolder);
        Assert.InRange(stop, 0, rename - 1);
    }

    [Fact]
    public void RefreshingTheNetworkRegistersTheNamesAgainAfterTheNewAddress()
    {
        var item = FixCatalog.Load().Single(x => x.Id == "refresh-network");
        var plan = FixPlan.Build(item, FixPlan.DefaultOptions(item)).Select(x => string.Join(' ', x.Args)).ToList();
        Assert.True(plan.IndexOf("/registerdns") > plan.IndexOf("/renew"));
        Assert.DoesNotContain("/registerdns", FixPlan.Build(item, []).Select(x => string.Join(' ', x.Args)));
    }

    [Fact]
    public void ARestorePointIsOnlyReportedWhenWindowsReallyMadeOne()
    {
        // Checkpoint-Computer only warns when Windows refuses a second restore point within 24 hours, so the steps compare the list before and after.
        foreach (var step in FixCatalog.Load().SelectMany(x => x.Steps).Where(x => x.Args.LastOrDefault()?.Contains("Checkpoint-Computer") == true))
        {
            Assert.Contains("Get-ComputerRestorePoint", step.Args[^1]);
            Assert.Contains("exit 1", step.Args[^1]);
            // Not getting one is explained: either a recent one is named, or System Protection is said to be off.
            Assert.Contains("was made on", step.Args[^1]);
            Assert.Contains("System Protection is probably off", step.Args[^1]);
        }
        var create = FixCatalog.Load().Single(x => x.Id == "create-restore-point");
        Assert.Contains(1, create.Steps.Single(x => x.Args.LastOrDefault()?.Contains("Checkpoint-Computer") == true).Warn);
    }

    [Fact]
    public void SystemProtectionIsTurnedOnOnlyWhenAskedAndTheOptionStartsOn()
    {
        var item = FixCatalog.Load().Single(x => x.Id == "create-restore-point");
        Assert.Equal(["protect"], FixPlan.DefaultOptions(item));
        Assert.Contains(FixPlan.Build(item, ["protect"]), x => x.Args.LastOrDefault()?.Contains("Enable-ComputerRestore") == true);
        Assert.DoesNotContain(FixPlan.Build(item, []), x => x.Args.LastOrDefault()?.Contains("Enable-ComputerRestore") == true);
        // The repair only offers a restore point; it never switches System Protection on by itself.
        Assert.DoesNotContain(FixCatalog.Load().Single(x => x.Id == "repair-windows-files").Steps, x => x.Args.LastOrDefault()?.Contains("Enable-ComputerRestore") == true);
    }

    [Fact]
    public void TheFontCacheIsOnlyDeletedWhileItsServicesAreStopped()
    {
        var steps = FixCatalog.Load().Single(x => x.Id == "rebuild-font-cache").Steps;
        var firstDelete = Array.FindIndex(steps, x => x.Kind == FixStepKind.DeleteFiles);
        var lastStop = Array.FindLastIndex(steps, x => x.Kind == FixStepKind.StopService);
        Assert.True(lastStop < firstDelete);
        Assert.True(Array.FindIndex(steps, x => x.Kind == FixStepKind.StartService) > firstDelete);
        // The cache files the services keep open are the ones that cause boxes and garbled text; the logs go with them.
        Assert.Equal(["*.dat", "*.log"], steps.First(x => x.Kind == FixStepKind.DeleteFiles).Patterns);
        // The WPF cache service is not on every PC; not having it is not a failure.
        Assert.Contains(FixSupport.ServiceMissing, steps.Single(x => x.Service == "FontCache3.0.0.0" && x.Kind == FixStepKind.StopService).Ok);
    }

    [Fact]
    public void TheWmiRepositoryIsCheckedAndSalvagedButNeverWiped()
    {
        var item = FixCatalog.Load().Single(x => x.Id == "repair-wmi");
        Assert.Equal(FixRisk.Careful, item.Risk);
        // The questions and the repository check only read; the salvage waits for one of them to find something.
        Assert.All(item.Steps.Take(2), x => Assert.Equal(FixPhase.Check, x.Phase));
        Assert.Contains("Win32_OperatingSystem", item.Steps[0].Args[^1]);
        Assert.Contains("/verifyrepository", item.Steps[1].Args[^1]);
        var salvage = item.Steps.Single(x => x.Args.Contains("/salvagerepository"));
        Assert.Equal("ask-wmi-questions|check-the-wmi-repository", salvage.If);
        // Both are asked again afterwards.
        Assert.Equal(2, item.Steps.Skip(Array.IndexOf(item.Steps, salvage) + 1).Count(x => x.Phase == FixPhase.Verify));
        Assert.NotEmpty(Check(FixScope.Machine, Run("winmgmt.exe", "/resetrepository")));
        Assert.Empty(Check(FixScope.Machine, Run("winmgmt.exe", "/salvagerepository")));
    }

    [Fact]
    public void OneDriveIsClosedBeforeTheResetAndStartedAgainAfterEvenIfTheResetFails()
    {
        var steps = FixCatalog.Load().Single(x => x.Id == "reset-onedrive").Steps;
        Assert.Equal(["/shutdown", "/reset"], steps.Where(x => x.File == "onedrive").Select(x => x.Args[0]));
        var resetIndex = Array.FindIndex(steps, x => x.File == "onedrive" && x.Args[0] == "/reset");
        Assert.Contains(steps.Skip(resetIndex + 1), x => x is { File: "powershell.exe", Always: true });
        Assert.NotEmpty(Check(FixScope.User, Run("onedrive", "/unlink")));
    }

    [Fact]
    public void TheStartMenuRepairAlsoRegistersTheWindows11ShellComponentsButOnlyTheOriginalOnesCanFailIt()
    {
        var script = FixCatalog.Load().Single(x => x.Id == "repair-start-menu").Steps.Single(x => x.Id == "register-shell-apps").Args[^1];
        Assert.Contains("MicrosoftWindows.Client.CBS", script);
        // Only the three original packages (marked Core = $true) can fail the fix; the Windows 11 components only warn.
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(script, @"Core = \$true").Count);
        Assert.Contains("if ($item.Core) { $failed += $name }", script);
    }

    [Fact]
    public void EveryStepShowsTheCommandItRuns()
    {
        foreach (var step in FixCatalog.Load().SelectMany(x => x.Steps)) Assert.NotEmpty(FixPlan.Describe(step));
        var item = FixCatalog.Load().Single(x => x.Id == "refresh-network");
        Assert.Equal("ipconfig.exe /flushdns", FixPlan.Describe(item.Steps.First(x => x.File == "ipconfig.exe")));
        Assert.Equal("netsh.exe interface ip delete arpcache", FixPlan.Describe(item.Steps.First(x => x.Args.Contains("arpcache"))));
        Assert.Equal(@"Rename %SystemRoot%\SoftwareDistribution\Download to Download.bak", FixPlan.Describe(FixCatalog.Load().Single(x => x.Id == "reset-windows-update").Steps.First(x => x.Kind == FixStepKind.RenameFolder)));
        Assert.StartsWith("powershell.exe -Command ", FixPlan.Describe(FixCatalog.Load().Single(x => x.Id == "check-disk").Steps[0]));
    }

    [Fact]
    public void WindowsUpdateIsResetTheGentleWayFirstAndRenamesInsteadOfDeleting()
    {
        var item = FixCatalog.Load().Single(x => x.Id == "reset-windows-update");
        Assert.Empty(FixPlan.DefaultOptions(item));
        // The database and the signature store are only set aside after the first try did not help, or the error code points at them.
        var deep = item.Steps.Where(x => x.Path.Contains("catroot2") || x.Path.Contains("DataStore")).ToList();
        Assert.Equal(2, deep.Count);
        Assert.All(deep, x => Assert.Equal("search-for-updates|look-at-the-error-codes", x.If));
        var light = item.Steps.Single(x => x.Kind == FixStepKind.RenameFolder && x.Path.Contains("Download"));
        Assert.Equal("find-why-updates-fail|@force", light.If);
        Assert.True(Array.IndexOf(item.Steps, light) < Array.IndexOf(item.Steps, deep[0]));
        Assert.All(item.Steps.Where(x => x.Kind == FixStepKind.RenameFolder), x => Assert.True(x.Optional));
    }

    [Fact]
    public void FixesForTheCurrentUserNeverNeedTheAdministratorHelper()
    {
        foreach (var item in FixCatalog.Load().Where(x => x.Scope == FixScope.User))
            Assert.DoesNotContain(item.Steps, x => x.File.Equals("net.exe", StringComparison.OrdinalIgnoreCase) || x.File.Equals("netsh.exe", StringComparison.OrdinalIgnoreCase));
        Assert.All(FixCatalog.Load().Where(x => x.Steps.Any(s => s.Kind is FixStepKind.StopExplorer or FixStepKind.StartExplorer or FixStepKind.RestartExplorer)), x => Assert.Equal(FixScope.User, x.Scope));
    }

    [Theory]
    [InlineData("cmd.exe", "/c", "del")]
    [InlineData("reg.exe", "delete", "HKLM")]
    [InlineData("bootrec.exe", "/fixmbr")]
    [InlineData("curl.exe", "http://example.com")]
    [InlineData("net.exe", "stop", "WinDefend", "/y")]
    [InlineData("net.exe", "stop", "spooler")]
    [InlineData("net.exe", "user", "x", "/add")]
    [InlineData("sfc.exe", "/verifyonly")]
    [InlineData("dism.exe", "/Online", "/Cleanup-Image", "/ResetBase")]
    [InlineData("netsh.exe", "advfirewall", "reset")]
    [InlineData("ipconfig.exe", "/all")]
    [InlineData("chkdsk.exe", "%SystemDrive%", "/f")]
    [InlineData("pnputil.exe", "/delete-driver", "oem1.inf")]
    public void ProgramsAndArgumentsOutsideTheAllowListAreRefused(string file, params string[] args) =>
        Assert.NotEmpty(Check(FixScope.Machine, Run(file, args)));

    [Theory]
    [InlineData("Invoke-WebRequest http://example.com")]
    [InlineData("iex (New-Object Net.WebClient).DownloadString('x')")]
    [InlineData("Remove-Item C:\\* -Recurse")]
    [InlineData("Clear-Tpm")]
    [InlineData("Set-ExecutionPolicy Unrestricted")]
    public void PowerShellThatDownloadsOrDeletesIsRefused(string script) =>
        Assert.NotEmpty(Check(FixScope.Machine, Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script)));

    [Fact]
    public void PowerShellMustRunExactlyOneFixedCommand()
    {
        Assert.Empty(Check(FixScope.Machine, Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command", @"Microsoft.PowerShell.Utility\Get-Date")));
        Assert.NotEmpty(Check(FixScope.Machine, Run("powershell.exe", "-Command", @"Microsoft.PowerShell.Utility\Get-Date")));
        Assert.NotEmpty(Check(FixScope.Machine, Run("powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", "AAAA")));
    }

    [Fact]
    public void EveryCmdletInAPowerShellStepNamesItsModuleSoNothingIsLoadedFromAProfileFolder()
    {
        // Windows PowerShell looks for an unknown cmdlet along its module path, which starts in the account's Documents folder; a step that runs as
        // administrator must never go looking there. Naming the module takes the lookup out of the picture.
        Assert.Contains(Check(FixScope.Machine, Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command", "Get-Date")), x => x.Contains("without naming its module"));
        Assert.Contains(Check(FixScope.Machine, Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command", @"Evil\Get-Date")), x => x.Contains("Evil module"));
        // Text in quotes, operators and winget's own options are not cmdlets.
        Assert.Empty(Check(FixScope.User, Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
            @"$x = @(Appx\Get-AppxPackage -Name a | Microsoft.PowerShell.Core\Where-Object { $_ -notcontains 'a re-run' }); & winget source update --disable-interactivity")));
        foreach (var step in FixCatalog.Load().SelectMany(x => x.Steps).Where(x => x.File == "powershell.exe"))
            foreach (var cmdlet in new[] { "Get-AppxPackage", "Add-AppxPackage", "Reset-AppxPackage", "Repair-Volume", "Get-PhysicalDisk", "Update-MpSignature", "Start-MpScan", "Get-MpThreat", "Get-NetAdapter", "Restart-NetAdapter", "Delete-DeliveryOptimizationCache", "Checkpoint-Computer", "Get-ComputerRestorePoint", "Get-PnpDevice", "Get-Process", "Start-Process", "Where-Object", "Select-Object" })
            {
                Assert.DoesNotContain(" " + cmdlet, step.Args[^1]);
                Assert.DoesNotContain("(" + cmdlet, step.Args[^1]);
            }
    }

    [Fact]
    public void StepsThatChangeWindowsInPlaceAreNeverInterruptedAndTheFixesThatMindAPendingRestartSaySo()
    {
        var catalog = FixCatalog.Load();
        var steps = catalog.SelectMany(x => x.Steps).ToList();
        Assert.All(steps.Where(x => x.File is "dism.exe" or "sfc.exe" || x.Args.Contains("/salvagerepository") || x.Kind == FixStepKind.RenameFolder), x => Assert.True(x.Uninterruptible, x.Title));
        // Stopping or starting a service, or deleting cache files, can be cut short without harm.
        Assert.All(steps.Where(x => x.File == "net.exe" || x.Kind is FixStepKind.DeleteFiles or FixStepKind.StartService or FixStepKind.StopService), x => Assert.False(x.Uninterruptible, x.Title));
        Assert.True(catalog.Single(x => x.Id == "repair-windows-files").RestartFirst);
        Assert.True(catalog.Single(x => x.Id == "reset-windows-update").RestartFirst);
    }

    [Fact]
    public void AnAdministratorFixCannotReachIntoAUsersProfileAndAUserFixCannotControlServices()
    {
        Assert.NotEmpty(Check(FixScope.Machine, Run("powershell.exe", "-NoProfile", "-NonInteractive", "-Command", "Get-ChildItem $env:LOCALAPPDATA")));
        Assert.NotEmpty(Check(FixScope.User, Run("net.exe", "start", "spooler")));
    }

    [Fact]
    public void FilesAndFoldersMayOnlyBeRemovedWhereTheGuardSays()
    {
        Assert.Empty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.DeleteFiles, Path = @"%SystemRoot%\System32\spool\PRINTERS", Patterns = ["*"] }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.DeleteFiles, Path = @"%SystemRoot%\System32", Patterns = ["*"] }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.DeleteFiles, Path = @"%SystemRoot%\System32\spool\PRINTERS", Patterns = ["*.exe"] }));
        Assert.NotEmpty(Check(FixScope.User, new FixStep { Title = "t", Kind = FixStepKind.DeleteFiles, Path = @"%SystemRoot%\System32\spool\PRINTERS", Patterns = ["*"] }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.DeleteFiles, Path = @"%SystemRoot%\System32\spool\PRINTERS", Patterns = [] }));
        Assert.Empty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.RenameFolder, Path = @"%SystemRoot%\SoftwareDistribution\Download" }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.RenameFolder, Path = @"%SystemRoot%\System32" }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", Kind = FixStepKind.StopExplorer }));
    }

    [Fact]
    public void BadCatalogEntriesAreExplained()
    {
        Assert.NotEmpty(FixGuard.Validate([Item(FixScope.Machine), ]));
        Assert.NotEmpty(FixGuard.Validate([Item(FixScope.Machine, Run("ipconfig.exe", "/flushdns")), Item(FixScope.Machine, Run("ipconfig.exe", "/flushdns"))]));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "ipconfig.exe", Args = ["/flushdns"], When = "missing" }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "ipconfig.exe", Args = ["/flushdns"], Minutes = 0 }));
        Assert.NotEmpty(Check(FixScope.Machine, new FixStep { Title = "t", File = "ipconfig.exe", Args = ["/flushdns"], Ok = [] }));
        Assert.NotEmpty(FixGuard.Validate([new FixItem { Id = "Bad Id", Name = "n", Group = FixGroup.Apps, Scope = FixScope.User, Summary = "s", Effect = "e", Steps = [new() { Title = "t", File = "wsreset.exe" }] }]));
    }

    [Fact]
    public void OptionsDecideWhichStepsRun()
    {
        var item = new FixItem
        {
            Id = "item", Name = "Item", Group = FixGroup.Windows, Scope = FixScope.Machine, Summary = "s", Effect = "e",
            Options = [new() { Id = "extra", Label = "Extra", Default = true }, new() { Id = "other", Label = "Other" }],
            Steps = [new() { Title = "always", File = "ipconfig.exe", Args = ["/flushdns"] }, new() { Title = "with extra", File = "ipconfig.exe", Args = ["/flushdns"], When = "extra" }, new() { Title = "without other", File = "ipconfig.exe", Args = ["/flushdns"], When = "!other" }]
        };
        Assert.Equal(["extra"], FixPlan.DefaultOptions(item));
        Assert.Equal(["always", "with extra", "without other"], FixPlan.Build(item, ["extra"]).Select(x => x.Title));
        Assert.Equal(["always", "without other"], FixPlan.Build(item, []).Select(x => x.Title));
        Assert.Equal(["always", "with extra"], FixPlan.Build(item, ["extra", "other"]).Select(x => x.Title));
        // An option that does not exist is ignored.
        Assert.Equal(["always", "without other"], FixPlan.Build(item, ["made-up"]).Select(x => x.Title));
    }
}

public sealed class FixRunnerTests
{
    private static FixStep Step(string title, int[]? ok = null, int[]? warn = null, int[]? restart = null, bool optional = false, bool always = false) =>
        new() { Title = title, File = "ipconfig.exe", Args = ["/flushdns"], Ok = ok ?? [0], Warn = warn ?? [], Restart = restart ?? [], Optional = optional, Always = always };

    private static FixItem Item(FixRestart restart = FixRestart.Never, params FixStep[] steps) =>
        new() { Id = "item", Name = "The fix", Group = FixGroup.Windows, Scope = FixScope.Machine, Summary = "s", Effect = "e", Restart = restart, Steps = steps };

    private static Task<PackageActionResult> Run(ScriptedExecutor executor, FixItem item, Collector? progress = null) =>
        new FixRunner(executor).RunAsync(item, [], progress ?? new Collector(), CancellationToken.None);

    [Fact]
    public async Task EveryStepRunsInOrderAndTheResultSaysItWorked()
    {
        var executor = new ScriptedExecutor();
        var progress = new Collector();
        var result = await Run(executor, Item(FixRestart.Never, Step("one"), Step("two"), Step("three")), progress);

        Assert.Equal(ActionOutcome.Completed, result.Outcome); Assert.Equal("The fix finished", result.Message);
        Assert.Equal(["one", "two", "three"], executor.Ran);
        Assert.Equal(["Step 1 of 3: one", "Step 2 of 3: two", "Step 3 of 3: three"], progress.Lines(CommandOutputKind.Progress));
        Assert.Contains("OK       two", result.Detail);
    }

    [Fact]
    public async Task OutputFromAStepReachesTheCallerWhileItRuns()
    {
        var executor = new ScriptedExecutor { Prints = { ["one"] = "Windows IP Configuration\n" } };
        var progress = new Collector();
        await Run(executor, Item(FixRestart.Never, Step("one")), progress);
        Assert.Contains("Windows IP Configuration", progress.Text);
    }

    [Fact]
    public async Task AFailedStepStopsTheFixButTheStepsThatPutThingsBackStillRun()
    {
        var executor = new ScriptedExecutor { Codes = { ["stop"] = 0, ["delete"] = 5 } };
        var result = await Run(executor, Item(FixRestart.Never, Step("stop"), Step("delete"), Step("skipped"), Step("start", always: true)));

        Assert.Equal(ActionOutcome.Failed, result.Outcome); Assert.Contains("Couldn’t finish The fix", result.Message);
        Assert.Equal(["stop", "delete", "start"], executor.Ran);
        Assert.Contains("FAILED   delete", result.Detail); Assert.Contains("Stopped at “delete”", result.Detail);
    }

    [Fact]
    public async Task AFailedStepKeepsTheLastThingItSaidInTheSummary()
    {
        var executor = new ScriptedExecutor { Codes = { ["scan"] = 5 }, Prints = { ["scan"] = "Checking...\nAccess Denied as you do not have sufficient privileges.\n" } };
        var result = await Run(executor, Item(FixRestart.Never, Step("scan")));

        Assert.Contains("“Access Denied as you do not have sufficient privileges.”", result.Detail);
    }

    [Fact]
    public async Task ACrashedProgramIsNamedInTheSummary()
    {
        var executor = new ScriptedExecutor { Codes = { ["crash"] = unchecked((int)0xC0000005) } };
        var result = await Run(executor, Item(FixRestart.Never, Step("crash")));

        Assert.Contains("0xC0000005, the program crashed", result.Detail);
    }

    [Fact]
    public async Task AnOptionalStepThatFailsIsAWarningAndTheFixGoesOn()
    {
        var executor = new ScriptedExecutor { Codes = { ["maybe"] = 9 } };
        var result = await Run(executor, Item(FixRestart.Never, Step("maybe", optional: true), Step("after")));

        Assert.Equal(ActionOutcome.Unverified, result.Outcome); Assert.Contains("finished with warnings", result.Message);
        Assert.Equal(["maybe", "after"], executor.Ran);
    }

    [Fact]
    public async Task AWarningCodeIsNotAFailure()
    {
        var executor = new ScriptedExecutor { Codes = { ["scan"] = 1 } };
        var result = await Run(executor, Item(FixRestart.Never, Step("scan", warn: [1])));
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("WARNING  scan", result.Detail);
    }

    [Fact]
    public async Task ARestartCodeMeansRestartRequiredNotFailure()
    {
        var executor = new ScriptedExecutor { Codes = { ["dism"] = 3010 } };
        var result = await Run(executor, Item(FixRestart.Maybe, Step("dism", restart: [3010]), Step("sfc")));
        Assert.Equal(ActionOutcome.RestartRequired, result.Outcome); Assert.Equal(["dism", "sfc"], executor.Ran);
    }

    [Fact]
    public async Task AFixThatAlwaysNeedsARestartSaysSoOnlyWhenItWorked()
    {
        Assert.Equal(ActionOutcome.RestartRequired, (await Run(new ScriptedExecutor(), Item(FixRestart.Always, Step("one")))).Outcome);
        Assert.Equal(ActionOutcome.Failed, (await Run(new ScriptedExecutor { Codes = { ["one"] = 7 } }, Item(FixRestart.Always, Step("one")))).Outcome);
    }

    [Fact]
    public async Task AStepThatRunsTooLongOrCannotStartIsAFailureWithTheReasonShown()
    {
        var slow = new ScriptedExecutor { Throws = { ["one"] = new TimeoutException() } };
        var progress = new Collector();
        var result = await Run(slow, Item(FixRestart.Never, Step("one")), progress);
        Assert.Equal(ActionOutcome.Failed, result.Outcome); Assert.Contains("took longer than", progress.Text);

        var missing = new ScriptedExecutor { Throws = { ["one"] = new InvalidOperationException("OneDrive is not installed on this PC, so there is nothing to run.") } };
        progress = new Collector();
        Assert.Equal(ActionOutcome.Failed, (await Run(missing, Item(FixRestart.Never, Step("one")), progress)).Outcome);
        Assert.Contains("OneDrive is not installed", progress.Text);
    }

    [Fact]
    public async Task StoppingAFixStillRunsTheStepsThatPutThingsBackAndSaysItWasStopped()
    {
        using var source = new CancellationTokenSource();
        var executor = new ScriptedExecutor { Throws = { ["delete"] = new OperationCanceledException() }, Before = title => { if (title == "delete") source.Cancel(); } };
        var result = await new FixRunner(executor).RunAsync(Item(FixRestart.Never, Step("stop"), Step("delete"), Step("skipped"), Step("start", always: true)), [], new Collector(), source.Token);

        Assert.Equal(ActionOutcome.Failed, result.Outcome); Assert.Equal("Stopped The fix", result.Message);
        Assert.Equal(["stop", "delete", "start"], executor.Ran);
        Assert.Contains("STOPPED  delete", result.Detail); Assert.Contains("OK       start", result.Detail);
        // A step that puts things back cannot itself be stopped: a service left stopped is worse than a few seconds' wait.
        Assert.True(executor.Tokens["delete"].CanBeCanceled); Assert.False(executor.Tokens["start"].CanBeCanceled);
    }

    [Fact]
    public async Task AStopAskedForBetweenStepsTakesEffectBeforeTheNextOne()
    {
        using var source = new CancellationTokenSource();
        var executor = new ScriptedExecutor { Before = title => { if (title == "one") source.Cancel(); } };
        var result = await new FixRunner(executor).RunAsync(Item(FixRestart.Never, Step("one"), Step("two"), Step("three", always: true)), [], new Collector(), source.Token);

        Assert.Equal(["one", "three"], executor.Ran);
        Assert.Contains("OK       one", result.Detail); Assert.Contains("STOPPED  before “two”", result.Detail);
    }

    [Fact]
    public async Task AWarningDoesNotHideThatARestartIsStillNeeded()
    {
        var result = await Run(new ScriptedExecutor { Codes = { ["dism"] = 3010, ["sfc"] = 1 } }, Item(FixRestart.Maybe, Step("dism", restart: [3010]), Step("sfc", warn: [1])));
        Assert.Equal(ActionOutcome.RestartRequired, result.Outcome); Assert.Contains("warnings; restart required", result.Message);
        Assert.Equal(ActionOutcome.RestartRequired, (await Run(new ScriptedExecutor { Codes = { ["one"] = 1 } }, Item(FixRestart.Always, Step("one", warn: [1])))).Outcome);
    }

    [Fact]
    public async Task TheRunnerSaysWhichStepItIsOn()
    {
        var seen = new List<string?>();
        var executor = new ScriptedExecutor();
        await new FixRunner(executor, context => seen.Add(context?.Step.Title)).RunAsync(Item(FixRestart.Never, Step("one"), Step("two")), [], new Collector(), CancellationToken.None);
        Assert.Equal(["one", "two", null], seen);
    }

    [Fact]
    public async Task OnlyTheStepsTheOptionsSwitchOnAreRun()
    {
        var item = new FixItem
        {
            Id = "item", Name = "The fix", Group = FixGroup.Windows, Scope = FixScope.Machine, Summary = "s", Effect = "e",
            Options = [new() { Id = "extra", Label = "Extra" }],
            Steps = [new() { Title = "always", File = "ipconfig.exe", Args = ["/flushdns"] }, new() { Title = "extra", File = "ipconfig.exe", Args = ["/flushdns"], When = "extra" }]
        };
        var executor = new ScriptedExecutor();
        await new FixRunner(executor).RunAsync(item, [], new Collector(), CancellationToken.None);
        Assert.Equal(["always"], executor.Ran);
        executor.Ran.Clear();
        var progress = new Collector();
        await new FixRunner(executor).RunAsync(item, ["extra"], progress, CancellationToken.None);
        Assert.Equal(["always", "extra"], executor.Ran);
        // The position reported to the executor is the step's place in the whole catalog entry, which is what the helper uses.
        Assert.Contains("Step 2 of 2: extra", progress.Text);
    }
}

public sealed class FixServiceTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-fix-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private static FixItem Item(string id, FixScope scope) =>
        new() { Id = id, Name = id, Group = FixGroup.Windows, Scope = scope, Summary = "s", Effect = "e", Steps = [new() { Title = "run", File = "ipconfig.exe", Args = ["/flushdns"] }] };

    [Fact]
    public async Task AFixForTheCurrentUserRunsHereWithoutAnyPrompt()
    {
        var local = new ScriptedExecutor(); var elevated = new ScriptedExecutor(); var unlocks = 0;
        var service = new FixService([Item("a", FixScope.User)], local, elevated, () => false, () => { unlocks++; return Task.CompletedTask; });

        var result = await service.RunAsync(new("a", []), new Collector(), CancellationToken.None);

        Assert.Equal(ActionOutcome.Completed, result.Outcome); Assert.Equal(0, unlocks);
        Assert.Single(local.Ran); Assert.Empty(elevated.Ran);
    }

    [Fact]
    public async Task AMachineFixGetsOnePromptAndThenRunsInTheHelper()
    {
        var local = new ScriptedExecutor(); var elevated = new ScriptedExecutor(); var unlocks = 0;
        var service = new FixService([Item("a", FixScope.Machine), Item("b", FixScope.Machine)], local, elevated, () => false, () => { unlocks++; return Task.CompletedTask; });
        var progress = new Collector();

        await service.RunAsync(new("a", []), progress, CancellationToken.None);
        await service.RunAsync(new("b", []), new Collector(), CancellationToken.None);

        Assert.Equal(2, unlocks); // the helper keeps its own connection; asking again is a no-op there
        Assert.Empty(local.Ran); Assert.Equal(2, elevated.Ran.Count);
        Assert.Contains("administrator rights", progress.Text);
    }

    [Fact]
    public async Task WhenTheAppIsAlreadyAnAdministratorNoHelperIsNeeded()
    {
        var local = new ScriptedExecutor(); var elevated = new ScriptedExecutor(); var unlocks = 0;
        var service = new FixService([Item("a", FixScope.Machine)], local, elevated, () => true, () => { unlocks++; return Task.CompletedTask; });

        await service.RunAsync(new("a", []), new Collector(), CancellationToken.None);

        Assert.Equal(0, unlocks); Assert.Single(local.Ran); Assert.Empty(elevated.Ran);
    }

    [Fact]
    public async Task ADeclinedPromptRunsNothingAndSaysSo()
    {
        var local = new ScriptedExecutor(); var elevated = new ScriptedExecutor();
        var service = new FixService([Item("a", FixScope.Machine)], local, elevated, () => false, () => throw new OperationCanceledException());

        var result = await service.RunAsync(new("a", []), new Collector(), CancellationToken.None);

        Assert.Equal(ActionOutcome.Failed, result.Outcome); Assert.Contains("declined", result.Detail);
        Assert.Empty(local.Ran); Assert.Empty(elevated.Ran);
    }

    [Fact]
    public async Task AFixThatIsNotInTheCatalogIsRefused()
    {
        var local = new ScriptedExecutor();
        var result = await new FixService([Item("a", FixScope.User)], local, null, () => false, null).RunAsync(new("made-up", []), new Collector(), CancellationToken.None);
        Assert.Equal(ActionOutcome.Failed, result.Outcome); Assert.Empty(local.Ran);
    }

    [Fact]
    public async Task FixesRunOneAtATimeWhereverTheyWereAskedFor()
    {
        // The Queue and the Unstick page share one service; two fixes with their steps interleaved would stop a service the other had just started.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new Waiting(gate.Task);
        var service = new FixService([Item("a", FixScope.User), Item("b", FixScope.User)], executor, null, () => false, null);
        Assert.False(service.Busy);

        var first = service.RunAsync(new("a", []), new Collector(), CancellationToken.None);
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = service.RunAsync(new("b", []), new Collector(), CancellationToken.None);
        await Task.Delay(200);
        Assert.True(service.Busy); Assert.Equal("a", service.Running?.Item.Id);
        Assert.Equal(["a"], executor.Ran);

        gate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        await service.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["a", "b"], executor.Ran); Assert.Equal(1, executor.Most);
        Assert.False(service.Busy); Assert.Null(service.Running);
    }

    [Fact]
    public async Task AFixThatMindsAPendingRestartSaysSoInItsOutputAndInTheSummaryOfARunThatWentWrong()
    {
        var item = new FixItem { Id = "a", Name = "a", Group = FixGroup.Windows, Scope = FixScope.User, Summary = "s", Effect = "e", RestartFirst = true, Steps = [new() { Title = "run", File = "ipconfig.exe", Args = ["/flushdns"], Warn = [1] }] };
        var progress = new Collector();
        var result = await new FixService([item], new ScriptedExecutor { Codes = { ["run"] = 1 } }, null, () => false, null, pendingRestart: () => "Windows Update is waiting for a restart").RunAsync(new("a", []), progress, CancellationToken.None);
        Assert.Contains("restart pending", progress.Text); Assert.Contains("Windows Update is waiting for a restart", result.Detail);

        var quiet = new Collector();
        var fine = await new FixService([item], new ScriptedExecutor(), null, () => false, null, pendingRestart: () => null).RunAsync(new("a", []), quiet, CancellationToken.None);
        Assert.DoesNotContain("restart pending", quiet.Text); Assert.DoesNotContain("restart pending", fine.Detail);
    }

    /// <summary>Holds every step until the gate opens, and counts how many were inside at once.</summary>
    private sealed class Waiting(Task gate) : IFixStepExecutor
    {
        private int inside;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Ran = [];
        public int Most;

        public async Task<int> ExecuteAsync(FixStepContext context, IProgress<CommandOutput> progress, CancellationToken cancellationToken)
        {
            lock (Ran) { Ran.Add(context.Item.Id); Most = Math.Max(Most, Interlocked.Increment(ref inside)); }
            Started.TrySetResult();
            await gate;
            Interlocked.Decrement(ref inside);
            return 0;
        }
    }

    [Fact]
    public async Task TheLastRunOfEachFixIsRemembered()
    {
        var store = new FixRunStore(folder);
        var when = new DateTimeOffset(2026, 10, 30, 19, 0, 0, TimeSpan.Zero);
        var service = new FixService([Item("a", FixScope.User)], new ScriptedExecutor(), null, () => false, null, store, () => when);

        await service.RunAsync(new("a", []), new Collector(), CancellationToken.None);

        var note = store.Get("a")!;
        Assert.Equal(when, note.When); Assert.Equal("Completed", note.Outcome);
        Assert.Equal("Completed", new FixRunStore(folder).Get("a")!.Outcome);
        File.WriteAllText(Path.Combine(folder, "last-runs.json"), "{ not json");
        Assert.Empty(new FixRunStore(folder).All());
    }

    [Fact]
    public async Task TheStepByStepSummaryOfTheLastRunIsRememberedToo()
    {
        var store = new FixRunStore(folder);
        var executor = new ScriptedExecutor { Codes = { ["run"] = 5 } };
        var service = new FixService([Item("a", FixScope.User)], executor, null, () => false, null, store);

        await service.RunAsync(new("a", []), new Collector(), CancellationToken.None);

        var note = new FixRunStore(folder).Get("a")!;
        Assert.Equal("Failed", note.Outcome);
        Assert.Contains("FAILED", note.Detail);
    }

    [Fact]
    public void NotesSavedBeforeTheDetailWasKeptStillLoad()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "last-runs.json"), """[{ "Id": "a", "When": "2026-10-30T19:00:00+00:00", "Outcome": "Completed", "Message": "A finished" }]""");
        var note = new FixRunStore(folder).Get("a")!;
        Assert.Equal("Completed", note.Outcome); Assert.Equal("", note.Detail);
    }
}

public sealed class FixHostTests
{
    private static FixItem Machine(string id = "demo") => new()
    {
        Id = id, Name = "Demo", Group = FixGroup.Windows, Scope = FixScope.Machine, Summary = "s", Effect = "e",
        Options = [new() { Id = "extra", Label = "Extra" }],
        Steps = [new() { Title = "first", File = "ipconfig.exe", Args = ["/flushdns"] }, new() { Title = "extra", File = "ipconfig.exe", Args = ["/flushdns"], When = "extra" }]
    };
    private static FixItem User() => new() { Id = "mine", Name = "Mine", Group = FixGroup.Apps, Scope = FixScope.User, Summary = "s", Effect = "e", Steps = [new() { Title = "go", File = "wsreset.exe" }] };

    private static FixSession Session(IFixStepExecutor executor, bool admin = true, params FixItem[] catalog) =>
        new(pipe => FixHost.RunAsync([FixHost.Command, pipe], executor, () => admin, TimeSpan.FromSeconds(20), catalog.Length > 0 ? catalog : [Machine(), User()]));

    private static FixStepContext Context(FixItem item, int index = 0, params string[] options) => new(item, options, index, item.Steps[index]);

    [Fact]
    public async Task OutputArrivesLineByLineAsTheHelperProducesItAndTheExitCodeComesBack()
    {
        var helper = new LiveExecutor(async (_, progress, _) =>
        {
            progress.Report(new("line one\n")); await Task.Delay(50);
            progress.Report(new("careful\n", CommandOutputKind.Warning));
            return 3010;
        });
        using var session = Session(helper);
        await session.OpenAsync();
        var progress = new Collector();

        var code = await session.ExecuteAsync(Context(Machine()), progress, CancellationToken.None);

        Assert.Equal(3010, code);
        Assert.Equal(["line one"], progress.Lines(CommandOutputKind.Output)); Assert.Equal(["careful"], progress.Lines(CommandOutputKind.Warning));
    }

    [Fact]
    public async Task TheHelperRebuildsTheStepFromTheCatalogAndNeverRunsWhatItIsToldDirectly()
    {
        var seen = new List<FixStepContext>();
        var helper = new LiveExecutor((context, _, _) => { seen.Add(context); return Task.FromResult(0); });
        using var session = Session(helper);
        await session.OpenAsync();

        await session.ExecuteAsync(Context(Machine(), 1, "extra"), new Collector(), CancellationToken.None);

        var ran = Assert.Single(seen);
        Assert.Equal("extra", ran.Step.Title); Assert.Equal(["extra"], ran.Options); Assert.Equal(1, ran.Index);
    }

    [Fact]
    public async Task AnUnexpectedErrorInAStepIsReportedAndTheHelperKeepsRunning()
    {
        var crash = true;
        var helper = new LiveExecutor((_, _, _) => crash ? throw new ArgumentException("1 is not a supported code page.") : Task.FromResult(0));
        using var session = Session(helper);
        await session.OpenAsync();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync(Context(Machine()), new Collector(), CancellationToken.None));
        Assert.Contains("code page", failure.Message);

        // The same helper is still there for the next step instead of having vanished.
        crash = false;
        Assert.Equal(0, await session.ExecuteAsync(Context(Machine()), new Collector(), CancellationToken.None));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ProgramOutputIsAlwaysReadWithARealEncoding_EvenWhenTheCultureHasNoOemCodePage()
    {
        // Hindi, Tamil, Kannada and other Indian cultures report OEM code page 1, which is not an encoding.
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("hi-IN");
            Assert.Equal(1, System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            Assert.True(FixStepExecutor.OemEncoding().CodePage > 1);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public async Task AStepThatIsNotInThePlanIsRefused()
    {
        var helper = new LiveExecutor((_, _, _) => Task.FromResult(0));
        using var session = Session(helper);
        await session.OpenAsync();
        // Step 1 only runs with the "extra" option; asking for it without that option is not a request the helper honours.
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync(Context(Machine(), 1), new Collector(), CancellationToken.None));
        Assert.Equal(0, helper.Calls);
    }

    [Fact]
    public async Task OnlyMachineFixesInTheCatalogAreEverRunByTheHelper()
    {
        var helper = new LiveExecutor((_, _, _) => Task.FromResult(0));
        using var session = Session(helper);
        await session.OpenAsync();
        // A fix for the current user must never run in a helper that may belong to another account.
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync(Context(User()), new Collector(), CancellationToken.None));
        // Neither can an id the helper's catalog does not have.
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync(Context(Machine("made-up")), new Collector(), CancellationToken.None));
        Assert.Equal(0, helper.Calls);
    }

    [Fact]
    public async Task ATimeoutInTheHelperIsATimeoutHere()
    {
        using var session = Session(new LiveExecutor((_, _, _) => throw new TimeoutException()));
        await session.OpenAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => session.ExecuteAsync(Context(Machine()), new Collector(), CancellationToken.None));
    }

    [Fact]
    public async Task AFailureInTheHelperComesBackWithItsReason()
    {
        using var session = Session(new LiveExecutor((_, _, _) => throw new InvalidOperationException("OneDrive is not installed on this PC.")));
        await session.OpenAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync(Context(Machine()), new Collector(), CancellationToken.None));
        Assert.Contains("OneDrive", error.Message);
    }

    [Fact]
    public async Task StepsRunOneAfterAnotherOnTheSameConnection()
    {
        var count = 0;
        using var session = Session(new LiveExecutor((_, progress, _) => { progress.Report(new($"run {++count}\n")); return Task.FromResult(count); }));
        await session.OpenAsync();
        var progress = new Collector();

        var first = await session.ExecuteAsync(Context(Machine()), progress, CancellationToken.None);
        var second = await session.ExecuteAsync(Context(Machine()), progress, CancellationToken.None);

        Assert.Equal([1, 2], [first, second]); Assert.Equal(["run 1", "run 2"], progress.Lines(CommandOutputKind.Output));
    }

    [Fact]
    public async Task TheMomentAVerificationCountsFromReachesTheHelper()
    {
        DateTimeOffset? seen = null;
        using var session = Session(new LiveExecutor((context, _, _) => { seen = context.Since; return Task.FromResult(0); }));
        await session.OpenAsync();
        var since = new DateTimeOffset(2026, 12, 24, 10, 30, 0, TimeSpan.FromHours(5.5));
        await session.ExecuteAsync(Context(Machine()) with { Since = since }, new Collector(), CancellationToken.None);
        Assert.Equal(since, seen);
    }

    [Fact]
    public async Task CancellingStopsTheStepRunningInTheHelper()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var helper = new LiveExecutor(async (_, _, token) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { stopped.SetResult(true); throw; }
            return 0;
        });
        using var session = Session(helper);
        await session.OpenAsync();
        using var source = new CancellationTokenSource();

        var running = session.ExecuteAsync(Context(Machine()), new Collector(), source.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        source.Cancel();

        Assert.True(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAnyAsync<Exception>(() => running);
    }

    [Fact]
    public async Task AfterACancelledStepTheNextStepOnTheSameConnectionStillWorks()
    {
        var first = true;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = Session(new LiveExecutor(async (_, _, token) =>
        {
            if (!first) return 42;
            first = false; started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }));
        await session.OpenAsync();
        using var source = new CancellationTokenSource();

        var cancelled = session.ExecuteAsync(Context(Machine()), new Collector(), source.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        source.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => cancelled);

        // The helper must not answer the cancel it already acted on, or this step would read that stray reply and fail.
        Assert.Equal(42, await session.ExecuteAsync(Context(Machine()), new Collector(), CancellationToken.None));
    }

    [Fact]
    public async Task AHelperWithoutAdministratorRightsIsNotAccepted()
    {
        using var session = Session(new LiveExecutor((_, _, _) => Task.FromResult(0)), admin: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.OpenAsync());
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task ADeclinedPromptStopsEverything()
    {
        using var session = new FixSession(_ => throw new OperationCanceledException("declined"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.OpenAsync());
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task ClosingTheSessionStopsTheHelper()
    {
        var finished = new TaskCompletionSource();
        using var session = new FixSession(async pipe =>
        {
            await FixHost.RunAsync([FixHost.Command, pipe], new LiveExecutor((_, _, _) => Task.FromResult(0)), () => true, TimeSpan.FromSeconds(20), [Machine()]);
            finished.SetResult();
        });
        await session.OpenAsync();

        session.Close();

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task AHelperThatLeftWhileIdleIsStartedAgainBeforeTheNextStepInsteadOfFailingIt()
    {
        var launches = 0;
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new FixSession(async pipe =>
        {
            var nth = Interlocked.Increment(ref launches);
            // The first helper leaves after a moment's idleness, as the real one does after five minutes; the second stays.
            await FixHost.RunAsync([FixHost.Command, pipe], new LiveExecutor((_, _, _) => Task.FromResult(7)), () => true, nth == 1 ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(20), [Machine()]);
            if (nth == 1) left.TrySetResult();
        });
        await session.OpenAsync();
        await left.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Opening again greets the helper first, finds it gone, and starts another instead of letting the first step find out.
        await session.OpenAsync();
        Assert.Equal(2, launches);
        Assert.Equal(7, await session.ExecuteAsync(Context(Machine()), new Collector(), CancellationToken.None));
    }

    [Fact]
    public async Task AHelperThatConnectsButNeverAnswersOrAnswersNonsenseIsAnIoProblemNotAHang()
    {
        using var silent = new FixSession(async pipe =>
        {
            await using var client = await HelperPipe.ConnectAsync(pipe);
            var reader = new PipeLineReader(client);
            try { while (await reader.ReadLineAsync() is not null) { } } catch (IOException) { }
        }, replyTimeout: TimeSpan.FromMilliseconds(300));
        var error = await Assert.ThrowsAsync<IOException>(() => silent.OpenAsync());
        Assert.Contains("did not answer", error.Message);
        Assert.False(silent.IsOpen);

        using var garbled = new FixSession(async pipe =>
        {
            await using var client = await HelperPipe.ConnectAsync(pipe);
            var reader = new PipeLineReader(client);
            var writer = new StreamWriter(client) { AutoFlush = true };
            await reader.ReadLineAsync();
            await writer.WriteLineAsync("not json at all");
            try { while (await reader.ReadLineAsync() is not null) { } } catch (IOException) { }
        });
        await Assert.ThrowsAsync<IOException>(() => garbled.OpenAsync());
        Assert.False(garbled.IsOpen);
    }

    private sealed class LiveExecutor(Func<FixStepContext, IProgress<CommandOutput>, CancellationToken, Task<int>> run) : IFixStepExecutor
    {
        public int Calls;
        public Task<int> ExecuteAsync(FixStepContext context, IProgress<CommandOutput> progress, CancellationToken cancellationToken) { Calls++; return run(context, progress, cancellationToken); }
    }
}

public sealed class OutputSplitterTests
{
    private static (OutputSplitter Splitter, List<string> Lines) Make()
    {
        var lines = new List<string>();
        return (new OutputSplitter((text, _) => lines.Add(text)), lines);
    }

    [Fact]
    public void WholeLinesAreReportedWhateverTheLineEndingAndSplitAcrossChunks()
    {
        var (splitter, lines) = Make();
        splitter.Feed("first\r\nsec", CommandOutputKind.Output); splitter.Feed("ond\nthird", CommandOutputKind.Output); splitter.Feed("\r\r\n", CommandOutputKind.Output);
        splitter.Finish(CommandOutputKind.Output);
        Assert.Equal(["first", "second", "third"], lines);
    }

    [Fact]
    public void ADismBarThatEndsEveryUpdateWithALineEndingIsStillShownAboutEveryTenPercent()
    {
        // Captured from a real "dism /Online /Cleanup-Image /ScanHealth": each update is \r[bar] \r\n.
        var (splitter, lines) = Make();
        splitter.Feed("\r\nDeployment Image Servicing and Management tool\r\nVersion: 10.0.26100.9549\r\n\r\n", CommandOutputKind.Output);
        for (var tenth = 49; tenth <= 1000; tenth += 10)
        {
            var bar = new string('=', tenth / 40).PadRight(27) + $"{tenth / 10.0:0.0}%".PadRight(27);
            splitter.Feed($"\r[{bar}] \r\n", CommandOutputKind.Output);
        }
        splitter.Feed("The restore operation completed successfully.\r\n", CommandOutputKind.Output); splitter.Finish(CommandOutputKind.Output);

        Assert.InRange(lines.Count(x => x.StartsWith('[')), 9, 12);
        Assert.Contains(lines, x => x.Contains("4.9%")); Assert.Equal("The restore operation completed successfully.", lines[^1]);
        Assert.Equal("Version: 10.0.26100.9549", lines[1]);
    }

    [Fact]
    public void BlankLinesAreDropped()
    {
        var (splitter, lines) = Make();
        splitter.Feed("\r\n\r\nhello\r\n   \r\n", CommandOutputKind.Output); splitter.Finish(CommandOutputKind.Output);
        Assert.Equal(["hello"], lines);
    }

    [Fact]
    public void AProgressBarThatRedrawsOneLineShowsAboutEveryTenPercent()
    {
        var (splitter, lines) = Make();
        splitter.Feed("Deployment Image Servicing\r\n", CommandOutputKind.Output);
        for (var i = 0; i <= 1000; i += 3) splitter.Feed($"[=====   {i / 10.0:0.0}%   ]\r", CommandOutputKind.Output);
        splitter.Feed("[===== 100.0% =====]\r\nThe operation completed successfully.\r\n", CommandOutputKind.Output);
        splitter.Finish(CommandOutputKind.Output);

        Assert.Equal("Deployment Image Servicing", lines[0]); Assert.Equal("The operation completed successfully.", lines[^1]);
        Assert.InRange(lines.Count, 8, 16);
        Assert.Contains(lines, x => x.Contains("100.0%"));
    }

    [Fact]
    public void AProgressLineThatEndsWithANewlineIsAnOrdinaryLine()
    {
        var (splitter, lines) = Make();
        splitter.Feed("Verification 100% complete.\r\n", CommandOutputKind.Output);
        splitter.Finish(CommandOutputKind.Output);
        Assert.Equal(["Verification 100% complete."], lines);
    }

    [Fact]
    public void TheLastLineIsReportedEvenWithoutALineEnding()
    {
        var (splitter, lines) = Make();
        splitter.Feed("done", CommandOutputKind.Output); splitter.Finish(CommandOutputKind.Output);
        Assert.Equal(["done"], lines);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
[Collection("Processes")]
public sealed class FixExecutorLiveTests
{
    // These start real, harmless, read-only Windows programs to check that output really is read as it arrives and in the right text encoding.
    private static bool Applies => OperatingSystem.IsWindows();

    private static FixStepContext Context(FixStep step) =>
        new(new() { Id = "live", Name = "Live", Group = FixGroup.Windows, Scope = FixScope.User, Summary = "s", Effect = "e", Steps = [step] }, [], 0, step);

    [Fact]
    public async Task AProgramOutputIsStreamedAndReadInTheConsoleCodePage()
    {
        if (!Applies) return;
        var progress = new Collector();
        var code = await new FixStepExecutor().ExecuteAsync(Context(new() { Title = "ipconfig", File = "ipconfig.exe", Args = [] }), progress, CancellationToken.None);
        Assert.Equal(0, code);
        Assert.Contains("Windows IP Configuration", progress.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('\0', progress.Text);
    }

    [Fact]
    public async Task SfcSendsUtf16AndItIsReadAsReadableText()
    {
        if (!Applies) return;
        var progress = new Collector();
        // Without administrator rights sfc only says that it needs them, in UTF-16; readable text here proves the decoding.
        var code = await new FixStepExecutor().ExecuteAsync(Context(new() { Title = "sfc", File = "sfc.exe", Args = ["/?"], Encoding = FixEncoding.Utf16, Ok = [0, 1] }), progress, CancellationToken.None);
        Assert.InRange(code, 0, 1);
        // The help wording differs between Windows builds, but every one names the program; UTF-16 read wrongly would be "S F C" with gaps.
        Assert.Contains("sfc", progress.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('\0', progress.Text);
    }

    [Fact]
    public async Task WindowsPowerShellOutputIsReadAsUtf8WhateverTheConsolePageIs()
    {
        if (!Applies) return;
        var progress = new Collector();
        var step = new FixStep { Title = "ps", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", "'caf' + [char]0x00E9 + ' ' + [char]0x2713; 'second line'"], Encoding = FixEncoding.Utf8 };
        var code = await new FixStepExecutor().ExecuteAsync(Context(step), progress, CancellationToken.None);
        Assert.Equal(0, code);
        Assert.Contains("caf\u00e9 \u2713", progress.Text); Assert.Contains("second line", progress.Text);
    }

    [Fact]
    public async Task APowerShellErrorComesBackAsAnErrorLineNotAsRawMarkup()
    {
        if (!Applies) return;
        var progress = new Collector();
        var step = new FixStep { Title = "ps", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference = 'Stop'; throw 'something broke'"], Encoding = FixEncoding.Utf8 };
        var code = await new FixStepExecutor().ExecuteAsync(Context(step), progress, CancellationToken.None);
        Assert.NotEqual(0, code);
        Assert.Contains("something broke", progress.Text); Assert.DoesNotContain("CLIXML", progress.Text); Assert.DoesNotContain("<Objs", progress.Text);
    }

    [Fact]
    public async Task OutputIsReportedWhileTheProgramIsStillRunning()
    {
        if (!Applies) return;
        var progress = new Collector();
        var first = new TaskCompletionSource();
        var watching = new Progress(progress, () => first.TrySetResult());
        var step = new FixStep { Title = "ps", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", "'early'; Start-Sleep -Seconds 4; 'late'"], Encoding = FixEncoding.Utf8 };
        var running = new FixStepExecutor().ExecuteAsync(Context(step), watching, CancellationToken.None);

        await first.Task.WaitAsync(TimeSpan.FromSeconds(3.5));
        Assert.False(running.IsCompleted); Assert.DoesNotContain("late", progress.Text);
        await running;
        Assert.Contains("late", progress.Text);
    }

    [Fact]
    public async Task CancellingKillsTheProgram()
    {
        if (!Applies) return;
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
        var step = new FixStep { Title = "ps", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 60"], Encoding = FixEncoding.Utf8 };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FixStepExecutor().ExecuteAsync(Context(step), new Collector(), source.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task AStepThatMustNotBeInterruptedIsAllowedToFinishWhenStopped()
    {
        if (!Applies) return;
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var progress = new Collector();
        var step = new FixStep { Title = "slow", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 3; 'finished anyway'"], Encoding = FixEncoding.Utf8, Uninterruptible = true };
        var code = await new FixStepExecutor().ExecuteAsync(Context(step), progress, source.Token);
        Assert.Equal(0, code);
        Assert.Contains("finished anyway", progress.Text); Assert.Contains("allowed to finish", progress.Text);
    }

    [Fact]
    public async Task WindowsPowerShellGetsTheSystemModulePathAndTakesModuleQualifiedNames()
    {
        if (!Applies) return;
        var progress = new Collector();
        var step = new FixStep { Title = "ps", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", @"Microsoft.PowerShell.Utility\Write-Output ('path=' + $env:PSModulePath); Microsoft.PowerShell.Core\ForEach-Object -InputObject 1 { 'qualified ok' }"], Encoding = FixEncoding.Utf8 };
        var code = await new FixStepExecutor().ExecuteAsync(Context(step), progress, CancellationToken.None);
        Assert.Equal(0, code);
        // The real protection is that every cmdlet names its module, so command discovery never searches the path. The executor also sets
        // PSModulePath to the system module folders; Windows PowerShell still prepends the user's Documents folder on startup, so that part is
        // only defence in depth, which is exactly why the qualified names matter.
        Assert.Contains("qualified ok", progress.Text);
        var path = progress.Lines(CommandOutputKind.Output).Single(x => x.StartsWith("path=", StringComparison.Ordinal))[5..];
        Assert.Contains(@"\WindowsPowerShell\v1.0\Modules", path, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(FixStepExecutor.ModulePath().Split(';')[0], path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProgramsAndFoldersOutsideTheListAreRefusedEvenWhenTheStepIsBuiltByHand()
    {
        if (!Applies) return;
        var executor = new FixStepExecutor();
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(new() { Title = "x", File = "cmd.exe", Args = ["/c", "echo no"] }), new Collector(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(new() { Title = "x", Kind = FixStepKind.DeleteFiles, Path = @"%USERPROFILE%\Documents", Patterns = ["*"] }), new Collector(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(new() { Title = "x", Kind = FixStepKind.RenameFolder, Path = @"%SystemRoot%\System32" }), new Collector(), CancellationToken.None));
    }

    [Fact]
    public async Task AProgramThatIsNotInstalledIsSaidPlainly()
    {
        if (!Applies) return;
        var step = new FixStep { Title = "x", File = "onedrive", Args = ["/reset"] };
        if (FixGuard.Resolve("onedrive") is not null) return;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new FixStepExecutor().ExecuteAsync(Context(step), new Collector(), CancellationToken.None));
        Assert.Contains("not installed", error.Message);
    }

    private sealed class Progress(Collector inner, Action onFirst) : IProgress<CommandOutput>
    {
        public void Report(CommandOutput value) { inner.Report(value); if (value.Text.Contains("early")) onFirst(); }
    }

    [Fact]
    public void TheCatalogProgramsAllExistOnThisPcExceptOptionalOnes()
    {
        if (!Applies) return;
        foreach (var step in FixCatalog.Load().SelectMany(x => x.Steps).Where(x => x.Kind == FixStepKind.Run && !x.File.Equals("onedrive", StringComparison.OrdinalIgnoreCase)))
            Assert.True(File.Exists(FixGuard.Resolve(step.File)), step.File);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
[Collection("Processes")]
public sealed class FixQueueLiveTests
{
    [Fact]
    public async Task AFixShowsItsOutputInTheQueueWhileItIsStillRunning()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A real program, run by the real executor, through the real queue the Queue page reads.
        // The program holds its second line back until the test has looked at the queue, so a slow or busy machine cannot make the two lines arrive together.
        var gate = Path.Combine(Path.GetTempPath(), "tidywindow-live-" + Guid.NewGuid().ToString("N"));
        var script = "('first ' + 'line'); $g = '" + gate.Replace("'", "''") + "'; for ($i = 0; $i -lt 300 -and -not (Test-Path -LiteralPath $g); $i++) { Start-Sleep -Milliseconds 100 }; ('last ' + 'line')";
        var item = new FixItem
        {
            Id = "live-demo", Name = "Live demo", Group = FixGroup.Windows, Scope = FixScope.User, Summary = "s", Effect = "e",
            Steps =
            [
                new() { Title = "Print, wait, print", File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", script], Encoding = FixEncoding.Utf8 },
                new() { Title = "Second step", File = "ipconfig.exe", Args = [] }
            ]
        };
        var service = new FixService([item], new FixStepExecutor(), null, () => false, null);
        var queue = PackageOperationQueue.WithLiveOutput((operation, progress, token) => operation.Fix is { } run ? service.RunAsync(run, progress, token) : throw new InvalidOperationException());

        var added = queue.Enqueue([PackageOperation.ForFix(item, [])]);
        Assert.Single(added);
        // The same fix cannot be queued twice at once.
        Assert.Empty(queue.Enqueue([PackageOperation.ForFix(item, [])]));

        string midway = "";
        for (var i = 0; i < 150 && !midway.Contains("first line"); i++)
        {
            await Task.Delay(100);
            midway = queue.Snapshot().Entries.Single().Output;
        }
        var during = queue.Snapshot().Entries.Single();
        Assert.Equal(QueueItemState.Running, during.State);
        Assert.Contains("Step 1 of 2: Print, wait, print", midway); Assert.Contains("first line", midway);
        Assert.DoesNotContain("last line", midway);

        File.WriteAllText(gate, "go");
        await queue.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
        File.Delete(gate);
        var done = queue.Snapshot().Entries.Single();
        Assert.Equal(QueueItemState.Finished, done.State); Assert.Equal(ActionOutcome.Completed, done.Result!.Outcome);
        Assert.Contains("last line", done.Output); Assert.Contains("Step 2 of 2: Second step", done.Output);
        Assert.Equal("Live demo finished", done.Result.Message);
    }

    [Fact]
    public void AFixAndAPackageNeverShareAQueueSlot()
    {
        var item = new FixItem { Id = "winget", Name = "n", Group = FixGroup.Windows, Scope = FixScope.User, Summary = "s", Effect = "e", Steps = [new() { Title = "t", File = "wsreset.exe" }] };
        var fix = PackageOperation.ForFix(item, []);
        Assert.StartsWith(PackageOperation.FixPrefix, fix.ResourceKey);
        Assert.NotEqual(PackageOperation.Resource(ManagerKind.Winget, "winget"), fix.ResourceKey);
        Assert.Equal(PackageOperationKind.Fix, fix.Kind);
    }
}
