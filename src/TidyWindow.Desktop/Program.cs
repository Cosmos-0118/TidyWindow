using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The entry point, written by hand (instead of the XAML-generated one) so a second launch can hand over to the window that is already open and quit,
/// before it spends any time creating a window of its own.
/// </summary>
public static class Program
{
    // A development build has its own key, so running it never hands over to an installed copy of the app (or the other way round).
#if DEBUG
    private const string InstanceKey = "TidyWindow.Next.Debug";
#else
    private const string InstanceKey = "TidyWindow.Next";
#endif

    /// <summary>The splash covering the window that is opening, or null when there is none. The app dismisses it once its first frame is drawn.</summary>
    internal static NativeSplash? Splash { get; private set; }

    // How long a new launch waits for the open window to take over. If that window is stuck, the new one starts instead of doing nothing.
    private static readonly TimeSpan HandOverWait = TimeSpan.FromSeconds(8);

    // WinUI needs the thread that runs the interface to be single-threaded. The generated entry point has this attribute, and without it
    // the app starts but fails at random moments within seconds, with a native error that nothing in the app can catch or log.
    [STAThread]
    private static void Main()
    {
        // The one thing done earlier: reading which language to speak, so that the refusal below is in it.
        LocalizationEngine.Initialize();
        // First of all, before anything is read, started or registered: see AppElevation for why.
        if (AppElevation.IsElevated())
        {
            MessageBoxW(IntPtr.Zero, L.Get("startup.elevation_refusal"), "TidyWindow", 0x40 /* MB_ICONINFORMATION */);
            return;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (HandedOverToRunningInstance()) return;
        // Before anything slow: the splash is on screen while the interface framework and the main window are still being set up.
        Splash = NativeSplash.Start();

        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App();
        });
    }

    // Whether this process holds the single-instance key, and whether it has given it up. A copy that is closing gives the key up first thing, so a launch that comes
    // in while it finishes (which can take seconds) finds no owner and becomes one, instead of being handed to a window that is on its way out and silently dropped.
    private static volatile bool ownsInstanceKey;
    private static int instanceKeyReleased;

    /// <summary>How long a launch waits before it tries to take the key again, after the copy it was handed to turned out to be gone.</summary>
    private static readonly TimeSpan TakeOverRetry = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Lets go of this process's single-instance key, so a launch that arrives from now on starts a window of its own instead of being redirected to this one while it closes.
    /// Safe to call more than once, from any thread, and when this process never owned the key.
    /// </summary>
    internal static void UnregisterInstanceKey()
    {
        if (!ownsInstanceKey || Interlocked.Exchange(ref instanceKeyReleased, 1) == 1) return;
        try { AppInstance.GetCurrent().UnregisterKey(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private static void Own(AppInstance owner)
    {
        ownsInstanceKey = true;
        // Raised on a background thread whenever a later launch is handed to this one.
        owner.Activated += (_, _) => App.ShowRunningWindow();
    }

    private enum HandOver { Done, Failed, GaveUp }

    /// <summary>True when another TidyWindow already owns this user's key and has taken over this launch. Otherwise this process becomes the owner.</summary>
    private static bool HandedOverToRunningInstance()
    {
        AppInstance owner;
        try { owner = AppInstance.FindOrRegisterForKey(InstanceKey); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { return false; }

        if (owner.IsCurrent)
        {
            Own(owner);
            return false;
        }

        try
        {
            // The new process was just started by the person, so it may give the open window the right to come to the front.
            AllowSetForegroundWindow((uint)owner.ProcessId);
            var args = AppInstance.GetCurrent().GetActivatedEventArgs();
            var result = Redirect(owner, args);
            if (result != HandOver.Failed) return result == HandOver.Done;
            // The open copy could not take the launch at once. If it was closing, it has let go of the key by now: take it, so this process is the one that stays,
            // instead of running without the key and leaving the next launch to find nobody.
            Thread.Sleep(TakeOverRetry);
            var next = AppInstance.FindOrRegisterForKey(InstanceKey);
            if (next.IsCurrent) { Own(next); return false; }
            // Another copy took the key in the meantime; it is the one to hand over to.
            return Redirect(next, args) == HandOver.Done;
        }
        // The open copy could not be reached (for example it runs with different rights), so this launch carries on rather than silently doing nothing.
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException) { return false; }
    }

    private static HandOver Redirect(AppInstance owner, AppActivationArguments args)
    {
        var done = new ManualResetEventSlim();
        var handedOver = false; var failed = false; var gaveUp = 0;
        // The call must not run on this thread: waiting on it here would block the message loop the hand-over needs.
        Task.Run(async () =>
        {
            try { await owner.RedirectActivationToAsync(args); handedOver = true; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException) { failed = true; }
            finally { done.Set(); }
            // Answered only after this launch stopped waiting: the open window has come forward, so this copy must not also open one.
            if (handedOver && Interlocked.CompareExchange(ref gaveUp, 0, 0) == 1) App.HandedOverLate();
        });
        if (done.Wait(HandOverWait)) return handedOver ? HandOver.Done : failed ? HandOver.Failed : HandOver.GaveUp;
        Interlocked.Exchange(ref gaveUp, 1);
        // Settled in the moment between the wait running out and this line: that still counts as handed over.
        return done.IsSet && handedOver ? HandOver.Done : HandOver.GaveUp;
    }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
