using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Problems of the PC itself rather than of one app: network, disks, heat, updates. Values are copied from real records where this says so, and from Windows' own event templates otherwise.</summary>
public class SystemProblemTests
{
    private const string Realtek = "Realtek Gaming 2.5GbE Family Controller";
    private static readonly DateTimeOffset T = CrashFixtures.Now;
    private static CrashEvent P(RawEvent raw) => CrashFixtures.Parsed(raw);

    // Real record.
    private static RawEvent Reset(DateTimeOffset time, string adapter = Realtek) => CrashFixtures.Raw("System", "Microsoft-Windows-NDIS", 10400, time,
        ("IfGuid", "{6b00962f-ba06-4c82-8564-5d9b57c0374f}"), ("IfIndex", "11"), ("IfLuid", "1689399616077824"), ("AdapterName", adapter), ("ResetReason", "2"), ("ResetCount", "270"));

    // Real record.
    private static RawEvent Update(int id, DateTimeOffset time, string title, string error = "0x80240016") => id == 20
        ? CrashFixtures.Raw("System", "Microsoft-Windows-WindowsUpdateClient", 20, time, ("errorCode", error), ("updateTitle", title), ("updateGuid", "{6adb8a07-8364-4f59-bed8-7d7afcd814ec}"), ("updateRevisionNumber", "200"))
        : CrashFixtures.Raw("System", "Microsoft-Windows-WindowsUpdateClient", 19, time, ("updateTitle", title), ("updateGuid", "{6adb8a07-8364-4f59-bed8-7d7afcd814ec}"), ("updateRevisionNumber", "200"));

    private static RawEvent Disk(int id, DateTimeOffset time, string device = @"\Device\Harddisk1\DR1") => CrashFixtures.Raw("System", "disk", id, time, ("", device), ("", "0x1c4e2f80"), ("", "1"));

    private static RawEvent Service(int id, DateTimeOffset time, string name, string second) => CrashFixtures.Raw("System", "Service Control Manager", id, time, ("param1", name), ("param2", second));

    private static RawEvent Stop(DateTimeOffset time) => CrashFixtures.Raw("System", "Microsoft-Windows-WER-SystemErrorReporting", 1001, time,
        ("param1", "0x0000003b (0x00000000c0000005, 0xfffff8011a8e5106, 0xffff820d18c063e0, 0x0000000000000000)"), ("param2", @"C:\WINDOWS\Minidump\122326-16500-01.dmp"), ("param3", "2dd9646b"));

    private static RawEvent Suspect(DateTimeOffset time) => CrashFixtures.Raw("System", "Microsoft-Windows-WER-SystemErrorReporting", 1019, time, ("SuspectedDriver", "AMDRyzenMasterDriver.sys"));

    private static CrashHistory Saved(params RawEvent[] raws)
    {
        var history = new CrashHistory(null, () => T);
        history.Add(raws.Select(CrashParser.Parse).OfType<CrashEvent>());
        return history;
    }

    [Fact]
    public void A_flood_of_adapter_resets_is_a_few_entries_and_does_not_push_out_crashes()
    {
        // The shape seen on a real PC: 17,000 resets, one every 5 seconds, in spells of up to three hours.
        var source = new FakeEventSource();
        source.Logs["Application"].Add(CrashFixtures.Crash("old.exe", T.AddDays(-80)));
        for (var spell = 0; spell < 10; spell++)
            for (var i = 0; i < 1700; i++) source.Logs["System"].Add(Reset(T.AddDays(-spell).AddSeconds(-5 * i)));
        source.Logs["System"] = source.Logs["System"].OrderByDescending(x => x.Time).ToList();
        var history = new CrashHistory(null, () => T);
        var scanner = new CrashScanner(source, history, () => T);
        var result = scanner.Scan(CancellationToken.None);
        Assert.True(result.Changed);
        Assert.InRange(history.Count, 11, 60);

        var merged = CrashDigest.Merge(history.All());
        Assert.Contains(merged, x => x.App == "old.exe");
        var spells = merged.Where(x => x.Kind == CrashKind.NetworkProblem).ToList();
        Assert.Equal(10, spells.Count);
        Assert.All(spells, x => Assert.Equal(1700, x.Repeats));
        Assert.Equal(T, spells[0].Time);
        Assert.Equal(T.AddSeconds(-5 * 1699), spells[0].Began);
        Assert.Equal($"The network adapter {Realtek} kept resetting", spells[0].Headline);

        // The same records again, as an overlapping or a full scan gives them, change nothing.
        var again = scanner.Scan(CancellationToken.None, full: true);
        Assert.Equal((0, false), (again.Added, again.Changed));
        Assert.Equal(17000, CrashDigest.Merge(history.All()).Where(x => x.Kind == CrashKind.NetworkProblem).Sum(x => x.Repeats));
    }

