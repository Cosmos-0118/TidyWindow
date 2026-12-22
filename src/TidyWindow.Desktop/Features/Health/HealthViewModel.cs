using System.Globalization;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>One label and its value in a details card. Every row but the first has a hairline above it; codes (builds, addresses, versions) read in a monospace face.</summary>
public sealed class HealthFactRow : ObservableState
{
    private string value;
    private readonly string label;
    private readonly bool code, first;

    public HealthFactRow(string label, string value, bool code, bool first)
    {
        this.label = label; this.value = value; this.code = code; this.first = first;
    }

    public string Label => label;
    public string Value => value;
    public bool IsCode => code;
    public Visibility CodeVisibility => code ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlainVisibility => code ? Visibility.Collapsed : Visibility.Visible;
    public Thickness Divider => first ? new Thickness(0) : new Thickness(0, 1, 0, 0);

    /// <summary>Shows a new value. Nothing is raised when it is the same text, so a live tick that changed nothing redraws nothing and a selection in the text survives it.</summary>
    public void UpdateValue(string next)
    {
        if (string.Equals(value, next, StringComparison.Ordinal)) return;
        value = next;
        Changed(nameof(Value));
    }

    public static IReadOnlyList<HealthFactRow> From(IEnumerable<HealthFact> facts) => facts.Select((x, i) => new HealthFactRow(x.Label, x.Value, x.IsCode, i == 0)).ToList();

    /// <summary>
    /// Brings the rows up to date with newer facts in place. Only when the facts are the same ones (same count, same labels) are the values changed and true answered;
    /// otherwise nothing is touched and the caller replaces the rows.
    /// </summary>
    public static bool Sync(IReadOnlyList<HealthFactRow> rows, IReadOnlyList<HealthFact> next)
    {
        if (rows.Count != next.Count) return false;
        for (var i = 0; i < rows.Count; i++) if (!string.Equals(rows[i].label, next[i].Label, StringComparison.Ordinal)) return false;
        for (var i = 0; i < rows.Count; i++) rows[i].UpdateValue(next[i].Value);
        return true;
    }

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
    public BatteryReading Reading { get; private set; } = reading;

    public string Title => total > 1 ? L.Format("health.battery_of", ("number", number), ("total", total)) : L.Get("health.battery");
    public Visibility TitleVisibility => total > 1 ? Visibility.Visible : Visibility.Collapsed;
    public string Headline => Reading.HealthPercent is { } percent ? L.Format("health.of_its_original_capacity", ("whole", HealthViewModel.Whole(percent))) : L.Get("health.health_unknown");
    public string StatusWord => HealthViewModel.GradeWord(Reading.Grade);
    public string Subline => Reading.Grade switch
    {
        BatteryGrade.Good => L.Get("health.this_battery_still_holds_most_of_the"),
        BatteryGrade.Fair => L.Get("health.this_battery_holds_noticeably_less_than"),
        BatteryGrade.Worn => L.Get("health.this_battery_holds_much_less_than_when_it"),
        _ => L.Get("health.this_battery_does_not_say_how_much_it")
    };
    public Visibility GoodVisibility => Reading.Grade == BatteryGrade.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => Reading.Grade is BatteryGrade.Fair or BatteryGrade.Worn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MutedVisibility => Reading.Grade == BatteryGrade.Unknown ? Visibility.Visible : Visibility.Collapsed;
    public bool IsWarn => Reading.Grade is BatteryGrade.Fair or BatteryGrade.Worn;
    public double Percent => Reading.HealthPercent ?? 0;
    public string PercentLabel => Reading.HealthPercent is { } percent ? $"{HealthViewModel.Whole(percent)}%" : "";
    public string BarLabel => L.Format("health.health_compared_with_when_it_was_new", ("statusWord", StatusWord));
    public Visibility BarVisibility => Reading.HealthPercent is null ? Visibility.Collapsed : Visibility.Visible;

    public IReadOnlyList<HealthFactRow> Facts { get; private set; } = HealthFactRow.From(FactsOf(reading));

    /// <summary>
    /// A newer reading of the same battery, as a live tick brings: the status, charge, power and voltage change in place, and nothing is raised for what stayed the same. If
    /// the facts are not the same ones, they are replaced.
    /// </summary>
    public void Update(BatteryReading next)
    {
        var old = Reading;
        Reading = next;
        var facts = FactsOf(next);
        if (!HealthFactRow.Sync(Facts, facts)) { Facts = HealthFactRow.From(facts); Changed(nameof(Facts)); }
        // Health is about the battery itself, so a live reading leaves it alone; a full check that found a different one says so.
        if (old.HealthPercent == next.HealthPercent && old.Grade == next.Grade) return;
        foreach (var name in new[] { nameof(Headline), nameof(StatusWord), nameof(Subline), nameof(GoodVisibility), nameof(WarnVisibility), nameof(MutedVisibility), nameof(IsWarn), nameof(Percent), nameof(PercentLabel), nameof(BarLabel), nameof(BarVisibility) }) Changed(name);
    }

