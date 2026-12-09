using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>One registry key to be told about. <see cref="Subtree"/> is true only for Explorer's on/off records and never for the Store apps' root.</summary>
public sealed record StartupWatchKey(StartupScope Hive, string Path, bool Subtree);

/// <summary>What a watcher has to look at to notice a change to a set of startup items: registry keys, folders, and whether something has to be re-read on a timer because nothing can notify.</summary>
public sealed partial record StartupWatchPlan(IReadOnlyList<StartupWatchKey> Keys, IReadOnlyList<string> Folders, bool NeedsTimer)
{
    // The same places WindowsStartupSystem reads (repeated here so the plan can be worked out, and tested, on any platform).
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string StoreRoot = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    private const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";

    [GeneratedRegex(@"^[A-Za-z0-9_.\- ]{1,256}$")]
    private static partial Regex PlainName();

    /// <summary>The plan for a person's watcher: their own rules, plus the machine-wide ones it can only look at (read-only keys, so the SYSTEM sweep can be started when one changes).</summary>
    public static StartupWatchPlan For(IReadOnlyCollection<StartupLockRule> rules, string userStartupFolder, string commonStartupFolder)
    {
        var keys = new HashSet<StartupWatchKey>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var timer = false;
        foreach (var rule in rules)
        {
            switch (rule.Kind)
            {
                case StartupKind.RunKey:
                    if (StartupLocations.PathFor(rule.Source) is { } runPath && StartupLocations.Exists(rule.Source, rule.Scope))
                        keys.Add(new(rule.Scope, runPath, Subtree: StartupLocations.IsRunOnceEx(rule.Source)));
                    keys.Add(new(StartupScope.User, Approved, true));
                    if (rule.Scope == StartupScope.Machine) keys.Add(new(StartupScope.Machine, Approved, true));
                    break;
                case StartupKind.StartupFolder:
                    keys.Add(new(StartupScope.User, Approved, true));
                    if (rule.Scope == StartupScope.Machine) keys.Add(new(StartupScope.Machine, Approved, true));
                    if (rule.Scope == StartupScope.Machine && commonStartupFolder.Length > 0) folders.Add(commonStartupFolder);
                    if ((rule.Scope == StartupScope.User || rule.UserShadowMachine) && userStartupFolder.Length > 0) folders.Add(userStartupFolder);
                    break;
                case StartupKind.Service:
                    // Only this service's own key: the Services key holds hundreds, and a watch on all of them would wake the guard constantly.
                    if (PlainName().IsMatch(rule.Key)) keys.Add(new(StartupScope.Machine, $@"{ServicesPath}\{rule.Key}", false));
                    break;
                case StartupKind.StoreApp:
                    // Only this app's own startup task, never the Store root with its subtree: every installed app keeps a record there.
                    if (rule.Key.Split('|') is [var family, var taskId] && PlainName().IsMatch(family) && PlainName().IsMatch(taskId))
                        keys.Add(new(StartupScope.User, $@"{StoreRoot}\{family}\{taskId}", false));
                    break;
                case StartupKind.ScheduledTask:
                    // Task Scheduler keeps its definitions where an ordinary account cannot read them, so these are looked at on a timer instead.
                    timer = true;
                    break;
            }
        }
        return new([.. keys], [.. folders], timer);
    }

    /// <summary>The plan for the open Startup page: the places every listed item can change in, so a change made by anything shows up in the list at once.</summary>
    public static StartupWatchPlan ForPage(IEnumerable<StartupEntry> entries, string userStartupFolder, string commonStartupFolder)
    {
        var keys = new HashSet<StartupWatchKey>
        {
            new(StartupScope.User, Approved, true), new(StartupScope.Machine, Approved, true)
        };
        foreach (var source in new[] { StartupLocations.Run, StartupLocations.Run32, StartupLocations.RunOnce, StartupLocations.RunOnce32 })
        {
            keys.Add(new(StartupScope.User, StartupLocations.PathFor(source)!, false));
            keys.Add(new(StartupScope.Machine, StartupLocations.PathFor(source)!, false));
        }
        foreach (var entry in entries)
        {
            if (entry.Kind == StartupKind.Service && PlainName().IsMatch(entry.Key)) keys.Add(new(StartupScope.Machine, $@"{ServicesPath}\{entry.Key}", false));
            if (entry.Kind == StartupKind.StoreApp && entry.Key.Split('|') is [var family, var taskId] && PlainName().IsMatch(family) && PlainName().IsMatch(taskId))
                keys.Add(new(StartupScope.User, $@"{StoreRoot}\{family}\{taskId}", false));
        }
        var folders = new[] { userStartupFolder, commonStartupFolder }.Where(x => x.Length > 0).ToList();
        return new([.. keys], folders, false);
    }
}

