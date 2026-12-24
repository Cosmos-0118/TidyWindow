using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>One thing the check found, with the fix for it.</summary>
public sealed class FixAdviceRow(FixRow fix, FixScanResult result, bool needed) : ObservableState
{
    private bool resolved;
    private bool checking;
    private IReadOnlyList<StartupFact>? facts;

    public FixRow Fix { get; } = fix;
    public FixScanResult Result { get; } = result;
    /// <summary>True for something that is wrong, false for something that is only worth a look.</summary>
    public bool Needed { get; } = needed;

    private IReadOnlyList<FixFinding> Shown => Needed ? Result.Problems : Result.Maybes;
    public string Title => Shown.Count > 0 ? Shown[0].Text : "";
    /// <summary>Whether there is a repair to run. When there is not, the row says what the person can do instead of offering a button that would change nothing.</summary>
    public bool CanRepair => Result.CanRepair;
    public Visibility CanRepairVisibility => CanRepair ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HowToVisibility => CanRepair ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>The row's short heading; the finding itself is the line under it.</summary>
    public string Area => Fix.Item.DisplayArea();
    public Visibility RunVisibility => CanRepair ? IdleVisibility : Visibility.Collapsed;

    /// <summary>What the details popover lists: everything else the same check found, what the person can do, and what the fix does.</summary>
    public IReadOnlyList<StartupFact> Facts => facts ??= BuildFacts();
    private List<StartupFact> BuildFacts()
    {
        var list = new List<StartupFact>();
        if (Shown.Count > 1) list.Add(new(L.Get("fixes.checkup_also_found"), string.Join("\n", Shown.Skip(1).Select(x => x.Text)), false));
        if (Result.Advice.Count > 0) list.Add(new(L.Get("fixes.checkup_what_you_can_do"), string.Join("\n", Result.Advice), false));
        list.Add(new(L.Get("fixes.checkup_matching_fix"), Fix.Name + "\n" + Fix.Summary, false));
        return list;
    }

    public string Glyph => Fix.Glyph;

    /// <summary>The fix ran and a new look found nothing wrong any more.</summary>
    public bool Resolved { get => resolved; set { if (Set(ref resolved, value)) NotifyAllChanged(); } }
    public bool Checking { get => checking; set { if (Set(ref checking, value)) NotifyAllChanged(); } }

    public Visibility AdminVisibility => Fix.AdminVisibility;
    public Visibility CarefulVisibility => Fix.CarefulVisibility;
    public Visibility ResolvedVisibility => resolved ? Visibility.Visible : Visibility.Collapsed;
    public bool IsWorking => Fix.Busy || checking;
    public bool IsWaiting => Fix.Queued;
    public Visibility WorkingVisibility => IsWorking ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdleVisibility => IsWorking || resolved ? Visibility.Collapsed : Visibility.Visible;
    public string WorkingText => checking ? L.Get("fixes.checkup_looking_again") : Fix.BusyStatusText;
    public bool CanRun => !IsWorking && !resolved;
    public string RunText => Needed ? L.Get("fixes.checkup_fix_it") : L.Get("common.run");
    public string RunName => L.Format("fixes.run_2", ("name", Fix.Name));
    public string DetailsName => L.Format("fixes.details_for", ("name", Fix.Name));
    public string IgnoreName => L.Format("fixes.checkup_ignore_name", ("title", Title));

    /// <summary>The fix this row stands for moved on in the queue.</summary>
    public void FixChanged() => NotifyAllChanged();
    public override string ToString() => $"{Area}. {Title}";
}

/// <summary>Something a person may notice, in their own words, with its icon and the search that finds the fixes for it.</summary>
public sealed class FixSymptom(string key, string icon, string query) : ObservableState
{
    public string Icon => icon;
    public string Text => L.Get(key);
    public string Query => query;
}

/// <summary>
/// The page's first tab: looks for problems by itself with checks that only read, names the ones it finds in plain words and offers the fix for
/// each with the right options ticked. Most people do not know which fix they need; this tells them.
/// </summary>
public sealed class FixCheckupViewModel : ObservableState, IDisposable
{
    private readonly IReadOnlyDictionary<string, FixRow> fixes;
    private readonly FixScanner scanner;
    private readonly FixIgnoreStore ignored;
    private readonly Dictionary<string, FixScanResult> results = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? stop;
    private DateTimeOffset? checkedAt;
    private bool scanning;
    private bool failed;
    private bool fineOpen;
    private int done;

