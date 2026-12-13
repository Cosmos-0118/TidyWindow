using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TidyWindow.Next.Core;

/// <summary>An app with a window, as the Lab sees it. <see cref="Priority"/> is null when Windows does not let this user read it, which also means it cannot be changed.</summary>
public sealed record AppProcess(int Id, string Name, string Title, long StartTicks, ProcessPriorityClass? Priority, long MemoryMegabytes);

/// <summary>How much of the processor an app gets first when the processor is busy.</summary>
public enum BoostLevel { Ease, Normal, Boost }

public interface IProcessSource
{
    /// <summary>Apps with a window, started by this user in this session.</summary>
    IReadOnlyList<AppProcess> Windowed();
    ProcessPriorityClass? Priority(int id, long startTicks);
    void SetPriority(int id, long startTicks, ProcessPriorityClass priority);
}

public static class BoostGuard
{
    // Parts of Windows and the security software. Their priority is not for an app to change.
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsm", "dwm", "fontdrvhost", "svchost", "explorer",
        "msmpeng", "nissrv", "securityhealthservice", "securityhealthsystray", "sihost", "ctfmon", "taskmgr", "TidyWindow.Next",
        "textinputhost", "applicationframehost", "shellexperiencehost", "startmenuexperiencehost", "searchhost", "searchapp", "runtimebroker", "widgets", "lockapp"
    };

    public static bool IsProtected(string name) => Protected.Contains(name);

    /// <summary>Real time is never offered: it can freeze the PC. High is the most an app can be given.</summary>
    public static ProcessPriorityClass Class(BoostLevel level) => level switch
    {
        BoostLevel.Ease => ProcessPriorityClass.BelowNormal,
        BoostLevel.Boost => ProcessPriorityClass.High,
        _ => ProcessPriorityClass.Normal
    };
}

/// <summary>
/// The real thing, reading running apps through Windows. The apps are found from the windows themselves in one pass over the window list (the way the taskbar knows them), joined
/// with the one-call process list, instead of asking every process for its main window: that is several times faster, leaves out the windows Windows keeps hidden (a suspended
/// Store app's frame, shell panels that are "cloaked"), shows a Store app under its own process instead of its frame host, and does not need to open any process, so apps run as
/// administrator are listed too (with <see cref="AppProcess.Priority"/> null, since this user may not change them).
/// </summary>
public sealed class LiveProcesses : IProcessSource
{
    private const int WindowOwner = 4, ExStyleIndex = -20, CloakedAttribute = 14;
    private const uint ToolWindow = 0x80, AppWindow = 0x40000;

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

    /// <summary>The number <see cref="AppProcess.StartTicks"/> holds for a process that started at this Windows file time: what <see cref="Process.StartTime"/> would give.</summary>
    public static long TicksOf(long createTime)
    {
        try { return createTime > 0 ? DateTime.FromFileTime(createTime).Ticks : 0; }
        catch (ArgumentOutOfRangeException) { return 0; }
    }

    public IReadOnlyList<AppProcess> Windowed()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var entries = NtProcessSnapshotter.Capture();
        var byId = new Dictionary<int, ProcessEntry>(entries.Count);
        foreach (var entry in entries) byId[entry.Pid] = entry;
        var session = byId.TryGetValue(Environment.ProcessId, out var self) ? self.SessionId : -1;
        var seen = new HashSet<int>();
        var list = new List<AppProcess>();

