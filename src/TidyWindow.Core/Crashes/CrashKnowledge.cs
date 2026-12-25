namespace TidyWindow.Next.Core;

/// <summary>What the codes in a crash record mean, in words a person can act on. Unknown codes stay as the code; nothing is guessed.</summary>
public static class CrashKnowledge
{
    private static readonly Dictionary<uint, (string Name, string Meaning)> Exceptions = new()
    {
        [0xC0000005] = ("Access violation", "The program used memory it was not allowed to. Usually a bug in the program or in a plug-in or overlay it loaded. When many different programs do this, suspect a driver or failing memory."),
        [0xC0000006] = ("In-page I/O error", "Windows could not read part of a file the program needed, often from a failing disk or a network or removable drive that went away."),
        [0xC0000008] = ("Invalid handle", "The program used something Windows had already closed. A bug in the program."),
        [0xC000001D] = ("Illegal instruction", "The program ran code this processor cannot run, usually from a damaged file or a build for different hardware."),
        [0xC0000017] = ("Out of memory", "The program asked for memory and Windows had none to give. Close other programs, or the program itself may be leaking memory."),
        [0xC0000094] = ("Divide by zero", "The program divided a number by zero. A bug in the program."),
        [0xC0000096] = ("Privileged instruction", "The program tried an operation only Windows itself may do."),
        [0xC00000FD] = ("Stack overflow", "The program called itself too deeply and ran out of working space. A bug in the program."),
        [0xC000027B] = ("Unhandled error in a Windows app", "A Windows app (one built on WinUI or for the Store) hit an error it did not handle, most often in its user interface. Usually a bug in the app; updating or reinstalling it is the likeliest fix."),
        [0xC0000135] = ("DLL not found", "The program needs a shared file that is missing. Reinstalling the program, or the Visual C++ or .NET runtime it relies on, usually fixes this."),
        [0xC0000139] = ("Entry point not found", "A shared file is the wrong version for this program. Reinstalling or updating the program usually fixes this."),
        [0xC0000142] = ("DLL initialization failed", "A shared file refused to start. Often a damaged install or a security tool blocking it."),
        [0xC0000374] = ("Heap corruption", "The program damaged its own memory. A bug in the program or one of its add-ins."),
        [0xC0000409] = ("Stack buffer overrun", "The program (or Windows) stopped it on purpose after detecting corrupted memory. This is a safety stop, and the program or one of its add-ins is the usual cause."),
        [0xC000041D] = ("Unhandled exception in callback", "The program failed while Windows was calling back into it."),
        [0xC0000417] = ("Invalid parameter", "The program passed a value its own runtime rejected. A bug in the program."),
        [0xC06D007E] = ("Module not found", "The program needs a shared file that is missing. Reinstalling it usually fixes this."),
        [0xE0434352] = (".NET exception", "A .NET program hit an error it did not handle. The exception below names the cause."),
        [0x80131506] = ("Fatal .NET runtime error", "The .NET runtime itself failed, usually because native code the program loads damaged its memory, or from a bug in .NET. Updating the program and .NET is the likeliest fix."),
        [0x80131623] = ("Stopped by the program", "The program stopped itself on purpose after finding a problem it could not recover from. Its own message says why."),
        [0xE06D7363] = ("C++ exception", "The program threw an error it did not handle."),
        [0x80000003] = ("Breakpoint", "The program stopped itself on purpose, as a debugger or a built-in check would.")
    };

