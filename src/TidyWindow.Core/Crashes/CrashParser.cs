using System.Globalization;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>Where crash records live. The scanner asks for exactly these and the parser understands exactly these; one list keeps them agreeing.</summary>
/// <param name="Alone">Read with a query of its own, because it can write thousands of records and would push the rare ones past the limit of a shared query.</param>
internal sealed record CrashSource(string Log, string Provider, int[] Ids, string[]? EventNames = null, bool Alone = false);

internal static class CrashSources
{
    /// <summary>Raised whenever <see cref="All"/> changes, so a history scanned with the old list reads the whole look-back once and picks up what it used to skip.</summary>
    public const int Version = 3;

    /// <summary>The drivers Windows and the common vendors use for NVMe, SATA, RAID and USB drives. All report a reset the same way, as event 129.</summary>
    internal static readonly string[] StorageControllers = ["stornvme", "storahci", "iaStorAC", "iaStorVD", "iaStorA", "secnvme", "UASPStor"];

    // Matching on the component as well as the number matters: other software reuses 1000 and 1002 for its own routine messages.
    public static readonly CrashSource[] All =
    [
        new("Application", "Application Error", [1000]),
        new("Application", "Application Hang", [1002]),
        // 1026 an unhandled exception, 1025 FailFast, 1023 a runtime failure or a program that could not start. The last two often have no other record.
        new("Application", ".NET Runtime", [1023, 1025, 1026]),
        new("Application", "Windows Error Reporting", [1001], ["APPCRASH", "CLR20r3", "BEX", "BEX64", "AppHangB1", "AppHangXProcB1", "AppHangTransient", "MoAppCrash", "MoAppHang", "MoBEX", "LiveKernelEvent"]),
        // 1019 names the driver Windows itself suspects.
        new("System", "Microsoft-Windows-WER-SystemErrorReporting", [1001, 1019]),
        new("System", "volmgr", [161]),
        // 86 a shutdown because of heat, 142 a frozen PC reset by the hardware watchdog.
        new("System", "Microsoft-Windows-Kernel-Power", [41, 86, 142]),
        new("System", "EventLog", [6008]),
        new("System", "Service Control Manager", [7000, 7009, 7023, 7024, 7031, 7034]),
        new("System", "Display", [4101]),
        new("System", "Microsoft-Windows-MemoryDiagnostics-Results", [1102, 1202]),
        // Event 55 is written by the file system driver under its short name; the long name carries 150, a bad spot it moved data away from.
        new("System", "Ntfs", [55]),
        new("System", "Microsoft-Windows-Ntfs", [55, 150]),
        new("System", "Microsoft-Windows-Resource-Exhaustion-Detector", [2004]),
        new("System", "Microsoft-Windows-DriverFrameworks-UserMode", [10111, 10112, 10115, 10116]),
        new("System", "Tcpip", [4231]),
        new("System", "Microsoft-Windows-WHEA-Logger", [1, 16, 17, 18, 19, 20, 22, 23, 46, 47, 48, 49], Alone: true),
        new("System", "disk", [7, 11, 51, 52, 153, 154], Alone: true),
        .. StorageControllers.Select(x => new CrashSource("System", x, [129], Alone: true)),
        new("System", "Microsoft-Windows-NDIS", [10400], Alone: true),
        // 19 is a success: it is read only to clear an earlier failure of the same update.
        new("System", "Microsoft-Windows-WindowsUpdateClient", [19, 20], Alone: true)
    ];
}

/// <summary>Turns what Windows wrote into <see cref="CrashEvent"/>. Pure: the same event always reads the same way, and an event it does not understand is skipped, never guessed.</summary>
public static class CrashParser
{
    public static string IdOf(RawEvent raw) => $"{raw.Log}/{raw.RecordId}/{raw.Time.UtcTicks:x}";