/// <summary>
/// A registry key that signals an event when something under it changes. The event is re-armed before anything is read, so a change that lands while a reader is busy is
/// never lost: it only makes the next wait return at once. The registration is thread-agnostic, so it does not depend on the thread that made it staying alive.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryWatch : IDisposable
{
    private const uint KeyNotify = 0x0010, Wow64Key = 0x0100;
    private const uint NotifyName = 0x1, NotifyLastSet = 0x4, NotifyThreadAgnostic = 0x10000000;
    private const int KeyDeleted = 1018;
    private static readonly IntPtr CurrentUser = new(unchecked((int)0x80000001)), LocalMachine = new(unchecked((int)0x80000002));
    private readonly StartupWatchKey key;
    private IntPtr handle;

    public RegistryWatch(StartupWatchKey key)
    {
        this.key = key;
        Event = new ManualResetEvent(false);
    }

    /// <summary>Signalled when the key (or, for a subtree watch, anything under it) changed since <see cref="Arm"/>.</summary>
    public ManualResetEvent Event { get; }

    /// <summary>Whether the key exists and is being watched.</summary>
    public bool Armed { get; private set; }

    public StartupWatchKey Key => key;

    /// <summary>Clears the event and asks Windows to signal it on the next change. Opens the key again if it was deleted and made anew. False when the key is not there to watch.</summary>
    public bool Arm()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (handle == IntPtr.Zero && !Open()) return Armed = false;
            Event.Reset();
            var result = RegNotifyChangeKeyValue(handle, key.Subtree, NotifyName | NotifyLastSet | NotifyThreadAgnostic, Event.SafeWaitHandle.DangerousGetHandle(), true);
            if (result == 0) return Armed = true;
            // The key was deleted (an updater recreating it): close the old handle and open whatever is there now.
            CloseHandle();
            if (result != KeyDeleted) break;
        }
        return Armed = false;
    }

    private bool Open()
    {
        var root = key.Hive == StartupScope.User ? CurrentUser : LocalMachine;
        return RegOpenKeyEx(root, key.Path, 0, KeyNotify | Wow64Key, out handle) == 0;
    }

    private void CloseHandle()
    {
        if (handle != IntPtr.Zero) RegCloseKey(handle);
        handle = IntPtr.Zero;
    }

    public void Dispose()
    {
        CloseHandle();
        Event.Dispose();
    }

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyEx(IntPtr key, string subKey, uint options, uint access, out IntPtr result);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(IntPtr key, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint filter, IntPtr eventHandle, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr key);
}

/// <summary>
/// Tells the open Startup page when something changed an item, so it shows the new state at once instead of at the next refresh. It watches the places startup items live in
/// (registry keys and folders), waits until things go quiet (a single change usually writes several times), and then raises <see cref="Changed"/> once. It is only created
/// while the page is open, and it does nothing but wait.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StartupLiveWatcher : IDisposable
{
    private readonly object gate = new();
    private readonly TimeSpan quiet;
    private readonly List<RegistryWatch> watches = [];
    private readonly List<RegisteredWaitHandle> waits = [];
    private readonly List<FileSystemWatcher> folders = [];
    private Timer? timer;
    private bool disposed;

    public StartupLiveWatcher(TimeSpan? quiet = null) => this.quiet = quiet ?? TimeSpan.FromMilliseconds(300);

    /// <summary>Raised on a thread-pool thread, once, after a burst of changes has settled.</summary>
    public event Action? Changed;

    /// <summary>Starts (or restarts) watching what <paramref name="plan"/> names. Keys that do not exist are skipped; the change that creates one is seen on its parent.</summary>
    public void Watch(StartupWatchPlan plan, string? alsoFile = null)
    {
        lock (gate)
        {
            if (disposed) return;
            Stop();
            foreach (var key in plan.Keys)
            {
                var watch = new RegistryWatch(key);
                if (!watch.Arm()) { watch.Dispose(); continue; }
                watches.Add(watch);
                waits.Add(ThreadPool.RegisterWaitForSingleObject(watch.Event, (state, _) => OnKey((RegistryWatch)state!), watch, Timeout.Infinite, executeOnlyOnce: true));
            }
            foreach (var folder in plan.Folders) AddFolder(folder, null);
            if (alsoFile is not null && Path.GetDirectoryName(alsoFile) is { Length: > 0 } dir) AddFolder(dir, Path.GetFileName(alsoFile));
        }
    }

    private void OnKey(RegistryWatch watch)
    {
        lock (gate)
        {
            // A callback that was already queued when the watch was replaced or the watcher disposed belongs to a watch that is gone.
            var index = watches.IndexOf(watch);
            if (disposed || index < 0) return;
            // Armed again before anything is read, so a change that lands meanwhile signals again.
            watch.Arm();
            waits[index].Unregister(null);
            waits[index] = ThreadPool.RegisterWaitForSingleObject(watch.Event, (state, _) => OnKey((RegistryWatch)state!), watch, Timeout.Infinite, executeOnlyOnce: true);
        }
        Poke();
    }

    private void AddFolder(string folder, string? filter)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size, EnableRaisingEvents = false };
            if (filter is not null) watcher.Filter = filter;
            FileSystemEventHandler on = (_, _) => Poke();
            watcher.Created += on; watcher.Deleted += on; watcher.Changed += on;
            watcher.Renamed += (_, _) => Poke();
            // A buffer overflow or a folder that went away loses events: look again, and watch again.
            watcher.Error += (_, _) => { Poke(); lock (gate) { if (!disposed) { watcher.Dispose(); folders.Remove(watcher); AddFolder(folder, filter); } } };
            watcher.EnableRaisingEvents = true;
            folders.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException) { }
    }

    // Every notification pushes the single timer back, so a burst becomes one call.
    private void Poke()
    {
        lock (gate)
        {
            if (disposed) return;
            timer ??= new Timer(_ => Fire(), null, Timeout.Infinite, Timeout.Infinite);
            timer.Change(quiet, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire()
    {
        lock (gate) if (disposed) return;
        Changed?.Invoke();
    }

    private void Stop()
    {
        foreach (var wait in waits) wait.Unregister(null);
        waits.Clear();
        foreach (var watch in watches) watch.Dispose();
        watches.Clear();
        foreach (var folder in folders) folder.Dispose();
        folders.Clear();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Stop();
            timer?.Dispose();
        }
    }
}
