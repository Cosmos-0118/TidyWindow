using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>What a colour in the fix popup says. The window layer turns it into a colour of the theme.</summary>
public enum FixTone { Quiet, Look, Repair, Good, Strong, Bad }

/// <summary>The part a stage plays in a fix: it looks, repairs, looks again, and goes further only when that did not help.</summary>
public enum FixStageKind { Prepare, Look, LookFurther, Repair, NextRepair, Extra, Check, Stronger, LastRepair, CheckAgain }

/// <summary>Where a stage of a running or finished fix stands.</summary>
public enum FixStageState { Waiting, Running, Done, NotNeeded, Found, Warned, Failed, NotRun }

/// <summary>One line of a stage: a step, or neighbouring steps that do the same thing to several services, said once.</summary>
public sealed class FixLineView
{
    private readonly FixItem item;
    private readonly IReadOnlyList<FixStep> steps;
    private IReadOnlyList<FixCodeLine>? code;
    private IReadOnlyList<string>? names;

    public FixLineView(FixItem item, FixStageView stage, IReadOnlyList<FixStep> steps)
    {
        this.item = item;
        this.steps = steps;
        Stage = stage;
    }

    public FixStageView Stage { get; }
    /// <summary>Its place among all lines of the fix, from 0.</summary>
    public int Index { get; internal set; }
    public int StepCount => steps.Count;
    private FixStep First => steps[0];

    public string Title => steps.Count == 1 ? First.DisplayTitle(item) : First.Kind switch
    {
        FixStepKind.StopService => L.Plural("fixes.stop_services", steps.Count, ("count", steps.Count)),
        FixStepKind.EnableService => L.Plural("fixes.enable_services", steps.Count, ("count", steps.Count)),
        _ => L.Plural("fixes.start_services", steps.Count, ("count", steps.Count))
    };

    /// <summary>The services a line speaks for, as Windows names them. Empty for a single step, whose title names what it touches.</summary>
    public IReadOnlyList<string> Names => names ??= steps.Count == 1 ? [] : steps.Select(x => Short(ServiceNames.Display(x.Service, x.DisplayTitle(item)))).ToList();
    // The line above already says they are services, and the longest names only fit without saying it again.
    private static string Short(string name) => name.EndsWith(" Service", StringComparison.Ordinal) ? name[..^8] : name;
    // Two columns, filled row by row, so each name stands on its own without anything between them.
    public string NamesLeft => string.Join('\n', Names.Where((_, i) => i % 2 == 0));
    public string NamesRight => string.Join('\n', Names.Where((_, i) => i % 2 == 1));
    public Visibility NamesVisibility => steps.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    public string Icon => First.Kind switch
    {
        FixStepKind.StopService or FixStepKind.StopExplorer => "StepStop",
        FixStepKind.StartService or FixStepKind.StartExplorer => "StepStart",
        FixStepKind.RestartExplorer => "Restart",
        FixStepKind.EnableService => "StepPower",
        FixStepKind.DeleteFiles or FixStepKind.DeleteRegistry => "StepTrash",
        FixStepKind.RenameFolder => "StepArchive",
        _ => First.Phase == FixPhase.Repair ? "StepDot" : "StepLook"
    };
    /// <summary>The soft shape under the icon's line. Icons that are only lines have none.</summary>
    public string IconFill => Icon is "StepStop" or "StepStart" or "StepDot" or "StepLook" ? Icon : "";
    public FixTone Tone => First.Kind switch
    {
        FixStepKind.StopService or FixStepKind.StopExplorer or FixStepKind.DeleteFiles or FixStepKind.DeleteRegistry => FixTone.Bad,
        FixStepKind.StartService or FixStepKind.StartExplorer or FixStepKind.EnableService => FixTone.Good,
        FixStepKind.RenameFolder => FixTone.Strong,
        _ => Stage.Tone
    };
    public FixTone StageTone => Stage.Tone;

    /// <summary>What it does in a sentence: a script says so in its opening comment.</summary>
    public string About => First.Script.Length > 0 && FixScripts.Parts(First.Script).About is { Length: > 0 } about ? FixText.FirstSentence(about)
        : First.Kind == FixStepKind.Run ? L.Get("fixes.runs_this_command") : L.Get("fixes.done_without_a_script");

    /// <summary>What runs, line by line. A script comes first and the helpers it is started with follow, although they run before it.</summary>
    public IReadOnlyList<FixCodeLine> Code => code ??= BuildCode();