    private static readonly Dictionary<uint, (string Name, string Meaning)> Bugchecks = new()
    {
        [0x0A] = ("IRQL_NOT_LESS_OR_EQUAL", "A driver or Windows touched memory at the wrong time. Usually a driver."),
        [0x19] = ("BAD_POOL_HEADER", "Windows memory was damaged. A driver or faulty memory."),
        [0x1A] = ("MEMORY_MANAGEMENT", "Windows found a serious problem in how memory is used. Faulty memory or a driver."),
        [0x1E] = ("KMODE_EXCEPTION_NOT_HANDLED", "A driver or Windows component failed. Usually a driver."),
        [0x3B] = ("SYSTEM_SERVICE_EXCEPTION", "Windows code failed while handling a request from a program. Usually a driver."),
        [0x50] = ("PAGE_FAULT_IN_NONPAGED_AREA", "Windows used memory that was not there. Faulty memory, a driver or antivirus software."),
        [0x7A] = ("KERNEL_DATA_INPAGE_ERROR", "Windows could not read something it needed from the disk. A failing disk, cable or controller."),
        [0x7B] = ("INACCESSIBLE_BOOT_DEVICE", "Windows lost the drive it starts from. A storage driver, cable or disk problem."),
        [0x7E] = ("SYSTEM_THREAD_EXCEPTION_NOT_HANDLED", "A system thread failed. Usually a driver."),
        [0x9F] = ("DRIVER_POWER_STATE_FAILURE", "A driver did not handle sleep, wake or shutdown. Update the drivers for the devices that were just used."),
        [0xC2] = ("BAD_POOL_CALLER", "A driver misused memory."),
        [0xC4] = ("DRIVER_VERIFIER_DETECTED_VIOLATION", "Driver Verifier caught a driver misbehaving."),
        [0xC5] = ("DRIVER_CORRUPTED_EXPOOL", "A driver damaged Windows memory."),
        [0xD1] = ("DRIVER_IRQL_NOT_LESS_OR_EQUAL", "A driver touched memory at the wrong time. Update or remove the driver named in the dump."),
        [0xEF] = ("CRITICAL_PROCESS_DIED", "A process Windows cannot run without ended. Damaged system files, a failing disk or a driver."),
        [0xF4] = ("CRITICAL_OBJECT_TERMINATION", "A process Windows cannot run without was stopped. Often a failing disk."),
        [0xFC] = ("ATTEMPTED_EXECUTE_OF_NOEXECUTE_MEMORY", "A driver tried to run code from memory marked as data."),
        [0x101] = ("CLOCK_WATCHDOG_TIMEOUT", "A processor stopped responding. Overclocking, firmware or a failing processor."),
        [0x109] = ("CRITICAL_STRUCTURE_CORRUPTION", "Windows found its own protected data changed. A driver or faulty memory."),
        [0x116] = ("VIDEO_TDR_FAILURE", "The graphics driver stopped responding and could not recover. Update or reinstall the graphics driver and check temperatures."),
        [0x117] = ("VIDEO_TDR_TIMEOUT_DETECTED", "The graphics driver stopped responding. Update or reinstall the graphics driver."),
        [0x119] = ("VIDEO_SCHEDULER_INTERNAL_ERROR", "The graphics driver or hardware failed."),
        [0x124] = ("WHEA_UNCORRECTABLE_ERROR", "The hardware reported an error it could not correct. A processor, memory, disk or overclocking problem."),
        [0x133] = ("DPC_WATCHDOG_VIOLATION", "A driver took too long to respond. Update storage and other drivers, and firmware for SSDs."),
        [0x139] = ("KERNEL_SECURITY_CHECK_FAILURE", "Windows found corrupted data. A driver or faulty memory."),
        [0x13A] = ("KERNEL_MODE_HEAP_CORRUPTION", "A driver damaged Windows memory."),
        [0x154] = ("UNEXPECTED_STORE_EXCEPTION", "The memory store failed. Often a failing SSD or its driver."),
        [0x1CC] = ("EXFAT_FILE_SYSTEM", "An exFAT drive caused a failure."),
        [0x1000007E] = ("SYSTEM_THREAD_EXCEPTION_NOT_HANDLED_M", "A system thread failed. Usually a driver.")
    };

    private static readonly Dictionary<uint, string> LiveKernel = new()
    {
        // Only codes with a documented meaning. Windows writes many more of these reports, and an unexplained one is noise, not information.
        [0x117] = "Display driver stopped responding (timeout)",
        [0x141] = "Display driver stopped responding (GPU hang)",
        [0x144] = "USB 3 controller driver error",
        [0x193] = "Graphics driver error"
    };

    /// <summary>How the parser words a .NET program that stopped itself, and one whose runtime failed. The headline and explanation key on these.</summary>
    internal const string FailFast = "Environment.FailFast", RuntimeFailure = "Fatal error inside the .NET runtime";

    internal const string MemoryTest = "Microsoft-Windows-MemoryDiagnostics-Results";

    /// <summary>What stays the same when an update is offered again as a newer version: its KB number, or the whole title when it has none.</summary>
    internal static string UpdateKey(string title)
    {
        for (var at = title.IndexOf("KB", StringComparison.OrdinalIgnoreCase); at >= 0; at = title.IndexOf("KB", at + 2, StringComparison.OrdinalIgnoreCase))
        {
            var digits = title.Skip(at + 2).TakeWhile(char.IsAsciiDigit).Count();
            if (digits >= 6) return "KB" + title.Substring(at + 2, digits);
        }
        return title.Trim().ToUpperInvariant();
    }

    private static string MeaningOf(uint exception) => Known($"exception_{exception:x8}_meaning", Exceptions[exception].Meaning);

