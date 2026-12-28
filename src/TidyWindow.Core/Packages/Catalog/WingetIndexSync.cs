using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace TidyWindow.Next.Core;

/// <summary>
/// Keeps a copy of WinGet's community package index fresh without running WinGet. WinGet refreshes its own index only when one of its commands runs, and the Installed page no longer runs
/// <c>winget upgrade</c>, so a release made today could otherwise stay unseen until the next install. The index is published as <c>source2.msix</c> on WinGet's CDN (a ZIP of about four megabytes holding
/// <c>Public/index.db</c>); one small <c>HEAD</c> request, at most once an hour and answered by the ETag, says whether it changed. A newer one is downloaded under a strict size cap, checked to be a
/// readable version 2 index, and swapped in atomically; <see cref="WingetCatalogIndex.Fresher"/> then prefers whichever copy was written last. Nothing here ever throws or blocks a page.
/// </summary>
//// <param name="cacheFolder">Where this copy and its small state file live.</param>
/// <param name="wingetsOwnIndex">Where WinGet's own copy of the index is, for comparing dates. Null compares with the copy kept here only.</param>
public sealed class WingetIndexSync(string cacheFolder, Func<string?>? wingetsOwnIndex = null, HttpMessageHandler? handler = null, TimeProvider? clock = null) : IDisposable
{
    /// <summary>WinGet's own address for the community index.</summary>
    public static readonly Uri Source = new("https://cdn.winget.microsoft.com/cache/source2.msix");
    private const string EntryName = "Public/index.db";
    private sealed record SyncState(DateTimeOffset CheckedAt, string? ETag);

    private readonly HttpClient http = new(handler ?? new SocketsHttpHandler { ConnectCallback = RacingConnect.ConnectAsync, AutomaticDecompression = DecompressionMethods.None, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>How long after a look the CDN is not asked again (unless a refresh is forced).</summary>
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromHours(1);
    /// <summary>The largest download accepted. The real file is about four megabytes.</summary>
    public long MaxDownloadBytes { get; init; } = 25L * 1024 * 1024;
    /// <summary>The largest index accepted once unpacked. The real one is about ten megabytes.</summary>
    public long MaxIndexBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>This program's copy of the index. It may not exist.</summary>
    public string IndexPath => Path.Combine(cacheFolder, "winget-index.db");
    private string StatePath => Path.Combine(cacheFolder, "winget-index.state.json");

    //// <summary>Asks the CDN whether its index is newer than both WinGet's own and the copy kept here, and fetches it if so. Returns true when the copy here was replaced.</summary>
    /// <param name="forceNetwork">Asks even inside the cooldown (the page's Refresh button).</param>
    public async Task<bool> CheckAsync(bool forceNetwork, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token).ConfigureAwait(false)) return false;
        try
        {
            var state = DiskCache.Load<SyncState>(StatePath);
            var now = time.GetUtcNow();
            if (!forceNetwork && state is not null && now - state.CheckedAt < Cooldown) return false;
            using var head = new HttpRequestMessage(HttpMethod.Head, Source);
            if (state?.ETag is { Length: > 0 } tag && File.Exists(IndexPath)) head.Headers.TryAddWithoutValidation("If-None-Match", tag);
            using var answer = await http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (answer.StatusCode == HttpStatusCode.NotModified) { Remember(now, state?.ETag); return false; }
            if (!answer.IsSuccessStatusCode) return false;
            var etag = answer.Headers.ETag?.ToString();
            // Unchanged since the last look, whatever the server did with the condition.
            if (etag is not null && etag == state?.ETag && File.Exists(IndexPath)) { Remember(now, etag); return false; }
            if (answer.Content.Headers.ContentLength is { } size && size > MaxDownloadBytes) return false;
            // The first look has no ETag to compare: the CDN's date against the index already on this PC says whether it is worth the download.
            var ours = WingetCatalogIndex.Fresher(wingetsOwnIndex?.Invoke(), File.Exists(IndexPath) ? IndexPath : null);
            if (ours is not null && answer.Content.Headers.LastModified is { } published)
            {
                using var best = WingetCatalogIndex.Open(ours);
                if (best.IsAvailable && best.Stamp >= published.ToUnixTimeSeconds()) { Remember(now, etag); return false; }
            }
            var replaced = await DownloadAsync(token).ConfigureAwait(false);
            if (replaced) Remember(now, etag);
            return replaced;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or OperationCanceledException && !token.IsCancellationRequested)
        { return false; }
        finally { gate.Release(); }
    }

    private void Remember(DateTimeOffset at, string? etag) => DiskCache.Save(StatePath, new SyncState(at, etag));

    private async Task<bool> DownloadAsync(CancellationToken token)
    {
        Directory.CreateDirectory(cacheFolder);
        var archive = Path.Combine(cacheFolder, "source2." + Guid.NewGuid().ToString("N") + ".tmp");
        var unpacked = Path.Combine(cacheFolder, "winget-index." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var response = await http.GetAsync(Source, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxDownloadBytes) return false;
                await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes) return false;
                    await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
            }
            using (var zip = ZipFile.OpenRead(archive))
            {
                // Exactly this entry, by name: nothing else in the archive is read, and no entry's own path is ever used as a path.
                var entry = zip.Entries.FirstOrDefault(x => string.Equals(x.FullName, EntryName, StringComparison.OrdinalIgnoreCase));
                if (entry is null || entry.Length is 0 || entry.Length > MaxIndexBytes) return false;
                await using var from = entry.Open();
                await using var to = new FileStream(unpacked, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                // The declared size is not trusted: the bytes actually produced are counted.
                while ((read = await from.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxIndexBytes) return false;
                    await to.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
            }
            using (var check = WingetCatalogIndex.Open(unpacked))
                if (!check.IsAvailable) return false;
            File.Move(unpacked, IndexPath, overwrite: true);
            return true;
        }
        finally
        {
            foreach (var leftover in new[] { archive, unpacked })
                try { File.Delete(leftover); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose() { http.Dispose(); gate.Dispose(); }
}
