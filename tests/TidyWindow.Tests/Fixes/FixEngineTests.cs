using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Check, repair, escalate, verify: what a fix does with what its checks find, and what it says at the end.</summary>
public sealed class FixEngineTests
{
    private static FixStep Check(string id, FixPhase phase = FixPhase.Check, string when = "", string waits = "") => new() { Title = id, Id = id, Phase = phase, File = "netsh.exe", Args = ["int", "tcp", "show", "global"], Warn = [1], Optional = true, When = when, If = waits };
    private static FixStep Repair(string id, string waits = "", bool optional = false) => new() { Title = id, Id = id, File = "ipconfig.exe", Args = ["/flushdns"], If = waits, Optional = optional };
    private static FixItem Item(params FixStep[] steps) => new() { Id = "item", Name = "Item", Group = FixGroup.Network, Scope = FixScope.Machine, Summary = "s", Effect = "e", Options = [new FixOption { Id = "force", Label = "Force" }], Steps = steps };
    private static async Task<(PackageActionResult Result, ScriptedExecutor Executor, Collector Output)> Run(FixItem item, Action<ScriptedExecutor> setup, params string[] options)
    {
        var executor = new ScriptedExecutor(); setup(executor);
        var output = new Collector();
        return (await new FixRunner(executor).RunAsync(item, options, output, CancellationToken.None), executor, output);
    }

    private static FixItem Ladder() => Item(Check("look"), Repair("light", "look"), Check("look again", FixPhase.Verify), Repair("strong", "look again"), Check("look once more", FixPhase.Verify, waits: "look again"));

    // ---- What runs ----

    [Fact]
    public async Task AHealthyPcIsCheckedAndLeftAlone()
    {
        var (result, executor, output) = await Run(Ladder(), x => x.Prints["look again"] = "::good:: All fine.\n");
        Assert.Equal(["look", "look again"], executor.Ran);
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Contains("NOT NEEDED  light", result.Detail);
        Assert.Contains("Not needed", output.Text);
        Assert.Equal([new FixFinding(FixFindingKind.Good, "All fine.")], result.Findings);
    }

    [Fact]
    public async Task AStrongerRepairOnlyFollowsWhenTheLightOneDidNotHelp()
    {
        var (helped, light, _) = await Run(Ladder(), x => x.Codes["look"] = 1);
        Assert.Equal(["look", "light", "look again"], light.Ran);
        Assert.Equal(ActionOutcome.Completed, helped.Outcome);

        var (_, strong, _) = await Run(Ladder(), x => { x.Codes["look"] = 1; x.Codes["look again"] = 1; });
        Assert.Equal(["look", "light", "look again", "strong", "look once more"], strong.Ran);
    }

    [Fact]
    public async Task AnOptionCanMakeARepairRunEvenWhenNothingWasFound()
    {
        var item = Item(Check("look"), Repair("light", "look|@force"));
        Assert.Equal(["look"], (await Run(item, _ => { })).Executor.Ran);
        Assert.Equal(["look", "light"], (await Run(item, _ => { }, "force")).Executor.Ran);
    }

    [Fact]
    public async Task ACheckThatCouldNotTellDoesNotKeepTheRepairAway()
    {
        var (_, executor, _) = await Run(Item(Check("look"), Repair("light", "look")), x => x.Codes["look"] = 2);
        Assert.Equal(["look", "light"], executor.Ran);
        var (_, broken, _) = await Run(Item(Check("look"), Repair("light", "look")), x => x.Throws["look"] = new TimeoutException());
        Assert.Equal(["look", "light"], broken.Ran);
    }

    // ---- What it says at the end ----