    // The tables above are the English. A language says each entry its own way under a key made from the code.
    private static string Known(string key, string english) => L.Current.Has("crashes.code." + key) ? L.Get("crashes.code." + key) : english;

    /// <summary>Every sentence in the tables with its text key, so the English language file can be checked against them.</summary>
    internal static IEnumerable<(string Key, string English)> Translatable() =>
        Exceptions.SelectMany(x => new[] { ($"crashes.code.exception_{x.Key:x8}_name", x.Value.Name), ($"crashes.code.exception_{x.Key:x8}_meaning", x.Value.Meaning) })
            .Concat(Bugchecks.Select(x => ($"crashes.code.stop_{x.Key:x}_meaning", x.Value.Meaning)))
            .Concat(LiveKernel.Select(x => ($"crashes.code.live_{x.Key:x}", x.Value)));

    public static string ExceptionName(string code) => TryParse(code, out var value) && Exceptions.TryGetValue(value, out var known) ? Known($"exception_{value:x8}_name", known.Name) : "";
    public static string BugcheckName(string code) => TryParse(code, out var value) && Bugchecks.TryGetValue(value, out var known) ? known.Name : "";
    public static string LiveKernelName(string code) => TryParse(code, out var value) && LiveKernel.TryGetValue(value, out var known) ? Known($"live_{value:x}", known) : "";

    /// <summary>"c0000005", "0xC0000005" and "0x0000009f" all become one canonical spelling; text that is not a code is returned as it came.</summary>
    public static string NormalizeCode(string code)
    {
        code = code.Trim();
        if (!TryParse(code, out var value)) return code;
        return value > 0xFFFF || code.Length > 6 ? $"0x{value:X8}" : $"0x{value:X}";
    }

