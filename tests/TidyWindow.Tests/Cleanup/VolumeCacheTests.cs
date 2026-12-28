using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Windows' Disk Cleanup handlers asked directly (IEmptyVolumeCache) instead of through cleanmgr.exe /sagerun: how the elevated job uses them (with a fake machine), and
/// the real thing on this PC, read-only. Nothing here ever cleans a real handler: only measuring, and cleaning handlers that do not exist.
/// </summary>
public sealed class VolumeCacheTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-volcache-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ComTools tools = new();
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    public VolumeCacheTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private CleanupContext Context() => new()
    {
        Variable = name => name switch { "WINDIR" => Path.Combine(root, "Windows"), "SYSTEMDRIVE" => root, _ => null },
        IsAdministrator = true, Now = () => Now, RunningProcesses = () => new HashSet<string>(), Parallelism = 4,
        HandlerFolders = name => name == "Missing" ? null : []
    };

    private static CleanupRule DiskCleanup(params string[] handlers) => new() { Id = "drivers", Group = "Windows", Name = "Old driver versions", Admin = true, Action = CleanupAction.DiskCleanup, Handlers = handlers, Level = CleanupLevel.Review };

    private CleanupRule PreviousWindows() => new() { Id = "old", Group = "Windows", Name = "Previous Windows", Admin = true, Action = CleanupAction.PreviousWindows, Paths = [Path.Combine(root, "Windows.old")], Level = CleanupLevel.Review };

    private sealed class ComTools : ISystemTools
    {
        public readonly List<string> Commands = [], Purged = [], Measured = [];
        public readonly List<(string Handler, bool On)> Handlers = [];
        public Func<string, VolumeCacheResult> Purge = _ => new(VolumeCacheStatus.Ok, 0, 0);
        public Func<string, VolumeCacheResult> Measure = _ => new(VolumeCacheStatus.Ok, 0, 0);
        /// <summary>Runs inside a handler's cleaning, with the progress sink the job gave it.</summary>
        public Action<string, Action<VolumeCacheProgress>?>? DuringPurge;
        public Action? OnRun;
        public long Free = 1_000, FreeAfter = 1_000;
        private bool touched;

        public Task<int> RunAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Commands.Add(Path.GetFileName(fileName) + " " + string.Join(' ', arguments));
            touched = true; OnRun?.Invoke();
            return Task.FromResult(0);
        }
        public Task<(int ExitCode, string Output)> RunForOutputAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult((0, ""));
        public void SetCleanupHandler(string handler, int slot, bool enabled) => Handlers.Add((handler, enabled));
        public void ClearCleanupHandlers(int slot) { }
        public long FreeBytes(string drive) => touched ? FreeAfter : Free;
        public Task<VolumeCacheResult> MeasureVolumeCacheAsync(string drive, string handler, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Measured.Add(handler);
            return Task.FromResult(Measure(handler));
        }
        public Task<VolumeCacheResult> PurgeVolumeCacheAsync(string drive, string handler, TimeSpan timeout, TimeSpan stallLimit, Action<VolumeCacheProgress>? onProgress, CancellationToken cancellationToken)
        {
            Purged.Add(handler);
            DuringPurge?.Invoke(handler, onProgress);
            var result = Purge(handler);
            if (result.Status is VolumeCacheStatus.Ok or VolumeCacheStatus.Failed or VolumeCacheStatus.Stalled) touched = true;
            return Task.FromResult(result);
        }
    }

    private async Task<SystemCleanReport> Run(CleanupRule rule, List<CleanupProgress>? seen = null) =>
        await new SystemCleanJob(Context(), tools).RunAsync([rule], [rule.Id], seen is null ? null : new Collect(seen));

    private string Make(string relative, int bytes)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private sealed class Collect(List<CleanupProgress> list) : IProgress<CleanupProgress> { public void Report(CleanupProgress value) { lock (list) list.Add(value); } }

    // ---- Disk Cleanup rules: the handlers are asked directly ----

    [Fact]
    public async Task EveryHandlerIsCleanedDirectlyAndDiskCleanupItselfIsNeverStarted()
    {
        tools.Purge = handler => handler == "Setup Log Files" ? new(VolumeCacheStatus.Ok, 120, 100) : new(VolumeCacheStatus.Ok, 50, 0);
        // The drive's free space moved too, but the handlers counted their own bytes, so those are what is reported.
        tools.Free = 1_000; tools.FreeAfter = 9_000;
        var report = await Run(DiskCleanup("Setup Log Files", "Device Driver Packages"));

        Assert.Equal(["Setup Log Files", "Device Driver Packages"], tools.Purged);
        Assert.Empty(tools.Commands);
        Assert.Empty(tools.Handlers);
        Assert.Equal(150, report.Result.FreedBytes);
        Assert.Equal(1, report.Result.Removed);
        // The free-space estimate was not used, so it is not mentioned.
        Assert.Empty(report.Notes);
        Assert.Equal(0, report.Result.Failed);
    }

    [Fact]
    public async Task HandlersWithNothingToCleanFreeNothingAndAreNotAnError()
    {
        tools.Purge = _ => new(VolumeCacheStatus.NothingToClean, 0, 0);
        var report = await Run(DiskCleanup("Old ChkDsk Files", "Setup Log Files"));
        Assert.Equal(0, report.Result.FreedBytes);
        Assert.Equal(0, report.Result.Failed);
        Assert.Empty(tools.Commands);
        Assert.Empty(report.Notes);
        Assert.Equal(2, tools.Purged.Count);
    }

    [Fact]
    public async Task AHandlerThatReportsNothingButCleanedAnyway_IsMeasuredByTheChangeInFreeSpace()
    {
        tools.Purge = _ => new(VolumeCacheStatus.Ok, 0, 0);
        tools.Free = 1_000; tools.FreeAfter = 4_000;
        var report = await Run(DiskCleanup("Setup Log Files"));
        Assert.Equal(3_000, report.Result.FreedBytes);
        Assert.Contains(report.Notes, x => x.Contains("approximate"));
    }

    [Fact]
    public async Task OneHandlerThatStallsOrFailsIsReportedAndTheOthersAreStillCleaned()
    {
        tools.Purge = handler => handler switch
        {
            "A" => new(VolumeCacheStatus.Stalled, 90, 5, "gone quiet"),
            "B" => new(VolumeCacheStatus.Failed, 0, 0, "boom"),
            "C" => new(VolumeCacheStatus.TimedOut, 0, 0),
            _ => new(VolumeCacheStatus.Ok, 100, 100)
        };
        var report = await Run(DiskCleanup("A", "B", "C", "D"));

        Assert.Equal(["A", "B", "C", "D"], tools.Purged);
        Assert.Equal(105, report.Result.FreedBytes);
        var note = Assert.Single(report.Notes);
        Assert.Contains("“A”", note);
        Assert.Contains("stopped responding", note);
        Assert.Contains("“B”", note);
        Assert.Contains("boom", note);
        Assert.Contains("“C”", note);
        Assert.Contains("The rest was cleaned.", note);
        Assert.Empty(tools.Commands);
        Assert.DoesNotContain("approximate", note);
    }

    [Fact]
    public async Task AStopRequestEndsTheActionAndLaterHandlersAreNotStarted()
    {
        tools.Purge = handler => handler == "B" ? new(VolumeCacheStatus.Cancelled, 10, 3) : new(VolumeCacheStatus.Ok, 10, 10);
        var report = await Run(DiskCleanup("A", "B", "C"));
        Assert.Equal(["A", "B"], tools.Purged);
        Assert.True(report.Result.Stopped);
        Assert.Contains(report.Notes, x => x.Contains("stopped"));
        Assert.Empty(tools.Commands);
        Assert.Equal(0, report.Result.Failed);
    }

    [Fact]
    public async Task OnlyAHandlerThatCannotBeAskedDirectlyFallsBackToDiskCleanupItself()
    {
        tools.Purge = handler => handler == "Language Pack" ? new(VolumeCacheStatus.Unavailable, 0, 0) : new(VolumeCacheStatus.Ok, 20, 20);
        tools.Free = 1_000; tools.FreeAfter = 6_000;
        var report = await Run(DiskCleanup("Setup Log Files", "Language Pack", "Missing", "Device Driver Packages"));

        // "Missing" has no handler on this Windows, so it is not even tried.
        Assert.Equal(["Setup Log Files", "Language Pack", "Device Driver Packages"], tools.Purged);
        Assert.Equal(["cleanmgr.exe /sagerun:5099"], tools.Commands);
        Assert.Equal([("Language Pack", true), ("Language Pack", false)], tools.Handlers);
        // Disk Cleanup ran, so free space is the only honest count, and the person is told so.
        Assert.Equal(5_000, report.Result.FreedBytes);
        Assert.Contains(report.Notes, x => x.Contains("approximate"));
    }

    [Fact]
    public async Task WhenEveryHandlerIsUnavailableTheOldPathRunsExactlyAsBefore()
    {
        tools.Purge = _ => new(VolumeCacheStatus.Unavailable, 0, 0);
        tools.Free = 1_000; tools.FreeAfter = 6_000;
        var report = await Run(DiskCleanup("A", "B"));
        Assert.Equal(["cleanmgr.exe /sagerun:5099"], tools.Commands);
        Assert.Equal([("A", true), ("B", true), ("A", false), ("B", false)], tools.Handlers);
        Assert.Equal(5_000, report.Result.FreedBytes);
    }

    [Fact]
    public async Task ProgressNamesTheHandlerAtWorkAndCarriesTheRunningTotal()
    {
        tools.DuringPurge = (handler, onProgress) => onProgress?.Invoke(new VolumeCacheProgress(40, 100, "Deleting files"));
        tools.Purge = _ => new(VolumeCacheStatus.Ok, 100, 100);
        var seen = new List<CleanupProgress>();
        await Run(DiskCleanup("Setup Log Files", "Device Driver Packages"), seen);

        Assert.Contains(seen, x => x is { Starting: true, Detail: { } d } && d.Contains("Setup Log Files") && d.Contains("1 of 2"));
        Assert.Contains(seen, x => x is { Starting: true, Detail: { } d } && d.Contains("Device Driver Packages") && d.Contains("2 of 2"));
        var partials = seen.Where(x => x.Partial).ToList();
        Assert.Equal(2, partials.Count);
        // The second handler's tally continues from what the first freed.
        Assert.Equal(40, partials[0].FreedBytes);
        Assert.Equal(140, partials[1].FreedBytes);
        Assert.Contains("Deleting files", partials[0].Detail);
    }

    // ---- The previous Windows installation ----

    [Fact]
    public async Task PreviousWindowsIsCleanedDirectlyAndStillChecksTheFolderIsGone()
    {
        Make("Windows.old/x.bin", 10);
        tools.DuringPurge = (_, _) => Directory.Delete(Path.Combine(root, "Windows.old"), true);
        tools.Purge = _ => new(VolumeCacheStatus.Ok, 10, 10);
        var report = await Run(PreviousWindows());

        Assert.Equal(["Previous Installations"], tools.Purged);
        Assert.Empty(tools.Commands);
        Assert.Equal(10, report.Result.FreedBytes);
        Assert.Empty(report.Notes);
    }

    [Fact]
    public async Task PreviousWindowsThatTheHandlerLeftBehindIsReportedAsNotRemoved()
    {
        Make("Windows.old/x.bin", 10);
        tools.Purge = _ => new(VolumeCacheStatus.Ok, 10, 0);
        var report = await Run(PreviousWindows());
        Assert.Equal(0, report.Result.FreedBytes);
        Assert.Contains(report.Notes, x => x.Contains("did not remove the previous Windows installation"));
        Assert.Empty(tools.Commands);
    }

    [Fact]
    public async Task PreviousWindowsFallsBackToDiskCleanupOnlyWhenTheHandlerCannotBeAskedDirectly()
    {
        Make("Windows.old/x.bin", 10);
        tools.Purge = _ => new(VolumeCacheStatus.Unavailable, 0, 0);
        tools.OnRun = () => Directory.Delete(Path.Combine(root, "Windows.old"), true);
        var report = await Run(PreviousWindows());
        Assert.Equal(["cleanmgr.exe /sagerun:5099"], tools.Commands);
        Assert.Equal([("Previous Installations", true), ("Previous Installations", false)], tools.Handlers);
        Assert.Equal(10, report.Result.FreedBytes);
    }

    [Fact]
    public async Task PreviousWindowsThatStallsIsReportedAndNotRetriedThroughDiskCleanup()
    {
        Make("Windows.old/x.bin", 10);
        tools.Purge = _ => new(VolumeCacheStatus.Stalled, 10, 0);
        var report = await Run(PreviousWindows());
        Assert.Empty(tools.Commands);
        Assert.Contains(report.Notes, x => x.Contains("stopped responding") && x.Contains("did not remove"));
    }

    // ---- Measuring ----

    [Fact]
    public async Task WhenEveryHandlerAnswersTheRuleHasARealSizeInsteadOfBeingSizedAfterCleaning()
    {
        tools.Measure = handler => handler == "Old ChkDsk Files" ? new(VolumeCacheStatus.NothingToClean, 0, 0) : new(VolumeCacheStatus.Ok, 300, 0);
        var items = await new SystemCleanJob(Context(), tools).MeasureAsync([DiskCleanup("Old ChkDsk Files", "Setup Log Files", "Missing")], ["drivers"]);
        var item = Assert.Single(items);
        Assert.False(item.Unmeasured);
        Assert.Equal(300, item.Bytes);
        Assert.Equal(1, item.Files);
        Assert.Null(item.Note);
        // The handler this Windows lacks is not asked.
        Assert.Equal(["Old ChkDsk Files", "Setup Log Files"], tools.Measured);
    }

    [Fact]
    public async Task EveryHandlerHavingNothingGivesAnEmptyRealSize()
    {
        tools.Measure = _ => new(VolumeCacheStatus.NothingToClean, 0, 0);
        var item = Assert.Single(await new SystemCleanJob(Context(), tools).MeasureAsync([DiskCleanup("A", "B")], ["drivers"]));
        Assert.False(item.Unmeasured);
        Assert.Equal(0, item.Bytes);
        Assert.Equal(0, item.Files);
    }

    [Theory]
    [InlineData(VolumeCacheStatus.Unavailable)]
    [InlineData(VolumeCacheStatus.Stalled)]
    [InlineData(VolumeCacheStatus.TimedOut)]
    [InlineData(VolumeCacheStatus.Failed)]
    public async Task OneHandlerThatCannotAnswerLeavesTheSizeUnknownUntilWindowsHasCleaned(VolumeCacheStatus status)
    {
        tools.Measure = handler => handler == "B" ? new(status, 0, 0) : new(VolumeCacheStatus.Ok, 300, 0);
        var item = Assert.Single(await new SystemCleanJob(Context(), tools).MeasureAsync([DiskCleanup("A", "B")], ["drivers"]));
        Assert.True(item.Unmeasured);
        Assert.Equal("Windows reports the size only after it has cleaned.", item.Note);
    }

    [Fact]
    public async Task ByDefaultAMachineThatCannotBeAskedDirectlyStaysUnmeasuredAsBefore()
    {
        ISystemTools plain = new PlainTools();
        Assert.Equal(VolumeCacheStatus.Unavailable, (await plain.MeasureVolumeCacheAsync("C:", "x", TimeSpan.FromSeconds(1), default)).Status);
        Assert.Equal(VolumeCacheStatus.Unavailable, (await plain.PurgeVolumeCacheAsync("C:", "x", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), null, default)).Status);
        var item = Assert.Single(await new SystemCleanJob(Context(), plain).MeasureAsync([DiskCleanup("A")], ["drivers"]));
        Assert.True(item.Unmeasured);
    }

    [Fact]
    public async Task AStopWhileMeasuringStopsTheMeasure()
    {
        tools.Measure = _ => new(VolumeCacheStatus.Cancelled, 0, 0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SystemCleanJob(Context(), tools).MeasureAsync([DiskCleanup("A", "B")], ["drivers"]));
        Assert.Equal(["A"], tools.Measured);
    }

    private sealed class PlainTools : ISystemTools
    {
        public Task<int> RunAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<(int ExitCode, string Output)> RunForOutputAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult((0, ""));
        public void SetCleanupHandler(string handler, int slot, bool enabled) { }
        public void ClearCleanupHandlers(int slot) { }
        public long FreeBytes(string drive) => 0;
    }

    // ---- The real handlers on this PC, read-only ----

    private static bool HasHandler(string handler)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\{handler}");
        return key is not null;
    }

    private static string SystemDrive => Environment.GetEnvironmentVariable("SYSTEMDRIVE") ?? "C:";
    private static readonly string[] RealHandlers = ["Old ChkDsk Files", "Setup Log Files"];

    [Fact]
    public void ARealHandlerCanBeActivatedInitializedAndMeasuredWithoutCleaningAnything()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var handler in RealHandlers.Where(HasHandler))
        {
            var result = VolumeCacheComRunner.Measure(SystemDrive, handler);
            Assert.True(result.Status is VolumeCacheStatus.Ok or VolumeCacheStatus.NothingToClean, $"{handler}: {result}");
            Assert.True(result.SpaceUsed >= 0);
            Assert.Equal(0, result.FreedBytes);
        }
    }

    [Fact]
    public void AHandlerCanBeMeasuredTwiceInARowAndAMeasureNeverCleans()
    {
        if (!OperatingSystem.IsWindows() || !HasHandler("Setup Log Files")) return;
        var first = VolumeCacheComRunner.Measure(SystemDrive + @"\", "Setup Log Files");
        var second = VolumeCacheComRunner.Measure(SystemDrive.ToLowerInvariant(), "Setup Log Files");
        Assert.Equal(first.Status, second.Status);
        Assert.Equal(first.SpaceUsed, second.SpaceUsed);
    }

    [Fact]
    public void AHandlerThisWindowsLacksIsUnavailableSoTheCallerCanFallBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        var missing = VolumeCacheComRunner.Measure(SystemDrive, "No Such Handler " + Guid.NewGuid().ToString("N"));
        Assert.Equal(VolumeCacheStatus.Unavailable, missing.Status);
        // Cleaning a handler that is not there does nothing and says so the same way.
        Assert.Equal(VolumeCacheStatus.Unavailable, VolumeCacheComRunner.Purge(SystemDrive, "No Such Handler " + Guid.NewGuid().ToString("N"), null).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"a\b")]
    [InlineData("a/b")]
    [InlineData(@"..\Setup Log Files")]
    public void AHandlerNameThatIsAPathIsRefusedBeforeAnythingIsLookedUp(string handler)
    {
        Assert.False(VolumeCacheComRunner.IsValidHandler(handler));
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(VolumeCacheStatus.Failed, VolumeCacheComRunner.Measure(SystemDrive, handler).Status);
    }

    [Theory]
    [InlineData("C:", @"C:\")]
    [InlineData(@"c:\", @"c:\")]
    [InlineData(@" D:\ ", @"D:\")]
    [InlineData(@"C:\Windows", null)]
    [InlineData("", null)]
    [InlineData("CC:", null)]
    public void TheDriveIsGivenToHandlersWithATrailingBackslash(string drive, string? expected) => Assert.Equal(expected, VolumeCacheComRunner.Volume(drive));

    [Fact]
    public void ABadDriveIsAFailureNotACrash()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(VolumeCacheStatus.Failed, VolumeCacheComRunner.Measure(@"C:\Windows", "Setup Log Files").Status);
    }

    [Fact]
    public void AStopRequestedBeforeMeasuringIsNotMistakenForSuccess()
    {
        if (!OperatingSystem.IsWindows() || !HasHandler("Setup Log Files")) return;
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var result = VolumeCacheComRunner.Measure(SystemDrive, "Setup Log Files", cancel.Token);
        Assert.True(result.Status is VolumeCacheStatus.Cancelled or VolumeCacheStatus.NothingToClean, result.ToString());
    }

    // ---- The worker's side of the conversation ----

    /// <summary>Standard input that stays open until released, like the pipe from a parent that is still there.</summary>
    private sealed class HeldInput : TextReader
    {
        private readonly ManualResetEventSlim release = new();
        public void Release() => release.Set();
        public override string? ReadLine() { release.Wait(); return null; }
    }

    private static List<VolumeCacheMessage> Messages(StringWriter output) =>
        output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => JsonSerializer.Deserialize<VolumeCacheMessage>(x, Json)!).ToList();

    [Fact]
    public async Task TheWorkerMeasuresARealHandlerAndWritesOneResultLine()
    {
        if (!OperatingSystem.IsWindows() || !HasHandler("Setup Log Files")) return;
        var input = new HeldInput();
        var output = new StringWriter();
        try
        {
            Assert.Equal(0, await VolumeCacheHost.RunAsync([VolumeCacheHost.Command, "measure", SystemDrive, "Setup Log Files"], input, output));
            var messages = Messages(output);
            var result = Assert.Single(messages).Result!;
            Assert.Equal("result", messages[0].Kind);
            Assert.True(result.Status is VolumeCacheStatus.Ok or VolumeCacheStatus.NothingToClean, result.ToString());
        }
        finally { input.Release(); }
    }

    [Fact]
    public async Task TheWorkerReportsAMissingHandlerAsUnavailableAndRefusesRequestsItDoesNotUnderstand()
    {
        var input = new HeldInput();
        var output = new StringWriter();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(0, await VolumeCacheHost.RunAsync([VolumeCacheHost.Command, "purge", SystemDrive, "No Such Handler"], input, output));
                Assert.Equal(VolumeCacheStatus.Unavailable, Messages(output).Single().Result!.Status);
            }
            Assert.Equal(64, await VolumeCacheHost.RunAsync([VolumeCacheHost.Command, "wipe", "C:", "x"], input, new StringWriter()));
            Assert.Equal(64, await VolumeCacheHost.RunAsync([VolumeCacheHost.Command, "measure", "C:"], input, new StringWriter()));
            Assert.Equal(64, await VolumeCacheHost.RunAsync(["--system-clean", "measure", "C:", "x"], input, new StringWriter()));
        }
        finally { input.Release(); }
    }

    [Fact]
    public void MessagesRoundTripThroughJsonWithTheStatusAsAWord()
    {
        var line = JsonSerializer.Serialize(new VolumeCacheMessage("result", Result: new VolumeCacheResult(VolumeCacheStatus.Stalled, 5, 3, "x")), Json);
        Assert.Contains("\"Stalled\"", line);
        Assert.Equal(new VolumeCacheResult(VolumeCacheStatus.Stalled, 5, 3, "x"), JsonSerializer.Deserialize<VolumeCacheMessage>(line, Json)!.Result);
        var progress = JsonSerializer.Deserialize<VolumeCacheMessage>(JsonSerializer.Serialize(new VolumeCacheMessage("progress", Progress: new VolumeCacheProgress(1, 2, "s")), Json), Json)!;
        Assert.Equal(new VolumeCacheProgress(1, 2, "s"), progress.Progress);
    }

    // ---- The worker as its own supervised process (needs the helper built: it is skipped when it has not been) ----

    private static string? WorkerExe()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "TidyWindow.slnx"))) continue;
            foreach (var configuration in new[] { "Debug", "Release" })
            {
                var exe = Path.Combine(dir.FullName, "artifacts", "clean-host", configuration, "framework-dependent", "TidyWindow.CleanHost.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        return null;
    }

    [Fact]
    public async Task AHandlerRunsInAWorkerOfItsOwnAndComesBackWithItsAnswer()
    {
        if (!OperatingSystem.IsWindows() || !HasHandler("Setup Log Files") || WorkerExe() is not { } worker) return;
        var result = await VolumeCacheHost.RunAsync("measure", SystemDrive, "Setup Log Files", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(60), null, CancellationToken.None, worker);
        Assert.True(result.Status is VolumeCacheStatus.Ok or VolumeCacheStatus.NothingToClean, result.ToString());
        // The worker has ended with everything it started.
        await Task.Delay(300);
        Assert.True(await ChildProcesses.WaitIdleAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task AWorkerAskedForAMissingHandlerSaysUnavailableAndALeaseCoversItsWholeRun()
    {
        if (!OperatingSystem.IsWindows() || WorkerExe() is not { } worker) return;
        var run = VolumeCacheHost.RunAsync("purge", SystemDrive, "No Such Handler", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(60), null, CancellationToken.None, worker);
        var leased = false;
        while (!run.IsCompleted) { leased |= ChildProcesses.Active > 0; await Task.Delay(20); }
        Assert.Equal(VolumeCacheStatus.Unavailable, (await run).Status);
        Assert.True(leased);
    }

    [Fact]
    public async Task AWorkerThatCannotBeStartedMeansUnavailableSoTheCallerFallsBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        var result = await VolumeCacheHost.RunAsync("measure", SystemDrive, "Setup Log Files", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), null, CancellationToken.None, Path.Combine(root, "missing.exe"));
        Assert.Equal(VolumeCacheStatus.Unavailable, result.Status);
    }

    [Fact]
    public async Task AStopAsksTheWorkerToStopAndTheRunComesBackCancelledOrFinished()
    {
        if (!OperatingSystem.IsWindows() || !HasHandler("Setup Log Files") || WorkerExe() is not { } worker) return;
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var timer = Stopwatch.StartNew();
        var result = await VolumeCacheHost.RunAsync("measure", SystemDrive, "Setup Log Files", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(60), null, cancel.Token, worker);
        Assert.True(result.Status is VolumeCacheStatus.Cancelled or VolumeCacheStatus.Ok or VolumeCacheStatus.NothingToClean, result.ToString());
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task WithoutAWorkerTheHandlerRunsOnAThreadOfThisProcessAndStillStopsWhenAsked()
    {
        if (!OperatingSystem.IsWindows() || !HasHandler("Setup Log Files")) return;
        Assert.Null(VolumeCacheHost.WorkerPath());
        var direct = await VolumeCacheHost.RunAsync("measure", SystemDrive, "Setup Log Files", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(60), null, CancellationToken.None);
        Assert.True(direct.Status is VolumeCacheStatus.Ok or VolumeCacheStatus.NothingToClean, direct.ToString());
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var stopped = await VolumeCacheHost.RunAsync("measure", SystemDrive, "Setup Log Files", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(60), null, cancel.Token);
        Assert.True(stopped.Status is VolumeCacheStatus.Cancelled or VolumeCacheStatus.NothingToClean or VolumeCacheStatus.Ok, stopped.ToString());
    }

    [Fact]
    public void TheHelperIsTheOnlyProcessThatRunsHandlersInIsolationByDefault()
    {
        Assert.Equal(@"C:\x\worker.exe", VolumeCacheHost.WorkerPath(@"C:\x\worker.exe"));
        // The test host is not the helper.
        Assert.Null(VolumeCacheHost.WorkerPath());
    }

    // ---- SupervisedTool: no race, a lease, and a service worker that refuses full access ----

    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    private static readonly string PowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("", "\"\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\Program Files\", "\"C:\\Program Files\\\\\"")]
    [InlineData(@"back\slash", @"back\slash")]
    [InlineData(@"a\""b", "\"a\\\\\\\"b\"")]
    public void ArgumentsAreQuotedTheWayWindowsReadsThem(string argument, string expected) => Assert.Equal(expected, SupervisedTool.Quote(argument));

    [Fact]
    public async Task ArgumentsWithSpacesReachTheProgramInOnePiece()
    {
        if (!OperatingSystem.IsWindows()) return;
        var lines = new List<string>();
        var outcome = await SupervisedTool.RunAsync(Cmd, ["/c", "echo hello world & exit 5"], TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20), lockWindows: false, endWithUs: true, CancellationToken.None,
            channel: new ToolChannel(line => { lock (lines) lines.Add(line.Trim()); }));
        Assert.Equal(ToolEnd.Finished, outcome.End);
        Assert.Equal(5, outcome.ExitCode);
        lock (lines) Assert.Contains("hello world", lines);
    }

    [Fact]
    public async Task NothingAProgramStartsBeforeItIsInTheJobCanEscapeItEvenWhenTheProgramEndsAtOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        // The parent leaves the moment it has started a helper. If the helper could slip out before the job had the parent, the run would end at once.
        for (var i = 0; i < 3; i++)
        {
            var timer = Stopwatch.StartNew();
            var outcome = await SupervisedTool.RunAsync(Cmd, ["/c", "start", "/b", "ping", "-n", "4", "127.0.0.1", ">nul"], TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan, lockWindows: false, endWithUs: true, CancellationToken.None);
            Assert.Equal(ToolEnd.Finished, outcome.End);
            Assert.True(timer.Elapsed > TimeSpan.FromSeconds(2), $"Run {i}: ended after {timer.Elapsed.TotalSeconds:0.0} s, while its helper was still working.");
        }
    }

    [Fact]
    public async Task ARunHoldsAChildProcessLeaseFromBeforeTheProgramStartsUntilItIsOver()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A tracker of its own: the shared count moves with whatever programs other tests are running at the same time.
        var processes = new ChildProcessTracker();
        var run = SupervisedTool.RunAsync(Cmd, ["/c", "ping", "-n", "3", "127.0.0.1", ">nul"], TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan, lockWindows: false, endWithUs: true, CancellationToken.None, processes: processes);
        // The lease is taken synchronously, before the first await in the run.
        Assert.Equal(1, processes.Active);
        await run;
        Assert.Equal(0, processes.Active);
    }

    [Fact]
    public async Task TheLeaseIsReleasedWhenTheProgramCannotBeStarted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var processes = new ChildProcessTracker();
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() =>
            SupervisedTool.RunAsync(Path.Combine(root, "nothing.exe"), [], TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan, lockWindows: false, endWithUs: true, CancellationToken.None, processes: processes));
        Assert.Equal(0, processes.Active);
    }

    [Fact]
    public void AServiceWorkerThatRefusesFullAccessIsStillReadThroughTheLimitedRight()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal((0L, 0UL), SupervisedTool.ReadServiceWork(["no-such-service-" + Guid.NewGuid().ToString("N")]));
        // A process that cannot be opened at all (system services, without administrator rights) counts as nothing and is never an error.
        var denied = SupervisedTool.ReadServiceWork(["TiWorker", "TrustedInstaller", "dismhost", "services"]);
        Assert.True(denied.Cpu >= 0);
        // An ordinary busy process is read: its processor time and its disk activity both show.
        using var busy = Process.Start(new ProcessStartInfo(Cmd, "/c for /l %i in (1,1,200000000) do @rem") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            Thread.Sleep(1000);
            var work = SupervisedTool.ReadServiceWork(["cmd"]);
            Assert.True(work.Cpu > 0, "No processor time was read from a busy process.");
        }
        finally { try { busy.Kill(true); } catch (InvalidOperationException) { } }
        // Elevated (as the helper is), the protected servicing worker behind Disk Cleanup is readable too: that is what asking only for the limited right is for.
        if (CleanupNative.IsAdministrator() && Process.GetProcessesByName("services").Length > 0)
            Assert.True(SupervisedTool.ReadServiceWork(["services", "csrss", "lsass"]).Cpu > 0, "No processor time could be read from the protected system processes.");
    }

    [Fact]
    public async Task ALineFromTheWorkerIsHandedOverAndAStopFirstAsksItToFinishWhatItIsDoing()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(PowerShell)) return;
        var lines = new List<string>();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var timer = Stopwatch.StartNew();
        // The program waits for a line on its input, then says so and ends with its own exit code: only a polite stop lets it get that far.
        var run = SupervisedTool.RunAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", "'ready'; [Console]::In.ReadLine() | Out-Null; 'got-stop'; exit 9"], TimeSpan.FromSeconds(100), Timeout.InfiniteTimeSpan,
            lockWindows: false, endWithUs: true, cancel.Token, channel: new ToolChannel(line => { lock (lines) lines.Add(line.Trim()); }, "stop", TimeSpan.FromSeconds(15)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        lock (lines)
        {
            Assert.Contains("ready", lines);
            Assert.Contains("got-stop", lines);
        }
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task AWorkerThatIgnoresTheStopIsEndedAfterTheGracePeriod()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(PowerShell)) return;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var timer = Stopwatch.StartNew();
        var run = SupervisedTool.RunAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120"], TimeSpan.FromSeconds(100), Timeout.InfiniteTimeSpan,
            lockWindows: false, endWithUs: true, cancel.Token, channel: new ToolChannel(_ => { }, "stop", TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(30), $"The worker was only ended after {timer.Elapsed.TotalSeconds:0} s.");
        Assert.True(await ChildProcesses.WaitIdleAsync(TimeSpan.FromSeconds(60)));
    }
}