        bool Visit(IntPtr window, IntPtr _)
        {
            try
            {
                if (!IsWindowVisible(window) || GetWindow(window, WindowOwner) != IntPtr.Zero) return true;
                var style = (uint)GetWindowLongW(window, ExStyleIndex);
                if ((style & ToolWindow) != 0 && (style & AppWindow) == 0) return true;
                if (DwmGetWindowAttribute(window, CloakedAttribute, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                var length = GetWindowTextLengthW(window);
                if (length <= 0) return true;
                var text = new System.Text.StringBuilder(length + 1);
                GetWindowTextW(window, text, text.Capacity);
                var title = text.ToString();
                if (string.IsNullOrWhiteSpace(title)) return true;
                GetWindowThreadProcessId(window, out var pid);
                var id = (int)pid;
                if (byId.TryGetValue(id, out var owner) && string.Equals(owner.Name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) id = AppBehindFrame(window, id);
                if (id == Environment.ProcessId || !byId.TryGetValue(id, out var entry) || entry.SessionId != session || entry.Name.Length == 0 || !seen.Add(id)) return true;
                list.Add(new(id, entry.Name, title, TicksOf(entry.CreateTime), TryPriority(id), entry.WorkingSetBytes / (1024 * 1024)));
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { /* The window closed while it was being read. */ }
            return true;
        }

        EnumWindows(Visit, IntPtr.Zero);
        return list;
    }

    // A Store app's window sits in a frame owned by ApplicationFrameHost; the app itself is the process of the CoreWindow inside that frame.
    private static int AppBehindFrame(IntPtr frame, int hostId)
    {
        var found = hostId;
        var name = new System.Text.StringBuilder(64);
        EnumChildWindows(frame, (child, _) =>
        {
            name.Clear();
            if (GetClassNameW(child, name, name.Capacity) > 0 && name.ToString() == "Windows.UI.Core.CoreWindow")
            {
                GetWindowThreadProcessId(child, out var pid);
                if ((int)pid != hostId) { found = (int)pid; return false; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public ProcessPriorityClass? Priority(int id, long startTicks)
    {
        if (!StillTheSameApp(id, startTicks)) return null;
        try
        {
            using var process = Process.GetProcessById(id);
            return TryPriority(process);
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException) { return null; }
    }

    public void SetPriority(int id, long startTicks, ProcessPriorityClass priority)
    {
        // The number can be reused by another program once this one closes, so the start time has to match too.
        if (!StillTheSameApp(id, startTicks)) throw new InvalidOperationException("That app has closed.");
        using var process = Process.GetProcessById(id);
        process.PriorityClass = priority;
    }

    // The start time is read from the same process list the apps were listed from, so it matches the one they carry whether or not this user may open the process.
    private static bool StillTheSameApp(int id, long startTicks)
    {
        foreach (var entry in NtProcessSnapshotter.Capture()) if (entry.Pid == id) return TicksOf(entry.CreateTime) == startTicks;
        return false;
    }

    private static ProcessPriorityClass? TryPriority(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return TryPriority(process);
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException) { return null; }
    }

    private static ProcessPriorityClass? TryPriority(Process process)
    {
        try { return process.PriorityClass; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { return null; }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLengthW(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr window, System.Text.StringBuilder text, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr window, System.Text.StringBuilder text, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}

/// <summary>
/// Changes how much processor time an app gets first. Windows already favours the window you are using; this matters when the processor is
/// busy with several things at once. It lasts only until the app closes, and each change can be undone while the app is still running.
/// </summary>
public sealed class ProcessBoost(IProcessSource source)
{
    private readonly Dictionary<int, (long Start, ProcessPriorityClass Original)> changed = [];

    public IReadOnlyList<AppProcess> List() =>
        source.Windowed().Where(x => !BoostGuard.IsProtected(x.Name)).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Title, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>True while a change TidyWindow made to this app is still in force.</summary>
    public bool IsChanged(AppProcess app) => changed.TryGetValue(app.Id, out var saved) && saved.Start == app.StartTicks;

    public ActionResult Set(AppProcess app, BoostLevel level)
    {
        if (BoostGuard.IsProtected(app.Name)) return new(false, $"{app.Name} is part of Windows or your security software, so its priority is left alone.");
        if (source.Priority(app.Id, app.StartTicks) is not { } current) return new(false, $"{app.Name} has closed, or Windows does not allow changing it (an app run as administrator needs TidyWindow to run as administrator too).");
        var wanted = BoostGuard.Class(level);
        if (current == wanted) return new(true, $"{app.Name} already has {Describe(wanted)} priority.");
        var original = changed.TryGetValue(app.Id, out var saved) && saved.Start == app.StartTicks ? saved.Original : current;
        try { source.SetPriority(app.Id, app.StartTicks, wanted); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException) { return new(false, $"Windows did not allow it: {ex.Message}"); }
        if (source.Priority(app.Id, app.StartTicks) != wanted) return new(false, "Windows did not accept the change.");
        if (wanted == original) changed.Remove(app.Id); else changed[app.Id] = (app.StartTicks, original);
        return new(true, level == BoostLevel.Normal ? $"{app.Name} is back to normal." : $"{app.Name} now has {Describe(wanted)} priority until it closes.");
    }

    /// <summary>Puts an app back to the priority it had before TidyWindow changed it.</summary>
    public ActionResult Reset(AppProcess app)
    {
        if (!changed.TryGetValue(app.Id, out var saved) || saved.Start != app.StartTicks) return new(true, $"{app.Name} was not changed.");
        try { source.SetPriority(app.Id, app.StartTicks, saved.Original); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // Nothing left to put back if it has closed.
            if (source.Priority(app.Id, app.StartTicks) is null) { changed.Remove(app.Id); return new(true, $"{app.Name} has closed."); }
            return new(false, $"Windows did not allow it: {ex.Message}");
        }
        changed.Remove(app.Id);
        return new(true, $"{app.Name} is back to {Describe(saved.Original)} priority.");
    }

    public int ResetAll(IEnumerable<AppProcess> running)
    {
        var done = 0;
        foreach (var app in running.Where(IsChanged)) if (Reset(app).Ok) done++;
        return done;
    }

    public static string Describe(ProcessPriorityClass priority) => priority switch
    {
        ProcessPriorityClass.High => "high",
        ProcessPriorityClass.AboveNormal => "above normal",
        ProcessPriorityClass.BelowNormal => "below normal",
        ProcessPriorityClass.Idle => "low",
        ProcessPriorityClass.RealTime => "real time",
        _ => "normal"
    };
}
