using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TidyWindow.Next.Core;

/// <summary>
/// How busy the processor is, from <c>GetSystemTimes</c> (a few microseconds, no performance counters, no WMI, no administrator permission). A percentage is the change
/// between two samples, so the first sample only sets the baseline and answers null.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CpuLoadSampler
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    private readonly object gate = new();
    private ulong idle, kernel, user;
    private bool primed;

    /// <summary>Forgets the baseline, so the next sample starts a new measurement instead of averaging over a long gap.</summary>
    public void Reset() { lock (gate) primed = false; }

    /// <summary>The share of the time since the last sample that the processor was busy, 0 to 100. Null for the first sample, or when Windows would not say.</summary>
    public int? Sample() => GetSystemTimes(out var i, out var k, out var u) ? Advance(i, k, u) : null;

    /// <summary>Takes a sample from counters already read. The first call, and a call with no time passed since the last, answer null.</summary>
    internal int? Advance(ulong nextIdle, ulong nextKernel, ulong nextUser)
    {
        lock (gate) return AdvanceLocked(nextIdle, nextKernel, nextUser);
    }

    private int? AdvanceLocked(ulong nextIdle, ulong nextKernel, ulong nextUser)
    {
        if (!primed)
        {
            (idle, kernel, user, primed) = (nextIdle, nextKernel, nextUser, true);
            return null;
        }
        // No tick has passed: there is nothing to measure, and the baseline stays where it was.
        if (nextKernel == kernel && nextUser == user) return null;
        var percent = ComputePercent(idle, kernel, user, nextIdle, nextKernel, nextUser);
        (idle, kernel, user) = (nextIdle, nextKernel, nextUser);
        return percent;
    }

    /// <summary>
    /// The busy share between two samples. On Windows the kernel time includes the idle time, so the total is kernel plus user and the busy part is what is left
    /// when the idle time is taken off. A counter that went backwards (a reset) or no time passing gives 0.
    /// </summary>
    public static int ComputePercent(ulong prevIdle, ulong prevKernel, ulong prevUser, ulong idle, ulong kernel, ulong user)
    {
        if (kernel < prevKernel || user < prevUser || idle < prevIdle) return 0;
        var total = (kernel - prevKernel) + (user - prevUser);
        if (total == 0) return 0;
        var idleDelta = idle - prevIdle;
        var busy = total > idleDelta ? total - idleDelta : 0;
        return Math.Clamp((int)Math.Round(busy * 100.0 / total), 0, 100);
    }
}

/// <summary>What one live sample of the connection said. Null where the sample could not say (the first one has no earlier counters to compare with).</summary>
/// <param name="AdapterId">The interface GUID of the adapter that was measured.</param>
/// <param name="SignalPercent">The Wi-Fi signal, 0 to 100, for a Wi-Fi adapter. Null otherwise.</param>
public sealed record NetworkLiveReading(string AdapterId, double? DownloadBitsPerSecond, double? UploadBitsPerSecond, int? SignalPercent);

/// <summary>
/// Measures how fast the main connection is moving data now: one <c>GetIfEntry2</c> call on that adapter (no enumeration of all adapters), compared with the
/// call before. For a Wi-Fi adapter it also asks the WLAN service for the current signal, without scanning for networks.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NetworkLiveSampler
{
    private const int RowSize = 1352, InOctetsOffset = 1208, OutOctetsOffset = 1280;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIfEntry2([In, Out] byte[] row);

    [DllImport("iphlpapi.dll")]
    private static extern uint ConvertInterfaceGuidToLuid(ref Guid interfaceGuid, out ulong luid);

    // The window primes it on the UI thread while a tick may be sampling on a worker, so every use goes through one lock.
    private readonly object gate = new();
    private string adapterId = "";
    private ulong luid, inOctets, outOctets;
    private long stamp;
    private bool primed;

    /// <summary>Forgets the baseline. The next sample of an adapter starts a new measurement.</summary>
    public void Reset() { lock (gate) { primed = false; adapterId = ""; } }

    /// <summary>Takes the first counters of an adapter, so the next sample has something to compare with. False when the adapter cannot be measured.</summary>
    public bool Prime(string id)
    {
        lock (gate) return PrimeLocked(id);
    }

    private bool PrimeLocked(string id)
    {
        primed = false;
        adapterId = id;
        if (!Guid.TryParse(id, out var guid) || ConvertInterfaceGuidToLuid(ref guid, out luid) != 0) return false;
        if (!ReadOctets(luid, out var received, out var sent)) return false;
        (inOctets, outOctets, stamp, primed) = (received, sent, Stopwatch.GetTimestamp(), true);
        return true;
    }

    /// <summary>The rates since the last sample, and the Wi-Fi signal when <paramref name="wifi"/>. Null when there is nothing to report yet (the adapter was just primed).</summary>
    public NetworkLiveReading? Sample(string id, bool wifi)
    {
        NetworkLiveReading? reading;
        lock (gate) reading = SampleLocked(id);
        // The WLAN service is asked outside the lock: it is a call to another process, and the window must never wait on it.
        return reading is not null && wifi && Guid.TryParse(id, out var guid) ? reading with { SignalPercent = WifiReader.ReadSignal(guid) } : reading;
    }

    private NetworkLiveReading? SampleLocked(string id)
    {
        if (!primed || !string.Equals(adapterId, id, StringComparison.OrdinalIgnoreCase))
        {
            PrimeLocked(id);
            return null;
        }
        if (!ReadOctets(luid, out var received, out var sent)) { primed = false; return null; }
        var now = Stopwatch.GetTimestamp();
        var seconds = (now - stamp) / (double)Stopwatch.Frequency;
        var reading = new NetworkLiveReading(id, BitsPerSecond(inOctets, received, seconds), BitsPerSecond(outOctets, sent, seconds), null);
        (inOctets, outOctets, stamp) = (received, sent, now);
        return reading;
    }

    /// <summary>Bits per second from a byte counter at two moments. Null when no time passed or the counter went backwards (the adapter was reset), so a bogus spike is never shown.</summary>
    public static double? BitsPerSecond(ulong previousBytes, ulong currentBytes, double seconds)
    {
        if (seconds <= 0 || currentBytes < previousBytes) return null;
        return (currentBytes - previousBytes) * 8.0 / seconds;
    }

    /// <summary>The bytes received and sent over the adapter since it came up, as the interface table counts them.</summary>
    internal static bool ReadOctets(ulong interfaceLuid, out ulong received, out ulong sent)
    {
        var row = new byte[RowSize];
        BitConverter.TryWriteBytes(row.AsSpan(0, 8), interfaceLuid);
        if (GetIfEntry2(row) != 0) { received = sent = 0; return false; }
        received = BitConverter.ToUInt64(row, InOctetsOffset);
        sent = BitConverter.ToUInt64(row, OutOctetsOffset);
        return true;
    }

    /// <summary>Reads the counters of an adapter by its interface GUID, for checks outside a running sampler.</summary>
    internal static bool ReadOctets(string id, out ulong received, out ulong sent)
    {
        received = sent = 0;
        return Guid.TryParse(id, out var guid) && ConvertInterfaceGuidToLuid(ref guid, out var value) == 0 && ReadOctets(value, out received, out sent);
    }
}

