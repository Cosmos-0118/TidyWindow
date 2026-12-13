using System.Runtime.InteropServices;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Hears from Windows' shell, the same way the taskbar does, when a window opens, closes or changes its title anywhere on the desktop. That is the earliest sign that an app started
/// or stopped, so the process monitor looks at once instead of at its next tick. The window is subclassed, like <see cref="EndSessionHook"/>, because the interface framework does not
/// pass these messages on. It listens only between <see cref="SetActive"/>(true) and <see cref="SetActive"/>(false): while no page follows what is running, or the window is hidden,
/// Windows delivers nothing at all.
/// </summary>
internal sealed class ShellWindowHook : IDisposable
{
    private const uint WmNcDestroy = 0x0082;
    // HSHELL_WINDOWCREATED, HSHELL_WINDOWDESTROYED, HSHELL_REDRAW (a window's title or taskbar button changed).
    private const long WindowCreated = 1, WindowDestroyed = 2, Redraw = 6;
    private static readonly UIntPtr SubclassId = new(0x544C5348);

    private readonly IntPtr window;
    private readonly Action<bool> activity;
    // Windows keeps calling this for as long as the window exists, so the delegate is kept here and never collected before the subclass is removed.
    private readonly SubclassProc procedure;
    private readonly uint shellMessage;
    private bool attached, registered;

    /// <param name="window">The main window's handle.</param>
    /// <param name="activity">A window opened, closed or changed; true when only a title or a taskbar button changed.</param>
    public ShellWindowHook(IntPtr window, Action<bool> activity)
    {
        this.window = window; this.activity = activity;
        procedure = Process;
        shellMessage = RegisterWindowMessageW("SHELLHOOK");
        attached = SetWindowSubclass(window, procedure, SubclassId, UIntPtr.Zero);
    }

    /// <summary>Whether Windows is delivering the window events right now.</summary>
    public bool Active => registered;

    /// <summary>Starts or stops listening. Must be called on the interface thread.</summary>
    public void SetActive(bool active)
    {
        if (!attached || shellMessage == 0 || registered == active) return;
        try
        {
            if (active) registered = RegisterShellHookWindow(window);
            else { DeregisterShellHookWindow(window); registered = false; }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { registered = false; }
    }

    private IntPtr Process(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message == shellMessage && shellMessage != 0)
        {
            var code = wParam.ToInt64() & 0x7FFF;
            if (code is WindowCreated or WindowDestroyed or Redraw)
            {
                // A failure in the listener must never reach Windows' message loop.
                try { activity(code == Redraw); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
            return IntPtr.Zero;
        }
        if (message == WmNcDestroy) Remove();
        return DefSubclassProc(handle, message, wParam, lParam);
    }

    private void Remove()
    {
        SetActive(false);
        if (!attached) return;
        attached = false;
        RemoveWindowSubclass(window, procedure, SubclassId);
    }

    public void Dispose() => Remove();

    private delegate IntPtr SubclassProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr window, SubclassProc procedure, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr window, SubclassProc procedure, UIntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterShellHookWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeregisterShellHookWindow(IntPtr window);
}
