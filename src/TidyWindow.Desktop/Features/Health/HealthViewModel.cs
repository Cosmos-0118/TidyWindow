using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>One label and its value in a details card. Every row but the first has a hairline above it; codes (builds, addresses, versions) read in a monospace face.</summary>
public sealed class HealthFactRow(string label, string value, bool code, bool first)
{
    public string Label => label;
    public string Value => value;
    public bool IsCode => code;
    public Visibility CodeVisibility => code ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlainVisibility => code ? Visibility.Collapsed : Visibility.Visible;
    public Thickness Divider => first ? new Thickness(0) : new Thickness(0, 1, 0, 0);

    public static IReadOnlyList<HealthFactRow> From(IEnumerable<HealthFact> facts) => facts.Select((x, i) => new HealthFactRow(x.Label, x.Value, x.IsCode, i == 0)).ToList();

    /// <summary>The fact at a column, or null for an empty column.</summary>
    public static HealthFactRow? At(IReadOnlyList<HealthFactRow> facts, int index) => index < facts.Count ? facts[index] : null;
}

/// <summary>A word in the PC header with a dot for its state: "UEFI", "Secure Boot", "TPM 2.0".</summary>
public sealed class HealthChipRow(SecurityChip chip)
{
    public string Text => chip.Text;
    public Visibility GoodVisibility => chip.Tone == HealthTone.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => chip.Tone == HealthTone.Warn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MutedVisibility => chip.Tone == HealthTone.Neutral ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>One of the four headline numbers under the PC's name.</summary>
public sealed class QuickSpecRow(QuickSpec spec)
{
    public string Label => spec.Label;
    public string Value => spec.Value;
    public string Note => spec.Note;
    public Visibility NoteVisibility => spec.Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{spec.Label}: {spec.Value}" + (spec.Note.Length > 0 ? $", {spec.Note}" : "");
}

/// <summary>One battery in the details view: the answer first, then the facts behind it.</summary>
public sealed class BatteryDetailRow(BatteryReading reading, int number, int total) : ObservableState
{
    public BatteryReading Reading { get; } = reading;

    public string Title => total > 1 ? $"Battery {number} of {total}" : "Battery";
    public Visibility TitleVisibility => total > 1 ? Visibility.Visible : Visibility.Collapsed;
    public string Headline => Reading.HealthPercent is { } percent ? $"{HealthViewModel.Whole(percent)}% of its original capacity" : "Health unknown";
    public string StatusWord => HealthViewModel.GradeWord(Reading.Grade);
    public string Subline => Reading.Grade switch
    {
        BatteryGrade.Good => "This battery still holds most of the charge it had when it was new.",
        BatteryGrade.Fair => "This battery holds noticeably less than when it was new, so a full charge lasts a shorter time.",
        BatteryGrade.Worn => "This battery holds much less than when it was new. If its life between charges is a problem, a replacement will help.",
        _ => "This battery does not say how much it held when it was new, so its health cannot be worked out."
    };
    public Visibility GoodVisibility => Reading.Grade == BatteryGrade.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => Reading.Grade is BatteryGrade.Fair or BatteryGrade.Worn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MutedVisibility => Reading.Grade == BatteryGrade.Unknown ? Visibility.Visible : Visibility.Collapsed;
    public bool IsWarn => Reading.Grade is BatteryGrade.Fair or BatteryGrade.Worn;
    public double Percent => Reading.HealthPercent ?? 0;
    public string PercentLabel => Reading.HealthPercent is { } percent ? $"{HealthViewModel.Whole(percent)}%" : "";
    public string BarLabel => $"Health compared with when it was new ({StatusWord})";
    public Visibility BarVisibility => Reading.HealthPercent is null ? Visibility.Collapsed : Visibility.Visible;

    public IReadOnlyList<HealthFactRow> Facts { get; } = BuildFacts(reading);

