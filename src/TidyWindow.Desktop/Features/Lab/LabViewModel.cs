using System.Diagnostics;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum ChangeKind { None, Better, Worse }

public enum LabTab { Check, Tweaks, Apps, History }

/// <summary>The icon for each test, so the running screen, the results and the chips all show the same one.</summary>
public static class ProbeGlyphs
{
    public static string Of(string id) => id switch
    {
        "wake" => "",       // lightning: a burst out of idle
        "throughput" => "", // processing: every core at work
        "copy" => "",       // copy
        "random" => "",     // shuffle: random reads
        _ => ""
    };
}

/// <summary>One test of a check: the number now, the number before when there is an earlier check to compare with, and how it moved.</summary>
public sealed class MetricRow : ObservableState
{
    private readonly ProbeKind kind;
    private readonly ProbeMetric metric;
    private readonly ProbeChange? change;
    private readonly ProbeMetric? baseline;
    private bool details;

    public MetricRow(ProbeKind kind, ProbeMetric metric, ProbeChange? change, ProbeMetric? baseline, bool details, double scale)
    {
        this.kind = kind; this.metric = metric; this.change = change; this.baseline = baseline; this.details = details; Scale = scale;
        (Before, After) = Bands(baseline, metric);
    }

    public string Name => kind.Name;
    public string What => kind.What;
    public string Glyph => ProbeGlyphs.Of(kind.Id);
    public string Number => ProbeRunner.Format(metric.Value);
    public string Unit => kind.Unit;
    public string Direction => kind.HigherIsBetter ? "Higher is better" : "Lower is better";
    public bool HasChange => change is not null;

    /// <summary>For the delta bar: positive is better, whichever way this test's numbers run; the wobble it must beat; and the shared scale.</summary>
    public double Percent => change?.Percent ?? 0;
    public double Noise => change?.Needed ?? 0;
    public double Scale { get; }
    public Visibility ChangeVisibility => change is not null ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Up for better, down for worse, wavy equals for "within the wobble", as perf comparison tools mark it.</summary>
    public string ChangeGlyph => Kind switch { ChangeKind.Better => "", ChangeKind.Worse => "", _ => "" };

    public string BeforeNumber => change is not null ? ProbeRunner.Format(change.Before) : baseline is not null ? ProbeRunner.Format(baseline.Value) : "–";
    public Visibility BeforeVisibility => change is not null || baseline is not null ? Visibility.Visible : Visibility.Collapsed;

    public ChangeKind Kind => change?.Verdict switch { ProbeVerdict.Better => ChangeKind.Better, ProbeVerdict.Worse => ChangeKind.Worse, _ => ChangeKind.None };
    public string ChangeText => change is null ? "" : change.Verdict switch
    {
        ProbeVerdict.Better => $"{Math.Abs(change.Percent):0.#}% faster",
        ProbeVerdict.Worse => $"{Math.Abs(change.Percent):0.#}% slower",
        _ => "No change"
    };

    /// <summary>Why the card says what it says, in a few words, shown with the details.</summary>
    public string Detail => change is null ? $"Rounds varied {metric.Spread:0.#}%" : change.Verdict switch
    {
        _ when change.Disturbed => "Other apps were busy, so it says little",
        ProbeVerdict.Better or ProbeVerdict.Worse => "Clear of the normal wobble",
        _ when !change.Separate && Math.Abs(change.Percent) >= change.Needed => $"Moved {Math.Abs(change.Percent):0.#}%, but the rounds overlap",
        _ => $"Moved {Math.Abs(change.Percent):0.#}%; needs {change.Needed:0.#}% to count"
    };

    public RangeBand? Before { get; }
    public RangeBand? After { get; }

    public Visibility BetterVisibility => Kind == ChangeKind.Better ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WorseVisibility => Kind == ChangeKind.Worse ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SameVisibility => HasChange && Kind == ChangeKind.None ? Visibility.Visible : Visibility.Collapsed;

    public bool Details { get => details; set { if (Set(ref details, value)) { Changed(nameof(DetailsVisibility)); Changed(nameof(BarVisibility)); } } }
    public Visibility DetailsVisibility => details ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BarVisibility => details && After is not null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Both checks on one scale, a little wider than the widest round, so neither band touches the edge.</summary>
    private static (RangeBand? Before, RangeBand? After) Bands(ProbeMetric? before, ProbeMetric after)
    {
        if (after.Rounds is not { Count: > 0 } now) return (null, null);
        // Without an earlier check there is one track: just how far apart this check's own rounds were.
        var was = before?.Rounds is { Count: > 0 } kept ? kept : null;
        var low = Math.Min(was?.Min() ?? now.Min(), now.Min()); var high = Math.Max(was?.Max() ?? now.Max(), now.Max());
        var pad = Math.Max((high - low) * 0.12, Math.Abs(high) * 0.01);
        low -= pad; high += pad;
        double At(double x) => (x - low) / (high - low);
        return (was is null ? null : new(At(was.Min()), At(was.Max()), At(before!.Value)), new(At(now.Min()), At(now.Max()), At(after.Value)));
    }
}

