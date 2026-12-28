using System.Net;
using System.Net.Sockets;

namespace TidyWindow.Next.Core;

/// <summary>
/// Connects to a server the way browsers do. A download host has several addresses, and .NET tries them one after another, waiting about 21 seconds for one that does not answer: a single dead address then costs a check its whole time budget,
/// though the others would have answered at once. Here the next address is tried as soon as the one before has been silent for a moment, and the first to answer is used.
/// </summary>
internal static class RacingConnect
{
    internal static readonly TimeSpan Head = TimeSpan.FromMilliseconds(300);

    /// <summary>For <see cref="System.Net.Http.SocketsHttpHandler.ConnectCallback"/>.</summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        return new NetworkStream(await RaceAsync(addresses, (address, cancel) => OpenAsync(address, context.DnsEndPoint.Port, cancel), Head, token).ConfigureAwait(false), ownsSocket: true);
    }

    private static async Task<Socket> OpenAsync(IPAddress address, int port, CancellationToken token)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false); return socket; }
        catch { socket.Dispose(); throw; }
    }

    /// <summary>Opens the first address that answers. Each gets <paramref name="head"/> before the next is tried beside it, or none at all once it has failed; whatever connects after the winner is closed again.</summary>
    internal static async Task<T> RaceAsync<T>(IReadOnlyList<IPAddress> addresses, Func<IPAddress, CancellationToken, Task<T>> open, TimeSpan head, CancellationToken token) where T : IDisposable
    {
        using var losers = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = new List<Task<T>>();
        var next = 0; Exception? failure = null;
        try
        {
            while (true)
            {
                if (next < addresses.Count) running.Add(open(addresses[next++], losers.Token));
                else if (running.Count == 0) throw failure!;
                var pause = next < addresses.Count ? Task.Delay(head, losers.Token) : Task.Delay(Timeout.Infinite, losers.Token);
                var first = await Task.WhenAny([.. running, pause]).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (first == pause) continue;
                var done = (Task<T>)first;
                running.Remove(done);
                try { return await done.ConfigureAwait(false); }
                catch (Exception ex) when (ex is SocketException or IOException) { failure = ex; }
            }
        }
        finally
        {
            losers.Cancel();
            foreach (var late in running) _ = late.ContinueWith(x => { if (x.IsCompletedSuccessfully) x.Result.Dispose(); else _ = x.Exception; }, TaskScheduler.Default);
        }
    }
}