    public static CrashEvent? Parse(RawEvent raw)
    {
        try { return Dispatch(raw); }
        // One record with an unexpected shape must never stop the rest of the scan.
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    private static CrashEvent? Dispatch(RawEvent raw)
    {
        var id = raw.EventId;
        return raw.Provider.ToLowerInvariant() switch
        {
            "application error" when id == 1000 => AppCrash(raw),
            "application hang" when id == 1002 => AppHang(raw),
            ".net runtime" when id is 1023 or 1025 or 1026 => DotNet(raw),
            "windows error reporting" when id == 1001 => Report(raw),
            "microsoft-windows-wer-systemerrorreporting" when id == 1001 => BlueScreen(raw),
            "microsoft-windows-wer-systemerrorreporting" when id == 1019 => raw.Field("SuspectedDriver", 0) is { Length: > 0 } driver ? Make(raw, CrashKind.StopNote) with { Module = driver } : null,
            "volmgr" when id == 161 => Make(raw, CrashKind.StopNote, detail: "Windows tried to save a memory dump and could not."),
            "microsoft-windows-kernel-power" when id == 41 => KernelPower(raw),
            "microsoft-windows-kernel-power" when id == 86 => Make(raw, CrashKind.UnexpectedShutdown, detail: raw.Field("ThermalZoneDeviceInstance", 1) is { Length: > 0 } zone ? $"Temperature sensor: {zone}" : ""),
            "microsoft-windows-kernel-power" when id == 142 => Make(raw, CrashKind.UnexpectedShutdown),
            "eventlog" when id == 6008 => Make(raw, CrashKind.UnexpectedShutdown),
            "service control manager" => Service(raw),
            "display" when id == 4101 => Make(raw, CrashKind.DriverReset, app: raw.At(0)?.Trim() ?? "", detail: raw.At(1) is { Length: > 0 } device ? $"Device: {device.Trim()}" : ""),
            "microsoft-windows-whea-logger" => Make(raw, CrashKind.HardwareError, detail: Whea(id)),
            "microsoft-windows-memorydiagnostics-results" => Make(raw, CrashKind.HardwareError, detail: "The Windows memory test found faulty memory"),
            "disk" => Make(raw, CrashKind.StorageError, app: DiskName(raw.At(0)), detail: Join(Disk(id), DataText(raw))),
            "microsoft-windows-ntfs" when id == 150 => Make(raw, CrashKind.StorageError, detail: Join("A disk has a bad spot, and Windows moved the data away from it", DataText(raw))),
            "ntfs" or "microsoft-windows-ntfs" when id == 55 => Make(raw, CrashKind.StorageError, detail: Join("The file system on a disk is damaged", DataText(raw))),
            "microsoft-windows-resource-exhaustion-detector" when id == 2004 => Make(raw, CrashKind.LowMemory, detail: DataText(raw)),
            "microsoft-windows-driverframeworks-usermode" => Make(raw, CrashKind.DeviceProblem, app: raw.Field("FriendlyName", 1),
                detail: id == 10112 ? "Windows restarted it several times and has now given up." : "Windows is trying to restart it."),
            "microsoft-windows-ndis" when id == 10400 => Make(raw, CrashKind.NetworkProblem, app: raw.Field("AdapterName", 3), detail: ResetReason(raw.Field("ResetReason", 4))),
            "tcpip" when id == 4231 => Make(raw, CrashKind.NetworkProblem, detail: "Every TCP port Windows hands out to programs was in use."),
            "microsoft-windows-windowsupdateclient" when id is 19 or 20 => Update(raw),
            var name when id == 129 && CrashSources.StorageControllers.Contains(name, StringComparer.OrdinalIgnoreCase) =>
                Make(raw, CrashKind.StorageError, app: raw.Provider, detail: Join("A drive stopped answering and was reset", DataText(raw))),
            _ => null
        };
    }

    private static CrashEvent Make(RawEvent raw, CrashKind kind, string app = "", string detail = "", string code = "") => new()
    {
        Id = IdOf(raw), Time = raw.Time, Kind = kind, Source = raw.Provider, EventId = raw.EventId, App = app, Code = code, Detail = detail
    };

    // Store apps update through the same component under a title that starts with their product number. They retry on their own and are not Windows updates.
    private static CrashEvent? Update(RawEvent raw)
    {
        // A success carries no error code, so without names the title is the first value there and the second in a failure.
        var title = raw.Field("updateTitle", raw.EventId == 20 ? 1 : 0);
        if (title.Length == 0 || title.Length > 13 && title[0] == '9' && title[12] == '-' && title[..12].All(char.IsAsciiLetterOrDigit)) return null;
        return raw.EventId == 19 ? Make(raw, CrashKind.UpdateInstalled, app: title) : Make(raw, CrashKind.UpdateFailure, app: title, code: CrashKnowledge.NormalizeCode(raw.Field("errorCode", 0)));
    }

    // Only the reason seen in real records is spelled out; the numbers are not documented.
    private static string ResetReason(string reason) => reason == "2" ? "Reason Windows recorded: the adapter stopped responding to its driver." : reason.Length > 0 ? $"Reason number: {reason}" : "";

    // "\Device\Harddisk1\DR1" is the disk that Disk Management calls Disk 1.
    private static string DiskName(string? device)
    {
        const string prefix = @"\Device\Harddisk";
        if (device?.Trim() is not { } path || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
        var number = new string(path[prefix.Length..].TakeWhile(char.IsAsciiDigit).ToArray());
        return number.Length > 0 ? $"Disk {number}" : "";
    }

    private static CrashEvent AppCrash(RawEvent raw)
    {
        var package = raw.Field("PackageFullName", 13);
        return new()
        {
            Id = IdOf(raw), Time = raw.Time, Kind = CrashKind.AppCrash, Source = raw.Provider, EventId = raw.EventId,
            App = raw.Field("AppName", 0), AppVersion = raw.Field("AppVersion", 1),
            Module = raw.Field("ModuleName", 3), ModuleVersion = raw.Field("ModuleVersion", 4),
            Code = CrashKnowledge.NormalizeCode(raw.Field("ExceptionCode", 6)), Offset = raw.Field("FaultingOffset", 7),
            ProcessId = ProcessId(raw.Field("ProcessId", 8)), AppPath = raw.Field("AppPath", 10), ModulePath = raw.Field("ModulePath", 11),
            ReportId = raw.Field("IntegratorReportId", 12), Detail = package.Length > 0 ? $"Store app package: {package}" : ""
        };
    }

    private static CrashEvent AppHang(RawEvent raw)
    {
        var type = raw.Field("HangType", 9);
        var package = raw.Field("PackageFullName", 7);
        return new()
        {
            Id = IdOf(raw), Time = raw.Time, Kind = CrashKind.AppHang, Source = raw.Provider, EventId = raw.EventId,
            App = raw.Field("AppName", 0), AppVersion = raw.Field("AppVersion", 1), ProcessId = ProcessId(raw.Field("ProcessId", 2)),
            AppPath = raw.Field("ExeFileName", 5), ReportId = raw.Field("ReportId", 6),
            Detail = Join(type.Length > 0 && !type.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? $"Hang type: {type}" : "", package.Length > 0 ? $"Store app package: {package}" : "")
        };
    }

    // The .NET runtime writes one text block of "Label: value" lines: "Application: x.exe", a description, then the exception or message and its stack.
    private static CrashEvent? DotNet(RawEvent raw)
    {
        var text = (raw.At(0) ?? "").Replace("\r\n", "\n").Trim();
        var lines = text.Split('\n');
        int Find(string label) => Array.FindIndex(lines, x => x.StartsWith(label, StringComparison.OrdinalIgnoreCase));
        string Value(string label) => Find(label) is var at and >= 0 ? lines[at][label.Length..].Trim() : "";
        string From(string label)
        {
            var at = Find(label);
            if (at < 0) return "";
            var block = string.Join('\n', lines.Skip(at).Take(24).Select(x => x.TrimEnd()))[label.Length..].Trim();
            return block.Length > 3000 ? block[..3000] + "\n…" : block;
        }
        var app = Value("Application:");
        if (app.Length == 0) return null;
        var description = Value("Description:");
        CrashEvent Crash(CrashKind kind, string managed, string detail, string code = "") => new()
        {
            Id = IdOf(raw), Time = raw.Time, Kind = kind, Source = raw.Provider, EventId = raw.EventId,
            App = app, AppPath = Value("Path:"), Code = code, Managed = managed.Length > 300 ? managed[..300] + "…" : managed, Detail = detail
        };

        if (From("Exception Info:") is { Length: > 0 } exception) return Crash(CrashKind.AppCrash, exception.Split('\n')[0].Trim(), exception, "0xE0434352");
        if (raw.EventId == 1025 || description.Contains("FailFast", StringComparison.OrdinalIgnoreCase))
        {
            var message = From("Message:");
            var reason = message.Split('\n')[0].Trim();
            return Crash(CrashKind.AppCrash, reason.Length > 0 ? $"{CrashKnowledge.FailFast}: {reason}" : CrashKnowledge.FailFast, message, "0x80131623");
        }
        // Written by the .NET host, before the program's own code ran: the runtime it needs is missing, or one of its files is.
        if (description.Contains("A .NET application failed", StringComparison.OrdinalIgnoreCase)) return Crash(CrashKind.AppStartFailure, "", From("Message:"));
        if (description.Contains("internal error", StringComparison.OrdinalIgnoreCase))
        {
            var exit = description.IndexOf("exit code", StringComparison.OrdinalIgnoreCase) is var at and >= 0 ? description[(at + "exit code".Length)..].Trim().TrimEnd('.') : "";
            return Crash(CrashKind.AppCrash, CrashKnowledge.RuntimeFailure, description, CrashKnowledge.TryParse(exit, out _) ? CrashKnowledge.NormalizeCode(exit) : "");
        }
        return null;
    }

    // Reports for crashes and freezes only carry the folder Windows keeps; the crash itself is the other event with the same report number.
    // A kernel event report is a problem of its own, because nothing else records it.
    private static CrashEvent? Report(RawEvent raw)
    {
        var name = raw.Field("EventName", 2);
        var report = raw.Field("ReportId", 19);
        var folder = Unprefixed(raw.Field("StorePath", 16));
        if (name.Equals("LiveKernelEvent", StringComparison.OrdinalIgnoreCase))
        {
            var code = CrashKnowledge.NormalizeCode(raw.Field("P1", 5));
            var known = CrashKnowledge.LiveKernelName(code);
            // Windows writes hundreds of these for harmless self-recoveries. Only the ones with a known meaning are worth a person's attention.
            if (known.Length == 0) return null;
            var kind = known.Contains("isplay", StringComparison.Ordinal) || known.Contains("raphics", StringComparison.Ordinal) ? CrashKind.DriverReset : CrashKind.HardwareError;
            return new() { Id = IdOf(raw), Time = raw.Time, Kind = kind, Source = raw.Provider, EventId = raw.EventId, Code = code, ReportId = report, ReportFolder = folder, Detail = known };
        }
        if (report.Length == 0 && folder.Length == 0) return null;
        return new() { Id = IdOf(raw), Time = raw.Time, Kind = CrashKind.Report, Source = raw.Provider, EventId = raw.EventId, ReportId = report, ReportFolder = folder };
    }

    // "The bugcheck was: 0x000000d1 (0x…, 0x…, 0x…, 0x…). A dump was saved in: C:\Windows\MEMORY.DMP."
    private static CrashEvent BlueScreen(RawEvent raw)
    {
        var text = raw.Field("param1", 0);
        var split = text.IndexOf(' ');
        var code = CrashKnowledge.NormalizeCode(split > 0 ? text[..split] : text);
        var parameters = split > 0 ? text[split..].Trim().Trim('(', ')') : "";
        return new()
        {
            Id = IdOf(raw), Time = raw.Time, Kind = CrashKind.BlueScreen, Source = raw.Provider, EventId = raw.EventId, Code = code,
            DumpFile = raw.Field("param2", 1), ReportId = raw.Field("param3", 2),
            Detail = parameters.Length > 0 ? $"Stop code parameters: {parameters}" : ""
        };
    }

    // Written when Windows starts again after it did not shut down properly. A stop code makes it a blue screen.
    private static CrashEvent KernelPower(RawEvent raw)
    {
        var stop = int.TryParse(raw.Get("BugcheckCode"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
        var notes = new List<string>();
        if (stop > 0)
        {
            var parts = new[] { "BugcheckParameter1", "BugcheckParameter2", "BugcheckParameter3", "BugcheckParameter4" }.Select(x => raw.Get(x)).Where(x => !string.IsNullOrEmpty(x));
            notes.Add($"Stop code parameters: {string.Join(", ", parts)}");
        }
        if (NonZero(raw.Get("PowerButtonTimestamp"))) notes.Add("The power button was held down before the restart.");
        if (NonZero(raw.Get("SleepInProgress"))) notes.Add("It happened while the PC was going to sleep or waking up.");
        return Make(raw, stop > 0 ? CrashKind.BlueScreen : CrashKind.UnexpectedShutdown, detail: string.Join('\n', notes), code: stop > 0 ? $"0x{(uint)stop:X8}" : "");
    }

    private static CrashEvent? Service(RawEvent raw) => raw.EventId switch
    {
        7031 => Make(raw, CrashKind.ServiceFailure, app: raw.Field("param1", 0), detail: raw.Field("param5", 4) is { Length: > 0 } action ? $"Windows is set to: {action}" : ""),
        7034 => Make(raw, CrashKind.ServiceFailure, app: raw.Field("param1", 0)),
        // The service ended itself and gave an error: 7023 a Windows one, 7024 a number only the service knows.
        7023 => Make(raw, CrashKind.ServiceFailure, app: raw.Field("param1", 0), detail: $"{StoppedWithError}: {Win32Message(raw.Field("param2", 1))}".TrimEnd(' ', ':'), code: MessageNumber(raw.Field("param2", 1))),
        7024 => Make(raw, CrashKind.ServiceFailure, app: raw.Field("param1", 0), detail: StoppedWithError, code: MessageNumber(raw.Field("param2", 1))),
        7000 => Make(raw, CrashKind.ServiceFailure, app: raw.Field("param1", 0), detail: $"failed to start: {Win32Message(raw.Field("param2", 1))}".TrimEnd(' ', ':')),
        7009 => Make(raw, CrashKind.ServiceFailure, app: raw.Field("param2", 1), detail: int.TryParse(raw.Field("param1", 0), out var ms) ? $"timed out while starting (waited {ms / 1000} s)" : "timed out while starting"),
        _ => null
    };

    /// <summary>How a service that ended with an error is worded. The headline keys on it.</summary>
    internal const string StoppedWithError = "stopped with an error";

    private static string MessageNumber(string text) => uint.TryParse(text.TrimStart('%'), NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? $"0x{code:X}" : "";

    private static string Whea(int id) => id switch
    {
        16 => "Fatal hardware error (PCI Express)",
        17 => "Corrected hardware error (PCI Express)",
        18 => "Fatal hardware error (machine check)",
        19 => "Corrected hardware error (processor)",
        20 => "Fatal hardware error (AMD processor)",
        22 or 46 or 48 => "Fatal hardware error (memory)",
        23 or 47 or 49 => "Corrected hardware error (memory)",
        _ => "Hardware error reported by the processor or a device"
    };

    private static string Disk(int id) => id switch
    {
        7 => "A disk has a bad block",
        11 => "The disk controller reported an error",
        51 => "A disk error happened during a paging operation",
        52 => "A disk warns that it is about to fail",
        154 => "A disk read or write failed because of a hardware error",
        _ => "A disk read or write had to be retried"
    };

    // Windows often leaves the reason as an unresolved "%%1053" (a Win32 error number). The common ones are spelled out; an unknown one is left out, not shown raw.
    private static string Win32Message(string text) => text.StartsWith("%%", StringComparison.Ordinal) && int.TryParse(text[2..], out var code)
        ? code switch
        {
            1 => "it gave no specific reason",
            2 => "a file it needs was not found",
            87 => "a setting it was given is not valid",
            5 => "access was denied",
            193 => "its program file is not valid",
            1053 => "it did not respond in time",
            1058 => "it is turned off",
            1068 => "a service it depends on failed",
            1069 => "its sign-in failed",
            1275 => "a driver was blocked",
            _ => ""
        }
        : text;

    private static bool NonZero(string? value) => !string.IsNullOrWhiteSpace(value) && value != "0" && !value.Equals("0x0", StringComparison.OrdinalIgnoreCase);
    private static string ProcessId(string value) => CrashKnowledge.TryParse(value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value : "", out var pid) ? pid.ToString(CultureInfo.InvariantCulture) : value;
    private static string Unprefixed(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    private static string Join(params string[] parts) => string.Join('\n', parts.Where(x => x.Length > 0));

    // Values this parser has no meaning for, kept readable rather than dropped.
    private static string DataText(RawEvent raw)
    {
        var text = new StringBuilder();
        foreach (var (name, value) in raw.Data)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            text.Append(name.Length > 0 ? $"{name}: {value.Trim()}" : value.Trim()).Append('\n');
            if (text.Length > 800) break;
        }
        return text.ToString().Trim();
    }
}
