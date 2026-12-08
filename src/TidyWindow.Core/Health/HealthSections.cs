using System.Globalization;
using System.Text;

namespace TidyWindow.Next.Core;

public enum HealthSectionId { System, Processor, Memory, Graphics, Storage, Battery, Network }

/// <summary>Colour is never the only sign: every tone comes with a status word.</summary>
public enum HealthTone { Neutral, Good, Warn }

public sealed record HealthFact(string Label, string Value)
{
    private static readonly HashSet<string> CodeLabels = new(StringComparer.Ordinal)
    {
        "Build", "Computer name", "BIOS version", "IPv4", "Gateway", "Driver version", "Firmware", "Part number", "IPv4 address", "IPv6 address", "Default gateway", "DNS servers", "MAC address", "Serial number", "Microcode"
    };

    /// <summary>A value people copy or compare character by character (a build, an address, a version), shown in a monospace face.</summary>
    public bool IsCode => CodeLabels.Contains(Label);
}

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
        HealthSectionId.System => "System & Security",
        HealthSectionId.Processor => "Processor",
        HealthSectionId.Memory => "Memory",
        HealthSectionId.Graphics => "Graphics & Displays",
        HealthSectionId.Storage => "Storage & Drive Health",
        HealthSectionId.Battery => "Battery",
        _ => "Network"
    };

    /// <summary>The card before anything has been read.</summary>
    public static HealthSection Pending(HealthSectionId id) =>
        new(id, TitleOf(id), HealthTone.Neutral, "Not checked", "Not checked yet.", null, "", "Not checked", "Nothing has been read yet.", [], "") { Metric = "Not checked" };

    /// <summary>The card for a part that could not be read, with the reason.</summary>
    public static HealthSection Unavailable(HealthSectionId id, string? error)
    {
        var reason = string.IsNullOrWhiteSpace(error) ? "Windows did not say why." : error.Trim();
        return new(id, TitleOf(id), HealthTone.Neutral, "Unavailable", "TidyWindow could not read this on this PC.", null, "", "Unavailable",
            "TidyWindow could not read this. " + reason, [], "") { Metric = "Unavailable", MetricNote = "TidyWindow could not read this on this PC." };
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

    private static void Add(List<HealthFact> facts, string label, string? value, bool always = false)
    {
        if (!string.IsNullOrWhiteSpace(value)) facts.Add(new(label, value));
        else if (always) facts.Add(new(label, "Not reported"));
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
        if (s.BootMode == "Legacy BIOS") off.Add("UEFI boot (this PC starts in Legacy BIOS mode)");
        if (s.SecureBoot == SecureBootState.Disabled) off.Add("Secure Boot");
        if (s.Tpm == TpmState.NotFound) off.Add("a TPM");
        var (tone, status, headline, subline) = s switch
        {
            { IsSecure: true } => (HealthTone.Good, "Secure", "Secure Boot and TPM 2.0 are on",
                "This PC starts with UEFI and Secure Boot, and has a TPM 2.0 chip: everything Windows 11 asks for."),
            { NeedsAttention: true } => (HealthTone.Warn, "Check security", "Some security features are off",
                $"Windows 11 asks for UEFI, Secure Boot and a TPM 2.0 chip. Not in place here: {string.Join(", ", off)}. Your PC maker's support page explains how to turn them on."),
            _ => (HealthTone.Neutral, "Info", "Some security features could not be read",
                "Windows did not say whether Secure Boot or the TPM are on. This is common on virtual machines and some older PCs.")
        };

        var windows = new List<HealthFact>();
        Add(windows, "Edition", s.ProductName, true);
        Add(windows, "Version", s.DisplayVersion);
        Add(windows, "Build", s.Build > 0 ? $"{s.Build}" + (s.Revision > 0 ? $".{s.Revision}" : "") : "");
        Add(windows, "Architecture", s.Architecture);
        Add(windows, "Installed", s.InstalledOn);
        Add(windows, "Activation", s.ActivationText);
        Add(windows, "Computer name", s.ComputerName);
        Add(windows, "Uptime", HealthFormat.Uptime(s.Uptime));
        if (s.RestartPending) Add(windows, "Restart pending", "Yes (Windows Update)");
        Add(windows, "Fast Startup", s.FastStartup switch { true => "On", false => "Off", null => "" });
        Add(windows, "Power plan", s.PowerPlan);

        var hardware = new List<HealthFact>();
        Add(hardware, "Manufacturer", s.Manufacturer);
        Add(hardware, "Model", s.Model);
        Add(hardware, "Product family", s.Family);
        Add(hardware, "Motherboard", SystemSummary.ModelName(s.BoardManufacturer, s.BoardProduct));
        Add(hardware, "Chassis", s.Chassis);
        Add(hardware, "Serial number", s.SerialNumber);

        var firmware = new List<HealthFact>();
        Add(firmware, "BIOS vendor", s.BiosVendor);
        Add(firmware, "BIOS version", s.BiosVersion);
        Add(firmware, "BIOS date", s.BiosDate);
        Add(firmware, "Boot mode", s.BootMode, true);

        var security = new List<HealthFact> { new("Secure Boot", s.SecureBootText), new("TPM", s.TpmText) };
        Add(security, "Memory integrity", s.MemoryIntegrity switch { true => "On", false => "Off", null => "" });
        if (s.TestSigning) Add(security, "Test signing", "On");

        var groups = new List<HealthFactGroup> { Group("Windows", windows) };
        if (hardware.Count > 0) groups.Add(Group("This PC", hardware));
        groups.Add(Group("Firmware", firmware));
        groups.Add(Group("Security", security));

        var os = HealthFormat.Join(s.ProductName, s.DisplayVersion, s.Build > 0 ? $"Build {s.Build}" : "");
        return new(HealthSectionId.System, TitleOf(HealthSectionId.System), tone, status,
            HealthFormat.Join(os, s.DeviceName), null, "", headline, subline, groups,
            s.FastStartup == true ? "Fast Startup is on, so Shut down saves part of Windows to disk and the uptime above keeps counting. Only Restart starts Windows from scratch and resets it." : "")
        {
            Metric = s.ProductName.Length > 0 ? s.ProductName : "Windows",
            Stats =
            [
                new("Boot mode", s.BootMode.Length > 0 ? s.BootMode : "Unknown"),
                new("Secure Boot", s.SecureBoot switch { SecureBootState.Enabled => "On", SecureBootState.Disabled => "Off", _ => "Unknown" }),
                new("TPM", s.Tpm switch { TpmState.Version20 => "2.0", TpmState.Version12 => "1.2", TpmState.NotFound => "None", _ => "Unknown" })
            ]
        };
    }

    // ---- Processor ----

    public static HealthSection Processor(CpuInfo c)
    {
        var t = c.Topology;
        var cores = t.Cores == 0 ? "" : t.IsHybrid ? $"{t.Cores} ({t.PerformanceCores} performance + {t.EfficiencyCores} efficiency)" : t.Cores.ToString(CultureInfo.InvariantCulture);
        var facts = new List<HealthFact>();
        Add(facts, "Model", c.Name, true);
        // Only a processor that has been sampled twice has a usage to say; before that nothing is shown, never a made-up 0%.
        if (c.UsagePercent is { } usage) facts.Add(new("Utilization", $"{usage}%"));
        Add(facts, "Vendor", c.Vendor);
        Add(facts, "Architecture", c.Architecture);
        Add(facts, "Physical cores", cores);
        Add(facts, "Logical processors", t.Threads > 0 ? t.Threads.ToString(CultureInfo.InvariantCulture) : "");
        Add(facts, "Base clock", HealthFormat.Clock(c.BaseMhz));
        Add(facts, "Max clock", c.MaxMhz > c.BaseMhz ? HealthFormat.Clock(c.MaxMhz) : "");
        Add(facts, "L1 cache", t.L1Bytes > 0 ? HealthFormat.Bytes(t.L1Bytes) : "");
        Add(facts, "L2 cache", t.L2Bytes > 0 ? HealthFormat.Bytes(t.L2Bytes) : "");
        Add(facts, "L3 cache", t.L3Bytes > 0 ? HealthFormat.Bytes(t.L3Bytes) : "");
        Add(facts, "Socket", c.Socket);
        Add(facts, "Sockets", t.Packages > 1 ? t.Packages.ToString(CultureInfo.InvariantCulture) : "");
        Add(facts, "Virtualization", c.Virtualization switch { true => "On in the firmware", false => "Off or not supported", null => "" }, true);
        Add(facts, "Instruction sets", string.Join(", ", c.InstructionSets));
        Add(facts, "Microcode", c.Microcode);

        var subline = HealthFormat.Join(c.CoreSummary, HealthFormat.Clock(c.BaseMhz) is { Length: > 0 } clock ? "Base clock " + clock : "");
        return new(HealthSectionId.Processor, TitleOf(HealthSectionId.Processor), HealthTone.Neutral, "Info",
            HealthFormat.Join(c.ShortName, c.CoreSummary, HealthFormat.Clock(c.BaseMhz)), null, "", c.ShortName, subline.Length > 0 ? subline : "The processor did not report its cores.",
            [Group("Processor", facts, c.UsagePercent, c.UsagePercent is { } shown ? $"{shown}% in use" : "")],
            "Cache sizes are totals across all cores, the way Task Manager counts them. The base clock is the processor's rated speed; it runs faster than that when it can.")
        {
            Metric = c.ShortName.Length > 0 ? c.ShortName : "Not reported",
            ListLine = c.UsagePercent is { } now ? HealthFormat.Join(c.ShortName, $"{now}% in use") : "",
            Stats = StatsOf(
                ("Cores", t.Cores == 0 ? "" : t.IsHybrid ? $"{t.Cores} ({t.PerformanceCores}P + {t.EfficiencyCores}E)" : $"{t.Cores}"),
                ("Threads", t.Threads > 0 ? $"{t.Threads}" : ""),
                ("Base clock", HealthFormat.Clock(c.BaseMhz)))
        };
    }

    // ---- Memory ----

    public static HealthSection Memory(MemoryInfo m)
    {
        var first = m.InstalledBytes > 0 ? HealthFormat.Bytes(m.InstalledBytes) + (m.Type.Length > 0 ? " " + m.Type : "") : "";
        var summary = HealthFormat.Join(first, m.ConfiguredMts > 0 ? $"{m.ConfiguredMts} MT/s" : "", m.SlotsText);
        var barLabel = m.UsableBytes > 0 ? $"{HealthFormat.Bytes(m.UsedBytes)} of {HealthFormat.Bytes(m.UsableBytes)} in use" : "";

        var facts = new List<HealthFact>();
        Add(facts, "Installed", m.InstalledBytes > 0 ? HealthFormat.Bytes(m.InstalledBytes) : "", true);
        Add(facts, "Usable by Windows", m.UsableBytes > 0 ? HealthFormat.Bytes(m.UsableBytes) : "");
        // Under 64 MB is rounding between how the firmware and Windows count, not memory a person lost.
        Add(facts, "Hardware reserved", m.HardwareReservedBytes >= 64UL * 1024 * 1024 ? HealthFormat.Bytes(m.HardwareReservedBytes) : "");
        Add(facts, "In use", m.UsableBytes > 0 ? $"{HealthFormat.Bytes(m.UsedBytes)} ({m.LoadPercent}%)" : "");
        Add(facts, "Available", m.UsableBytes > 0 ? HealthFormat.Bytes(m.AvailableBytes) : "");
        if (m.CommitTotalBytes > 0)
        {
            Add(facts, "Committed", $"{HealthFormat.Bytes(m.CommitUsedBytes)} of {HealthFormat.Bytes(m.CommitTotalBytes)}");
            Add(facts, "Page file", m.PageFileBytes > 0 ? HealthFormat.Bytes(m.PageFileBytes) : "");
        }
        Add(facts, "Type", m.Type);
        Add(facts, "Configured speed", m.ConfiguredMts <= 0 ? "" : m.IsBelowRatedSpeed ? $"{m.ConfiguredMts} MT/s (rated {m.RatedMts} MT/s — XMP/EXPO may be off)" : $"{m.ConfiguredMts} MT/s");
        Add(facts, "Max supported", m.MaxSupportedBytes > 0 && m.MaxSupportedBytes >= m.InstalledBytes ? HealthFormat.Bytes(m.MaxSupportedBytes) : "");
        Add(facts, "Error correction", m.ErrorCorrection);
        Add(facts, "Slots used", m.SlotsText);

        var groups = new List<HealthFactGroup> { Group("Memory", facts, m.UsableBytes > 0 ? m.LoadPercent : null, barLabel) };
        for (var i = 0; i < m.Modules.Count; i++)
        {
            var x = m.Modules[i];
            var module = new List<HealthFact>();
            Add(module, "Slot", x.Slot.Length > 0 && x.Bank.Length > 0 ? $"{x.Slot} ({x.Bank})" : HealthFormat.First(x.Slot, x.Bank));
            Add(module, "Capacity", HealthFormat.Bytes(x.SizeBytes));
            Add(module, "Type", x.Type);
            var speed = x.ConfiguredMts > 0 ? $"{x.ConfiguredMts} MT/s" + (x.SpeedMts > x.ConfiguredMts ? $" (rated {x.SpeedMts} MT/s)" : "") : x.SpeedMts > 0 ? $"{x.SpeedMts} MT/s" : "";
            Add(module, "Speed", speed);
            Add(module, "Voltage", x.VoltageMillivolts is > 0 and < 5000 ? (x.VoltageMillivolts / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + " V" : "");
            Add(module, "Form factor", x.FormFactor);
            Add(module, "Manufacturer", x.Manufacturer);
            Add(module, "Part number", x.PartNumber);
            groups.Add(Group(m.Modules.Count > 1 ? $"Module {i + 1}" : "Module", module));
        }

        var high = m.IsHighUsage;
        return new(HealthSectionId.Memory, TitleOf(HealthSectionId.Memory), high ? HealthTone.Warn : HealthTone.Good, high ? "High usage" : "Normal",
            summary.Length > 0 ? summary : "Memory size was not reported.", m.UsableBytes > 0 ? m.LoadPercent : null, barLabel,
            $"{m.LoadPercent}% in use",
            high ? "Memory is nearly full. Closing programs you are not using will help if the PC feels slow." : "There is plenty of memory free right now.",
            groups,
            "Windows can use a little less than is fitted, because some is reserved for hardware. Usage is a snapshot of this moment.")
        {
            Metric = first.Length > 0 ? first : "Not reported",
            ListLine = m.UsableBytes > 0 ? HealthFormat.Join(first, $"{HealthFormat.Bytes(m.UsedBytes)} in use ({m.LoadPercent}%)") : "",
            Stats = StatsOf(
                ("In use", m.UsableBytes > 0 ? $"{HealthFormat.Bytes(m.UsedBytes)} ({m.LoadPercent}%)" : ""),
                ("Speed", m.ConfiguredMts > 0 ? $"{m.ConfiguredMts} MT/s" : ""),
                ("Slots", m.SlotCount > 0 && m.Modules.Count > 0 ? $"{Math.Min(m.Modules.Count, m.SlotCount)} of {m.SlotCount}" : ""))
        };
    }

    // ---- Graphics & Displays ----

    public static HealthSection Graphics(GraphicsInfo g)
    {
        var primary = g.Primary;
        var displays = g.Displays.Count == 0 ? "" : g.Displays.Count == 1 ? HealthFormat.Join("1 display", g.Displays[0].Mode) : HealthFormat.Join($"{g.Displays.Count} displays", g.Displays[0].Mode);
        var gpu = primary is null ? "" : HealthFormat.Join(primary.Name, primary.MemoryText);
        var more = g.Gpus.Count > 1 ? $"+{g.Gpus.Count - 1} more graphics {(g.Gpus.Count == 2 ? "adapter" : "adapters")}" : "";
        var summary = HealthFormat.Join(gpu, displays);

        var groups = new List<HealthFactGroup>();
        for (var i = 0; i < g.Gpus.Count; i++)
        {
            var x = g.Gpus[i];
            var facts = new List<HealthFact>();
            Add(facts, "Name", x.Name, true);
            Add(facts, "Vendor", x.Vendor);
            Add(facts, "Video memory", x.DedicatedBytes >= GpuInfo.MinimumDedicated ? HealthFormat.Bytes(x.DedicatedBytes) : "");
            Add(facts, "Shared memory", x.SharedBytes > 0 ? HealthFormat.Bytes(x.SharedBytes) : "");
            Add(facts, "Driver version", x.DriverVersion);
            Add(facts, "Driver model", x.DriverModel);
            Add(facts, "Driver date", x.DriverDate);
            Add(facts, "Driver provider", x.DriverProvider);
            if (ReferenceEquals(x, primary)) Add(facts, "GPU scheduling", g.HardwareScheduling switch { true => "On", false => "Off", null => "" });
            groups.Add(Group(g.Gpus.Count > 1 ? $"Graphics {i + 1}" : "Graphics", facts));
        }
        for (var i = 0; i < g.Displays.Count; i++)
        {
            var x = g.Displays[i];
            var facts = new List<HealthFact>();
            Add(facts, "Monitor", x.Name, true);
            Add(facts, "Resolution", HealthFormat.Resolution(x.Width, x.Height));
            var refresh = HealthFormat.RefreshRate(x.RefreshHertz);
            // A screen on 60 Hz that can do much more is the usual "why does it feel slow" setting, so it is worth a word.
            if (x.RefreshHertz > 0 && x.MaxRefreshHertz >= x.RefreshHertz + 10) refresh += $" (supports up to {HealthFormat.RefreshRate(x.MaxRefreshHertz)})";
            Add(facts, "Refresh rate", refresh);
            Add(facts, "HDR", x.HdrStatus);
            Add(facts, "Color depth", x.BitsPerChannel > 0 ? $"{x.BitsPerChannel}-bit" : "");
            Add(facts, "Scale", x.ScalePercent > 0 ? $"{x.ScalePercent}%" : "");
            Add(facts, "Connection", x.Connection);
            groups.Add(Group(g.Displays.Count > 1 ? $"Display {i + 1}" + (x.IsPrimary ? " (Primary)" : "") : "Display", facts));
        }

        var screen = g.Displays.FirstOrDefault();
        return new(HealthSectionId.Graphics, TitleOf(HealthSectionId.Graphics), HealthTone.Neutral, "Info",
            summary.Length > 0 ? HealthFormat.Join(summary, more) : "Windows did not report a graphics adapter or a display.", null, "",
            primary?.Name ?? "No graphics adapter reported", HealthFormat.Join(primary?.MemoryText, displays, more),
            groups, "Video memory is the card's own memory. Built-in graphics have little of their own and borrow from the PC's memory instead. Only displays that are on now are listed.")
        {
            Metric = primary?.Name ?? "No graphics adapter",
            Stats = StatsOf(
                ("Video memory", primary is null ? "" : primary.DedicatedBytes >= GpuInfo.MinimumDedicated ? HealthFormat.Bytes(primary.DedicatedBytes) : primary.SharedBytes > 0 ? "Shared" : ""),
                ("Resolution", screen is null ? "" : HealthFormat.Resolution(screen.Width, screen.Height)),
                g.Displays.Count > 1 ? ("Displays", $"{g.Displays.Count}") : ("Refresh rate", screen is null ? "" : HealthFormat.RefreshRate(screen.RefreshHertz)))
        };
    }

    // ---- Storage & Drive Health ----

    public static HealthSection Storage(StorageInfo s)
    {
        var system = s.SystemVolume;
        var volumeText = system is null ? "" : $"{system.Letter} {HealthFormat.Bytes(system.FreeBytes)} free of {HealthFormat.Bytes(system.TotalBytes)}";
        var summary = HealthFormat.Join(s.DrivesText, volumeText);
        if (summary.Length == 0) summary = "Windows did not report a drive.";

        var (tone, status, headline, subline) = s switch
        {
            { AnyDriveNeedsAttention: true } => (HealthTone.Warn, "Attention", "A drive reports a problem",
                $"{string.Join(" ", s.Drives.Where(x => x.Grade == DriveGrade.Attention).Select(x => x.Model + ": " + AttentionText(x.Health!)))} Back up what matters to you, then check with the drive's maker."),
            { AnyVolumeLow: true } => (HealthTone.Warn, "Low space", $"{s.Volumes.First(x => x.IsLowOnSpace).Letter} is running low on space",
                "Windows slows down, and cannot install updates, when a drive is nearly full. Cleanup can free some room."),
            { AnyHealthReport: true } => (HealthTone.Good, "Good", "Your drives report no problems", "Each drive's own health report is clean, and there is room to spare."),
            _ => (HealthTone.Neutral, "Info", "Drive health is not reported",
                s.Drives.Count > 0 ? "Windows does not share these drives' health reports without administrator permission, so only their size and type are shown." : "Windows did not report any drive's details.")
        };

        var groups = new List<HealthFactGroup>();
        foreach (var d in s.Drives) groups.Add(Group(d.Model, DriveFacts(d)));
        foreach (var v in s.Volumes)
        {
            var facts = new List<HealthFact>();
            Add(facts, "Free", HealthFormat.Bytes(v.FreeBytes) + $" ({HealthFormat.Whole(v.FreePercent)}%)");
            Add(facts, "Used", HealthFormat.Bytes(v.UsedBytes));
            Add(facts, "Total", HealthFormat.Bytes(v.TotalBytes));
            Add(facts, "File system", v.FileSystem);
            Add(facts, "Encryption", v.EncryptionText);
            if (v.IsLowOnSpace) facts.Add(new("Space", "Low space"));
            groups.Add(Group(HealthFormat.Join(v.Letter, v.Label), facts, v.UsedPercent, $"{HealthFormat.Bytes(v.UsedBytes)} of {HealthFormat.Bytes(v.TotalBytes)} used"));
        }

        var life = s.Drives.Where(x => x.Health is not null).Select(x => x.Health!.LifeRemaining).DefaultIfEmpty(-1).Min();
        return new(HealthSectionId.Storage, TitleOf(HealthSectionId.Storage), tone, status, summary,
            system?.UsedPercent, system is null ? "" : $"{system.Letter} {HealthFormat.Bytes(system.UsedBytes)} of {HealthFormat.Bytes(system.TotalBytes)} used",
            headline, subline, groups,
            "Drive sizes are in the maker's units (1 TB is 1,000 GB); volumes use Windows' (1 GB is 1,024 MB), so a 1 TB drive shows as about 931 GB. Detailed health is read only when the drive shares it without administrator permission.")
        {
            Metric = StorageMetric(s),
            Stats = StatsOf(
                (system is null ? "Free" : $"Free on {system.Letter}", system is null ? "" : HealthFormat.Bytes(system.FreeBytes)),
                ("Drive health", life >= 0 ? $"{life}%" : ""),
                ("Drives", s.Drives.Count > 1 ? SingleKind(s) : ""),
                ("Used", system is null ? "" : $"{HealthFormat.Whole(system.UsedPercent)}%"))
        };
    }

    private static string AttentionText(NvmeHealth h)
    {
        var reasons = new List<string>(h.Warnings);
        if (h.PercentageUsed >= NvmeHealth.WornFrom && (h.CriticalWarning & 0x04) == 0) reasons.Add($"{Math.Min(h.PercentageUsed, 100)}% of its rated life is used");
        if (h.MediaErrors > 0) reasons.Add($"{N(h.MediaErrors)} media {(h.MediaErrors == 1 ? "error" : "errors")}");
        return string.Join("; ", reasons) + ".";
    }

    private static List<HealthFact> DriveFacts(PhysicalDrive d)
    {
        var facts = new List<HealthFact>();
        Add(facts, "Model", d.Model, true);
        Add(facts, "Type", d.Kind);
        Add(facts, "Interface", d.Interface);
        Add(facts, "Capacity", d.SizeBytes > 0 ? HealthFormat.DriveSize(d.SizeBytes) : "");
        Add(facts, "Serial number", d.SerialNumber);
        Add(facts, "Firmware", d.Firmware);
        Add(facts, "TRIM", d.TrimEnabled switch { true => "On", false => "Off", null => "" });
        Add(facts, "Temperature", d.Temperature is { } c ? $"{c} °C" + (d.WarningTemperatureCelsius is { } warn && c >= warn ? $" (at warning threshold {warn} °C)" : "") : "");
        if (d.Health is { } h)
        {
            Add(facts, "Life remaining", $"{h.LifeRemaining}%" + (h.PercentageUsed > 100 ? " (rated life is used up)" : ""));
            Add(facts, "Spare capacity", $"{h.AvailableSpare}%");
            Add(facts, "Total written", HealthFormat.DriveSize((ulong)Math.Min(h.TotalWrittenBytes, ulong.MaxValue / 2.0)));
            Add(facts, "Total read", HealthFormat.DriveSize((ulong)Math.Min(h.TotalReadBytes, ulong.MaxValue / 2.0)));
            Add(facts, "Powered on", h.PowerOnHours > 0 ? $"{N(h.PowerOnHours)} hours" + (h.PowerOnHours >= 48 ? $" (about {HealthFormat.Plural((long)Math.Round(h.PowerOnHours / 24.0), "day")})" : "") : "");
            Add(facts, "Power cycles", N(h.PowerCycles));
            Add(facts, "Unsafe shutdowns", N(h.UnsafeShutdowns));
            Add(facts, "Media errors", N(h.MediaErrors));
            Add(facts, "Warnings", h.Warnings.Count == 0 ? "None" : string.Join("; ", h.Warnings));
        }
        else Add(facts, "Health report", "Detailed SMART health isn't exposed without administrator permission");
        return facts;
    }

    // ---- Network ----

    public static HealthSection Network(NetworkInfo n)
    {
        var primary = n.Primary;
        if (primary is null)
            return new(HealthSectionId.Network, TitleOf(HealthSectionId.Network), HealthTone.Neutral, "Offline", "No active network connection.", null, "",
                "Not connected", "No network adapter is connected right now.", [], "") { Metric = "Offline", MetricNote = "No network adapter is connected right now." };

        var others = n.Adapters.Count > 1 ? $"+{n.Adapters.Count - 1} more" : "";
        var groups = new List<HealthFactGroup>();
        foreach (var a in n.Adapters)
        {
            var facts = new List<HealthFact>();
            Add(facts, "Name", a.Name, true);
            Add(facts, "Hardware", a.Description);
            Add(facts, "Type", a.Kind);
            Add(facts, "Link speed", a.Speed);
            // Live speeds are there only while the connection's details are open and have been measured.
            if (a.DownloadBitsPerSecond is { } download) Add(facts, "Download", HealthFormat.Throughput(download));
            if (a.UploadBitsPerSecond is { } upload) Add(facts, "Upload", HealthFormat.Throughput(upload));
            Add(facts, "IPv4 address", string.Join(", ", a.IPv4));
            Add(facts, "IPv6 address", string.Join(", ", a.IPv6));
            Add(facts, "Default gateway", string.Join(", ", a.Gateways));
            Add(facts, "DNS servers", string.Join(", ", a.Dns));
            Add(facts, "IP assignment", a.IpAssignment);
            Add(facts, "MAC address", a.Mac);
            if (a.Wifi is { } wifi)
            {
                Add(facts, "Wi-Fi network", wifi.Ssid);
                Add(facts, "Signal", wifi.SignalText);
                Add(facts, "Wi-Fi standard", wifi.Standard);
                Add(facts, "Band", wifi.BandText);
                Add(facts, "Security", wifi.Security);
            }
            if (ReferenceEquals(a, primary) && n.ActiveVpns.Count > 0) Add(facts, "Active VPN", string.Join(", ", n.ActiveVpns));
            groups.Add(Group(n.Adapters.Count > 1 ? a.Name : "", facts));
        }
        return new(HealthSectionId.Network, TitleOf(HealthSectionId.Network), HealthTone.Good, "Connected", HealthFormat.Join(primary.Line, others), null, "",
            primary.Kind == "Other" ? "Connected" : $"Connected over {primary.Kind}", HealthFormat.Join(primary.Description, primary.Speed),
            groups, "Only adapters that are connected are listed. Virtual adapters (VPNs, virtual switches) are left out when real ones are present.")
        {
            Metric = primary.Kind == "Other" ? "Connected" : primary.Kind,
            Stats = StatsOf(("Link speed", primary.Speed), ("IPv4", primary.IPv4.FirstOrDefault() ?? ""), ("Gateway", primary.Gateways.FirstOrDefault() ?? ""))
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
        static string Or(string value) => value.Length > 0 ? value : "Not reported";
        QuickSpec[] specs =
        [
            new(HealthSectionId.Processor, "Processor", Or(cpu?.ShortName ?? ""), cpu is null ? "" : CoreCount(cpu.Topology)),
            new(HealthSectionId.Memory, "Memory", Or(memory is null ? "" : MemorySize(memory)), memory is { ConfiguredMts: > 0 } ? $"{memory.ConfiguredMts} MT/s" : ""),
            new(HealthSectionId.Graphics, "Graphics", Or(gpu?.Name ?? ""), gpu?.MemoryText ?? ""),
            new(HealthSectionId.Storage, "Storage", Or(storage is null ? "" : StorageTotal(storage)), storage is null ? "" : SingleKind(storage))
        ];
        var about = new List<HealthFact>();
        if (system is not null)
        {
            Add(about, "Windows", system.ProductName);
            Add(about, "Version", system.DisplayVersion);
            Add(about, "Build", system.Build > 0 ? $"{system.Build}" + (system.Revision > 0 ? $".{system.Revision}" : "") : "");
            Add(about, "Uptime", HealthFormat.Uptime(system.Uptime));
        }
        var portable = system?.Chassis is "Laptop" or "2-in-1 laptop" or "Tablet" or "Handheld";
        return new(system?.DeviceName ?? "This PC", system?.ComputerName ?? Environment.MachineName, system?.OsLine ?? "", system?.UptimeText ?? "", about, specs,
            system is null ? [] : Security(system), portable);
    }

    /// <summary>UEFI, Secure Boot and the TPM as chips for the header. Only what is known to be off is a warning; what is merely not reported stays neutral.</summary>
    public static IReadOnlyList<SecurityChip> Security(SystemSummary s)
    {
        var chips = new List<SecurityChip>();
        if (s.BootMode == "UEFI") chips.Add(new("UEFI", HealthTone.Good));
        else if (s.BootMode == "Legacy BIOS") chips.Add(new("Legacy BIOS", HealthTone.Warn));
        chips.Add(s.SecureBoot switch
        {
            SecureBootState.Enabled => new("Secure Boot", HealthTone.Good),
            SecureBootState.Disabled => new("Secure Boot off", HealthTone.Warn),
            _ => new("Secure Boot unknown", HealthTone.Neutral)
        });
        chips.Add(s.Tpm switch
        {
            TpmState.Version20 => new("TPM 2.0", HealthTone.Good),
            TpmState.Version12 => new("TPM 1.2", HealthTone.Neutral),
            TpmState.NotFound => new("No TPM", HealthTone.Warn),
            _ => new("TPM unknown", HealthTone.Neutral)
        });
        return chips;
    }

    // ---- Headline numbers ----

    /// <summary>"14 cores, 20 threads", or "" when the counts are unknown.</summary>
    public static string CoreCount(CpuTopology t) =>
        t.Cores == 0 ? "" : t.Threads > 0 ? $"{HealthFormat.Plural(t.Cores, "core")}, {HealthFormat.Plural(t.Threads, "thread")}" : HealthFormat.Plural(t.Cores, "core");

    private static string MemorySize(MemoryInfo m) => m.InstalledBytes > 0 ? HealthFormat.Bytes(m.InstalledBytes) + (m.Type.Length > 0 ? " " + m.Type : "") : "";

    private static string StorageTotal(StorageInfo s) =>
        s.TotalDriveBytes > 0 ? HealthFormat.DriveSize(s.TotalDriveBytes) : s.TotalVolumeBytes > 0 ? HealthFormat.Bytes(s.TotalVolumeBytes) : "";

    /// <summary>"NVMe SSD" when every drive is that kind and the kind is known; "3 drives" for a mix; "" otherwise.</summary>
    private static string SingleKind(StorageInfo s)
    {
        var kinds = s.Drives.Select(x => x.Kind).Distinct().ToList();
        if (kinds.Count == 1 && kinds[0] != "Drive") return s.Drives.Count == 1 ? kinds[0] : $"{s.Drives.Count} × {kinds[0]}";
        return s.Drives.Count > 1 ? $"{s.Drives.Count} drives" : "";
    }

    /// <summary>"1 TB NVMe SSD" for one drive; "2 TB" for several, whose kinds go in their own column.</summary>
    public static string StorageMetric(StorageInfo s)
    {
        var total = StorageTotal(s);
        var kind = SingleKind(s);
        if (total.Length == 0) return kind.Length > 0 ? kind : "No drives reported";
        return s.Drives.Count == 1 && kind.Length > 0 ? $"{total} {kind}" : total;
    }

    /// <summary>The battery as a report section, for Copy specs. The page's own battery card has its own, richer view.</summary>
    public static HealthSection Battery(IReadOnlyList<BatteryReading> readings)
    {
        var combined = BatteryReading.CombinedPercent(readings);
        var word = combined is null ? "Unknown" : BatteryReading.GradeFor(combined) switch { BatteryGrade.Good => "Good", BatteryGrade.Fair => "Fair", BatteryGrade.Worn => "Worn", _ => "Unknown" };
        var groups = new List<HealthFactGroup>();
        for (var i = 0; i < readings.Count; i++)
        {
            var r = readings[i];
            var facts = new List<HealthFact>();
            string Capacity(long value) => value <= 0 ? "" : r.Relative ? value.ToString("N0", CultureInfo.InvariantCulture) : value.ToString("N0", CultureInfo.InvariantCulture) + " mWh";
            Add(facts, "Health", r.HealthPercent is { } p ? $"{HealthFormat.Whole(p)}% ({word})" : "Unknown", true);
            Add(facts, "Full charge", Capacity(r.FullChargeCapacity));
            Add(facts, "Design capacity", Capacity(r.DesignCapacity));
            Add(facts, "Cycle count", r.CycleCount is { } cycles ? cycles.ToString("N0", CultureInfo.InvariantCulture) : "");
            Add(facts, "Chemistry", r.Chemistry);
            Add(facts, "Manufacturer", r.Manufacturer);
            Add(facts, "Manufactured", r.ManufactureDate);
            Add(facts, "Status", r.PowerStateText);
            Add(facts, "Charge", r.ChargePercent is { } charge ? $"{HealthFormat.Whole(charge)}%" : "");
            Add(facts, "Power", r.PowerRateText);
            Add(facts, "Voltage", r.VoltageText);
            groups.Add(Group(readings.Count > 1 ? $"Battery {i + 1}" : "", facts));
        }
        var percent = combined is { } c ? $"{HealthFormat.Whole(c)}% of its original capacity" : "Health unknown";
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
        text.AppendLine("TidyWindow system specifications");
        text.AppendLine("Read " + snapshot.TakenAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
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