    [Fact]
    public void A_growing_count_adds_only_what_is_new_and_survives_a_restart()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tidy-crash-" + Guid.NewGuid().ToString("N"));
        try
        {
            var start = T.AddHours(-1);
            var records = Enumerable.Range(0, 20).Select(i => P(Reset(start.AddMinutes(i)))).Reverse().ToList();
            var history = new CrashHistory(folder, () => T);
            Assert.Equal(10, history.Add(records.Skip(10)));
            var before = Assert.Single(CrashDigest.Merge(history.All()));

            history = new CrashHistory(folder, () => T);
            Assert.Equal(10, history.Add(records.Take(15)));
            var only = Assert.Single(CrashDigest.Merge(history.All()));
            Assert.Equal((20, start, start.AddMinutes(19)), (only.Repeats, only.Began, only.Time));
            // The page tells rows apart by id and would keep showing the old count.
            Assert.NotEqual(before.Id, only.Id);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public void Records_an_earlier_version_saved_one_by_one_are_not_counted_twice()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tidy-crash-" + Guid.NewGuid().ToString("N"));
        try
        {
            var records = Enumerable.Range(0, 3).Select(i => P(Disk(153, T.AddMinutes(-i)))).ToList();
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, "crashes.jsonl"), records.Select(x => $$"""{"Id":"{{x.Id}}","Time":"{{x.Time:O}}","Kind":"StorageError","Source":"disk","EventId":153}"""));
            var history = new CrashHistory(folder, () => T);
            Assert.Equal(3, history.Count);
            history.Add(records);
            Assert.Equal(3, Assert.Single(CrashDigest.Merge(history.All())).Repeats);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public void Hourly_counts_cannot_take_the_room_of_crashes()
    {
        var history = new CrashHistory(null, () => T);
        history.Add([P(CrashFixtures.Crash("old.exe", T.AddDays(-119)))]);
        history.Add(Enumerable.Range(0, 2800).SelectMany(h => new[] { P(Reset(T.AddHours(-h))), P(Reset(T.AddHours(-h), "Second adapter")), P(Disk(153, T.AddHours(-h))) }));
        Assert.Equal(CrashHistory.MaxTallies + 1, history.Count);
        Assert.Contains(history.All(), x => x.App == "old.exe");
    }

    [Fact]
    public void An_adapter_that_reset_once_or_twice_is_not_shown()
    {
        Assert.Empty(CrashDigest.Merge(Saved(Reset(T), Reset(T.AddMinutes(-1))).All()));
        Assert.Single(CrashDigest.Merge(Saved(Reset(T), Reset(T.AddMinutes(-1)), Reset(T.AddMinutes(-2))).All()));
    }

    [Fact]
    public void An_adapter_that_keeps_resetting_is_an_observation_with_a_title_that_does_not_change()
    {
        var spells = Enumerable.Range(0, 3).SelectMany(d => Enumerable.Range(0, 400).Select(i => Reset(T.AddDays(-d).AddSeconds(-5 * i)))).ToArray();
        var insight = Assert.Single(CrashDigest.Insights(CrashDigest.Merge(Saved(spells).All())));
        Assert.Equal($"{Realtek} keeps resetting", insight.Title);
        Assert.StartsWith("1,200 times in 3 separate spells", insight.Detail);
        Assert.Contains("driver", insight.Detail);
        Assert.Contains("Device Manager", insight.Detail);
    }

    [Fact]
    public void Windows_problems_keep_a_place_among_the_observations_when_apps_crash_a_lot()
    {
        var crashes = new[] { "a.exe", "b.exe", "c.exe" }.SelectMany(app => Enumerable.Range(0, 3).Select(i => P(CrashFixtures.Crash(app, T.AddMinutes(-i), "shared.dll"))));
        var events = CrashDigest.Merge(crashes.Concat([P(Disk(7, T)), P(Disk(7, T.AddHours(-2))), P(Stop(T)), P(Stop(T.AddHours(-5)))]));
        var titles = CrashDigest.Insights(events).Select(x => x.Title).ToList();
        Assert.Equal(4, titles.Count);
        Assert.Contains("Windows reported disk errors", titles);
        Assert.Contains("Windows showed a blue screen 2 times", titles);
    }

