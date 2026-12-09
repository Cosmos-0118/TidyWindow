using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class SystemCleanTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-system-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTools tools = new();

    public SystemCleanTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private CleanupContext Context(bool admin = true) => new()
    {
        Variable = name => name switch { "WINDIR" => Path.Combine(root, "Windows"), "SYSTEMDRIVE" => root, "USERPROFILE" => Path.Combine(root, "Users", "me"), "LOCALAPPDATA" => Path.Combine(root, "Users", "me", "AppData", "Local"), _ => null },
        IsAdministrator = admin, Now = () => Now, RunningProcesses = () => new HashSet<string>(), Parallelism = 4,
        HandlerFolders = name => name == "Missing" ? null : []
    };

    private static CleanupRule Rule(string id, CleanupAction action, string[]? paths = null, bool admin = true) =>
        new() { Id = id, Group = "Windows", Name = id, Detail = "x", Admin = admin, Action = action, Paths = paths ?? [] };

    private string Make(string relative, int bytes, int ageDays = 10)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-ageDays));
        return path;
    }

    private sealed class FakeTools : ISystemTools
    {
        public readonly List<string> Commands = [];
        public readonly List<(string Handler, bool On)> Handlers = [];
        public int ExitCode;
        public long Free = 1_000;
        public long FreeAfter = 1_000;
        public Action? OnRun;
        private bool ran;
        public string Output = "";
        /// <summary>When set, a program that returns output (the component store analysis) waits for this before it answers.</summary>
        public TaskCompletionSource? Hold;
        /// <summary>Whether the last program was given a token that a stop request could cancel.</summary>
        public bool LastCancellable;
        public Task<int> RunAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Commands.Add(Path.GetFileName(fileName) + " " + string.Join(' ', arguments));
            LastCancellable = cancellationToken.CanBeCanceled;
            ran = true; OnRun?.Invoke();
            return Task.FromResult(ExitCode);
        }
        public async Task<(int ExitCode, string Output)> RunForOutputAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (Hold is not null) await Hold.Task.WaitAsync(cancellationToken);
            return (await RunAsync(fileName, arguments, timeout, cancellationToken), Output);
        }
        public void SetCleanupHandler(string handler, int slot, bool enabled) => Handlers.Add((handler, enabled));
        /// <summary>How many handler switches had happened each time the slot was swept.</summary>
        public readonly List<int> Sweeps = [];
        public void ClearCleanupHandlers(int slot) => Sweeps.Add(Handlers.Count);
        public long FreeBytes(string drive) => ran ? FreeAfter : Free;
    }

    [Fact]
    public async Task DiskCleanupHandlersAreSwitchedOnRunTogetherAndAlwaysSwitchedBackOff()
    {
        tools.Free = 1_000; tools.FreeAfter = 6_000;
        var rule = new CleanupRule { Id = "drivers", Group = "Windows", Name = "d", Admin = true, Action = CleanupAction.DiskCleanup, Handlers = ["Device Driver Packages", "Missing", "Language Pack"] };
        var report = await new SystemCleanJob(Context(), tools).RunAsync([rule], ["drivers"]);
        Assert.Equal(["cleanmgr.exe /sagerun:5099"], tools.Commands);
        Assert.Equal([("Device Driver Packages", true), ("Language Pack", true), ("Device Driver Packages", false), ("Language Pack", false)], tools.Handlers);
        Assert.Equal(5_000, report.Result.FreedBytes);
    }

    [Fact]
    public async Task EveryDiskCleanupRunStartsFromASweptSlotSoNoStaleHandlerRuns()
    {
        var disk = new CleanupRule { Id = "drivers", Group = "Windows", Name = "d", Admin = true, Action = CleanupAction.DiskCleanup, Handlers = ["Device Driver Packages"] };
        var previous = new CleanupRule { Id = "old", Group = "Windows", Name = "o", Admin = true, Action = CleanupAction.PreviousWindows, Paths = [Path.Combine(root, "Windows.old")] };
        Make("Windows.old/x.bin", 10);
        await new SystemCleanJob(Context(), tools).RunAsync([disk, previous], ["drivers", "old"]);
        // The sweep happens before the first handler is armed for each run, never in the middle of one.
        Assert.Equal(2, tools.Sweeps.Count);
        Assert.Equal(0, tools.Sweeps[0]);
        Assert.Equal(2, tools.Sweeps[1]);
    }

    [Fact]
    public async Task ADiskCleanupFailureStillSwitchesTheHandlersOffAndIsReported()
    {
        tools.ExitCode = 7;
        var rule = new CleanupRule { Id = "drivers", Group = "Windows", Name = "d", Admin = true, Action = CleanupAction.DiskCleanup, Handlers = ["Device Driver Packages"] };
        var report = await new SystemCleanJob(Context(), tools).RunAsync([rule], ["drivers"]);
        Assert.Equal(1, report.Result.Failed);
        Assert.Equal(("Device Driver Packages", false), tools.Handlers.Last());
        Assert.Contains(report.Notes, x => x.Contains("error code 7"));
    }

    [Fact]
    public async Task OnlyRulesMarkedForAdministratorsCanRunInTheHelper()
    {
        var rule = new CleanupRule { Id = "drivers", Group = "Windows", Name = "d", Admin = false, Action = CleanupAction.DiskCleanup, Handlers = ["Device Driver Packages"] };
        var report = await new SystemCleanJob(Context(), tools).RunAsync([rule], ["drivers"]);
        Assert.Empty(tools.Commands);
        Assert.Equal(0, report.Result.FreedBytes);
    }

    [Fact]
    public async Task WithoutAdministratorRightsNothingIsTouched()
    {
        var file = Make("Windows/Temp/a.tmp", 100);
        var rules = new[] { new CleanupRule { Id = "windows-temp", Group = "Windows", Name = "t", Admin = true, Paths = ["%WINDIR%\\Temp"] } };
        var report = await new SystemCleanJob(Context(admin: false), tools).RunAsync(rules, ["windows-temp"]);
        Assert.True(File.Exists(file));
        Assert.Equal(0, report.Result.FreedBytes);
        Assert.NotEmpty(report.Notes);
        Assert.Empty(tools.Commands);
    }

    [Fact]
    public async Task OnlyRulesMarkedForAdministratorsCanRunInTheElevatedJob()
    {
        var file = Make("Users/me/AppData/Local/Temp/a.tmp", 100);
        var rules = new[] { new CleanupRule { Id = "user-temp", Group = "Windows", Name = "t", Paths = ["%LOCALAPPDATA%\\Temp"] } };
        var report = await new SystemCleanJob(Context(), tools).RunAsync(rules, ["user-temp"]);
        Assert.True(File.Exists(file));
        Assert.Equal(0, report.Result.Removed);
    }

    [Fact]
    public async Task FileRulesInProtectedWindowsFoldersAreCleanedThroughTheNormalCleaner()
    {
        Make("Windows/SoftwareDistribution/Download/pkg/a.cab", 400);
        var rules = new[] { new CleanupRule { Id = "update-downloads", Group = "Windows", Name = "u", Admin = true, Paths = ["%WINDIR%\\SoftwareDistribution\\Download"] } };
        var report = await new SystemCleanJob(Context(), tools).RunAsync(rules, ["update-downloads"]);
        Assert.Equal(400, report.Result.FreedBytes);
        Assert.False(File.Exists(Path.Combine(root, "Windows", "SoftwareDistribution", "Download", "pkg", "a.cab")));
        Assert.True(Directory.Exists(Path.Combine(root, "Windows", "SoftwareDistribution", "Download")));
    }

    [Fact]
    public async Task ComponentStoreCleanupUsesDismAndMeasuresTheFreeSpaceGained()
    {
        tools.FreeAfter = 5_000;
        var report = await new SystemCleanJob(Context(), tools).RunAsync([Rule("component-store", CleanupAction.ComponentStore)], ["component-store"]);
        Assert.Equal("Dism.exe /Online /Cleanup-Image /StartComponentCleanup", Assert.Single(tools.Commands));
        Assert.Equal(4_000, report.Result.FreedBytes);
    }

    [Fact]
    public async Task ADismFailureIsReportedNotHidden()
    {
        tools.ExitCode = 5;
        var report = await new SystemCleanJob(Context(), tools).RunAsync([Rule("component-store", CleanupAction.ComponentStore)], ["component-store"]);
        Assert.Equal(1, report.Result.Failed);
        Assert.Contains(report.Notes, x => x.Contains("error code 5"));
    }

    [Fact]
    public async Task APendingUpdateDismErrorIsExplainedInPlainLanguage()
    {
        tools.ExitCode = unchecked((int)0x800F0806); // -2146498554 (CBS_E_PENDING)
        var report = await new SystemCleanJob(Context(), tools).RunAsync([Rule("component-store", CleanupAction.ComponentStore)], ["component-store"]);
        Assert.Equal(1, report.Result.Failed);
        Assert.Contains(report.Notes, x => x.Contains("pending update") && x.Contains("0x800F0806"));
    }

    [Fact]
    public async Task HResultRebootRequiredFromDismCountsAsSuccessWithRestartNote()
    {
        tools.ExitCode = unchecked((int)0x80070BC2);
        tools.FreeAfter = 3_000;
        var report = await new SystemCleanJob(Context(), tools).RunAsync([Rule("component-store", CleanupAction.ComponentStore)], ["component-store"]);
        Assert.Equal(0, report.Result.Failed);
        Assert.Equal(2_000, report.Result.FreedBytes);
        Assert.Contains(report.Notes, x => x.Contains("needs a restart"));
    }

    [Fact]
    public async Task AnUnknownNegativeDismErrorIsFormattedAsHex()
    {
        tools.ExitCode = unchecked((int)0x800F0999);
        var report = await new SystemCleanJob(Context(), tools).RunAsync([Rule("component-store", CleanupAction.ComponentStore)], ["component-store"]);
        Assert.Equal(1, report.Result.Failed);
        Assert.Contains(report.Notes, x => x.Contains("0x800F0999") && !x.Contains("-2146498"));
    }

    [Fact]
    public async Task PreviousWindowsUsesTheDiskCleanupHandlerAndAlwaysSwitchesItBackOff()
    {
        var old = Make("Windows.old/Windows/x.dll", 900);
        tools.OnRun = () => Directory.Delete(Path.Combine(root, "Windows.old"), true);
        var rule = Rule("previous-windows", CleanupAction.PreviousWindows, ["%SYSTEMDRIVE%\\Windows.old"]);
        var report = await new SystemCleanJob(Context(), tools).RunAsync([rule], ["previous-windows"]);
        Assert.Contains("cleanmgr.exe /sagerun:5099", tools.Commands);
        Assert.Equal([("Previous Installations", true), ("Previous Installations", false)], tools.Handlers);
        Assert.Equal(900, report.Result.FreedBytes);
        Assert.False(File.Exists(old));
    }

    [Fact]
    public async Task APreviousWindowsFolderThatSurvivesIsNotCountedAsFreed()
    {
        Make("Windows.old/Windows/x.dll", 900);
        var rule = Rule("previous-windows", CleanupAction.PreviousWindows, ["%SYSTEMDRIVE%\\Windows.old"]);
        var report = await new SystemCleanJob(Context(), tools).RunAsync([rule], ["previous-windows"]);
        Assert.Equal(0, report.Result.FreedBytes);
        Assert.Contains(report.Notes, x => x.Contains("did not remove"));
        Assert.Equal(("Previous Installations", false), tools.Handlers.Last());
    }

    [Fact]
    public async Task HibernationIsTurnedOffWithPowercfgAndItsFileSizeIsReported()
    {
        var hiberfil = Make("hiberfil.sys", 2048);
        tools.OnRun = () => File.Delete(hiberfil);
        var report = await new SystemCleanJob(Context(), tools).RunAsync([Rule("hibernation", CleanupAction.Hibernation)], ["hibernation"]);
        Assert.Equal("powercfg.exe /hibernate off", Assert.Single(tools.Commands));
        Assert.Equal(2048, report.Result.FreedBytes);
    }

    [Fact]
    public async Task HibernationIsOnlyCountedAsFreedWhenTheFileIsReallyGone()
    {
        Make("hiberfil.sys", 2048);
        var report = await new SystemCleanJob(Context(), tools).RunAsync([Rule("hibernation", CleanupAction.Hibernation)], ["hibernation"]);
        Assert.Equal(0, report.Result.FreedBytes);
        Assert.Equal(0, report.Result.Failed);
        Assert.Contains(report.Notes, x => x.Contains("not removed the hibernation file"));
    }

    [Fact]
    public async Task AStopRequestLetsDismFinishAndKeepsWhatItFreed()
    {
        Make("hiberfil.sys", 2048);
        tools.FreeAfter = 5_000;
        using var cancel = new CancellationTokenSource();
        // The stop arrives while DISM is running: it is not killed, what it freed is counted, and nothing after it runs.
        tools.OnRun = () => cancel.Cancel();
        var rules = new[] { Rule("component-store", CleanupAction.ComponentStore), Rule("hibernation", CleanupAction.Hibernation) };
        var report = await new SystemCleanJob(Context(), tools).RunAsync(rules, ["component-store", "hibernation"], null, cancel.Token);
        Assert.Equal(["Dism.exe /Online /Cleanup-Image /StartComponentCleanup"], tools.Commands);
        Assert.False(tools.LastCancellable);
        Assert.True(report.Result.Stopped);
        Assert.Equal(4_000, report.Result.FreedBytes);
        Assert.Equal(0, report.Result.Failed);
        Assert.Contains(SystemCleanJob.StoppedNote, report.Notes);
    }

    [Fact]
    public void AComponentStoreReportWhosePartsOutweighTheWholeIsNotTrusted() =>
        Assert.Null(ComponentStoreAnalysis.Reclaimable("a : 1 GB\nb : 1 GB\nc : 1 GB\nd : 3 GB\ne : 2 GB\n"));

    [Fact]
    public async Task SystemActionsAreMeasuredButNotRunByTheNormalCleaner()
    {
        Make("hiberfil.sys", 2048);
        var rules = new[] { Rule("hibernation", CleanupAction.Hibernation), Rule("component-store", CleanupAction.ComponentStore) };
        var findings = await new CleanupScanner(Context(admin: false)).ScanAsync(rules);
        Assert.Equal(2048, findings[0].Bytes);
        Assert.True(findings[1].Unmeasured && findings[1].HasContent);
        Assert.All(findings, x => Assert.True(x.NeedsAdmin));
        var result = await new CleanupCleaner(Context(admin: false)).CleanAsync(findings);
        Assert.Equal(0, result.Removed + result.Failed);
        Assert.Empty(tools.Commands);
    }

    [Fact]
    public async Task TheHelperAndTheAppTalkOverThePipeEndToEnd()
    {
        Make("Windows/SoftwareDistribution/Download/a.cab", 300);
        Make("Windows/SoftwareDistribution/Download/b.cab", 200);
        CleanupRule[] catalog = [new CleanupRule { Id = "update-downloads", Group = "Windows", Name = "Windows Update downloads", Admin = true, Paths = ["%WINDIR%\\SoftwareDistribution\\Download"] }];
        var seen = new List<CleanupProgress>();
        var launcher = new SystemCleanLauncher((pipe, ids) => Task.Run(async () =>
            Assert.Equal(0, await SystemCleanHost.RunAsync([SystemCleanHost.Command, pipe, string.Join(",", ids)], catalog, Context(), tools))));
        var report = await launcher.RunAsync(["update-downloads"], new Collect(seen));
        Assert.True(report.Result.FreedBytes > 0, string.Join(" / ", report.Notes));
        Assert.Equal(500, report.Result.FreedBytes);
        Assert.Equal(2, report.Result.Removed);
        Assert.Contains(seen, x => x.Name == "Windows Update downloads");
    }

    [Fact]
    public async Task ALongSystemStepIsAnnouncedBeforeItRuns()
    {
        Make("hiberfil.sys", 800);
        CleanupRule[] catalog = [new CleanupRule { Id = "hibernation", Group = "Windows", Name = "Hibernation file", Admin = true, Action = CleanupAction.Hibernation, Paths = ["%SYSTEMDRIVE%\\hiberfil.sys"] }];
        var seen = new List<CleanupProgress>();
        var launcher = new SystemCleanLauncher((pipe, ids) => Task.Run(async () =>
            Assert.Equal(0, await SystemCleanHost.RunAsync([SystemCleanHost.Command, pipe, string.Join(",", ids)], catalog, Context(), tools))));
        var report = await launcher.RunAsync(["hibernation"], new Collect(seen));
        Assert.Contains(seen, x => x is { Starting: true, Name: "Hibernation file" });
        Assert.NotEmpty(tools.Commands);
        Assert.DoesNotContain(report.Notes, x => x.Contains("could not"));
    }

    [Fact]
    public async Task ASlowPermissionPromptIsNotTreatedAsAFailure()
    {
        var launcher = new SystemCleanLauncher(async (pipe, ids) =>
        {
            await Task.Delay(1500);
            Assert.Equal(0, await SystemCleanHost.RunAsync([SystemCleanHost.Command, pipe, string.Join(",", ids)], [], Context(), tools));
        });
        var report = await launcher.RunAsync(["hibernation"]);
        Assert.DoesNotContain(report.Notes, x => x.Contains("start"));
    }

    [Fact]
    public async Task ADeclinedPermissionPromptIsAnAnswerNotAnError()
    {
        var launcher = new SystemCleanLauncher((_, _) => throw new OperationCanceledException());
        var report = await launcher.RunAsync(["hibernation"]);
        Assert.Contains("declined", report.Notes.Single());
        Assert.Equal(0, report.Result.FreedBytes);
        Assert.Equal(0, report.Result.Failed);
    }

    [Fact]
    public async Task AHelperThatExitsWithoutConnectingIsReportedAsFailed()
    {
        var launcher = new SystemCleanLauncher((_, _) => Task.CompletedTask);
        var report = await launcher.RunAsync(["hibernation"]);
        Assert.Equal(1, report.Result.Failed);
        Assert.NotEmpty(report.Notes);
    }

    [Fact]
    public async Task AHelperThatCannotBeStartedExplainsWhy()
    {
        var launcher = new SystemCleanLauncher((_, _) => throw new FileNotFoundException("The cleanup helper is missing from this installation."));
        var report = await launcher.RunAsync(["hibernation"]);
        Assert.Contains("missing", report.Notes.Single());
    }

    [Fact]
    public async Task TheHelperRefusesRequestsThatAreNotItsCommand()
    {
        Assert.Equal(64, await SystemCleanHost.RunAsync(["--format-disk", "x", "y"], [], Context(), tools));
        Assert.Equal(64, await SystemCleanHost.RunAsync([], [], Context(), tools));
    }

    private const string Analysis = """
        Deployment Image Servicing and Management tool
        Component Store (WinSxS) information:

        Windows Explorer Reported Size of Component Store : 12.37 GB

        Actual Size of Component Store : 11.89 GB

            Shared with Windows : 8.52 GB
            Backups and Disabled Features : 3.05 GB
            Cache and Temporary Data : 322.50 MB

        Date of Last Cleanup : 2026-10-01 10:00:00

        Number of Reclaimable Packages : 3
        Component Store Cleanup Recommended : Yes

        The operation completed successfully.
        """;

    [Fact]
    public void TheComponentStoreReportIsReadByPositionSoTranslatedLabelsStillWork()
    {
        Assert.Equal((long)(3.05 * 1073741824) + (long)(322.5 * 1048576), ComponentStoreAnalysis.Reclaimable(Analysis));
        Assert.Equal((long)(1.5 * 1073741824) + (long)(0.5 * 1073741824), ComponentStoreAnalysis.Reclaimable("a : 4 GB\nb : 3 GB\nc : 2 GB\nd : 1,5 GB\ne : 512 MB\n"));
        Assert.Null(ComponentStoreAnalysis.Reclaimable("The operation completed successfully."));
        Assert.Null(ComponentStoreAnalysis.Reclaimable(""));
    }

    private SystemCleanLauncher Helper(CleanupRule[] catalog, bool admin = true) => new((pipe, ids) => Task.Run(async () =>
        Assert.Equal(0, await SystemCleanHost.RunAsync([SystemCleanHost.Command, pipe, string.Join(",", ids)], catalog, Context(admin), tools))));

    [Fact]
    public async Task MeasuringReportsExactSizesAndCleansNothing()
    {
        var a = Make("Windows/SoftwareDistribution/Download/a.cab", 300);
        Make("Windows/SoftwareDistribution/Download/b.cab", 200);
        Make("hiberfil.sys", 800);
        CleanupRule[] catalog =
        [
            new() { Id = "update-downloads", Group = "Windows", Name = "u", Admin = true, Paths = ["%WINDIR%\\SoftwareDistribution\\Download"] },
            new() { Id = "hibernation", Group = "Windows", Name = "h", Admin = true, Action = CleanupAction.Hibernation },
            new() { Id = "component-store", Group = "Windows", Name = "c", Admin = true, Action = CleanupAction.ComponentStore },
            new() { Id = "drivers", Group = "Windows", Name = "d", Admin = true, Action = CleanupAction.DiskCleanup, Handlers = ["Device Driver Packages"] }
        ];
        var report = await Helper(catalog).MeasureAsync(["update-downloads", "hibernation", "component-store", "drivers"]);
        Assert.Null(report.Error);
        Assert.Equal(500, report.Items.Single(x => x.Id == "update-downloads").Bytes);
        Assert.Equal(800, report.Items.Single(x => x.Id == "hibernation").Bytes);
        // Windows reports these two only after it has cleaned, so measuring does not ask it (its analysis takes minutes).
        Assert.True(report.Items.Single(x => x.Id == "component-store").Unmeasured);
        Assert.True(report.Items.Single(x => x.Id == "drivers").Unmeasured);
        // Looking is not cleaning: nothing was deleted, no handler was armed, and no program ran at all.
        Assert.True(File.Exists(a));
        Assert.Empty(tools.Commands);
        Assert.Empty(tools.Handlers);
    }

    [Fact]
    public async Task SizesArriveAsTheyAreKnownAndTheAppIsToldWhenPermissionWasGiven()
    {
        Make("Windows/SoftwareDistribution/Download/a.cab", 300);
        CleanupRule[] catalog =
        [
            new() { Id = "component-store", Group = "Windows", Name = "c", Admin = true, Action = CleanupAction.ComponentStore },
            new() { Id = "update-downloads", Group = "Windows", Name = "u", Admin = true, Paths = ["%WINDIR%\\SoftwareDistribution\\Download"] }
        ];
        var arrived = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var allowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var report = await Helper(catalog).MeasureAsync(["component-store", "update-downloads"],
            onItem: item => arrived.Enqueue(item.Id),
            onAllowed: () => allowed.TrySetResult()).WaitAsync(TimeSpan.FromSeconds(10));
        await allowed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["component-store", "update-downloads"], arrived.Order());
        Assert.Equal(["component-store", "update-downloads"], report.Items.Select(x => x.Id));
    }

    [Fact]
    public async Task AnEstimateAsksWindowsForTheComponentStoreAndMarksItAsAnEstimate()
    {
        tools.Output = Analysis;
        CleanupRule[] catalog =
        [
            new() { Id = "component-store", Group = "Windows", Name = "c", Admin = true, Action = CleanupAction.ComponentStore },
            new() { Id = "drivers", Group = "Windows", Name = "d", Admin = true, Action = CleanupAction.DiskCleanup, Handlers = ["Device Driver Packages"] }
        ];
        var report = await Helper(catalog).MeasureAsync(["component-store", "drivers"], estimate: true);
        Assert.Null(report.Error);
        var store = report.Items.Single(x => x.Id == "component-store");
        Assert.False(store.Unmeasured);
        Assert.True(store.Estimated);
        Assert.Equal((long)(3.05 * 1073741824) + (long)(322.5 * 1048576), store.Bytes);
        Assert.True(report.Items.Single(x => x.Id == "drivers").Unmeasured);
        // Only the read-only analysis ran; nothing was cleaned and no handler was armed.
        Assert.Equal(["Dism.exe /Online /Cleanup-Image /AnalyzeComponentStore"], tools.Commands);
        Assert.Empty(tools.Handlers);
    }

    [Fact]
    public async Task TheSlowWindowsAnalysisCannotHoldBackTheOtherSizes()
    {
        Make("Windows/SoftwareDistribution/Download/a.cab", 300);
        tools.Output = Analysis; tools.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CleanupRule[] catalog =
        [
            new() { Id = "component-store", Group = "Windows", Name = "c", Admin = true, Action = CleanupAction.ComponentStore },
            new() { Id = "update-downloads", Group = "Windows", Name = "u", Admin = true, Paths = ["%WINDIR%\\SoftwareDistribution\\Download"] }
        ];
        var arrived = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var fast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Helper(catalog).MeasureAsync(["component-store", "update-downloads"],
            onItem: item => { arrived.Enqueue(item.Id); if (item.Id == "update-downloads") fast.TrySetResult(); },
            onAllowed: () => allowed.TrySetResult(), estimate: true);
        // The quick size is shown while Windows is still analysing its update files, and the app is told the permission was given.
        await fast.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await allowed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(running.IsCompleted);
        Assert.Equal(["update-downloads"], arrived);
        tools.Hold.SetResult();
        var report = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["update-downloads", "component-store"], arrived);
        Assert.Equal(["component-store", "update-downloads"], report.Items.Select(x => x.Id));
    }

    [Fact]
    public async Task AComponentStoreThatCannotBeAnalysedIsLeftUnmeasuredNotZero()
    {
        tools.ExitCode = 740;
        CleanupRule[] catalog = [new() { Id = "component-store", Group = "Windows", Name = "c", Admin = true, Action = CleanupAction.ComponentStore }];
        var item = (await Helper(catalog).MeasureAsync(["component-store"], estimate: true)).Items.Single();
        Assert.True(item.Unmeasured);
        Assert.False(item.Estimated);
        Assert.Contains("740", item.Note);
    }

    [Fact]
    public async Task TheEstimateMarkerCanNeverSelectAnythingToClean()
    {
        var a = Make("Windows/SoftwareDistribution/Download/a.cab", 300);
        CleanupRule[] catalog = [new() { Id = "update-downloads", Group = "Windows", Name = "u", Admin = true, Paths = ["%WINDIR%\\SoftwareDistribution\\Download"] }];
        var report = await Helper(catalog).MeasureAsync(["update-downloads"], estimate: true);
        Assert.Single(report.Items);
        Assert.True(File.Exists(a));
        Assert.DoesNotContain(catalog, rule => rule.Id == SystemCleanHost.EstimateMarker);
    }

    [Fact]
    public async Task MeasuringTheComponentStoreNeverStartsDism()
    {
        CleanupRule[] catalog = [new() { Id = "component-store", Group = "Windows", Name = "c", Admin = true, Action = CleanupAction.ComponentStore }];
        var item = (await Helper(catalog).MeasureAsync(["component-store"])).Items.Single();
        Assert.True(item.Unmeasured);
        Assert.Empty(tools.Commands);
    }

    [Fact]
    public async Task MeasuringOnlyLooksAtRulesMarkedForAdministrators()
    {
        Make("Users/me/AppData/Local/Temp/a.tmp", 100);
        CleanupRule[] catalog = [new() { Id = "user-temp", Group = "Windows", Name = "t", Admin = false, Paths = ["%LOCALAPPDATA%\\Temp"] }];
        var report = await Helper(catalog).MeasureAsync(["user-temp", "not-a-rule"]);
        Assert.Empty(report.Items);
        Assert.Null(report.Error);
    }

    [Fact]
    public async Task MeasuringWithoutAdministratorRightsFailsInsteadOfGuessing()
    {
        CleanupRule[] catalog = [new() { Id = "hibernation", Group = "Windows", Name = "h", Admin = true, Action = CleanupAction.Hibernation }];
        var report = await Helper(catalog, admin: false).MeasureAsync(["hibernation"]);
        Assert.Empty(report.Items);
        Assert.Contains("Administrator rights", report.Error);
    }

    [Fact]
    public async Task ADeclinedPromptWhileMeasuringIsReportedAsDeclined()
    {
        var report = await new SystemCleanLauncher((_, _) => throw new OperationCanceledException()).MeasureAsync(["hibernation"]);
        Assert.True(report.Declined);
        Assert.Empty(report.Items);
    }

    [Fact]
    public async Task TheMeasureMarkerCanNeverSelectAnythingToClean()
    {
        var a = Make("Windows/SoftwareDistribution/Download/a.cab", 300);
        CleanupRule[] catalog = [new() { Id = "update-downloads", Group = "Windows", Name = "u", Admin = true, Paths = ["%WINDIR%\\SoftwareDistribution\\Download"] }];
        // Cleaning asks for the rule by id; the marker only ever switches the helper into its read-only mode.
        var report = await Helper(catalog).MeasureAsync(["update-downloads"]);
        Assert.Single(report.Items);
        Assert.True(File.Exists(a));
        Assert.DoesNotContain(catalog, rule => rule.Id == SystemCleanHost.MeasureMarker);
    }

    [Fact]
    public async Task TheHelperStopsItsWorkWhenTheAppGoesAwayMidRun()
    {
        // The component store estimate waits on Hold, as a long DISM run would; nothing ever releases it here.
        tools.Hold = new TaskCompletionSource();
        CleanupRule[] catalog = [new CleanupRule { Id = "component-store", Group = "Windows", Name = "Component store", Admin = true, Action = CleanupAction.ComponentStore }];
        var name = HelperPipe.NewName("test");
        var server = HelperPipe.CreateServer(name);
        var waiting = server.WaitForConnectionAsync();
        var host = SystemCleanHost.RunAsync([SystemCleanHost.Command, name, SystemCleanHost.EstimateMarker + ",component-store"], catalog, Context(), tools);
        await waiting;
        Assert.Contains("ready", await new PipeLineReader(server).ReadLineAsync() ?? "");

        // The app ends without a word: its end of the pipe simply closes. The helper must not carry on with administrator rights unattended.
        await server.DisposeAsync();

        Assert.Equal(1, await host.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.False(tools.Hold.Task.IsCompleted);
    }

    private sealed class Collect(List<CleanupProgress> list) : IProgress<CleanupProgress> { public void Report(CleanupProgress value) { lock (list) list.Add(value); } }
}