    public FixCheckupViewModel(IReadOnlyList<FixRow> all, FixScanner scanner, FixIgnoreStore ignored)
    {
        fixes = all.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        this.scanner = scanner; this.ignored = ignored;
    }

    public BulkObservableCollection<FixAdviceRow> Needed { get; } = new();
    public BulkObservableCollection<FixAdviceRow> WorthALook { get; } = new();

    /// <summary>Twelve, so the grid ends on a full line whether it is two, three or four across.</summary>
    public IReadOnlyList<FixSymptom> Symptoms { get; } =
    [
        new("fixes.symptom_no_internet", "WifiOff", "internet problems"), new("fixes.symptom_slow_internet", "Gauge", "slow internet"),
        new("fixes.symptom_no_sound", "VolumeOff", "no sound"), new("fixes.symptom_bluetooth", "Bluetooth", "bluetooth"),
        new("fixes.symptom_printer", "Printer", "printer"), new("fixes.symptom_usb", "Usb", "usb"),
        new("fixes.symptom_updates", "Refresh", "windows update fails"), new("fixes.symptom_apps", "AppWindow", "app will not open"),
        new("fixes.symptom_explorer", "FolderOpen", "file explorer slow"), new("fixes.symptom_start", "Taskbar", "start menu taskbar"),
        new("fixes.symptom_sleep", "Moon", "sleep wakes"), new("fixes.symptom_crashes", "Bug", "random crashes")
    ];

    // ---- State ----

    public bool Scanning { get => scanning; private set { if (Set(ref scanning, value)) StateChanged(); } }
    public bool HasResult => checkedAt is not null;
    private int Open => Needed.Count(x => !x.Resolved);
    /// <summary>The number on the tab; nothing while there is nothing to fix.</summary>
    public string OpenCount => Open.ToString("N0", L.Culture);
    public Visibility OpenCountVisibility => Open > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The first check is running, so there is nothing to show yet. A later one leaves the last answer up and only moves the toolbar.</summary>
    public bool FirstLook => scanning && !HasResult;
    public Visibility FirstLookVisibility => FirstLook ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoAnswerVisibility => !scanning && !HasResult ? Visibility.Visible : Visibility.Collapsed;
    public string NoAnswerTitle => failed ? L.Get("fixes.checkup_could_not_check") : L.Get("fixes.checkup_not_checked_yet");
    public Visibility AnswerVisibility => HasResult ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SymptomsVisibility => FirstLook ? Visibility.Collapsed : Visibility.Visible;
    public string ProgressText => L.Format("fixes.checkup_progress", ("done", done.ToString("N0", L.Culture)), ("total", scanner.Covered.Count.ToString("N0", L.Culture)));

    // The toolbar beside the search box.
    public string ToolbarText => scanning ? HasResult ? ProgressText : ""
        : failed && HasResult ? L.Get("fixes.checkup_could_not_check")
        : HasResult ? L.Format("fixes.checkup_checked_at", ("time", checkedAt!.Value.ToLocalTime().ToString("t", L.Culture))) : "";
    public bool CanScan => !scanning;
    public string ScanText => scanning ? L.Get("fixes.checkup_checking_short") : HasResult ? L.Get("fixes.checkup_check_again") : L.Get("fixes.checkup_check_now");

    public Visibility NeededVisibility => Needed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WorthALookVisibility => WorthALook.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Rows that "Fix all" would run now.</summary>
    public IReadOnlyList<FixAdviceRow> Runnable => Needed.Where(x => x.CanRun && x.CanRepair).ToList();
    public Visibility FixAllVisibility => !scanning && Runnable.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    public string FixAllText => L.Format("fixes.checkup_fix_all", ("count", Runnable.Count.ToString("N0", L.Culture)));

    private FixAdvice Advice => FixAdvice.From(results.Values, ignored.Contains);
    public string FineTitle => Open == 0 ? L.Get("fixes.checkup_nothing_wrong") : L.Plural("fixes.checkup_fine", Advice.Fine.Count);
    public string FineSub => L.Plural("fixes.checkup_covered", results.Count);
    public IReadOnlyList<string> FineNames => Advice.Fine.Select(x => x.Item.DisplayArea()).ToList();
    public string UnknownText => Advice.Unknown is { Count: > 0 } unknown ? L.Format("fixes.checkup_unknown", ("names", string.Join(", ", unknown.Select(x => x.Item.DisplayArea())))) : "";
    public Visibility UnknownVisibility => UnknownText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IgnoredVisibility => ignored.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool FineOpen { get => fineOpen; set => Set(ref fineOpen, value); }

