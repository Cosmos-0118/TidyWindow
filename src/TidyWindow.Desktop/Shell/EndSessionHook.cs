using System.Runtime.InteropServices;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Listens on the main window for Windows ending the session (signing out, restarting, shutting down) and for an installer's Restart Manager asking the app to close so it can
/// replace the app's files. The interface framework does not pass these on, so the window is subclassed. Nothing here ever shows a dialog: Windows gives a program a few seconds
/// to answer, and a question nobody can see in time is a program that gets ended mid-write.
/// </summary>
internal sealed class EndSessionHook : IDisposable
{
    private const uint WmQueryEndSession = 0x0011, WmEndSession = 0x0016, WmNcDestroy = 0x0082;
    /// <summary>ENDSESSION_CLOSEAPP: the app is asked to close because an installer needs its files, not because the person is signing out.</summary>
    private const long EndSessionCloseApp = 0x00000001;
    private static readonly UIntPtr SubclassId = new(0x54574553);

    private readonly IntPtr window;
    private readonly Func<bool, string?> refuse;
    private readonly Action<bool> ended;
    // Windows keeps calling this for as long as the window exists, so the delegate is kept here and never collected before the subclass is removed.
    private readonly SubclassProc procedure;
    private bool attached, blocking;

    /// <param name="window">The main window's handle.</param>
    /// <param name="refuse">Asked when Windows asks whether the session may end; true when the question comes from Restart Manager. Returns why the app cannot close right now (shown to Restart Manager), or null when it can.</param>
    /// <param name="ended">The session is ending for real: save, stop everything, let go of every file. Takes whether it is Restart Manager that asked.</param>
    public EndSessionHook(IntPtr window, Func<bool, string?> refuse, Action<bool> ended)
    {
        this.window = window; this.refuse = refuse; this.ended = ended;
        procedure = Process;
        attached = SetWindowSubclass(window, procedure, SubclassId, UIntPtr.Zero);
    }

    private IntPtr Process(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        switch (message)
        {
            case WmQueryEndSession:
            {
                var closeApp = (lParam.ToInt64() & EndSessionCloseApp) != 0;
                string? reason = null;
                // A failure while deciding must never keep Windows (or an installer) waiting: say yes.
                try { reason = refuse(closeApp); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
                if (reason is not null)
                {
                    // Restart Manager reports the app as busy instead of closing it in the middle of an install, a fix or a cleanup.
                    try { ShutdownBlockReasonCreate(handle, reason); blocking = true; } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
                    return IntPtr.Zero;
                }
                Unblock(handle);
                return new IntPtr(1);
            }
            case WmEndSession:
                if (wParam != IntPtr.Zero)
                {
                    try { ended((lParam.ToInt64() & EndSessionCloseApp) != 0); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
                }
                else
                {
                    // Called off: nothing was stopped for it, so there is nothing to undo; the reason shown to Windows goes.
                    Unblock(handle);
                }
                return IntPtr.Zero;
            case WmNcDestroy:
                Remove();
                break;
        }
        return DefSubclassProc(handle, message, wParam, lParam);
    }

    private void Unblock(IntPtr handle)
    {
        if (!blocking) return;
        blocking = false;
        try { ShutdownBlockReasonDestroy(handle); } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    private void Remove()
    {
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr window);
}
