using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum FixesTab { ForYou, Windows, Network, Devices, Apps }

public sealed class FixOptionRow(FixItem item, FixOption option, Action changed) : ObservableState
{
    private bool on = option.Default;
    public string Id => option.Id;
    public string Label => option.DisplayLabel(item);
    public string Detail => option.DisplayDetail(item);
    public Visibility DetailVisibility => option.Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string AboutName => L.Format("fixes.about_option", ("label", Label));
    public bool IsOn { get => on; set { if (Set(ref on, value)) { Changed(nameof(OnVisibility)); changed(); } } }
    public Visibility OnVisibility => on ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>A hairline above every option but the first.</summary>
    public Thickness TopLine { get; init; }

    /// <summary>What the option does, without the advice on when to leave it off.</summary>
    public string DetailMain => Split().Main;
    /// <summary>The advice on when to leave it off, which is said apart so it is not read over.</summary>
    public string DetailTip => Split().Tip;
    public Visibility DetailTipVisibility => DetailTip.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private (string Main, string Tip) Split()
    {
        // The advice is found in the English text; a translation with as many sentences has it in the same place, any other is shown in one piece.
        var english = FixText.Sentences(option.Detail);
        var shown = FixText.Sentences(Detail);
        bool Advice(int i) => english[i].StartsWith("Leave ", StringComparison.Ordinal);
        if (english.Count != shown.Count || !Enumerable.Range(0, english.Count).Any(Advice) || Enumerable.Range(0, english.Count).All(Advice)) return (Detail, "");
        return (string.Join(' ', shown.Where((_, i) => !Advice(i))), string.Join(' ', shown.Where((_, i) => Advice(i))));
    }
}

/// <summary>Two short options side by side. An empty place at the end holds the button that ticks them all.</summary>
public sealed class FixOptionPair(FixOptionRow left, FixOptionRow? right, bool first)
{
    public FixOptionRow Left => left;
    public FixOptionRow? Right => right;
    public Visibility RightVisibility => right is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AllVisibility => right is null ? Visibility.Visible : Visibility.Collapsed;
    public Thickness TopLine => new(0, first ? 0 : 1, 0, 0);
}

