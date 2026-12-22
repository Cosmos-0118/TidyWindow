using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>What a page needs from the live process monitor. A page takes this, so tests can hand it a fake and never touch Windows.</summary>
public interface IProcessMonitor
{
    /// <summary>
    /// Calls <paramref name="onChanged"/> (on a thread-pool thread) when a process started or ended. With <paramref name="windowAware"/> it is also called when a window opened,
    /// closed or changed its title, which a list of windowed apps needs even though no process came or went. Dispose the result to stop.
    /// </summary>
    IDisposable Subscribe(Action<ProcessSnapshot> onChanged, bool windowAware = false);

    /// <summary>Wakes the monitor the instant one of these processes ends, instead of at the next look. Replaces what <paramref name="owner"/> asked for before.</summary>
    void WatchPids(object owner, IEnumerable<int> pids);

    /// <summary>A window was created, destroyed or retitled somewhere: look soon.</summary>
    void NotifyWindowActivity(bool titleChanged = false);
}

/// <summary>
/// One shared watch over the process list for every page that shows what is running. It costs nothing while nobody listens or the window is hidden, and while it does listen it
/// uses four things that complete each other: window events (<see cref="NotifyWindowActivity"/>) for an app that opens, kernel waits (<see cref="WatchPids"/>) for an app that
/// closes, a light look every couple of seconds (one system call, compared against the last one) for everything else, and one look the moment it starts listening again.
/// Subscribers hear about it only when the set of processes really changed.
/// </summary>
public sealed class LiveProcessMonitor : IProcessMonitor, IDisposable
{
    private const uint Synchronize = 0x00100000;
    private const int MaxKernelWaits = 64;
    private const int MaxLooksForAnEndedProcess = 20;

    private sealed class Subscription(LiveProcessMonitor owner, Action<ProcessSnapshot> callback, bool windowAware) : IDisposable
    {
        public Action<ProcessSnapshot> Callback { get; } = callback;
        public bool WindowAware { get; } = windowAware;
        public void Dispose() => owner.Unsubscribe(this);
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(IntPtr handle) => SafeWaitHandle = new SafeWaitHandle(handle, true);
    }

    private sealed class KernelWait(RegisteredWaitHandle registration, ProcessWaitHandle handle)
    {
        public void Close()
        {
            registration.Unregister(null);
            handle.Dispose();
        }
    }

    private readonly object gate = new();
    private readonly List<Subscription> subscribers = [];
    private readonly Dictionary<object, HashSet<int>> watched = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, KernelWait> waits = [];
    // Programs the kernel says have ended that the list may still show, with how many more looks each is worth.
    private readonly Dictionary<int, int> ending = [];
    private readonly Func<IReadOnlyList<ProcessEntry>> capture;
    private readonly ProcessImageCache cache;
    private readonly int intervalMilliseconds, debounceMilliseconds;
    private readonly Timer poll, soon;
    private bool visible = true, running, disposed, forceWindow, checkQueued;
    private int checking;
    private ulong lastFingerprint;
    private bool haveLast;

    public LiveProcessMonitor() : this(null, 1800, 150, null) { }

