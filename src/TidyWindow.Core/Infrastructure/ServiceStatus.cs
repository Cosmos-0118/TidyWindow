using System.Runtime.InteropServices;

namespace TidyWindow.Next.Core;

/// <summary>The services that are running or about to be, straight from the Service Control Manager. Needs no administrator rights.</summary>
public static class ServiceStatusSnapshot
{
    private const uint ScmEnumerate = 0x0004, ServiceWin32 = 0x30, ServiceActive = 1;
    private const int StartPending = 2, Running = 4, ContinuePending = 5, MoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumServiceStatusProcess
    {
        public IntPtr ServiceName, DisplayName;
        public ServiceStatusProcess Status;
    }

    /// <summary>Service name to the id of the process it runs in, for every service that is starting, running or continuing. Empty when the manager cannot be asked.</summary>
    public static Dictionary<string, int> Read()
    {
        var running = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return running;
        try
        {
            var manager = OpenSCManagerW(null, null, ScmEnumerate);
            if (manager == IntPtr.Zero) return running;
            var size = 1 << 17;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                uint resume = 0;
                var stride = Marshal.SizeOf<EnumServiceStatusProcess>();
                for (var round = 0; round < 64; round++)
                {
                    var ok = EnumServicesStatusExW(manager, 0, ServiceWin32, ServiceActive, buffer, (uint)size, out _, out var count, ref resume, null);
                    var error = ok ? 0 : Marshal.GetLastWin32Error();
                    if (!ok && error != MoreData) break;
                    for (var i = 0; i < count; i++)
                    {
                        var item = Marshal.PtrToStructure<EnumServiceStatusProcess>(buffer + i * stride);
                        if (item.Status.CurrentState is StartPending or Running or ContinuePending && Marshal.PtrToStringUni(item.ServiceName) is { } name) running[name] = (int)item.Status.ProcessId;
                    }
                    if (ok) break;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
                CloseServiceHandle(manager);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return running;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusExW(IntPtr manager, int infoLevel, uint serviceType, uint serviceState, IntPtr buffer, uint size, out uint bytesNeeded, out uint count, ref uint resume, string? group);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}

/// <summary>
/// Tells when any of a list of services starts, stops or changes, without polling: Windows pushes the news (<c>SubscribeServiceChangeNotifications</c>, which any standard
/// account may use for a service it can query). The callback only pokes a timer, so a burst of changes becomes one <see cref="Changed"/>. A service that does not exist or
/// that this user may not query is skipped quietly.
/// </summary>
public sealed class ServiceStatusWatcher : IDisposable
{
    private const uint ScmConnect = 0x0001, ScmEnumerate = 0x0004, ServiceQueryStatus = 0x0004;
    private const uint DatabaseChange = 0, StatusChange = 2;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void NotifyCallback(uint notify, IntPtr context);

    private readonly object gate = new();
    private readonly List<(IntPtr Subscription, IntPtr Service)> subscriptions = [];
    private readonly NotifyCallback callback;
    private readonly Timer debounce;
    private readonly int delayMilliseconds;
    private IntPtr manager;
    private volatile bool disposed;

    /// <summary>Raised on a thread-pool thread, once the changes have settled.</summary>
    public event Action? Changed;

    /// <summary>How many of the services were subscribed to (the others do not exist, or this user may not query them).</summary>
    public int Watching { get; }

    /// <param name="serviceNames">The services to follow.</param>
    /// <param name="watchDatabase">Also report services being installed or removed.</param>
    /// <param name="delayMilliseconds">How long the changes must stay quiet before <see cref="Changed"/> is raised.</param>
    public ServiceStatusWatcher(IEnumerable<string> serviceNames, bool watchDatabase = true, int delayMilliseconds = 180)
    {
        this.delayMilliseconds = delayMilliseconds;
        // The delegate lives in a field: Windows keeps calling it, and a collected delegate is a crash.
        callback = OnNotify;
        debounce = new Timer(_ => Raise(), null, Timeout.Infinite, Timeout.Infinite);
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            lock (gate)
            {
                manager = OpenSCManagerW(null, null, ScmConnect | ScmEnumerate);
                if (manager == IntPtr.Zero) return;
                if (watchDatabase && SubscribeServiceChangeNotifications(manager, DatabaseChange, callback, IntPtr.Zero, out var database) == 0 && database != IntPtr.Zero)
                    subscriptions.Add((database, IntPtr.Zero));
                foreach (var name in serviceNames.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var service = OpenServiceW(manager, name, ServiceQueryStatus);
                    if (service == IntPtr.Zero) continue;
                    if (SubscribeServiceChangeNotifications(service, StatusChange, callback, IntPtr.Zero, out var subscription) == 0 && subscription != IntPtr.Zero)
                    {
                        subscriptions.Add((subscription, service));
                        Watching++;
                    }
                    else CloseServiceHandle(service);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* Older Windows: nothing to listen to, and the page falls back to the process monitor. */ }
    }

    // Never blocks and never takes the lock: Dispose waits for callbacks in flight while holding it.
    private void OnNotify(uint notify, IntPtr context)
    {
        if (disposed) return;
        try { debounce.Change(delayMilliseconds, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void Raise()
    {
        if (disposed) return;
        try { Changed?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* A handler's failure is not the watcher's. */ }
    }

    public void Dispose()
    {
        disposed = true;
        lock (gate)
        {
            foreach (var (subscription, service) in subscriptions)
            {
                try { UnsubscribeServiceChangeNotifications(subscription); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
                if (service != IntPtr.Zero) CloseServiceHandle(service);
            }
            subscriptions.Clear();
            if (manager != IntPtr.Zero) { CloseServiceHandle(manager); manager = IntPtr.Zero; }
        }
        debounce.Dispose();
    }

    [DllImport("sechost.dll")]
    private static extern uint SubscribeServiceChangeNotifications(IntPtr service, uint eventType, NotifyCallback callback, IntPtr context, out IntPtr subscription);

    [DllImport("sechost.dll")]
    private static extern void UnsubscribeServiceChangeNotifications(IntPtr subscription);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
