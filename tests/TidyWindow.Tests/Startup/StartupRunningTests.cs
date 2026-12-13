using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Whether a startup item is running: by file for a program, by name for a service, by package for a Store app.</summary>
public sealed class StartupRunningTests
{
    private static StartupEntry Only(FakeStartupPc pc) => StartupScan.Run(pc).Entries.Single();

    [Fact]
    public void AServiceIsRunningWhenWindowsSaysItIsEvenThoughNoImageMatches()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\svc.exe");
        pc.ServiceList.Add(new("Acme", "Acme", "", "\"C:\\Apps\\svc.exe\"", 0x10, 2, false, "LocalSystem", []));
        Assert.False(Only(pc).Running);
        // The service control manager says so; the process list does not need to name its file.
        pc.ServicesUp.Add("Acme");
        Assert.True(Only(pc).Running);
        Assert.True(StartupScan.Find(pc, "service|machine|Acme")!.Running);
    }

    [Fact]
    public void AThirdPartyServiceInsideSvchostIsRunningByItsName()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Windows\System32\svchost.exe", "Microsoft Corporation");
        pc.Add(@"C:\Apps\foo.dll");
        // Listed by its library, which no process has as its image: only its name can say it is running.
        pc.ServiceList.Add(new("FooSvc", "Foo", "", @"C:\Windows\System32\svchost.exe -k Foo", 0x20, 2, false, "LocalSystem", [], ServiceDll: @"C:\Apps\foo.dll"));
        pc.Running.Add(@"C:\Windows\System32\svchost.exe");
        var stopped = Only(pc);
        Assert.Equal(@"C:\Apps\foo.dll", stopped.ExePath);
        Assert.False(stopped.Running);
        pc.ServicesUp.Add("FooSvc");
        Assert.True(Only(pc).Running);
    }

    [Fact]
    public void AStoreAppIsRunningWhenItsPackageHasAnAppRunningNotWhenItsLauncherIs()
    {
        var pc = new FakeStartupPc();
        pc.Store.Add(new("Acme.Blip_abc", "Boot", 2, "Acme.Blip_1_x64__abc", "Blip", "Acme Inc", @"C:\Program Files\WindowsApps\Acme.Blip_1\LaunchAtLogin.exe"));
        // The launcher started the real app and ended, so no image of the startup task is running.
        Assert.False(Only(pc).Running);
        pc.FamiliesUp.Add("Acme.Blip_abc");
        Assert.True(Only(pc).Running);
        Assert.True(StartupScan.Find(pc, "store|user|Acme.Blip_abc|Boot")!.Running);
        // Another package's app says nothing about this one.
        pc.FamiliesUp.Clear(); pc.FamiliesUp.Add("Other.App_abc");
        Assert.False(Only(pc).Running);
    }

    [Fact]
    public void ASpellingOfAPathThatDiffersOnlyInSlashesStillMatchesTheRunningFile()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Program Files\AMD\CNext\CNext\cncmd.exe", "AMD");
        // The task's program was written with a doubled backslash; the running file is spelled the usual way.
        pc.TaskList.Add(new ScheduledStartup(@"\StartCN", "StartCN", "", "AMD", true, "\"C:\\Program Files\\AMD\\CNext\\CNext\\\\cncmd.exe\"", "", true, false, "me"));
        pc.Running.Add(@"C:\Program Files\AMD\CNext\CNext\cncmd.exe");
        Assert.True(Only(pc).Running);
        Assert.True(StartupScan.Find(pc, @"task|user|\StartCN")!.Running);
    }

    [Fact]
    public void ARunKeyWithForwardSlashesAndQuotesMatchesToo()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Runs.Add(new(StartupScope.User, false, "A", "\"C:/Apps/./a.exe\" -x"));
        pc.Running.Add(@"C:\Apps\a.exe");
        Assert.True(Only(pc).Running);
    }

    [Fact]
    public void AnAppThatUpdatedItselfIsStillRunningFromItsOlderVersionFolder()
    {
        var pc = new FakeStartupPc();
        const string root = @"C:\Users\me\AppData\Local\Foo";
        pc.Add($@"{root}\Update.exe", "GitHub"); pc.Add($@"{root}\app-1.0.9001\Foo.exe", "Foo Inc."); pc.Add($@"{root}\app-1.0.9002\Foo.exe", "Foo Inc.");
        pc.Subfolder[root] = [$@"{root}\app-1.0.9001", $@"{root}\app-1.0.9002", $@"{root}\packages"];
        pc.Runs.Add(new(StartupScope.User, false, "Foo", $@"""{root}\Update.exe"" --processStart Foo.exe"));
        // The newest folder is what the entry names; the one still running is the older one.
        pc.Running.Add($@"{root}\app-1.0.9001\Foo.exe");
        var entry = Only(pc);
        Assert.Equal($@"{root}\app-1.0.9002\Foo.exe", entry.ExePath);
        Assert.True(entry.Running);
        Assert.True(StartupScan.Find(pc, "run|user|Run|Foo")!.Running);
        // A program of the same name in the packages folder is not a version of the app.
        pc.Running.Clear(); pc.Running.Add($@"{root}\packages\Foo.exe");
        Assert.False(Only(pc).Running);
    }

    [Fact]
    public void AnUnrelatedProgramInASubfolderDoesNotMakeAnAppRunning()
    {
        var pc = new FakeStartupPc();
        const string steam = @"C:\Program Files (x86)\Steam";
        pc.Add($@"{steam}\steam.exe", "Valve"); pc.Add($@"{steam}\steamapps\common\wallpaper_engine\wallpaper64.exe", "Kristjan");
        pc.Subfolder[steam] = [$@"{steam}\steamapps", $@"{steam}\bin"];
        pc.Runs.Add(new(StartupScope.User, false, "Steam", $"\"{steam}\\steam.exe\" -silent"));
        pc.Running.Add($@"{steam}\steamapps\common\wallpaper_engine\wallpaper64.exe");
        Assert.False(Only(pc).Running);
        Assert.False(StartupScan.Find(pc, "run|user|Run|Steam")!.Running);
        pc.Running.Add($@"{steam}\steam.exe");
        Assert.True(Only(pc).Running);
    }

    [Fact]
    public void AnAppWithNoVersionFoldersIsNotFoundBySiblingFolders()
    {
        var pc = new FakeStartupPc();
        const string root = @"C:\Apps\Tool";
        pc.Add($@"{root}\tool.exe"); pc.Add($@"{root}\bin\tool.exe");
        pc.Subfolder[root] = [$@"{root}\bin"];
        pc.Runs.Add(new(StartupScope.User, false, "Tool", $@"{root}\tool.exe"));
        pc.Running.Add($@"{root}\bin\tool.exe");
        Assert.False(Only(pc).Running);
    }

    [Fact]
    public void AFullScanStillReadsRunningProgramsOnceAndOneItemChecksOnlyItsOwn()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Runs.Add(new(StartupScope.User, false, "A", @"C:\Apps\a.exe"));
        pc.Running.Add(@"C:\Apps\a.exe");
        StartupScan.Run(pc);
        Assert.Equal(1, pc.RunningReads);
        Assert.Equal(0, pc.OneRunningChecks);
        Assert.True(StartupScan.Find(pc, "run|user|Run|A")!.Running);
        Assert.Equal(1, pc.RunningReads);
        Assert.Equal(1, pc.OneRunningChecks);
    }

    [Fact]
    public void RunningStatesCanBeReEvaluatedWithoutScanningAgain()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe"); pc.Add(@"C:\Apps\svc.exe");
        pc.Runs.Add(new(StartupScope.User, false, "A", @"C:\Apps\a.exe"));
        pc.ServiceList.Add(new("Acme", "Acme", "", "\"C:\\Apps\\svc.exe\"", 0x10, 2, false, "LocalSystem", []));
        pc.Store.Add(new("Acme.Blip_abc", "Boot", 2, "Acme.Blip_1_x64__abc", "Blip", "Acme Inc", @"C:\Apps\LaunchAtLogin.exe"));
        var entries = StartupScan.Run(pc).Entries;
        Assert.All(entries, x => Assert.False(x.Running));
        var reads = pc.Reads.Count;

        pc.Running.Add(@"C:\Apps\a.exe"); pc.ServicesUp.Add("Acme"); pc.FamiliesUp.Add("Acme.Blip_abc");
        var now = StartupRunning.Evaluate(pc, entries);
        Assert.All(entries, x => Assert.True(now[x.Id], x.Name));
        // Nothing but what is running was read: no registry, no tasks, no signatures.
        Assert.Equal(reads, pc.Reads.Count);

        pc.Running.Clear();
        Assert.False(StartupRunning.Evaluate(pc, entries)[entries.Single(x => x.Kind == StartupKind.RunKey).Id]);
    }

    [Fact]
    public void RunningStatesCanComeFromASnapshotSoTheProcessListIsNotReadAgain()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Store.Add(new("Acme.Blip_abc", "Boot", 2, "Acme.Blip_1_x64__abc", "Blip", "Acme Inc", @"C:\Apps\LaunchAtLogin.exe"));
        pc.Runs.Add(new(StartupScope.User, false, "A", @"C:\Apps\a.exe"));
        var entries = StartupScan.Run(pc).Entries;
        var snapshot = ProcessSnapshot.Of(
        [
            new ProcessRecord(10, 1, 1, 10, 0, "a", @"C:\Apps\a.exe", null, null),
            new ProcessRecord(11, 1, 1, 11, 0, "Blip", @"C:\Program Files\WindowsApps\Acme.Blip_1\Blip.exe", "Acme.Blip_abc", "Acme.Blip_1_x64__abc")
        ]);
        var runningReads = pc.RunningReads;
        var now = StartupRunning.Evaluate(pc, entries, snapshot);
        Assert.All(entries, x => Assert.True(now[x.Id], x.Name));
        Assert.Equal(runningReads, pc.RunningReads);
        // The processes to wait on are the app's own and the Store app's, never a broker.
        Assert.Equal([10], StartupRunning.Pids(pc, entries.Single(x => x.Kind == StartupKind.RunKey), snapshot).ToArray());
        Assert.Equal([11], StartupRunning.Pids(pc, entries.Single(x => x.Kind == StartupKind.StoreApp), snapshot).ToArray());
    }

    [Fact]
    public void ALauncherWithNothingBehindItIsNeverRunning()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Windows\System32\cmd.exe", "Microsoft Corporation");
        pc.Runs.Add(new(StartupScope.User, false, "Once", @"C:\Windows\System32\cmd.exe /c echo hi"));
        pc.Running.Add(@"C:\Windows\System32\cmd.exe");
        Assert.False(Only(pc).Running);
    }
}

/// <summary>The real PC, read the way the Startup page reads it.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class RealStartupRunningTests
{
    [Fact]
    public void TheRealSystemKnowsWhichFilesServicesAndPackagesAreRunning()
    {
        var system = new WindowsStartupSystem();
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var image = self.MainModule!.FileName;
        Assert.Contains(image, system.RunningImages(), StringComparer.OrdinalIgnoreCase);
        Assert.True(system.IsRunning(image));
        Assert.True(system.IsRunning(image.Replace('\\', '/')));
        Assert.False(system.IsRunning(Path.Combine(Path.GetTempPath(), "not-running-" + Guid.NewGuid().ToString("N") + ".exe")));
        Assert.True(system.IsServiceRunning("EventLog"));
        Assert.Contains("EventLog", system.RunningServices());
        Assert.False(system.IsServiceRunning("NoSuchServiceAnywhere"));
        Assert.False(system.IsPackageRunning("No.Such.Package_0000000000000"));
        // None of Windows' own brokers or hosts makes a package count.
        var families = system.RunningPackageFamilies();
        foreach (var record in ProcessSnapshot.Capture().Processes.Where(x => x.Name is "RuntimeBroker" or "svchost" or "dllhost" && x.PackageFamily is not null))
            if (families.Contains(record.PackageFamily!)) Assert.Contains(ProcessSnapshot.Capture().Processes, x => x.PackageFamily == record.PackageFamily && x.Name is not ("RuntimeBroker" or "svchost" or "dllhost" or "backgroundTaskHost" or "ApplicationFrameHost"));
    }

    [Fact]
    public void ASystemWideScanFindsRunningServicesAndTheyAgreeWithTheServiceList()
    {
        var system = new WindowsStartupSystem();
        var entries = StartupScan.Run(system).Entries;
        var services = ServiceStatusSnapshot.Read();
        foreach (var entry in entries.Where(x => x.Kind == StartupKind.Service && x.Running))
            Assert.True(services.ContainsKey(entry.Key) || system.IsRunning(entry.ExePath), entry.Name);
        foreach (var entry in entries.Where(x => x.Kind == StartupKind.Service && services.ContainsKey(x.Key)))
            Assert.True(entry.Running, entry.Name);
    }
}
