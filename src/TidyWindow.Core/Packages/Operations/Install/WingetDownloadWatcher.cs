using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// WinGet draws no progress bar when its output is piped: it prints "Downloading https://…" and then nothing until the hash check. While that line is the newest one this reports how far the download
/// has got and passes it on as <see cref="CommandOutputKind.Transfer"/>; everything WinGet prints is forwarded untouched. How the progress is read depends on how WinGet downloads:
/// with its default, Windows' Delivery Optimization service, that service's own count is polled (one PowerShell process for the whole download); with WinINet (see <see cref="WingetDownloaderSettings"/>)
/// Delivery Optimization has nothing to report, so the size is asked of the server once and the growth of the file WinGet is writing under its temporary folder is followed instead, with no PowerShell at all.
/// </summary>
/// <param name="packageId">The package being installed. WinGet downloads into a folder named after it, which narrows the search for the file. Null searches every folder.</param>
/// <param name="tempRoot">The folder WinGet downloads under. Replaceable in tests.</param>
/// <param name="httpHandler">Makes the one request that asks the server for the file's size. Replaceable in tests.</param>
/// <param name="downloaderMode">How WinGet is set to download right now. Null means Delivery Optimization.</param>
/// <param name="pollInterval">How often the file's size is read in WinINet mode.</param>
public sealed partial class WingetDownloadWatcher(IProgress<CommandOutput> inner, ICommandRunner runner, string powerShell = "powershell.exe", string? packageId = null, string? tempRoot = null,
    HttpMessageHandler? httpHandler = null, Func<WingetDownloaderMode>? downloaderMode = null, TimeSpan? pollInterval = null) : IProgress<CommandOutput>, IDisposable
{
    private static readonly TimeSpan MaxWatch = TimeSpan.FromMinutes(45);
    private readonly object gate = new();
    private CancellationTokenSource? watching;
    private int percent = -1;
    private bool disposed;

    [GeneratedRegex(@"^\s*Downloading\s+(https?://\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex DownloadLine();
    [GeneratedRegex(@"^[0-9a-f]{64}$", RegexOptions.IgnoreCase)]
    private static partial Regex HashName();
    [GeneratedRegex(@"^(\d+)/(\d+)$")]
    private static partial Regex Count();

    public void Report(CommandOutput value)
    {
        inner.Report(value);
        if (value.Kind is not (CommandOutputKind.Output or CommandOutputKind.Error)) return;
        var lines = PackageOutputParser.Clean(value.Text).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Any line after the download line means WinGet has moved on, so the download is over.
        var started = Array.FindLastIndex(lines, line => DownloadLine().IsMatch(line));
        if (started >= 0 && started == lines.Length - 1) Start(DownloadLine().Match(lines[started]).Groups[1].Value);
        else if (lines.Length > 0) Stop();
    }

    private void Start(string url)
    {
        CancellationTokenSource source;
        lock (gate)
        {
            if (disposed || watching is not null) return;
            source = watching = new();
        }
        _ = Task.Run(() => WinInetActive() ? WatchFilesAsync(url, source.Token) : WatchAsync(source.Token));
    }

    private void Stop()
    {
        CancellationTokenSource? source;
        lock (gate) { source = watching; watching = null; percent = -1; }
        if (source is null) return;
        try { source.Cancel(); source.Dispose(); } catch (ObjectDisposedException) { }
        Send("");
    }

    public void Dispose()
    {
        lock (gate) disposed = true;
        Stop();
    }

    private async Task WatchAsync(CancellationToken token)
    {
        // One PowerShell process polls for the whole download, instead of starting one every half second. It ends if this app does.
        var script = "$ErrorActionPreference='SilentlyContinue'; $end=(Get-Date).AddMinutes(" + (int)MaxWatch.TotalMinutes + "); " +
            $"while((Get-Date) -lt $end -and (Get-Process -Id {Environment.ProcessId})) {{ " +
            "$j = Get-DeliveryOptimizationStatus | Where-Object { $_.Status -eq 'Downloading' -and $_.Priority -eq 'Foreground' } | Select-Object -First 1; " +
            "if ($j -and $j.FileSize -gt 0) { \"$($j.TotalBytesDownloaded)/$($j.FileSize)\" }; Start-Sleep -Milliseconds 500 }";
        var spec = new CommandSpec(powerShell, ["-NoProfile", "-NonInteractive", "-Command", script], MaxWatch + TimeSpan.FromMinutes(1))
        { Progress = new Lines(line => { if (!token.IsCancellationRequested) Update(line); }) };
        try { await runner.RunAsync(spec, token).ConfigureAwait(false); }
        // Without the service's numbers the queue keeps saying "Running"; a missing percentage must never disturb the install.
        catch { }
    }

    private void Update(string line)
    {
        var match = Count().Match(line.Trim());
        if (!match.Success || !long.TryParse(match.Groups[1].Value, out var done) || !long.TryParse(match.Groups[2].Value, out var total)) return;
        Update(done, total, mayGoBack: true);
    }

    private void Update(long done, long total, bool mayGoBack)
    {
        if (total <= 0) return;
        var value = (int)Math.Clamp(done * 100 / total, 0, 99);
        lock (gate)
        {
            if (watching is null || value == percent || (!mayGoBack && value < percent)) return;
            percent = value;
        }
        Send($"Downloading {value}%");
    }

    // ---- WinINet: the size from the server, the progress from the file ----

    private bool WinInetActive()
    {
        try { return downloaderMode?.Invoke() == WingetDownloaderMode.WinInet; }
        catch { return false; }
    }

    private async Task WatchFilesAsync(string url, CancellationToken token)
    {
        var startedAt = DateTime.UtcNow;
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(200);
        var root = tempRoot ?? Path.Combine(Path.GetTempPath(), "WinGet");
        var end = startedAt + MaxWatch;
        try
        {
            // The size is asked for once, in the background, while the file is already being followed.
            var asking = ReadSizeAsync(url, token);
            long total = 0;
            while (!token.IsCancellationRequested && DateTime.UtcNow < end)
            {
                if (total <= 0 && asking.IsCompleted) total = await asking.ConfigureAwait(false);
                if (total > 0 && CurrentSize(root, startedAt) is var done and >= 0) Update(done, total, mayGoBack: false);
                await Task.Delay(interval, token).ConfigureAwait(false);
            }
        }
        // A missing percentage must never disturb the install.
        catch { }
    }

    /// <summary>The size of the file the address names, from a HEAD request or, when the server will not answer one, a one-byte range request; 0 when it cannot be found out.</summary>
    private async Task<long> ReadSizeAsync(string url, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var client = new HttpClient(httpHandler ?? new SocketsHttpHandler { ConnectCallback = RacingConnect.ConnectAsync, AllowAutoRedirect = false }, disposeHandler: httpHandler is null) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");
            if (Uri.TryCreate(url, UriKind.Absolute, out var address))
            {
                var size = await SizeAsync(client, address, head: true, timeout.Token).ConfigureAwait(false);
                if (size <= 0) size = await SizeAsync(client, address, head: false, timeout.Token).ConfigureAwait(false);
                return Math.Max(size, 0);
            }
        }
        catch { /* Without a size there is no percentage, and nothing else changes. */ }
        return 0;
    }

    /// <summary>One size request, with redirects followed here so none can lead off HTTPS.</summary>
    private static async Task<long> SizeAsync(HttpClient client, Uri address, bool head, CancellationToken token)
    {
        var current = address;
        for (var hop = 0; hop <= 8; hop++)
        {
            if (current.Scheme != Uri.UriSchemeHttps) return 0;
            using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, current);
            if (!head) request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }
            if (!response.IsSuccessStatusCode) return 0;
            // A range answer names the whole file's size; a server that ignores the range sends the whole file, whose length is read from the headers without reading the body.
            return response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength ?? 0;
        }
        return 0;
    }

    /// <summary>
    /// How many bytes of the download are on disk: the newest file WinGet has written under its temporary folder since this download began (it writes into a folder named after the package, in a file
    /// named by the installer's hash, and renames it when it is whole). -1 when there is none yet.
    /// </summary>
    private long CurrentSize(string root, DateTime startedAt)
    {
        try
        {
            if (!Directory.Exists(root)) return -1;
            var folders = Directory.EnumerateDirectories(root).ToList();
            if (packageId is { Length: > 0 } && folders.Where(x => Path.GetFileName(x).StartsWith(packageId + ".", StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } named) folders = named;
            var since = startedAt - TimeSpan.FromSeconds(2);
            var files = folders.SelectMany(x => new DirectoryInfo(x).EnumerateFiles()).Where(x => x.LastWriteTimeUtc >= since).ToList();
            // A file named by its hash is the one still being written; an installer with its real name is one that has already been renamed.
            var current = files.Where(x => HashName().IsMatch(x.Name)).OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault()
                ?? files.OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault();
            return current is null ? -1 : new FileInfo(current.FullName).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
    }

    private void Send(string text)
    {
        try { inner.Report(new(text, CommandOutputKind.Transfer)); }
        catch { /* A display failure must not reach the process that is being read. */ }
    }

    /// <summary>Splits what the poller prints into lines, whatever size the chunks arrive in.</summary>
    private sealed class Lines(Action<string> line) : IProgress<CommandOutput>
    {
        private string pending = "";
        public void Report(CommandOutput value)
        {
            if (value.Kind != CommandOutputKind.Output) return;
            var parts = (pending + value.Text).Split('\n');
            pending = parts[^1];
            foreach (var part in parts[..^1]) line(part);
        }
    }
}