    [Fact]
    public void Running_out_of_ports_is_a_network_problem_without_an_adapter()
    {
        // Real record: the event carries one empty value.
        var e = P(CrashFixtures.Raw("System", "Tcpip", 4231, T, ("", "")));
        Assert.Equal("Windows ran out of network ports", e.Headline);
        Assert.Contains("netstat", e.Explanation);
        Assert.Single(CrashDigest.Merge([e]));
    }

    [Fact]
    public void The_driver_windows_suspects_is_added_to_its_blue_screen_as_a_lead()
    {
        // Real pair, written in the same second.
        var only = Assert.Single(CrashDigest.Merge([P(Stop(T)), P(Suspect(T))]));
        Assert.Equal("AMDRyzenMasterDriver.sys", only.Module);
        Assert.Contains("AMDRyzenMasterDriver.sys as possibly related", only.Explanation);
        Assert.Contains("not proof", only.Explanation);
        Assert.Contains("Possibly related driver: AMDRyzenMasterDriver.sys", CrashReport.Format([only]));
        Assert.Contains("AMDRyzenMasterDriver.sys", CrashReport.SearchText(only));
    }

    [Fact]
    public void A_note_without_a_blue_screen_is_not_shown_and_goes_to_the_nearest_one()
    {
        Assert.Empty(CrashDigest.Merge([P(Suspect(T))]));
        var merged = CrashDigest.Merge([P(Stop(T)), P(Stop(T.AddHours(-1))), P(Suspect(T.AddHours(-1).AddSeconds(5)))]);
        Assert.Equal(["", "AMDRyzenMasterDriver.sys"], merged.Select(x => x.Module));
    }

    [Fact]
    public void A_dump_windows_could_not_save_is_noted_on_the_shutdown()
    {
        var dump = P(CrashFixtures.Raw("System", "volmgr", 161, T.AddSeconds(-10), ("", @"\Device\HarddiskVolume3")));
        var only = Assert.Single(CrashDigest.Merge([P(CrashFixtures.Raw("System", "Microsoft-Windows-Kernel-Power", 41, T, ("BugcheckCode", "0"))), dump]));
        Assert.Equal(CrashKind.UnexpectedShutdown, only.Kind);
        Assert.Contains("memory dump", only.Detail);
    }

    [Fact]
    public void Heat_and_a_frozen_pc_explain_the_shutdown_they_caused()
    {
        var hot = CrashFixtures.Raw("System", "Microsoft-Windows-Kernel-Power", 86, T, ("ThermalZoneDeviceInstanceLength", "16"), ("ThermalZoneDeviceInstance", @"ACPI\ThermalZone\TZ00"), ("ShutdownTime", "2026-11-03T11:58:00Z"), ("_CRT", "373"));
        var only = Assert.Single(CrashDigest.Merge([P(CrashFixtures.Raw("System", "EventLog", 6008, T.AddSeconds(5))), P(CrashFixtures.Raw("System", "Microsoft-Windows-Kernel-Power", 41, T.AddSeconds(3), ("BugcheckCode", "0"))), P(hot)]));
        Assert.Equal("Windows shut down because the PC was too hot", only.Headline);
        Assert.Contains("TZ00", only.Detail);
        var froze = P(CrashFixtures.Raw("System", "Microsoft-Windows-Kernel-Power", 142, T, ("ResetReasonMask", "1")));
        Assert.Equal("The PC froze and its hardware restarted it", froze.Headline);
    }

    [Fact]
    public void An_update_that_failed_and_then_installed_is_not_a_problem()
    {
        // Real pair: the retry worked five seconds later.
        const string title = "Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.467.69.0) - Current Channel (Broad)";
        var history = Saved(Update(20, T.AddSeconds(-5), title), Update(19, T, title));
        Assert.Equal(0, history.Count);

        // In a later scan, and as a newer version of the same update.
        history = Saved(Update(20, T.AddDays(-1), title));
        Assert.Single(CrashDigest.Merge(history.All()));
        var revision = history.Revision;
        Assert.Equal(0, history.Add([P(Update(19, T, title.Replace("1.467.69.0", "1.467.72.0")))]));
        Assert.Equal(0, history.Count);
        Assert.NotEqual(revision, history.Revision);
    }