/// <summary>One of the four tests, shown under the running screen; the one running now is lit.</summary>
public sealed class ProbeChip(ProbeKind kind) : ObservableState
{
    private bool active;

    public string Name => kind.Name;
    public string Glyph => ProbeGlyphs.Of(kind.Id);
    public bool Active { get => active; set { if (Set(ref active, value)) { Changed(nameof(ActiveVisibility)); Changed(nameof(Fade)); } } }
    public Visibility ActiveVisibility => active ? Visibility.Visible : Visibility.Collapsed;
    public double Fade => active ? 1 : 0.5;
}

/// <summary>One earlier check, and whether it can serve as the one to compare with.</summary>
public sealed class CheckHistoryRow(ProbeRun source, bool comparable, bool isBaseline)
{
    public ProbeRun Run => source;
    public string When => LabViewModel.When(source);
    public string Plan => source.Plan;
    public string Memory => source.MemoryIntegrity;
    public string Wake => Number("wake");
    public string Work => Number("throughput");
    public string Copy => Number("copy");
    public string Access => Number("random");
    public Visibility CanCompareVisibility => comparable && !isBaseline ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BaselineVisibility => isBaseline ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OldVisibility => comparable ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>Checks made by an older version of the tests stay visible but fade, since they cannot be compared.</summary>
    public double Fade => comparable ? 1 : 0.55;

    private string Number(string id) => source.Metrics.FirstOrDefault(x => x.Id == id) is { } m ? ProbeRunner.Format(m.Value) : "–";
}

/// <summary>An earlier check offered as the one to compare with: when it ran and its power plan, and memory integrity where it differs from the newest.</summary>
public sealed class BaselineChoice(ProbeRun source, string label)
{
    public ProbeRun Run => source;
    public string Label => label;
    public override string ToString() => label;
}

/// <summary>An app with a window, and the three choices for how much processor time it gets first.</summary>
public sealed class AppRow(AppProcess app) : ObservableState
{
    private ProcessPriorityClass? priority = app.Priority;
    private bool changed;

    public AppProcess App { get; private set; } = app;
    public string Name => App.Name;
    public string Title => App.Title.Length > 70 ? App.Title[..70] + "…" : App.Title;
    public string Memory => $"{App.MemoryMegabytes:N0} MB";
    public bool CanChange => priority is not null;
    /// <summary>Each row needs its own group, or choosing in one row would clear the choice in another.</summary>
    public string GroupName => "priority-" + App.Id;
    public bool IsEase => priority is ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle;
    public bool IsNormal => priority is ProcessPriorityClass.Normal;
    public bool IsBoost => priority is ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High or ProcessPriorityClass.RealTime;
    public Visibility ChangedVisibility => changed ? Visibility.Visible : Visibility.Collapsed;

    public void Update(ProcessPriorityClass? now, bool isChanged)
    {
        priority = now; changed = isChanged;
        foreach (var name in new[] { nameof(CanChange), nameof(IsEase), nameof(IsNormal), nameof(IsBoost), nameof(ChangedVisibility) }) Changed(name);
    }

    /// <summary>The same app seen again: its window title and memory may have moved on, so the row shows the latest of both.</summary>
    public void Update(AppProcess latest, ProcessPriorityClass? now, bool isChanged)
    {
        var shownChanged = latest.Title != App.Title || latest.MemoryMegabytes != App.MemoryMegabytes;
        App = latest;
        if (shownChanged) { Changed(nameof(Title)); Changed(nameof(Memory)); }
        Update(now, isChanged);
    }
}

public sealed class LabViewModel : ObservableState, IDisposable
{
    private const string MemoryIntegrityKey = @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity";
    private const int ExpectedSeconds = 20;

    private readonly PowerMode power;
    private readonly LabStore store;
    private readonly ProcessBoost boost;
    private readonly ITuneSystem system;
    private readonly ActivityLog log;
    private readonly ToastCenter toasts;
    private readonly Action openTune;
    private readonly bool hasBattery;
    private CancellationTokenSource? checking;
    private PowerState? state;
    private IReadOnlyList<ProbeRun> runs = [];
    private DateTimeOffset? pinned;
    private bool running, powerBusy, loaded, details;
    private LabPrefs prefs = new();
    private LabTab tab = LabTab.Check;
    private double progress;
    private int activeTest = -1;
    private string progressTitle = "", progressLeft = "", memoryIntegrity = "";
    private BaselineChoice? selectedBaseline;
    private string contextNow = "", headline = "", nudge = "";
    private bool hasBaseline, sameSettings;

