using System.Diagnostics;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Windows PowerShell that stays open for a visit of the helper: its framing, how it starts, and how it recovers.</summary>
public sealed class DebloatPowerShellSessionTests
{
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(90);

    [Fact]
    public void ARequestIsOneLineOfBase64AndASentinelAndTheAnswerDecodes()
    {
        var line = DebloatPowerShellSession.Request("'héllo ✓'\r\n'two'", "TWabc");

        Assert.DoesNotContain('\n', line);
        Assert.EndsWith("|TWabc", line);
        Assert.Equal("'héllo ✓'\r\n'two'", DebloatPowerShellSession.Text(line[..line.LastIndexOf('|')]));
        Assert.Equal("", DebloatPowerShellSession.Text("not base64!"));
    }

    [Fact]
    public void TheWorkersLoopIsASingleLineBecauseItTravelsOnTheCommandLine() => Assert.DoesNotContain('\n', DebloatPowerShellSession.Loop);

    [Fact]
    public void TheWorkerIsStartedLikeEveryOneShotScriptAndItsLoopIsPassedOnTheCommandLine()
    {
        var info = DebloatPowerShellSession.DefaultStart();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        Assert.Equal(DebloatProcess.PowerShell, info.FileName);
        Assert.Equal(Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"), info.FileName);
        Assert.Equal(Path.Combine(windows, "System32"), info.WorkingDirectory);
        Assert.Equal(DebloatProcess.SystemModulePath, info.Environment["PSModulePath"]);
        Assert.DoesNotContain("Documents", info.Environment["PSModulePath"], StringComparison.OrdinalIgnoreCase);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.Equal(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand"], info.ArgumentList.Take(5));
        var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(info.ArgumentList[5]));
        Assert.StartsWith(DebloatProcess.Prelude, script);
        Assert.Contains("$WarningPreference='SilentlyContinue'", script);
        Assert.EndsWith(DebloatPowerShellSession.Loop, script);
    }

    [Fact]
    public void ScriptsRunInTheOpenWorkerAndTheirOutputComesBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();

        var result = session.Run("'a'; 'b'; 1 + 1", Plenty);

        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("a\nb\n2", result.Output);
        Assert.Equal("", result.Error);
    }

    [Fact]
    public void ManyScriptsShareOneWorker()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();

        for (var i = 0; i < 5; i++) Assert.Equal($"n{i}", session.Run($"'n{i}'", Plenty).Output);

