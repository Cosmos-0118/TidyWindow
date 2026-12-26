using System.Diagnostics;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>One action with its button, what happened the last time it ran, and whether the thing it fixes is running now.</summary>
/// <param name="fix">For an action that runs a fix from the Fixes catalog: that fix, so the page can show the exact commands before anything starts.</param>
public sealed class UnstickRow(UnstickAction action, bool hasHint, FixItem? fix = null) : ObservableState
{
    private bool busy, active, expanded, good, showGroup;
    private string result = "", took = "", lastDetail = "";
    private LocalizableText? resultKey;
    private IReadOnlyList<DrawerLine>? lines;
    private IReadOnlyList<SearchField>? searchFields;

    public UnstickAction Action { get; } = action;
    public string Name => Action.DisplayName();
    /// <summary>The symptom in one line, so a person can find their problem without opening anything.</summary>
    public string Symptom => Action.DisplayWhenBrief();
    public string When => Action.DisplayWhen();
    public string Glyph => char.ConvertFromUtf32(int.Parse(Action.Glyph, System.Globalization.NumberStyles.HexNumber));
    public bool Admin => Action.Admin;
    public Visibility AdminVisibility => Admin ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Action.DisplayButton()}: {Name}";
    public string DetailsName => L.Format("unstick.details_for", ("name", Name));

    /// <summary>The tab this action lives on, shown beside it while a search lists actions from every tab.</summary>
    public string GroupText => UnstickViewModel.TabName(Action.Group);
    public Visibility GroupVisibility => showGroup ? Visibility.Visible : Visibility.Collapsed;
    public void ShowGroup(bool value) { if (showGroup == value) return; showGroup = value; Changed(nameof(GroupVisibility)); }

    /// <summary>What a search looks in, heaviest first: the name, then the symptom, then what it does and the programs it closes.</summary>
    public IReadOnlyList<SearchField> SearchFields => searchFields ??=
    [
        new(Name, 4), new(Action.Id.Replace('-', ' '), 2), new(When, 2), new(Action.DisplayDoes(), 1.2), new(Action.DisplayNotice(), 0.8),
        new(string.Join(' ', Action.Targets), 1), new(GroupText, 0.8), new(UnstickViewModel.SectionTitle(Action.Group), 0.6)
    ];

    public bool CanRun => !busy;
    public string ButtonText => busy ? L.Get("unstick.running") : Action.DisplayButton();
    public bool Busy { get => busy; set { if (Set(ref busy, value)) { Changed(nameof(CanRun)); Changed(nameof(ButtonText)); Changed(nameof(ResultVisibility)); } } }

    /// <summary>Whether the programs this action closes are running now, so the person can see if anything is there to unstick.</summary>
    public string Hint => !hasHint ? "" : active ? L.Get("unstick.running_now") : L.Get("unstick.not_running");
    public Visibility HintVisibility => hasHint ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActiveVisibility => hasHint && active ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdleVisibility => hasHint && !active ? Visibility.Visible : Visibility.Collapsed;
    public void SetActive(bool value) { if (Set(ref active, value, nameof(Hint))) { Changed(nameof(ActiveVisibility)); Changed(nameof(IdleVisibility)); } }

    public string Result => resultKey?.Render() ?? result;
    public string Took => took;
    public Visibility ResultVisibility => result.Length > 0 && !busy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GoodVisibility => good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => good ? Visibility.Collapsed : Visibility.Visible;

    public void Finished(ActionResult outcome, TimeSpan elapsed, DateTime when)
    {
        result = outcome.Message; resultKey = outcome.MessageKey; good = outcome.Ok;
        took = (outcome.Ok ? L.Get("unstick.done_in") : L.Get("unstick.stopped_after")) + (elapsed.TotalSeconds < 0.1 ? L.Get("unstick.under_0_1_s") : $"{elapsed.TotalSeconds:0.0} s") + $" · {when:h:mm tt}";
        // What the run did is kept with the row, so opening it shows the same account that went to Logs.
        lastDetail = outcome.Detail;
        lines = null;
        foreach (var name in new[] { nameof(Result), nameof(Took), nameof(ResultVisibility), nameof(GoodVisibility), nameof(WarnVisibility), nameof(Lines) }) Changed(name);
    }

    // The lines and search text are built once, so a new language has to build them again.
    protected override void Relocalize()
    {
        lines = null;
        searchFields = null;
        base.Relocalize();
    }

    public bool Expanded => expanded;
    public void ToggleDetails() { expanded = !expanded; Changed(nameof(Expanded)); }

    /// <summary>What the opened row says: what you will see when it runs, how long it takes, and how the last run went. Everything it does is in the full version.</summary>
    public IReadOnlyList<DrawerLine> Lines => lines ??= BuildLines();

    private List<DrawerLine> BuildLines()
    {
        var list = new List<DrawerLine>
        {
            new("Eye", DrawerTone.Muted, L.Format("unstick.line_notice", ("text", Action.DisplayNoticeBrief())), L.Format("drawer.label", ("label", L.Get("unstick.you_will_notice")), ("text", Action.DisplayNotice()))),
            new("Clock", DrawerTone.Muted, L.Format("drawer.label", ("label", L.Get("unstick.how_long")), ("text", Action.DisplaySpeed()))),
            new("Magnifier", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("unstick.when")), ("text", Action.DisplayWhen()))),
            new("Wrench", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("unstick.what_it_does")), ("text", Action.DisplayDoes())))
        };
        list.Add(new("Shield", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("unstick.needs")), ("text", Admin ? L.Get("unstick.administrator_permission_once_granted_the") : L.Get("unstick.nothing_special_it_runs_as_you_and_never")))));
        if (result.Length > 0)
        {
            string Ran(string text) => good ? L.Format("unstick.line_worked", ("text", text)) : L.Format("unstick.line_failed", ("text", text));
            list.Add(new(good ? "CircleCheck" : "Warning", good ? DrawerTone.Good : DrawerTone.Warn, Ran(good ? took : Result), Ran(string.Join("\n", new[] { took, Result, lastDetail }.Where(x => x.Length > 0)))));
        }
        // A fix-backed action runs reviewed commands from the Fixes catalog; they are shown whole, so nothing runs that the page did not say.
        if (fix is not null)
            list.Add(new("Terminal", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("unstick.commands")),
                ("text", "\n" + string.Join("\n", FixPlan.Build(fix, FixPlan.DefaultOptions(fix)).Select((step, i) => $"{i + 1}. {FixPlan.Describe(step)}")))), Code: true));
        return list;
    }
}