    private static IReadOnlyList<HealthFactRow> BuildFacts(BatteryReading r)
    {
        string Capacity(long value) => value <= 0 ? "Not reported" : r.Relative ? $"{value:N0} (the battery's own units)" : $"{value:N0} mWh";
        var facts = new List<HealthFact>
        {
            new("Full charge", Capacity(r.FullChargeCapacity)),
            new("Design capacity", Capacity(r.DesignCapacity))
        };
        if (r is { HealthPercent: not null, WornCapacity: { } worn, WearPercent: { } wear })
            facts.Add(new("Lost to wear", (r.Relative ? $"{worn:N0}" : $"{worn:N0} mWh") + $" ({wear:0.#}%)"));
        facts.Add(new("Cycle count", r.CycleCount is { } cycles ? $"{cycles:N0}" : "Not reported"));
        if (r.Chemistry.Length > 0) facts.Add(new("Chemistry", r.Chemistry));
        if (r.Manufacturer.Length > 0) facts.Add(new("Manufacturer", r.Manufacturer));
        if (r.Name.Length > 0) facts.Add(new("Name", r.Name));
        return HealthFactRow.From(facts);
    }
}

/// <summary>The Battery card on the Health page: what it says, and whether it can be checked now.</summary>
public sealed class BatteryDeviceRow : ObservableState
{
    private readonly bool present;
    private bool busy, failed;
    private IReadOnlyList<BatteryReading>? readings;
    private DateTime? checkedAt;
    private string failure = "";

    public BatteryDeviceRow(bool present) => this.present = present;

    public string Title => "Battery";
    public string IconKind => "Battery";
    public bool IsPresent => present;
    public bool HasReading => readings is { Count: > 0 };

    private BatteryGrade Grade => BatteryReading.GradeFor(Combined);
    private double? Combined => readings is { Count: > 0 } ? BatteryReading.CombinedPercent(readings) : null;

    /// <summary>The word beside the title. State is always said in words, never by colour alone.</summary>
    public string StatusWord => !present ? "None found" : busy && !HasReading ? "Checking" : failed ? "Could not read" : !HasReading ? (checkedAt is null ? "Not checked" : "None found") : Combined is null ? "Unknown" : HealthViewModel.GradeWord(Grade);
    public Visibility GoodVisibility => HasReading && Grade == BatteryGrade.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => failed || HasReading && Grade is BatteryGrade.Fair or BatteryGrade.Worn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MutedVisibility => GoodVisibility == Visibility.Collapsed && WarnVisibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;

    public string Summary
    {
        get
        {
            if (!present) return "No battery in this PC.";
            if (failed) return failure;
            if (!HasReading) return checkedAt is null ? "Find out how much charge the battery can still hold compared with when it was new." : "Windows did not report a battery on this PC.";
            var when = checkedAt is { } at ? $" · checked {at:h:mm tt}" : "";
            if (Combined is null) return "This battery does not say how much it held when it was new, so its health cannot be worked out" + when;
            var usable = readings!.Where(x => x.HealthPercent is not null && !x.Relative).ToList();
            if (usable.Count == 0) return $"Holds {HealthViewModel.Whole(Combined.Value)}% of the charge it held when new{when}";
            var count = usable.Count > 1 ? $" across {usable.Count} batteries" : "";
            return $"Holds {usable.Sum(x => x.FullChargeCapacity):N0} of {usable.Sum(x => x.DesignCapacity):N0} mWh{count}{when}";
        }
    }

    public string PercentText => Combined is { } percent ? HealthViewModel.Whole(percent).ToString() : "";
    public double Percent => Combined ?? 0;
    public Visibility ResultVisibility => HasReading && Combined is not null && !busy ? Visibility.Visible : Visibility.Collapsed;

    public bool CanCheck => present && !busy;
    public Visibility ButtonVisibility => present ? Visibility.Visible : Visibility.Collapsed;
    public string ButtonText => busy ? "Checking…" : failed ? "Try again" : checkedAt is not null && HasReading ? "Check again" : "Get battery health";
    public Visibility BusyVisibility => busy ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>For the details view, where the card's summary line is not on screen: the reason the last check failed.</summary>
    public Visibility FailedVisibility => failed && !busy ? Visibility.Visible : Visibility.Collapsed;
    public string FailureText => failure;
    public Visibility DetailsLinkVisibility => HasReading && !busy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FooterVisibility => DetailsLinkVisibility;
    public string AutomationName => HasReading && Combined is { } p ? $"Battery health {HealthViewModel.Whole(p)} percent, {StatusWord}" : "Battery health";