    private List<FixCodeLine> BuildCode()
    {
        var lines = new List<string>();
        if (First.Script.Length > 0)
        {
            var parts = FixScripts.Parts(First.Script);
            lines.AddRange(parts.Code.Split('\n'));
            if (parts.Helpers.Length > 0) { lines.Add(""); lines.Add("# " + L.Get("fixes.shared_helpers")); lines.AddRange(parts.Helpers.Split('\n')); }
        }
        else foreach (var step in steps) lines.AddRange(FixPlan.Describe(step).Split('\n'));
        return lines.Select((x, i) => new FixCodeLine(i + 1, x.TrimEnd('\r'))).ToList();
    }

    /// <summary>The exact command, for the clipboard.</summary>
    public string CopyText => string.Join(Environment.NewLine, steps.Select(FixPlan.Describe));
    public override string ToString() => Title;
}

/// <summary>One line of a command, with its number.</summary>
public sealed record FixCodeLine(int Number, string Text);

/// <summary>A stage of a fix: the steps in a row that look, repair or look again, under one plain name.</summary>
public sealed class FixStageView : ObservableState
{
    private readonly FixItem item;
    private readonly bool conditional;
    private bool open;
    private bool last;
    private bool endsHere;
    private bool fork;
    private FixStageState state;
    private string current = "";

    internal FixStageView(FixItem item, FixStageKind kind, int first, IReadOnlyList<FixStep> steps, bool conditional)
    {
        this.item = item;
        this.conditional = conditional;
        Kind = kind;
        FirstStep = first;
        Steps = steps;
        Lines = Merge(steps);
    }

    public FixStageKind Kind { get; }
    /// <summary>The position of its first step in the fix, from 0.</summary>
    public int FirstStep { get; }
    public IReadOnlyList<FixStep> Steps { get; }
    public IReadOnlyList<FixLineView> Lines { get; }
    /// <summary>It only runs when a check before it says so.</summary>
    public bool Conditional => conditional;

    private List<FixLineView> Merge(IReadOnlyList<FixStep> steps)
    {
        var lines = new List<FixLineView>();
        for (var i = 0; i < steps.Count;)
        {
            var end = i + 1;
            if (steps[i].Kind is FixStepKind.StopService or FixStepKind.StartService or FixStepKind.EnableService)
                while (end < steps.Count && steps[end].Kind == steps[i].Kind) end++;
            lines.Add(new(item, this, steps.Skip(i).Take(end - i).ToList()));
            i = end;
        }
        return lines;
    }

    public string Title => Kind switch
    {
        FixStageKind.Prepare => L.Get("fixes.stage_prepare"),
        FixStageKind.Look => item.IsDiagnosis ? L.Get("fixes.stage_look_only") : L.Get("fixes.stage_look"),
        FixStageKind.LookFurther => L.Get("fixes.stage_look_further"),
        FixStageKind.Repair => item.Work.Length > 0 ? item.DisplayWork() : L.Get("fixes.stage_repair"),
        FixStageKind.NextRepair => L.Get("fixes.stage_next_repair"),
        FixStageKind.Extra => L.Get("fixes.stage_extra"),
        FixStageKind.Check => L.Get("fixes.stage_check"),
        FixStageKind.Stronger => L.Get("fixes.stage_stronger"),
        FixStageKind.LastRepair => L.Get("fixes.stage_last_repair"),
        _ => L.Get("fixes.stage_check_again")
    };

    public string Say => Kind switch
    {
        FixStageKind.Prepare => L.Get("fixes.stage_prepare_note"),
        FixStageKind.Look => item.IsDiagnosis ? L.Get("fixes.stage_look_only_note") : L.Get("fixes.stage_look_note"),
        FixStageKind.LookFurther => L.Get("fixes.stage_look_further_note"),
        FixStageKind.Repair when conditional => L.Get("fixes.stage_repair_if_note"),
        FixStageKind.Repair => item.Work.Length > 0 ? L.Get("fixes.stage_work_note") : L.Get("fixes.stage_repair_note"),
        FixStageKind.NextRepair => L.Get("fixes.stage_repair_if_note"),
        FixStageKind.Extra => L.Get("fixes.stage_extra_note"),
        FixStageKind.Check => endsHere ? L.Get("fixes.stage_check_ends_note") : L.Get("fixes.stage_check_note"),
        FixStageKind.Stronger or FixStageKind.LastRepair => conditional ? L.Get("fixes.stage_stronger_note") : L.Get("fixes.stage_extra_note"),
        _ => L.Get("fixes.stage_check_again_note")
    };