/// <summary>One thing a fix changes or leaves alone.</summary>
public sealed class FixPointRow(FixItem item, FixPoint point, string list)
{
    public string Text => point.DisplayText(item, list);
    public string Detail => point.DisplayDetail(item, list);
    public Visibility DetailVisibility => point.Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>One finding of a finished fix, with the sign that says what kind it is.</summary>
public sealed class FixFindingRow(FixFinding finding, int number = 0)
{
    /// <summary>Its place in the list of things to try.</summary>
    public string NumberText => number.ToString("N0", L.Culture);
    public string Text => finding.Text;
    public Visibility ProblemVisibility => Is(FixFindingKind.Problem);
    public Visibility NextVisibility => Is(FixFindingKind.Next);
    public Visibility FixedVisibility => finding.Kind is FixFindingKind.Fixed or FixFindingKind.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OtherVisibility => Is(FixFindingKind.Maybe);
    private Visibility Is(FixFindingKind kind) => finding.Kind == kind ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class FixRow : ObservableState
{
    private QueueEntry? entry;
    private FixRunNote? note;
    private IReadOnlyList<FixStepView>? steps;
    private IReadOnlyList<FormattedOutputLine>? formatted;
    private QueueEntry? formattedFor;

    public FixRow(FixItem item)
    {
        Item = item;
        Options = item.Options.Select((x, i) => new FixOptionRow(item, x, OptionsChanged) { TopLine = new(0, i == 0 ? 0 : 1, 0, 0) }).ToList();
    }

    public FixItem Item { get; }

    /// <summary>The tab this fix lives on, shown beside it while a search lists fixes from every tab.</summary>
    public string GroupText => Item.Group switch { FixGroup.Windows => L.Get("fixes.windows"), FixGroup.Network => L.Get("fixes.network"), FixGroup.Devices => L.Get("fixes.devices"), _ => L.Get("fixes.apps") };
    private bool showGroup;
    public Visibility GroupVisibility => showGroup ? Visibility.Visible : Visibility.Collapsed;
    public void ShowGroup(bool value) { if (showGroup == value) return; showGroup = value; Changed(nameof(GroupVisibility)); }

    private IReadOnlyList<SearchField>? searchFields;
    /// <summary>What a search looks in, heaviest first: the name, then what it is for, then what it does and the commands it runs.</summary>
    public IReadOnlyList<SearchField> SearchFields => searchFields ??=
    [
        new(Name, 4), new(string.Join(' ', Item.Keywords), 3), new(Item.Id.Replace('-', ' '), 2), new(Summary, 2), new(Effect, 1), new(GroupText, 0.8),
        new(string.Join(' ', Item.Steps.Select(x => x.DisplayTitle(Item))), 1), // Programs only: a script holds so many ordinary words that every search would find every fix.
        new(string.Join(' ', Item.Steps.Where(x => x.Script.Length == 0).Select(FixPlan.Describe)), 0.6)
    ];

    protected override void Relocalize()
    {
        searchFields = null;
        stages = null;
        runStages = null;
        Follow();
        NotifyAllChanged();
    }

    public string Id => Item.Id;
    public string Name => Item.DisplayName();
    public string Summary => Item.DisplaySummary();
    public string ShortSummary => FixText.ShortSummary(Summary);
    public string Effect => Item.DisplayEffect();
    /// <summary>What it is for in one line, and the one thing to know about what it changes.</summary>
    public string Lead => Item.DisplayLead();
    public string Brief => Item.DisplayBrief();
    public IReadOnlyList<FixPointRow> Changes => Item.Changes.Select(x => new FixPointRow(Item, x, "changes")).ToList();
    public IReadOnlyList<FixPointRow> Keeps => Item.Keeps.Select(x => new FixPointRow(Item, x, "keeps")).ToList();
    public string Note => Item.DisplayNote();
    public Visibility ChangesVisibility => Item.Changes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NothingChangesVisibility => Item.Changes.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility KeepsVisibility => Item.Keeps.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoteVisibility => Item.Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Glyph => char.ConvertFromUtf32(int.TryParse(Item.Icon, System.Globalization.NumberStyles.HexNumber, null, out var code) ? code : 0xE90F);

    // ---- What it is: risk, permission, restart, time ----

    public bool IsCareful => Item.Risk == FixRisk.Careful;
    public Visibility AdminVisibility => Item.Scope == FixScope.Machine ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CarefulVisibility => IsCareful ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NotCarefulVisibility => IsCareful ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RestartVisibility => Item.Restart != FixRestart.Never ? Visibility.Visible : Visibility.Collapsed;
    public string RestartText => Item.Restart == FixRestart.Always ? L.Get("fixes.restart") : L.Get("fixes.may_restart");
    public string RestartTip => Item.Restart == FixRestart.Always ? L.Get("fixes.needs_a_restart_to_finish") : L.Get("fixes.may_ask_for_a_restart_when_finished");
    public string PermissionText => Item.Scope == FixScope.Machine ? L.Get("fixes.admin_required") : L.Get("fixes.no_admin_needed");
    public string PermissionNote => Item.Scope == FixScope.Machine
        ? (AdminPrompts.WillAsk ? L.Get("fixes.asks_for_administrator_permission_once") : L.Get("fixes.runs_with_administrator_rights"))
        : L.Get("fixes.runs_as_your_user_account_without");
    public string DurationText => Item.DisplayDuration();
    public Visibility DurationVisibility => Item.Duration.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ShortDuration => FixText.ShortDuration(Item.Duration, DurationText);
    /// <summary>The quiet line in a card's footer: about how long it takes and how many steps it has.</summary>
    public string MetaText => ShortDuration.Length > 0 ? $"{ShortDuration} · {FixText.StepCount(ActiveStepCount)}" : FixText.StepCount(ActiveStepCount);
    public string MetaTip => Item.Duration.Length > 0 ? L.Format("fixes.usually_takes_with_the_current_options", ("duration", DurationText), ("stepCount", FixText.StepCount(ActiveStepCount))) : L.Format("fixes.with_the_current_options", ("stepCount", FixText.StepCount(ActiveStepCount)));
    public string SourceLine => L.Get("fixes.source") + string.Join(", ", Item.Sources);
    public Visibility SourceVisibility => Item.Sources.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---- Options and the steps they switch on ----

    public IReadOnlyList<FixOptionRow> Options { get; }
    public Visibility OptionsVisibility => Options.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HasOptionsVisibility => OptionsVisibility;
    public IReadOnlyList<string> SelectedOptions => Options.Where(x => x.IsOn).Select(x => x.Id).ToList();
    public string OptionsBadgeText => FixText.OptionsBadge(Item.Options, SelectedOptions.ToList());
    public string OptionsCountShort => Options.Count == 0 ? "" : Options.Any(x => x.IsOn != Item.Options.First(o => o.Id == x.Id).Default) ? $"{Options.Count(x => x.IsOn)}/{Options.Count}" : $"{Options.Count}";
    public string OptionsName => L.Format("fixes.options_for", ("name", Name), ("optionsBadgeText", OptionsBadgeText));
    public string OptionsTip => L.Format("fixes.click_to_configure", ("optionsBadgeText", OptionsBadgeText));

    // Many short options stand in two columns; anything longer gets a full line of its own, in whatever language it is shown.
    private const int ShortLabel = 28;
    private bool PairsOptions => Options.Count > 2 && Options.All(x => x.Label.Length <= ShortLabel && x.DetailVisibility == Visibility.Collapsed);
    public Visibility OptionListVisibility => Options.Count > 0 && !PairsOptions ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OptionPairsVisibility => PairsOptions ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<FixOptionPair> OptionPairs => PairsOptions ? Options.Chunk(2).Select((x, i) => new FixOptionPair(x[0], x.Length > 1 ? x[1] : null, i == 0)).ToList() : [];
    public string AllOptionsText => Options.All(x => x.IsOn) ? L.Get("fixes.clear_all") : L.Get("fixes.select_all");
    /// <summary>Ticks every option, or clears them when all are ticked.</summary>
    public void ToggleAllOptions() { var on = !Options.All(x => x.IsOn); foreach (var option in Options) option.IsOn = on; }

    /// <summary>Only the steps the ticked options switch on, exactly as the runner will take them.</summary>
    public IReadOnlyList<FixStepView> ActiveSteps => steps ??= FixText.BuildSteps(Item, SelectedOptions);
    public int ActiveStepCount => ActiveSteps.Count;

    private IReadOnlyList<FixStageView>? stages;
    /// <summary>The same steps as the few stages a person can follow.</summary>
    public IReadOnlyList<FixStageView> Stages => stages ??= FixStageView.Build(Item, SelectedOptions);
    public IReadOnlyList<FixLineView> Lines => Stages.SelectMany(x => x.Lines).ToList();
    /// <summary>Opens one stage and closes the others, or closes it when it was open.</summary>
    public void ToggleStage(FixStageView stage) { var open = !stage.Open; foreach (var other in Stages) other.Open = open && ReferenceEquals(other, stage); }
    public void CloseStages() { foreach (var stage in Stages) stage.Open = false; }
    public string HowText => Item.IsDiagnosis ? L.Get("fixes.how_looks_only")
        : ActiveSteps.Count > 0 && Stages.All(x => x.Steps.All(s => s.Phase != FixPhase.Repair)) ? L.Get("fixes.how_looks_until_option")
        : Item.Work.Length > 0 ? L.Get("fixes.how_works") : L.Get("fixes.how_repairs");
    public string AllCommandsText => FixText.CopyAll(Name, ActiveSteps);
    /// <summary>Ticks exactly these options.</summary>
    public void UseOptions(IReadOnlyList<string> on) { foreach (var option in Options) option.IsOn = on.Contains(option.Id, StringComparer.OrdinalIgnoreCase); }

    // ---- What the check at the start of the page found ----

    private string advice = "";
    /// <summary>The problem the check found that this fix is for; empty when there is none.</summary>
    public string Advice => advice;
    public Visibility AdviceVisibility => advice.Length > 0 && !Busy ? Visibility.Visible : Visibility.Collapsed;
    public void SetAdvice(string text) { if (advice == text) return; advice = text; Changed(nameof(Advice)); Changed(nameof(AdviceVisibility)); }

    private void OptionsChanged()
    {
        steps = null;
        stages = null;
        foreach (var name in new[] { nameof(ActiveSteps), nameof(ActiveStepCount), nameof(Stages), nameof(Lines), nameof(HowText), nameof(AllOptionsText), nameof(AllCommandsText), nameof(MetaText), nameof(MetaTip), nameof(OptionsBadgeText), nameof(OptionsCountShort), nameof(OptionsName), nameof(OptionsTip) })
            Changed(name);
    }
    // ---- Queue state ----

    private static DateTimeOffset BootTime => DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
    /// <summary>The last run needed a restart and Windows has not been restarted since.</summary>
    public bool NeedsRestart => note is { Outcome: nameof(ActionOutcome.RestartRequired) } && note.When > BootTime;
    public Visibility RestartNowVisibility => NeedsRestart && !Busy ? Visibility.Visible : Visibility.Collapsed;

    internal Guid? EntryId => entry?.Id;
    public bool Queued => entry?.State == QueueItemState.Waiting;
    public bool Running => entry?.State == QueueItemState.Running;
    public bool Busy => Queued || Running;
    public bool CanRun => !Busy;
    public string ButtonText => Running ? L.Get("fixes.running") : Queued ? L.Get("fixes.queued") : Item.IsDiagnosis ? L.Get("fixes.check") : L.Get("common.run");
    public string DialogRunText => Running ? L.Get("fixes.running") : Queued ? L.Get("fixes.queued") : Item.IsDiagnosis ? L.Get("fixes.run_check") : L.Get("fixes.run_fix");
    public string BusyStatusText => Queued ? L.Get("fixes.queued_waiting") : Progress is { } p ? L.Format("fixes.working", ("text", p.Text)) : L.Get("fixes.working_2");
    public string AutomationName => L.Format("fixes.run_2", ("name", Name));
    public string DetailsName => L.Format("fixes.details_for", ("name", Name));
    public string CommandsName => L.Format("fixes.commands_for", ("name", Name));
    public string WatchName => L.Format("fixes.watch_output_for", ("name", Name));

    /// <summary>One line about what is happening now, or how the last run went.</summary>
    public string Live
    {
        get
        {
            if (Queued) return L.Get("fixes.waiting_for_its_turn_in_the_queue");
            if (Running)
            {
                var line = LastLine(entry!.Output);
                return line.Length > 0 ? line : entry.Notice.Length > 0 ? entry.Notice : L.Get("fixes.starting");
            }
            if (entry is { State: QueueItemState.Finished, Result: { } result }) return result.Message;
            return "";
        }
    }

    public Visibility BusyVisibility => Busy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdleVisibility => Busy ? Visibility.Collapsed : Visibility.Visible;
    private bool SessionDone => entry is { State: QueueItemState.Finished, Result: not null };
    private bool ShowSession => !Busy && !NeedsRestart && SessionDone;
    private bool ShowLast => !Busy && !NeedsRestart && !SessionDone && note is not null;
    public Visibility ResultVisibility => ShowSession || ShowLast ? Visibility.Visible : Visibility.Collapsed;
    public string ResultText => ShowSession ? entry!.Result!.Message : ShowLast ? FixText.ShortLast(note!.Outcome, note.When.ToLocalTime(), DateTimeOffset.Now) : "";
    public string ResultTip => ShowSession ? entry!.Result!.Message : ShowLast ? FixText.LastTip(note!.Outcome, note.When.ToLocalTime(), note.Message) : "";
    private bool ResultGood => ShowSession ? entry!.Result!.Outcome is ActionOutcome.Completed or ActionOutcome.RestartRequired : note is not null && FixText.WentWell(note.Outcome);
    public Visibility ResultGoodVisibility => ResultGood ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResultWarnVisibility => ResultGood ? Visibility.Collapsed : Visibility.Visible;

    // ---- Last recorded run, for the dialog ----

    public bool HasNote => note is not null;
    public string LastRunDetail => note is null ? "" : note.Detail.Length > 0 ? note.Detail : note.Message;
    private IReadOnlyList<FormattedOutputLine>? lastRunDocument;
    private FixRunNote? lastRunDocumentFor;
    public IReadOnlyList<FormattedOutputLine> LastRunDocument
    {
        get
        {
            if (note is null) return [];
            if (lastRunDocument is null || !ReferenceEquals(lastRunDocumentFor, note)) { lastRunDocument = CommandOutputFormatter.Format([new CommandOutput(LastRunDetail)]); lastRunDocumentFor = note; }
            return lastRunDocument;
        }
    }

    // ---- Live output for the dialog's Output tab, from this session's queue entry ----

    public bool HasLiveSessionEntry => entry is not null;
    public Visibility SessionOutputVisibility => entry is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoteOutputVisibility => entry is null && note is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoOutputVisibility => entry is null && note is null ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<FormattedOutputLine> OutputDocument
    {
        get
        {
            if (entry is null) return [];
            if (formatted is null || !ReferenceEquals(formattedFor, entry))
            {
                formatted = CommandOutputFormatter.Format(entry.OutputSegments is { Count: > 0 } segments ? segments : [new CommandOutput(OutputText)]);
                formattedFor = entry;
            }
            return formatted;
        }
    }
    public string OutputText
    {
        get
        {
            if (entry is null) return note is null ? "" : $"{FixText.OutcomeWords(note.Outcome)} · {FixText.FullTime(note.When.ToLocalTime())}\n{LastRunDetail}";
            var text = entry.Output.Length > 0 ? entry.Output : entry.State == QueueItemState.Finished ? entry.Result?.Detail ?? "" : entry.State == QueueItemState.Waiting ? L.Get("fixes.output_will_appear_when_this_fix_starts") : "";
            return string.Concat(PackageOutputParser.Clean(text).Replace("\r\n", "\n").Replace('\r', '\n').Where(c => !char.IsControl(c) || c is '\n' or '\t'));
        }
    }
    public bool HasOutput => OutputText.Length > 0;
    public Visibility CopyOutputVisibility => HasOutput ? Visibility.Visible : Visibility.Collapsed;
    private CommandProgress? Progress => Running ? entry!.Progress ?? CommandProgressReader.Latest(entry.Output) : null;
    public double ProgressValue => Progress?.Percent ?? 0;
    public Visibility ProgressVisibility => Progress is null ? Visibility.Collapsed : Visibility.Visible;
    public string StatusLabel => entry switch
    {
        { State: QueueItemState.Running } => Progress is { } progress ? L.Format("fixes.running_2", ("percent", progress.Percent)) : L.Get("fixes.running"),
        { State: QueueItemState.Waiting } => L.Get("fixes.queued"),
        { State: QueueItemState.Cancelled } => L.Get("fixes.removed_from_the_queue"),
        { Result: { } result } => result.Outcome switch { ActionOutcome.Completed => L.Get("fixes.completed"), ActionOutcome.RestartRequired => L.Get("fixes.completed_restart_needed"), ActionOutcome.Unverified => L.Get("fixes.finished_with_warnings"), _ => L.Get("fixes.failed") },
        _ => note is null ? L.Get("fixes.not_run_yet") : FixText.OutcomeWords(note.Outcome)
    };
    public string StatusMessage => entry switch
    {
        { State: QueueItemState.Running } => entry.Notice,
        { Result: { } result } => result.Message,
        null when note is not null => note.Message,
        _ => ""
    };
    public Visibility StatusMessageVisibility => StatusMessage.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    private bool StatusGood => entry is { Result: { } result } ? result.Outcome is ActionOutcome.Completed or ActionOutcome.RestartRequired : entry is null && note is not null && FixText.WentWell(note.Outcome);
    public Visibility StatusGoodVisibility => !Busy && StatusGood ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusWarnVisibility => !Busy && !StatusGood && (entry is not null || note is not null) ? Visibility.Visible : Visibility.Collapsed;
    public bool CanStop => Running && !entry!.StopRequested;
    public bool CanStopWaiting => Running && entry!.StopRequested;
    public bool CanCancelQueued => Queued;
    public Visibility StopVisibility => CanStop ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StopWaitingVisibility => CanStopWaiting ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CancelQueuedVisibility => CanCancelQueued ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The line on the popup's first page that leads to what is happening now, or to how the last run went.</summary>
    public Visibility RunRowVisibility => entry is not null || note is not null ? Visibility.Visible : Visibility.Collapsed;
    public string RunRowTitle => Busy ? L.Get("fixes.running_now") : L.Get("fixes.last_run_label");
    public string RunRowText => entry is null && note is not null ? FixText.ShortLast(note.Outcome, note.When.ToLocalTime(), DateTimeOffset.Now) : StatusLabel;
    public string RunRowIcon => Busy ? "Clock" : StatusGood ? "CircleCheck" : "Warning";
    public FixTone RunRowTone => Busy ? FixTone.Quiet : StatusGood ? FixTone.Good : FixTone.Strong;

    // ---- The stages of the run on screen ----

    private IReadOnlyList<FixStageView>? runStages;
    private FixProgress? progress;
    private Guid? progressFor;
    /// <summary>The stages of this session's run, with the options it was started with, whatever is ticked now. Empty for a run of an earlier session.</summary>
    public IReadOnlyList<FixStageView> RunStages => entry is null ? [] : runStages ??= FixStageView.Build(Item, entry.Operation.Fix?.Options ?? []);
    public Visibility RunStagesVisibility => entry is not null ? Visibility.Visible : Visibility.Collapsed;

    private void Follow()
    {
        if (entry is null) { runStages = null; progress = null; progressFor = null; return; }
        if (progressFor != entry.Id) { runStages = null; progress = new(FixPlan.Build(Item, entry.Operation.Fix?.Options ?? []).Count); progressFor = entry.Id; }
        progress!.Read(entry.OutputSegments ?? [], entry.State is QueueItemState.Finished or QueueItemState.Cancelled);
        foreach (var stage in RunStages) stage.Follow(progress.States);
    }

    /// <summary>The theme changed while the popup is open.</summary>
    public void Repaint() { foreach (var stage in Stages.Concat(RunStages)) stage.Repaint(); Changed(nameof(RunRowTone)); }

    // ---- What the last run found, repaired and left to do ----

    private IReadOnlyList<FixFinding> Said => (entry is null ? note?.Findings : entry is { State: QueueItemState.Finished } ? entry.Result?.Findings : null) ?? [];
    /// <summary>What matters of the findings. What was checked and fine is in the output, and only shown here when there is nothing else to say.</summary>
    public IReadOnlyList<FixFindingRow> Findings => (Said.Any(x => x.Kind != FixFindingKind.Good) ? Said.Where(x => x.Kind != FixFindingKind.Good) : Said).Select(x => new FixFindingRow(x)).ToList();
    public Visibility FindingsVisibility => Said.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The popup keeps what was found apart from what the person can do about it.</summary>
    public IReadOnlyList<FixFindingRow> Found => Findings.Where(x => x.NextVisibility == Visibility.Collapsed).ToList();
    public IReadOnlyList<FixFindingRow> ToTry => Said.Where(x => x.Kind == FixFindingKind.Next).Select((x, i) => new FixFindingRow(x, i + 1)).ToList();
    public Visibility FoundVisibility => Found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToTryVisibility => ToTry.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private static string LastLine(string output)
    {
        // Only the newest line is shown, so only the tail of what can be 64 KB of output is looked at.
        var tail = output.Length > 2048 ? output[^2048..] : output;
        var lines = PackageOutputParser.Clean(tail).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "" : lines[^1];
    }

    private static readonly string[] EntryProperties =
    [
        nameof(RestartNowVisibility), nameof(Queued), nameof(Running), nameof(Busy), nameof(CanRun), nameof(ButtonText), nameof(DialogRunText), nameof(BusyStatusText), nameof(Live),
        nameof(BusyVisibility), nameof(IdleVisibility), nameof(ResultVisibility), nameof(ResultText), nameof(ResultTip), nameof(ResultGoodVisibility), nameof(ResultWarnVisibility),
        nameof(HasLiveSessionEntry), nameof(SessionOutputVisibility), nameof(NoteOutputVisibility), nameof(NoOutputVisibility), nameof(OutputDocument), nameof(OutputText), nameof(HasOutput),
        nameof(CopyOutputVisibility), nameof(ProgressValue), nameof(ProgressVisibility), nameof(StatusLabel), nameof(StatusMessage), nameof(StatusMessageVisibility),
        nameof(StatusGoodVisibility), nameof(StatusWarnVisibility), nameof(CanStop), nameof(CanStopWaiting), nameof(CanCancelQueued),
        nameof(StopVisibility), nameof(StopWaitingVisibility), nameof(CancelQueuedVisibility),
        nameof(RunRowVisibility), nameof(RunRowTitle), nameof(RunRowText), nameof(RunRowIcon), nameof(RunRowTone), nameof(RunStagesVisibility),
        nameof(Findings), nameof(FindingsVisibility), nameof(Found), nameof(FoundVisibility), nameof(ToTry), nameof(ToTryVisibility), nameof(AdviceVisibility)
    ];
    private static readonly string[] NoteProperties =
    [
        nameof(NeedsRestart), nameof(HasNote), nameof(LastRunDetail), nameof(LastRunDocument)
    ];
    public void Update(QueueEntry? latest, FixRunNote? last)
    {
        // Every row is asked on every tick of the queue's output; a row whose entry and note are the ones it already shows has nothing to say.
        var entryChanged = !Equals(entry, latest);
        var noteChanged = !Equals(note, last);
        if (!entryChanged && !noteChanged) return;
        var another = entry?.Id != latest?.Id;
        entry = latest;
        note = last;
        Follow();
        if (another) Changed(nameof(RunStages));
        foreach (var name in EntryProperties) Changed(name);
        if (noteChanged) foreach (var name in NoteProperties) Changed(name);
    }

    public override string ToString() => $"{Name}. {Summary}";
}

public sealed class FixesViewModel : ObservableState, IDisposable
{
    private readonly IReadOnlyList<FixRow> all;
    private readonly OperationQueueViewModel queue;
    private readonly FixRunStore store;
    private readonly ToastCenter toasts;
    private readonly Action openQueue;
    private FixesTab tab = FixesTab.ForYou;
    private FixFilter filter = FixFilter.All;
    private FixLayoutMode layout = FixLayoutMode.Cards;
    private string query = "";
    private long seenCompletions = -1;
    private IReadOnlyList<FixRunNote> notes = [];

