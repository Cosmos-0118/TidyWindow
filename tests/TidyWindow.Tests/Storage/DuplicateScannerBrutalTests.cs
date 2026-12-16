using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TidyWindow.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace TidyWindow.Next.Tests;

/// <summary>
/// The duplicate search held to its promises: not one false match and not one missed copy at any place a shortcut could hide a difference, thousands of files in a few hundred folders
/// with every kind of awkward file in them, no stale answers from what it remembers, no work on the caller's thread, and a clean stop.
/// </summary>
public sealed class DuplicateScannerBrutalTests : IDisposable
{
    private const int Kb = 1024;
    private readonly ITestOutputHelper output;
    private readonly string root = Path.Combine(Path.GetTempPath(), "tidywindow-brutal-" + Guid.NewGuid().ToString("N"));

    public DuplicateScannerBrutalTests(ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        // A junction is removed as the link it is, never followed into what it points at.
        foreach (var link in Directory.EnumerateDirectories(root, "jx*"))
        {
            try { Directory.Delete(link); } catch (IOException) { }
        }
        try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    private static byte[] Content(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Flipped(byte[] bytes, int at)
    {
        var copy = (byte[])bytes.Clone();
        copy[at] ^= 0xFF;
        return copy;
    }

    private string Put(string relative, byte[] bytes)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private DuplicateOptions Options(long min = Kb, bool developer = false, params string[] folders) => new(folders.Length == 0 ? [root] : folders, min, developer);

    private sealed class Phases : IProgress<DuplicateProgress>
    {
        public readonly ConcurrentQueue<DuplicateProgress> Reports = new();
        public void Report(DuplicateProgress value) => Reports.Enqueue(value);
        public bool Saw(string phase) => Reports.Any(x => x.Phase == phase);
    }

    private static string Folder(DuplicateFile file) => Path.GetFileName(Path.GetDirectoryName(file.Path))!;

    // ---- One byte, anywhere ----

    [Theory]
    [InlineData(64 * Kb)]
    [InlineData(1024 * Kb)]
    [InlineData(4096 * Kb)]
    public async Task AOneByteDifferenceAnywhereIsNeverMissedAndNeverInvented(int length)
    {
        var original = Content(length, 11);
        var middle = (int)Math.Clamp((length / 2) & ~4095L, 4096, length - 4096);
        var positions = new[] { 0, 1, 4095, 4096, middle - 1, middle, middle + 4095, middle + 4096, length / 4, 3 * length / 4, length - 4097, length - 4096, length - 1 }
            .Where(x => x >= 0 && x < length).Distinct().ToArray();

        // Every flipped version has a twin, and every one of them has the same length, so all of them meet in one size bucket.
        Put(@"base\a.bin", original); Put(@"base\b.bin", original);
        foreach (var at in positions)
        {
            var changed = Flipped(original, at);
            Put($@"at{at}\x.bin", changed); Put($@"at{at}\y.bin", changed);
        }

        var result = await new DuplicateScanner().ScanAsync(Options(), null, CancellationToken.None);
        Assert.Equal(0, result.Unreadable);
        Assert.Equal(positions.Length * 2 + 2, result.FilesChecked);
        Assert.Equal(positions.Length + 1, result.Groups.Count);
        foreach (var group in result.Groups)
        {
            Assert.Equal(2, group.Files.Count);
            Assert.Equal(Folder(group.Files[0]), Folder(group.Files[1]));
            Assert.Equal(length, group.Length);
            Assert.Equal(64, group.Hash.Length);
        }
        Assert.Equal(positions.Length + 1, result.Groups.Select(x => Folder(x.Files[0])).Distinct().Count());
        Assert.Equal((long)length * (positions.Length + 1), result.WastedBytes);
        Assert.Equal(positions.Length + 1, result.Groups.Select(x => x.Hash).Distinct().Count());
    }

    [Fact]
    public async Task ADifferenceInTheMiddleIsCaughtBeforeAnyFileIsReadInFull()
    {
        var original = Content(1024 * Kb, 5);
        var middle = (1024 * Kb / 2) & ~4095;
        Put(@"m\a.bin", original);
        Put(@"m\b.bin", Flipped(original, middle + 100));
        var phases = new Phases();
        var result = await new DuplicateScanner().ScanAsync(Options(), phases, CancellationToken.None);
        Assert.Empty(result.Groups);
        Assert.True(phases.Saw("Looking through folders"));
        Assert.False(phases.Saw("Reading files in full"), "the start, middle and end already told them apart");
    }

    [Fact]
    public async Task ADifferenceOutsideEverySampleNeedsTheFullReadAndIsFoundThere()
    {
        var original = Content(1024 * Kb, 6);
        Put(@"n\a.bin", original);
        Put(@"n\b.bin", Flipped(original, 1024 * Kb / 4));
        var phases = new Phases();
        var result = await new DuplicateScanner().ScanAsync(Options(), phases, CancellationToken.None);
        Assert.Empty(result.Groups);
        Assert.True(phases.Saw("Reading files in full"));

        Put(@"n\c.bin", original);
        phases = new Phases();
        var group = Assert.Single((await new DuplicateScanner().ScanAsync(Options(), phases, CancellationToken.None)).Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.True(phases.Saw("Reading files in full"));
    }

    [Fact]
    public async Task FilesOf16KbOrLessAreSettledByTheFirstReadAndStillExact()
    {
        foreach (var size in new[] { 2, 100, 4095, 4096, 4097, 8192, 16383, 16384 })
        {
            var original = Content(size, size);
            Put($@"s{size}\a.bin", original); Put($@"s{size}\b.bin", original);
            Put($@"s{size}\c.bin", Flipped(original, size - 1));   // differs in the last byte
            Put($@"s{size}\d.bin", Flipped(original, 0));          // and in the first
        }
        var phases = new Phases();
        var result = await new DuplicateScanner().ScanAsync(Options(min: 1), phases, CancellationToken.None);
        Assert.Equal(8, result.Groups.Count);
        Assert.All(result.Groups, x => Assert.Equal(new[] { "a.bin", "b.bin" }, x.Files.Select(y => Path.GetFileName(y.Path)).ToArray()));
        Assert.Equal(32, result.FilesChecked);
        Assert.False(phases.Saw("Reading files in full"), "a small file is read whole the first time");

        // The first size over the line goes the longer way and is just as exact.
        var big = Content(16385, 1);
        Put(@"t\a.bin", big); Put(@"t\b.bin", big); Put(@"t\c.bin", Flipped(big, 16384));
        var bigResult = await new DuplicateScanner().ScanAsync(Options(min: 1, folders: Path.Combine(root, "t")), null, CancellationToken.None);
        Assert.Equal(2, Assert.Single(bigResult.Groups).Files.Count);
    }

    [Fact]
    public async Task MinimumSizeDecidesWhatIsLookedAtEvenForTinyFiles()
    {
        Put(@"a\x1", Content(900, 1)); Put(@"a\x2", Content(900, 1));
        Assert.Empty((await new DuplicateScanner().ScanAsync(Options(min: Kb), null, CancellationToken.None)).Groups);
        Assert.Single((await new DuplicateScanner().ScanAsync(Options(min: 1), null, CancellationToken.None)).Groups);
        Assert.Single((await new DuplicateScanner().ScanAsync(Options(min: 0), null, CancellationToken.None)).Groups);
    }

    // ---- Scale ----

    [Fact]
    public async Task ThousandsOfAwkwardFilesComeOutExactlyRightColdAndWarm()
    {
        var writes = new List<(string Path, byte[] Bytes)>();
        string Leaf(int i) => Path.Combine(root, $"top{i / 25 % 10}", $"mid{i / 5 % 5}", $"leaf{i % 5}", $"x{i % 250}");
        string Add(int leaf, string name, byte[] bytes)
        {
            var path = Path.Combine(Leaf(leaf), name);
            writes.Add((path, bytes));
            return path;
        }

        var random = new Random(2026);
        var expectedGroups = new List<(long Length, string[] Paths)>();
        long expectedChecked = 0;

        // Every size different: nothing here may be opened.
        for (var i = 0; i < 4000; i++) { Add(i % 250, $"unique{i}.bin", Content(1100 + i, i)); expectedChecked++; }
        // Same size, different content: the start tells them apart.
        for (var j = 0; j < 300; j++) { Add(random.Next(250), $"twin{j}a.bin", Content(5200 + j, 1_000_000 + j)); Add(random.Next(250), $"twin{j}b.bin", Content(5200 + j, 2_000_000 + j)); expectedChecked += 2; }
        // Same size, same start and end, one byte different further in: the full read tells them apart.
        for (var j = 0; j < 40; j++)
        {
            var bytes = Content(20000 + j, 3_000_000 + j);
            Add(random.Next(250), $"near{j}a.bin", bytes); Add(random.Next(250), $"near{j}b.bin", Flipped(bytes, 5000 + j));
            expectedChecked += 2;
        }
        // Real copies, two to five of each, small and large.
        long expectedWaste = 0;
        for (var g = 0; g < 150; g++)
        {
            var size = g < 75 ? 6000 + g : 17000 + g;
            var copies = 2 + g % 4;
            var bytes = Content(size, 4_000_000 + g);
            var paths = new List<string>();
            for (var c = 0; c < copies; c++) paths.Add(Add(random.Next(250), $"dup{g}_{c}.bin", bytes));
            expectedGroups.Add((size, paths.ToArray()));
            expectedWaste += (long)size * (copies - 1);
            expectedChecked += copies;
        }
        // Zero-byte, hidden, system and developer-folder files: never looked at.
        for (var z = 0; z < 100; z++) Add(random.Next(250), $"empty{z}", []);
        var attributed = new List<(string Path, FileAttributes Attributes)>();
        for (var h = 0; h < 25; h++)
        {
            var bytes = Content(9000 + h, 5_000_000 + h);
            attributed.Add((Add(h, $"hidden{h}a.bin", bytes), FileAttributes.Hidden)); attributed.Add((Add(h + 25, $"hidden{h}b.bin", bytes), FileAttributes.Hidden));
            var more = Content(9100 + h, 6_000_000 + h);
            attributed.Add((Add(h, $"system{h}a.bin", more), FileAttributes.System)); attributed.Add((Add(h + 25, $"system{h}b.bin", more), FileAttributes.System));
        }
        for (var d = 0; d < 20; d++)
        {
            var bytes = Content(9300 + d, 7_000_000 + d);
            writes.Add((Path.Combine(root, "proj", ".git", "objects", $"g{d}a"), bytes)); writes.Add((Path.Combine(root, "proj", ".git", "objects", $"g{d}b"), bytes));
            writes.Add((Path.Combine(root, "proj", "node_modules", "pkg", $"n{d}a"), bytes)); writes.Add((Path.Combine(root, "proj", "node_modules", "pkg2", $"n{d}b"), bytes));
        }

        foreach (var directory in writes.Select(x => Path.GetDirectoryName(x.Path)!).Distinct()) Directory.CreateDirectory(directory);
        Parallel.ForEach(writes, new ParallelOptions { MaxDegreeOfParallelism = 8 }, file => File.WriteAllBytes(file.Path, file.Bytes));
        foreach (var (path, attributes) in attributed) File.SetAttributes(path, attributes);

        // Hard links: a file with one more name and a real copy (one group of two), and files with two names and nothing else (no group).
        for (var h = 0; h < 20; h++)
        {
            var bytes = Content(7000 + h, 8_000_000 + h);
            var original = Path.Combine(Leaf(h), $"hl{h}.bin"); var link = Path.Combine(Leaf(h + 100), $"hl{h}_link.bin"); var copy = Path.Combine(Leaf(h + 50), $"hl{h}_copy.bin");
            foreach (var path in new[] { original, link, copy }) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(original, bytes); File.WriteAllBytes(copy, bytes);
            Assert.True(CreateHardLinkW(link, original, IntPtr.Zero));
            expectedGroups.Add((7000 + h, [original, copy]));
            expectedWaste += 7000 + h;
            expectedChecked += 3;
        }
        for (var h = 0; h < 30; h++)
        {
            var original = Path.Combine(Leaf(h), $"only{h}.bin"); var link = Path.Combine(Leaf(h + 120), $"only{h}_link.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            File.WriteAllBytes(original, Content(8000 + h, 9_000_000 + h));
            Assert.True(CreateHardLinkW(link, original, IntPtr.Zero));
            expectedChecked += 2;
        }

        // A junction into the tree must not be followed (it would list every file again).
        var junction = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "jx")}\" \"{Path.Combine(root, "top0")}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        junction!.WaitForExit();
        output.WriteLine($"junction created: {junction.ExitCode == 0}");

        var fileCount = Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Count(x => !x.Contains(@"\jx\"));
        var folderCount = Directory.EnumerateDirectories(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Count(x => !x.Contains(@"\jx"));
        output.WriteLine($"{fileCount:N0} files in {folderCount:N0} folders; {expectedGroups.Count} real groups expected, {expectedChecked:N0} files big enough to check");
        Assert.True(fileCount >= 5000, $"only {fileCount} files");
        Assert.True(folderCount >= 250);

        var scanner = new DuplicateScanner();
        var options = Options(min: Kb);
        var watch = Stopwatch.StartNew();
        var cold = await scanner.ScanAsync(options, null, CancellationToken.None);
        var coldWall = watch.ElapsedMilliseconds;
        var remembered = scanner.Cache.Count;
        watch.Restart();
        var warm = await scanner.ScanAsync(options, null, CancellationToken.None);
        var warmWall = watch.ElapsedMilliseconds;
        watch.Restart();
        var warmAgain = await scanner.ScanAsync(options, null, CancellationToken.None);
        var warmAgainWall = watch.ElapsedMilliseconds;
        output.WriteLine($"cold scan: {coldWall} ms wall ({cold.Elapsed.TotalMilliseconds:N0} ms reported); warm scan: {warmWall} ms wall ({warm.Elapsed.TotalMilliseconds:N0} ms reported); warm again: {warmAgainWall} ms");
        output.WriteLine($"{cold.FilesChecked:N0} files checked, {cold.Groups.Count} groups, {cold.WastedBytes:N0} bytes wasted, {cold.Unreadable} unreadable, scanner cache holds {scanner.Cache.Count:N0} files");

        foreach (var result in new[] { cold, warm, warmAgain })
        {
            Assert.Equal(0, result.Unreadable);
            Assert.Equal(expectedChecked, result.FilesChecked);
            Assert.Equal(expectedGroups.Count, result.Groups.Count);
            Assert.Equal(expectedWaste, result.WastedBytes);
            var found = result.Groups.Select(x => (x.Length, string.Join('|', x.Files.Select(y => y.Path).Order(StringComparer.OrdinalIgnoreCase)))).OrderBy(x => x.Item2, StringComparer.OrdinalIgnoreCase).ToList();
            var expected = expectedGroups.Select(x => (x.Length, string.Join('|', x.Paths.Order(StringComparer.OrdinalIgnoreCase)))).OrderBy(x => x.Item2, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Equal(expected, found);
            Assert.Equal(result.Groups.Select(x => x.WastedBytes).OrderByDescending(x => x), result.Groups.Select(x => x.WastedBytes));
        }
        Assert.Equal(cold.Groups.Select(x => x.Hash), warm.Groups.Select(x => x.Hash));
        Assert.True(coldWall < 10_000, $"cold scan took {coldWall} ms");
        // Wall time on a shared runner includes waiting to get a thread, so speed is judged by the time the scans report for themselves, and "served from memory" by the cache not growing.
        Assert.True(warm.Elapsed.TotalMilliseconds < 1_500, $"warm scan took {warm.Elapsed.TotalMilliseconds:N0} ms");
        Assert.True(remembered > 0);
        Assert.Equal(remembered, scanner.Cache.Count);
        Assert.Equal(0, scanner.ActiveWorkers);
    }

    // ---- What it remembers must never be stale ----

    [Theory]
    [InlineData(8000)]
    [InlineData(200_000)]
    public async Task AFileChangedInPlaceKeepingItsLengthAndWriteTimeIsNeverServedFromMemory(int length)
    {
        var bytes = Content(length, 77);
        var a = Put(@"c\a.bin", bytes);
        var b = Put(@"c\b.bin", bytes);
        var scanner = new DuplicateScanner();
        var options = Options(min: 1);

        Assert.Single((await scanner.ScanAsync(options, null, CancellationToken.None)).Groups);
        Assert.Single((await scanner.ScanAsync(options, null, CancellationToken.None)).Groups);   // from memory
        Assert.True(scanner.Cache.Count >= 2);

        var stamp = File.GetLastWriteTimeUtc(b);
        Thread.Sleep(40);
        var edit = length / 4;   // outside the first 4 KB, the middle and the last 4 KB of the big one
        using (var stream = new FileStream(b, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Position = edit;
            stream.WriteByte((byte)(bytes[edit] ^ 0xFF));
        }
        File.SetLastWriteTimeUtc(b, stamp);   // the writer puts the old time back
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(b));
        Assert.Equal(length, new FileInfo(b).Length);

        var changed = await scanner.ScanAsync(options, null, CancellationToken.None);
        Assert.Empty(changed.Groups);
        Assert.Equal(0, changed.Unreadable);

        Thread.Sleep(40);
        using (var stream = new FileStream(b, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Position = edit;
            stream.WriteByte(bytes[edit]);
        }
        File.SetLastWriteTimeUtc(b, stamp);
        var restored = Assert.Single((await scanner.ScanAsync(options, null, CancellationToken.None)).Groups);
        Assert.Equal(new[] { a, b }.Order(StringComparer.OrdinalIgnoreCase), restored.Files.Select(x => x.Path));
    }

    [Fact]
    public void WhatIsRememberedIsBoundedAndTheNewestSurvives()
    {
        var cache = new DuplicateHashCache(capacity: 50);
        var hash = new Hash256(1, 2, 3, 4);
        for (var i = 0; i < 1000; i++) cache.Store(new DuplicateCacheKey(1, i + 1, 100, 5, 6), DuplicateCacheRecord.HasFull, hash);
        Assert.True(cache.Count <= 100, $"holds {cache.Count}");
        Assert.True(cache.TryGet(new DuplicateCacheKey(1, 1000, 100, 5, 6), out var newest));
        Assert.True(newest.Has(DuplicateCacheRecord.HasFull));
        Assert.Equal(hash, newest.Full);
        Assert.False(cache.TryGet(new DuplicateCacheKey(1, 1, 100, 5, 6), out _));
        // A different write time, change time or length is a different file.
        Assert.False(cache.TryGet(new DuplicateCacheKey(1, 1000, 100, 5, 7), out _));
        Assert.False(cache.TryGet(new DuplicateCacheKey(1, 1000, 100, 4, 6), out _));
        Assert.False(cache.TryGet(new DuplicateCacheKey(1, 1000, 101, 5, 6), out _));

        // Facts about one file add up.
        var key = new DuplicateCacheKey(2, 7, 100, 5, 6);
        cache.Store(key, DuplicateCacheRecord.HasPrefix, new Hash256(9, 9, 9, 9));
        cache.Store(key, DuplicateCacheRecord.HasMidSuffix, new Hash256(8, 8, 8, 8));
        Assert.True(cache.TryGet(key, out var both));
        Assert.True(both.Has(DuplicateCacheRecord.HasPrefix) && both.Has(DuplicateCacheRecord.HasMidSuffix) && !both.Has(DuplicateCacheRecord.HasFull));
        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    // ---- The caller is never held up ----

    private sealed class FakeUiContext : SynchronizationContext
    {
        public int Posts;
        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref Posts);
    }

    [Fact]
    public async Task TheCallReturnsAtOnceAndNoWorkRunsOnTheCallingThread()
    {
        for (var i = 0; i < 4; i++) Put($@"u\f{i}.bin", Content(100 * Kb, 1));
        using var gate = new ManualResetEventSlim();
        var reportThreads = new ConcurrentBag<int>();
        var stalled = new ManualResetEventSlim();
        var progress = new GatedProgress(reportThreads, gate, stalled);
        var scanner = new DuplicateScanner();

        Task<DuplicateScanResult>? task = null;
        var callerThread = 0;
        var returnedIn = TimeSpan.Zero;
        var returnedUnfinished = false;
        var context = new FakeUiContext();
        var ui = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            callerThread = Environment.CurrentManagedThreadId;
            var watch = Stopwatch.StartNew();
            task = scanner.ScanAsync(Options(), progress, CancellationToken.None);
            returnedIn = watch.Elapsed;
            returnedUnfinished = !task.IsCompleted;
        });
        ui.Start();
        ui.Join();

        // The first report is the very first thing the search does; it is parked on a worker, and the caller has long since got its task back.
        Assert.True(returnedUnfinished);
        Assert.True(stalled.Wait(TimeSpan.FromSeconds(10)), "the search never started");
        Assert.False(task!.IsCompleted);
        output.WriteLine($"ScanAsync returned in {returnedIn.TotalMilliseconds:N2} ms while the first report was still held");
        Assert.True(returnedIn < TimeSpan.FromMilliseconds(500));

        gate.Set();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(result.Groups);
        Assert.DoesNotContain(callerThread, reportThreads);
        Assert.Equal(0, context.Posts);
        Assert.Equal(0, scanner.ActiveWorkers);
    }

    private sealed class GatedProgress(ConcurrentBag<int> threads, ManualResetEventSlim gate, ManualResetEventSlim stalled) : IProgress<DuplicateProgress>
    {
        private int first = 1;
        public void Report(DuplicateProgress value)
        {
            threads.Add(Environment.CurrentManagedThreadId);
            if (Interlocked.Exchange(ref first, 0) == 1)
            {
                stalled.Set();
                gate.Wait(TimeSpan.FromSeconds(30));
            }
        }
    }

    [Fact]
    public async Task ACancelledTokenGivesACancelledTaskWithoutStartingAnything()
    {
        Put(@"k\a.bin", Content(100 * Kb, 1)); Put(@"k\b.bin", Content(100 * Kb, 1));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var scanner = new DuplicateScanner();
        var task = scanner.ScanAsync(Options(), null, cancelled.Token);
        Assert.True(task.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(0, scanner.ActiveWorkers);
    }

    [Theory]
    [InlineData("Looking through folders")]
    [InlineData("Comparing file starts")]
    [InlineData("Reading files in full")]
    public async Task StoppingInAnyPhaseEndsPromptlyLeavesNoThreadsAndTheScannerStillWorks(string stopAt)
    {
        // Enough alike that every phase has work, and bulky enough that the full read would take a while if it were not stopped.
        for (var g = 0; g < 6; g++)
        {
            var bytes = Content(3 * 1024 * Kb, g);
            for (var c = 0; c < 4; c++) Put($@"z{g}\copy{c}.bin", bytes);
        }
        var scanner = new DuplicateScanner();
        for (var round = 0; round < 8; round++)
        {
            using var cancel = new CancellationTokenSource();
            var progress = new StopAt(stopAt, cancel);
            var watch = Stopwatch.StartNew();
            var task = scanner.ScanAsync(Options(), progress, cancel.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(task.IsCanceled);
            Assert.True(watch.ElapsedMilliseconds < 5_000, $"stopping took {watch.ElapsedMilliseconds} ms");
            Assert.Equal(0, scanner.ActiveWorkers);
        }
        var good = await scanner.ScanAsync(Options(), null, CancellationToken.None);
        Assert.Equal(6, good.Groups.Count);
        Assert.All(good.Groups, x => Assert.Equal(4, x.Files.Count));
    }

    private sealed class StopAt(string phase, CancellationTokenSource cancel) : IProgress<DuplicateProgress>
    {
        public void Report(DuplicateProgress value)
        {
            if (value.Phase == phase) cancel.Cancel();
        }
    }

    // ---- Files that fight back ----

    [Fact]
    public async Task AFileLockedByAnotherProgramIsCountedUnreadableAndTheRestAreStillFound()
    {
        var bytes = Content(100 * Kb, 3);
        Put(@"l\a.bin", bytes); Put(@"l\b.bin", bytes);
        var locked = Put(@"l\c.bin", bytes);
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = await new DuplicateScanner().ScanAsync(Options(), null, CancellationToken.None);
        Assert.Equal(1, result.Unreadable);
        Assert.Equal(3, result.FilesChecked);
        var group = Assert.Single(result.Groups);
        Assert.Equal(new[] { "a.bin", "b.bin" }, group.Files.Select(x => Path.GetFileName(x.Path)).ToArray());
    }

    [Fact]
    public async Task AFileThatShrinksOrVanishesBetweenTheListingAndTheReadIsLeftOutNotMatched()
    {
        var bytes = Content(100 * Kb, 4);
        Put(@"g\a.bin", bytes); Put(@"g\b.bin", bytes);
        var shrinking = Put(@"g\c.bin", bytes);
        var vanishing = Put(@"g\d.bin", bytes);
        var scanner = new DuplicateScanner();
        var edits = new Edits(shrinking, vanishing);
        var result = await scanner.ScanAsync(Options(), edits, CancellationToken.None);
        Assert.Equal(2, result.Unreadable);
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.DoesNotContain(group.Files, x => x.Path == shrinking || x.Path == vanishing);
    }

    /// <summary>Changes two files at the moment the search announces its second step, after they were listed and before they are read.</summary>
    private sealed class Edits(string shrink, string remove) : IProgress<DuplicateProgress>
    {
        private int done;
        public void Report(DuplicateProgress value)
        {
            if (value.Phase != "Comparing file starts" || Interlocked.Exchange(ref done, 1) == 1) return;
            using (var stream = new FileStream(shrink, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) stream.SetLength(50 * Kb);
            File.Delete(remove);
        }
    }

    [Fact]
    public async Task CopiesInFoldersPastTheOldPathLimitAreFound()
    {
        var deep = root;
        for (var i = 0; i < 3; i++) deep = Path.Combine(deep, new string((char)('a' + i), 90));
        var other = Path.Combine(root, new string('x', 90), new string('y', 90), new string('z', 90));
        var bytes = Content(100 * Kb, 8);
        Directory.CreateDirectory(deep); Directory.CreateDirectory(other);
        File.WriteAllBytes(Path.Combine(deep, "long-name-copy-one.bin"), bytes);
        File.WriteAllBytes(Path.Combine(other, "long-name-copy-two.bin"), bytes);
        File.WriteAllBytes(Path.Combine(other, "long-name-other.bin"), Flipped(bytes, 77_000));
        Assert.True(Path.Combine(deep, "long-name-copy-one.bin").Length > 260);

        var result = await new DuplicateScanner().ScanAsync(Options(), null, CancellationToken.None);
        Assert.Equal(0, result.Unreadable);
        Assert.Equal(3, result.FilesChecked);
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.All(group.Files, x => Assert.True(x.Path.Length > 260, x.Path));
    }

    [Fact]
    public async Task ManyNamesOfOneFileAreOneFileAndOverlappingFoldersCountNothingTwice()
    {
        var bytes = Content(300 * Kb, 9);
        var original = Put(@"h\original.bin", bytes);
        Put(@"h\copy.bin", bytes);
        Directory.CreateDirectory(Path.Combine(root, "h", "sub"));
        foreach (var link in new[] { @"h\l1.bin", @"h\l2.bin", @"h\sub\l3.bin" }) Assert.True(CreateHardLinkW(Path.Combine(root, link), original, IntPtr.Zero));

        // The same place five ways: with and without the closing backslash, in capitals, a folder inside it, and one inside that.
        var folders = new[] { root + @"\", root.ToUpperInvariant(), Path.Combine(root, "h") + @"\", Path.Combine(root, "H", "SUB"), root };
        var result = await new DuplicateScanner().ScanAsync(Options(folders: folders), null, CancellationToken.None);
        Assert.Equal(5, result.FilesChecked);
        Assert.Equal(0, result.Unreadable);
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.Equal(300 * Kb, group.WastedBytes);
        Assert.Equal(new[] { "copy.bin", "l1.bin" }, group.Files.Select(x => Path.GetFileName(x.Path)).ToArray());
        Assert.Equal(group.Files.Count, group.Files.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task ALinkedFolderIsNotFollowedAndAnUnknownOrProtectedFolderIsIgnored()
    {
        var bytes = Content(100 * Kb, 10);
        Put(@"real\a.bin", bytes); Put(@"real\b.bin", bytes);
        var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "jxlink")}\" \"{Path.Combine(root, "real")}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        made!.WaitForExit();
        output.WriteLine($"junction created: {made.ExitCode == 0}");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var result = await new DuplicateScanner().ScanAsync(Options(folders: [root, Path.Combine(root, "missing"), windows, @"C:\", ""]), null, CancellationToken.None);
        Assert.Equal(2, result.FilesChecked);
        Assert.Single(result.Groups);
        Assert.All(result.Groups[0].Files, x => Assert.DoesNotContain("jxlink", x.Path));

        var none = await new DuplicateScanner().ScanAsync(new DuplicateOptions([]), null, CancellationToken.None);
        Assert.Empty(none.Groups);
        Assert.Equal(0, none.FilesChecked);
    }

    // ---- Reporting ----

    [Fact]
    public async Task ProgressIsThrottledNotFloodedAndPhasesComeInOrder()
    {
        // 800 groups of three, each just over 16 KB so that every phase has to run.
        var files = Enumerable.Range(0, 800).Select(g => (g, bytes: Content(17 * Kb + g, g))).ToList();
        foreach (var directory in Enumerable.Range(0, 40).Select(x => Path.Combine(root, $"p{x}"))) Directory.CreateDirectory(directory);
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 8 }, file =>
        {
            for (var c = 0; c < 3; c++) File.WriteAllBytes(Path.Combine(root, $"p{(file.g + c * 7) % 40}", $"f{file.g}_{c}.bin"), file.bytes);
        });

        var phases = new Phases();
        var result = await new DuplicateScanner().ScanAsync(Options(), phases, CancellationToken.None);
        Assert.Equal(800, result.Groups.Count);
        Assert.Equal(2400, result.FilesChecked);
        var reports = phases.Reports.ToArray();
        output.WriteLine($"{reports.Length} reports for {result.FilesChecked:N0} files; phases: {string.Join(" > ", reports.Select(x => x.Phase).Distinct())}");
        Assert.True(reports.Length < result.FilesChecked / 10, $"{reports.Length} reports for {result.FilesChecked} files");
        Assert.True(reports.Length < 200);
        Assert.Equal("Looking through folders", reports[0].Phase);
        var order = reports.Select(x => x.Phase).Distinct().ToArray();
        Assert.Equal(new[] { "Looking through folders", "Comparing file starts", "Reading files in full" }, order);
        // The end of every step is always reported, complete.
        foreach (var phase in new[] { "Comparing file starts", "Reading files in full" })
        {
            var last = reports.Last(x => x.Phase == phase);
            Assert.Equal(last.Total, last.Done);
        }
        Assert.All(reports, x => Assert.True(x.Done >= 0 && x.Total >= 0));
    }

    // ---- The pieces ----

    [Fact]
    public void TheListingGivesEachFilesIdentitySoNamesOfOneFileAreKnownWithoutOpeningThem()
    {
        var a = Put(@"w\a.bin", Content(5000, 1));
        var b = Path.Combine(root, "w", "b.bin");
        Assert.True(CreateHardLinkW(b, a, IntPtr.Zero));
        Put(@"w\c.bin", Content(5000, 1));
        Directory.CreateDirectory(Path.Combine(root, "w", "subdir"));

        var seen = new Dictionary<string, (uint Attributes, long Size, long Written, long Changed, long Id)>();
        var error = StorageWin32.ListWithIds(Path.Combine(root, "w"), (name, attributes, size, written, changed, id) => seen[name.ToString()] = (attributes, size, written, changed, id));
        Assert.Equal(0, error);
        Assert.Equal(4, seen.Count);
        Assert.NotEqual(0, seen["a.bin"].Id);
        Assert.Equal(seen["a.bin"].Id, seen["b.bin"].Id);
        Assert.NotEqual(seen["a.bin"].Id, seen["c.bin"].Id);
        Assert.Equal(5000, seen["c.bin"].Size);
        Assert.NotEqual(0, seen["c.bin"].Written);
        Assert.True(seen["c.bin"].Changed >= seen["c.bin"].Written);
        Assert.True((seen["subdir"].Attributes & StorageWin32.DirectoryAttribute) != 0);

        // The same ids come from opening the file, which is what the listing must agree with.
        using var handle = File.OpenHandle(a);
        var identity = StorageWin32.Identity(handle)!.Value;
        Assert.Equal((long)identity.Index, seen["a.bin"].Id);
        Assert.Equal(identity.Volume, StorageWin32.VolumeSerial(root));
        Assert.NotEqual(0u, StorageWin32.VolumeSerial(root));

        Assert.NotEqual(0, StorageWin32.ListWithIds(Path.Combine(root, "nothing-here"), (_, _, _, _, _, _) => { }));
        output.WriteLine($"{Path.GetPathRoot(root)} is {(StorageWin32.IsSsd(root) is { } ssd ? (ssd ? "an SSD (no seek penalty)" : "a spinning disk") : "unknown (treated as fast)")}");
        Assert.Equal(StorageWin32.IsSsd(root), StorageWin32.IsSsd(root));
        Assert.Null(StorageWin32.IsSsd(@"\\server\share\x"));
    }

    [Fact]
    public void ThePathGuardKeepsItsRulesAndIsFast()
    {
        Assert.True(DuplicatePathGuard.IsProtected(@"D:\x\$RECYCLE.BIN\y"));
        Assert.True(DuplicatePathGuard.IsProtected(@"D:\data\Windows.OLD\x"));
        Assert.True(DuplicatePathGuard.IsProtected(@"E:\system volume information"));
        Assert.True(DuplicatePathGuard.IsProtected(@"D:\x\$WinREAgent\y"));
        Assert.False(DuplicatePathGuard.IsProtected(@"D:\$Recycle.Bin2\x"));
        Assert.False(DuplicatePathGuard.IsProtected(@"D:\my System Volume Information backup\x"));
        Assert.True(DuplicatePathGuard.IsProtected(@"D:\Keep\a.bin", new[] { @"D:\Keep\" }));
        Assert.True(DuplicatePathGuard.IsProtected(@"d:\keep", new List<string> { @"D:\Keep" }));
        Assert.False(DuplicatePathGuard.IsProtected(@"D:\Keeper\a.bin", new[] { @"D:\Keep\" }));
        Assert.False(DuplicatePathGuard.IsProtected(@"D:\Keep\a.bin", new[] { "" }));
        Assert.True(DuplicatePathGuard.IsProtected(@"x:\a\..\..\"));
        Assert.True(DuplicatePathGuard.IsProtected("   "));
        Assert.True(DuplicatePathGuard.IsProtected("a\0b"));

        var path = @"D:\Photos\2024\Holidays\Italy\day-12\IMG_0001.jpg";
        var extra = new[] { @"D:\Undo", @"E:\Other" };
        const int Calls = 200_000;
        var watch = Stopwatch.StartNew();
        var protectedCount = 0;
        for (var i = 0; i < Calls; i++)
            if (DuplicatePathGuard.IsProtected(path, extra)) protectedCount++;
        watch.Stop();
        output.WriteLine($"{Calls:N0} path checks in {watch.ElapsedMilliseconds} ms ({watch.Elapsed.TotalMilliseconds * 1000 / Calls:N2} us each)");
        Assert.Equal(0, protectedCount);
        Assert.True(watch.ElapsedMilliseconds < 3_000);
    }
}