        Assert.Equal(1, session.Starts);
        Assert.True(session.IsRunning);
    }

    [Fact]
    public void AScriptThatThrowsComesBackAsAFailureWithItsMessageAndTheNextOneStillRuns()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();

        var failed = session.Run("throw 'it broke'", Plenty);
        var next = session.Run("'fine'", Plenty);

        Assert.Equal(1, failed.ExitCode);
        Assert.Equal("it broke", failed.Error);
        Assert.Equal("it broke", failed.Problem);
        Assert.Equal("fine", next.Output);
        Assert.Equal(1, session.Starts);
    }

    [Fact]
    public void ABrokenScriptIsAFailureNotACrash()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();

        var result = session.Run("if(", Plenty);

        Assert.NotEqual(0, result.ExitCode);
        Assert.NotEqual("", result.Error);
        Assert.Equal("ok", session.Run("'ok'", Plenty).Output);
    }

    [Fact]
    public void TextWithAccentsQuotesAndLineBreaksSurvivesTheTrip()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();

        var result = session.Run("'héllo ✓ \"quoted\" ''single'''; \"line1`nline2\"", Plenty);

        Assert.Equal("héllo ✓ \"quoted\" 'single'\nline1\nline2", result.Output);
    }

    [Fact]
    public void TheWorkerRunsWithTheSameHardeningAsEveryOtherScriptAndStopsOnErrorsLikeThem()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();

        Assert.Equal(DebloatProcess.SystemModulePath, session.Run("$env:PSModulePath", Plenty).Output);
        Assert.Equal(DebloatProcess.System32, session.Run("[Environment]::CurrentDirectory", Plenty).Output, ignoreCase: true);
        Assert.Equal("Stop|SilentlyContinue|SilentlyContinue", session.Run("\"$ErrorActionPreference|$ProgressPreference|$WarningPreference\"", Plenty).Output);
    }

    [Fact]
    public void ThePackageModuleWindowsShipsIsTheOneThatRunsInTheWorker()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();

        // Which packages exist depends on the machine (a CI runner has no Microsoft Store), so ask for one this machine has.
        var installed = session.Run("Appx\\Get-AppxPackage | Select-Object -First 1 -ExpandProperty Name", Plenty);
        Assert.Equal(0, installed.ExitCode);
        var name = installed.Output.Trim();

        var result = session.Run(DebloatScripts.PackagesFor([name.Length > 0 ? name : "Microsoft.WindowsStore"], elevated: false), Plenty);

        Assert.Equal(0, result.ExitCode);
        // With no package at all the module still ran and answered with an empty list.
        if (name.Length > 0) Assert.Contains(name, result.Output);
        else Assert.Equal("[]", result.Output.Trim());
    }

    [Fact]
    public void AScriptThatRunsTooLongEndsTheWorkerAndTheNextScriptGetsAFreshOne()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();
        Assert.Equal("warm", session.Run("'warm'", Plenty).Output);
        var timer = Stopwatch.StartNew();

        var slow = session.Run(@"Microsoft.PowerShell.Utility\Start-Sleep -Seconds 60", TimeSpan.FromSeconds(2));

        Assert.True(slow.TimedOut);
        Assert.Equal(-1, slow.ExitCode);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), $"Took {timer.Elapsed}.");
        Assert.False(session.IsRunning);
        Assert.Equal("recovered", session.Run("'recovered'", Plenty).Output);
        Assert.Equal(2, session.Starts);
    }

    [Fact]
    public void AStopThatIsAskedForEndsTheWorkerAndTheNextScriptStillRuns()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();
        Assert.Equal("warm", session.Run("'warm'", Plenty).Output);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        Assert.ThrowsAny<OperationCanceledException>(() => session.Run(@"Microsoft.PowerShell.Utility\Start-Sleep -Seconds 60", Plenty, stop.Token));

        Assert.False(session.IsRunning);
        Assert.Equal("back", session.Run("'back'", Plenty).Output);
        Assert.Equal(2, session.Starts);
    }

    [Fact]
    public void AStopTheHelperSetsForTheThreadReachesTheWorkerWithoutBeingPassedDown()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        using (DebloatProcess.StopWith(stop.Token))
            Assert.ThrowsAny<OperationCanceledException>(() => DebloatProcess.Script(session, @"Microsoft.PowerShell.Utility\Start-Sleep -Seconds 60", Plenty));

        Assert.Equal("back", session.Run("'back'", Plenty).Output);
    }

    [Fact]
    public void AWorkerThatDiesMidScriptIsReportedAndReplacedOnTheNextScript()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();
        Assert.Equal("warm", session.Run("'warm'", Plenty).Output);

        var died = session.Run("[Environment]::Exit(3)", Plenty);

        Assert.False(died.TimedOut);
        Assert.NotEqual(0, died.ExitCode);
        Assert.Contains("stopped", died.Problem);
        Assert.Equal("again", session.Run("'again'", Plenty).Output);
        Assert.Equal(2, session.Starts);
    }

    [Fact]
    public void ScriptsFromSeveralThreadsRunOneAtATimeAndEachGetsItsOwnAnswer()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = new DebloatPowerShellSession();

        var answers = Enumerable.Range(0, 6).AsParallel().WithDegreeOfParallelism(6).Select(i => session.Run($"'r{i}'", Plenty).Output).ToList();

        Assert.Equal(Enumerable.Range(0, 6).Select(i => $"r{i}").Order(), answers.Order());
        Assert.Equal(1, session.Starts);
    }

    [Fact]
    public void ClosingTheSessionEndsTheWorkerAndRefusesFurtherScripts()
    {
        if (!OperatingSystem.IsWindows()) return;
        var session = new DebloatPowerShellSession();
        Assert.Equal("x", session.Run("'x'", Plenty).Output);

        session.Dispose();
        session.Dispose();

        Assert.False(session.IsRunning);
        Assert.Throws<ObjectDisposedException>(() => session.Run("'y'", Plenty));
    }

    [Fact]
    public void ASessionThatWasNeverUsedStartsNothing()
    {
        using var session = new DebloatPowerShellSession();

        Assert.Equal(0, session.Starts);
        Assert.False(session.IsRunning);
    }

    [Fact]
    public void WindowsPowerShellPutsTheAccountsOwnModulesFirstSoThePreludeSetsTheModulePathAgainInEveryScript()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Contains("$env:PSModulePath='" + DebloatProcess.SystemModulePath + "'", DebloatProcess.Prelude);
        Assert.Equal(DebloatProcess.SystemModulePath, DebloatProcess.Script("$env:PSModulePath", Plenty).Output);
    }

    [Fact]
    public void WithoutASessionAScriptRunsInAOneShotPowerShellAsBefore()
    {
        if (!OperatingSystem.IsWindows()) return;

        var result = DebloatProcess.Script((DebloatPowerShellSession?)null, "'one-shot'", Plenty);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("one-shot", result.Output);
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsDebloatSystemFastReadTests
{
    private static DebloatItem Feature(params string[] files) =>
        new() { Id = "x-feature", Name = "X", Group = DebloatGroup.Components, Kind = DebloatKind.OptionalFeature, Feature = "X-Feature", DetectFiles = files, Summary = "s", Effect = "e" };

    [Fact]
    public void AnOptionalFeatureIsOnWhenItsFileIsInSystem32()
    {
        var system = new WindowsDebloatSystem(elevated: false);

        Assert.True(system.IsOptionalFeatureEnabled(Feature("cmd.exe")));
        Assert.True(system.IsOptionalFeatureEnabled(Feature("missing-one.dll", "cmd.exe")));
        Assert.False(system.IsOptionalFeatureEnabled(Feature("definitely-not-here.dll")));
        Assert.False(system.IsOptionalFeatureEnabled(Feature()));
    }

    [Fact]
    public void AFileOutsideSystem32IsNeverLookedAt()
    {
        var system = new WindowsDebloatSystem(elevated: false);

        Assert.False(system.IsOptionalFeatureEnabled(Feature(@"..\explorer.exe")));
        Assert.False(system.IsOptionalFeatureEnabled(Feature(@"C:\Windows\explorer.exe")));
        Assert.False(system.IsOptionalFeatureEnabled(Feature(@"drivers\..\..\explorer.exe")));
    }

    [Fact]
    public void OnlyAnOptionalFeatureItemIsEverOn() =>
        Assert.False(new WindowsDebloatSystem(elevated: false).IsOptionalFeatureEnabled(new() { Id = "x-cap", Name = "X", Group = DebloatGroup.Components, Kind = DebloatKind.Capability, Capability = "X.Cap", DetectFiles = ["cmd.exe"], Summary = "s", Effect = "e" }));

    [Fact]
    public void ACapabilityCountsWhenOnePackageOfItIsInstalledAndWindowsHasNotMarkedItRemoved()
    {
        var packages = new Dictionary<string, string[]>
        {
            ["App.StepsRecorder"] = ["steps-old", "steps-new"],
            ["Hello.Face.20134"] = ["hello"],
            ["OpenSSH.Client"] = ["ssh"],
            ["Windows.Kernel.LA57"] = ["la57"],
            ["MathRecognizer"] = []
        };
        var installed = new HashSet<string> { "steps-new", "hello", "la57" };

        var found = WindowsDebloatSystem.CapabilitiesFrom(packages.Keys, name => packages[name], installed.Contains, name => name == "Windows.Kernel.LA57");

        Assert.Equal(["App.StepsRecorder", "Hello.Face.20134"], found.Order());
        Assert.Contains("hello.face.20134", found);
    }

    [Fact]
    public void ThePageListsItsPackagesInProcessWhenItCanAndNeverStartsPowerShellForThem()
    {
        var calls = 0;
        var fast = new[] { new AppxFact("Acme.Fast", "Acme.Fast_1.0.0.0_x64__abc", "Acme.Fast_abc", false, false, [], @"C:\x") };
        var system = new WindowsDebloatSystem(elevated: false, readUserPackages: () => { calls++; return fast; });

        var packages = system.Packages();

        Assert.Equal(1, calls);
        Assert.Contains(packages, x => x.Name == "Acme.Fast" && x.InstallLocation == @"C:\x");
        Assert.All(packages, x => Assert.Empty(x.Users));
    }

    [Fact]
    public void ARealPackageFromTheReaderIsNarrowedByNameWithoutStartingPowerShell()
    {
        var fast = new[] { new AppxFact("Acme.Fast", "Acme.Fast_1.0.0.0_x64__abc", "Acme.Fast_abc", false, false, []), new AppxFact("Acme.Other", "Acme.Other_1.0.0.0_x64__abc", "Acme.Other_abc", false, false, []) };
        var system = new WindowsDebloatSystem(elevated: false, readUserPackages: () => fast);

        var found = system.PackagesFor(["Acme.Fast", "Nothing.Here*"]);

        Assert.Equal(["Acme.Fast"], found.Select(x => x.Name));
        Assert.Empty(system.PackagesFor([]));
    }

    [Fact]
    public void AReaderThatFailsFallsBackToPowerShell()
    {
        var system = new WindowsDebloatSystem(elevated: false, readUserPackages: () => throw new InvalidOperationException("no package manager"));

        var packages = system.Packages();

        Assert.NotEmpty(packages);
        Assert.Contains(packages, x => x.Name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NamesComeFromTheReaderAndAFailureIsJustNoNames()
    {
        var named = new WindowsDebloatSystem(elevated: false, readDisplayNames: names => names.ToDictionary(x => x, x => x + "!"));
        var failing = new WindowsDebloatSystem(elevated: false, readDisplayNames: _ => throw new InvalidOperationException("nope"));

        Assert.Equal("Acme!", named.DisplayNamesFor(["Acme"])["Acme"]);
        Assert.Empty(failing.DisplayNamesFor(["Acme"]));
        Assert.Empty(new WindowsDebloatSystem(elevated: false).DisplayNamesFor(["Acme"]));
    }

    [Fact]
    public void TheCapabilitiesOfThisPcCanBeReadFromTheRegistryAndAreFast()
    {
        var system = new WindowsDebloatSystem(elevated: false);
        var timer = Stopwatch.StartNew();

        var found = system.InstalledCapabilities();

        timer.Stop();
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"Took {timer.Elapsed}.");
        Assert.All(found, x => Assert.DoesNotContain("~", x));
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsPlaybookOutcomeTests
{
    private static DebloatProcess.Result Result(int code, string output = "", string error = "", bool timedOut = false) => new(code, output, timedOut, error);

    [Fact]
    public void ARemovedCapabilityAnswersWithItsFullNamesAndWhetherARestartIsNeeded()
    {
        var outcome = WindowsPlaybooks.CapabilityOutcome(Result(0, """{"n":["Hello.Face.20134~~~~0.0.1.0","Hello.Face.20135~~~~0.0.1.0"],"r":true}"""), "remove");

        Assert.True(outcome.Ok);
        Assert.Equal(["Hello.Face.20134~~~~0.0.1.0", "Hello.Face.20135~~~~0.0.1.0"], outcome.Families);
        Assert.Equal("Restart Windows to finish.", outcome.Note);
    }

    [Fact]
    public void OneNameComesBackAsAStringNotAList()
    {
        var outcome = WindowsPlaybooks.CapabilityOutcome(Result(0, """{"n":"App.StepsRecorder~~~~0.0.1.0","r":false}"""), "remove");

        Assert.Equal(["App.StepsRecorder~~~~0.0.1.0"], outcome.Families);
        Assert.Null(outcome.Note);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"n":[],"r":false}""")]
    public void NothingFoundToChangeIsNotAFailure(string output)
    {
        var outcome = WindowsPlaybooks.CapabilityOutcome(Result(0, output), "remove");

        Assert.True(outcome.Ok);
        Assert.Empty(outcome.Families!);
    }

    [Fact]
    public void ANameThatIsNotAPlainNameIsNeverPassedOn() =>
        Assert.Equal(["Good.Name~~~~0.0.1.0"], WindowsPlaybooks.CapabilityOutcome(Result(0, """{"n":["Good.Name~~~~0.0.1.0","bad name; calc"],"r":false}"""), "remove").Families);

    [Fact]
    public void ACapabilityThatFailsOrTakesTooLongSaysSo()
    {
        var failed = WindowsPlaybooks.CapabilityOutcome(Result(1, error: "The requested operation requires elevation."), "remove");
        var slow = WindowsPlaybooks.CapabilityOutcome(Result(-1, timedOut: true), "add back");

        Assert.False(failed.Ok);
        Assert.Contains("would not remove", failed.Error);
        Assert.Contains("requires elevation", failed.Error);
        Assert.False(slow.Ok);
        Assert.Contains("too long to add back", slow.Error);
    }

    [Theory]
    [InlineData(0, false, true, null)]
    [InlineData(3010, false, true, "Restart Windows to finish.")]
    [InlineData(3010, true, true, "Restart Windows to finish.")]
    public void AnOptionalFeatureIsSwitchedWhenDismSaysSoOrNeedsARestart(int exit, bool enable, bool ok, string? note)
    {
        var outcome = WindowsPlaybooks.FeatureOutcome(Result(exit), enable, "TelnetClient");

        Assert.Equal(ok, outcome.Ok);
        Assert.Equal(note, outcome.Note);
    }

    [Fact]
    public void AFeatureThisWindowsDoesNotHaveIsNothingToSwitchOffButCannotBeSwitchedOn()
    {
        var missing = Result(unchecked((int)0x800F080C));

        Assert.True(WindowsPlaybooks.FeatureOutcome(missing, enable: false, "TelnetClient").Ok);
        var on = WindowsPlaybooks.FeatureOutcome(missing, enable: true, "TelnetClient");
        Assert.False(on.Ok);
        Assert.Contains("TelnetClient", on.Error);
    }

    [Fact]
    public void AFeatureDismWillNotChangeOrTakesTooLongIsAFailureWithTheReason()
    {
        var failed = WindowsPlaybooks.FeatureOutcome(Result(1, "Error: 740 Elevated permissions are required."), enable: false, "TelnetClient");
        var slow = WindowsPlaybooks.FeatureOutcome(Result(-1, timedOut: true), enable: true, "TelnetClient");

        Assert.False(failed.Ok);
        Assert.Contains("would not switch TelnetClient off", failed.Error);
        Assert.Contains("Elevated", failed.Error);
        Assert.False(slow.Ok);
        Assert.Contains("too long", slow.Error);
    }

    [Fact]
    public void ABadFeatureOrCapabilityNameIsRefusedBeforeAnythingRuns()
    {
        var books = new WindowsPlaybooks();

        Assert.False(books.RemoveOptionalFeature("a b; calc").Ok);
        Assert.False(books.RestoreOptionalFeature("").Ok);
        Assert.Throws<ArgumentException>(() => DebloatScripts.RemoveCapability("a b; calc"));
        Assert.Throws<ArgumentException>(() => DebloatScripts.AddCapability("Hello.Face", ["OpenSSH.Server~~~~0.0.1.0"]));
        Assert.Throws<ArgumentException>(() => DebloatScripts.AddCapability("Hello.Face", ["Hello.Face.20134'; calc; '"]));
        Assert.Throws<ArgumentException>(() => DebloatScripts.PackagesFor(["Acme.Tool'; calc; '"], true));
    }

    [Fact]
    public void TheCapabilityScriptsOnlyMatchTheCapabilityTheyWereAskedFor()
    {
        var remove = DebloatScripts.RemoveCapability("Hello.Face");
        var add = DebloatScripts.AddCapability("Hello.Face", []);

        Assert.Contains(@"-Name 'Hello.Face*'", remove);
        Assert.Contains(@"^Hello\.Face(\.[0-9]+)?$", remove);
        Assert.Contains(@"^Hello\.Face(\.[0-9]+)?$", add);
        Assert.Contains("-eq 'Installed'", remove);
        Assert.Contains("-ne 'Installed'", add);
        Assert.Contains("'Hello.Face.20134~~~~0.0.1.0'", DebloatScripts.AddCapability("Hello.Face", ["Hello.Face.20134~~~~0.0.1.0"]));
    }

    [Fact]
    public void TheTargetedPackageScriptAsksForEachNameOnce()
    {
        var script = DebloatScripts.PackagesFor(["AD2F1837.*", "ad2f1837.*", "Microsoft.BingNews"], elevated: true);

        Assert.Contains("'AD2F1837.*','Microsoft.BingNews'", script);
        Assert.Contains("-AllUsers -Name $n", script);
        Assert.DoesNotContain("-AllUsers -Name $n", DebloatScripts.PackagesFor(["Microsoft.BingNews"], elevated: false));
    }
}

public sealed class DebloatSessionLiveTests
{
    // Read-only and opt-in like the other live checks: times the same targeted question in a PowerShell started for each script and in the one that stays open.
    [LiveFact]
    public void AWarmWorkerAnswersFarFasterThanAFreshPowerShellEveryTime()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string script = @"Appx\Get-AppxPackage -Name 'Microsoft.WindowsStore'|ForEach-Object{$_.Name}";
        const int runs = 8;
        var cold = Stopwatch.StartNew();
        for (var i = 0; i < runs; i++) Assert.Equal("Microsoft.WindowsStore", DebloatProcess.Script(script, TimeSpan.FromSeconds(90)).Output);
        cold.Stop();

        using var session = new DebloatPowerShellSession();
        var first = Stopwatch.StartNew();
        Assert.Equal("Microsoft.WindowsStore", session.Run(script, TimeSpan.FromSeconds(90)).Output);
        first.Stop();
        var warm = Stopwatch.StartNew();
        for (var i = 0; i < runs; i++) Assert.Equal("Microsoft.WindowsStore", session.Run(script, TimeSpan.FromSeconds(90)).Output);
        warm.Stop();

        Console.WriteLine($"{runs} one-shot PowerShells: {cold.ElapsedMilliseconds} ms ({cold.ElapsedMilliseconds / runs} ms each). Open worker: first {first.ElapsedMilliseconds} ms, then {runs} more in {warm.ElapsedMilliseconds} ms ({warm.ElapsedMilliseconds / runs} ms each).");
        Assert.True(warm.Elapsed < cold.Elapsed);
    }
}