    public FixesViewModel(IReadOnlyList<FixItem> catalog, OperationQueueViewModel queue, FixRunStore store, ToastCenter toasts, Action openQueue, FixScanner scanner, FixIgnoreStore ignored)
    {
        all = catalog.Select(x => new FixRow(x)).ToList();
        Checkup = new(all, scanner, ignored);
        this.queue = queue; this.store = store; this.toasts = toasts; this.openQueue = openQueue;
        queue.Refreshed += Refresh;
        Refresh();
        ApplyFilter();
    }

    /// <summary>The first tab: what the page found by itself.</summary>
    public FixCheckupViewModel Checkup { get; }
    /// <summary>The first tab gives way to the results as soon as something is typed: a search looks through every fix, whatever tab is open.</summary>
    private bool ShowsCheckup => tab == FixesTab.ForYou && !Searching;
    public Visibility CheckupVisibility => ShowsCheckup ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LibraryVisibility => ShowsCheckup ? Visibility.Collapsed : Visibility.Visible;
    public FixRow? Find(string id) => all.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public BulkObservableCollection<FixRow> Rows { get; } = new();

    // While searching, each tab's number is how many of its fixes match, so the tabs show where the answers are. The risk filter counts too.
    private IReadOnlyList<FixRow> matches = [];
    private bool Searching => !SmartSearch.IsEmpty(query);
    public string WindowsCount => Count(FixGroup.Windows);
    public string NetworkCount => Count(FixGroup.Network);
    public string DevicesCount => Count(FixGroup.Devices);
    public string AppsCount => Count(FixGroup.Apps);
    private IEnumerable<FixRow> Pool => (Searching ? matches : all).Where(x => FixText.Matches(x.Item, filter));
    private string Count(FixGroup group) => Pool.Count(x => x.Item.Group == group).ToString("N0");