    private readonly IProcessMonitor? processMonitor;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private IDisposable? appsSubscription;
    private bool pageActive, refreshingApps, appsDirty;

    public LabViewModel(PowerMode power, LabStore store, ProcessBoost boost, ITuneSystem system, ActivityLog log, ToastCenter toasts, Action openTune, bool hasBattery, IProcessMonitor? processMonitor = null)
    {
        this.power = power; this.store = store; this.boost = boost; this.system = system; this.log = log; this.toasts = toasts; this.openTune = openTune; this.hasBattery = hasBattery; this.processMonitor = processMonitor;
        Chips.Reset(ProbeKinds.All.Select(x => new ProbeChip(x)).ToList());
    }

    public BulkObservableCollection<MetricRow> Metrics { get; } = new();
    public BulkObservableCollection<CheckHistoryRow> History { get; } = new();
    public BulkObservableCollection<BaselineChoice> Baselines { get; } = new();
    public BulkObservableCollection<string> Notices { get; } = new();
    public BulkObservableCollection<AppRow> Apps { get; } = new();
    public BulkObservableCollection<ProbeChip> Chips { get; } = new();

    public static string When(ProbeRun run) => run.When.ToLocalTime().ToString("d MMM, h:mm tt");

    // ---- Tabs ----

    public LabTab Tab
    {
        get => tab;
        set
        {
            if (!Set(ref tab, value)) return;
            foreach (var name in new[] { nameof(RunningScreenVisibility), nameof(CheckScrollVisibility), nameof(TweaksTabVisibility), nameof(AppsTabVisibility), nameof(HistoryTabVisibility), nameof(TabTitle), nameof(TabNote) }) Changed(name);
            UpdateAppsFollowing();
        }
    }

    // ---- The Apps list, live ----

    /// <summary>The page is shown or hidden. While it is shown on its Apps tab, an app opening, closing or changing its window title updates the list by itself.</summary>
    public void SetPageActive(bool active)
    {
        if (pageActive == active) return;
        pageActive = active;
        UpdateAppsFollowing();
    }

    // Followed only while the Apps tab is in front of the person, the page has read the PC, and no check is running (a check wants the PC quiet).
    private void UpdateAppsFollowing()
    {
        var wanted = processMonitor is not null && pageActive && tab == LabTab.Apps && loaded && !running && !disposed;
        if (wanted == (appsSubscription is not null)) return;
        if (!wanted)
        {
            appsSubscription?.Dispose();
            appsSubscription = null;
            return;
        }
        // Window-aware: opening a second window of an app, or a page changing its title, matters to this list even though no process came or went.
        appsSubscription = processMonitor!.Subscribe(snapshot => ui?.TryEnqueue(() => { if (appsSubscription is not null) _ = RefreshAppsAsync(); }), windowAware: true);
        // What changed while the page was away, or while another tab was showing.
        _ = RefreshAppsAsync();
    }

    /// <summary>While a check runs, the Check tab is nothing but the pixel screen.</summary>
    public Visibility RunningScreenVisibility => tab == LabTab.Check && running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CheckScrollVisibility => tab == LabTab.Check && !running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TweaksTabVisibility => tab == LabTab.Tweaks ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AppsTabVisibility => tab == LabTab.Apps ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HistoryTabVisibility => tab == LabTab.History ? Visibility.Visible : Visibility.Collapsed;
    public string AppsCount => Apps.Count.ToString("N0");
    public string HistoryCount => History.Count.ToString("N0");

    public string TabTitle => tab switch { LabTab.Check => "Check", LabTab.Tweaks => "Tweaks", LabTab.Apps => "Apps", _ => "History" };
    public string TabNote => tab switch
    {
        LabTab.Check => $"Four short tests, about {ExpectedSeconds} seconds. Close other apps first: anything running changes the numbers.",
        LabTab.Tweaks => "Change one thing, then run the check again. Every change can be put back.",
        LabTab.Apps => "Who gets the processor first when it is busy. Windows already favours the window you are using, so this rarely matters. It lasts until the app closes.",
        _ => "Your earlier checks. Pick one to compare the newest with."
    };

    // ---- Check ----

