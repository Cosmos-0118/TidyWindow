using System.Globalization;
using System.Text;

namespace TidyWindow.Next.Core;

public enum HealthSectionId { System, Processor, Memory, Graphics, Storage, Battery, Network }

/// <summary>Colour is never the only sign: every tone comes with a status word.</summary>
public enum HealthTone { Neutral, Good, Warn }

/// <param name="IsCode">A value people copy or compare character by character (a build, an address, a version), shown in a monospace face.</param>
public sealed record HealthFact(string Label, string Value, bool IsCode = false);

/// <param name="Title">The group's heading. "" for a group that needs none.</param>
/// <param name="BarPercent">A usage bar under the heading, 0 to 100. Null for none.</param>
public sealed record HealthFactGroup(string Title, IReadOnlyList<HealthFact> Facts, double? BarPercent = null, string BarLabel = "");

/// <summary>One card on the Health page and the details behind it: the answer first, then the facts behind it.</summary>
/// <param name="Status">The word beside the title.</param>
/// <param name="Summary">One or two plain-English lines for the card.</param>
/// <param name="Headline">The answer at the top of the details.</param>
/// <param name="Note">A calm line of small print for the details. "" for none.</param>
public sealed record HealthSection(HealthSectionId Id, string Title, HealthTone Tone, string Status, string Summary, double? BarPercent, string BarLabel,
    string Headline, string Subline, IReadOnlyList<HealthFactGroup> Groups, string Note)
{
    public bool HasDetails => Groups.Count > 0;

    /// <summary>The big number on the card: "32 GB DDR5", "1 TB NVMe SSD", the processor's name.</summary>
    public string Metric { get; init; } = "";

    /// <summary>A plain sentence under the big number, for a card with no numbers to show (not read, offline). "" for none.</summary>
    public string MetricNote { get; init; } = "";

    /// <summary>The line under the card's name in the list when it has something live to say ("32 GB DDR5 · 14.4 GB in use (45%)"). "" to show the big number instead.</summary>
    public string ListLine { get; init; } = "";

    /// <summary>Up to three small label-and-value columns under the big number: "In use" 14.4 GB (46%), "Speed" 4800 MT/s, "Slots" 2 of 4.</summary>
    public IReadOnlyList<HealthFact> Stats { get; init; } = [];
}

/// <summary>One of the four headline numbers under the PC's name: a small label, the value, and a line of context.</summary>
public sealed record QuickSpec(HealthSectionId Id, string Label, string Value, string Note);

/// <summary>A security feature Windows 11 asks for, as a word and whether it is in place.</summary>
public sealed record SecurityChip(string Text, HealthTone Tone);

/// <summary>The glanceable header: which PC this is, what it runs and the four numbers people ask about.</summary>
/// <param name="About">Windows, its version and build, and uptime, as label-and-value columns.</param>
/// <param name="Specs">Always four, in order: processor, memory, graphics, storage. A part that could not be read says so.</param>
/// <param name="IsPortable">The firmware calls this a laptop, notebook, handheld or tablet.</param>
public sealed record PcSummary(string DeviceName, string ComputerName, string OsLine, string UptimeText, IReadOnlyList<HealthFact> About, IReadOnlyList<QuickSpec> Specs,
    IReadOnlyList<SecurityChip> Security, bool IsPortable);

/// <summary>Turns what was read into the words and facts the page shows. Pure: nothing here reads the PC, so it is all testable.</summary>
public static class HealthSections
{
    public static string TitleOf(HealthSectionId id) => id switch
    {
        HealthSectionId.System => L.Get("health.system_security"),
        HealthSectionId.Processor => L.Get("health.processor"),
        HealthSectionId.Memory => L.Get("health.memory"),
        HealthSectionId.Graphics => L.Get("health.graphics_displays"),
        HealthSectionId.Storage => L.Get("health.storage_drive_health"),
        HealthSectionId.Battery => L.Get("health.battery"),
        _ => L.Get("health.network")
    };

    /// <summary>The card before anything has been read.</summary>
    public static HealthSection Pending(HealthSectionId id) =>
        new(id, TitleOf(id), HealthTone.Neutral, L.Get("health.not_checked"), L.Get("health.not_checked_yet"), null, "", L.Get("health.not_checked"), L.Get("health.nothing_has_been_read_yet"), [], "") { Metric = L.Get("health.not_checked") };

    /// <summary>The card for a part that could not be read, with the reason.</summary>
    public static HealthSection Unavailable(HealthSectionId id, string? error)
    {
        var reason = string.IsNullOrWhiteSpace(error) ? L.Get("health.windows_did_not_say_why") : error.Trim();
        return new(id, TitleOf(id), HealthTone.Neutral, L.Get("health.unavailable"), L.Get("health.tidywindow_could_not_read_this_on_this_pc"), null, "", L.Get("health.unavailable"),
            L.Get("health.tidywindow_could_not_read_this") + reason, [], "") { Metric = L.Get("health.unavailable"), MetricNote = L.Get("health.tidywindow_could_not_read_this_on_this_pc") };
    }

    /// <summary>All the cards but the battery, in the order they are shown.</summary>
    public static IReadOnlyList<HealthSection> Build(SystemSnapshot snapshot) =>
    [
        Build(snapshot, HealthSectionId.System), Build(snapshot, HealthSectionId.Processor), Build(snapshot, HealthSectionId.Memory),
        Build(snapshot, HealthSectionId.Graphics), Build(snapshot, HealthSectionId.Storage), Build(snapshot, HealthSectionId.Network)
    ];

