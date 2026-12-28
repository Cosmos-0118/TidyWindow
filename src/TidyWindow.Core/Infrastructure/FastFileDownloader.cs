using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>Why <see cref="FastFileDownloader"/> stopped without a file. Each caller words these in its own plain English.</summary>
public enum FastDownloadFailure
{
    None,
    /// <summary>An address, the first or a redirect's, is not HTTPS (<see cref="FastDownloadResult.Detail"/> is its scheme).</summary>
    NotHttps,
    TooManyRedirects,
    /// <summary>The caller's <see cref="FastFileDownloader.CheckUrl"/> refused an address (<see cref="FastDownloadResult.Detail"/> is why).</summary>
    Refused,
    /// <summary>The server answered with something other than the file (<see cref="FastDownloadResult.StatusCode"/>).</summary>
    HttpStatus,
    TooLarge,
    Empty
}

/// <summary>What a download came to. <see cref="Bytes"/> is the size of the finished file when <see cref="Succeeded"/>.</summary>
public sealed record FastDownloadResult(long Bytes, FastDownloadFailure Failure = FastDownloadFailure.None, int StatusCode = 0, string? Detail = null)
{
    public bool Succeeded => Failure == FastDownloadFailure.None;
}

/// <summary>
/// Downloads one file over HTTPS as fast as the server allows. A browser opens several connections to a big file, because many servers and CDNs cap what a single connection gets; this does the same.
/// A file of at least <see cref="MinSegmentBytes"/> from a server that answers byte-range requests is fetched in pieces over up to <see cref="MaxConnections"/> connections and written straight to its
/// place in a file of the final size; anything else (a small file, a server without ranges, an unknown length, a range that goes wrong part way) is fetched over one connection, as it always was.
/// Redirects are followed here, one at a time, so none can lead off HTTPS or past <see cref="CheckUrl"/>; the size is held to <see cref="MaxBytes"/> from the headers and from what actually arrives.
/// </summary>
public sealed class FastFileDownloader : IDisposable
{
    private const int BufferSize = 128 * 1024;
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMilliseconds(100);

    private readonly HttpClient client;
    private readonly bool ownsClient;