    private static List<HealthFact> FactsOf(BatteryReading r)
    {
        string Capacity(long value) => value <= 0 ? L.Get("health.not_reported") : r.Relative ? L.Format("health.the_batterys_own_units", ("value", value.ToString("N0", L.Culture))) : L.Format("health.mwh", ("value", value.ToString("N0", L.Culture)));
        var facts = new List<HealthFact>
        {
            new(L.Get("health.full_charge"), Capacity(r.FullChargeCapacity)),
            new(L.Get("health.design_capacity"), Capacity(r.DesignCapacity))
        };
        if (r is { HealthPercent: not null, WornCapacity: { } worn, WearPercent: { } wear })
            facts.Add(new(L.Get("health.lost_to_wear"), (r.Relative ? $"{worn:N0}" : L.Format("health.mwh_2", ("worn", worn.ToString("N0", L.Culture)))) + $" ({wear:0.#}%)"));
        facts.Add(new(L.Get("health.cycle_count"), r.CycleCount is { } cycles ? $"{cycles:N0}" : L.Get("health.not_reported")));
        if (r.Chemistry.Length > 0) facts.Add(new(L.Get("health.chemistry"), r.Chemistry));
        if (r.Manufacturer.Length > 0) facts.Add(new(L.Get("health.manufacturer"), r.Manufacturer));
        if (r.Name.Length > 0) facts.Add(new(L.Get("common.name"), r.Name));
        if (r.ManufactureDate.Length > 0) facts.Add(new(L.Get("health.manufactured"), r.ManufactureDate));
        if (r.PowerStateText.Length > 0) facts.Add(new(L.Get("common.status"), r.PowerStateLabel));
        if (r.ChargePercent is { } charge) facts.Add(new(L.Get("health.charge"), $"{HealthViewModel.Whole(charge)}%"));
        if (r.PowerRateText.Length > 0) facts.Add(new(L.Get("health.power"), r.PowerRateText));
        if (r.VoltageText.Length > 0) facts.Add(new(L.Get("health.voltage"), r.VoltageText));
        return facts;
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
    private string lastLine = "";

    public BatteryDeviceRow(bool present) => this.present = present;

    /// <summary>The check is running now.</summary>
    public bool IsBusy => busy;

    /// <summary>No check has finished yet, so the first time the page opens is the time to run one.</summary>
    public bool NeverChecked => present && !busy && checkedAt is null;

    public string Title => L.Get("health.battery");
    public string IconKind => "Battery";
    public bool IsPresent => present;
    public bool HasReading => readings is { Count: > 0 };

    private BatteryGrade Grade => BatteryReading.GradeFor(Combined);
    private double? Combined => readings is { Count: > 0 } ? BatteryReading.CombinedPercent(readings) : null;

    /// <summary>The word beside the title. State is always said in words, never by colour alone.</summary>
    public string StatusWord => !present ? L.Get("health.none_found") : busy && !HasReading ? L.Get("health.checking") : failed ? L.Get("health.could_not_read") : !HasReading ? (checkedAt is null ? L.Get("health.not_checked") : L.Get("health.none_found")) : Combined is null ? L.Get("common.unknown") : HealthViewModel.GradeWord(Grade);
    public Visibility GoodVisibility => HasReading && Grade == BatteryGrade.Good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnVisibility => failed || HasReading && Grade is BatteryGrade.Fair or BatteryGrade.Worn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MutedVisibility => GoodVisibility == Visibility.Collapsed && WarnVisibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;

    public string Summary
    {
        get
        {
            if (!present) return L.Get("health.no_battery_in_this_pc");
            if (failed) return failure;
            if (!HasReading) return checkedAt is null ? L.Get("health.find_out_how_much_charge_the_battery_can") : L.Get("health.windows_did_not_report_a_battery_on_this");
            var when = checkedAt is { } at ? L.Format("health.checked", ("at", at.ToString("h:mm tt", L.Culture))) : "";
            if (Combined is null) return L.Get("health.this_battery_does_not_say_how_much_it_2") + when;
            var usable = readings!.Where(x => x.HealthPercent is not null && !x.Relative).ToList();
            if (usable.Count == 0) return L.Format("health.holds_of_the_charge_it_held_when_new", ("whole", HealthViewModel.Whole(Combined.Value)), ("when", when));
            var count = usable.Count > 1 ? L.Format("health.across_batteries", ("count", usable.Count)) : "";
            return L.Format("health.holds_of_mwh", ("sum", (usable.Sum(x => x.FullChargeCapacity)).ToString("N0", L.Culture)), ("sum2", (usable.Sum(x => x.DesignCapacity)).ToString("N0", L.Culture)), ("count", count), ("when", when));
        }
    }

    public string PercentText => Combined is { } percent ? HealthViewModel.Whole(percent).ToString() : "";
    public double Percent => Combined ?? 0;
    public Visibility ResultVisibility => HasReading && Combined is not null && !busy ? Visibility.Visible : Visibility.Collapsed;

    public bool CanCheck => present && !busy;
    public Visibility ButtonVisibility => present ? Visibility.Visible : Visibility.Collapsed;
    public string ButtonText => busy ? L.Get("health.checking_2") : failed ? L.Get("common.try_again") : checkedAt is not null && HasReading ? L.Get("health.check_again") : L.Get("health.get_battery_health");
    public Visibility BusyVisibility => busy ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>For the details view, where the card's summary line is not on screen: the reason the last check failed.</summary>
    public Visibility FailedVisibility => failed && !busy ? Visibility.Visible : Visibility.Collapsed;
    public string FailureText => failure;
    public Visibility DetailsLinkVisibility => HasReading && !busy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FooterVisibility => DetailsLinkVisibility;
    public string AutomationName => HasReading && Combined is { } p ? L.Format("health.battery_health_percent", ("whole", HealthViewModel.Whole(p)), ("statusWord", StatusWord)) : L.Get("health.battery_health");

    // ---- The card ----

    /// <summary>The big number on the card: the health percentage once checked, otherwise where things stand.</summary>
    public string Metric => !present ? L.Get("health.no_battery") : busy && !HasReading ? L.Get("health.checking_2") : HasReading && Combined is { } p ? $"{HealthViewModel.Whole(p)}%"
        : failed ? L.Get("health.could_not_read") : HasReading ? L.Get("health.health_unknown") : checkedAt is null ? L.Get("health.not_checked") : L.Get("health.none_found");
    /// <summary>A plain sentence for a card with no numbers yet: not checked, failed, or no battery at all.</summary>
    public string MetricNote => !present ? L.Get("health.this_pc_runs_on_mains_power") : failed ? failure : !HasReading ? Summary
        : Combined is null ? L.Get("health.this_battery_does_not_say_how_much_it_3") : "";
    public Visibility MetricNoteVisibility => MetricNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BarVisibility => ResultVisibility;
    public bool IsWarn => HasReading && Grade is BatteryGrade.Fair or BatteryGrade.Worn;
    /// <summary>The line under the name in the list: the health once checked, otherwise what clicking will do or why there is nothing to show.</summary>
    public string Line => HasReading && Combined is not null ? L.Format("health.of_its_original_capacity_2", ("metric", Metric)) + (LiveText.Length > 0 ? " · " + LiveText : "") : MetricNote.Length > 0 ? MetricNote : Metric;

    /// <summary>What the battery is doing now: "Charging 42.5 W", "Discharging 11.4 W", or "Plugged in (88%)". "" when it does not say.</summary>
    public string LiveText
    {
        get
        {
            if (!HasReading || failed) return "";
            var reading = readings!.FirstOrDefault(x => x.PowerStateText.Length > 0);
            if (reading is null) return "";
            var (state, shown) = (reading.PowerStateText, reading.PowerStateLabel);
            // Watts are only known for batteries that count in milliwatt-hours; the rest say what they are doing without a number.
            var rates = readings!.Where(x => !x.Relative && x.RateMilliwatts is not null).Select(x => x.RateMilliwatts!.Value).ToList();
            var watts = rates.Sum() / 1000.0;
            var size = Math.Abs(watts).ToString("0.0", CultureInfo.InvariantCulture);
            if (rates.Count > 0 && state == "Charging" && watts > 0) return L.Format("health.charging_w", ("size", size));
            if (rates.Count > 0 && state is "Discharging" or "Critical" && watts < 0) return $"{shown} {size} W";
            var measured = readings!.Where(x => x.ChargePercent is not null).ToList();
            var full = measured.Sum(x => (double)x.FullChargeCapacity);
            return measured.Count > 0 && full > 0 ? $"{shown} ({HealthViewModel.Whole(Math.Min(100, measured.Sum(x => (double)x.CurrentCapacity!.Value) / full * 100))}%)" : shown;
        }
    }

    /// <summary>A newer reading of the batteries already checked, from a live tick. Only the list's line can move with it, and it is raised only when its words changed.</summary>
    public void UpdateLive(IReadOnlyList<BatteryReading> next)
    {
        if (!HasReading || busy) return;
        readings = next;
        var line = Line;
        if (string.Equals(line, lastLine, StringComparison.Ordinal)) return;
        lastLine = line;
        Changed(nameof(Line));
    }
    /// <summary>A battery that has not been checked still opens: clicking it runs the check.</summary>
    public bool RowEnabled => present && !busy;
    /// <summary>The whole card opens the details once there is a reading to show.</summary>
    public bool CanOpen => HasReading && !busy;
    public string CardAutomationName => L.Format("health.battery_2", ("statusWord", StatusWord), ("metric", Metric)) + (MetricNote.Length > 0 ? " " + MetricNote : "") + string.Concat(Stats.Select(x => $" {x.Label}: {x.Value}."));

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
                stats.Add(new(L.Get("health.full_charge"), L.Format("health.mwh_3", ("sum", (usable.Sum(x => x.FullChargeCapacity)).ToString("N0", L.Culture)))));
                stats.Add(new(L.Get("health.design"), L.Format("health.mwh_3", ("sum", (usable.Sum(x => x.DesignCapacity)).ToString("N0", L.Culture)))));
            }
            if (readings!.Count == 1 && readings[0].CycleCount is { } cycles) stats.Add(new(L.Get("health.cycles"), $"{cycles:N0}"));
            else if (readings!.Count > 1) stats.Add(new(L.Get("health.batteries"), $"{readings.Count}"));
            if (stats.Count < 3 && checkedAt is { } at) stats.Add(new(L.Get("health.checked_2"), $"{at:h:mm tt}"));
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
        lastLine = Line;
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
public sealed class HealthGroupRow : ObservableState
{
    private HealthFactGroup group;