    [Fact]
    public void An_update_that_keeps_failing_is_one_entry_however_long_it_takes()
    {
        const string title = "2026-10 Cumulative Update for Windows 11 Version 25H2 for x64-based Systems (KB5070001)";
        var history = Saved(Update(20, T, title, "0x800f0922"), Update(20, T.AddDays(-3), title, "0x80070643"), Update(20, T.AddDays(-9), title, "0x80070643"),
            Update(19, T.AddDays(-10), title), Update(19, T, "Windows Malicious Software Removal Tool x64 - v5.148 (KB890830)"));
        var only = Assert.Single(CrashDigest.Merge(history.All()));
        Assert.Equal((3, "0x800F0922", T.AddDays(-9)), (only.Repeats, only.Code, only.Began));
        Assert.Equal("Windows could not install " + title, only.Headline);
        Assert.Equal("Windows Update KB5070001 0x800F0922", CrashReport.SearchText(only));
    }

    [Fact]
    public void A_store_app_that_did_not_update_is_left_out()
    {
        Assert.Null(CrashParser.Parse(Update(20, T, "9NRZT3Q9R3DL-Microsoft.WindowsAppRuntime.2", "0x80073D02")));
        Assert.NotNull(CrashParser.Parse(Update(20, T, "Realtek - Net - 1168.10.0.0", "0x80070103")));
    }

    [Fact]
    public void Disk_records_name_the_disk_and_a_predicted_failure_says_to_act_now()
    {
        var failing = P(Disk(52, T));
        Assert.Equal("Disk 1", failing.App);
        Assert.Equal("A disk warns that it is about to fail", failing.Headline);
        Assert.Contains("replace", failing.Explanation);
        Assert.Contains("hardware error", P(Disk(154, T)).Headline);
        Assert.Equal(2, CrashDigest.Merge(Saved(Disk(153, T), Disk(153, T.AddSeconds(-5), @"\Device\Harddisk0\DR0")).All()).Count);
    }

    [Theory]
    [InlineData("stornvme")]
    [InlineData("storahci")]
    [InlineData("iaStorVD")]
    public void A_storage_controller_reset_is_a_disk_problem(string driver)
    {
        var e = P(CrashFixtures.Raw("System", driver, 129, T, ("", @"\Device\RaidPort0")));
        Assert.Equal(CrashKind.StorageError, e.Kind);
        Assert.Equal("A drive stopped answering and was reset", e.Headline);
        Assert.Contains("health", e.Explanation);
        Assert.Null(CrashParser.Parse(CrashFixtures.Raw("System", driver, 11, T)));
    }

    [Fact]
    public void File_system_damage_is_read_under_the_name_windows_writes_it_with()
    {
        var e = P(CrashFixtures.Raw("System", "Ntfs", 55, T, ("", ""), ("", "D:")));
        Assert.Equal("The file system on a disk is damaged", e.Headline);
        Assert.Contains("chkdsk", e.Explanation);
        Assert.Contains("D:", e.Detail);
    }

    [Fact]
    public void A_failed_memory_test_is_one_entry()
    {
        var only = Assert.Single(CrashDigest.Merge(Saved(
            CrashFixtures.Raw("System", "Microsoft-Windows-MemoryDiagnostics-Results", 1102, T, ("LaunchType", "Manual")),
            CrashFixtures.Raw("System", "Microsoft-Windows-MemoryDiagnostics-Results", 1202, T, ("CompletionType", "Fail"))).All()));
        Assert.Equal("The Windows memory test found faulty memory", only.Headline);
        Assert.Contains("one memory module at a time", only.Explanation);
    }

    [Fact]
    public void A_device_whose_driver_crashed_is_named()
    {
        var e = P(CrashFixtures.Raw("System", "Microsoft-Windows-DriverFrameworks-UserMode", 10111, T, ("LifetimeId", "{0}"), ("FriendlyName", "Fingerprint Reader"), ("Location", "Port_#0003.Hub_#0001"), ("InstanceId", @"USB\VID_1"), ("RestartCount", "4")));
        Assert.Equal("Fingerprint Reader went offline because its driver crashed", e.Headline);
        Assert.NotEmpty(e.Explanation);
    }