    /// <param name="client">The client to use, which is not disposed here. Its handler must not follow redirects itself.</param>
    /// <param name="handlerFactory">Makes the handler of a client this class owns. Replaceable in tests. Used when <paramref name="client"/> is null.</param>
    public FastFileDownloader(HttpClient? client = null, Func<HttpMessageHandler>? handlerFactory = null)
    {
        ownsClient = client is null;
        this.client = client ?? new HttpClient((handlerFactory ?? CreateHandler)(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>The handler downloads go through: many connections to one server allowed, redirects left to <see cref="FastFileDownloader"/>, and bytes left exactly as sent so a range means what it says.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        ConnectCallback = RacingConnect.ConnectAsync,
        AutomaticDecompression = DecompressionMethods.None,
        EnableMultipleHttp2Connections = true,
        MaxConnectionsPerServer = 16,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    /// <summary>The most bytes a file may have. Larger is refused from its headers, or as soon as that many have arrived.</summary>
    public long MaxBytes { get; init; } = long.MaxValue;
    /// <summary>The most connections used at once for one file.</summary>
    public int MaxConnections { get; init; } = 8;
    /// <summary>A file smaller than this is fetched over one connection: opening more would cost more than it saves.</summary>
    public long MinSegmentBytes { get; init; } = 4L * 1024 * 1024;
    public int MaxRedirects { get; init; } = 8;
    /// <summary>How long a connection may go without a byte arriving before the download is given up on with a <see cref="TimeoutException"/>. Null waits as long as the caller's token allows.</summary>
    public TimeSpan? StallTimeout { get; init; }
    /// <summary>True replaces a file already at the destination; false (the default) refuses to.</summary>
    public bool Overwrite { get; init; }
    /// <summary>Called with every address before it is requested; returns why it must not be, or null. HTTPS is always required as well.</summary>
    public Func<Uri, string?>? CheckUrl { get; init; }

    public void Dispose()
    {
        if (ownsClient) client.Dispose();
    }

    /// <summary>
    /// Downloads <paramref name="url"/> to <paramref name="destination"/>. Problems with the server's answer come back as a result; a cancelled token, a stall, a failed connection or a full disk throw, as they would for any download.
    /// Whatever has been written is deleted unless the download finished.
    /// </summary>
    public async Task<FastDownloadResult> DownloadAsync(Uri url, string destination, IProgress<(long BytesDownloaded, long? TotalBytes)>? progress, CancellationToken token)
    {
        var job = new Job(destination, progress, Overwrite ? FileMode.Create : FileMode.CreateNew);
        try
        {
            var (first, resolved, failure) = await SendAsync(url, null, token).ConfigureAwait(false);
            if (failure is not null) return failure;
            HttpResponseMessage? response = first;
            try
            {
                if (!response!.IsSuccessStatusCode) return new(0, FastDownloadFailure.HttpStatus, (int)response.StatusCode);
                var length = response.Content.Headers.ContentLength;
                if (length > MaxBytes) return new(0, FastDownloadFailure.TooLarge);
                if (length is { } known && known >= MinSegmentBytes && MaxConnections >= 2 && CanSegment(response))
                {
                    // The first answer was only the probe: its body is dropped unread, and the pieces come from the address it resolved to.
                    response.Dispose(); response = null;
                    var done = await TrySegmentedAsync(resolved, known, job, token).ConfigureAwait(false);
                    if (done is not null) return job.Finish(done);
                    job.Reset();
                    (response, _, failure) = await SendAsync(resolved, null, token).ConfigureAwait(false);
                    if (failure is not null) return failure;
                    if (!response!.IsSuccessStatusCode) return new(0, FastDownloadFailure.HttpStatus, (int)response.StatusCode);
                }
                return job.Finish(await StreamAsync(response!, job, token).ConfigureAwait(false));
            }
            finally { response?.Dispose(); }
        }
        catch
        {
            job.Delete();
            throw;
        }
    }

    private static bool CanSegment(HttpResponseMessage response) =>
        response.Content.Headers.ContentEncoding.Count == 0 && !response.Headers.AcceptRanges.Contains("none", StringComparer.OrdinalIgnoreCase);

    // ---- Requests ----

    /// <summary>A GET (of a byte range, when <paramref name="range"/> is given) whose redirects are followed here. The caller disposes the response; the address it finally came from is returned too.</summary>
    private async Task<(HttpResponseMessage? Response, Uri Final, FastDownloadResult? Failure)> SendAsync(Uri start, (long From, long To)? range, CancellationToken token)
    {
        var current = start;
        for (var hop = 0; ; hop++)
        {
            if (CheckUrl?.Invoke(current) is { } refusal) return (null, current, new(0, FastDownloadFailure.Refused, Detail: refusal));
            if (current.Scheme != Uri.UriSchemeHttps) return (null, current, new(0, FastDownloadFailure.NotHttps, Detail: current.Scheme));
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (client.DefaultRequestHeaders.UserAgent.Count == 0) request.Headers.UserAgent.ParseAdd("TidyWindow");
            if (range is { } r)
            {
                request.Headers.Range = new RangeHeaderValue(r.From, r.To);
                request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            }
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                if (hop >= MaxRedirects) return (null, current, new(0, FastDownloadFailure.TooManyRedirects));
                current = next;
                continue;
            }
            return (response, current, null);
        }
    }

    // ---- One connection ----

    private async Task<FastDownloadResult> StreamAsync(HttpResponseMessage response, Job job, CancellationToken token)
    {
        var total = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var target = job.Create();
        var buffer = new byte[BufferSize];
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        long received = 0;
        while (true)
        {
            int read;
            try
            {
                if (StallTimeout is { } limit) stall.CancelAfter(limit);
                read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw Stalled(); }
            if (read == 0) break;
            received += read;
            if (received > MaxBytes) return new(0, FastDownloadFailure.TooLarge);
            await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            job.Add(read, total);
        }
        return received == 0 ? new(0, FastDownloadFailure.Empty) : new(received);
    }

    // ---- Many connections ----

    /// <summary>The whole file fetched in pieces, or null when that did not work (the caller then starts over on one connection). The caller's token and a stall still throw.</summary>
    private async Task<FastDownloadResult?> TrySegmentedAsync(Uri resolved, long total, Job job, CancellationToken token)
    {
        var connections = Math.Clamp((int)(total / MinSegmentBytes), 2, Math.Max(2, MaxConnections));
        var chunk = Math.Clamp(total / (connections * 4L), 1024L * 1024, 16L * 1024 * 1024);
        var chunks = (int)((total + chunk - 1) / chunk);
        var next = -1;
        Exception? first = null;
        using var group = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            using var file = job.CreateHandle(total);
            async Task WorkerAsync()
            {
                var buffer = new byte[BufferSize];
                try
                {
                    while (!group.IsCancellationRequested)
                    {
                        var index = Interlocked.Increment(ref next);
                        if (index >= chunks) return;
                        var from = index * chunk;
                        var to = Math.Min(total, from + chunk) - 1;
                        // A piece that fails is asked for once more before the whole attempt is given up on.
                        for (var attempt = 0; ; attempt++)
                        {
                            var counted = 0L;
                            try { await FetchAsync(resolved, file, total, from, to, buffer, job, n => counted += n, group.Token).ConfigureAwait(false); break; }
                            catch (Exception ex) when (attempt == 0 && IsRetryable(ex) && !group.IsCancellationRequested) { job.Add(-counted, total); }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (ex is not OperationCanceledException) Interlocked.CompareExchange(ref first, ex, null);
                    group.Cancel();
                    throw;
                }
            }

            try { await Task.WhenAll(Enumerable.Range(0, connections).Select(_ => Task.Run(WorkerAsync, CancellationToken.None))).ConfigureAwait(false); }
            catch when (!token.IsCancellationRequested && first is not null) { throw first; }
            if (job.Bytes != total) throw new IOException("The pieces of the download did not add up to the whole file.");
            return new(total);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or RangeRefusedException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool IsRetryable(Exception ex) => ex is HttpRequestException or IOException or RangeRefusedException;

    private async Task FetchAsync(Uri resolved, SafeFileHandle file, long total, long from, long to, byte[] buffer, Job job, Action<long> counted, CancellationToken token)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            if (StallTimeout is { } limit) stall.CancelAfter(limit);
            var (response, _, failure) = await SendAsync(resolved, (from, to), stall.Token).ConfigureAwait(false);
            if (failure is not null) throw new RangeRefusedException("The server did not give the range it was asked for.");
            using (response)
            {
                // Only a 206 for exactly this range, of a file of exactly the size already known, is the piece asked for; a 200 means the server ignored the range.
                var range = response!.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range is null || range.From != from || range.To != to || (range.Length is { } length && length != total)
                    || response.Content.Headers.ContentEncoding.Count > 0)
                    throw new RangeRefusedException("The server did not give the range it was asked for.");
                await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                var position = from;
                while (position <= to)
                {
                    if (StallTimeout is { } every) stall.CancelAfter(every);
                    var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, to - position + 1)), stall.Token).ConfigureAwait(false);
                    if (read == 0) throw new IOException("The connection ended before the whole piece arrived.");
                    await RandomAccess.WriteAsync(file, buffer.AsMemory(0, read), position, token).ConfigureAwait(false);
                    position += read;
                    counted(read);
                    job.Add(read, total);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && stall.IsCancellationRequested) { throw Stalled(); }
    }

    private static TimeoutException Stalled() => new("The download stopped arriving. Check your connection and try again.");

    private sealed class RangeRefusedException(string message) : Exception(message);

    /// <summary>The file being made and the running count of what has arrived, shared by every connection.</summary>
    private sealed class Job(string destination, IProgress<(long BytesDownloaded, long? TotalBytes)>? progress, FileMode mode)
    {
        private readonly object gate = new();
        private long bytes;
        private long lastReport;
        private long? expected;
        private long lastDone = -1;
        private bool created;

        public long Bytes => Interlocked.Read(ref bytes);

        public FileStream Create()
        {
            var stream = new FileStream(destination, mode, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
            created = true;
            return stream;
        }

        /// <summary>The file at its final size from the start, so pieces can be written wherever they land.</summary>
        public SafeFileHandle CreateHandle(long total)
        {
            var handle = File.OpenHandle(destination, mode, FileAccess.Write, FileShare.None, FileOptions.Asynchronous, preallocationSize: total);
            created = true;
            return handle;
        }

        /// <summary>Starts the count again, for a fresh attempt after a failed one.</summary>
        public void Reset()
        {
            Interlocked.Exchange(ref bytes, 0);
            Interlocked.Exchange(ref lastDone, -1);
            Delete();
        }

        public FastDownloadResult Finish(FastDownloadResult result)
        {
            if (!result.Succeeded) { Delete(); return result; }
            if (Interlocked.Read(ref lastDone) != result.Bytes) Report(result.Bytes, force: true);
            return result;
        }

        public void Add(long count, long? total)
        {
            Interlocked.Add(ref bytes, count);
            expected = total;
            Report(Bytes, force: false);
        }

        private void Report(long done, bool force)
        {
            if (progress is null) return;
            var now = Stopwatch.GetTimestamp();
            lock (gate)
            {
                if (!force && Stopwatch.GetElapsedTime(lastReport, now) < ReportEvery) return;
                lastReport = now;
                var shown = force ? done : Bytes;
                Interlocked.Exchange(ref lastDone, shown);
                try { progress.Report((shown, expected)); }
                catch { /* A display failure must not stop the download. */ }
            }
        }

        public void Delete()
        {
            if (!created) return;
            created = false;
            try { File.Delete(destination); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A leftover in a temporary folder harms nothing. */ }
        }
    }
}

/// <summary>
/// Turns a download's byte counts into the queue's <see cref="CommandOutputKind.Transfer"/> line ("Downloading 42%"), sent only when the number changes. <see cref="Clear"/> takes the line away again, as the queue
/// does for a WinGet download when the next step starts.
/// </summary>
internal sealed class TransferReporter(IProgress<CommandOutput>? output) : IProgress<(long BytesDownloaded, long? TotalBytes)>
{
    private int percent = -1;

    public void Report((long BytesDownloaded, long? TotalBytes) value)
    {
        if (output is null || value.TotalBytes is not > 0) return;
        var next = (int)Math.Clamp(value.BytesDownloaded * 100 / value.TotalBytes.Value, 0, 99);
        if (next == percent) return;
        percent = next;
        Send($"Downloading {next}%");
    }

    public void Clear()
    {
        if (percent < 0) return;
        percent = -1;
        Send("");
    }

    private void Send(string text)
    {
        try { output?.Report(new(text, CommandOutputKind.Transfer)); }
        catch { /* A display failure must not stop the download. */ }
    }
}