    public HealthGroupRow(HealthFactGroup group)
    {
        this.group = group;
        Facts = HealthFactRow.From(group.Facts);
    }

    public string Title => group.Title;
    public Visibility TitleVisibility => group.Title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<HealthFactRow> Facts { get; }
    public double Percent => group.BarPercent ?? 0;
    public string BarLabel => group.BarLabel;
    public Visibility BarVisibility => group.BarPercent is null ? Visibility.Collapsed : Visibility.Visible;
    public string PercentLabel => group.BarPercent is { } percent ? $"{HealthViewModel.Whole(percent)}%" : "";
    /// <summary>A volume or memory over nine tenths full draws its bar in the warning colour (the label still says the number).</summary>
    public bool IsWarn => group.BarPercent >= 90;
    public string AutomationName => group.Title.Length > 0 ? group.Title + " facts" : L.Get("health.facts");

    /// <summary>
    /// Takes newer numbers for the same block in place: the bar and each value change, and only what really changed is raised. False, with nothing changed, when it is
    /// not the same block (another title, a bar that came or went, other facts), so the caller replaces it.
    /// </summary>
    public bool TryUpdate(HealthFactGroup next)
    {
        if (group.Title != next.Title || (group.BarPercent is null) != (next.BarPercent is null)) return false;
        if (!HealthFactRow.Sync(Facts, next.Facts)) return false;
        var old = group;
        group = next;
        if (old.BarPercent != next.BarPercent)
        {
            Changed(nameof(Percent));
            if (HealthViewModel.Whole(old.BarPercent ?? 0) != HealthViewModel.Whole(next.BarPercent ?? 0)) Changed(nameof(PercentLabel));
            if ((old.BarPercent >= 90) != (next.BarPercent >= 90)) Changed(nameof(IsWarn));
        }
        if (old.BarLabel != next.BarLabel) Changed(nameof(BarLabel));
        return true;
    }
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
    public string DetailsAutomationName => L.Format("health.view_details_about", ("title", Title));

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
    public string Line => section.ListLine.Length > 0 ? section.ListLine : section.MetricNote.Length > 0 && (section.Metric == L.Get("health.not_checked") || section.Metric == L.Get("health.unavailable") || section.Metric == L.Get("health.offline")) ? section.MetricNote : section.Metric;
    public bool RowEnabled => section.HasDetails;
    /// <summary>The whole card opens the details when there are any.</summary>
    public bool CanOpen => section.HasDetails;
    public string CardAutomationName => $"{Title}, {StatusWord}. {Metric}." + (MetricNote.Length > 0 ? " " + MetricNote : "")
        + string.Concat(Stats.Select(x => $" {x.Label}: {x.Value}.")) + (section.HasDetails ? L.Get("health.opens_details") : "");

