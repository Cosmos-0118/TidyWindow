using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public partial class App : Application
{
    private Window? window;
    // Kept so a Windows shutdown or an installer closing the app can remove its marker: the process is ended right after, and the marker would then be reported as a crash.
    private SessionGuard? sessionGuard;
    private static readonly string LogFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Logs");
    private readonly ActivityLog log = new(LogFolder);
    public App()
    {
        NativeCrashRecorder.Install(LogFolder);
        NativeCrashRecorder.MarkUiThread();
        InitializeComponent();
        // A crash in Windows or the runtime ends the process before any handler below can write, so a copy that vanished is noticed on the next start.
        sessionGuard = new SessionGuard(Path.Combine(LogFolder, "sessions"), log);
        sessionGuard.Begin();
        // with it, because a report rarely says which they were.
        // Crash file: once ActivityLog can write one, hand it the full text here and keep this entry as the pointer to it.
        UnhandledException += (_, e) => log.WriteCrash("TidyWindow hit an unexpected error", Describe(e.Exception?.ToString() ?? e.Message));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.WriteCrash("TidyWindow stopped unexpectedly", Describe(e.ExceptionObject.ToString()));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // Cancellation of abandoned work is expected and not worth recording.
            if (!e.Exception.Flatten().InnerExceptions.All(x => x is OperationCanceledException))
                log.Write(ActivityLevel.Error, ActivityArea.App, "A background task failed", e.Exception.ToString());
            e.SetObserved();
        };
    }

    /// <summary>A failure's detail behind the app's version and the Windows build.</summary>
    private static string Describe(string? detail) => $"TidyWindow {AppUpdateService.ReadCurrentVersion()} on {RuntimeInformation.OSDescription}\n{detail}";

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            NativeCrashRecorder.Install(LogFolder);
            // The chosen theme goes into the app's resources before any window exists, so the first frame is already in it.
            ThemeEngine.Apply(AppearanceSettings.Resolve(new AppearanceSettings(AppearanceSettings.DefaultPath).Load(), SystemUi.Settings), null);
            LocalizationEngine.Attach(DispatcherQueue.GetForCurrentThread());
            var main = new MainWindow(log);
            window = main;
            bool showNow;
            lock (ShowGate) { interfaceQueue = main.DispatcherQueue; showNow = pendingShow; pendingShow = false; }
            main.Activate();
            // A second launch was handed to this copy while its window was still being made: bring it forward now that it exists.
            if (showNow) ShowRunningWindow();
            // Its visible edges (not its invisible resize borders) are made to cover exactly what the splash covers.
            main.AlignVisibleFrameTo(StartupFrame.Rect);
            Program.Splash?.KeepAbove(main.Handle);
            // The splash fades out only once the window has drawn its first frames, so what it reveals is finished, not still arriving.
            await main.FirstFrame.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException) { }
        catch (Exception ex)
        {
            // An exception leaving here ends the process with no usable record; and a launch that could not make its window has nothing to keep open.
            log.WriteCrash("TidyWindow could not open its window", Describe(ex.ToString()));
            if (window is null) Exit();
        }
        finally
        {
            // Whatever happened above, the window must not stay hidden: it is shown (still under the splash) and then the splash fades away.
            if (window is MainWindow main)
            {
                Program.Splash?.KeepAbove(main.Handle);
                main.Uncloak();
            }
            Program.Splash?.Dismiss();
            // After the window is on screen and the splash is leaving, so the Windows permission prompt (when the person chose to be asked once at launch) never appears over a half-drawn window.
            if (window is MainWindow opened) opened.BeginStartupElevationIfEnabled();
        }
    }

    private static DispatcherQueue? interfaceQueue;
    private static readonly object ShowGate = new();
    private static bool pendingShow;

    /// <summary>
    /// Brings the open window forward, restoring it first if it was minimized. Safe to call from any thread. A launch handed over before the window exists is not lost:
    /// it is remembered, and the window is brought forward the moment it has been made.
    /// </summary>
    internal static void ShowRunningWindow()
    {
        DispatcherQueue? queue;
        lock (ShowGate)
        {
            queue = interfaceQueue;
            if (queue is null) { pendingShow = true; return; }
        }
        queue.TryEnqueue(() =>
        {
            if (Current is not App { window: { } open } || open is MainWindow { IsClosing: true }) return;
            if (open.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
            open.AppWindow.Show();
            open.Activate();
            SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(open));
        });
    }

    /// <summary>
    /// Marks this run as closed properly before the process is ended by Windows (a shutdown, or an installer replacing the app). Without it the marker is left behind and the next
    /// start reports "TidyWindow closed unexpectedly last time" for what was an ordinary update or restart.
    /// </summary>
    internal static void EndSessionCleanly() => (Current as App)?.sessionGuard?.End();

    /// <summary>
    /// Called when the copy already open took this launch over only after this process had given up waiting on it and started a window of
    /// its own. That copy has been brought forward, so before this window is on screen the process ends; once it is up it stays, since the
    /// person may already be using it, and the overlap is noted in Logs.
    /// </summary>
    internal static void HandedOverLate()
    {
        if (interfaceQueue is not { } queue) { Environment.Exit(0); return; }
        queue.TryEnqueue(() => (Current as App)?.log.Write(ActivityLevel.Warning, ActivityArea.App, "Two TidyWindow windows are open",
            "The window that was already open took too long to answer, so this one opened as well. Close the one you are not using."));
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