    public string Icon => Kind switch
    {
        FixStageKind.Prepare => "StepArchive",
        FixStageKind.Look or FixStageKind.LookFurther => "Magnifier",
        FixStageKind.Check => "BadgeCheck",
        FixStageKind.CheckAgain => "ShieldCheck",
        FixStageKind.Stronger or FixStageKind.LastRepair => "Bolt",
        _ => "Wrench"
    };
    /// <summary>The soft shape under the icon's line.</summary>
    public string IconFill => Icon switch { "Magnifier" => "MagnifierFill", "BadgeCheck" => "BadgeFill", "ShieldCheck" => "Shield", _ => Icon };

    public FixTone Tone => Kind switch
    {
        FixStageKind.Look or FixStageKind.LookFurther => FixTone.Look,
        FixStageKind.Check or FixStageKind.CheckAgain => FixTone.Good,
        FixStageKind.Stronger or FixStageKind.LastRepair => FixTone.Strong,
        _ => FixTone.Repair
    };

    // A stage of one step has nothing more to show than its name already says.
    public bool CanOpen => Steps.Count > 1;
    public bool Open { get => open; set { if (Set(ref open, value && CanOpen)) { Changed(nameof(LinesVisibility)); Changed(nameof(ChevronGlyph)); } } }
    public Visibility OpenVisibility => CanOpen ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LinesVisibility => open ? Visibility.Visible : Visibility.Collapsed;
    public string ChevronGlyph => open ? "\uE70D" : "\uE76C";
    public string OpenName => $"{Title}. {Say}";
    /// <summary>From here on it only goes on when the problem is still there.</summary>
    public Visibility ForkVisibility => fork ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RailVisibility => last ? Visibility.Collapsed : Visibility.Visible;

    // ---- While it runs, and after ----

    public FixStageState State => state;
    public FixTone StateTone => state switch { FixStageState.Done => FixTone.Good, FixStageState.Running => Tone, FixStageState.Found or FixStageState.Warned => FixTone.Strong, FixStageState.Failed => FixTone.Bad, _ => FixTone.Quiet };
    public FixTone RunTone => state is FixStageState.Waiting or FixStageState.NotNeeded or FixStageState.NotRun ? FixTone.Quiet : Tone;
    public string StateText => state switch
    {
        FixStageState.Running or FixStageState.Waiting => "",
        FixStageState.Done => L.Get("fixes.state_done"),
        FixStageState.NotNeeded => L.Get("fixes.state_not_needed"),
        FixStageState.Found => Kind is FixStageKind.Check or FixStageKind.CheckAgain ? L.Get("fixes.state_still_wrong") : L.Get("fixes.state_found"),
        FixStageState.Warned => L.Get("fixes.state_warned"),
        FixStageState.Failed => L.Get("fixes.state_failed"),
        _ => L.Get("fixes.state_not_run")
    };
    public bool IsRunning => state == FixStageState.Running;
    public Visibility RunningVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;
    public string Current => current;
    public Visibility CurrentVisibility => IsRunning && current.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RunName => state switch { FixStageState.Running => $"{Title}: {current}", FixStageState.Waiting => Title, _ => $"{Title}: {StateText}" };

    internal void Follow(IReadOnlyList<FixStepState> all)
    {
        var mine = Enumerable.Range(FirstStep, Steps.Count).Where(i => i < all.Count).Select(i => all[i]).ToList();
        var at = mine.FindIndex(x => x == FixStepState.Running);
        // Between two steps of a stage the stage is still running, on the step that comes next.
        if (at < 0 && mine.Any(x => x != FixStepState.Waiting)) at = mine.IndexOf(FixStepState.Waiting);
        var next = at >= 0 ? FixStageState.Running
            : mine.All(x => x == FixStepState.Waiting) ? FixStageState.Waiting
            : mine.Contains(FixStepState.Failed) ? FixStageState.Failed
            : mine.All(x => x == FixStepState.NotNeeded) ? FixStageState.NotNeeded
            : mine.All(x => x is FixStepState.NotRun or FixStepState.NotNeeded) ? FixStageState.NotRun
            : mine.Contains(FixStepState.Found) ? FixStageState.Found
            : mine.Contains(FixStepState.Warned) ? FixStageState.Warned
            : FixStageState.Done;
        var name = at >= 0 ? Steps[at].DisplayTitle(item) : "";
        if (state == next && current == name) return;
        state = next;
        current = name;
        foreach (var property in new[] { nameof(State), nameof(StateTone), nameof(RunTone), nameof(StateText), nameof(IsRunning), nameof(RunningVisibility), nameof(Current), nameof(CurrentVisibility), nameof(RunName) }) Changed(property);
    }