    public string Headline => section.Headline;
    public string Subline => section.Subline;
    public string Note => section.Note;
    public Visibility NoteVisibility => section.Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<HealthGroupRow> Groups { get; private set; } = first.Groups.Select(x => new HealthGroupRow(x)).ToList();

    /// <summary>
    /// Shows a newer version of the card. Facts, stats and bars change in place, so a live tick redraws only the values that moved and leaves a selection in the text
    /// alone; the lists are replaced only when the card's structure changed (a different set of groups or facts). Only properties whose value changed are raised.
    /// </summary>
    public void Update(HealthSection next)
    {
        var old = section;
        section = next;
        var names = new HashSet<string>();
        void When(bool changed, params string[] these) { if (changed) foreach (var name in these) names.Add(name); }

        When(old.Title != next.Title, nameof(Title), nameof(AutomationName), nameof(DetailsAutomationName), nameof(CardAutomationName));
        When(old.Status != next.Status, nameof(StatusWord), nameof(AutomationName), nameof(CardAutomationName));
        When(old.Summary != next.Summary, nameof(Summary), nameof(AutomationName));
        When(old.Tone != next.Tone, nameof(GoodVisibility), nameof(WarnVisibility), nameof(MutedVisibility), nameof(IsWarn));
        When(old.BarPercent != next.BarPercent, nameof(BarVisibility), nameof(Percent), nameof(BarLabelVisibility));
        When(old.BarLabel != next.BarLabel, nameof(BarLabel), nameof(BarLabelVisibility));
        When(old.HasDetails != next.HasDetails, nameof(FooterVisibility), nameof(CanOpen), nameof(RowEnabled), nameof(CardAutomationName));
        When(old.Headline != next.Headline, nameof(Headline));
        When(old.Subline != next.Subline, nameof(Subline));
        When(old.Note != next.Note, nameof(Note), nameof(NoteVisibility));
        When(old.Metric != next.Metric, nameof(Metric), nameof(Line), nameof(CardAutomationName));
        When(old.MetricNote != next.MetricNote, nameof(MetricNote), nameof(MetricNoteVisibility), nameof(Line), nameof(CardAutomationName));
        When(old.ListLine != next.ListLine, nameof(Line));

        var statsBefore = Stats.Select(x => x.Value).ToList();
        if (!HealthFactRow.Sync(Stats, next.Stats))
        {
            Stats = HealthFactRow.From(next.Stats);
            When(true, nameof(Stats), nameof(Stat1), nameof(Stat2), nameof(Stat3), nameof(StatsVisibility), nameof(CardAutomationName));
        }
        else When(!statsBefore.SequenceEqual(Stats.Select(x => x.Value)), nameof(CardAutomationName));

        var same = Groups.Count == next.Groups.Count;
        for (var i = 0; same && i < Groups.Count; i++) same = Groups[i].TryUpdate(next.Groups[i]);
        if (!same)
        {
            Groups = next.Groups.Select(x => new HealthGroupRow(x)).ToList();
            When(true, nameof(Groups));
        }
        foreach (var name in names) Changed(name);
    }
}

/// <summary>The glanceable header: which PC this is, what it runs, how it is protected, and the numbers people ask about first.</summary>
public sealed class PcSummaryRow : ObservableState
{
    private PcSummary summary;
    private readonly bool hasBattery;
    private IReadOnlyList<HealthFactRow> about;

