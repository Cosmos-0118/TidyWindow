using System.Collections.Concurrent;
using System.Net;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class WingetDownloadWatcherTests
{
    private const string Url = "Downloading https://github.com/ip7z/7zip/releases/download/26.05/7z2605-x64.msi\r\n";

    [Fact]
    public async Task ReportsThePercentageWhileWingetIsDownloadingAndLeavesItsOutputAlone()
    {
        var runner = new PollingRunner();
        var seen = new Recorder();
        using var watcher = new WingetDownloadWatcher(seen, runner);
        watcher.Report(new("Found 7-Zip [7zip.7zip] Version 26.05\r\n"));
        watcher.Report(new(Url));
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runner.Print("0/2000\n1000/2000\n");
        runner.Print("1000/2000\n1990/2000\n");
        await seen.WaitForAsync(x => x is { Kind: CommandOutputKind.Transfer, Text: "Downloading 99%" });
        Assert.Equal(["Downloading 0%", "Downloading 50%", "Downloading 99%"], seen.Transfers);
        Assert.Equal(["Found 7-Zip [7zip.7zip] Version 26.05\r\n", Url], seen.Items.Where(x => x.Kind == CommandOutputKind.Output).Select(x => x.Text));
    }

    [Fact]
    public async Task NumbersSplitAcrossChunksAreStillRead()
    {
        var runner = new PollingRunner();
        var seen = new Recorder();
        using var watcher = new WingetDownloadWatcher(seen, runner);
        watcher.Report(new(Url));
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runner.Print("250/10"); runner.Print("00\n");
        await seen.WaitForAsync(x => x.Text == "Downloading 25%");
    }

    [Fact]
    public async Task TheNextLineFromWingetEndsTheDownloadAndStopsThePoller()
    {
        var runner = new PollingRunner();
        var seen = new Recorder();
        using var watcher = new WingetDownloadWatcher(seen, runner);
        watcher.Report(new(Url));
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runner.Print("500/1000\n");
        await seen.WaitForAsync(x => x.Text == "Downloading 50%");
        watcher.Report(new("Successfully verified installer hash\r\n"));
        await runner.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("", seen.Transfers[^1]);
        runner.Print("900/1000\n");
        await Task.Delay(100);
        Assert.Equal(["Downloading 50%", ""], seen.Transfers);
    }

    [Fact]
    public void ADownloadThatAlreadyEndedInTheSameChunkIsNeverWatched()
    {
        var runner = new PollingRunner();
        using var watcher = new WingetDownloadWatcher(new Recorder(), runner);
        watcher.Report(new(Url + "Successfully verified installer hash\r\n"));
        Assert.Equal(0, runner.Runs);
    }

    [Theory]
    [InlineData("Found 7-Zip [7zip.7zip] Version 26.05\r\n")]
    [InlineData("Downloading 50%\r\n")]
    [InlineData("")]
    public void OutputThatIsNotADownloadStartsNothing(string text)
    {
        var runner = new PollingRunner();
        using var watcher = new WingetDownloadWatcher(new Recorder(), runner);
        watcher.Report(new(text));
        Assert.Equal(0, runner.Runs);
    }

    [Fact]
    public async Task ADownloadIsOnlyWatchedOncePerLine()
    {
        var runner = new PollingRunner();
        using var watcher = new WingetDownloadWatcher(new Recorder(), runner);
        watcher.Report(new(Url));
        watcher.Report(new(Url));
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, runner.Runs);
    }

    [Fact]
    public async Task APollerThatCannotRunLeavesTheInstallUntouched()
    {
        var seen = new Recorder();
        using var watcher = new WingetDownloadWatcher(seen, new ThrowingRunner());
        watcher.Report(new(Url));
        watcher.Report(new("Successfully verified installer hash\r\n"));
        await Task.Delay(100);
        Assert.All(seen.Transfers, text => Assert.Equal("", text));
        Assert.Equal(["Downloading https://github.com/ip7z/7zip/releases/download/26.05/7z2605-x64.msi\r\n", "Successfully verified installer hash\r\n"],
            seen.Items.Where(x => x.Kind == CommandOutputKind.Output).Select(x => x.Text));
    }

    [Fact]
    public async Task DisposingStopsThePollerAndClearsTheNumber()
    {
        var runner = new PollingRunner();
        var seen = new Recorder();
        var watcher = new WingetDownloadWatcher(seen, runner);
        watcher.Report(new(Url));
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        watcher.Dispose();
        await runner.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([""], seen.Transfers);
        watcher.Report(new(Url));
        Assert.Equal(1, runner.Runs);
    }

    [Fact]
    public async Task TheQueueShowsTransfersBesideTheOperationAndNotInItsOutput()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<CommandOutput>? captured = null;
        var queue = PackageOperationQueue.WithLiveOutput(async (operation, progress, _) =>
        {
            captured = progress; started.SetResult(); await release.Task;
            return new(ActionOutcome.Completed, operation.Id, "");
        });
        queue.Enqueue([PackageOperation.Install(new(ManagerKind.Winget, "7zip.7zip", "7-Zip", "26.05", "winget"))]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        captured!.Report(new("Downloading https://example.com/a.msi\r\n"));
        var stateVersion = queue.Snapshot().StateVersion;
        captured.Report(new("Downloading 42%", CommandOutputKind.Transfer));
        var running = Assert.Single(queue.Snapshot().Entries);
        Assert.Equal(new CommandProgress("Downloading", 42), running.Progress);
        Assert.Equal("Downloading https://example.com/a.msi\r\n", running.Output);
        Assert.Equal(stateVersion, queue.Snapshot().StateVersion);
        var revision = queue.Snapshot().Revision;
        captured.Report(new("Downloading 42%", CommandOutputKind.Transfer));
        Assert.Equal(revision, queue.Snapshot().Revision);
        captured.Report(new("", CommandOutputKind.Transfer));
        Assert.Null(Assert.Single(queue.Snapshot().Entries).Progress);
        release.SetResult(); await queue.WhenIdleAsync();
    }

    // ---- WinGet downloading with WinINet: size from the server, progress from the file ----

    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private sealed class WinInetFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "tidywindow-winget-temp-" + Guid.NewGuid().ToString("N"));
        public WinInetFixture() => Directory.CreateDirectory(Root);
        public string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
        public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }

        /// <summary>
        /// Makes the file exactly <paramref name="length"/> bytes, as WinGet's writes make it grow. The file is sized outside the watched folder and moved in, so the 10 ms poller can never catch it
        /// freshly created and still empty (which it would report as 0%).
        /// </summary>
        public string Write(string folder, string name, int length)
        {
            var path = Path.Combine(Folder(folder), name);
            var staging = Path.Combine(Path.GetTempPath(), "tidywindow-winget-staging-" + Guid.NewGuid().ToString("N"));
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.SetLength(length);
            File.Move(staging, path, overwrite: true);
            return path;
        }
    }

    private static WingetDownloadWatcher WinInetWatcher(IProgress<CommandOutput> seen, ICommandRunner runner, WinInetFixture temp, HttpMessageHandler handler, string? packageId = "7zip.7zip", Func<WingetDownloaderMode>? mode = null) =>
        new(seen, runner, packageId: packageId, tempRoot: temp.Root, httpHandler: handler, downloaderMode: mode ?? (() => WingetDownloaderMode.WinInet), pollInterval: TimeSpan.FromMilliseconds(10));

    [Fact]
    public async Task WithWinInetTheFileGrowingOnDiskIsTheProgressAndPowerShellIsNeverStarted()
    {
        using var temp = new WinInetFixture();
        var runner = new PollingRunner();
        var seen = new Recorder();
        var server = new SizeServer(2000);
        using var watcher = WinInetWatcher(seen, runner, temp, server);
        watcher.Report(new("Found 7-Zip [7zip.7zip] Version 26.05\r\n"));
        watcher.Report(new(Url));
        var file = temp.Write("7zip.7zip.26.05", Hash, 500);
        await seen.WaitForAsync(x => x.Text == "Downloading 25%");
        temp.Write("7zip.7zip.26.05", Hash, 1000);
        await seen.WaitForAsync(x => x.Text == "Downloading 50%");
        temp.Write("7zip.7zip.26.05", Hash, 2000);
        await seen.WaitForAsync(x => x.Text == "Downloading 99%");
        Assert.Equal(["Downloading 25%", "Downloading 50%", "Downloading 99%"], seen.Transfers);
        Assert.Equal("HEAD", server.Methods.First());
        Assert.Equal(new Uri("https://github.com/ip7z/7zip/releases/download/26.05/7z2605-x64.msi"), server.Addresses.First());

        watcher.Report(new("Successfully verified installer hash\r\n"));
        Assert.Equal("", seen.Transfers[^1]);
        temp.Write("7zip.7zip.26.05", Hash, 500);
        await Task.Delay(100);
        Assert.Equal(["Downloading 25%", "Downloading 50%", "Downloading 99%", ""], seen.Transfers);
        Assert.Equal(0, runner.Runs);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task AServerThatWillNotAnswerHeadIsAskedForOneByteInstead()
    {
        using var temp = new WinInetFixture();
        var runner = new PollingRunner();
        var seen = new Recorder();
        var server = new SizeServer(2000) { HeadStatus = HttpStatusCode.MethodNotAllowed };
        using var watcher = WinInetWatcher(seen, runner, temp, server);
        watcher.Report(new(Url));
        temp.Write("7zip.7zip.26.05", Hash, 1000);
        await seen.WaitForAsync(x => x.Text == "Downloading 50%");
        Assert.Equal(["HEAD", "GET"], server.Methods.Take(2));
        Assert.Equal("bytes=0-0", server.Ranges.Single());
        Assert.Equal(0, runner.Runs);
    }

    [Fact]
    public async Task AHeadAnswerWithoutALengthFallsBackToTheRangeAnswerToo()
    {
        using var temp = new WinInetFixture();
        var seen = new Recorder();
        var server = new SizeServer(4000) { HeadStatus = HttpStatusCode.OK, HeadLength = false };
        using var watcher = WinInetWatcher(seen, new PollingRunner(), temp, server);
        watcher.Report(new(Url));
        temp.Write("7zip.7zip.26.05", Hash, 1000);
        await seen.WaitForAsync(x => x.Text == "Downloading 25%");
    }

    [Fact]
    public async Task RedirectsAreFollowedButNeverOffHttps()
    {
        using var temp = new WinInetFixture();
        var seen = new Recorder();
        var followed = new SizeServer(1000) { RedirectFirst = "https://objects.example.com/file" };
        using (var watcher = WinInetWatcher(seen, new PollingRunner(), temp, followed))
        {
            watcher.Report(new(Url));
            temp.Write("7zip.7zip.26.05", Hash, 500);
            await seen.WaitForAsync(x => x.Text == "Downloading 50%");
            Assert.Equal("objects.example.com", followed.Addresses[1].Host);
        }

        var plain = new SizeServer(1000) { RedirectFirst = "http://objects.example.com/file" };
        var quiet = new Recorder();
        using var other = WinInetWatcher(quiet, new PollingRunner(), temp, plain);
        other.Report(new(Url));
        await Task.Delay(300);
        Assert.Empty(quiet.Transfers);
        Assert.All(plain.Addresses, x => Assert.Equal("github.com", x.Host));
    }

    [Fact]
    public async Task OnlyTheFileOfThisDownloadIsFollowedNotOldOnesOrOtherPackages()
    {
        using var temp = new WinInetFixture();
        var seen = new Recorder();
        var server = new SizeServer(1000);
        // A leftover from an earlier run, and the download of some other package at the same moment.
        var stale = temp.Write("7zip.7zip.25.01", Hash.Replace('0', 'a'), 900);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-3));
        temp.Write("Other.Package.1.0", Hash.Replace('0', 'b'), 800);
        using var watcher = WinInetWatcher(seen, new PollingRunner(), temp, server);
        watcher.Report(new(Url));
        temp.Write("7zip.7zip.26.05", Hash, 100);
        await seen.WaitForAsync(x => x.Text == "Downloading 10%");
        Assert.Equal(["Downloading 10%"], seen.Transfers);
    }

    [Fact]
    public async Task WithoutAPackageIdEveryFolderIsSearchedAndTheNewestFileWins()
    {
        using var temp = new WinInetFixture();
        var seen = new Recorder();
        using var watcher = WinInetWatcher(seen, new PollingRunner(), temp, new SizeServer(1000), packageId: null);
        watcher.Report(new(Url));
        temp.Write("Anything.At.All.1.2", Hash, 300);
        await seen.WaitForAsync(x => x.Text == "Downloading 30%");
    }

    [Fact]
    public async Task ThePercentageNeverGoesBackWhenTheFileShrinks()
    {
        using var temp = new WinInetFixture();
        var seen = new Recorder();
        using var watcher = WinInetWatcher(seen, new PollingRunner(), temp, new SizeServer(1000));
        watcher.Report(new(Url));
        temp.Write("7zip.7zip.26.05", Hash, 600);
        await seen.WaitForAsync(x => x.Text == "Downloading 60%");
        temp.Write("7zip.7zip.26.05", Hash, 100);
        await Task.Delay(150);
        Assert.Equal(["Downloading 60%"], seen.Transfers);
    }

    [Fact]
    public async Task ASizeThatCannotBeFoundOutMeansNoPercentageAndNoTrouble()
    {
        using var temp = new WinInetFixture();
        var seen = new Recorder();
        using var watcher = WinInetWatcher(seen, new PollingRunner(), temp, new SizeServer(1000) { Broken = true });
        watcher.Report(new(Url));
        temp.Write("7zip.7zip.26.05", Hash, 500);
        await Task.Delay(300);
        Assert.Empty(seen.Transfers);
        watcher.Report(new("Successfully verified installer hash\r\n"));
        Assert.Equal([""], seen.Transfers);
    }

    [Fact]
    public async Task DisposingStopsTheFileWatchAndTheRequest()
    {
        using var temp = new WinInetFixture();
        var seen = new Recorder();
        var server = new SizeServer(1000) { Hang = true };
        var watcher = WinInetWatcher(seen, new PollingRunner(), temp, server);
        watcher.Report(new(Url));
        await server.Asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        watcher.Dispose();
        await server.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        temp.Write("7zip.7zip.26.05", Hash, 500);
        await Task.Delay(100);
        Assert.Equal([""], seen.Transfers);
    }

    [Fact]
    public async Task WhenWingetUsesDeliveryOptimizationThePollerStillRuns()
    {
        using var temp = new WinInetFixture();
        var runner = new PollingRunner();
        var server = new SizeServer(1000);
        foreach (var mode in new Func<WingetDownloaderMode>?[] { () => WingetDownloaderMode.DeliveryOptimization, () => WingetDownloaderMode.Default, null })
        {
            var seen = new Recorder();
            using var watcher = WinInetWatcher(seen, runner, temp, server, mode: mode ?? (() => throw new InvalidOperationException("The setting cannot be read.")));
            var before = runner.Runs;
            watcher.Report(new(Url));
            var end = DateTime.UtcNow.AddSeconds(5);
            while (runner.Runs == before && DateTime.UtcNow < end) await Task.Delay(10);
            Assert.Equal(before + 1, runner.Runs);
        }
        Assert.Empty(server.Methods);
    }

    /// <summary>Answers the size questions: HEAD (or a one-byte range GET) says how big the file is.</summary>
    private sealed class SizeServer(long size) : HttpMessageHandler
    {
        public ConcurrentQueue<string> MethodQueue { get; } = new();
        public List<string> Methods => MethodQueue.ToList();
        public List<Uri> Addresses { get; } = [];
        public List<string> Ranges { get; } = [];
        public HttpStatusCode HeadStatus { get; init; } = HttpStatusCode.OK;
        public bool HeadLength { get; init; } = true;
        public string? RedirectFirst { get; init; }
        public bool Broken { get; init; }
        public bool Hang { get; init; }
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            MethodQueue.Enqueue(request.Method.Method);
            lock (Addresses) Addresses.Add(request.RequestUri!);
            Asked.TrySetResult();
            if (Hang)
            {
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            }
            if (Broken) throw new HttpRequestException("No network.");
            if (RedirectFirst is not null && request.RequestUri!.Host == "github.com")
                return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(RedirectFirst) } };
            if (request.Method == HttpMethod.Head)
            {
                if (HeadStatus != HttpStatusCode.OK) return new HttpResponseMessage(HeadStatus);
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                if (HeadLength) head.Content.Headers.ContentLength = size;
                return head;
            }
            Ranges.Add(request.Headers.Range!.ToString());
            var part = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([0]) };
            part.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 0, size);
            return part;
        }
    }

    private sealed class Recorder : IProgress<CommandOutput>
    {
        private readonly ConcurrentQueue<CommandOutput> items = new();
        public IReadOnlyList<CommandOutput> Items => items.ToArray();
        public IReadOnlyList<string> Transfers => items.Where(x => x.Kind == CommandOutputKind.Transfer).Select(x => x.Text).ToArray();
        public void Report(CommandOutput value) => items.Enqueue(value);
        public async Task WaitForAsync(Func<CommandOutput, bool> match)
        {
            var end = DateTime.UtcNow.AddSeconds(5);
            while (!items.Any(match)) { if (DateTime.UtcNow > end) throw new TimeoutException("The expected output never arrived."); await Task.Delay(10); }
        }
    }

    /// <summary>Stands in for the PowerShell poller: prints what the test tells it to until it is cancelled.</summary>
    private sealed class PollingRunner : ICommandRunner
    {
        private volatile IProgress<CommandOutput>? progress;
        private int runs;
        public int Runs => runs;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Print(string text) => progress?.Report(new(text));
        public async Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref runs);
            progress = command.Progress; Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { Stopped.TrySetResult(); throw; }
            return new(0, "", "");
        }
    }

    private sealed class ThrowingRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => throw new InvalidOperationException("PowerShell is not available.");
    }
}