    /// <summary>Shown only while searching: concise match count across all tabs.</summary>
    public string SearchSummary
    {
        get
        {
            if (!Searching || Rows.Count == 0) return "";
            var kind = filter switch { FixFilter.Safe => " safe", FixFilter.Careful => " careful", _ => "" };
            return L.Plural("fixes.matches_across_all_tabs", Rows.Count, ("count", Rows.Count.ToString("N0", L.Culture)), ("kind", kind));
        }
    }
    public Visibility SearchSummaryVisibility => SearchSummary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The name of the open tab, for the heading in the page's (i) note.</summary>
    public string TabTitle => tab switch { FixesTab.ForYou => L.Get("fixes.for_you"), FixesTab.Windows => L.Get("fixes.windows"), FixesTab.Network => L.Get("fixes.network"), FixesTab.Devices => L.Get("fixes.devices"), _ => L.Get("fixes.apps") };

    public string TabNote => tab switch
    {
        FixesTab.ForYou => L.Get("fixes.for_you_note"),
        FixesTab.Windows => L.Get("fixes.system_files_updates_drives_clock_search"),
        FixesTab.Network => L.Get("fixes.internet_dns_wi_fi_proxy_and_network"),
        FixesTab.Devices => L.Get("fixes.printers_sound_bluetooth_cameras_usb_and"),
        _ => L.Get("fixes.store_start_menu_icons_onedrive_security")
    };