    [Fact]
    public async Task WhatTheLastVerificationFoundDecidesNotWhatWasWrongBefore()
    {
        var (result, _, output) = await Run(Ladder(), x =>
        {
            x.Codes["look"] = 1; x.Codes["look again"] = 1;
            x.Prints["look"] = "::problem[force]:: The server is dead.\n"; x.Prints["look again"] = "::problem:: The server is still dead.\n";
            x.Prints["strong"] = "::fixed:: Another server is used.\n"; x.Prints["look once more"] = "::good:: The server answers.\n";
        });
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal("Item fixed one thing", result.Message);
        Assert.Equal([FixFindingKind.Fixed, FixFindingKind.Good], result.Findings!.Select(x => x.Kind));
        Assert.DoesNotContain("Still wrong", result.Detail);
        // The person reads sentences, never the markers.
        Assert.DoesNotContain("::", output.Text);
        Assert.Contains("Problem: The server is dead.", output.Text);
    }

    [Fact]
    public async Task AFixThatDidNotHelpSaysSoAndNeverClaimsItWorked()
    {
        var (result, _, _) = await Run(Ladder(), x =>
        {
            foreach (var id in new[] { "look", "look again", "look once more" }) { x.Codes[id] = 1; x.Prints[id] = "::problem:: No sound device.\n"; }
            x.Prints["strong"] = "::next:: Restart Windows.\n";
        });
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Equal("Item finished, but one thing still needs attention", result.Message);
        Assert.Equal([FixFindingKind.Problem, FixFindingKind.Next], result.Findings!.Select(x => x.Kind));
        Assert.StartsWith("Still wrong\n  • No sound device.\nWhat to do next\n  • Restart Windows.\n", result.Detail);
    }

    [Fact]
    public async Task TwoVerificationsInARowEachKeepWhatTheyFound()
    {
        var item = Item(Repair("light"), Check("first", FixPhase.Verify), Check("second", FixPhase.Verify));
        var (result, _, _) = await Run(item, x => { x.Codes["first"] = 1; x.Prints["first"] = "::problem:: The first thing.\n"; });
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Equal("The first thing.", Assert.Single(result.Findings!).Text);
    }

    [Fact]
    public async Task AVerificationThatCouldNotTellNeverCountsAsProof()
    {
        var (result, _, _) = await Run(Item(Check("look"), Repair("light", "look"), Check("again", FixPhase.Verify)), x => { x.Codes["look"] = 1; x.Prints["look"] = "::problem:: Broken.\n"; x.Codes["again"] = 2; });
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
    }

    [Fact]
    public async Task AnOptionalStepThatDidNotWorkIsForgivenWhenTheVerificationPasses()
    {
        var item = Item(Repair("light", optional: true), Check("again", FixPhase.Verify));
        Assert.Equal(ActionOutcome.Completed, (await Run(item, x => x.Codes["light"] = 5)).Result.Outcome);
        Assert.Equal(ActionOutcome.Unverified, (await Run(Item(Repair("light", optional: true)), x => x.Codes["light"] = 5)).Result.Outcome);
    }

    [Fact]
    public async Task ADiagnosisSaysWhatItFoundOrThatNothingIsWrong()
    {
        Assert.Equal("Item found nothing wrong", (await Run(Item(Check("look")), _ => { })).Result.Message);
        var (result, _, _) = await Run(Item(Check("look")), x => { x.Codes["look"] = 1; x.Prints["look"] = "::problem:: One.\n"; });
        Assert.Equal("Item found one thing to look at", result.Message);
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
    }

    [Fact]
    public async Task SomethingThatMayBeOnPurposeIsSaidButIsNotAWarning()
    {
        var (result, _, _) = await Run(Item(Check("look")), x => x.Prints["look"] = "::maybe:: The speakers are muted.\n");
        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Contains("Worth a look\n  • The speakers are muted.", result.Detail);
    }

    [Fact]
    public async Task ARepairThatFailsStopsTheFixWhateverTheChecksSaid()
    {
        var (result, executor, _) = await Run(Ladder(), x => { x.Codes["look"] = 1; x.Codes["light"] = 5; });
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Equal(["look", "light"], executor.Ran);
    }

