using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Guard;

/// <summary>
/// The person's own watcher. It sleeps until Windows says one of the places a startup item lives in changed, and then (once things are quiet) looks at the rules.
/// It has one invisible top-level window, which it never shows. A top-level window, not a message-only one, because only a top-level window is sent the sign-out
/// notices and the "please close" Windows Installer and Restart Manager send before an upgrade or uninstall.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class UserGuard
{
    private const uint WmClose = 0x0010, WmDestroy = 0x0002, WmQuit = 0x0012, WmSessionChange = 0x02B1;
    private const int WtsSessionUnlock = 8;
    private const uint QsAllInput = 0x04FF, InputAvailable = 0x0004, WaitTimeout = 0x102, WaitFailed = 0xFFFFFFFF, Infinite = 0xFFFFFFFF, Remove = 1;
    private const int MaxWatches = 50;
    private static readonly TimeSpan MachineSweepGap = TimeSpan.FromSeconds(20);

    // The window procedure is a static delegate kept alive for the life of the process, with the one watcher it belongs to.
    private static WndProc? procedure;
    private static UserGuard? current;

    private readonly string sid;
    // What to do when Windows says the session is ending. Its rules are in Core, where they are tested.
    private readonly GuardEndSession endSession;
    private readonly IStartupLockStore userStore = new FileStartupLockStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Startup"));
    private readonly IStartupLockStore machineStore = ProtectedStartupLockStore.ForThisPc();
    private readonly WindowsStartupTaskScheduler scheduler = new();
    private readonly StartupSweepDebounce debounce = new();
    private readonly EventWaitHandle reload, stop;
    private readonly ManualResetEvent folderChanged = new(false);
    private readonly List<RegistryWatch> watches = [];
    private readonly List<FileSystemWatcher> folders = [];
    private StartupLockSweeper sweeper = null!;
    private IntPtr timer, window;
    private DateTimeOffset lastMachineSweep = DateTimeOffset.MinValue;
    private bool foldersBroken;

    private UserGuard(string sid, EventWaitHandle reload, EventWaitHandle stop)
    {
        this.sid = sid; this.reload = reload; this.stop = stop;
        endSession = new GuardEndSession(FinalSweep, () => { if (window != IntPtr.Zero) DestroyWindow(window); });
    }

    public static int Run()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        if (string.IsNullOrEmpty(sid)) return 1;
        // One watcher per person. A second one (the task and the app both starting it) leaves at once.
        using var running = new Mutex(true, WindowsGuardSignal.MutexName(sid), out var first);
        if (!first) return 0;
        using var reload = new EventWaitHandle(false, EventResetMode.AutoReset, WindowsGuardSignal.ReloadName(sid));
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, WindowsGuardSignal.StopName(sid));
        // Sign-out notices go to higher levels first (Explorer and ordinary programs are at 0x280), so the last look comes after they have finished writing what they write on the way out.
        SetProcessShutdownParameters(0x100, 0);
        var guard = new UserGuard(sid, reload, stop);
        current = guard;
        try { return guard.Loop(); }
        finally { guard.Dispose(); current = null; running.ReleaseMutex(); }
    }

    private int Loop()
    {
        window = CreateHiddenWindow();
        if (window != IntPtr.Zero) WTSRegisterSessionNotification(window, 0 /* NOTIFY_FOR_THIS_SESSION */);
        if (!Rebuild()) return 0;
        // The first look is at start-up: the item may have come back while the watcher was not running.
        debounce.Signal(DateTimeOffset.UtcNow);
        while (true)
        {
            var (handles, roles) = Handles();
            var wait = debounce.Due(DateTimeOffset.UtcNow) is { } due ? (uint)Math.Clamp(due.TotalMilliseconds + 1, 1, uint.MaxValue - 1) : Infinite;
            var result = MsgWaitForMultipleObjectsEx((uint)handles.Length, handles, wait, QsAllInput, InputAvailable);
            if (result == WaitFailed) return 1;
            if (result == handles.Length) { if (!Pump()) return 0; }
            else if (result < handles.Length)
            {
                switch (roles[result])
                {
                    case Role.Stop: return 0;
                    case Role.Reload:
                        // The rules changed (or the last one went): watch what the new ones need.
                        if (!Rebuild()) return 0;
                        debounce.Signal(DateTimeOffset.UtcNow);
                        break;
                    case Role.Folder:
                        folderChanged.Reset();
                        if (foldersBroken && !Rebuild()) return 0;
                        debounce.Signal(DateTimeOffset.UtcNow);
                        break;
                    case Role.Timer:
                        debounce.Signal(DateTimeOffset.UtcNow);
                        break;
                    default:
                        // Armed again before the sweep reads anything, so a change that lands during the sweep makes the next wait return at once.
                        watches[(int)result - FirstWatch(roles)].Arm();
                        debounce.Signal(DateTimeOffset.UtcNow);
                        break;
                }
            }
            if (debounce.Take(DateTimeOffset.UtcNow) && !Sweep(finalSweep: false)) return 0;
        }
    }

    private enum Role { Stop, Reload, Folder, Timer, Watch }

    private static int FirstWatch(Role[] roles) => Array.IndexOf(roles, Role.Watch);

    private (IntPtr[] Handles, Role[] Roles) Handles()
    {
        var handles = new List<IntPtr> { stop.SafeWaitHandle.DangerousGetHandle(), reload.SafeWaitHandle.DangerousGetHandle(), folderChanged.SafeWaitHandle.DangerousGetHandle() };
        var roles = new List<Role> { Role.Stop, Role.Reload, Role.Folder };
        if (timer != IntPtr.Zero) { handles.Add(timer); roles.Add(Role.Timer); }
        foreach (var watch in watches) { handles.Add(watch.Event.SafeWaitHandle.DangerousGetHandle()); roles.Add(Role.Watch); }
        return ([.. handles], [.. roles]);
    }

    /// <summary>Reads the rules and watches what they need. False when there are none, so the watcher leaves and nothing stays running.</summary>
    private bool Rebuild()
    {
        var rules = new List<StartupLockRule>(userStore.Rules());
        rules.AddRange(machineStore.Rules());
        if (rules.Count == 0) return false;
        sweeper = new StartupLockSweeper(new StartupLockEngine(new WindowsStartupSystem(), new WindowsStartupWriter(), StartupLockMode.User), userStore, machineStore);

        var plan = StartupWatchPlan.For(rules, Environment.GetFolderPath(Environment.SpecialFolder.Startup), Machine(rules) ? Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) : "");
        foreach (var watch in watches) watch.Dispose();
        watches.Clear();
        foreach (var key in plan.Keys.Take(MaxWatches))
        {
            var watch = new RegistryWatch(key);
            watch.Arm();
            watches.Add(watch);
        }
        foreach (var folder in folders) folder.Dispose();
        folders.Clear();
        foldersBroken = false;
        foreach (var folder in plan.Folders) WatchFolder(folder);

        // Task Scheduler's own records are not readable here, so scheduled tasks are looked at once a minute, and only while one is kept off.
        if (plan.NeedsTimer && timer == IntPtr.Zero)
        {
            timer = CreateWaitableTimer(IntPtr.Zero, false, null);
            var due = -60L * 10_000_000L;
            if (timer != IntPtr.Zero) SetWaitableTimer(timer, ref due, 60_000, IntPtr.Zero, IntPtr.Zero, false);
        }
        else if (!plan.NeedsTimer && timer != IntPtr.Zero) { CloseHandle(timer); timer = IntPtr.Zero; }
        return true;
    }

    private static bool Machine(List<StartupLockRule> rules) => rules.Any(x => x.Scope == StartupScope.Machine && !x.UserShadowMachine && x.Kind == StartupKind.StartupFolder);

    private void WatchFolder(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size };
            void Signal(object? sender, EventArgs e) => folderChanged.Set();
            watcher.Created += Signal; watcher.Deleted += Signal; watcher.Changed += Signal; watcher.Renamed += Signal;
            // A buffer overflow or a deleted folder ends the watch: say so, and the loop makes a new one.
            watcher.Error += (_, _) => { foldersBroken = true; folderChanged.Set(); };
            watcher.EnableRaisingEvents = true;
            folders.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>One look at every rule. False when there are no rules left.</summary>
    private bool Sweep(bool finalSweep)
    {
        IReadOnlyList<StartupLockResult> results;
        try { results = sweeper.Sweep(finalSweep); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        // A key that was deleted and made again (an updater rewriting its Run key) is watched again here.
        foreach (var watch in watches) if (!watch.Armed) watch.Arm();
        if (results.Count == 0) return false;
        var now = DateTimeOffset.UtcNow;
        // A Windows-wide item came back and this watcher cannot write there: the SYSTEM task can, and it starts in a moment, long before sign-out.
        if (results.Any(x => x.Outcome == StartupLockOutcome.NeedsMachine && MachineCanAct(x.Status, now)) && now - lastMachineSweep > MachineSweepGap)
        {
            lastMachineSweep = now;
            scheduler.RunMachineGuard();
        }
        return true;
    }

    // A rule that is cooling down or paused is left alone by the SYSTEM sweep too, so asking it would only start a program that does nothing.
    private static bool MachineCanAct(StartupLockStatus status, DateTimeOffset now) =>
        status.State == StartupLockState.Active || (status.State == StartupLockState.CoolingDown && status.RetryAfterUtc is { } retry && now >= retry);

    // The last look before sign-out. It goes through a pause (once), counts nothing, and runs after ordinary programs have written what they write on the way out.
    private void FinalSweep() => Sweep(finalSweep: true);

    private bool Pump()
    {
        while (PeekMessage(out var message, IntPtr.Zero, 0, 0, Remove))
        {
            if (message.Id == WmQuit) return false;
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
        return true;
    }

    private IntPtr CreateHiddenWindow()
    {
        procedure = WindowProcedure;
        var instance = GetModuleHandle(null);
        var name = "TidyWindow.Guard." + sid;
        var windowClass = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = procedure, Instance = instance, ClassName = name
        };
        if (RegisterClassEx(ref windowClass) == 0) return IntPtr.Zero;
        // WS_OVERLAPPED, no size, never shown: it exists only to be sent messages.
        return CreateWindowEx(0, name, "TidyWindow Guard", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
    }

    private static IntPtr WindowProcedure(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam)
    {
        // Sign-out and upgrade notices: see GuardEndSession for what each one does (and, for an upgrade, deliberately does not).
        if (current is { } guard && guard.endSession.Handle(message, wParam, lParam, out var answer)) return answer;
        switch (message)
        {
            case WmSessionChange:
                // Back at the PC after a lock: look again, since a Windows-wide task may have run meanwhile.
                if (wParam.ToInt32() == WtsSessionUnlock) current?.debounce.Signal(DateTimeOffset.UtcNow);
                return IntPtr.Zero;
            // Restart Manager asks nicely before an upgrade or uninstall replaces this program's file.
            case WmClose:
                DestroyWindow(handle);
                return IntPtr.Zero;
            case WmDestroy:
                // The window is going; Dispose must not destroy it a second time, and Windows stops sending session notices to it.
                WTSUnRegisterSessionNotification(handle);
                if (current is not null) current.window = IntPtr.Zero;
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(handle, message, wParam, lParam);
    }

    private void Dispose()
    {
        foreach (var watch in watches) watch.Dispose();
        foreach (var folder in folders) folder.Dispose();
        folderChanged.Dispose();
        if (timer != IntPtr.Zero) CloseHandle(timer);
        if (window != IntPtr.Zero)
        {
            WTSUnRegisterSessionNotification(window);
            DestroyWindow(window);
        }
    }

    private delegate IntPtr WndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Size, Style;
        public WndProc Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessShutdownParameters(uint level, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimer(IntPtr attributes, bool manualReset, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr argument, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClass windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr[] handles, uint milliseconds, uint wakeMask, uint flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr window);
}