    [Fact]
    public void A_service_that_ends_with_an_error_says_so_and_is_folded_across_starts_of_windows()
    {
        // Real records: an anti-cheat service failing after each of three starts in twenty minutes.
        var merged = CrashDigest.Merge(new[] { 0, 16, 19 }.Select(m => P(Service(7023, T.AddMinutes(-m), "vgc", "%%1"))));
        var only = Assert.Single(merged);
        Assert.Equal(3, only.Repeats);
        Assert.Equal("vgc stopped with an error: it gave no specific reason", only.Headline);
        Assert.Equal("Odd stopped with an error", P(Service(7023, T, "Odd", "%%99999")).Headline);
    }

    [Fact]
    public void A_service_error_and_its_unexpected_stop_are_one_entry()
    {
        // Real pair, written in the same second.
        var error = P(Service(7024, T, "Windows Search", "%%2147749126"));
        var stop = P(CrashFixtures.Raw("System", "Service Control Manager", 7031, T, ("param1", "Windows Search"), ("param2", "1"), ("param3", "30000"), ("param4", "1"), ("param5", "Restart the service")));
        var only = Assert.Single(CrashDigest.Merge([error, stop]));
        Assert.Equal("Windows Search stopped with an error", only.Headline);
        Assert.Equal("0x80040D06", only.Code);
        Assert.Contains("Restart the service", only.Detail);
    }

    [Fact]
    public void Routine_records_from_the_same_components_are_not_problems()
    {
        Assert.Null(CrashParser.Parse(CrashFixtures.Raw("System", "Microsoft-Windows-Kernel-PnP", 219, T, ("DriverName", @"HID\VID_12D1"), ("Status", "3221226341"), ("FailureName", @"\Driver\WUDFRd"))));
        Assert.Null(CrashParser.Parse(CrashFixtures.Raw("System", "Microsoft-Windows-DistributedCOM", 10016, T)));
        Assert.Null(CrashParser.Parse(CrashFixtures.Raw("System", "volmgr", 162, T)));
        Assert.Null(CrashParser.Parse(CrashFixtures.Raw("System", "rt640x64", 2, T)));
        Assert.Null(CrashParser.Parse(CrashFixtures.Raw("System", "Microsoft-Windows-Ntfs", 98, T)));
    }

    [Fact]
    public void Every_source_is_understood_and_floods_are_read_on_their_own()
    {
        foreach (var source in CrashSources.All.Where(x => x.Log == "System"))
            foreach (var id in source.Ids)
                Assert.NotNull(CrashParser.Parse(CrashFixtures.Raw("System", source.Provider, id, T, ("param1", "a"), ("param2", "b"), ("SuspectedDriver", "a.sys"), ("updateTitle", "An update"))));
        var fake = new FakeEventSource();
        new CrashScanner(fake, new CrashHistory(null, () => T), () => T).Scan(CancellationToken.None);
        var network = Assert.Single(fake.Calls, x => x.Query.Contains("Microsoft-Windows-NDIS"));
        Assert.DoesNotContain("Kernel-Power", network.Query);
        Assert.Equal(20000, network.Limit);
        Assert.Contains("stornvme", Assert.Single(fake.Calls, x => x.Query.Contains("storahci")).Query);

        // A later scan has little to read, so it goes through the log once.
        var history = new CrashHistory(null, () => T);
        history.MarkScanned(T.AddHours(-2));
        fake.Calls.Clear();
        new CrashScanner(fake, history, () => T).Scan(CancellationToken.None);
        var system = Assert.Single(fake.Calls, x => x.Log == "System");
        Assert.Contains("Microsoft-Windows-NDIS", system.Query);
        Assert.Equal(20000, system.Limit);
    }

    [Fact]
    public void Plain_words_and_kinds_find_the_new_problems()
    {
        var index = new CrashSearchIndex(CrashDigest.Merge(Saved(Reset(T), Reset(T.AddMinutes(-1)), Reset(T.AddMinutes(-2)), Update(20, T, "Update (KB5070001)", "0x80070643"), Disk(7, T)).All()));
        CrashKind Only(string text) => Assert.Single(index.Search(CrashQuery.Parse(text, T))).Kind;
        Assert.Equal(CrashKind.NetworkProblem, Only("ethernet"));
        Assert.Equal(CrashKind.NetworkProblem, Only("kind:network"));
        Assert.Equal(CrashKind.UpdateFailure, Only("kind:update"));
        Assert.Equal(CrashKind.UpdateFailure, Only("KB5070001"));
        Assert.Equal(3, index.Search(CrashQuery.Parse("kind:windows", T)).Count);
    }
}