    /// <param name="capture">Reads the process list; tests hand in a made-up PC.</param>
    /// <param name="intervalMilliseconds">How often the light look runs while listening.</param>
    /// <param name="debounceMilliseconds">How long an event waits for more events before the look.</param>
    /// <param name="cache">Remembers each process's file; tests hand in their own so counts start at zero.</param>
    internal LiveProcessMonitor(Func<IReadOnlyList<ProcessEntry>>? capture, int intervalMilliseconds, int debounceMilliseconds, ProcessImageCache? cache)
    {
        this.capture = capture ?? NtProcessSnapshotter.Capture;
        this.cache = cache ?? ProcessImageCache.Shared;
        this.intervalMilliseconds = intervalMilliseconds;
        this.debounceMilliseconds = debounceMilliseconds;
        poll = new Timer(_ => Request(false), null, Timeout.Infinite, Timeout.Infinite);
        soon = new Timer(_ => Request(false), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>True while the monitor is looking: someone listens and the window is visible.</summary>
    public bool IsRunning { get { lock (gate) return running; } }

    /// <summary>How many pages listen.</summary>
    public int SubscriberCount { get { lock (gate) return subscribers.Count; } }

    /// <summary>How many kernel waits are open right now (at most 64).</summary>
    public int KernelWaitCount { get { lock (gate) return waits.Count; } }

    /// <summary>Raised when the monitor starts or stops looking, so the window can start or stop listening for window events too. May be raised on any thread.</summary>
    public event Action<bool>? RunningChanged;

    /// <summary>How many times the process list was read, which tests use to prove an idle monitor reads nothing.</summary>
    public int Looks => Volatile.Read(ref looks);
    private int looks;

    /// <summary>Whether the window can be seen. Hidden or minimised, nothing runs; shown again, one look catches up on what changed meanwhile.</summary>
    public void SetVisible(bool value)
    {
        lock (gate)
        {
            if (disposed || visible == value) return;
            visible = value;
        }
        Reconcile();
    }

    public IDisposable Subscribe(Action<ProcessSnapshot> onChanged, bool windowAware = false)
    {
        var item = new Subscription(this, onChanged, windowAware);
        lock (gate) { if (disposed) return item; subscribers.Add(item); }
        Reconcile();
        return item;
    }

    private void Unsubscribe(Subscription item)
    {
        lock (gate) subscribers.Remove(item);
        Reconcile();
    }

    public void WatchPids(object owner, IEnumerable<int> pids)
    {
        var set = pids.Where(x => x > 4).ToHashSet();
        lock (gate)
        {
            if (disposed) return;
            if (set.Count == 0) watched.Remove(owner); else watched[owner] = set;
            if (running) SyncWaits();
        }
    }

    public void NotifyWindowActivity(bool titleChanged = false)
    {
        lock (gate)
        {
            if (!running) return;
            forceWindow = true;
            soon.Change(debounceMilliseconds, Timeout.Infinite);
        }
    }

    /// <summary>Starts or stops everything to match "someone listens and the window is visible".</summary>
    private void Reconcile()
    {
        bool start, stop;
        lock (gate)
        {
            var want = !disposed && visible && subscribers.Count > 0;
            start = want && !running;
            stop = !want && running;
            running = want;
            if (start)
            {
                poll.Change(intervalMilliseconds, intervalMilliseconds);
                SyncWaits();
            }
            else if (stop)
            {
                poll.Change(Timeout.Infinite, Timeout.Infinite);
                soon.Change(Timeout.Infinite, Timeout.Infinite);
                CloseWaits();
                forceWindow = false;
            }
        }
        if (start)
        {
            RunningChanged?.Invoke(true);
            // A page that just came into view is brought up to date right away, not at the next tick.
            Request(false);
        }
        else if (stop) RunningChanged?.Invoke(false);
    }

    // ---- Kernel waits: an app that closes is noticed in under a millisecond ----

    private void SyncWaits()
    {
        var wanted = new HashSet<int>();
        foreach (var set in watched.Values) foreach (var pid in set) { if (wanted.Count >= MaxKernelWaits) break; wanted.Add(pid); }
        foreach (var pid in waits.Keys.Where(x => !wanted.Contains(x)).ToList()) { waits[pid].Close(); waits.Remove(pid); }
        foreach (var pid in wanted)
        {
            if (waits.ContainsKey(pid)) continue;
            var handle = OpenProcessForWait(pid);
            if (handle is null) continue;
            var registration = ThreadPool.RegisterWaitForSingleObject(handle, (state, _) => OnProcessEnded((int)state!), pid, Timeout.Infinite, true);
            waits[pid] = new(registration, handle);
        }
    }

    private void CloseWaits()
    {
        foreach (var wait in waits.Values) wait.Close();
        waits.Clear();
        ending.Clear();
    }

    private void OnProcessEnded(int pid)
    {
        lock (gate)
        {
            if (waits.Remove(pid, out var wait))
            {
                // This runs on the wait's own callback; the wait is executeOnlyOnce, so closing the handle is all that is left to do.
                try { wait.Close(); } catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
            }
            if (!running) return;
            ending[pid] = MaxLooksForAnEndedProcess;
            soon.Change(debounceMilliseconds, Timeout.Infinite);
        }
    }

    private static ProcessWaitHandle? OpenProcessForWait(int pid)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var handle = OpenProcess(Synchronize, false, pid);
            return handle == IntPtr.Zero ? null : new ProcessWaitHandle(handle);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    // ---- The look ----

    private void Request(bool force)
    {
        lock (gate) { if (!running) return; if (force) forceWindow = true; checkQueued = true; }
        // One look at a time; one that is asked for while another runs is run right after it, so nothing is lost and nothing overlaps.
        if (Interlocked.CompareExchange(ref checking, 1, 0) == 0) ThreadPool.QueueUserWorkItem(_ => Look());
    }

    private void Look()
    {
        var finished = false;
        try
        {
            while (true)
            {
                // Whether another look is wanted and letting go of the turn happen together, so a request can never fall between them.
                lock (gate)
                {
                    if (!checkQueued) { checking = 0; finished = true; break; }
                    checkQueued = false;
                }
                LookOnce();
            }
        }
        finally { if (!finished) Interlocked.Exchange(ref checking, 0); }
    }

    private void LookOnce()
    {
        Subscription[] listeners;
        bool force;
        lock (gate)
        {
            if (!running) return;
            force = forceWindow;
            forceWindow = false;
            listeners = [.. subscribers];
        }
        if (listeners.Length == 0) return;
        IReadOnlyList<ProcessEntry> entries;
        try { entries = capture(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return; }
        Interlocked.Increment(ref looks);
        LookAgainForEndedStillListed(entries);
        var fingerprint = ProcessSnapshot.FingerprintOf(entries);
        bool changed;
        lock (gate)
        {
            // The first look only sets the baseline: a page that just started listening has read the PC itself.
            changed = haveLast && fingerprint != lastFingerprint;
            lastFingerprint = fingerprint;
            haveLast = true;
        }
        if (!changed && !force) return;
        // Only now are the new processes opened; the ones already known are not.
        var snapshot = ProcessSnapshot.From(entries, cache);
        foreach (var listener in listeners)
        {
            if (!changed && !listener.WindowAware) continue;
            try { listener.Callback(snapshot); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* A page's failure must not silence the others. */ }
        }
    }

    // Windows can signal an exit a moment before the process leaves the list. Without another look, nobody would notice until the next tick.
    private void LookAgainForEndedStillListed(IReadOnlyList<ProcessEntry> entries)
    {
        lock (gate)
        {
            if (!running || ending.Count == 0) return;
            foreach (var pid in ending.Keys.ToList())
            {
                if (ending[pid] <= 0 || !entries.Any(x => x.Pid == pid)) ending.Remove(pid);
                else ending[pid]--;
            }
            if (ending.Count > 0) soon.Change(debounceMilliseconds, Timeout.Infinite);
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            running = false;
            subscribers.Clear();
            watched.Clear();
            CloseWaits();
        }
        poll.Dispose();
        soon.Dispose();
        RunningChanged?.Invoke(false);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
}