    // ---- The card ----

    /// <summary>The big number on the card: the health percentage once checked, otherwise where things stand.</summary>
    public string Metric => !present ? "No battery" : busy && !HasReading ? "Checking…" : HasReading && Combined is { } p ? $"{HealthViewModel.Whole(p)}%"
        : failed ? "Could not read" : HasReading ? "Health unknown" : checkedAt is null ? "Not checked" : "None found";
    /// <summary>A plain sentence for a card with no numbers yet: not checked, failed, or no battery at all.</summary>
    public string MetricNote => !present ? "This PC runs on mains power." : failed ? failure : !HasReading ? Summary
        : Combined is null ? "This battery does not say how much it held when it was new." : "";
    public Visibility MetricNoteVisibility => MetricNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BarVisibility => ResultVisibility;
    public bool IsWarn => HasReading && Grade is BatteryGrade.Fair or BatteryGrade.Worn;
    /// <summary>The line under the name in the list: the health once checked, otherwise what clicking will do or why there is nothing to show.</summary>
    public string Line => HasReading && Combined is not null ? $"{Metric} of its original capacity" : MetricNote.Length > 0 ? MetricNote : Metric;
    /// <summary>A battery that has not been checked still opens: clicking it runs the check.</summary>
    public bool RowEnabled => present && !busy;
    /// <summary>The whole card opens the details once there is a reading to show.</summary>
    public bool CanOpen => HasReading && !busy;
    public string CardAutomationName => $"Battery, {StatusWord}. {Metric}." + (MetricNote.Length > 0 ? " " + MetricNote : "") + string.Concat(Stats.Select(x => $" {x.Label}: {x.Value}."));

    /// <summary>The numbers behind the percentage, as label-and-value columns.</summary>
    public IReadOnlyList<HealthFactRow> Stats
    {
        get
        {
            if (!HasReading || Combined is null || failed) return [];
            var usable = readings!.Where(x => x.HealthPercent is not null && !x.Relative).ToList();
            var stats = new List<HealthFact>();
            if (usable.Count > 0)
            {
                stats.Add(new("Full charge", $"{usable.Sum(x => x.FullChargeCapacity):N0} mWh"));
                stats.Add(new("Design", $"{usable.Sum(x => x.DesignCapacity):N0} mWh"));
            }
            if (readings!.Count == 1 && readings[0].CycleCount is { } cycles) stats.Add(new("Cycles", $"{cycles:N0}"));
            else if (readings!.Count > 1) stats.Add(new("Batteries", $"{readings.Count}"));
            if (stats.Count < 3 && checkedAt is { } at) stats.Add(new("Checked", $"{at:h:mm tt}"));
            return HealthFactRow.From(stats.Take(3));
        }
    }
    public HealthFactRow? Stat1 => HealthFactRow.At(Stats, 0);
    public HealthFactRow? Stat2 => HealthFactRow.At(Stats, 1);
    public HealthFactRow? Stat3 => HealthFactRow.At(Stats, 2);
    public Visibility StatsVisibility => Stats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public void Begin() { busy = true; Refresh(); }

    public void Succeed(IReadOnlyList<BatteryReading> result, DateTime at)
    {
        busy = false; failed = false; failure = ""; readings = result; checkedAt = at; Refresh();
    }

    public void Fail(string message, DateTime at)
    {
        busy = false; failed = true; failure = message; checkedAt = at; Refresh();
    }