    public bool Running { get => running; private set { if (Set(ref running, value)) { foreach (var name in new[] { nameof(CanRun), nameof(RunText), nameof(RunningVisibility), nameof(RunningScreenVisibility), nameof(CheckScrollVisibility), nameof(IdleVisibility), nameof(NoResultVisibility), nameof(ResultVisibility), nameof(NudgeVisibility), nameof(AlertsVisibility) }) Changed(name); UpdateAppsFollowing(); } } }
    public bool CanRun => !running;
    public string RunText => Metrics.Count > 0 ? "Run again" : "Run check";
    public Visibility RunningVisibility => running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdleVisibility => running ? Visibility.Collapsed : Visibility.Visible;
    public double Progress { get => progress; private set { if (Set(ref progress, value)) Changed(nameof(Percent)); } }
    public string Percent => $"{Math.Floor(progress):0}%";
    public string ProgressTitle { get => progressTitle; private set { if (Set(ref progressTitle, value)) Changed(nameof(CurrentTest)); } }
    public string ProgressLeft { get => progressLeft; private set => Set(ref progressLeft, value); }

    /// <summary>The test running now, or what the check is doing before the tests start.</summary>
    public string CurrentTest => activeTest >= 0 ? ProbeKinds.All[activeTest].Name : progressTitle;
    public PixelSceneKind Scene => activeTest switch { 0 => PixelSceneKind.Wake, 1 => PixelSceneKind.Work, 2 => PixelSceneKind.Copy, 3 => PixelSceneKind.Random, _ => PixelSceneKind.Ready };

    /// <summary>The newest check, as when it ran and the settings in force; memory integrity is named only where it differs from Before.</summary>
    public string ContextNow { get => contextNow; private set => Set(ref contextNow, value); }
    /// <summary>One line naming the result, shown in the toast when a check finishes.</summary>
    public string Headline { get => headline; private set => Set(ref headline, value); }
    /// <summary>The check in Before, as the picker shows it.</summary>
    public BaselineChoice? SelectedBaseline => selectedBaseline;

    public Visibility CompareVisibility => hasBaseline ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoticesVisibility => Notices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The warnings and the nudge live behind one button in the header: its count, and whether there is anything to show.</summary>
    private int Alerts => Notices.Count + (nudge.Length > 0 ? 1 : 0);
    public string AlertsCount => Alerts.ToString("N0");
    public string AlertsLabel => Alerts == 1 ? "1 thing to know about these numbers" : $"{Alerts} things to know about these numbers";
    public Visibility AlertsVisibility => Alerts > 0 && !running && Metrics.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResultVisibility => Metrics.Count > 0 && !running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoResultVisibility => Metrics.Count == 0 && !running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HistoryEmptyVisibility => History.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HistoryListVisibility => History.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Nudge { get => nudge; private set { if (Set(ref nudge, value)) { Changed(nameof(NudgeVisibility)); AlertsChanged(); } } }
    private void AlertsChanged() { Changed(nameof(AlertsCount)); Changed(nameof(AlertsLabel)); Changed(nameof(AlertsVisibility)); }
    public Visibility NudgeVisibility => nudge.Length > 0 && !running && Metrics.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---- Flashing ----

    /// <summary>Asked once, before the first check: the running screen flashes.</summary>
    public bool NeedsFlashWarning => !prefs.FlashWarned;
    public bool Calm => prefs.Calm;
    public string CalmGlyph => prefs.Calm ? "" : "";
    public string CalmLabel => prefs.Calm ? "Show animation" : "Stop flashing";

