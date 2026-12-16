using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class StorageHostTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-host-" + Guid.NewGuid().ToString("N"));

    public StorageHostTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private delegate SpaceScanResult Scan(string drive, IProgress<SpaceScanProgress> progress, CancellationToken token);

    private static SpaceScanResult Result(int nodes) => new(@"C:\", "mft", 1000, 500, 400, 400, 10, 2, TimeSpan.FromSeconds(1),
        [.. Enumerable.Range(0, nodes).Select(i => new SpaceNode(i, i == 0 ? -1 : 0, i == 0 ? @"C:\" : $"n{i}", 10 + i, 10 + i, i == 0 ? nodes : 0, 0, i != 0, i == 0 ? null : DateTimeOffset.UnixEpoch.AddDays(i)))],
        [new LargestFileItem(@"C:\n1", "n1", @"C:\", "", FileCategory.Video, 11, 11, DateTimeOffset.UnixEpoch)], new Dictionary<FileCategory, long> { [FileCategory.Video] = 11 }, 3);

    private (StorageSession Session, Func<Task<int>> Helper) Start(Scan? scan = null, VhdxCompactor? compactor = null, bool admin = true, Func<string, bool>? ntfs = null, TimeSpan? idle = null, VhdxElevatedDeleter? deleter = null)
    {
        Task<int>? helper = null;
        var session = new StorageSession(name => helper = StorageHost.RunAsync([StorageHost.Command, name], () => admin,
            scan is null ? null : (drive, progress, token) => scan(drive, progress, token), compactor, idle ?? TimeSpan.FromSeconds(20), ntfs ?? (_ => true), null, deleter), TimeSpan.FromSeconds(10));
        return (session, () => helper!.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData("C:", @"C:\")]
    [InlineData(@"c:\", @"C:\")]
    [InlineData(@"Z:\", @"Z:\")]
    [InlineData(@"C:\Windows", null)]
    [InlineData(@"\\.\C:", null)]
    [InlineData(@"C:\ ", null)]
    [InlineData("CC:", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyADriveLetterIsAcceptedAsADrive(string? given, string? expected) => Assert.Equal(expected, StorageHost.ValidDrive(given));

    [Fact]
    public void TheBrokerStartsTheHelperOnlyWithItsPipeName()
    {
        var pipe = HelperPipe.NewName("storage");
        Assert.Null(ElevationBrokerHost.ValidateLaunch(StorageHost.Command, [pipe]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(StorageHost.Command, [pipe, @"C:\"]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(StorageHost.Command, [@"C:\evil.exe"]));
        Assert.NotNull(ElevationBrokerHost.ValidateLaunch(StorageHost.Command, []));
    }

    [Fact]
    public async Task TheHelperSaysWhetherItGotAdministratorPermission()
    {
        var (denied, _) = Start(admin: false);
        using (denied) await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.OpenAsync());
        var (allowed, _) = Start();
        using (allowed) { await allowed.OpenAsync(); Assert.True(allowed.IsOpen); }
    }

    [Fact]
    public async Task AScanStreamsProgressAndAHugeResultArrivesWhole()
    {
        var sent = Result(5000);
        var (session, _) = Start((drive, progress, token) =>
        {
            Assert.Equal(@"C:\", drive);
            progress.Report(new SpaceScanProgress("Reading the file table", 10, 100, 5));
            progress.Report(new SpaceScanProgress("Adding up folders", 100, 100, 50));
            return sent;
        });
        using var _ = session;
        await session.OpenAsync();
        var seen = new List<SpaceScanProgress>();
        var received = await session.ScanDriveAsync("C:", new Collect(seen), CancellationToken.None);

        Assert.Equal(["Reading the file table", "Adding up folders"], seen.Select(x => x.Phase).ToArray());
        Assert.Equal(sent.Nodes.Count, received.Nodes.Count);
        Assert.Equal(sent.Nodes[4999], received.Nodes[4999]);
        Assert.Equal(sent.Nodes[0], received.Nodes[0]);
        Assert.Equal(sent.LargestFiles, received.LargestFiles);
        Assert.Equal(sent.CategoryBytes, received.CategoryBytes);
        Assert.Equal((sent.Method, sent.TotalFiles, sent.ScannedAllocatedBytes, sent.AccessDeniedCount, sent.Elapsed), (received.Method, received.TotalFiles, received.ScannedAllocatedBytes, received.AccessDeniedCount, received.Elapsed));
    }

    private sealed class Collect(List<SpaceScanProgress> into) : IProgress<SpaceScanProgress> { public void Report(SpaceScanProgress value) => into.Add(value); }

    [Fact]
    public async Task ADriveThatIsNotAPlainNtfsDriveIsRefusedByTheHelperItself()
    {
        var called = false;
        var (session, _) = Start((_, _, _) => { called = true; return Result(1); }, ntfs: drive => drive != @"D:\");
        using var _ = session;
        await session.OpenAsync();
        // A path, not a drive letter: refused even though the app should never send it.
        Assert.Contains("NTFS", (await Assert.ThrowsAsync<IOException>(() => session.ScanDriveAsync(@"C:\Windows", null, CancellationToken.None))).Message);
        Assert.Contains("NTFS", (await Assert.ThrowsAsync<IOException>(() => session.ScanDriveAsync(@"D:\", null, CancellationToken.None))).Message);
        Assert.False(called);
        // The helper is still there for the next, proper request.
        Assert.NotNull(await session.ScanDriveAsync(@"C:\", null, CancellationToken.None));
    }

    [Fact]
    public async Task AScanThatFailsSaysWhy()
    {
        var (session, _) = Start((_, _, _) => throw new UnauthorizedAccessException());
        using var _ = session;
        await session.OpenAsync();
        Assert.Contains("administrator", (await Assert.ThrowsAsync<IOException>(() => session.ScanDriveAsync(@"C:\", null, CancellationToken.None))).Message);
    }

    [Fact]
    public async Task StoppingAScanEndsItAndTheHelper()
    {
        var reading = new TaskCompletionSource();
        var (session, helper) = Start((_, progress, token) =>
        {
            progress.Report(new SpaceScanProgress("Reading the file table", 1, 100, 0));
            reading.TrySetResult();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
            token.ThrowIfCancellationRequested();
            return Result(1);
        });
        using var _ = session;
        await session.OpenAsync();
        using var stop = new CancellationTokenSource();
        var scan = session.ScanDriveAsync(@"C:\", null, stop.Token);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.False(session.IsOpen);
        Assert.Equal(0, await helper());
    }

    // ---- The compact form nodes travel in ----

    [Fact]
    public void NodesSurviveTheCompactFormWhateverTheyHold()
    {
        var nodes = new List<SpaceNode>
        {
            new(0, -1, @"C:\", 123_456_789_012, 120_000_000_000, 1_000_000, 300_000, false),
            new(1, 0, "Users", 5, 4, 3, 2, false),
            new(2, 1, "ünïcödé — 日本語 🙂.txt", 4096, 100, 0, 0, true, DateTimeOffset.UnixEpoch.AddDays(18_000).AddTicks(1234567)),
            new(3, 1, "", 0, 0, 0, 0, true, DateTimeOffset.UnixEpoch),
            new(int.MaxValue, int.MinValue, new string('x', 255), long.MaxValue, long.MaxValue, int.MaxValue, int.MaxValue, true, DateTimeOffset.MaxValue.ToUniversalTime()),
        };
        Assert.Equal(nodes, StorageNodeCodec.Decode(StorageNodeCodec.Encode(nodes)));
    }

    [Fact]
    public void ANodeWithNoTimeComesBackWithNoTimeAndOneWithATimeKeepsIt()
    {
        var back = StorageNodeCodec.Decode(StorageNodeCodec.Encode([new SpaceNode(1, 0, "a", 1, 1, 0, 0, true, null), new SpaceNode(2, 0, "b", 1, 1, 0, 0, true, new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromHours(5)))]));
        Assert.Null(back[0].Modified);
        Assert.Equal(new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromHours(5)), back[1].Modified);
    }

    [Fact]
    public void NoNodesAndAHugeBatchBothRoundTrip()
    {
        Assert.Empty(StorageNodeCodec.Decode(StorageNodeCodec.Encode([])));
        var many = Result(60_000).Nodes.ToList();
        var text = StorageNodeCodec.Encode(many);
        Assert.Equal(many, StorageNodeCodec.Decode(text));
        // The point of it: well under what the same nodes take as JSON.
        Assert.True(text.Length < System.Text.Json.JsonSerializer.Serialize(many).Length * 0.6, $"{text.Length} characters");
    }

    [Theory]
    [InlineData("")]
    [InlineData("AA==")]
    [InlineData("not base64 at all!")]
    [InlineData("AQAAAAEAAAD/////")]
    public void TextThatIsNotAnEncodedBatchIsRefused(string text) => Assert.Throws<FormatException>(() => StorageNodeCodec.Decode(text));

    [Fact]
    public async Task ABigTreeArrivesInSeveralLinesAndAnOldHelpersPlainNodesAreStillRead()
    {
        // 25,000 nodes are sent in three lines; each line carries its nodes in the compact form.
        var sent = Result(25_000);
        var (session, _) = Start((_, _, _) => sent);
        using var _ = session;
        await session.OpenAsync();
        var received = await session.ScanDriveAsync(@"C:\", null, CancellationToken.None);
        Assert.Equal(sent.Nodes, received.Nodes);

        var message = new StorageMessage("nodes", Nodes: [.. sent.Nodes.Take(3)]);
        var json = System.Text.Json.JsonSerializer.Serialize(message);
        var read = System.Text.Json.JsonSerializer.Deserialize<StorageMessage>(json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Null(read.NodesBin);
        Assert.Equal(3, read.Nodes!.Count);
    }

    // ---- Remembering a drive ----

    [Fact]
    public async Task ASecondLookAtADriveIsBroughtUpToDateFromItsJournalAndAFullScanCanBeAskedFor()
    {
        var volume = FakeNtfsVolume.Standard();
        var service = new NtfsScanService(_ => volume);
        Task<int>? helper = null;
        using var session = new StorageSession(name => helper = StorageHost.RunAsync([StorageHost.Command, name], () => true, null, null, TimeSpan.FromSeconds(20), _ => true, service), TimeSpan.FromSeconds(10));
        await session.OpenAsync();

        var first = await session.ScanDriveAsync(@"X:\", null, CancellationToken.None);
        Assert.Equal("mft", first.Method);
        volume.RawReads = volume.BulkReads = 0;
        volume.Put(12, MftRecord.File("new.bin", 6).NonResident(50 * FakeNtfsVolume.Mb, 50 * FakeNtfsVolume.Mb).Build());
        var second = await session.ScanDriveAsync(@"X:\", null, CancellationToken.None);
        Assert.Equal("mft-usn", second.Method);
        Assert.Equal(first.ScannedAllocatedBytes + 50 * FakeNtfsVolume.Mb, second.ScannedAllocatedBytes);
        Assert.Equal(0, volume.RawReads + volume.BulkReads);
        Assert.Contains(second.Nodes, x => x.Name == "new.bin");

        var forced = await session.ScanDriveAsync(@"X:\", null, CancellationToken.None, forceFull: true);
        Assert.Equal("mft", forced.Method);
        Assert.True(volume.RawReads + volume.BulkReads > 0);
        Assert.Equal(second.ScannedAllocatedBytes, forced.ScannedAllocatedBytes);

        // When the helper leaves, it lets go of what it remembered.
        session.Close();
        await helper!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, service.Remembered);
    }

    // ---- Compacting ----

    private VhdxCompactor Compactor(List<string>? calls = null, long before = 10_000, long after = 4_000)
    {
        var size = before;
        return new VhdxCompactor((file, arguments, _, _) =>
        {
            calls?.Add(Path.GetFileName(file) + " " + string.Join(' ', arguments.Take(2)));
            if (Path.GetFileName(file) == "diskpart.exe") size = after;
            return Task.FromResult<StorageProcess.Outcome?>(new StorageProcess.Outcome(0, ""));
        }, _ => true, _ => size, folder, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ADiskIsCompactedByTheHelperAndTheStepsAreReported()
    {
        var disk = Path.Combine(folder, "ext4.vhdx"); File.WriteAllText(disk, "x");
        var calls = new List<string>();
        var (session, _) = Start(compactor: Compactor(calls));
        using var _ = session;
        await session.OpenAsync();
        var steps = new List<string>();
        var result = await session.CompactAsync(new VhdxCompactRequest(disk, "Ubuntu"), new Steps(steps));

        Assert.Equal((10_000, 4_000, 6_000, true), (result.BeforeBytes, result.AfterBytes, result.ReclaimedBytes, result.Trimmed));
        Assert.Equal(3, steps.Count);
        Assert.StartsWith("wsl.exe -d", calls[0]);
        Assert.Equal("wsl.exe --shutdown", calls[1]);
        Assert.StartsWith("diskpart.exe /s", calls[2]);
    }

    private sealed class Steps(List<string> into) : IProgress<string> { public void Report(string value) => into.Add(value); }

    [Theory]
    [InlineData(@"C:\x\a;b.vhdx", null)]
    [InlineData(@"relative.vhdx", null)]
    [InlineData(@"C:\x\notthere.vhdx", null)]
    [InlineData("OK", "a;b")]
    public async Task TheHelperChecksThePathAndNameAgainWhateverTheAppSent(string path, string? distro)
    {
        var calls = new List<string>();
        var real = Path.Combine(folder, "real.vhdx"); File.WriteAllText(real, "x");
        var (session, _) = Start(compactor: Compactor(calls));
        using var _ = session;
        await session.OpenAsync();
        var request = new VhdxCompactRequest(path == "OK" ? real : path, distro);
        await Assert.ThrowsAsync<IOException>(() => session.CompactAsync(request, null));
        Assert.Empty(calls);
    }

    // ---- Deleting a disk Windows holds ----

    private VhdxElevatedDeleter Deleter(List<string>? calls = null, bool locked = false) => new((file, arguments, _, _) =>
    {
        calls?.Add(Path.GetFileName(file) + " " + string.Join(' ', arguments.Take(1)));
        return Task.FromResult<StorageProcess.Outcome?>(new StorageProcess.Outcome(0, ""));
    }, _ => !locked, File.Exists, File.Delete, folder, TimeSpan.FromMilliseconds(300));

    [Fact]
    public async Task ADiskIsDetachedAndDeletedByTheHelperAndTheStepsAreReported()
    {
        var disk = Path.Combine(folder, "held.vhdx"); File.WriteAllText(disk, "x");
        var calls = new List<string>();
        var (session, _) = Start(deleter: Deleter(calls));
        using var _ = session;
        await session.OpenAsync();
        var steps = new List<string>();
        await session.DeleteVhdxAsync(disk, new Steps(steps));

        Assert.False(File.Exists(disk));
        Assert.Equal(["Detaching virtual disk", "Removing virtual disk file"], steps.ToArray());
        Assert.Equal(["diskpart.exe /s"], calls.ToArray());
    }

    [Theory]
    [InlineData(@"C:\x\a;b.vhdx")]
    [InlineData(@"relative.vhdx")]
    [InlineData(@"C:\x\notthere.vhdx")]
    [InlineData("notes.txt")]
    [InlineData("")]
    public async Task TheHelperRefusesToDeleteWhatIsNotADiskFileWithoutRunningAnything(string path)
    {
        var calls = new List<string>();
        var notes = Path.Combine(folder, "notes.txt"); File.WriteAllText(notes, "x");
        var (session, _) = Start(deleter: Deleter(calls));
        using var _ = session;
        await session.OpenAsync();
        await Assert.ThrowsAsync<IOException>(() => session.DeleteVhdxAsync(path == "notes.txt" ? notes : path, null));
        Assert.Empty(calls);
        Assert.True(File.Exists(notes));
    }

    [Fact]
    public async Task ADiskThatStaysHeldIsReportedAsAnErrorAndKept()
    {
        var disk = Path.Combine(folder, "stuck.vhdx"); File.WriteAllText(disk, "x");
        var (session, _) = Start(deleter: Deleter(locked: true));
        using var _ = session;
        await session.OpenAsync();
        var error = await Assert.ThrowsAsync<IOException>(() => session.DeleteVhdxAsync(disk, null));
        Assert.Contains("still in use", error.Message);
        Assert.True(File.Exists(disk));
        // The helper is still there for the next request.
        Assert.True(session.IsOpen);
    }

    [Fact]
    public async Task AHelperLeftAloneLeavesByItself()
    {
        var (session, helper) = Start(idle: TimeSpan.FromMilliseconds(300));
        using var _ = session;
        await session.OpenAsync();
        Assert.Equal(0, await helper());
    }

    // ---- The engine's choice between the fast scan and the walk ----

    private (StorageEngine Engine, string Folder) Engine(Func<string, Task> launch, string name)
    {
        var target = Path.Combine(folder, name);
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(target, "f.bin"), new byte[5000]);
        return (new StorageEngine(new StorageSession(launch, helloTimeout: TimeSpan.FromSeconds(5)), null, _ => true), target);
    }

    [Fact]
    public async Task DecliningPermissionFallsBackToWalkingWithAQuietNote()
    {
        var (engine, target) = Engine(_ => throw new OperationCanceledException(), "declined");
        var outcome = await engine.ScanAsync(target, new Steps2(), CancellationToken.None);
        Assert.Equal("walk", outcome.Result.Method);
        Assert.Equal(1, outcome.Result.TotalFiles);
        Assert.Contains("declined", outcome.Note);
    }

    private sealed class Steps2 : IProgress<SpaceScanProgress> { public void Report(SpaceScanProgress value) { } }

    [Fact]
    public async Task AHelperThatCannotRunFallsBackToWalkingToo()
    {
        var (engine, target) = Engine(name => StorageHost.RunAsync([StorageHost.Command, name], () => false, null, null, TimeSpan.FromSeconds(5), _ => true), "notadmin");
        var outcome = await engine.ScanAsync(target, new Steps2(), CancellationToken.None);
        Assert.Equal("walk", outcome.Result.Method);
        Assert.Contains("administrator", outcome.Note);
    }

    [Fact]
    public async Task WhenTheFastScanWorksThereIsNoNote()
    {
        var (engine, _) = Engine(name => StorageHost.RunAsync([StorageHost.Command, name], () => true, (_, _, _) => Result(3), null, TimeSpan.FromSeconds(5), _ => true), "fast");
        var outcome = await engine.ScanAsync(@"C:\", new Steps2(), CancellationToken.None);
        Assert.Equal("mft", outcome.Result.Method);
        Assert.Null(outcome.Note);
    }

    [Fact]
    public async Task AFolderIsAlwaysWalkedAndNeverAsksForPermission()
    {
        var asked = false;
        var target = Path.Combine(folder, "plain"); Directory.CreateDirectory(target);
        var engine = new StorageEngine(new StorageSession(_ => { asked = true; return Task.CompletedTask; }), null);
        var outcome = await engine.ScanAsync(target, new Steps2(), CancellationToken.None);
        Assert.Equal("walk", outcome.Result.Method);
        Assert.Null(outcome.Note);
        Assert.False(asked);
    }
}