    public PcSummaryRow(PcSummary summary, bool hasBattery)
    {
        this.summary = summary; this.hasBattery = hasBattery;
        about = HealthFactRow.From(summary.About);
        Security = summary.Security.Select(x => new HealthChipRow(x)).ToList();
        Processor = new(summary.Specs[0]); Memory = new(summary.Specs[1]); Graphics = new(summary.Specs[2]); Storage = new(summary.Specs[3]);
    }

    public string DeviceName => summary.DeviceName;
    public string ComputerName => summary.ComputerName;
    public Visibility ComputerNameVisibility => summary.ComputerName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OsVisibility => summary.OsLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string OsLine => summary.OsLine;
    public string UptimeText => summary.UptimeText;
    public Visibility UptimeVisibility => summary.UptimeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>A laptop outline when the firmware says portable or the PC has a battery; a monitor otherwise.</summary>
    public string DeviceIcon => summary.IsPortable || hasBattery ? "Laptop" : "Desktop";
    public IReadOnlyList<HealthChipRow> Security { get; }
    public HealthFactRow? About1 => HealthFactRow.At(about, 0);
    public HealthFactRow? About2 => HealthFactRow.At(about, 1);
    public HealthFactRow? About3 => HealthFactRow.At(about, 2);
    public HealthFactRow? About4 => HealthFactRow.At(about, 3);
    public Visibility AboutVisibility => about.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public QuickSpecRow Processor { get; }
    public QuickSpecRow Memory { get; }
    public QuickSpecRow Graphics { get; }
    public QuickSpecRow Storage { get; }
    public string AutomationName => HealthFormat.Join(summary.DeviceName, summary.ComputerName, summary.OsLine, summary.UptimeText);

    /// <summary>A newer header of the same PC, from a live tick: the uptime moves, and nothing else about it does. Only what changed is raised.</summary>
    public void Update(PcSummary next)
    {
        var old = summary;
        summary = next;
        if (!HealthFactRow.Sync(about, next.About))
        {
            about = HealthFactRow.From(next.About);
            foreach (var name in new[] { nameof(About1), nameof(About2), nameof(About3), nameof(About4), nameof(AboutVisibility) }) Changed(name);
        }
        if (old.UptimeText == next.UptimeText) return;
        Changed(nameof(UptimeText)); Changed(nameof(UptimeVisibility)); Changed(nameof(AutomationName));
    }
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