    public void ChooseCalm(bool calm)
    {
        prefs = new LabPrefs(FlashWarned: true, Calm: calm);
        Changed(nameof(Calm)); Changed(nameof(CalmGlyph)); Changed(nameof(CalmLabel));
        // Best effort: if the choice cannot be saved, the page still follows it now and asks again next time.
        try { store.SetPrefs(prefs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Lab could not save the animation choice", ex.Message); }
    }

    public void ToggleCalm() => ChooseCalm(!prefs.Calm);

    // ---- Details (the eye) ----

    public string DetailsGlyph => details ? "" : "";
    public string DetailsLabel => details ? "Hide details" : "Show details";

    public void ToggleDetails()
    {
        details = !details;
        foreach (var row in Metrics) row.Details = details;
        Changed(nameof(DetailsGlyph)); Changed(nameof(DetailsLabel));
    }

    // ---- Power ----

    public string PowerName => state?.Active.Name ?? "";
    public Visibility PowerFastVisibility => state is { ActiveIsFast: true } ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PowerNormalVisibility => state is { ActiveIsFast: false } ? Visibility.Visible : Visibility.Collapsed;
    public string PowerSub => state is { ActiveIsFast: true } ? "Processor stays ready. Uses more power." : "Keeps the processor ready instead of idling down.";
    public string PowerText => state switch
    {
        null => "",
        { ActiveIsFast: true } => "A performance plan is active. The processor stays ready for work instead of slowing down when idle. It uses more power and runs warmer.",
        _ => "Ultimate Performance keeps the processor ready for work instead of slowing down when idle. On a desktop the gain is small. Run a check before and after to see yours."
    };
    public string PowerWarning => hasBattery ? "Uses more battery" : "";
    public Visibility PowerWarningVisibility => PowerWarning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string PowerButton => powerBusy ? "Working…" : state is { ActiveIsFast: true } ? (state.Note is { } note ? $"Back to {note.PreviousName}" : "Back to Balanced") : "Use Ultimate Performance";
    public bool PowerCanClick => state is not null && !powerBusy && (state.ActiveIsFast ? state.Note is not null || state.Plans.Any(x => !PowerMode.IsFast(x)) : true);
    public bool PowerGoesBack => state is { ActiveIsFast: true };

    // ---- Memory integrity ----

    public string MemorySub => memoryIntegrity switch
    {
        "On" => "Safer. Can cost a few percent in games.",
        "Off" => "A little faster. Less protected.",
        _ => "Set by Windows."
    };
    public string MemoryIntegrityText => memoryIntegrity switch
    {
        "On" => "Windows checks drivers inside a protected area. Turning it off can speed up games by a few percent, but lowers your protection. Run a check, turn it off in Tune, restart, then check again.",
        "Off" => "Games run a little faster, and Windows Security shows a warning. You can turn it back on in Tune.",
        _ => "Windows decides. This PC does not say whether it is on."
    };
    public string MemoryIntegrityState => memoryIntegrity;
    public Visibility MemoryOnVisibility => memoryIntegrity == "On" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MemoryOffVisibility => memoryIntegrity == "Off" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MemoryUnknownVisibility => memoryIntegrity is "On" or "Off" ? Visibility.Collapsed : Visibility.Visible;

    public void OpenTune() => openTune();

    // ---- Apps ----

    public Visibility AppsEmptyVisibility => Apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AppsListVisibility => Apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PutBackVisibility => Apps.Any(x => x.ChangedVisibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Reads the PC. Cheap, so the page calls it every time it is opened.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var read = await Task.Run(() => (State: power.Read(), Memory: MemoryIntegrityNow(), Runs: store.Runs(), Apps: boost.List(), Prefs: store.GetPrefs()));
            state = read.State; memoryIntegrity = read.Memory; prefs = read.Prefs;
            ShowRuns(read.Runs);
            ShowApps(read.Apps);
            loaded = true;
            UpdateAppsFollowing();
        }
        // Anything at all: this runs unobserved when the page opens, so an unexpected failure must show on the page instead of leaving it empty.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            toasts.Show("lab-read", ToastKind.Warning, "The Lab could not read this PC", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Lab could not read this PC", ex.ToString());
        }
        foreach (var name in new[] { nameof(PowerName), nameof(PowerFastVisibility), nameof(PowerNormalVisibility), nameof(MemoryOnVisibility), nameof(MemoryOffVisibility), nameof(MemoryUnknownVisibility), nameof(PowerSub), nameof(PowerText), nameof(PowerButton), nameof(PowerCanClick), nameof(PowerGoesBack), nameof(MemorySub), nameof(MemoryIntegrityText), nameof(MemoryIntegrityState), nameof(Calm), nameof(CalmGlyph), nameof(CalmLabel) }) Changed(name);
        AppsChanged();
        UpdateNudge();
    }

    public bool Loaded => loaded;

    private string MemoryIntegrityNow() => system.Read(TuneScope.Machine, MemoryIntegrityKey, "Enabled")?.Text switch { "1" => "On", "0" => "Off", _ => "Windows decides" };

    // ---- Running a check ----

    /// <summary>Lent by the view, which alone can show a dialog: warns that the running screen flashes. Null to cancel, true for a still screen, false to animate.</summary>
    public Func<Task<bool?>>? AskFlash { get; set; }
    private bool asking;

