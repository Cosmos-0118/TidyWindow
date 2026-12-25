namespace TidyWindow.Next.Core;

/// <summary>Turns the saved records into what a person reads: one entry per real event, then per program, then a few plain observations.</summary>
public static class CrashDigest
{
    private static readonly TimeSpan SameCrash = TimeSpan.FromSeconds(20), SameShutdown = TimeSpan.FromMinutes(10), Loop = TimeSpan.FromMinutes(10), Burst = TimeSpan.FromMinutes(10);

    /// <summary>How long a problem may stay quiet and still be the same one when it returns.</summary>
    private static TimeSpan Quiet(CrashKind kind) => kind switch
    {
        // A failing adapter comes and goes through a session; a service that fails does so at each start of Windows.
        CrashKind.NetworkProblem => TimeSpan.FromHours(3),
        CrashKind.ServiceFailure => TimeSpan.FromHours(12),
        // Still not installed is one problem, however often Windows tried.
        CrashKind.UpdateFailure => TimeSpan.MaxValue,
        _ => Burst
    };

    // An adapter that resets once or twice repaired itself in a second. It is worth a person's attention only when it keeps doing it.
    private const int FewestResets = 3;

    // Files nearly every program loads, so a crash "in" one says nothing about what went wrong.
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "ntdll.dll", "kernelbase.dll", "kernel32.dll", "ucrtbase.dll", "msvcrt.dll", "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll",
        "combase.dll", "rpcrt4.dll", "user32.dll", "win32u.dll", "unknown", ""
    };

    /// <summary>
    /// Windows often records one event several times: a .NET crash is written by both the runtime and Windows, a blue screen by two components, an unclean
    /// shutdown by two more. This keeps one of each, with the details of all, and attaches each crash's Windows report folder. Newest first.
    /// </summary>
    public static IReadOnlyList<CrashEvent> Merge(IEnumerable<CrashEvent> stored)
    {
        var all = stored.OrderBy(x => x.Time).ToList();
        var folders = all.Where(x => x.Kind == CrashKind.Report && x.ReportId.Length > 0 && x.ReportFolder.Length > 0)
            .GroupBy(x => x.ReportId, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.Last().ReportFolder, StringComparer.OrdinalIgnoreCase);
        var visible = all.Where(x => !x.Kind.IsHidden()).ToList();
        var notes = all.Where(x => x.Kind == CrashKind.StopNote).ToList();

        var managed = visible.Where(IsManagedRecord).ToList();
        var used = new HashSet<string>();
        var merged = new List<CrashEvent>();
        foreach (var e in visible.Where(x => !IsManagedRecord(x)))
        {
            var current = e;
            if (e.Kind == CrashKind.AppCrash && !IsManagedRecord(e)
                && managed.FirstOrDefault(m => !used.Contains(m.Id) && m.AppKey == e.AppKey && (m.Time - e.Time).Duration() <= SameCrash) is { } twin)
            {
                used.Add(twin.Id);
                current = e with { Managed = twin.Managed, Detail = Combine(e.Detail, twin.Detail) };
            }
            if (current.ReportFolder.Length == 0 && current.ReportId.Length > 0 && folders.TryGetValue(current.ReportId, out var folder)) current = current with { ReportFolder = folder };
            merged.Add(current);
        }
        // A .NET crash Windows never reported on its own still counts.
        merged.AddRange(managed.Where(x => !used.Contains(x.Id)));

        return CollapseBursts(PairServiceEnds(PairServiceStarts(AttachNotes(DropRepeatedShutdowns(merged), notes))))
            .Where(x => x.Source != "Microsoft-Windows-NDIS" || x.Repeats >= FewestResets)
            .OrderByDescending(x => x.Time).ToList();
    }

    // The driver Windows suspects, and a dump it could not save, are records of their own. Each goes to the nearest blue screen (the dump one also to a plain unexpected
    // shutdown, where it is the only sign there was one). A note with nothing to go to says too little to show.
    private static IEnumerable<CrashEvent> AttachNotes(IEnumerable<CrashEvent> events, List<CrashEvent> notes)
    {
        var list = events.ToList();
        foreach (var note in notes)
        {
            var at = Enumerable.Range(0, list.Count)
                .Where(i => (list[i].Kind == CrashKind.BlueScreen || list[i].Kind == CrashKind.UnexpectedShutdown && note.Module.Length == 0) && (list[i].Time - note.Time).Duration() <= SameShutdown)
                .OrderBy(i => (list[i].Time - note.Time).Duration()).DefaultIfEmpty(-1).First();
            if (at >= 0) list[at] = list[at] with { Module = note.Module.Length > 0 ? note.Module : list[at].Module, Detail = Combine(list[at].Detail, note.Detail) };
        }
        return list;
    }

    // A service that ends with an error can be written twice: 7023 or 7024 gives the error, 7031 or 7034 says it stopped. One problem, one entry.
    private static IEnumerable<CrashEvent> PairServiceEnds(IEnumerable<CrashEvent> events)
    {
        var list = events.ToList();
        var errors = list.Where(x => x.Kind == CrashKind.ServiceFailure && x.EventId is 7023 or 7024).ToList();
        var used = new HashSet<string>();
        foreach (var e in list.Where(x => x.Kind == CrashKind.ServiceFailure && x.EventId is 7031 or 7034))
        {
            var twin = errors.FirstOrDefault(x => !used.Contains(x.Id) && string.Equals(x.App, e.App, StringComparison.OrdinalIgnoreCase) && (x.Time - e.Time).Duration() <= SameCrash);
            if (twin is null) continue;
            used.Add(twin.Id); used.Add(e.Id);
            yield return twin with { Detail = Combine(twin.Detail, e.Detail) };
        }
        foreach (var e in list.Where(x => !used.Contains(x.Id))) yield return e;
    }

    // A service that does not start in time is written twice in the same second: 7009 says how long Windows waited, 7000 that it failed. One problem, one entry.
    private static IEnumerable<CrashEvent> PairServiceStarts(IEnumerable<CrashEvent> events)
    {
        var list = events.ToList();
        var timeouts = list.Where(x => x.Kind == CrashKind.ServiceFailure && x.EventId == 7009).ToList();
        var used = new HashSet<string>();
        foreach (var e in list)
        {
            if (e.Kind == CrashKind.ServiceFailure && e.EventId == 7000
                && timeouts.FirstOrDefault(t => !used.Contains(t.Id) && string.Equals(t.App, e.App, StringComparison.OrdinalIgnoreCase) && (t.Time - e.Time).Duration() <= SameCrash) is { } twin)
            {
                used.Add(twin.Id);
                yield return e with { Detail = Combine(e.Detail, twin.Detail) };
            }
            else if (!(e.Kind == CrashKind.ServiceFailure && e.EventId == 7009)) yield return e;
        }
        foreach (var t in timeouts.Where(x => !used.Contains(x.Id))) yield return t;
    }

    // A failing device or driver can log the same problem dozens of times in a minute. That is one problem, shown once with how often it repeated.
    // App crashes are left alone: three crashes in a row is the information.
    private static IEnumerable<CrashEvent> CollapseBursts(IEnumerable<CrashEvent> events)
    {
        var list = events.ToList();
        foreach (var e in list.Where(x => x.Kind is CrashKind.AppCrash or CrashKind.AppHang or CrashKind.BlueScreen or CrashKind.UnexpectedShutdown)) yield return e;
        var groups = list.Where(x => x.Kind is not (CrashKind.AppCrash or CrashKind.AppHang or CrashKind.BlueScreen or CrashKind.UnexpectedShutdown))
            .GroupBy(SameProblem);
        foreach (var group in groups)
        {
            var quiet = Quiet(group.Key.Kind);
            CrashEvent? last = null;
            var count = 0;
            var began = DateTimeOffset.MinValue;
            foreach (var e in group.OrderBy(x => x.Began))
            {
                if (last is not null && e.Began - last.Time > quiet) { yield return Folded(last, count, began); last = null; count = 0; }
                if (last is null) began = e.Began;
                if (last is null || e.Time >= last.Time) last = e;
                count += e.Count;
            }
            if (last is not null) yield return Folded(last, count, began);
        }
    }

    private static (CrashKind Kind, string Source, int EventId, string Code, string App) SameProblem(CrashEvent e) => e.Kind switch
    {
        // Tried again, an update may fail with another code or as a newer version of itself.
        CrashKind.UpdateFailure => (e.Kind, e.Source, 0, "", CrashKnowledge.UpdateKey(e.App)),
        // One memory test writes its result as two events.
        CrashKind.HardwareError when e.Source == CrashKnowledge.MemoryTest => (e.Kind, e.Source, 0, "", ""),
        _ => (e.Kind, e.Source, e.EventId, e.Code, e.App)
    };

    // An hourly count keeps its id while it grows. The page tells rows apart by id, so the count is part of it here.
    private static CrashEvent Folded(CrashEvent last, int count, DateTimeOffset began) =>
        last with { Id = count > 1 ? $"{last.Id}#{count}" : last.Id, Repeats = count, First = began < last.Time ? began : null };

    private static bool IsManagedRecord(CrashEvent e) => e.Kind == CrashKind.AppCrash && e.Source == ".NET Runtime";

    /// <summary>What makes two crashes "the same": the .NET exception type when there is one (the failing file is then always the same runtime file), else the failing file and code.</summary>
    private static (string Module, string Code, string CodeName) Cause(CrashEvent e) =>
        e.Managed.Length > 0 ? ("", e.Code, e.Managed.Split(':')[0].Trim()) : (e.Module, e.Code, e.CodeName);

    private static (string, string) CauseKey(CrashEvent e) => Cause(e) is var c && c.Module.Length == 0 ? ("", c.CodeName) : (c.Module.ToLowerInvariant(), c.Code);
    private static string Combine(string first, string second) => first.Length == 0 ? second : second.Length == 0 ? first : first + "\n" + second;

    // The record with the most to say wins: the blue screen report (it names the dump), then the power record that carries a stop code, then one that names heat or
    // a freeze as the reason, then the bare ones.
    private static IEnumerable<CrashEvent> DropRepeatedShutdowns(List<CrashEvent> events)
    {
        int Rank(CrashEvent e) => e.Kind == CrashKind.BlueScreen ? (e.Source.Contains("SystemErrorReporting", StringComparison.OrdinalIgnoreCase) ? 4 : 3) : e.EventId is 86 or 142 ? 2 : e.Source == "EventLog" ? 0 : 1;
        var stops = events.Where(x => x.Kind is CrashKind.BlueScreen or CrashKind.UnexpectedShutdown).OrderByDescending(Rank).ThenBy(x => x.Time).ToList();
        var kept = new List<CrashEvent>();
        foreach (var e in stops)
        {
            var twin = kept.Any(k => (k.Time - e.Time).Duration() <= SameShutdown && (k.Code == e.Code || e.Code.Length == 0 || k.Code.Length == 0));
            if (!twin) kept.Add(e);
        }
        return events.Where(x => x.Kind is not (CrashKind.BlueScreen or CrashKind.UnexpectedShutdown)).Concat(kept);
    }

    /// <summary>One entry per program that crashed or froze, most trouble first. <paramref name="days"/> sets how many days the small history chart covers, ending today.</summary>
    public static IReadOnlyList<CrashApp> Apps(IEnumerable<CrashEvent> events, DateTimeOffset now, int days)
    {
        var today = now.Date;
        return events.Where(x => x.Kind.IsApp() && x.AppKey.Length > 0)
            .GroupBy(x => x.AppKey)
            .Select(group =>
            {
                var items = group.OrderByDescending(x => x.Time).ToList();
                var daily = new int[Math.Max(1, days)];
                foreach (var e in items)
                {
                    var ago = (today - e.Time.ToOffset(now.Offset).Date).Days;
                    if (ago >= 0 && ago < daily.Length) daily[daily.Length - 1 - ago]++;
                }
                var signatures = items.Where(x => x.Kind == CrashKind.AppCrash)
                    .GroupBy(CauseKey)
                    .Select(g => { var (module, code, name) = Cause(g.First()); return new CrashSignature(module, code, name, g.Count(), g.Max(x => x.Time)); })
                    .OrderByDescending(x => x.Count).ThenByDescending(x => x.Last).Take(8).ToList();
                return new CrashApp(group.Key, items[0].AppName, items.Select(x => x.AppPath).FirstOrDefault(x => x.Length > 0) ?? "",
                    items.Count(x => x.Kind == CrashKind.AppCrash), items.Count(x => x.Kind == CrashKind.AppHang),
                    items[^1].Time, items[0].Time, items, signatures,
                    items.Select(x => x.AppVersion).Where(x => x.Length > 0).Distinct().ToList(), daily, items.Count(x => x.Kind == CrashKind.AppStartFailure));
            })
            .OrderByDescending(x => x.Total).ThenByDescending(x => x.Last).ToList();
    }

    /// <summary>What the whole list shows that no single row does, most useful first and never more than four.</summary>
    public static IReadOnlyList<CrashInsight> Insights(IEnumerable<CrashEvent> events)
    {
        var list = events.ToList();
        List<CrashInsight> found = [], windows = [];
        var crashes = list.Where(x => x.Kind == CrashKind.AppCrash).ToList();

        var shared = crashes.Where(x => !Generic.Contains(x.Module)).GroupBy(x => x.Module, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Module: g.Key, Apps: g.Select(x => x.AppKey).Distinct().Count())).Where(x => x.Apps >= 3).OrderByDescending(x => x.Apps).FirstOrDefault();
        if (shared.Module is not null)
            found.Add(new($"{shared.Apps} different apps crashed in {shared.Module}",
                $"{shared.Module} is shared by those programs, so the real problem is probably in it (often a driver or a plug-in they all load) rather than in each program. Update or reinstall whatever installed it."));

        var repeat = crashes.GroupBy(x => (x.AppKey, CauseKey(x)))
            .Select(g => (Group: g, Count: g.Count())).Where(x => x.Count >= 3).OrderByDescending(x => x.Count).FirstOrDefault();
        if (repeat.Group is not null)
        {
            var first = repeat.Group.First();
            var (module, code, name) = Cause(first);
            var cause = module.Length == 0 && name.Length > 0 ? $"with {name}" : $"in {new CrashSignature(module, code, name, repeat.Count, first.Time).Label}";
            found.Add(new($"{first.AppName} keeps crashing the same way", $"{repeat.Count} crashes, each {cause}. An update, a reinstall, or turning off an add-on it uses is the likeliest fix."));
        }

        foreach (var app in crashes.GroupBy(x => x.AppKey))
        {
            var times = app.Select(x => x.Time).OrderBy(x => x).ToList();
            var burst = Enumerable.Range(0, times.Count).Select(i => times.Skip(i).TakeWhile(t => t - times[i] <= Loop).Count()).DefaultIfEmpty(0).Max();
            if (burst < 3) continue;
            found.Add(new($"{app.First().AppName} crashed {burst} times within minutes", "It probably crashes again as soon as it starts. Try starting it without restoring its last session, or reinstalling it."));
            break;
        }

        if (list.Count(x => x.Kind == CrashKind.StorageError) >= 2)
            windows.Add(new("Windows reported disk errors", "Check the disk's health (SMART) and back up what matters before anything else."));
        var blue = list.Count(x => x.Kind == CrashKind.BlueScreen);
        if (blue >= 2)
        {
            var common = list.Where(x => x.Kind == CrashKind.BlueScreen && x.CodeName.Length > 0).GroupBy(x => x.CodeName).OrderByDescending(g => g.Count()).FirstOrDefault();
            windows.Add(new($"Windows showed a blue screen {blue} times", common is { } c && c.Count() > 1 ? $"{c.Key} came up {c.Count()} times. See its entry for what that usually means." : "Repeated blue screens usually come from a driver, memory or a disk. See each entry for the stop code."));
        }
        else if (list.Count(x => x.Kind == CrashKind.UnexpectedShutdown) >= 3)
            windows.Add(new($"Windows stopped without shutting down {list.Count(x => x.Kind == CrashKind.UnexpectedShutdown)} times", "Repeated power losses or hard resets point to the power supply or battery, overheating, or a freeze that ended with the power button."));
        if (list.Count(x => x.Kind == CrashKind.DriverReset) >= 3)
            windows.Add(new($"The graphics driver reset {list.Count(x => x.Kind == CrashKind.DriverReset)} times", "Update or cleanly reinstall the graphics driver, and check temperatures under load."));

        // The titles carry no count: a closed observation comes back when its title changes, and these counts change every day.
        foreach (var adapter in list.Where(x => x.Kind == CrashKind.NetworkProblem && x.App.Length > 0).GroupBy(x => x.App).Where(g => g.Count() >= 2).OrderByDescending(g => g.Sum(x => x.Repeats)).Take(1))
            windows.Add(new($"{adapter.Key} keeps resetting",
                $"{Times(adapter.Sum(x => x.Repeats))} in {adapter.Count()} separate spells since {adapter.Min(x => x.Began).ToLocalTime():d MMM}. Install the newest driver from the PC or motherboard maker, then try another cable or port. If you do not use this adapter, turning it off in Device Manager stops it. If a new driver changes nothing, the adapter itself may be failing."));
        foreach (var service in list.Where(x => x.Kind == CrashKind.ServiceFailure && x.App.Length > 0).GroupBy(x => x.App, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() >= 3).OrderByDescending(g => g.Sum(x => x.Repeats)).Take(1))
            windows.Add(new($"The {service.Key} service keeps failing",
                $"{Times(service.Sum(x => x.Repeats))} since {service.Min(x => x.Began).ToLocalTime():d MMM}. Update or reinstall the program it belongs to, or remove that program if you do not use it."));

        // Both sides get a place: a PC with crashing apps still hears about its disk.
        return found.Take(4 - Math.Min(2, windows.Count)).Concat(windows).Take(4).ToList();
    }

    private static string Times(int count) => $"{count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} times";
}