    [Theory]
    [InlineData("::problem[enable,bluetooth]:: It is off.\n", FixFindingKind.Problem, "It is off.", 2)]
    [InlineData("::good:: Fine\r\n", FixFindingKind.Good, "Fine", 0)]
    public void MarkersAreRead(string line, FixFindingKind kind, string text, int options)
    {
        var finding = FixReport.Parse(line);
        Assert.NotNull(finding);
        Assert.Equal((kind, text, options), (finding.Kind, finding.Text, finding.Options?.Length ?? 0));
    }

    [Theory]
    [InlineData("It was reset 1 time(s) in 14 days, last on 2026-12-23.", "It was reset 1 time in 14 days, last on 2026-12-23.")]
    [InlineData("It crashed 12 time(s).", "It crashed 12 times.")]
    [InlineData("1 document(s) are stuck.", "1 document is stuck.")]
    [InlineData("3 network folder connection(s) are open.", "3 network folder connections are open.")]
    [InlineData("Close the program(s) first.", "Close the program(s) first.")]
    public void ACountSaysOneThingOrSeveral(string said, string expected) => Assert.Equal(expected, FixReport.Parse("::problem:: " + said)!.Text);

    [Theory]
    [InlineData("fe80::1 answers")]
    [InlineData("::1 is this PC")]
    [InlineData("::problem without an end")]
    [InlineData("::other:: text")]
    public void OrdinaryOutputIsNeverTakenForAFinding(string line) => Assert.Null(FixReport.Parse(line));

    // ---- The guard ----

