using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class FastFileDownloaderTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private static readonly Uri Address = new("https://cdn.example.com/files/setup.exe");

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-fast-" + Guid.NewGuid().ToString("N"));
    private string Target => Path.Combine(folder, "setup.exe");

    public FastFileDownloaderTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private static byte[] Body(int length)
    {
        var bytes = new byte[length];
        new Random(42).NextBytes(bytes);
        return bytes;
    }

    private static FastFileDownloader Downloader(HttpMessageHandler handler, long maxBytes = long.MaxValue, TimeSpan? stall = null, bool overwrite = false, Func<Uri, string?>? check = null) =>
        new(handlerFactory: () => handler) { MaxBytes = maxBytes, StallTimeout = stall, Overwrite = overwrite, CheckUrl = check };

    [Fact]
    public async Task ABigFileComesInPiecesOverSeveralConnectionsAndIsAssembledExactly()
    {
        var body = Body(9 * MiB + 12345);
        var server = new RangeServer(body) { Delay = TimeSpan.FromMilliseconds(30) };
        using var downloader = Downloader(server);
        var result = await downloader.DownloadAsync(Address, Target, null, CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(body.Length, result.Bytes);
        Assert.Equal(SHA256.HashData(body), SHA256.HashData(File.ReadAllBytes(Target)));
        Assert.True(server.Ranges.Count >= 2, "The file was not asked for in pieces.");
        Assert.True(server.MaxConcurrent >= 2, "The pieces were not fetched at the same time.");
        Assert.True(server.MaxConcurrent <= 8);
        // Every byte was asked for exactly once.
        Assert.Equal(body.Length, server.Ranges.Where(x => x.Contains('-')).Sum(x => { var p = x.Split('-'); return long.Parse(p[1]) - long.Parse(p[0]) + 1; }));
    }

    [Fact]
    public async Task AFileSmallerThanFourMegabytesIsOneRequestWithNoRange()
    {
        var body = Body(3 * MiB);
        var server = new RangeServer(body);
        using var downloader = Downloader(server);
        Assert.True((await downloader.DownloadAsync(Address, Target, null, CancellationToken.None)).Succeeded);
        Assert.Equal(body, File.ReadAllBytes(Target));
        Assert.Equal(1, server.Requests);
        Assert.Empty(server.Ranges);
    }

    [Fact]
    public async Task AServerThatSaysItHasNoRangesGetsOneConnection()
    {
        var body = Body(6 * MiB);
        var server = new RangeServer(body) { AcceptRanges = "none" };
        using var downloader = Downloader(server);
        Assert.True((await downloader.DownloadAsync(Address, Target, null, CancellationToken.None)).Succeeded);
        Assert.Equal(body, File.ReadAllBytes(Target));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task AServerThatIgnoresTheRangeFallsBackToOneConnectionAndNothingIsLeftHalfDone()
    {
        var body = Body(6 * MiB);
        var server = new RangeServer(body) { IgnoreRange = true };
        using var downloader = Downloader(server);
        var result = await downloader.DownloadAsync(Address, Target, null, CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(body, File.ReadAllBytes(Target));
        Assert.True(server.Ranges.Count >= 1);
    }

    [Fact]
    public async Task APieceThatFailsOnceIsAskedForAgain()
    {
        var body = Body(8 * MiB);
        var server = new RangeServer(body) { FailRangeNumber = 3 };
        using var downloader = Downloader(server);
        Assert.True((await downloader.DownloadAsync(Address, Target, null, CancellationToken.None)).Succeeded);
        Assert.Equal(body, File.ReadAllBytes(Target));
        Assert.Equal(1, server.FailuresServed);
    }

    [Fact]
    public async Task RangesThatKeepFailingFallBackToOneConnectionAndTheWholeFileStillArrives()
    {
        var body = Body(8 * MiB);
        var server = new RangeServer(body) { FailAllRanges = true };
        using var downloader = Downloader(server);
        Assert.True((await downloader.DownloadAsync(Address, Target, null, CancellationToken.None)).Succeeded);
        Assert.Equal(body, File.ReadAllBytes(Target));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task APieceOfTheWrongSizeOrPlaceIsNotAcceptedAsTheFile()
    {
        var body = Body(8 * MiB);
        var server = new RangeServer(body) { WrongPlace = true };
        using var downloader = Downloader(server);
        Assert.True((await downloader.DownloadAsync(Address, Target, null, CancellationToken.None)).Succeeded);
        Assert.Equal(body, File.ReadAllBytes(Target));
    }

    [Fact]
    public async Task ARedirectOffHttpsIsStoppedAndNamesTheScheme()
    {
        var server = new RangeServer([1, 2, 3]) { RedirectTo = "http://cdn.example.com/plain.exe" };
        using var downloader = Downloader(server);
        var result = await downloader.DownloadAsync(Address, Target, null, CancellationToken.None);
        Assert.Equal(FastDownloadFailure.NotHttps, result.Failure);
        Assert.Equal("http", result.Detail);
        Assert.False(File.Exists(Target));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task AnAddressThatIsNotHttpsToBeginWithIsNeverRequested()
    {
        var server = new RangeServer([1]);
        using var downloader = Downloader(server);
        var result = await downloader.DownloadAsync(new Uri("http://cdn.example.com/a.exe"), Target, null, CancellationToken.None);
        Assert.Equal(FastDownloadFailure.NotHttps, result.Failure);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task EveryHopIsHeldToTheCallersOwnRuleAndTooManyRedirectsStop()
    {
        var loop = new RangeServer([1]) { RedirectTo = "https://cdn.example.com/again.exe" };
        using (var downloader = Downloader(loop))
            Assert.Equal(FastDownloadFailure.TooManyRedirects, (await downloader.DownloadAsync(Address, Target, null, CancellationToken.None)).Failure);
        Assert.Equal(9, loop.Requests);

        var other = new RangeServer([1]) { RedirectTo = "https://evil.example.net/x.exe" };
        using var guarded = Downloader(other, check: uri => uri.Host.EndsWith("example.com", StringComparison.Ordinal) ? null : "That host is not allowed.");
        var refused = await guarded.DownloadAsync(Address, Target, null, CancellationToken.None);
        Assert.Equal(FastDownloadFailure.Refused, refused.Failure);
        Assert.Equal("That host is not allowed.", refused.Detail);
        Assert.Equal(1, other.Requests);
    }

    [Fact]
    public async Task AnAnswerThatIsNotTheFileIsReportedWithItsStatus()
    {
        var server = new RangeServer([1]) { Status = HttpStatusCode.NotFound };
        using var downloader = Downloader(server);
        var result = await downloader.DownloadAsync(Address, Target, null, CancellationToken.None);
        Assert.Equal(FastDownloadFailure.HttpStatus, result.Failure);
        Assert.Equal(404, result.StatusCode);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task AFileLargerThanTheCapIsRefusedFromItsHeadersBeforeAnythingIsWritten()
    {
        var server = new RangeServer(Body(6 * MiB));
        using var downloader = Downloader(server, maxBytes: 5 * MiB);
        var result = await downloader.DownloadAsync(Address, Target, null, CancellationToken.None);
        Assert.Equal(FastDownloadFailure.TooLarge, result.Failure);
        Assert.False(File.Exists(Target));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task AFileOfUnknownLengthIsStillHeldToTheCapAsItArrives()
    {
        var server = new RangeServer(Body(2 * MiB)) { UnknownLength = true };
        using var downloader = Downloader(server, maxBytes: MiB);
        var result = await downloader.DownloadAsync(Address, Target, null, CancellationToken.None);
        Assert.Equal(FastDownloadFailure.TooLarge, result.Failure);
        Assert.False(File.Exists(Target));

        using var fits = Downloader(new RangeServer(Body(2 * MiB)) { UnknownLength = true });
        Assert.True((await fits.DownloadAsync(Address, Target, null, CancellationToken.None)).Succeeded);
        Assert.Equal(2 * MiB, new FileInfo(Target).Length);
    }

    [Fact]
    public async Task AnEmptyFileIsAFailureAndLeavesNothing()
    {
        using var downloader = Downloader(new RangeServer([]));
        var result = await downloader.DownloadAsync(Address, Target, null, CancellationToken.None);
        Assert.Equal(FastDownloadFailure.Empty, result.Failure);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task ProgressNeverGoesBackwardsAndEndsAtTheWholeFile()
    {
        var body = Body(9 * MiB);
        var seen = new ConcurrentQueue<(long Done, long? Total)>();
        using var downloader = Downloader(new RangeServer(body) { Delay = TimeSpan.FromMilliseconds(20) });
        Assert.True((await downloader.DownloadAsync(Address, Target, new Collect(seen), CancellationToken.None)).Succeeded);
        var all = seen.ToArray();
        Assert.NotEmpty(all);
        Assert.All(all, x => Assert.Equal((long?)body.Length, x.Total));
        Assert.Equal(all.OrderBy(x => x.Done), all);
        Assert.Equal(body.Length, all[^1].Done);
        // Throttled: far fewer reports than the 70-odd reads it takes to receive 9 MB in 128 KB pieces.
        Assert.True(all.Length < 40, $"{all.Length} reports");
    }

    [Fact]
    public async Task CancellingStopsTheDownloadAndDeletesWhatWasWritten()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new RangeServer(Body(9 * MiB)) { Delay = TimeSpan.FromSeconds(30), OnRequest = () => started.TrySetResult() };
        using var downloader = Downloader(server);
        using var cancel = new CancellationTokenSource();
        var running = downloader.DownloadAsync(Address, Target, null, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task AConnectionThatStopsDeliveringIsGivenUpOn()
    {
        var server = new RangeServer(Body(100)) { StallAfterFirstRead = true };
        using var downloader = Downloader(server, stall: TimeSpan.FromMilliseconds(300));
        var error = await Assert.ThrowsAsync<TimeoutException>(() => downloader.DownloadAsync(Address, Target, null, CancellationToken.None));
        Assert.Contains("stopped arriving", error.Message);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task AFileAlreadyThereIsNotReplacedUnlessAskedAndIsNeverDeletedByAFailure()
    {
        File.WriteAllText(Target, "mine");
        var body = Body(1000);
        using (var downloader = Downloader(new RangeServer(body)))
            await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync(Address, Target, null, CancellationToken.None));
        Assert.Equal("mine", File.ReadAllText(Target));
        using var replacing = Downloader(new RangeServer(body), overwrite: true);
        Assert.True((await replacing.DownloadAsync(Address, Target, null, CancellationToken.None)).Succeeded);
        Assert.Equal(body, File.ReadAllBytes(Target));
    }

    [Fact]
    public void TheTransferLineIsSentOnlyWhenThePercentageChangesAndCanBeCleared()
    {
        var output = new List<CommandOutput>();
        var reporter = new TransferReporter(new Sink(output));
        reporter.Report((0, 1000)); reporter.Report((1, 1000)); reporter.Report((500, 1000)); reporter.Report((1000, 1000)); reporter.Report((5, null));
        reporter.Clear(); reporter.Clear();
        Assert.Equal(["Downloading 0%", "Downloading 50%", "Downloading 99%", ""], output.Select(x => x.Text));
        Assert.All(output, x => Assert.Equal(CommandOutputKind.Transfer, x.Kind));
    }

    private sealed class Sink(List<CommandOutput> items) : IProgress<CommandOutput>
    {
        public void Report(CommandOutput value) => items.Add(value);
    }

    private sealed class Collect(ConcurrentQueue<(long, long?)> items) : IProgress<(long BytesDownloaded, long? TotalBytes)>
    {
        public void Report((long BytesDownloaded, long? TotalBytes) value) => items.Enqueue(value);
    }

    /// <summary>A web server in memory that can be told how to misbehave.</summary>
    private sealed class RangeServer(byte[] body) : HttpMessageHandler
    {
        private int concurrent, maxConcurrent, requests, rangeCount, failures;
        public ConcurrentQueue<string> RangeQueue { get; } = new();
        public IReadOnlyCollection<string> Ranges => RangeQueue;
        public int Requests => Volatile.Read(ref requests);
        public int MaxConcurrent => Volatile.Read(ref maxConcurrent);
        public int FailuresServed => Volatile.Read(ref failures);
        public string? AcceptRanges { get; init; } = "bytes";
        public bool IgnoreRange { get; init; }
        public bool FailAllRanges { get; init; }
        public int FailRangeNumber { get; init; }
        public bool WrongPlace { get; init; }
        public bool UnknownLength { get; init; }
        public bool StallAfterFirstRead { get; init; }
        public string? RedirectTo { get; init; }
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public TimeSpan Delay { get; init; }
        public Action? OnRequest { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref requests);
            OnRequest?.Invoke();
            var now = Interlocked.Increment(ref concurrent);
            try
            {
                int seen, max;
                do { seen = Volatile.Read(ref maxConcurrent); max = Math.Max(seen, now); } while (Interlocked.CompareExchange(ref maxConcurrent, max, seen) != seen);
                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, token).ConfigureAwait(false);
                if (RedirectTo is not null)
                    return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(RedirectTo) } };
                if (Status != HttpStatusCode.OK) return new HttpResponseMessage(Status);
                if (request.Headers.Range?.Ranges.FirstOrDefault() is { From: { } from, To: { } to } && !IgnoreRange)
                {
                    RangeQueue.Enqueue($"{from}-{to}");
                    var number = Interlocked.Increment(ref rangeCount);
                    if (FailAllRanges || number == FailRangeNumber)
                    {
                        Interlocked.Increment(ref failures);
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }
                    if (AcceptRanges == "none") return Full();
                    var last = Math.Min(to, body.Length - 1);
                    var slice = new ByteArrayContent(body, (int)from, (int)(last - from + 1));
                    slice.Headers.ContentRange = new ContentRangeHeaderValue(WrongPlace ? from + 1 : from, WrongPlace ? last + 1 : last, body.Length);
                    return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = slice };
                }
                if (IgnoreRange && request.Headers.Range is not null) RangeQueue.Enqueue("ignored");
                return Full();
            }
            finally { Interlocked.Decrement(ref concurrent); }
        }

        private HttpResponseMessage Full()
        {
            HttpContent content = StallAfterFirstRead ? new StallingContent() : UnknownLength ? new UnknownLengthContent(body) : new ByteArrayContent(body);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            if (!UnknownLength && !StallAfterFirstRead) content.Headers.ContentLength = body.Length;
            if (StallAfterFirstRead) content.Headers.ContentLength = 100;
            if (AcceptRanges is not null) response.Headers.AcceptRanges.Add(AcceptRanges);
            return response;
        }
    }

    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(body, 0, body.Length);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class StallingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long length) { length = 100; return true; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StallStream());

        private sealed class StallStream : Stream
        {
            private int reads;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref reads) == 1) { buffer.Span[0] = 1; return 1; }
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }
    }
}