    public async Task RunCheckAsync()
    {
        if (running || asking || disposed) return;
        if (NeedsFlashWarning && AskFlash is { } ask)
        {
            asking = true;
            bool? calm;
            try { calm = await ask(); }
            finally { asking = false; }
            if (calm is null || disposed) return;
            ChooseCalm(calm.Value);
        }
        Tab = LabTab.Check;
        SetActiveTest(-1);
        Running = true; Progress = 0; ProgressTitle = "Getting ready"; ProgressLeft = $"About {ExpectedSeconds} seconds";
        // Scoped to this check: disposed when it ends, and Dispose() only cancels it, so the two cannot dispose it twice or read a disposed token.
        using var cts = new CancellationTokenSource();
        checking = cts;
        var token = cts.Token;
        // The all-core test runs an above-normal thread on every core, which leaves a normal thread no time at all, so the page would freeze until it
        // ends. The page's thread only draws a few pixels a frame, so lifting it above the tests costs them next to nothing. Put back when the check ends.
        var uiPriority = Thread.CurrentThread.Priority;
        Thread.CurrentThread.Priority = ThreadPriority.Highest;
        try
        {
            var plan = await Task.Run(() => power.Read().Active.Name);
            var memory = MemoryIntegrityNow();
            var clock = Stopwatch.StartNew();
            var step = new Progress<ProbeStep>(s => ShowStep(s, clock));
            var runner = new ProbeRunner(ProbeProfile.Full);
            var metrics = await runner.RunAsync(step, token);
            var run = new ProbeRun(DateTimeOffset.Now, plan, memory, metrics, ProbeRunner.Method, runner.Busy, runner.OnBattery);
            await Task.Run(() => store.AddRun(run));
            pinned = null; // a new check starts over from the one before it
            Running = false;
            ShowRuns(store.Runs());
            log.Write(ActivityLevel.Success, ActivityArea.App, "Performance check finished", $"{plan}; memory integrity {memory.ToLowerInvariant()}; other programs used {run.Busy:0.#}% of the processor. " + string.Join(", ", metrics.Select(x => $"{x.Id} {ProbeRunner.Format(x.Value)}")));
            toasts.Show("lab-check", ToastKind.Success, "Check finished", hasBaseline ? Headline : "Change one thing and run it again to compare.");
        }
        catch (OperationCanceledException) { toasts.Show("lab-check", ToastKind.Info, "Check stopped", "Nothing was saved."); }
        catch (OutOfMemoryException)
        {
            toasts.Show("lab-check", ToastKind.Warning, "Not enough free memory for the check", "It needs about 400 MB free. Close some apps and try again.");
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Performance check could not finish", "Not enough free memory.");
        }
        // The button that starts this cannot catch anything itself, so every other failure ends here rather than closing the app.
        catch (Exception ex)
        {
            toasts.Show("lab-check", ToastKind.Warning, "The check could not finish", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Performance check could not finish", ex.ToString());
        }
        finally
        {
            Thread.CurrentThread.Priority = uiPriority;
            if (ReferenceEquals(checking, cts)) checking = null;
            Running = false; Progress = 0; SetActiveTest(-1);
        }
    }

    private void ShowStep(ProbeStep step, Stopwatch clock)
    {
        Progress = step.Fraction * 100;
        if (step.Line.StartsWith("Round", StringComparison.Ordinal)) SetActiveTest(0);
        else if (step.Line.StartsWith("  ", StringComparison.Ordinal))
        {
            // A test reports when it finishes, so the one running now is the next in line.
            var done = ProbeKinds.All.ToList().FindIndex(x => step.Line.TrimStart().StartsWith(x.Name + ":", StringComparison.Ordinal));
            if (done >= 0) SetActiveTest((done + 1) % ProbeKinds.All.Count);
        }
        else if (step.Line.StartsWith("Warm", StringComparison.Ordinal)) { SetActiveTest(-1); ProgressTitle = "Warming up"; }
        else if (step.Line.StartsWith("Getting", StringComparison.Ordinal)) { SetActiveTest(-1); ProgressTitle = "Getting ready"; }

        var round = step.Round > 0 ? $"Round {step.Round} of {step.Rounds} · " : "";
        // The first moments say little about the pace, so the guess starts from the plan and takes over from the real pace once a fifth is done.
        var left = step.Fraction >= 0.2 ? clock.Elapsed.TotalSeconds * (1 - step.Fraction) / step.Fraction : ExpectedSeconds * (1 - step.Fraction);
        ProgressLeft = round + (left < 3 ? "almost done" : $"about {Math.Ceiling(left):0} s left");
    }

    private void SetActiveTest(int index)
    {
        if (activeTest == index) return;
        activeTest = index;
        for (var i = 0; i < Chips.Count; i++) Chips[i].Active = i == index;
        Changed(nameof(CurrentTest)); Changed(nameof(Scene));
    }

    public void StopCheck() => checking?.Cancel();

    /// <summary>Which earlier check to compare the newest with. Lasts until the next check.</summary>
    public void CompareWith(ProbeRun run)
    {
        if (selectedBaseline?.Run.When == run.When) return;
        pinned = run.When;
        ShowRuns(runs);
        Tab = LabTab.Check;
    }

    private void ShowRuns(IReadOnlyList<ProbeRun> all)
    {
        runs = all;
        if (all.Count == 0)
        {
            Metrics.Reset([]); History.Reset([]); Baselines.Reset([]); Notices.Reset([]);
            ContextNow = ""; selectedBaseline = null; Headline = "";
            hasBaseline = false; pinned = null;
        }
        else
        {
            var latest = all[0];
            // Checks made by an older version of the tests measure differently, so they are listed but never compared.
            var comparable = all.Skip(1).Where(x => ProbeCompare.Comparable(x, latest)).ToList();
            var baseline = comparable.FirstOrDefault(x => x.When == pinned) ?? comparable.FirstOrDefault();
            var changes = baseline is null ? [] : ProbeCompare.Between(baseline, latest);
            // One scale for every bar, wide enough for the biggest move and comfortably wider than the wobble band, so the band never fills a side.
            var scale = Math.Max(10, changes.Count == 0 ? 0 : Math.Max(changes.Max(x => Math.Abs(x.Percent)) * 1.15, changes.Max(x => x.Needed) * 1.6));

            Metrics.Reset(latest.Metrics.Select(m => ProbeKinds.Find(m.Id) is { } kind ? new MetricRow(kind, m, changes.FirstOrDefault(c => c.Kind.Id == m.Id), baseline?.Metrics.FirstOrDefault(x => x.Id == m.Id), details, scale) : null).OfType<MetricRow>().ToList());
            ContextNow = Describe(latest, baseline);
            var choices = comparable.Select(x => new BaselineChoice(x, Describe(x, latest))).ToList();
            // The choice in force is set first: filling the list makes the picker report its own changes, and those must find it already settled.
            // Picking from the list only moves the choice in force; rebuilding the list under the open picker leaves it blank, so an unchanged list is kept.
            var same = Baselines.Count == choices.Count && Baselines.Zip(choices).All(p => p.First.Run.When == p.Second.Run.When && p.First.Label == p.Second.Label);
            if (same) choices = Baselines.ToList();
            selectedBaseline = choices.FirstOrDefault(x => x.Run.When == baseline?.When);
            if (!same) Baselines.Reset(choices);

            hasBaseline = baseline is not null;
            Verdict(latest, baseline, changes);
            Caveats(latest, baseline);
            History.Reset(all.Skip(1).Take(8).Select(x => new CheckHistoryRow(x, ProbeCompare.Comparable(x, latest), x.When == baseline?.When)).ToList());
        }
        foreach (var name in new[] { nameof(ResultVisibility), nameof(NoResultVisibility), nameof(HistoryCount), nameof(HistoryEmptyVisibility), nameof(HistoryListVisibility), nameof(RunText), nameof(SelectedBaseline), nameof(CompareVisibility), nameof(NoticesVisibility) }) Changed(name);
        AlertsChanged();
        UpdateNudge();
    }

    private static string Describe(ProbeRun run, ProbeRun? other)
    {
        var text = $"{When(run)} · {run.Plan}";
        return other is not null && other.MemoryIntegrity != run.MemoryIntegrity ? $"{text} · memory integrity {run.MemoryIntegrity.ToLowerInvariant()}" : text;
    }

    /// <summary>One line naming the result, for the toast when a check finishes, and whether the two checks ran under the same settings.</summary>
    private void Verdict(ProbeRun latest, ProbeRun? baseline, IReadOnlyList<ProbeChange> changes)
    {
        sameSettings = false;
        if (baseline is null) { Headline = "Starting point saved"; return; }
        sameSettings = baseline.Plan == latest.Plan && baseline.MemoryIntegrity == latest.MemoryIntegrity;
        if (changes.Any(x => x.Disturbed)) { Headline = "Can't compare fairly: other apps were busy"; return; }

        var better = changes.Where(x => x.Verdict == ProbeVerdict.Better).ToList(); var worse = changes.Where(x => x.Verdict == ProbeVerdict.Worse).ToList();
        if (better.Count == 0 && worse.Count == 0) Headline = "No clear difference";
        else if (worse.Count == 0) Headline = better.Count == 1 ? $"{better[0].Kind.Name} is {Math.Abs(better[0].Percent):0.#}% faster" : $"{better.Count} of {changes.Count} tests got faster";
        else if (better.Count == 0) Headline = worse.Count == 1 ? $"{worse[0].Kind.Name} is {Math.Abs(worse[0].Percent):0.#}% slower" : $"{worse.Count} of {changes.Count} tests got slower";
        else Headline = $"{better.Count} faster, {worse.Count} slower";
    }

    /// <summary>Reasons a pair of checks may not be a fair match, said in a line each.</summary>
    private void Caveats(ProbeRun latest, ProbeRun? baseline)
    {
        var notes = new List<string>();
        if (latest.Busy is > ProbeCompare.BusyLimit) notes.Add($"Other apps used {latest.Busy:0}% of the processor during this check, so no test is called faster or slower.");
        if (baseline?.Busy is > ProbeCompare.BusyLimit) notes.Add($"Other apps used {baseline.Busy:0}% of the processor during the earlier check, so no test is called faster or slower.");
        if (baseline is not null && latest.OnBattery != baseline.OnBattery && latest.OnBattery is not null && baseline.OnBattery is not null) notes.Add("One check ran on battery, the other plugged in.");
        else if (latest.OnBattery == true) notes.Add("Ran on battery, which slows the PC. Plug in for real numbers.");
        if (baseline is not null && sameSettings && Metrics.Any(x => x.Kind != ChangeKind.None)) notes.Add("Same settings, yet a test moved. Run again before trusting it.");
        Notices.Reset(notes);
    }

    /// <summary>After a setting changed, the newest check no longer describes this PC. Say so.</summary>
    private void UpdateNudge()
    {
        if (runs.Count == 0 || state is null) { Nudge = ""; return; }
        var latest = runs[0];
        var parts = new List<string>();
        if (latest.Plan != state.Active.Name) parts.Add($"Power plan is now {state.Active.Name}");
        if (latest.MemoryIntegrity != memoryIntegrity) parts.Add($"memory integrity is now {memoryIntegrity.ToLowerInvariant()}");
        Nudge = parts.Count == 0 ? "" : $"{string.Join(" and ", parts)}. Run again to see what it did.";
    }

    public async Task ClearHistoryAsync()
    {
        await Task.Run(store.ClearRuns);
        pinned = null;
        ShowRuns([]);
    }

    // ---- Power ----

    public async Task SwitchPowerAsync()
    {
        if (powerBusy || state is null) return;
        powerBusy = true; Changed(nameof(PowerButton)); Changed(nameof(PowerCanClick));
        var goBack = state.ActiveIsFast;
        try
        {
            var result = await Task.Run(() => goBack ? power.Restore() : power.Switch());
            toasts.Show("lab-power", result.Ok ? ToastKind.Success : ToastKind.Warning, goBack ? "Power plan changed back" : "Power plan changed", result.Message, goBack ? "" : "Check now", goBack ? null : () => RunCheckAsync(), 12);
            log.Write(result.Ok ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, goBack ? "Power plan put back" : "Power plan switched", result.Message);
        }
        // Includes the note on disk being unwritable (a read-only Lab folder), which used to escape and close the app.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            toasts.Show("lab-power", ToastKind.Warning, "The power plan could not be changed", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Power plan could not be changed", ex.ToString());
        }
        finally { powerBusy = false; await LoadAsync(); }
    }