    public string FooterNote => L.Get("fixes.click_any_fix_to_configure_options");
    public string RunningText
    {
        get
        {
            var running = all.Count(x => x.Running); var waiting = all.Count(x => x.Queued);
            return running + waiting == 0 ? "" : L.Format("fixes.running_waiting", ("running", running.ToString("N0", L.Culture)), ("waiting", waiting.ToString("N0", L.Culture)));
        }
    }

    public Visibility EmptyVisibility => Rows.Count == 0 && !ShowsCheckup ? Visibility.Visible : Visibility.Collapsed;
    public EmptyScene Scene => Searching ? EmptyScene.Search : EmptyScene.Wrench;
    public string EmptyTitle => Searching ? L.Get("fixes.no_matches") : filter == FixFilter.Careful ? L.Get("fixes.no_careful_fixes_here") : L.Get("fixes.no_fixes_here");
    public string EmptyText => Searching
        ? filter == FixFilter.All ? L.Get("fixes.every_tab_was_searched_try_a_different") : L.Get("fixes.every_tab_was_searched_try_a_different_2") + (filter == FixFilter.Safe ? "safe" : "careful") + " ones."
        : L.Get("fixes.nothing_on_this_tab_matches_the_filter");

    public string Query { get => query; set { if (Set(ref query, value)) ApplyFilter(); } }
    public FixesTab Tab { get => tab; set { if (Set(ref tab, value)) ApplyFilter(); } }
    public FixFilter Filter { get => filter; set { if (Set(ref filter, value)) ApplyFilter(); } }