    /// <summary>The theme changed: the colours are worked out from the tones again.</summary>
    public void Repaint() { Changed(nameof(Tone)); Changed(nameof(StateTone)); Changed(nameof(RunTone)); }

    // ---- Building ----

    /// <summary>The stages of a fix with these options on. Every name follows from the catalog: what a step's phase is, and what it waits for.</summary>
    public static IReadOnlyList<FixStageView> Build(FixItem item, IReadOnlyCollection<string> options)
    {
        var plan = FixPlan.Build(item, options);
        var stages = new List<FixStageView>();
        // Checks from the first verification on: a repair that waits for one of these only comes when the first repair did not help.
        var late = new HashSet<string>(StringComparer.Ordinal);
        int repairs = 0, stronger = 0;
        bool looked = false, verified = false;
        for (var i = 0; i < plan.Count;)
        {
            var end = i + 1;
            while (end < plan.Count && plan[end].Phase == plan[i].Phase) end++;
            var steps = plan.Skip(i).Take(end - i).ToList();
            var conditional = steps.All(x => FixGuard.Needs(x) is { Length: > 0 } needs && !needs.Any(n => n[0] == '@' && options.Contains(n[1..], StringComparer.OrdinalIgnoreCase)));
            var kind = plan[i].Phase switch
            {
                FixPhase.Check => looked || verified ? FixStageKind.LookFurther : FixStageKind.Look,
                FixPhase.Verify => verified ? FixStageKind.CheckAgain : FixStageKind.Check,
                _ when !verified && !looked && plan.Any(x => x.Phase == FixPhase.Check) => FixStageKind.Prepare,
                _ when !verified => repairs++ == 0 ? FixStageKind.Repair : FixStageKind.NextRepair,
                _ => steps.All(x => FixGuard.Needs(x).Any(late.Contains)) ? stronger++ == 0 ? FixStageKind.Stronger : FixStageKind.LastRepair : FixStageKind.Extra
            };
            looked |= plan[i].Phase == FixPhase.Check;
            verified |= plan[i].Phase == FixPhase.Verify;
            if (verified) foreach (var step in steps.Where(x => x.Phase != FixPhase.Repair)) late.Add(step.Key);
            stages.Add(new(item, kind, i, steps, conditional));
            i = end;
        }
        var forkAt = stages.FindIndex(x => x.Kind == FixStageKind.Stronger && x.conditional);
        if (forkAt > 0)
        {
            stages[forkAt].fork = true;
            if (stages.Skip(forkAt).All(x => x.conditional) && stages[forkAt - 1] is { Kind: FixStageKind.Check } check) check.endsHere = true;
        }
        if (stages.Count > 0) stages[^1].last = true;
        var index = 0;
        foreach (var line in stages.SelectMany(x => x.Lines)) line.Index = index++;
        return stages;
    }
}

/// <summary>Tells the parts of a line of PowerShell apart, so the commands can be read more easily. It colours; nothing depends on it.</summary>
public static partial class FixCode
{
    public enum Part { Plain, Comment, Text, Variable, Keyword, Command, Switch }

    [GeneratedRegex("""(?<Text>'(?:[^']|'')*'|"(?:[^"`]|`.)*")|(?<Comment>(?<![^\s;(){}])\#.*$)|(?<Variable>\$[\w:]+)|\b(?<Keyword>if|else|elseif|foreach|for|while|do|switch|try|catch|finally|return|function|param|break|continue|exit|throw|in)\b(?!-)|(?<Command>\b[A-Za-z][\w.]*\\[A-Z]\w+-\w+|\b[A-Z]\w+-[A-Z]\w+)|(?<Switch>(?<![\w)-])-[A-Za-z]{2,}\b)""", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static IReadOnlyList<(string Text, Part Kind)> Split(string line)
    {
        var parts = new List<(string, Part)>();
        var at = 0;
        foreach (Match match in Pattern().Matches(line))
        {
            if (match.Index > at) parts.Add((line[at..match.Index], Part.Plain));
            var kind = Enum.GetValues<Part>().First(x => x != Part.Plain && match.Groups[x.ToString()].Success);
            parts.Add((match.Value, kind));
            at = match.Index + match.Length;
        }
        if (at < line.Length || parts.Count == 0) parts.Add((line[at..], Part.Plain));
        return parts;
    }
}