    // ---- Live numbers: everything below runs only while live updates are enabled, which the window allows only while this page is on screen ----
    private const int TickMilliseconds = 2000, FirstTickMilliseconds = 700, StorageEveryTicks = 3;
    private readonly ILiveBatteryReader? liveBattery;
    private readonly CpuLoadSampler cpuSampler = new();
    private readonly NetworkLiveSampler networkSampler = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? timer;
    private PcSummary? summarySource;
    private bool live, liveFailureLogged;
    private int sampling, storageCountdown;

    public HealthViewModel(IBatteryReader reader, bool hasBattery, ActivityLog log, Func<DateTime>? now = null, ISystemInfoReader? system = null)
    {
        this.reader = reader; this.log = log; this.hasBattery = hasBattery; this.now = now ?? (() => DateTime.Now);
        liveBattery = reader as ILiveBatteryReader;
        page = new(system ?? new WindowsSystemInfoReader(), this.now);
        Battery = new BatteryDeviceRow(hasBattery);
        rows = page.Sections.ToDictionary(x => x.Id, x => new HealthSectionRow(x));
        Parts = [ProcessorRow, MemoryRow, GraphicsRow, StorageRow, Battery, NetworkRow, SystemRow];
        page.Changed += PageChanged;
        page.LiveChanged += LiveApplied;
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

    public static string GradeWord(BatteryGrade grade) => grade switch { BatteryGrade.Good => L.Get("health.good"), BatteryGrade.Fair => L.Get("health.fair"), BatteryGrade.Worn => L.Get("health.worn"), _ => L.Get("common.unknown") };

    // ---- The PC at a glance ----

    public PcSummaryRow? Summary { get; private set; }
    public Visibility SummaryVisibility => Summary is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility LoadingVisibility => page.IsBusy && Summary is null ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>The cards show once the first read is over, whatever it found; until then a skeleton holds their place.</summary>
    public Visibility ContentVisibility => LoadingVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    public string CheckedText => page.IsBusy ? L.Get("health.checking_2") : page.Snapshot is { } snapshot ? L.Format("health.checked_3", ("takenAt", snapshot.TakenAt.ToString("h:mm tt", L.Culture))) : "";
    public Visibility CheckedVisibility => CheckedText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BusyVisibility => page.IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FailureVisibility => page.Failure is null ? Visibility.Collapsed : Visibility.Visible;
    public string FailureText => page.Failure ?? "";

    public bool CanRefresh => !page.IsBusy && Battery.BusyVisibility != Visibility.Visible;
    public string RefreshText => page.IsBusy ? L.Get("health.refreshing") : L.Get("common.refresh");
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
    public string DetailsInfoHeading => BatteryOpen ? L.Get("health.about_battery_health") : "";
    public string DetailsInfoSummary => BatteryOpen ? L.Get("health.health_is_what_the_battery_holds_now_when") : "";
    public string DetailsInfoSectionNote => BatteryOpen ? L.Get("health.about_80_is_where_makers_usually_call_a") : "";
    public string DetailsInfoNote => BatteryOpen ? L.Get("health.checking_only_reads_from_the_battery") : Selected?.Note ?? "";

    /// <summary>The card whose details show, or null for the list or the battery (which has its own details).</summary>
    public HealthSectionRow? Selected => page.Open is { } open && rows.TryGetValue(open, out var row) ? row : null;

    public void OpenSection(HealthSectionId id)
    {
        var before = page.Open;
        page.OpenSection(id, id == HealthSectionId.Battery ? Battery.HasReading : rows[id].FooterVisibility == Visibility.Visible);
        if (page.Open != before) ScopeChanged();
    }

    public void OpenBattery() => OpenSection(HealthSectionId.Battery);

    protected override void Relocalize()
    {
        page.Relocalize();
        if (batteries is { } readings) ApplyBattery(readings);
        NotifyAllChanged();
    }

    /// <summary>Back to the list of cards. Also what opening Overview's Health tab does.</summary>
    public void ShowDevices()
    {
        var before = page.Open;
        page.Back();
        if (page.Open != before) ScopeChanged();
    }

    private void PageChanged()
    {
        if (disposed) return;
        foreach (var section in page.Sections) rows[section.Id].Update(section);
        // The header is rebuilt only when it is a different one: going in and out of details does not make it flash.
        var summaryChanged = !ReferenceEquals(page.Summary, summarySource);
        if (summaryChanged)
        {
            summarySource = page.Summary;
            Summary = page.Summary is { } summary ? new PcSummaryRow(summary, hasBattery) : null;
        }
        if (summaryChanged) Changed(nameof(Summary));
        foreach (var name in new[]
        {
            nameof(SummaryVisibility), nameof(LoadingVisibility), nameof(ContentVisibility), nameof(CheckedText), nameof(CheckedVisibility), nameof(BusyVisibility), nameof(FailureVisibility),
            nameof(FailureText), nameof(CanRefresh), nameof(RefreshText), nameof(CanCopy), nameof(CanCopySection), nameof(ShowingDetails), nameof(ListVisibility), nameof(DetailsVisibility),
            nameof(BatteryDetailsVisibility), nameof(SectionDetailsVisibility), nameof(DetailsTitle), nameof(Selected),
            nameof(DetailsInfoHeading), nameof(DetailsInfoSummary), nameof(DetailsInfoSectionNote), nameof(DetailsInfoNote)
        }) Changed(name);
    }

    // ---- Reading ----

    /// <summary>The first read, when the Health tab opens. Later opens show what was read; Refresh reads again.</summary>
    public Task EnsureLoadedAsync() => disposed ? Task.CompletedTask :
        // A laptop's battery is checked at the same time, so its health and what it is doing now are there without another click.
        Task.WhenAll(ReadAsync(() => page.EnsureLoadedAsync(cancel.Token)), hasBattery && Battery.NeverChecked ? CheckBatteryAsync() : Task.CompletedTask);

    /// <summary>Reads everything again, battery included when this PC has one. A second request while one runs is ignored.</summary>
    public async Task RefreshAsync()
    {
        if (disposed || !CanRefresh) return;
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

    // ---- Live updates ----

    /// <summary>
    /// Turns the live numbers on or off. On is only for when this page is really in front of the person: the Overview page, its System info tab, in a window that is shown and
    /// not minimized. Off stops the timer at once, so nothing runs in the background. Safe to call again with the same answer. Call it on the UI thread.
    /// </summary>
    public void SetLiveUpdatesEnabled(bool active)
    {
        active &= !disposed;
        if (active == live) return;
        live = active;
        if (!active) { timer?.Stop(); return; }
        timer ??= CreateTimer();
        if (timer is null) { live = false; return; }
        // A processor's usage is a change between two looks, so the first look is taken now and the first tick, soon after, has something to compare with.
        cpuSampler.Reset();
        TryRead(() => cpuSampler.Sample());
        storageCountdown = 0;
        PrimeNetwork();
        Nudge();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? CreateTimer()
    {
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (queue is null) return null;
        var created = queue.CreateTimer();
        created.IsRepeating = true;
        created.Tick += OnTick;
        return created;
    }

    /// <summary>The next tick comes soon, not after a full interval: used when live updates start and when the details that are open change, so what is shown is not stale for long.</summary>
    private void Nudge()
    {
        if (!live || timer is null) return;
        timer.Stop();
        timer.Interval = TimeSpan.FromMilliseconds(FirstTickMilliseconds);
        timer.Start();
    }

    /// <summary>What is on screen changed (a card's details opened, or back to the list), so what needs measuring changed too.</summary>
    private void ScopeChanged()
    {
        storageCountdown = 0;
        PrimeNetwork();
        Nudge();
    }

    /// <summary>Starts a measurement of the main connection when its details are open, so the first tick already has a speed to work out.</summary>
    private void PrimeNetwork()
    {
        if (!live || page.Open != HealthSectionId.Network) return;
        if (page.Snapshot?.Network.Value?.Primary is { Id.Length: > 0 } primary) TryRead(() => networkSampler.Prime(primary.Id));
        else networkSampler.Reset();
    }

    /// <summary>What a tick measures, decided on the UI thread from what is on screen, so the worker thread touches nothing of the page.</summary>
    private sealed record LivePlan(bool Cpu, MemoryInfo? Memory, bool Uptime, IReadOnlyList<BatteryReading>? Batteries, string? NetworkId, bool NetworkIsWifi, StorageInfo? Storage)
    {
        public bool IsEmpty => !Cpu && Memory is null && !Uptime && Batteries is null && NetworkId is null && Storage is null;
    }

    private sealed record LiveSample(int? Cpu, MemoryInfo? Memory, TimeSpan? Uptime, IReadOnlyList<BatteryReading>? Batteries, NetworkLiveReading? Network, StorageInfo? Storage);

    /// <summary>
    /// Only what the open view shows. The list: processor, memory, uptime and, once checked, the battery. A card's details: that card's own numbers. Graphics has none.
    /// Storage is slower than the rest (every third tick), and the connection is measured only while its details are open.
    /// </summary>
    private LivePlan Plan()
    {
        var snapshot = page.Snapshot!;
        var open = page.Open;
        var list = open is null;
        var cpu = (list || open == HealthSectionId.Processor) && snapshot.Cpu.Value is not null;
        var memory = list || open == HealthSectionId.Memory ? snapshot.Memory.Value : null;
        var uptime = (list || open == HealthSectionId.System) && snapshot.System.Value is not null;
        var batteryWanted = liveBattery is not null && batteries is { Count: > 0 } && (open == HealthSectionId.Battery || list && hasBattery && Battery.HasReading);
        var primary = open == HealthSectionId.Network ? snapshot.Network.Value?.Primary : null;
        StorageInfo? storage = null;
        if (open == HealthSectionId.Storage && snapshot.Storage.Value is { } known)
        {
            if (storageCountdown <= 0) { storage = known; storageCountdown = StorageEveryTicks - 1; }
            else storageCountdown--;
        }
        return new(cpu, memory, uptime, batteryWanted ? batteries : null, primary is { Id.Length: > 0 } ? primary.Id : null, primary?.Kind == "Wi-Fi", storage);
    }

    private async void OnTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (sender.Interval != TimeSpan.FromMilliseconds(TickMilliseconds)) sender.Interval = TimeSpan.FromMilliseconds(TickMilliseconds);
        // A full read or a battery check is already running: the numbers they bring are newer than anything a tick could add, so this tick is simply skipped.
        if (!live || disposed || page.IsBusy || page.Load != HealthLoad.Loaded || page.Snapshot is null || Battery.IsBusy) return;
        // A sample still in progress from the last tick: ticks never pile up or overlap.
        if (Interlocked.CompareExchange(ref sampling, 1, 0) != 0) return;
        try
        {
            var plan = Plan();
            if (plan.IsEmpty) return;
            var sample = await Task.Run(() => Take(plan));
            // Switched off, closed or refreshed while sampling: whatever was measured is dropped.
            if (!live || disposed || page.IsBusy) return;
            Apply(plan, sample);
        }
        // A live number is a bonus, never worth a crash: say so once in Logs and carry on.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (liveFailureLogged || disposed) return;
            liveFailureLogged = true;
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Live system info could not be updated", ex.ToString());
        }
        finally { Interlocked.Exchange(ref sampling, 0); }
    }

    /// <summary>Runs on a worker thread. Each probe is one cheap call, and one that fails leaves the others alone.</summary>
    private LiveSample Take(LivePlan plan)
    {
        int? cpu = null;
        MemoryInfo? memory = null;
        IReadOnlyList<BatteryReading>? battery = null;
        NetworkLiveReading? network = null;
        StorageInfo? storage = null;
        if (plan.Cpu) TryRead(() => cpu = cpuSampler.Sample());
        if (plan.Memory is { } current) TryRead(() => memory = MemoryInfoReader.ReadLive(current));
        if (plan.Batteries is { } readings) TryRead(() => battery = liveBattery?.ReadLiveStatus(readings));
        if (plan.NetworkId is { } id) TryRead(() => network = networkSampler.Sample(id, plan.NetworkIsWifi));
        if (plan.Storage is { } known) TryRead(() => storage = StorageInfoReader.ReadLive(known));
        return new(cpu, memory, plan.Uptime ? TimeSpan.FromMilliseconds(Environment.TickCount64) : null, battery, network, storage);
    }

    private static void TryRead(Action read)
    {
        try { read(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    private static void TryRead<T>(Func<T> read) => TryRead(() => { read(); });

    /// <summary>On the UI thread: the numbers go into the snapshot, and the rows change only where a value did.</summary>
    private void Apply(LivePlan plan, LiveSample sample)
    {
        page.ApplyLive(snapshot =>
        {
            if (sample.Cpu is { } cpu) snapshot = snapshot.WithCpuUsage(cpu);
            if (sample.Memory is { } memory) snapshot = snapshot.WithMemory(memory);
            if (sample.Uptime is { } uptime) snapshot = snapshot.WithUptime(uptime);
            if (sample.Network is { } network) snapshot = snapshot.WithNetwork(network);
            if (sample.Storage is { } storage) snapshot = snapshot.WithStorage(storage);
            return snapshot;
        });
        // A check that finished while this was being measured has newer readings than the ones this was built on: its win.
        if (sample.Batteries is { } updated && ReferenceEquals(batteries, plan.Batteries) && !Battery.IsBusy) ApplyBattery(updated);
    }

    private void ApplyBattery(IReadOnlyList<BatteryReading> updated)
    {
        batteries = updated;
        Battery.UpdateLive(updated);
        // The details rows are updated in place; a different number of batteries is the full check's business, not a live tick's.
        if (Batteries.Count != updated.Count) return;
        for (var i = 0; i < updated.Count; i++) Batteries[i].Update(updated[i]);
    }

    /// <summary>After a live patch: every card is offered its new words, and each changes only the values that differ, so the screen redraws only what moved.</summary>
    private void LiveApplied()
    {
        if (disposed) return;
        foreach (var section in page.Sections) rows[section.Id].Update(section);
        if (ReferenceEquals(page.Summary, summarySource) || page.Summary is not { } summary) return;
        summarySource = summary;
        if (Summary is { } row) row.Update(summary);
        else { Summary = new PcSummaryRow(summary, hasBattery); Changed(nameof(Summary)); }
    }

    public void Dispose()
    {
        disposed = true;
        live = false;
        if (timer is not null) { timer.Stop(); timer.Tick -= OnTick; timer = null; }
        page.Changed -= PageChanged;
        page.LiveChanged -= LiveApplied;
        cancel.Cancel();
    }
}