    public FixLayoutMode Layout
    {
        get => layout;
        set { if (Set(ref layout, value)) { Changed(nameof(CardsVisibility)); Changed(nameof(ListVisibility)); } }
    }
    public Visibility CardsVisibility => layout == FixLayoutMode.Cards ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ListVisibility => layout == FixLayoutMode.List ? Visibility.Visible : Visibility.Collapsed;

    private void ApplyFilter()
    {
        var group = tab switch { FixesTab.Windows => FixGroup.Windows, FixesTab.Network => FixGroup.Network, FixesTab.Devices => FixGroup.Devices, _ => FixGroup.Apps };
        var searching = Searching;
        // While searching, every tab is searched and the best matches come first, so a word finds its fix whatever tab is open.
        matches = searching ? SmartSearch.Rank(all, query, x => x.SearchFields) : [];
        Rows.Reset(searching ? Pool.ToList() : ShowsCheckup ? [] : Pool.Where(x => x.Item.Group == group).ToList());
        foreach (var row in all) row.ShowGroup(searching);
        foreach (var name in new[] { nameof(CheckupVisibility), nameof(LibraryVisibility), nameof(TabNote), nameof(TabTitle), nameof(SearchSummary), nameof(SearchSummaryVisibility), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyText), nameof(Scene), nameof(WindowsCount), nameof(NetworkCount), nameof(DevicesCount), nameof(AppsCount) }) Changed(name);
    }

