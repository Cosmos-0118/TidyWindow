using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class FixStagesTests
{
    private static FixItem Fix(string id) => FixCatalog.Load().Single(x => x.Id == id);
    private static IReadOnlyList<FixStageView> Stages(string id, params string[] options) => FixStageView.Build(Fix(id), options);
    private static IEnumerable<string[]> Choices(FixItem item) => [[], [.. FixPlan.DefaultOptions(item)], [.. item.Options.Select(x => x.Id)]];

    [Fact]
    public void EveryFixIsToldAsAFewStagesThatLoseNoStep()
    {
        foreach (var item in FixCatalog.Load())
            foreach (var options in Choices(item))
            {
                var stages = FixStageView.Build(item, options);
                var plan = FixPlan.Build(item, options);
                Assert.Equal(plan.Select(x => x.Key), stages.SelectMany(x => x.Steps).Select(x => x.Key));
                Assert.InRange(stages.Count, plan.Count == 0 ? 0 : 1, 8);
                Assert.All(stages, x => { Assert.NotEmpty(x.Title); Assert.NotEmpty(x.Say); Assert.True(FixIconPaths.All.ContainsKey(x.Icon), x.Icon); Assert.True(FixIconPaths.All.ContainsKey(x.IconFill), x.IconFill); });
                var lines = stages.SelectMany(x => x.Lines).ToList();
                Assert.Equal(Enumerable.Range(0, lines.Count), lines.Select(x => x.Index));
                Assert.Equal(plan.Count, lines.Sum(x => x.StepCount));
                Assert.All(lines, x => { Assert.NotEmpty(x.Title); Assert.NotEmpty(x.About); Assert.NotEmpty(x.Code); Assert.True(FixIconPaths.All.ContainsKey(x.Icon), x.Icon); });
            }
    }

    [Fact]
    public void WindowsUpdateReadsAsLookRepairCheckAndOnlyThenAStrongerRepair()
    {
        var stages = Stages("reset-windows-update");
        Assert.Equal([FixStageKind.Look, FixStageKind.Repair, FixStageKind.Check, FixStageKind.Stronger, FixStageKind.CheckAgain], stages.Select(x => x.Kind));
        Assert.Equal(Visibility.Visible, stages[3].ForkVisibility);
        Assert.Single(stages, x => x.ForkVisibility == Visibility.Visible);
        // Ten steps, four of them stopping and four starting services, are four lines.
        Assert.Equal(["Stop 4 services", "Set aside the update database", "Set aside the update signature store", "Start 4 services"], stages[3].Lines.Select(x => x.Title));
        Assert.Equal(4, stages[3].Lines[0].Names.Count);
        Assert.Contains("ends here", stages[2].Say);
    }

    [Fact]
    public void AStrongerRepairIsNotAQuestionWhenAnOptionAsksForIt()
    {
        var asked = Stages("restart-audio", "devices").Single(x => x.Kind == FixStageKind.Stronger);
        Assert.False(asked.Conditional);
        Assert.Equal(Visibility.Collapsed, asked.ForkVisibility);
        Assert.True(Stages("restart-audio").Single(x => x.Kind == FixStageKind.Stronger).Conditional);
    }

    [Fact]
    public void ACleanupAfterTheRepairIsNotCalledAStrongerRepair()
    {
        Assert.Equal(FixStageKind.Extra, Stages("repair-windows-files", "cleanup")[^1].Kind);
        Assert.Equal(FixStageKind.Prepare, Stages("find-missing-drives")[0].Kind);
        Assert.Equal("Create the restore point", Stages("create-restore-point").Single(x => x.Kind == FixStageKind.Repair).Title);
    }

    [Fact]
    public void OnlyAStageWithMoreThanOneStepOpens()
    {
        foreach (var stage in FixCatalog.Load().SelectMany(x => FixStageView.Build(x, [])))
        {
            stage.Open = true;
            Assert.Equal(stage.Steps.Count > 1, stage.Open);
        }
    }

    [Fact]
    public void TheWordsOnTheFirstPageStayShort()
    {
        Assert.All(FixCatalog.Load(), x =>
        {
            Assert.InRange(x.Lead.Length, 10, 72);
            Assert.EndsWith(".", x.Lead);
            Assert.InRange(x.Brief.Length, 10, 56);
            Assert.False(x.Brief.EndsWith('.'), x.Id);
            // A fix that only looks says that nothing is changed; any other says what is.
            if (x.IsDiagnosis) Assert.Empty(x.Changes); else Assert.NotEmpty(x.Changes);
            Assert.All(x.Changes.Concat(x.Keeps), p => Assert.False(p.Text.EndsWith('.'), p.Text));
            Assert.True(x.Changes.Length > 0 || x.Note.Length > 0, x.Id);
        });
    }

    [Fact]
    public void AScriptIsShownWithItsHelpersAndNothingIsLeftOut()
    {
        foreach (var step in FixCatalog.Load().SelectMany(x => x.Steps).Where(x => x.Script.Length > 0))
        {
            var parts = FixScripts.Parts(step.Script);
            Assert.NotEmpty(parts.About);
            Assert.NotEmpty(parts.Code);
            var opening = string.Join('\n', FixScripts.Raw(step.Script).Split('\n').TakeWhile(x => x.StartsWith('#')).Where(x => !x.StartsWith("#use ")));
            static IEnumerable<string> Lines(string text) => text.Split('\n').Where(x => x.Trim().Length > 0);
            Assert.Equal(Lines(FixScripts.Load(step.Script)), new[] { opening, parts.Helpers, parts.Code }.SelectMany(Lines));
        }
    }

    [Theory]
    [InlineData("if ($a -and $b) { say 'done' } # why", "if|$a|-and|$b|'done'|# why", "Keyword|Variable|Switch|Variable|Text|Comment")]
    [InlineData("Microsoft.PowerShell.Management\\Get-Service", "Microsoft.PowerShell.Management\\Get-Service", "Command")]
    public void CodeIsColouredByWhatItIs(string line, string texts, string kinds)
    {
        var parts = FixCode.Split(line);
        Assert.Equal(line, string.Concat(parts.Select(x => x.Text)));
        Assert.Equal(texts.Split('|'), parts.Where(x => x.Kind != FixCode.Part.Plain).Select(x => x.Text));
        Assert.Equal(kinds.Split('|'), parts.Where(x => x.Kind != FixCode.Part.Plain).Select(x => x.Kind.ToString()));
    }

    [Fact]
    public void ColouringNeverChangesACommand() =>
        Assert.All(FixCatalog.Load().SelectMany(x => x.Steps).SelectMany(x => FixPlan.Describe(x).Split('\n')).Distinct(), x => Assert.Equal(x, string.Concat(FixCode.Split(x).Select(p => p.Text))));

    // ---- Following a run ----

    private static async Task<IReadOnlyList<FixStageView>> After(string id, Action<ScriptedExecutor, FixItem> setup, params string[] options)
    {
        var item = Fix(id);
        var executor = new ScriptedExecutor();
        setup(executor, item);
        var output = new Collector();
        await new FixRunner(executor).RunAsync(item, options, output, CancellationToken.None);
        var progress = new FixProgress(FixPlan.Build(item, options).Count);
        progress.Read(output.Items, ended: true);
        var stages = FixStageView.Build(item, options);
        foreach (var stage in stages) stage.Follow(progress.States);
        return stages;
    }

    [Fact]
    public async Task ARepairThatHelpsLeavesTheStrongerOneNotNeeded()
    {
        var stages = await After("restart-bluetooth", (_, _) => { });
        Assert.Equal([FixStageState.Done, FixStageState.Done, FixStageState.Done, FixStageState.NotNeeded, FixStageState.NotNeeded], stages.Select(x => x.State));
    }

    [Fact]
    public async Task AProblemThatStaysIsSaidAndTheStrongerRepairRuns()
    {
        var stages = await After("restart-bluetooth", (x, item) => { foreach (var step in item.Steps.Where(s => s.Phase != FixPhase.Repair)) x.Codes[step.Title] = 1; });
        Assert.Equal([FixStageState.Found, FixStageState.Done, FixStageState.Found, FixStageState.Done, FixStageState.Found], stages.Select(x => x.State));
        Assert.Equal("Problem found", stages[0].StateText);
        Assert.Equal("Still a problem", stages[^1].StateText);
    }

    [Fact]
    public async Task AStepThatFailsMarksItsStageAndTheRestWasNotRun()
    {
        var stages = await After("reset-windows-update", (x, item) => x.Codes[item.Steps.First(s => s.Kind == FixStepKind.StopService).Title] = 99);
        Assert.Equal(FixStageState.Failed, stages[1].State);
        Assert.Equal(FixStageState.NotRun, stages[2].State);
    }

    [Fact]
    public void WhileItRunsTheStageSaysWhichStepItIsOn()
    {
        var item = Fix("reset-windows-update");
        var count = FixPlan.Build(item, []).Count;
        var progress = new FixProgress(count);
        var stages = FixStageView.Build(item, []);
        void Read(string text, CommandOutputKind kind = CommandOutputKind.Progress) { progress.Read([new(text, kind)], ended: false); foreach (var stage in stages) stage.Follow(progress.States); }

        Assert.All(stages, x => Assert.Equal(FixStageState.Waiting, x.State));
        Read($"Step 1 of {count}: a\n");
        Assert.Equal((FixStageState.Running, "Find why updates are failing"), (stages[0].State, stages[0].Current));
        // The oldest lines of a long output are dropped; what was seen before stays known.
        Read($"Step 3 of {count}: c\n");
        Assert.Equal(FixStageState.Running, stages[1].State);
        Assert.Equal(FixStageState.Waiting, stages[2].State);
        // What a script prints is never taken for the runner's own word.
        Read($"Step 20 of {count}: x\n", CommandOutputKind.Output);
        Assert.Equal(FixStageState.Running, stages[1].State);
    }
}