    /// <summary>One card, for a live update that has changed one part and has no reason to build the others.</summary>
    public static HealthSection Build(SystemSnapshot snapshot, HealthSectionId id) => id switch
    {
        HealthSectionId.System => snapshot.System.Value is { } system ? System(system) : Unavailable(id, snapshot.System.Error),
        HealthSectionId.Processor => snapshot.Cpu.Value is { } cpu ? Processor(cpu) : Unavailable(id, snapshot.Cpu.Error),
        HealthSectionId.Memory => snapshot.Memory.Value is { } memory ? Memory(memory) : Unavailable(id, snapshot.Memory.Error),
        HealthSectionId.Graphics => snapshot.Graphics.Value is { } graphics ? Graphics(graphics) : Unavailable(id, snapshot.Graphics.Error),
        HealthSectionId.Storage => snapshot.Storage.Value is { } storage ? Storage(storage) : Unavailable(id, snapshot.Storage.Error),
        HealthSectionId.Network => snapshot.Network.Value is { } network ? Network(network) : Unavailable(id, snapshot.Network.Error),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "The battery has its own check.")
    };

    /// <summary>Whether two cards would look the same: the same words, numbers, bars and facts. Lets a live update leave a card alone when nothing on it moved.</summary>
    public static bool SameContent(HealthSection a, HealthSection b)
    {
        if (a.Id != b.Id || a.Title != b.Title || a.Tone != b.Tone || a.Status != b.Status || a.Summary != b.Summary || a.BarPercent != b.BarPercent || a.BarLabel != b.BarLabel
            || a.Headline != b.Headline || a.Subline != b.Subline || a.Note != b.Note || a.Metric != b.Metric || a.MetricNote != b.MetricNote || a.ListLine != b.ListLine) return false;
        if (!SameFacts(a.Stats, b.Stats) || a.Groups.Count != b.Groups.Count) return false;
        for (var i = 0; i < a.Groups.Count; i++)
        {
            var x = a.Groups[i];
            var y = b.Groups[i];
            if (x.Title != y.Title || x.BarPercent != y.BarPercent || x.BarLabel != y.BarLabel || !SameFacts(x.Facts, y.Facts)) return false;
        }
        return true;
    }

    private static bool SameFacts(IReadOnlyList<HealthFact> a, IReadOnlyList<HealthFact> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++) if (a[i].Label != b[i].Label || a[i].Value != b[i].Value) return false;
        return true;
    }

    /// <summary>Whether two headers would look the same. The cards in them (processor, memory, graphics, storage) do not move, so only the words that can are compared.</summary>
    public static bool SameContent(PcSummary? a, PcSummary? b) =>
        ReferenceEquals(a, b) || a is not null && b is not null && a.UptimeText == b.UptimeText && a.DeviceName == b.DeviceName && a.OsLine == b.OsLine && SameFacts(a.About, b.About);

    // ---- Facts ----

    private static void Add(List<HealthFact> facts, string label, string? value, bool always = false, bool code = false)
    {
        if (!string.IsNullOrWhiteSpace(value)) facts.Add(new(label, value, code));
        else if (always) facts.Add(new(label, L.Get("health.not_reported"), code));
    }

    private static string N(ulong value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static HealthFactGroup Group(string title, List<HealthFact> facts, double? bar = null, string barLabel = "") => new(title, facts, bar, barLabel);

    /// <summary>A card's stat columns: the ones that are known, at most three.</summary>
    private static List<HealthFact> StatsOf(params (string Label, string Value)[] pairs) =>
        pairs.Where(x => !string.IsNullOrWhiteSpace(x.Value)).Take(3).Select(x => new HealthFact(x.Label, x.Value)).ToList();

    // ---- System & Security ----

    public static HealthSection System(SystemSummary s)
    {
        var off = new List<string>();
        if (s.BootMode == "Legacy BIOS") off.Add(L.Get("health.uefi_boot_this_pc_starts_in_legacy_bios"));
        if (s.SecureBoot == SecureBootState.Disabled) off.Add(L.Get("health.secure_boot"));
        if (s.Tpm == TpmState.NotFound) off.Add(L.Get("health.a_tpm"));
        var (tone, status, headline, subline) = s switch
        {
            { IsSecure: true } => (HealthTone.Good, L.Get("health.secure"), L.Get("health.secure_boot_and_tpm_2_0_are_on"),
                L.Get("health.this_pc_starts_with_uefi_and_secure_boot")),
            { NeedsAttention: true } => (HealthTone.Warn, L.Get("health.check_security"), L.Get("health.some_security_features_are_off"),
                L.Format("health.windows_11_asks_for_uefi_secure_boot_and", ("value", string.Join(", ", off)))),
            _ => (HealthTone.Neutral, L.Get("health.info"), L.Get("health.some_security_features_could_not_be_read"),
                L.Get("health.windows_did_not_say_whether_secure_boot"))
        };

        var windows = new List<HealthFact>();
        Add(windows, L.Get("health.edition"), s.ProductName, true);
        Add(windows, L.Get("common.version"), s.DisplayVersion);
        Add(windows, L.Get("health.build"), s.Build > 0 ? $"{s.Build}" + (s.Revision > 0 ? $".{s.Revision}" : "") : "", code: true);
        Add(windows, L.Get("health.architecture"), s.Architecture);
        Add(windows, L.Get("health.installed"), s.InstalledOn);
        Add(windows, L.Get("health.activation"), s.ActivationText);
        Add(windows, L.Get("health.computer_name"), s.ComputerName, code: true);
        Add(windows, L.Get("health.uptime"), HealthFormat.Uptime(s.Uptime));
        if (s.RestartPending) Add(windows, L.Get("health.restart_pending"), L.Get("health.yes_windows_update"));
        Add(windows, L.Get("health.fast_startup"), s.FastStartup switch { true => L.Get("health.on"), false => L.Get("health.off"), null => "" });
        Add(windows, L.Get("health.power_plan"), s.PowerPlan);

        var hardware = new List<HealthFact>();
        Add(hardware, L.Get("health.manufacturer"), s.Manufacturer);
        Add(hardware, L.Get("health.model"), s.Model);
        Add(hardware, L.Get("health.product_family"), s.Family);
        Add(hardware, L.Get("health.motherboard"), SystemSummary.ModelName(s.BoardManufacturer, s.BoardProduct));
        Add(hardware, L.Get("health.chassis"), s.Chassis);
        Add(hardware, L.Get("health.serial_number"), s.SerialNumber, code: true);

        var firmware = new List<HealthFact>();
        Add(firmware, L.Get("health.bios_vendor"), s.BiosVendor);
        Add(firmware, L.Get("health.bios_version"), s.BiosVersion, code: true);
        Add(firmware, L.Get("health.bios_date"), s.BiosDate);
        Add(firmware, L.Get("health.boot_mode"), s.BootMode, true);

        var security = new List<HealthFact> { new(L.Get("health.secure_boot"), s.SecureBootText), new("TPM", s.TpmText) };
        Add(security, L.Get("health.memory_integrity"), s.MemoryIntegrity switch { true => L.Get("health.on"), false => L.Get("health.off"), null => "" });
        if (s.TestSigning) Add(security, L.Get("health.test_signing"), L.Get("health.on"));

        var groups = new List<HealthFactGroup> { Group(L.Get("health.windows"), windows) };
        if (hardware.Count > 0) groups.Add(Group(L.Get("health.this_pc"), hardware));
        groups.Add(Group(L.Get("health.firmware"), firmware));
        groups.Add(Group(L.Get("health.security"), security));

        var os = HealthFormat.Join(s.ProductName, s.DisplayVersion, s.Build > 0 ? L.Format("health.build_2", ("build", s.Build)) : "");
        return new(HealthSectionId.System, TitleOf(HealthSectionId.System), tone, status,
            HealthFormat.Join(os, s.DeviceName), null, "", headline, subline, groups,
            s.FastStartup == true ? L.Get("health.fast_startup_is_on_so_shut_down_saves") : "")
        {
            Metric = s.ProductName.Length > 0 ? s.ProductName : L.Get("health.windows"),
            Stats =
            [
                new(L.Get("health.boot_mode"), s.BootMode.Length > 0 ? s.BootMode : L.Get("common.unknown")),
                new(L.Get("health.secure_boot"), s.SecureBoot switch { SecureBootState.Enabled => L.Get("health.on"), SecureBootState.Disabled => L.Get("health.off"), _ => L.Get("common.unknown") }),
                new("TPM", s.Tpm switch { TpmState.Version20 => "2.0", TpmState.Version12 => "1.2", TpmState.NotFound => L.Get("health.none"), _ => L.Get("common.unknown") })
            ]
        };
    }

    // ---- Processor ----

    public static HealthSection Processor(CpuInfo c)
    {
        var t = c.Topology;
        var cores = t.Cores == 0 ? "" : t.IsHybrid ? L.Format("health.performance_efficiency", ("cores", t.Cores), ("performanceCores", t.PerformanceCores), ("efficiencyCores", t.EfficiencyCores)) : t.Cores.ToString(CultureInfo.InvariantCulture);
        var facts = new List<HealthFact>();
        Add(facts, L.Get("health.model"), c.Name, true);
        // Only a processor that has been sampled twice has a usage to say; before that nothing is shown, never a made-up 0%.
        if (c.UsagePercent is { } usage) facts.Add(new(L.Get("health.utilization"), $"{usage}%"));
        Add(facts, L.Get("health.vendor"), c.Vendor);
        Add(facts, L.Get("health.architecture"), c.Architecture);
        Add(facts, L.Get("health.physical_cores"), cores);
        Add(facts, L.Get("health.logical_processors"), t.Threads > 0 ? t.Threads.ToString(CultureInfo.InvariantCulture) : "");
        Add(facts, L.Get("health.base_clock"), HealthFormat.Clock(c.BaseMhz));
        Add(facts, L.Get("health.max_clock"), c.MaxMhz > c.BaseMhz ? HealthFormat.Clock(c.MaxMhz) : "");
        Add(facts, L.Get("health.l1_cache"), t.L1Bytes > 0 ? HealthFormat.Bytes(t.L1Bytes) : "");
        Add(facts, L.Get("health.l2_cache"), t.L2Bytes > 0 ? HealthFormat.Bytes(t.L2Bytes) : "");
        Add(facts, L.Get("health.l3_cache"), t.L3Bytes > 0 ? HealthFormat.Bytes(t.L3Bytes) : "");
        Add(facts, L.Get("health.socket"), c.Socket);
        Add(facts, L.Get("health.sockets"), t.Packages > 1 ? t.Packages.ToString(CultureInfo.InvariantCulture) : "");
        Add(facts, L.Get("health.virtualization"), c.Virtualization switch { true => L.Get("health.on_in_the_firmware"), false => L.Get("health.off_or_not_supported"), null => "" }, true);
        Add(facts, L.Get("health.instruction_sets"), string.Join(", ", c.InstructionSets));
        Add(facts, L.Get("health.microcode"), c.Microcode, code: true);

        var subline = HealthFormat.Join(c.CoreSummary, HealthFormat.Clock(c.BaseMhz) is { Length: > 0 } clock ? L.Get("health.base_clock_2") + clock : "");
        return new(HealthSectionId.Processor, TitleOf(HealthSectionId.Processor), HealthTone.Neutral, L.Get("health.info"),
            HealthFormat.Join(c.ShortName, c.CoreSummary, HealthFormat.Clock(c.BaseMhz)), null, "", c.ShortName, subline.Length > 0 ? subline : L.Get("health.the_processor_did_not_report_its_cores"),
            [Group(L.Get("health.processor"), facts, c.UsagePercent, c.UsagePercent is { } shown ? L.Format("health.in_use", ("shown", shown)) : "")],
            L.Get("health.cache_sizes_are_totals_across_all_cores"))
        {
            Metric = c.ShortName.Length > 0 ? c.ShortName : L.Get("health.not_reported"),
            ListLine = c.UsagePercent is { } now ? HealthFormat.Join(c.ShortName, L.Format("health.in_use_2", ("now", now))) : "",
            Stats = StatsOf(
                (L.Get("health.cores"), t.Cores == 0 ? "" : t.IsHybrid ? $"{t.Cores} ({t.PerformanceCores}P + {t.EfficiencyCores}E)" : $"{t.Cores}"),
                (L.Get("health.threads"), t.Threads > 0 ? $"{t.Threads}" : ""),
                (L.Get("health.base_clock"), HealthFormat.Clock(c.BaseMhz)))
        };
    }

    // ---- Memory ----

    public static HealthSection Memory(MemoryInfo m)
    {
        var first = m.InstalledBytes > 0 ? HealthFormat.Bytes(m.InstalledBytes) + (m.Type.Length > 0 ? " " + m.Type : "") : "";
        var summary = HealthFormat.Join(first, m.ConfiguredMts > 0 ? L.Format("health.mt_s", ("configuredMts", m.ConfiguredMts)) : "", m.SlotsText);
        var barLabel = m.UsableBytes > 0 ? L.Format("health.of_in_use", ("bytes", HealthFormat.Bytes(m.UsedBytes)), ("bytes2", HealthFormat.Bytes(m.UsableBytes))) : "";

        var facts = new List<HealthFact>();
        Add(facts, L.Get("health.installed"), m.InstalledBytes > 0 ? HealthFormat.Bytes(m.InstalledBytes) : "", true);
        Add(facts, L.Get("health.usable_by_windows"), m.UsableBytes > 0 ? HealthFormat.Bytes(m.UsableBytes) : "");
        // Under 64 MB is rounding between how the firmware and Windows count, not memory a person lost.
        Add(facts, L.Get("health.hardware_reserved"), m.HardwareReservedBytes >= 64UL * 1024 * 1024 ? HealthFormat.Bytes(m.HardwareReservedBytes) : "");
        Add(facts, L.Get("health.in_use_3"), m.UsableBytes > 0 ? $"{HealthFormat.Bytes(m.UsedBytes)} ({m.LoadPercent}%)" : "");
        Add(facts, L.Get("health.available"), m.UsableBytes > 0 ? HealthFormat.Bytes(m.AvailableBytes) : "");
        if (m.CommitTotalBytes > 0)
        {
            Add(facts, L.Get("health.committed"), L.Format("health.of", ("bytes", HealthFormat.Bytes(m.CommitUsedBytes)), ("bytes2", HealthFormat.Bytes(m.CommitTotalBytes))));
            Add(facts, L.Get("health.page_file"), m.PageFileBytes > 0 ? HealthFormat.Bytes(m.PageFileBytes) : "");
        }
        Add(facts, L.Get("health.type"), m.Type);
        Add(facts, L.Get("health.configured_speed"), m.ConfiguredMts <= 0 ? "" : m.IsBelowRatedSpeed ? L.Format("health.mt_s_rated_mt_s_xmp_expo_may_be_off", ("configuredMts", m.ConfiguredMts), ("ratedMts", m.RatedMts)) : L.Format("health.mt_s", ("configuredMts", m.ConfiguredMts)));
        Add(facts, L.Get("health.max_supported"), m.MaxSupportedBytes > 0 && m.MaxSupportedBytes >= m.InstalledBytes ? HealthFormat.Bytes(m.MaxSupportedBytes) : "");
        Add(facts, L.Get("health.error_correction"), m.ErrorCorrection);
        Add(facts, L.Get("health.slots_used"), m.SlotsText);

        var groups = new List<HealthFactGroup> { Group(L.Get("health.memory"), facts, m.UsableBytes > 0 ? m.LoadPercent : null, barLabel) };
        for (var i = 0; i < m.Modules.Count; i++)
        {
            var x = m.Modules[i];
            var module = new List<HealthFact>();
            Add(module, L.Get("health.slot"), x.Slot.Length > 0 && x.Bank.Length > 0 ? $"{x.Slot} ({x.Bank})" : HealthFormat.First(x.Slot, x.Bank));
            Add(module, L.Get("health.capacity"), HealthFormat.Bytes(x.SizeBytes));
            Add(module, L.Get("health.type"), x.Type);
            var speed = x.ConfiguredMts > 0 ? L.Format("health.mt_s", ("configuredMts", x.ConfiguredMts)) + (x.SpeedMts > x.ConfiguredMts ? L.Format("health.rated_mt_s", ("speedMts", x.SpeedMts)) : "") : x.SpeedMts > 0 ? L.Format("health.mt_s_2", ("speedMts", x.SpeedMts)) : "";
            Add(module, L.Get("health.speed"), speed);
            Add(module, L.Get("health.voltage"), x.VoltageMillivolts is > 0 and < 5000 ? (x.VoltageMillivolts / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + " V" : "");
            Add(module, L.Get("health.form_factor"), x.FormFactor);
            Add(module, L.Get("health.manufacturer"), x.Manufacturer);
            Add(module, L.Get("health.part_number"), x.PartNumber, code: true);
            groups.Add(Group(m.Modules.Count > 1 ? L.Format("health.module", ("i", i + 1)) : L.Get("health.module_2"), module));
        }

        var high = m.IsHighUsage;
        return new(HealthSectionId.Memory, TitleOf(HealthSectionId.Memory), high ? HealthTone.Warn : HealthTone.Good, high ? L.Get("health.high_usage") : L.Get("health.normal"),
            summary.Length > 0 ? summary : L.Get("health.memory_size_was_not_reported"), m.UsableBytes > 0 ? m.LoadPercent : null, barLabel,
            L.Format("health.in_use_4", ("loadPercent", m.LoadPercent)),
            high ? L.Get("health.memory_is_nearly_full_closing_programs") : L.Get("health.there_is_plenty_of_memory_free_right_now"),
            groups,
            L.Get("health.windows_can_use_a_little_less_than_is"))
        {
            Metric = first.Length > 0 ? first : L.Get("health.not_reported"),
            ListLine = m.UsableBytes > 0 ? HealthFormat.Join(first, L.Format("health.in_use_5", ("bytes", HealthFormat.Bytes(m.UsedBytes)), ("loadPercent", m.LoadPercent))) : "",
            Stats = StatsOf(
                (L.Get("health.in_use_3"), m.UsableBytes > 0 ? $"{HealthFormat.Bytes(m.UsedBytes)} ({m.LoadPercent}%)" : ""),
                (L.Get("health.speed"), m.ConfiguredMts > 0 ? L.Format("health.mt_s", ("configuredMts", m.ConfiguredMts)) : ""),
                (L.Get("health.slots"), m.SlotCount > 0 && m.Modules.Count > 0 ? L.Format("health.of_2", ("min", Math.Min(m.Modules.Count, m.SlotCount)), ("slotCount", m.SlotCount)) : ""))
        };
    }

    // ---- Graphics & Displays ----

    public static HealthSection Graphics(GraphicsInfo g)
    {
        var primary = g.Primary;
        var displays = g.Displays.Count == 0 ? "" : g.Displays.Count == 1 ? HealthFormat.Join(L.Get("health.1_display"), g.Displays[0].Mode) : HealthFormat.Join(L.Format("health.displays", ("count", g.Displays.Count)), g.Displays[0].Mode);
        var gpu = primary is null ? "" : HealthFormat.Join(primary.Name, primary.MemoryText);
        var more = g.Gpus.Count > 1 ? L.Plural("health.more_graphics_adapters", g.Gpus.Count - 1) : "";
        var summary = HealthFormat.Join(gpu, displays);

        var groups = new List<HealthFactGroup>();
        for (var i = 0; i < g.Gpus.Count; i++)
        {
            var x = g.Gpus[i];
            var facts = new List<HealthFact>();
            Add(facts, L.Get("common.name"), x.Name, true);
            Add(facts, L.Get("health.vendor"), x.Vendor);
            Add(facts, L.Get("health.video_memory"), x.DedicatedBytes >= GpuInfo.MinimumDedicated ? HealthFormat.Bytes(x.DedicatedBytes) : "");
            Add(facts, L.Get("health.shared_memory"), x.SharedBytes > 0 ? HealthFormat.Bytes(x.SharedBytes) : "");
            Add(facts, L.Get("health.driver_version"), x.DriverVersion, code: true);
            Add(facts, L.Get("health.driver_model"), x.DriverModel);
            Add(facts, L.Get("health.driver_date"), x.DriverDate);
            Add(facts, L.Get("health.driver_provider"), x.DriverProvider);
            if (ReferenceEquals(x, primary)) Add(facts, L.Get("health.gpu_scheduling"), g.HardwareScheduling switch { true => L.Get("health.on"), false => L.Get("health.off"), null => "" });
            groups.Add(Group(g.Gpus.Count > 1 ? L.Format("health.graphics", ("i", i + 1)) : L.Get("health.graphics_2"), facts));
        }
        for (var i = 0; i < g.Displays.Count; i++)
        {
            var x = g.Displays[i];
            var facts = new List<HealthFact>();
            Add(facts, L.Get("health.monitor"), x.Name, true);
            Add(facts, L.Get("health.resolution"), HealthFormat.Resolution(x.Width, x.Height));
            var refresh = HealthFormat.RefreshRate(x.RefreshHertz);
            // A screen on 60 Hz that can do much more is the usual "why does it feel slow" setting, so it is worth a word.
            if (x.RefreshHertz > 0 && x.MaxRefreshHertz >= x.RefreshHertz + 10) refresh += L.Format("health.supports_up_to", ("refreshRate", HealthFormat.RefreshRate(x.MaxRefreshHertz)));
            Add(facts, L.Get("health.refresh_rate"), refresh);
            Add(facts, "HDR", x.HdrStatus);
            Add(facts, L.Get("health.color_depth"), x.BitsPerChannel > 0 ? L.Format("health.bit", ("bitsPerChannel", x.BitsPerChannel)) : "");
            Add(facts, L.Get("health.scale"), x.ScalePercent > 0 ? $"{x.ScalePercent}%" : "");
            Add(facts, L.Get("health.connection"), x.Connection);
            groups.Add(Group(g.Displays.Count > 1 ? L.Format("health.display", ("i", i + 1)) + (x.IsPrimary ? " (Primary)" : "") : L.Get("health.display_2"), facts));
        }

        var screen = g.Displays.FirstOrDefault();
        return new(HealthSectionId.Graphics, TitleOf(HealthSectionId.Graphics), HealthTone.Neutral, L.Get("health.info"),
            summary.Length > 0 ? HealthFormat.Join(summary, more) : L.Get("health.windows_did_not_report_a_graphics_adapter"), null, "",
            primary?.Name ?? L.Get("health.no_graphics_adapter_reported"), HealthFormat.Join(primary?.MemoryText, displays, more),
            groups, L.Get("health.video_memory_is_the_cards_own_memory"))
        {
            Metric = primary?.Name ?? L.Get("health.no_graphics_adapter"),
            Stats = StatsOf(
                (L.Get("health.video_memory"), primary is null ? "" : primary.DedicatedBytes >= GpuInfo.MinimumDedicated ? HealthFormat.Bytes(primary.DedicatedBytes) : primary.SharedBytes > 0 ? L.Get("health.shared") : ""),
                (L.Get("health.resolution"), screen is null ? "" : HealthFormat.Resolution(screen.Width, screen.Height)),
                g.Displays.Count > 1 ? (L.Get("health.displays_2"), $"{g.Displays.Count}") : (L.Get("health.refresh_rate"), screen is null ? "" : HealthFormat.RefreshRate(screen.RefreshHertz)))
        };
    }

    // ---- Storage & Drive Health ----

    public static HealthSection Storage(StorageInfo s)
    {
        var system = s.SystemVolume;
        var volumeText = system is null ? "" : L.Format("health.free_of", ("letter", system.Letter), ("bytes", HealthFormat.Bytes(system.FreeBytes)), ("bytes2", HealthFormat.Bytes(system.TotalBytes)));
        var summary = HealthFormat.Join(s.DrivesText, volumeText);
        if (summary.Length == 0) summary = L.Get("health.windows_did_not_report_a_drive");

        var (tone, status, headline, subline) = s switch
        {
            { AnyDriveNeedsAttention: true } => (HealthTone.Warn, L.Get("health.attention"), L.Get("health.a_drive_reports_a_problem"),
                L.Format("health.back_up_what_matters_to_you_then_check", ("value", string.Join(" ", s.Drives.Where(x => x.Grade == DriveGrade.Attention).Select(x => x.Model + ": " + AttentionText(x.Health!)))))),
            { AnyVolumeLow: true } => (HealthTone.Warn, L.Get("health.low_space"), L.Format("health.is_running_low_on_space", ("letter", s.Volumes.First(x => x.IsLowOnSpace).Letter)),
                L.Get("health.windows_slows_down_and_cannot_install")),
            { AnyHealthReport: true } => (HealthTone.Good, L.Get("health.good"), L.Get("health.your_drives_report_no_problems"), L.Get("health.each_drives_own_health_report_is_clean")),
            _ => (HealthTone.Neutral, L.Get("health.info"), L.Get("health.drive_health_is_not_reported"),
                s.Drives.Count > 0 ? L.Get("health.windows_does_not_share_these_drives") : L.Get("health.windows_did_not_report_any_drives_details"))
        };

        var groups = new List<HealthFactGroup>();
        foreach (var d in s.Drives) groups.Add(Group(d.Model, DriveFacts(d)));
        foreach (var v in s.Volumes)
        {
            var facts = new List<HealthFact>();
            Add(facts, L.Get("health.free"), HealthFormat.Bytes(v.FreeBytes) + $" ({HealthFormat.Whole(v.FreePercent)}%)");
            Add(facts, L.Get("health.used"), HealthFormat.Bytes(v.UsedBytes));
            Add(facts, L.Get("health.total"), HealthFormat.Bytes(v.TotalBytes));
            Add(facts, L.Get("health.file_system"), v.FileSystem);
            Add(facts, L.Get("health.encryption"), v.EncryptionText);
            if (v.IsLowOnSpace) facts.Add(new(L.Get("health.space"), L.Get("health.low_space")));
            groups.Add(Group(HealthFormat.Join(v.Letter, v.Label), facts, v.UsedPercent, L.Format("health.of_used", ("bytes", HealthFormat.Bytes(v.UsedBytes)), ("bytes2", HealthFormat.Bytes(v.TotalBytes)))));
        }

        var life = s.Drives.Where(x => x.Health is not null).Select(x => x.Health!.LifeRemaining).DefaultIfEmpty(-1).Min();
        return new(HealthSectionId.Storage, TitleOf(HealthSectionId.Storage), tone, status, summary,
            system?.UsedPercent, system is null ? "" : L.Format("health.of_used_2", ("letter", system.Letter), ("bytes", HealthFormat.Bytes(system.UsedBytes)), ("bytes2", HealthFormat.Bytes(system.TotalBytes))),
            headline, subline, groups,
            L.Get("health.drive_sizes_are_in_the_makers_units_1_tb"))
        {
            Metric = StorageMetric(s),
            Stats = StatsOf(
                (system is null ? L.Get("health.free") : L.Format("health.free_on", ("letter", system.Letter)), system is null ? "" : HealthFormat.Bytes(system.FreeBytes)),
                (L.Get("health.drive_health"), life >= 0 ? $"{life}%" : ""),
                (L.Get("health.drives"), s.Drives.Count > 1 ? SingleKind(s) : ""),
                (L.Get("health.used"), system is null ? "" : $"{HealthFormat.Whole(system.UsedPercent)}%"))
        };
    }

    private static string AttentionText(NvmeHealth h)
    {
        var reasons = new List<string>(h.Warnings);
        if (h.PercentageUsed >= NvmeHealth.WornFrom && (h.CriticalWarning & 0x04) == 0) reasons.Add(L.Format("health.of_its_rated_life_is_used", ("min", Math.Min(h.PercentageUsed, 100))));
        if (h.MediaErrors > 0) reasons.Add(L.Plural("health.media_errors", (long)Math.Min(h.MediaErrors, long.MaxValue), ("n", N(h.MediaErrors))));
        return string.Join("; ", reasons) + ".";
    }

    private static List<HealthFact> DriveFacts(PhysicalDrive d)
    {
        var facts = new List<HealthFact>();
        Add(facts, L.Get("health.model"), d.Model, true);
        Add(facts, L.Get("health.type"), d.Kind);
        Add(facts, L.Get("health.interface"), d.Interface);
        Add(facts, L.Get("health.capacity"), d.SizeBytes > 0 ? HealthFormat.DriveSize(d.SizeBytes) : "");
        Add(facts, L.Get("health.serial_number"), d.SerialNumber, code: true);
        Add(facts, L.Get("health.firmware"), d.Firmware, code: true);
        Add(facts, "TRIM", d.TrimEnabled switch { true => L.Get("health.on"), false => L.Get("health.off"), null => "" });
        Add(facts, L.Get("health.temperature"), d.Temperature is { } c ? $"{c} °C" + (d.WarningTemperatureCelsius is { } warn && c >= warn ? L.Format("health.at_warning_threshold_c", ("warn", warn)) : "") : "");
        if (d.Health is { } h)
        {
            Add(facts, L.Get("health.life_remaining"), $"{h.LifeRemaining}%" + (h.PercentageUsed > 100 ? L.Get("health.rated_life_is_used_up") : ""));
            Add(facts, L.Get("health.spare_capacity"), $"{h.AvailableSpare}%");
            Add(facts, L.Get("health.total_written"), HealthFormat.DriveSize((ulong)Math.Min(h.TotalWrittenBytes, ulong.MaxValue / 2.0)));
            Add(facts, L.Get("health.total_read"), HealthFormat.DriveSize((ulong)Math.Min(h.TotalReadBytes, ulong.MaxValue / 2.0)));
            Add(facts, L.Get("health.powered_on"), h.PowerOnHours > 0 ? L.Format("health.hours", ("n", N(h.PowerOnHours))) + (h.PowerOnHours >= 48 ? L.Format("health.about_days", ("days", L.Plural("health.unit_day", (long)Math.Round(h.PowerOnHours / 24.0)))) : "") : "");
            Add(facts, L.Get("health.power_cycles"), N(h.PowerCycles));
            Add(facts, L.Get("health.unsafe_shutdowns"), N(h.UnsafeShutdowns));
            Add(facts, L.Get("health.media_errors"), N(h.MediaErrors));
            Add(facts, L.Get("health.warnings"), h.Warnings.Count == 0 ? L.Get("health.none") : string.Join("; ", h.Warnings));
        }
        else Add(facts, L.Get("health.health_report"), L.Get("health.detailed_smart_health_isnt_exposed"));
        return facts;
    }

    // ---- Network ----

    public static HealthSection Network(NetworkInfo n)
    {
        var primary = n.Primary;
        if (primary is null)
            return new(HealthSectionId.Network, TitleOf(HealthSectionId.Network), HealthTone.Neutral, L.Get("health.offline"), L.Get("health.no_active_network_connection"), null, "",
                L.Get("health.not_connected"), L.Get("health.no_network_adapter_is_connected_right_now"), [], "") { Metric = L.Get("health.offline"), MetricNote = L.Get("health.no_network_adapter_is_connected_right_now") };

        var others = n.Adapters.Count > 1 ? L.Format("health.more", ("count", n.Adapters.Count - 1)) : "";
        var groups = new List<HealthFactGroup>();
        foreach (var a in n.Adapters)
        {
            var facts = new List<HealthFact>();
            Add(facts, L.Get("common.name"), a.Name, true);
            Add(facts, L.Get("health.hardware"), a.Description);
            Add(facts, L.Get("health.type"), a.Kind);
            Add(facts, L.Get("health.link_speed"), a.Speed);
            // Live speeds are there only while the connection's details are open and have been measured.
            if (a.DownloadBitsPerSecond is { } download) Add(facts, L.Get("health.download"), HealthFormat.Throughput(download));
            if (a.UploadBitsPerSecond is { } upload) Add(facts, L.Get("health.upload"), HealthFormat.Throughput(upload));
            Add(facts, L.Get("health.ipv4_address"), string.Join(", ", a.IPv4), code: true);
            Add(facts, L.Get("health.ipv6_address"), string.Join(", ", a.IPv6), code: true);
            Add(facts, L.Get("health.default_gateway"), string.Join(", ", a.Gateways), code: true);
            Add(facts, L.Get("health.dns_servers"), string.Join(", ", a.Dns), code: true);
            Add(facts, L.Get("health.ip_assignment"), a.IpAssignment);
            Add(facts, L.Get("health.mac_address"), a.Mac, code: true);
            if (a.Wifi is { } wifi)
            {
                Add(facts, L.Get("health.wi_fi_network"), wifi.Ssid);
                Add(facts, L.Get("health.signal"), wifi.SignalText);
                Add(facts, L.Get("health.wi_fi_standard"), wifi.Standard);
                Add(facts, L.Get("health.band"), wifi.BandText);
                Add(facts, L.Get("health.security"), wifi.Security);
            }
            if (ReferenceEquals(a, primary) && n.ActiveVpns.Count > 0) Add(facts, L.Get("health.active_vpn"), string.Join(", ", n.ActiveVpns));
            groups.Add(Group(n.Adapters.Count > 1 ? a.Name : "", facts));
        }
        return new(HealthSectionId.Network, TitleOf(HealthSectionId.Network), HealthTone.Good, L.Get("health.connected"), HealthFormat.Join(primary.Line, others), null, "",
            primary.Kind == "Other" ? L.Get("health.connected") : L.Format("health.connected_over", ("kind", primary.Kind)), HealthFormat.Join(primary.Description, primary.Speed),
            groups, L.Get("health.only_adapters_that_are_connected_are"))
        {
            Metric = primary.Kind == "Other" ? L.Get("health.connected") : primary.Kind,
            Stats = [.. StatsOf((L.Get("health.link_speed"), primary.Speed)), .. StatsOf(("IPv4", primary.IPv4.FirstOrDefault() ?? ""), (L.Get("health.gateway"), primary.Gateways.FirstOrDefault() ?? "")).Select(x => x with { IsCode = true })]
        };
    }

    // ---- The header ----

    public static PcSummary Summary(SystemSnapshot snapshot)
    {
        var system = snapshot.System.Value;
        var cpu = snapshot.Cpu.Value;
        var memory = snapshot.Memory.Value;
        var gpu = snapshot.Graphics.Value?.Primary;
        var storage = snapshot.Storage.Value;
        static string Or(string value) => value.Length > 0 ? value : L.Get("health.not_reported");
        QuickSpec[] specs =
        [
            new(HealthSectionId.Processor, L.Get("health.processor"), Or(cpu?.ShortName ?? ""), cpu is null ? "" : CoreCount(cpu.Topology)),
            new(HealthSectionId.Memory, L.Get("health.memory"), Or(memory is null ? "" : MemorySize(memory)), memory is { ConfiguredMts: > 0 } ? L.Format("health.mt_s", ("configuredMts", memory.ConfiguredMts)) : ""),
            new(HealthSectionId.Graphics, L.Get("health.graphics_2"), Or(gpu?.Name ?? ""), gpu?.MemoryText ?? ""),
            new(HealthSectionId.Storage, L.Get("health.storage"), Or(storage is null ? "" : StorageTotal(storage)), storage is null ? "" : SingleKind(storage))
        ];
        var about = new List<HealthFact>();
        if (system is not null)
        {
            Add(about, L.Get("health.windows"), system.ProductName);
            Add(about, L.Get("common.version"), system.DisplayVersion);
            Add(about, L.Get("health.build"), system.Build > 0 ? $"{system.Build}" + (system.Revision > 0 ? $".{system.Revision}" : "") : "", code: true);
            Add(about, L.Get("health.uptime"), HealthFormat.Uptime(system.Uptime));
        }
        var portable = system?.Chassis is "Laptop" or "2-in-1 laptop" or "Tablet" or "Handheld";
        return new(system?.DeviceName ?? L.Get("health.this_pc"), system?.ComputerName ?? Environment.MachineName, system?.OsLine ?? "", system?.UptimeText ?? "", about, specs,
            system is null ? [] : Security(system), portable);
    }

    /// <summary>UEFI, Secure Boot and the TPM as chips for the header. Only what is known to be off is a warning; what is merely not reported stays neutral.</summary>
    public static IReadOnlyList<SecurityChip> Security(SystemSummary s)
    {
        var chips = new List<SecurityChip>();
        if (s.BootMode == "UEFI") chips.Add(new("UEFI", HealthTone.Good));
        else if (s.BootMode == "Legacy BIOS") chips.Add(new(L.Get("health.legacy_bios"), HealthTone.Warn));
        chips.Add(s.SecureBoot switch
        {
            SecureBootState.Enabled => new(L.Get("health.secure_boot"), HealthTone.Good),
            SecureBootState.Disabled => new(L.Get("health.secure_boot_off"), HealthTone.Warn),
            _ => new(L.Get("health.secure_boot_unknown"), HealthTone.Neutral)
        });
        chips.Add(s.Tpm switch
        {
            TpmState.Version20 => new(L.Get("health.tpm_2_0"), HealthTone.Good),
            TpmState.Version12 => new(L.Get("health.tpm_1_2"), HealthTone.Neutral),
            TpmState.NotFound => new(L.Get("health.no_tpm"), HealthTone.Warn),
            _ => new(L.Get("health.tpm_unknown"), HealthTone.Neutral)
        });
        return chips;
    }

    // ---- Headline numbers ----

    /// <summary>"14 cores, 20 threads", or "" when the counts are unknown.</summary>
    public static string CoreCount(CpuTopology t) =>
        t.Cores == 0 ? "" : t.Threads > 0 ? L.Format("health.two_units", ("first", L.Plural("health.unit_core", t.Cores)), ("second", L.Plural("health.unit_thread", t.Threads))) : L.Plural("health.unit_core", t.Cores);

    private static string MemorySize(MemoryInfo m) => m.InstalledBytes > 0 ? HealthFormat.Bytes(m.InstalledBytes) + (m.Type.Length > 0 ? " " + m.Type : "") : "";

    private static string StorageTotal(StorageInfo s) =>
        s.TotalDriveBytes > 0 ? HealthFormat.DriveSize(s.TotalDriveBytes) : s.TotalVolumeBytes > 0 ? HealthFormat.Bytes(s.TotalVolumeBytes) : "";

    /// <summary>"NVMe SSD" when every drive is that kind and the kind is known; "3 drives" for a mix; "" otherwise.</summary>
    private static string SingleKind(StorageInfo s)
    {
        var kinds = s.Drives.Select(x => x.Kind).Distinct().ToList();
        if (kinds.Count == 1 && kinds[0] != "Drive") return s.Drives.Count == 1 ? kinds[0] : $"{s.Drives.Count} × {kinds[0]}";
        return s.Drives.Count > 1 ? L.Format("health.drives_2", ("count", s.Drives.Count)) : "";
    }

    /// <summary>"1 TB NVMe SSD" for one drive; "2 TB" for several, whose kinds go in their own column.</summary>
    public static string StorageMetric(StorageInfo s)
    {
        var total = StorageTotal(s);
        var kind = SingleKind(s);
        if (total.Length == 0) return kind.Length > 0 ? kind : L.Get("health.no_drives_reported");
        return s.Drives.Count == 1 && kind.Length > 0 ? $"{total} {kind}" : total;
    }

    /// <summary>The battery as a report section, for Copy specs. The page's own battery card has its own, richer view.</summary>
    public static HealthSection Battery(IReadOnlyList<BatteryReading> readings)
    {
        var combined = BatteryReading.CombinedPercent(readings);
        var word = combined is null ? L.Get("common.unknown") : BatteryReading.GradeFor(combined) switch { BatteryGrade.Good => L.Get("health.good"), BatteryGrade.Fair => L.Get("health.fair"), BatteryGrade.Worn => L.Get("health.worn"), _ => L.Get("common.unknown") };
        var groups = new List<HealthFactGroup>();
        for (var i = 0; i < readings.Count; i++)
        {
            var r = readings[i];
            var facts = new List<HealthFact>();
            string Capacity(long value) => value <= 0 ? "" : r.Relative ? value.ToString("N0", CultureInfo.InvariantCulture) : value.ToString("N0", CultureInfo.InvariantCulture) + " mWh";
            Add(facts, L.Get("health.health"), r.HealthPercent is { } p ? $"{HealthFormat.Whole(p)}% ({word})" : L.Get("common.unknown"), true);
            Add(facts, L.Get("health.full_charge"), Capacity(r.FullChargeCapacity));
            Add(facts, L.Get("health.design_capacity"), Capacity(r.DesignCapacity));
            Add(facts, L.Get("health.cycle_count"), r.CycleCount is { } cycles ? cycles.ToString("N0", CultureInfo.InvariantCulture) : "");
            Add(facts, L.Get("health.chemistry"), r.Chemistry);
            Add(facts, L.Get("health.manufacturer"), r.Manufacturer);
            Add(facts, L.Get("health.manufactured"), r.ManufactureDate);
            Add(facts, L.Get("common.status"), r.PowerStateLabel);
            Add(facts, L.Get("health.charge"), r.ChargePercent is { } charge ? $"{HealthFormat.Whole(charge)}%" : "");
            Add(facts, L.Get("health.power"), r.PowerRateText);
            Add(facts, L.Get("health.voltage"), r.VoltageText);
            groups.Add(Group(readings.Count > 1 ? L.Format("health.battery_3", ("i", i + 1)) : "", facts));
        }
        var percent = combined is { } c ? L.Format("health.of_its_original_capacity", ("whole", HealthFormat.Whole(c))) : L.Get("health.health_unknown");
        return new(HealthSectionId.Battery, TitleOf(HealthSectionId.Battery), HealthTone.Neutral, word, percent, combined, "", percent, "", groups, "");
    }
}

/// <summary>The plain-text report Copy specs puts on the clipboard.</summary>
public static class SystemSummaryFormatter
{
    /// <param name="batteries">The battery readings, or null when there is no battery or it has not been checked.</param>
    public static string Report(SystemSnapshot snapshot, IReadOnlyList<BatteryReading>? batteries)
    {
        var sections = HealthSections.Build(snapshot).ToList();
        if (batteries is { Count: > 0 }) sections.Insert(Math.Max(0, sections.FindIndex(x => x.Id == HealthSectionId.Network)), HealthSections.Battery(batteries));
        var summary = HealthSections.Summary(snapshot);

        var text = new StringBuilder();
        text.AppendLine(L.Get("health.tidywindow_system_specifications"));
        text.AppendLine(L.Get("health.read") + snapshot.TakenAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        text.AppendLine();
        text.AppendLine(summary.DeviceName + (summary.ComputerName.Length > 0 && summary.ComputerName != summary.DeviceName ? $" ({summary.ComputerName})" : ""));
        if (summary.OsLine.Length > 0) text.AppendLine(summary.OsLine);
        if (summary.UptimeText.Length > 0) text.AppendLine(summary.UptimeText);

        foreach (var section in sections)
        {
            text.AppendLine();
            AppendSection(text, section);
        }
        return text.ToString().TrimEnd() + Environment.NewLine;
    }

    /// <summary>One part on its own, for the details view's Copy button: the same block the full report has.</summary>
    public static string Section(HealthSection section)
    {
        var text = new StringBuilder();
        AppendSection(text, section);
        return text.ToString().TrimEnd() + Environment.NewLine;
    }

    private static void AppendSection(StringBuilder text, HealthSection section)
    {
        text.AppendLine(section.Title.ToUpperInvariant() + " (" + section.Status + ")");
        if (section.Groups.Count == 0) text.AppendLine("  " + section.Summary);
        foreach (var group in section.Groups)
        {
            if (group.Title.Length > 0) text.AppendLine("  " + group.Title);
            var indent = group.Title.Length > 0 ? "    " : "  ";
            foreach (var fact in group.Facts) text.AppendLine(indent + (fact.Label + ":").PadRight(20) + fact.Value);
        }
    }
}