/// <summary>
/// Puts a live reading into a snapshot. Each answers the same snapshot when nothing it shows would change, so the page can tell, without comparing everything, that
/// there is nothing to redraw. Nothing here reads the PC.
/// </summary>
public static class HealthLive
{
    public static SystemSnapshot WithCpuUsage(this SystemSnapshot snapshot, int percent)
    {
        if (snapshot.Cpu.Value is not { } cpu || cpu.UsagePercent == percent) return snapshot;
        return snapshot with { Cpu = SectionResult<CpuInfo>.Ok(cpu with { UsagePercent = percent }) };
    }

    /// <summary>Takes the live numbers of <paramref name="live"/> (usage, available, commit) and keeps what the snapshot already knew about the sticks.</summary>
    public static SystemSnapshot WithMemory(this SystemSnapshot snapshot, MemoryInfo live)
    {
        if (snapshot.Memory.Value is not { } memory) return snapshot;
        var next = memory.WithLiveFrom(live);
        return next == memory ? snapshot : snapshot with { Memory = SectionResult<MemoryInfo>.Ok(next) };
    }

    /// <summary>Changes the uptime only when the words for it would change (they say minutes), so a tick that does not cross a minute changes nothing.</summary>
    public static SystemSnapshot WithUptime(this SystemSnapshot snapshot, TimeSpan uptime)
    {
        if (snapshot.System.Value is not { } system || HealthFormat.Uptime(system.Uptime) == HealthFormat.Uptime(uptime)) return snapshot;
        return snapshot with { System = SectionResult<SystemSummary>.Ok(system with { Uptime = uptime }) };
    }

    public static SystemSnapshot WithNetwork(this SystemSnapshot snapshot, NetworkLiveReading live)
    {
        if (snapshot.Network.Value is not { } network || network.Primary is not { } primary) return snapshot;
        if (live.AdapterId.Length > 0 && !string.Equals(primary.Id, live.AdapterId, StringComparison.OrdinalIgnoreCase)) return snapshot;
        var wifi = primary.Wifi is { } w && live.SignalPercent is { } signal && signal != w.SignalPercent ? w with { SignalPercent = signal } : primary.Wifi;
        var next = primary with { DownloadBitsPerSecond = live.DownloadBitsPerSecond ?? primary.DownloadBitsPerSecond, UploadBitsPerSecond = live.UploadBitsPerSecond ?? primary.UploadBitsPerSecond, Wifi = wifi };
        return next == primary ? snapshot : snapshot with { Network = SectionResult<NetworkInfo>.Ok(Replace(network, primary, next)) };
    }

    /// <summary>Takes the speeds off again, for when the connection's details are closed: a speed from minutes ago is not a speed.</summary>
    public static SystemSnapshot WithoutNetworkThroughput(this SystemSnapshot snapshot)
    {
        if (snapshot.Network.Value is not { } network || network.Adapters.All(x => x.DownloadBitsPerSecond is null && x.UploadBitsPerSecond is null)) return snapshot;
        var adapters = network.Adapters.Select(x => x with { DownloadBitsPerSecond = null, UploadBitsPerSecond = null }).ToList();
        return snapshot with { Network = SectionResult<NetworkInfo>.Ok(network with { Adapters = adapters }) };
    }

    /// <summary>Takes the live free space and drive temperatures of <paramref name="live"/>.</summary>
    public static SystemSnapshot WithStorage(this SystemSnapshot snapshot, StorageInfo live)
    {
        if (snapshot.Storage.Value is not { } storage) return snapshot;
        var next = storage.WithLiveFrom(live);
        return ReferenceEquals(next, storage) ? snapshot : snapshot with { Storage = SectionResult<StorageInfo>.Ok(next) };
    }

    private static NetworkInfo Replace(NetworkInfo network, NetworkAdapterInfo old, NetworkAdapterInfo next) =>
        network with { Adapters = network.Adapters.Select(x => ReferenceEquals(x, old) ? next : x).ToList() };
}