    private void Refresh()
    {
        foreach (var name in new[]
        {
            nameof(HasReading), nameof(StatusWord), nameof(GoodVisibility), nameof(WarnVisibility), nameof(MutedVisibility), nameof(Summary), nameof(PercentText), nameof(Percent),
            nameof(ResultVisibility), nameof(CanCheck), nameof(ButtonText), nameof(BusyVisibility), nameof(FailedVisibility), nameof(FailureText), nameof(DetailsLinkVisibility), nameof(FooterVisibility), nameof(AutomationName),
            nameof(Metric), nameof(MetricNote), nameof(MetricNoteVisibility), nameof(BarVisibility), nameof(IsWarn), nameof(CanOpen), nameof(CardAutomationName),
            nameof(Stats), nameof(Stat1), nameof(Stat2), nameof(Stat3), nameof(StatsVisibility), nameof(Line), nameof(RowEnabled)
        }) Changed(name);
    }
}

/// <summary>One block of facts in a card's details: an optional heading, an optional usage bar, and the label and value rows.</summary>
public sealed class HealthGroupRow(HealthFactGroup group)
{
    public string Title => group.Title;
    public Visibility TitleVisibility => group.Title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<HealthFactRow> Facts { get; } = HealthFactRow.From(group.Facts);
    public double Percent => group.BarPercent ?? 0;
    public string BarLabel => group.BarLabel;
    public Visibility BarVisibility => group.BarPercent is null ? Visibility.Collapsed : Visibility.Visible;
    public string PercentLabel => group.BarPercent is { } percent ? $"{HealthViewModel.Whole(percent)}%" : "";
    /// <summary>A volume or memory over nine tenths full draws its bar in the warning colour (the label still says the number).</summary>
    public bool IsWarn => group.BarPercent >= 90;
    public string AutomationName => group.Title.Length > 0 ? group.Title + " facts" : "Facts";
}

/// <summary>One hardware card on the Health page, and its details. The words come from <see cref="HealthSections"/>; this only says what shows.</summary>
public sealed class HealthSectionRow(HealthSection first) : ObservableState
{
    private HealthSection section = first;

    public HealthSectionId Id => section.Id;
    public string Title => section.Title;
    public string IconKind => section.Id.ToString();

    /// <summary>The word beside the title. State is always said in words, never by colour alone.</summary>
    public string StatusWord => section.Status;
    public string Summary => section.Summary;
    public Visibility GoodVisibility => section.Tone == HealthTone.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => section.Tone == HealthTone.Warn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MutedVisibility => section.Tone == HealthTone.Neutral ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BarVisibility => section.BarPercent is null ? Visibility.Collapsed : Visibility.Visible;
    public double Percent => section.BarPercent ?? 0;
    public string BarLabel => section.BarLabel;
    public Visibility BarLabelVisibility => section.BarLabel.Length > 0 && section.BarPercent is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FooterVisibility => section.HasDetails ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => $"{Title}, {StatusWord}. {Summary}";
    public string DetailsAutomationName => $"View details about {Title}";

    // ---- The card ----

    public string Metric => section.Metric;
    public string MetricNote => section.MetricNote;
    public Visibility MetricNoteVisibility => section.MetricNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<HealthFactRow> Stats { get; private set; } = HealthFactRow.From(first.Stats);
    public HealthFactRow? Stat1 => HealthFactRow.At(Stats, 0);
    public HealthFactRow? Stat2 => HealthFactRow.At(Stats, 1);
    public HealthFactRow? Stat3 => HealthFactRow.At(Stats, 2);
    public Visibility StatsVisibility => Stats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool IsWarn => section.Tone == HealthTone.Warn;
    /// <summary>The line under the name in the list.</summary>
    public string Line => section.MetricNote.Length > 0 && section.Metric is "Not checked" or "Unavailable" or "Offline" ? section.MetricNote : section.Metric;
    public bool RowEnabled => section.HasDetails;
    /// <summary>The whole card opens the details when there are any.</summary>
    public bool CanOpen => section.HasDetails;
    public string CardAutomationName => $"{Title}, {StatusWord}. {Metric}." + (MetricNote.Length > 0 ? " " + MetricNote : "")
        + string.Concat(Stats.Select(x => $" {x.Label}: {x.Value}.")) + (section.HasDetails ? " Opens details." : "");

    public string Headline => section.Headline;
    public string Subline => section.Subline;
    public string Note => section.Note;
    public Visibility NoteVisibility => section.Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<HealthGroupRow> Groups { get; private set; } = first.Groups.Select(x => new HealthGroupRow(x)).ToList();