/// <summary>A titled list of actions. The heading and note only show for the search results; for a tab they are in the page's (i) note instead.</summary>
public sealed record UnstickSection(string Title, string Note, IReadOnlyList<UnstickRow> Rows, bool ShowHeader = false)
{
    public Visibility HeaderVisibility => ShowHeader ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class UnstickViewModel : ObservableState, IDisposable
{
    private readonly UnstickRunner runner;
    private readonly ActivityLog log;
    private readonly ToastCenter toasts;
    private readonly CancellationTokenSource lifetime = new();
    // One administrator action at a time: they share the helper, and a second permission prompt would be confusing.
    private readonly SemaphoreSlim adminTurn = new(1, 1);
    private readonly IReadOnlyList<UnstickRow> rows;
    private UnstickGroup tab = UnstickGroup.Desktop;
    private string query = "";
    private IReadOnlyList<UnstickRow> matches = [];
    private IReadOnlyList<UnstickSection> shown = [];

    private readonly IProcessMonitor? processMonitor;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private IDisposable? processSubscription;
    private bool pageActive;

    public UnstickViewModel(UnstickRunner runner, ActivityLog log, ToastCenter toasts, IReadOnlyList<FixItem>? catalog = null, IProcessMonitor? processMonitor = null)
    {
        this.runner = runner; this.log = log; this.toasts = toasts; this.processMonitor = processMonitor;
        catalog ??= FixCatalog.Load();
        rows = UnstickCatalog.All.Where(runner.Available)
            .Select(x => new UnstickRow(x, x.Targets.Count > 0, x.FixId is null ? null : catalog.FirstOrDefault(f => f.Id.Equals(x.FixId, StringComparison.OrdinalIgnoreCase)))).ToList();
        Sections = BuildSections();
        Rebuild();
    }

    private List<UnstickSection> BuildSections() =>
        Groups.Select(g => new UnstickSection(SectionTitle(g), SectionNote(g), rows.Where(r => r.Action.Group == g).ToList())).Where(s => s.Rows.Count > 0).ToList();

    protected override void Relocalize()
    {
        Sections = BuildSections();
        Rebuild();
        base.Relocalize();
    }

    private static readonly UnstickGroup[] Groups = [UnstickGroup.Desktop, UnstickGroup.Input, UnstickGroup.Network, UnstickGroup.Hardware];

    public static string TabName(UnstickGroup group) => group switch { UnstickGroup.Desktop => L.Get("unstick.desktop"), UnstickGroup.Input => L.Get("unstick.typing"), UnstickGroup.Network => L.Get("unstick.network"), _ => L.Get("unstick.hardware") };

    public static string SectionTitle(UnstickGroup group) => group switch
    {
        UnstickGroup.Desktop => L.Get("unstick.desktop_and_taskbar"),
        UnstickGroup.Input => L.Get("unstick.typing_clipboard_and_pop_ups"),
        UnstickGroup.Network => L.Get("unstick.network_and_developer"),
        _ => L.Get("unstick.hardware_and_services_administrator")
    };

    private static string SectionNote(UnstickGroup group) => group switch
    {
        UnstickGroup.Desktop => L.Get("unstick.when_the_taskbar_start_search_or_the"),
        UnstickGroup.Input => L.Get("unstick.when_keys_copy_and_paste_screenshots"),
        UnstickGroup.Network => L.Get("unstick.quick_kicks_for_dns_and_the_linux"),
        _ => L.Get("unstick.these_restart_a_windows_service_which")
    };

    /// <summary>The open tab's heading and description, for the page's (i) note.</summary>
    public string TabTitle => SectionTitle(tab);
    public string TabNote => SectionNote(tab);

    /// <summary>Every group with something in it, whatever tab is open. The close guard looks here for an action still running.</summary>
    public IReadOnlyList<UnstickSection> Sections { get; private set; }

    /// <summary>What the page lists now: the open tab's group, or, while searching, one list of the best matches from every tab.</summary>
    public IReadOnlyList<UnstickSection> Shown { get => shown; private set => Set(ref shown, value); }

    // While searching, each tab's number is how many of its actions match, so the tabs show where the answers are.
    private bool Searching => !SmartSearch.IsEmpty(query);
    public string DesktopCount => Count(UnstickGroup.Desktop);
    public string InputCount => Count(UnstickGroup.Input);
    public string NetworkCount => Count(UnstickGroup.Network);
    public string HardwareCount => Count(UnstickGroup.Hardware);
    private string Count(UnstickGroup group) => (Searching ? matches : rows).Count(x => x.Action.Group == group).ToString("N0");

    public Visibility EmptyVisibility => Searching && matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string EmptyTitle => L.Get("unstick.no_matches");
    public string EmptyText => L.Get("unstick.every_tab_was_searched_try_a_different");

    public string Query { get => query; set { if (Set(ref query, value ?? "")) Rebuild(); } }
    public UnstickGroup Tab { get => tab; set { if (Set(ref tab, value)) Rebuild(); } }

    private void Rebuild()
    {
        var searching = Searching;
        matches = searching ? SmartSearch.Rank(rows, query, x => x.SearchFields) : [];
        foreach (var row in rows) row.ShowGroup(searching);
        if (searching)
            Shown = matches.Count == 0 ? [] : [new UnstickSection(L.Get("unstick.matches_in_every_tab"), L.Plural("unstick.actions_match_best_match_first_the", matches.Count, ("count", matches.Count.ToString("N0", L.Culture)), ("trim", query.Trim())), matches, ShowHeader: true)];
        else
            Shown = Sections.Where(s => s.Rows.Count > 0 && s.Rows[0].Action.Group == tab).ToList();
        foreach (var name in new[] { nameof(DesktopCount), nameof(InputCount), nameof(NetworkCount), nameof(HardwareCount), nameof(EmptyVisibility), nameof(TabTitle), nameof(TabNote) }) Changed(name);
    }

    public string FooterNote => L.Get("unstick.these_run_the_moment_you_press_them_and");

    /// <summary>Looks at which of the programs are running now. Cheap enough to do each time the page opens.</summary>
    public async Task LoadAsync()
    {
        if (lifetime.IsCancellationRequested) return;
        var targets = rows.Where(x => x.Action.Targets.Count > 0).ToList();
        // One look at what is running answers every row, instead of one look per row.
        var states = await Task.Run(() => runner.ActiveStates([.. targets.Select(x => x.Action)])).ConfigureAwait(true);
        for (var i = 0; i < targets.Count; i++) targets[i].SetActive(states[i]);
    }

    /// <summary>The page is shown or hidden. While it is shown, a program that starts or stops updates its "Running now" / "Not running" hint by itself.</summary>
    public void SetPageActive(bool active)
    {
        if (pageActive == active) return;
        pageActive = active;
        processSubscription?.Dispose();
        processSubscription = null;
        if (!active)
        {
            processMonitor?.WatchPids(this, []);
            return;
        }
        if (processMonitor is null || lifetime.IsCancellationRequested) return;
        processSubscription = processMonitor.Subscribe(snapshot => ui?.TryEnqueue(() => { if (pageActive && !lifetime.IsCancellationRequested) ApplySnapshot(snapshot); }));
        _ = LoadAsync();
    }

    /// <summary>Sets every hint from a look at what runs in this session, and asks the monitor to say the moment one of the running programs closes.</summary>
    internal void ApplySnapshot(ProcessSnapshot snapshot)
    {
        var session = snapshot.Processes.FirstOrDefault(x => x.Pid == Environment.ProcessId)?.SessionId ?? -1;
        var names = snapshot.NamesInSession(session);
        var watch = new HashSet<int>();
        foreach (var row in rows.Where(x => x.Action.Targets.Count > 0))
        {
            var active = row.Action.Targets.Any(x => names.Contains(ProcessSnapshot.ProgramName(x)));
            row.SetActive(active);
            if (active) foreach (var pid in snapshot.Processes.Where(p => p.SessionId == session && row.Action.Targets.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).Select(p => p.Pid)) watch.Add(pid);
        }
        processMonitor?.WatchPids(this, watch.Take(64).ToList());
    }

    public async Task RunAsync(UnstickRow row)
    {
        if (row.Busy || lifetime.IsCancellationRequested) return;
        row.Busy = true;
        var clock = Stopwatch.StartNew();
        ActionResult result;
        var waited = false;
        // A fix-backed action is logged as it starts by the fix itself, with its commands; saying it twice would only be noise.
        if (row.Action.FixId is null)
            log.Write(ActivityLevel.Info, ActivityArea.App, $"Unstick started: {row.Action.Name}",
                $"What it does: {row.Action.Does}\nYou will notice: {row.Action.Notice}\nRuns as you, without administrator permission.");
        try
        {
            if (row.Admin) { await adminTurn.WaitAsync(lifetime.Token).ConfigureAwait(true); waited = true; clock.Restart(); }
            result = await Task.Run(() => runner.RunAsync(row.Action.Id, lifetime.Token)).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            row.Busy = false;
            log.Write(ActivityLevel.Warning, ActivityArea.App, $"Unstick stopped: {row.Action.Name}", "TidyWindow was closing, so it was stopped before it finished.");
            return;
        }
        catch (Exception ex) { result = new(false, ex.Message, L.Get("unstick.it_stopped_with_an_unexpected_error") + ex); }
        finally { if (waited) adminTurn.Release(); }
        clock.Stop();
        row.Busy = false;
        row.Finished(result, clock.Elapsed, DateTime.Now);
        var detail = result.Message + "\n" + L.Format("unstick.took_seconds", ("seconds", clock.Elapsed.TotalSeconds < 0.1 ? L.Get("unstick.under_0_1") : clock.Elapsed.TotalSeconds.ToString("0.0", L.Culture)));
        if (result.Detail.Length > 0) detail += L.Get("unstick.what_it_did") + result.Detail;
        log.Write(result.Ok ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, result.Ok ? $"Unstick finished: {row.Action.Name}" : $"Unstick did not finish: {row.Action.Name}",
            $"{result.Message}\nTook {clock.Elapsed.TotalSeconds:0.0} s." + (result.Detail.Length > 0 ? "\n\nWhat it did:\n" + result.Detail : ""));
        toasts.Show("unstick-" + row.Action.Id, result.Ok ? ToastKind.Success : ToastKind.Warning, result.Ok ? row.Name : L.Format("unstick.did_not_finish", ("name", row.Name)), ToastCenter.Flat(result.MessageKey?.Render() ?? result.Message), seconds: result.Ok ? 5 : 8);
        if (row.Action.Targets.Count > 0) row.SetActive(await Task.Run(() => runner.IsActive(row.Action)).ConfigureAwait(true));
    }

    // Neither is disposed: a cancelled token source and a semaphore nobody takes a wait handle from hold no OS resources, and an admin action still running on shutdown must be able to Release() in its finally.
    public void Dispose()
    {
        processSubscription?.Dispose();
        processSubscription = null;
        lifetime.Cancel();
    }
}