    [Fact]
    public void ACheckOrVerificationThatChangesAnythingIsRefused()
    {
        static FixStep Script(FixPhase phase, string text) => new() { Title = "t", Id = "t", Phase = phase, File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", text] };
        foreach (var phase in new[] { FixPhase.Check, FixPhase.Verify })
        {
            Assert.Empty(FixGuard.Validate([Item(Script(phase, "Microsoft.PowerShell.Management\\Get-Service -Name bits # a dash-word in a comment, and Windows' own words"))]));
            Assert.NotEmpty(FixGuard.Validate([Item(Script(phase, "Microsoft.PowerShell.Management\\Restart-Service -Name bits"))]));
            Assert.NotEmpty(FixGuard.Validate([Item(Script(phase, "\"text $(Microsoft.PowerShell.Management\\Stop-Service -Name bits)\""))]));
            Assert.NotEmpty(FixGuard.Validate([Item(Script(phase, "Storage\\Repair-Volume -DriveLetter C -SpotFix"))]));
            Assert.Empty(FixGuard.Validate([Item(Script(phase, "Storage\\Repair-Volume -DriveLetter C -Scan"))]));
            Assert.NotEmpty(FixGuard.Validate([Item(new FixStep { Title = "t", Phase = phase, File = "ipconfig.exe", Args = ["/flushdns"] })]));
            Assert.NotEmpty(FixGuard.Validate([Item(new FixStep { Title = "t", Phase = phase, Kind = FixStepKind.StopService, Service = "bits" })]));
        }
    }

    [Fact]
    public void ACmdletNamedInQuotesIsHeldToTheSameRules()
    {
        static List<string> Script(string text, FixPhase phase = FixPhase.Check) => FixGuard.Validate([Item(new FixStep { Title = "t", Phase = phase, File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", text] })]);
        Assert.Empty(Script("[PowerShell]::Create().AddCommand('CimCmdlets\\Get-CimInstance')"));
        Assert.NotEmpty(Script("[PowerShell]::Create().AddCommand('Microsoft.PowerShell.Management\\Stop-Service')"));
        Assert.NotEmpty(Script("[PowerShell]::Create().AddCommand('Evil\\Get-Thing')", FixPhase.Repair));
        Assert.NotEmpty(Script("[PowerShell]::Create().AddCommand($name)", FixPhase.Repair));
        Assert.NotEmpty(Script("[PowerShell]::Create().AddScript('anything')", FixPhase.Repair));
    }

    [Fact]
    public async Task WhatWasOnlyWorthALookBeforeIsGoneAfterTheRepairButWhatHappenedStaysSaid()
    {
        var (result, _, _) = await Run(Item(Check("look"), Repair("light"), Check("again", FixPhase.Verify)), x => x.Prints["look"] = "::maybe:: Power saving is on.");
        Assert.Null(result.Findings);
        (result, _, _) = await Run(Item(Check("look"), Repair("light"), Check("again", FixPhase.Verify)), x => x.Prints["look"] = "::past:: It crashed twice last week.");
        Assert.Equal("It crashed twice last week.", Assert.Single(result.Findings!).Text);
    }

    [Fact]
    public void AStepMayOnlyWaitForAnEarlierCheckOrAnOption()
    {
        Assert.Empty(FixGuard.Validate([Ladder()]));
        Assert.NotEmpty(FixGuard.Validate([Item(Repair("light", "look"), Check("look"))]));
        Assert.NotEmpty(FixGuard.Validate([Item(Repair("other"), Repair("light", "other"))]));
        Assert.NotEmpty(FixGuard.Validate([Item(Check("look"), Repair("light", "@missing"))]));
    }

    [Fact]
    public void AServiceStoppedUnderAConditionMustBeStartedUnderTheSameOne()
    {
        FixStep Stop(string waits) => new() { Title = "stop", Kind = FixStepKind.StopService, Service = "bits", If = waits };
        FixStep Start(string waits) => new() { Title = "start", Kind = FixStepKind.StartService, Service = "bits", Always = true, If = waits };
        Assert.Empty(FixGuard.Validate([Item(Check("look"), Stop("look"), Start("look"))]));
        Assert.Empty(FixGuard.Validate([Item(Check("look"), Stop("look"), Start(""))]));
        Assert.NotEmpty(FixGuard.Validate([Item(Check("look"), Check("other"), Stop("look"), Start("other"))]));
    }

    [Fact]
    public void OnlyTheCommandsOfAScriptAreLookedAtButNoneIsMissed()
    {
        var code = FixScripts.Code("# Don't Stop-This\n'It''s Set-That' ; \"Wi-Fi $(A\\Get-One 'x') and `\"Do-Not`\"\" <# Remove-All #> B\\Get-Two");
        Assert.Contains("A\\Get-One", code);
        Assert.Contains("B\\Get-Two", code);
        foreach (var text in new[] { "Stop-This", "Set-That", "Wi-Fi", "Do-Not", "Remove-All" }) Assert.DoesNotContain(text, code);
    }

    private sealed class Recording : IFixStepExecutor
    {
        public readonly List<(string Step, DateTimeOffset? Since)> Seen = [];
        public Task<int> ExecuteAsync(FixStepContext context, IProgress<CommandOutput> progress, CancellationToken cancellationToken) { lock (Seen) Seen.Add((context.Step.Title, context.Since)); return Task.FromResult(0); }
    }

    [Fact]
    public async Task AVerificationOnlyCountsWhatHappenedSinceTheFixStarted()
    {
        var before = DateTimeOffset.Now;
        var recording = new Recording();
        await new FixRunner(recording).RunAsync(Item(Check("look"), Repair("light"), Check("again", FixPhase.Verify)), [], new Collector(), CancellationToken.None);
        Assert.Equal(["look", "light", "again"], recording.Seen.Select(x => x.Step));
        Assert.Null(recording.Seen[0].Since);
        Assert.InRange(recording.Seen[2].Since!.Value, before, DateTimeOffset.Now);
    }

    /// <summary>
    /// A person who runs a fix sees something wrong, even when no check can: a frozen Start menu leaves no trace. So a fix does its light repair
    /// whenever it is run. The few that must not are named here, each with the reason.
    /// </summary>
    [Theory, MemberData(nameof(Fixes))]
    public async Task AFixThatIsRunDoesItsLightRepairEvenWhenTheCheckFindsNothing(string id)
    {
        string[] onlyWhatIsWrong =
        [
            "clear-proxy", "repair-tcp-settings", // A setting that is right stays as it is.
            "repair-builtin-apps", // Says to tick the app that will not open.
            "fix-sleep", "diagnose-audio", // Change only what the person ticks.
        ];
        var item = FixCatalog.Load().Single(x => x.Id == id);
        if (item.Steps.All(x => x.Phase != FixPhase.Repair) || onlyWhatIsWrong.Contains(id)) return;
        var executor = new ScriptedExecutor();
        var result = await new FixRunner(executor).RunAsync(item, FixPlan.DefaultOptions(item), new Collector(), CancellationToken.None);
        Assert.Contains(item.Steps, x => x.Phase == FixPhase.Repair && executor.Ran.Contains(x.Title));
        Assert.True(result.Outcome is ActionOutcome.Completed or ActionOutcome.RestartRequired, result.Message);
    }

    /// <summary>Whatever fails and whenever it is stopped, a service that was stopped is started again.</summary>
    [Theory, MemberData(nameof(Fixes))]
    public async Task NoFixLeavesAServiceStoppedWhateverItsChecksFind(string id)
    {
        var item = FixCatalog.Load().Single(x => x.Id == id);
        var everything = item.Options.Select(x => x.Id).ToArray();
        foreach (var options in new[] { [], FixPlan.DefaultOptions(item), everything })
            foreach (var found in new[] { 0, 1, 2 })
                foreach (var broken in item.Steps.Where(x => x.Phase == FixPhase.Repair && !x.Always).Select(x => (string?)x.Title).Append(null))
                {
                    var executor = new ScriptedExecutor();
                    foreach (var check in item.Steps.Where(x => x.Phase != FixPhase.Repair)) executor.Codes[check.Title] = found;
                    if (broken is not null) executor.Codes[broken] = 99;
                    await new FixRunner(executor).RunAsync(item, options, new Collector(), CancellationToken.None);
                    var stopped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var title in executor.Ran)
                        foreach (var step in item.Steps.Where(x => x.Title == title))
                            if (step.Kind == FixStepKind.StopService) stopped.Add(step.Service); else if (step.Kind == FixStepKind.StartService) stopped.Remove(step.Service);
                    Assert.True(stopped.Count == 0, $"{id} leaves {string.Join(", ", stopped)} stopped (checks {found}, broken {broken ?? "none"}).");
                }
    }

    /// <summary>The guard sees cmdlets; programs a check starts are few, so each is named here with the questions it may be asked.</summary>
    [Fact]
    public void ProgramsStartedByAChecksScriptOnlyAnswerQuestions()
    {
        string[] allowed = ["winmgmt.exe\" /verifyrepository", "$power /requests", "$power /waketimers", "$power /availablesleepstates", "$power /devicequery", "netsh.exe wlan show interfaces", "$winget --version", "$winget source list", "\\powercfg.exe\" /devicequery"];
        foreach (var step in FixCatalog.Load().SelectMany(x => x.Steps).Where(x => x.Phase != FixPhase.Repair && x.Script.Length > 0))
            foreach (System.Text.RegularExpressions.Match call in System.Text.RegularExpressions.Regex.Matches(step.Args[^1], @"&\s+(?:""[^""]*\.exe""|\$(?:power|winget|exe|program)\b|[\w.]+\.exe)[^\n|)]*"))
                Assert.True(allowed.Any(x => call.Value.Contains(x, StringComparison.OrdinalIgnoreCase)), $"{step.Script}: {call.Value}");
    }

    [Fact]
    public async Task ACheckReadsLogsFromTheMomentItWasGiven()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = FixScripts.Raw("lib/say") + "\nsay ('days ' + [int]([DateTime]::Now - (since 7)).TotalDays); say (period 7); say (verifying)";
        FixStep step = new() { Title = "t", Id = "t", Phase = FixPhase.Verify, File = "powershell.exe", Args = ["-NoProfile", "-NonInteractive", "-Command", script], Encoding = FixEncoding.Utf8 };
        async Task<string> Text(DateTimeOffset? since) { var output = new Collector(); Assert.Equal(0, await new FixStepExecutor().ExecuteAsync(new(Item(step), [], 0, step, since), output, CancellationToken.None)); return output.Text; }
        var whole = Text(null); var recent = Text(DateTimeOffset.Now.AddDays(-2)); var old = Text(DateTimeOffset.Now.AddDays(-30));
        Assert.Equal("days 7\nin the last 7 days\nTrue\n", await whole);
        Assert.Equal("days 2\nsince the last repair\nTrue\n", await recent);
        Assert.Equal("days 7\nin the last 7 days\nTrue\n", await old);
    }

    private sealed class Hanging : IFixStepExecutor
    {
        public async Task<int> ExecuteAsync(FixStepContext context, IProgress<CommandOutput> progress, CancellationToken cancellationToken) { await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
    }

    // ---- The shipped catalog ----

    public static TheoryData<string> Fixes => new(FixCatalog.Load().Select(x => x.Id));

    [Theory, MemberData(nameof(Fixes))]
    public void EveryScriptIsUsedShortEnoughToRunAndSaysWhatItDoes(string id)
    {
        foreach (var step in FixCatalog.Load().Single(x => x.Id == id).Steps.Where(x => x.Script.Length > 0))
        {
            // Windows starts no program with more than 32,767 characters of arguments, and quotes in them are doubled up.
            Assert.True(step.Args[^1].Length + step.Args[^1].Count(x => x == '"') < 30_000, $"{step.Script} is too long: {step.Args[^1].Length}");
            Assert.StartsWith("# ", step.Args[^1]);
        }
    }

    [Fact]
    public void NoScriptIsLeftOver()
    {
        var used = FixCatalog.Load().SelectMany(x => x.Steps).Select(x => x.Script).ToHashSet(StringComparer.Ordinal);
        var libraries = FixScripts.Names.SelectMany(x => FixScripts.Raw(x).Split('\n').Where(l => l.StartsWith("#use ", StringComparison.Ordinal)).SelectMany(l => l[5..].Split(',', StringSplitOptions.TrimEntries))).ToHashSet(StringComparer.Ordinal);
        Assert.Equal([], FixScripts.Names.Where(x => x.StartsWith("lib/", StringComparison.Ordinal) ? !libraries.Contains(x[4..]) : !used.Contains(x)).ToArray());
    }

    /// <summary>The point of the rebuild: every fix finds out what is wrong first, and every one that changes something proves that it worked.</summary>
    [Theory, MemberData(nameof(Fixes))]
    public void EveryFixChecksFirstAndProvesItsRepair(string id)
    {
        var item = FixCatalog.Load().Single(x => x.Id == id);
        Assert.Contains(item.Steps, x => x.Phase == FixPhase.Check);
        var repairs = item.Steps.Any(x => x.Phase == FixPhase.Repair);
        if (repairs) Assert.Contains(item.Steps, x => x.Phase == FixPhase.Verify);
        Assert.NotEmpty(item.Keywords);
        // A finding can only tick an option the fix has.
        foreach (var step in item.Steps.Where(x => x.Script.Length > 0))
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(FixScripts.Raw(step.Script), @"(?m)^[^#\n]*\b(?:problem|maybe)\b[^\n]*'\s*\)?\s+'([a-z0-9,\-]+)'"))
                Assert.All(match.Groups[1].Value.Split(','), x => Assert.Contains(item.Options, o => o.Id == x));
    }
}