    public void Update(HealthSection next)
    {
        section = next;
        Groups = next.Groups.Select(x => new HealthGroupRow(x)).ToList();
        Stats = HealthFactRow.From(next.Stats);
        foreach (var name in new[]
        {
            nameof(Title), nameof(StatusWord), nameof(Summary), nameof(GoodVisibility), nameof(WarnVisibility), nameof(MutedVisibility), nameof(BarVisibility), nameof(Percent),
            nameof(BarLabel), nameof(BarLabelVisibility), nameof(FooterVisibility), nameof(AutomationName), nameof(DetailsAutomationName), nameof(Headline), nameof(Subline), nameof(Note),
            nameof(NoteVisibility), nameof(Groups), nameof(Metric), nameof(MetricNote), nameof(MetricNoteVisibility), nameof(IsWarn), nameof(CanOpen), nameof(CardAutomationName),
            nameof(Stats), nameof(Stat1), nameof(Stat2), nameof(Stat3), nameof(StatsVisibility), nameof(Line), nameof(RowEnabled)
        }) Changed(name);
    }
}

/// <summary>The glanceable header: which PC this is, what it runs, how it is protected, and the numbers people ask about first.</summary>
public sealed class PcSummaryRow(PcSummary summary, bool hasBattery)
{
    public string DeviceName => summary.DeviceName;
    public string ComputerName => summary.ComputerName;
    public Visibility ComputerNameVisibility => summary.ComputerName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OsVisibility => summary.OsLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string OsLine => summary.OsLine;
    public string UptimeText => summary.UptimeText;
    public Visibility UptimeVisibility => summary.UptimeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>A laptop outline when the firmware says portable or the PC has a battery; a monitor otherwise.</summary>
    public string DeviceIcon => summary.IsPortable || hasBattery ? "Laptop" : "Desktop";
    public IReadOnlyList<HealthChipRow> Security { get; } = summary.Security.Select(x => new HealthChipRow(x)).ToList();
    private readonly IReadOnlyList<HealthFactRow> about = HealthFactRow.From(summary.About);
    public HealthFactRow? About1 => HealthFactRow.At(about, 0);
    public HealthFactRow? About2 => HealthFactRow.At(about, 1);
    public HealthFactRow? About3 => HealthFactRow.At(about, 2);
    public HealthFactRow? About4 => HealthFactRow.At(about, 3);
    public Visibility AboutVisibility => about.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public QuickSpecRow Processor { get; } = new(summary.Specs[0]);
    public QuickSpecRow Memory { get; } = new(summary.Specs[1]);
    public QuickSpecRow Graphics { get; } = new(summary.Specs[2]);
    public QuickSpecRow Storage { get; } = new(summary.Specs[3]);
    public string AutomationName => HealthFormat.Join(summary.DeviceName, summary.ComputerName, summary.OsLine, summary.UptimeText);
}

public sealed class HealthViewModel : ObservableState, IDisposable
{
    private readonly IBatteryReader reader;
    private readonly ActivityLog log;
    private readonly Func<DateTime> now;
    private readonly HealthPageState page;
    private readonly CancellationTokenSource cancel = new();
    private readonly Dictionary<HealthSectionId, HealthSectionRow> rows;
    private IReadOnlyList<BatteryReading>? batteries;
    private readonly bool hasBattery;
    private bool disposed;