    // ---- Apps ----

    public async Task RefreshAppsAsync()
    {
        // One read at a time: a change that arrives while one is under way asks for one more right after it, so the list ends up current and reads never pile up.
        if (refreshingApps) { appsDirty = true; return; }
        refreshingApps = true;
        try
        {
            do
            {
                appsDirty = false;
                var apps = await Task.Run(boost.List);
                if (disposed) return;
                ShowApps(apps);
                AppsChanged();
            }
            while (appsDirty && !disposed);
        }
        finally { refreshingApps = false; }
    }

    private void AppsChanged()
    {
        foreach (var name in new[] { nameof(AppsCount), nameof(AppsEmptyVisibility), nameof(AppsListVisibility), nameof(PutBackVisibility) }) Changed(name);
    }

    public async Task SetAppAsync(AppRow row, BoostLevel level)
    {
        var result = await Task.Run(() => boost.Set(row.App, level));
        toasts.Show("lab-app", result.Ok ? ToastKind.Success : ToastKind.Warning, result.Ok ? "Priority changed" : $"{row.Name} was not changed", result.Message, seconds: 8);
        if (result.Ok) log.Write(ActivityLevel.Info, ActivityArea.App, "App priority changed", result.Message);
        await RefreshAppsAsync();
    }

    public async Task PutBackAllAsync()
    {
        var running = await Task.Run(boost.List);
        var done = await Task.Run(() => boost.ResetAll(running));
        toasts.Show("lab-app", ToastKind.Success, done == 0 ? "Nothing to put back" : done == 1 ? "1 app put back" : $"{done} apps put back");
        await RefreshAppsAsync();
    }

    private void ShowApps(IReadOnlyList<AppProcess> apps)
    {
        var known = new Dictionary<(int, long), AppRow>();
        foreach (var row in Apps) known[(row.App.Id, row.App.StartTicks)] = row;
        var rows = apps.Select(a =>
        {
            // An app that was already listed keeps its row, which takes the latest title and memory, so a refresh moves nothing the person is looking at.
            if (known.TryGetValue((a.Id, a.StartTicks), out var same)) { same.Update(a, a.Priority, boost.IsChanged(a)); return same; }
            var row = new AppRow(a);
            row.Update(a.Priority, boost.IsChanged(a));
            return row;
        }).ToList();
        // A refresh of the running apps, not a new list: keep the person's place in it.
        Apps.Sync(rows, x => (x.App.Id, x.App.StartTicks));
    }

    private bool disposed;

    public void Dispose() { disposed = true; appsSubscription?.Dispose(); appsSubscription = null; checking?.Cancel(); }
}