    /// <summary>Brings every row up to date with the queue: what is waiting, what is running and its latest line of output.</summary>
    private void Refresh()
    {
        var completions = queue.Snapshot.Completions;
        if (completions != seenCompletions) { seenCompletions = completions; try { notes = store.All(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notes = []; } }
        var working = all.Where(x => x.Busy).ToList();
        foreach (var row in all) row.Update(queue.FindFix(row.Id), notes.FirstOrDefault(x => string.Equals(x.Id, row.Id, StringComparison.OrdinalIgnoreCase)));
        Changed(nameof(RunningText));
        if (working.Count > 0 || all.Any(x => x.Busy)) Checkup.FixesMoved(working.Where(x => !x.Busy).ToList());
    }

    /// <summary>What to confirm before a fix runs: a restart Windows is still waiting for, and the fix's own trade-off. Null when no confirmation is needed.</summary>
    public static string? Warning(FixRow row) => Warning(row, row.Item.RestartFirst ? PendingRestart.Find() : null);

    internal static string? Warning(FixRow row, string? pendingRestart)
    {
        var parts = new List<string>();
        if (pendingRestart is not null)
            parts.Add(L.Format("fixes.windows_has_a_restart_pending_restart", ("pendingRestart", pendingRestart)));
        if (row.Item.Risk == FixRisk.Careful) parts.Add(row.Effect);
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    /// <summary>The same question in a line, for the popup, whose first page has already said what it is about. Null when nothing has to be confirmed.</summary>
    public static string? ShortWarning(FixRow row)
    {
        var parts = new List<string>();
        if (row.Item.RestartFirst && PendingRestart.Find() is not null) parts.Add(L.Get("fixes.confirm_restart_pending"));
        if (row.Item.Risk == FixRisk.Careful) parts.Add(L.Format("fixes.confirm_careful", ("brief", row.Brief)));
        return parts.Count == 0 ? null : string.Join(" ", parts) + " " + L.Get("fixes.confirm_run");
    }

    /// <summary>Adds the fix to the queue. Returns false when it is already queued or running.</summary>
    public bool Run(FixRow row)
    {
        if (row.Busy) return false;
        queue.Enqueue([PackageOperation.ForFix(row.Item, row.SelectedOptions)]);
        toasts.Show("fix-" + row.Id, ToastKind.Info, L.Format("fixes.added_to_the_queue", ("name", row.Name)),
            row.Item.Scope == FixScope.Machine ? (AdminPrompts.WillAsk ? L.Get("fixes.it_will_ask_for_administrator_permission") : L.Get("fixes.it_starts_as_soon_as_nothing_else_is")) : L.Get("fixes.it_starts_as_soon_as_nothing_else_is"), L.Get("fixes.watch_output"), () => { openQueue(); return Task.CompletedTask; }, 8);
        Refresh();
        return true;
    }

    public void OpenQueue() => openQueue();

    /// <summary>What stopping a running fix means, said before it is stopped.</summary>
    public const string StopNote = "The fix stops after the step it is on, and the steps that put back what it changed still run. Some steps (DISM, SFC) are not ended half way, because that could leave Windows damaged, so this can take a few minutes. If it does not end, you can then stop waiting for it.";
    public const string StopWaitingNote = "The queue moves on, but the fix is not ended: it keeps running in the background, because ending DISM or SFC half way could leave Windows damaged. When it ends it puts back what it changed, and the result goes to Logs. Do this only if it is not making progress.";

    /// <summary>Asks the running fix to stop after its current step. False when it is not the one running.</summary>
    public bool Stop(FixRow row) => row.CanStop && row.EntryId is { } id && queue.Stop(id);

    /// <summary>Lets the queue move on from a fix that was asked to stop and is still finishing.</summary>
    public bool StopWaiting(FixRow row) => row.CanStopWaiting && row.EntryId is { } id && queue.StopWaiting(id);

    /// <summary>Takes a fix that has not started yet out of the queue.</summary>
    public bool CancelQueued(FixRow row) => row.CanCancelQueued && row.EntryId is { } id && queue.Cancel(id);

    /// <summary>Restarts Windows after a 30 second countdown, which the toast can cancel.</summary>
    public void RestartWindows()
    {
        var shutdown = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe");
        try
        {
            Start(shutdown, "/r", "/t", "30", "/c", L.Get("fixes.tidywindow_restarting_to_finish_a_fix"));
            toasts.Show("fix-restart", ToastKind.Warning, L.Get("fixes.windows_will_restart_in_30_seconds"), L.Get("fixes.save_your_work_now"), L.Get("fixes.cancel_restart"), () => { CancelRestart(shutdown); return Task.CompletedTask; }, 30);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            toasts.Show("fix-restart", ToastKind.Warning, L.Get("fixes.couldnt_restart_windows"), L.Get("fixes.restart_it_from_the_start_menu"), seconds: 8);
        }
    }

    private void CancelRestart(string shutdown)
    {
        try { Start(shutdown, "/a"); toasts.Show("fix-restart", ToastKind.Info, L.Get("fixes.restart_cancelled"), seconds: 5); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    private static void Start(string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        Process.Start(info)?.Dispose();
    }

    public void Dispose() { queue.Refreshed -= Refresh; Checkup.Dispose(); }
}