    public HealthViewModel(IBatteryReader reader, bool hasBattery, ActivityLog log, Func<DateTime>? now = null, ISystemInfoReader? system = null)
    {
        this.reader = reader; this.log = log; this.hasBattery = hasBattery; this.now = now ?? (() => DateTime.Now);
        page = new(system ?? new WindowsSystemInfoReader(), this.now);
        Battery = new BatteryDeviceRow(hasBattery);
        rows = page.Sections.ToDictionary(x => x.Id, x => new HealthSectionRow(x));
        Parts = [ProcessorRow, MemoryRow, GraphicsRow, StorageRow, Battery, NetworkRow, SystemRow];
        page.Changed += PageChanged;
        // The battery's own check shares the Refresh button: while it is busy, so is the button.
        Battery.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BatteryDeviceRow.BusyVisibility)) Changed(nameof(CanRefresh));
            if (e.PropertyName == nameof(BatteryDeviceRow.HasReading)) Changed(nameof(CanCopySection));
        };
    }

    /// <summary>The cards, one per part. The battery has its own check, so it has its own kind of card.</summary>
    public HealthSectionRow SystemRow => rows[HealthSectionId.System];
    public HealthSectionRow ProcessorRow => rows[HealthSectionId.Processor];
    public HealthSectionRow MemoryRow => rows[HealthSectionId.Memory];
    public HealthSectionRow GraphicsRow => rows[HealthSectionId.Graphics];
    public HealthSectionRow StorageRow => rows[HealthSectionId.Storage];
    public HealthSectionRow NetworkRow => rows[HealthSectionId.Network];
    public BatteryDeviceRow Battery { get; }
    /// <summary>The list on the overview: one row per part, in reading order.</summary>
    public IReadOnlyList<object> Parts { get; }
    public BulkObservableCollection<BatteryDetailRow> Batteries { get; } = new();

    public static int Whole(double percent) => (int)Math.Round(percent, MidpointRounding.AwayFromZero);

    public static string GradeWord(BatteryGrade grade) => grade switch { BatteryGrade.Good => "Good", BatteryGrade.Fair => "Fair", BatteryGrade.Worn => "Worn", _ => "Unknown" };

    // ---- The PC at a glance ----

    public PcSummaryRow? Summary { get; private set; }
    public Visibility SummaryVisibility => Summary is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility LoadingVisibility => page.IsBusy && Summary is null ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The cards show once the first read is over, whatever it found; until then a skeleton holds their place.</summary>
    public Visibility ContentVisibility => LoadingVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    public string CheckedText => page.IsBusy ? "Checking…" : page.Snapshot is { } snapshot ? $"Checked {snapshot.TakenAt:h:mm tt}" : "";
    public Visibility CheckedVisibility => CheckedText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BusyVisibility => page.IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FailureVisibility => page.Failure is null ? Visibility.Collapsed : Visibility.Visible;
    public string FailureText => page.Failure ?? "";

    public bool CanRefresh => !page.IsBusy && Battery.BusyVisibility != Visibility.Visible;
    public string RefreshText => page.IsBusy ? "Refreshing…" : "Refresh";
    public bool CanCopy => page.Snapshot is not null;

    // ---- Which part of the page is showing ----

    public bool ShowingDetails => page.Open is not null;
    public Visibility ListVisibility => page.Open is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DetailsVisibility => page.Open is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility BatteryDetailsVisibility => page.Open == HealthSectionId.Battery ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SectionDetailsVisibility => page.Open is { } open && open != HealthSectionId.Battery ? Visibility.Visible : Visibility.Collapsed;
    public string DetailsTitle => page.Open is { } open ? HealthSections.TitleOf(open) : "";
    public string DetailsIcon => page.Open is { } open ? open.ToString() : "";

    // What the (i) beside the details title says: the open part's own note, or for the battery what its numbers mean.
    private bool BatteryOpen => page.Open == HealthSectionId.Battery;
    public string DetailsInfoHeading => BatteryOpen ? "About battery health" : "";
    public string DetailsInfoSummary => BatteryOpen ? "Health is what the battery holds now when full, divided by what it held when it was new. It is the battery's own estimate, and it moves a little with temperature and with how recently it was fully charged and run down." : "";
    public string DetailsInfoSectionNote => BatteryOpen ? "About 80% is where makers usually call a battery worn. Some loss is normal, and it comes on slowly. A cycle is one full charge's worth of use, spread over any number of top-ups. Not every battery reports one." : "";
    public string DetailsInfoNote => BatteryOpen ? "Checking only reads from the battery. Nothing changes, and no administrator permission is needed." : Selected?.Note ?? "";

    /// <summary>The card whose details show, or null for the list or the battery (which has its own details).</summary>
    public HealthSectionRow? Selected => page.Open is { } open && rows.TryGetValue(open, out var row) ? row : null;

    public void OpenSection(HealthSectionId id) => page.OpenSection(id, id == HealthSectionId.Battery ? Battery.HasReading : rows[id].FooterVisibility == Visibility.Visible);

    public void OpenBattery() => OpenSection(HealthSectionId.Battery);

    /// <summary>Back to the list of cards. Also what opening Overview's Health tab does.</summary>
    public void ShowDevices() => page.Back();

    private void PageChanged()
    {
        if (disposed) return;
        foreach (var section in page.Sections) rows[section.Id].Update(section);
        Summary = page.Summary is { } summary ? new PcSummaryRow(summary, hasBattery) : null;
        foreach (var name in new[]
        {
            nameof(Summary), nameof(SummaryVisibility), nameof(LoadingVisibility), nameof(ContentVisibility), nameof(CheckedText), nameof(CheckedVisibility), nameof(BusyVisibility), nameof(FailureVisibility),
            nameof(FailureText), nameof(CanRefresh), nameof(RefreshText), nameof(CanCopy), nameof(CanCopySection), nameof(ShowingDetails), nameof(ListVisibility), nameof(DetailsVisibility),
            nameof(BatteryDetailsVisibility), nameof(SectionDetailsVisibility), nameof(DetailsTitle), nameof(Selected),
            nameof(DetailsInfoHeading), nameof(DetailsInfoSummary), nameof(DetailsInfoSectionNote), nameof(DetailsInfoNote)
        }) Changed(name);
    }

    // ---- Reading ----

    /// <summary>The first read, when the Health tab opens. Later opens show what was read; Refresh reads again.</summary>
    public Task EnsureLoadedAsync() => ReadAsync(() => page.EnsureLoadedAsync(cancel.Token));

    /// <summary>Reads everything again, battery included when this PC has one. A second request while one runs is ignored.</summary>
    public async Task RefreshAsync()
    {
        if (!CanRefresh) return;
        await Task.WhenAll(ReadAsync(() => page.RefreshAsync(cancel.Token)), Battery.CanCheck ? CheckBatteryAsync() : Task.CompletedTask);
    }

    private async Task ReadAsync(Func<Task> read)
    {
        try { await read(); }
        catch (OperationCanceledException) { return; }
        if (!disposed && page.Failure is { } failure) log.Write(ActivityLevel.Warning, ActivityArea.App, "This PC's details could not be read", failure);
    }

    /// <summary>The text Copy specs puts on the clipboard. Null until something has been read.</summary>
    public string? CopyText() => page.CopyText(batteries);

    public bool CanCopySection => CopySectionText() is not null;
    /// <summary>The open part on its own, for the details view's Copy button. Null when nothing with details is open.</summary>
    public string? CopySectionText() => page.Open switch
    {
        HealthSectionId.Battery => batteries is { Count: > 0 } readings ? SystemSummaryFormatter.Section(HealthSections.Battery(readings)) : null,
        { } open when page.Section(open) is { HasDetails: true } section => SystemSummaryFormatter.Section(section),
        _ => null
    };

    /// <summary>The check behind both the card's button and the details view's. A second request while one runs is ignored.</summary>
    public async Task CheckBatteryAsync()
    {
        if (!Battery.CanCheck) return;
        Battery.Begin();
        try
        {
            var result = await Task.Run(reader.Read);
            if (disposed) return;
            batteries = result;
            Batteries.Reset(result.Select((x, i) => new BatteryDetailRow(x, i + 1, result.Count)).ToList());
            Battery.Succeed(result, now());
            // A reading that leaves the person on the battery's details with nothing to show would be a dead end.
            if (result.Count == 0 && page.Open == HealthSectionId.Battery) ShowDevices();
        }
        // Anything at all: this runs from a click, so an unexpected failure must show on the card and in Logs instead of ending the process.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (disposed) return;
            Battery.Fail(ex is InvalidOperationException ? ex.Message : "The battery could not be read. " + ex.Message, now());
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Battery health could not be read", ex.ToString());
        }
    }

    public void Dispose()
    {
        disposed = true;
        page.Changed -= PageChanged;
        cancel.Cancel();
        cancel.Dispose();
    }
}