    public static bool TryParse(string text, out uint value)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        return uint.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, null, out value);
    }

    public static string Headline(CrashEvent e)
    {
        var who = e.AppName;
        return e.Kind switch
        {
            CrashKind.AppCrash when e.Managed.StartsWith(FailFast + ": ", StringComparison.Ordinal) => L.Format("crashes.stopped_itself", ("who", who), ("managed", e.Managed[(FailFast.Length + 2)..])),
            CrashKind.AppCrash => e.Managed.Length > 0 ? L.Format("crashes.crashed", ("who", who), ("managed", e.Managed)) : e.Module.Length > 0 ? L.Format("crashes.crashed_in", ("who", who), ("module", e.Module)) : L.Format("crashes.crashed_2", ("who", who)),
            CrashKind.AppStartFailure => L.Format("crashes.could_not_start_2", ("who", who)),
            CrashKind.AppHang => L.Format("crashes.stopped_responding", ("who", who)),
            CrashKind.BlueScreen => e.CodeName.Length > 0 ? L.Format("crashes.windows_showed_a_blue_screen", ("codeName", e.CodeName)) : L.Get("crashes.windows_showed_a_blue_screen_2"),
            CrashKind.UnexpectedShutdown when e.EventId == 86 => L.Get("crashes.windows_shut_down_because_the_pc_was_too_hot"),
            CrashKind.UnexpectedShutdown when e.EventId == 142 => L.Get("crashes.the_pc_froze_and_restarted_itself"),
            CrashKind.UnexpectedShutdown => L.Get("crashes.windows_stopped_without_shutting_down"),
            CrashKind.ServiceFailure => e.Detail.StartsWith(CrashParser.StoppedWithError, StringComparison.Ordinal) || e.Detail.StartsWith("failed", StringComparison.OrdinalIgnoreCase) || e.Detail.StartsWith("timed", StringComparison.OrdinalIgnoreCase) ? $"{who} {e.Detail.Split('\n')[0].TrimEnd('.')}" : L.Format("crashes.stopped_unexpectedly", ("who", who)),
            CrashKind.DriverReset => e.CodeName.Length > 0 ? e.CodeName : e.App.Length > 0 ? L.Format("crashes.the_display_driver_stopped_responding_and", ("who", who)) : e.Detail.Length > 0 ? e.Detail.Split('\n')[0] : L.Get("crashes.a_driver_stopped_responding_and_recovered"),
            CrashKind.HardwareError => e.Detail.Length > 0 ? e.Detail.Split('\n')[0].TrimEnd('.') : L.Get("crashes.windows_reported_a_hardware_error"),
            CrashKind.StorageError => e.Detail.Length > 0 ? e.Detail.Split('\n')[0].TrimEnd('.') : L.Get("crashes.a_disk_reported_an_error"),
            CrashKind.LowMemory => L.Get("crashes.windows_ran_low_on_memory"),
            CrashKind.NetworkProblem => e.App.Length > 0 ? L.Format("crashes.the_network_adapter_kept_resetting", ("who", e.App)) : L.Get("crashes.windows_ran_out_of_network_ports"),
            CrashKind.DeviceProblem => e.App.Length > 0 ? L.Format("crashes.went_offline_because_its_driver_crashed", ("who", e.App)) : L.Get("crashes.a_device_went_offline_because_its_driver"),
            CrashKind.UpdateFailure => L.Format("crashes.windows_could_not_install", ("who", e.App)),
            _ => L.Get("crashes.report")
        };
    }

    public static string Explain(CrashEvent e)
    {
        if (e.Kind == CrashKind.BlueScreen && TryParse(e.Code, out var stop) && Bugchecks.TryGetValue(stop, out var bug)) return $"{Known($"stop_{stop:x}_meaning", bug.Meaning)} {Suspect(e)}".TrimEnd();
        if (e.Kind == CrashKind.BlueScreen) return Suspect(e);
        if (e.Kind == CrashKind.AppHang) return L.Get("crashes.the_program_stopped_answering_windows_so");
        if (e.Kind == CrashKind.AppStartFailure) return StartFailure(e.Detail);
        // A .NET crash is often also written by Windows under a native code such as an access violation. The .NET record names the real cause, so it decides.
        if (e.Kind == CrashKind.AppCrash && e.Managed.Length > 0)
            return MeaningOf(e.Managed.StartsWith(FailFast, StringComparison.Ordinal) ? 0x80131623 : e.Managed == RuntimeFailure ? 0x80131506 : 0xE0434352);
        if (e.Kind == CrashKind.AppCrash && TryParse(e.Code, out var code) && Exceptions.ContainsKey(code)) return MeaningOf(code);
        return e.Kind switch
        {
            CrashKind.UnexpectedShutdown when e.EventId == 86 => L.Get("crashes.a_part_reached_the_temperature_at_which"),
            CrashKind.UnexpectedShutdown when e.EventId == 142 => L.Get("crashes.windows_stopped_responding_completely"),
            CrashKind.UnexpectedShutdown => L.Get("crashes.windows_lost_power_or_was_reset_before_it"),
            CrashKind.ServiceFailure => L.Get("crashes.a_windows_background_service_ended"),
            CrashKind.DriverReset => L.Get("crashes.windows_reset_the_graphics_driver_after"),
            CrashKind.HardwareError when e.Source == MemoryTest => L.Get("crashes.faulty_memory_causes_crashes_and_damaged"),
            CrashKind.HardwareError => L.Get("crashes.the_processor_memory_or_a_device_reported"),
            CrashKind.NetworkProblem => e.App.Length > 0 ? L.Get("crashes.windows_had_to_restart_this_adapter") : L.Get("crashes.no_new_connections_could_be_made"),
            CrashKind.DeviceProblem => L.Get("crashes.the_device_may_stop_working_for_a_moment"),
            CrashKind.UpdateFailure => L.Get("crashes.this_update_has_not_been_installed_since"),
            CrashKind.StorageError when e.Source == "disk" && e.EventId == 52 => L.Get("crashes.the_disk_itself_reports_that_it_may_fail"),
            CrashKind.StorageError when e.EventId == 129 => L.Get("crashes.a_drive_or_its_controller_did_not_answer"),
            CrashKind.StorageError when e.EventId == 55 => L.Get("crashes.part_of_the_disks_own_index_is_damaged"),
            CrashKind.StorageError => L.Get("crashes.windows_hit_a_problem_reading_or_writing"),
            CrashKind.LowMemory => L.Get("crashes.windows_ran_short_of_memory_and_may_have"),
            _ => ""
        };
    }

    // Windows says "possibly related", and that is all the record proves.
    private static string Suspect(CrashEvent e) => e.Module.Length > 0 ? L.Format("crashes.windows_names_as_possibly_related", ("driver", e.Module)) : "";

    private static string StartFailure(string message) =>
        message.Contains("install or update .NET", StringComparison.OrdinalIgnoreCase) || message.Contains("framework", StringComparison.OrdinalIgnoreCase)
            ? L.Get("crashes.the_version_of_net_this_program_needs_is")
        : message.Contains("does not exist", StringComparison.OrdinalIgnoreCase) || message.Contains("not found", StringComparison.OrdinalIgnoreCase)
            ? L.Get("crashes.one_of_the_programs_own_files_is_missing")
        : L.Get("crashes.net_could_not_start_this_program_the");
}