    private void StateChanged() => NotifyAllChanged();

    // ---- Checking ----

    /// <summary>The first look, when the page is opened. Later ones are asked for.</summary>
    public Task EnsureScannedAsync() => HasResult || scanning ? Task.CompletedTask : ScanAsync();

    public async Task ScanAsync()
    {
        if (scanning) return;
        using var source = stop = new CancellationTokenSource();
        done = 0; failed = false;
        Scanning = true;
        // Progress<T> comes back on the interface thread, one fix at a time, so the bar moves while the checks run side by side.
        var progress = new Progress<FixScanResult>(_ => { if (!scanning) return; done++; Changed(nameof(ProgressText)); Changed(nameof(ToolbarText)); });
        try
        {
            var found = await Task.Run(() => scanner.RunAsync(progress, source.Token), source.Token);
            results.Clear();
            foreach (var result in found) results[result.Item.Id] = result;
            checkedAt = DateTimeOffset.Now;
            Show(keepResolved: false);
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { failed = true; }
        finally { stop = null; Scanning = false; StateChanged(); }
    }

    private void Show(bool keepResolved)
    {
        var advice = Advice;
        Needed.Reset(Rows(advice.Needed, Needed, needed: true, keepResolved));
        WorthALook.Reset(Rows(advice.WorthALook, WorthALook, needed: false, keepResolved: false));
        foreach (var row in fixes.Values) row.SetAdvice(advice.Needed.FirstOrDefault(x => x.Item.Id == row.Id)?.Problems[0].Text ?? "");
        StateChanged();
    }

    // A row whose answer did not change stays the same row, so the list does not blink; one that was just repaired stays, ticked off, until the next scan.
    private List<FixAdviceRow> Rows(IReadOnlyList<FixScanResult> wanted, IReadOnlyList<FixAdviceRow> now, bool needed, bool keepResolved)
    {
        var list = new List<FixAdviceRow>();
        if (keepResolved)
            foreach (var row in now) if (row.Resolved || wanted.Any(x => x.Item.Id == row.Fix.Id)) list.Add(row.Resolved || ReferenceEquals(row.Result, results[row.Fix.Id]) ? row : New(wanted.First(x => x.Item.Id == row.Fix.Id)));
        foreach (var result in wanted) if (!list.Any(x => x.Fix.Id == result.Item.Id)) list.Add(now.FirstOrDefault(x => !x.Resolved && ReferenceEquals(x.Result, result)) ?? New(result));
        return list;
        FixAdviceRow New(FixScanResult result) => new(fixes[result.Item.Id], result, needed);
    }

    /// <summary>Ticks the options that deal with what was found, so the person does not have to know which ones they are.</summary>
    public static void Prepare(FixAdviceRow row) => row.Fix.UseOptions(row.Result.Options);

    /// <summary>A fix moved on in the queue. When one has finished, its own check looks again, so the list says what is true now.</summary>
    public void FixesMoved(IReadOnlyList<FixRow> finished)
    {
        foreach (var row in Needed.Concat(WorthALook)) if (row.Fix.Busy || finished.Contains(row.Fix)) row.FixChanged();
        Changed(nameof(FixAllVisibility)); Changed(nameof(FixAllText));
        foreach (var fix in finished) _ = LookAgainAsync(fix);
    }

    private async Task LookAgainAsync(FixRow fix)
    {
        if (!HasResult || scanning || !results.ContainsKey(fix.Id)) return;
        var row = Needed.Concat(WorthALook).FirstOrDefault(x => x.Fix.Id == fix.Id);
        if (row is not null) row.Checking = true;
        try
        {
            var result = await Task.Run(() => scanner.CheckAsync(fix.Item, CancellationToken.None));
            if (scanning) return;
            // A check that cannot tell this time does not turn a known problem into a solved one.
            if (result.Answered) results[fix.Id] = result;
            if (row is { Needed: true } && result.Answered && !result.HasProblem) row.Resolved = true;
        }
        catch (InvalidOperationException) { }
        finally { if (row is not null) row.Checking = false; }
        Show(keepResolved: true);
    }

    /// <summary>Does not mention these things again.</summary>
    public void Ignore(FixAdviceRow row)
    {
        ignored.Add(row.Fix.Item, row.Needed ? row.Result.Problems : row.Result.Maybes);
        Show(keepResolved: true);
    }

    public void ShowIgnored() { ignored.Clear(); if (HasResult) Show(keepResolved: true); }

    public void Dispose() => stop?.Cancel();
}
