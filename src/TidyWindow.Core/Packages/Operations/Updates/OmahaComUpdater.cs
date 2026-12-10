using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TidyWindow.Next.Core;

/// <summary>What Omaha's on-demand interface (<c>IAppWeb.currentState</c>) says about one app right now.</summary>
/// <param name="Value">A <c>CurrentState</c> value (see <see cref="OmahaComUpdater"/>).</param>
public sealed record OmahaState(int Value, string AvailableVersion = "", long BytesDownloaded = 0, long TotalBytes = 0, int InstallProgress = 0, int ErrorCode = 0, string Message = "");

/// <summary>One installed app inside an Omaha updater's app bundle (<c>IAppBundleWeb</c>). Replaceable in tests. Disposing releases every COM object.</summary>
public interface IOmahaBundle : IDisposable
{
    /// <summary>Asks the updater to check for a newer version of the app, bypassing its own schedule.</summary>
    void CheckForUpdate();
    /// <summary>Starts downloading and installing the update that <see cref="CheckForUpdate"/> found.</summary>
    void Install();
    OmahaState State();
}

/// <summary>
/// Updates a Chromium browser through Omaha's on-demand COM interface: the mechanism <c>chrome://settings/help</c> uses. The updater's own service does the work
/// (no administrator prompt for a PC-wide browser), and, unlike the updater's command line, it does not wait for the scheduler's cooldown. The command line stays
/// the way back when the interface is not there (<see cref="RunAsync"/> returns null).
/// </summary>
public static class OmahaComUpdater
{
    // google_update_idl.idl CurrentState.
    internal const int Init = 1, WaitingToCheck = 2, Checking = 3, UpdateAvailable = 4, WaitingToDownload = 5, RetryingDownload = 6, Downloading = 7,
        DownloadComplete = 8, Extracting = 9, ApplyingPatch = 10, ReadyToInstall = 11, WaitingToInstall = 12, Installing = 13, InstallComplete = 14, Paused = 15, NoUpdate = 16, Error = 17;

    /// <summary>
    /// Checks for, downloads and installs the update, reporting progress as notices. Null when the interface cannot be used (not registered, the app not known to that
    /// updater, not Windows): nothing was installed and the caller runs the updater's command line instead. Otherwise the result is final: 0 for an installed update or
    /// none being offered, the updater's own error code when it failed.
    /// </summary>
    /// <param name="open">Opens the app's bundle. Runs on the worker thread; any exception means the interface is unavailable.</param>
    public static Task<CommandResult?> RunAsync(Func<IOmahaBundle> open, TimeSpan timeout, TimeSpan poll, IProgress<CommandOutput>? progress, CancellationToken token) =>
        OnStaThread(() => Run(open, timeout, poll, progress, token));

    // The interface lives in the updater's own process and is called through COM proxies: a single-threaded apartment is what Chrome itself uses.
    private static Task<T> OnStaThread<T>(Func<T> work)
    {
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => { try { source.SetResult(work()); } catch (OperationCanceledException) { source.SetCanceled(); } catch (Exception ex) { source.SetException(ex); } }) { IsBackground = true, Name = "Omaha COM" };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return source.Task;
    }

    /// <summary>ERROR_SERVICE_DISABLED: the updater's Windows service (Google Update, GoogleUpdater, Edge Update, Brave Update) is set to Disabled, so nothing can start it, not even through COM.</summary>
    public const int ServiceDisabled = unchecked((int)0x80070422);

    private static readonly System.Text.RegularExpressions.Regex DisabledText = new(@"(?<![0-9A-Fa-f])(?:0x)?80070422(?![0-9A-Fa-f])", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>True when an exception, or one inside it, carries ERROR_SERVICE_DISABLED.</summary>
    public static bool IsServiceDisabled(Exception? exception)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException) if (inner.HResult == ServiceDisabled) return true;
        return false;
    }

    /// <summary>
    /// True when the updater said its service is disabled: through COM, as the error code, or on its command line, which prints it (<c>CoCreateInstance failed: {…}: 80070422</c>) and still exits 0.
    /// Nothing was installed, so what the updater returns is not the answer to "is it still working".
    /// </summary>
    public static bool IsServiceDisabled(CommandResult result) => result.ExitCode == ServiceDisabled || DisabledText.IsMatch(result.Output + "\n" + result.Error);

    private static string Line(string verb, string version, int? percent) => $"{verb}{(version.Length > 0 ? " " + version : "")}{(percent is { } p ? $" ({p}%)" : "")}…";

    private static CommandResult? Run(Func<IOmahaBundle> open, TimeSpan timeout, TimeSpan poll, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        var lines = new List<string>();
        void Say(string line)
        {
            if (lines.Count > 0 && lines[^1] == line) return;
            lines.Add(line);
            try { progress?.Report(new(line, CommandOutputKind.Notice)); } catch { /* A display failure must not stop the update. */ }
        }
        string Output(string? last = null) => string.Join("\n", last is null ? lines : [.. lines, last]);

        IOmahaBundle bundle;
        // A disabled service is an answer, not a missing interface: the command line goes through the same service and would fail the same way, so it is reported instead of falling back to it.
        CommandResult Disabled() => new(ServiceDisabled, Output(), "The updater's Windows service is disabled (0x80070422).");
        try { bundle = open(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return IsServiceDisabled(ex) ? Disabled() : null; }
        using (bundle)
        {
            try { Say("Checking for updates…"); bundle.CheckForUpdate(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return IsServiceDisabled(ex) ? Disabled() : null; }
            var installing = false;
            while (true)
            {
                if (limit.IsCancellationRequested)
                {
                    token.ThrowIfCancellationRequested();
                    return new(1, Output(), $"The updater did not finish within {timeout.TotalMinutes:0} minutes.");
                }
                OmahaState state;
                try { state = bundle.State(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { return new(ex.HResult != 0 ? ex.HResult : 1, Output(), "The updater stopped answering: " + ex.Message); }
                var version = state.AvailableVersion;
                switch (state.Value)
                {
                    case Init or WaitingToCheck or Checking: Say("Checking for updates…"); break;
                    case UpdateAvailable when !installing:
                        installing = true;
                        Say(version.Length > 0 ? $"Update {version} found." : "An update was found.");
                        try { bundle.Install(); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { return new(ex.HResult != 0 ? ex.HResult : 1, Output(), "The updater would not start the update: " + ex.Message); }
                        break;
                    case WaitingToDownload or RetryingDownload or Downloading:
                        Say(Line("Downloading", version, state.TotalBytes is > 0 and < uint.MaxValue ? (int)Math.Clamp(state.BytesDownloaded * 100 / state.TotalBytes, 0, 100) : null));
                        break;
                    case DownloadComplete or Extracting or ApplyingPatch or ReadyToInstall or WaitingToInstall or Installing:
                        Say(Line("Installing", version, state.InstallProgress > 0 ? Math.Clamp(state.InstallProgress, 0, 100) : null));
                        break;
                    case InstallComplete:
                        var installed = $"The update{(state.AvailableVersion.Length > 0 ? " to " + state.AvailableVersion : "")} was installed.";
                        Say(installed);
                        return new(0, Output(), "");
                    case NoUpdate:
                        Say("The updater reports that no update is available for this PC and release channel yet.");
                        return new CommandResult(0, Output(), "") { NoUpdateOffered = true };
                    case Error:
                        var code = state.ErrorCode != 0 ? state.ErrorCode : 1;
                        return new(code, Output(), $"{(state.Message.Length > 0 ? state.Message : "The updater reported an error.")} (0x{unchecked((uint)code):X8})");
                }
                if (limit.Token.WaitHandle.WaitOne(poll)) continue;
            }
        }
    }

    /// <summary>Opens the updater registered as <paramref name="progId"/> (for example <c>GoogleUpdate.Update3WebMachine</c>) on the app with this Omaha application id.</summary>
    public static IOmahaBundle OpenBundle(string progId, string appId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Omaha is a Windows updater.");
        return ComBundle.Open(progId, appId);
    }

    [SupportedOSPlatform("windows")]
    private sealed class ComBundle : IOmahaBundle
    {
        private object? session, bundle;
        private bool disposed;

        public static ComBundle Open(string progId, string appId)
        {
            var type = Type.GetTypeFromProgID(progId) ?? throw new InvalidOperationException(progId + " is not registered.");
            var result = new ComBundle();
            try
            {
                result.session = Activator.CreateInstance(type);
                dynamic web = result.session!;
                result.bundle = web.createAppBundleWeb();
                dynamic made = result.bundle!;
                made.initialize();
                made.createInstalledApp(appId);
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        public void CheckForUpdate() { dynamic made = bundle!; made.checkForUpdate(); }
        public void Install() { dynamic made = bundle!; made.install(); }

        public OmahaState State()
        {
            dynamic made = bundle!;
            object? app = null, current = null;
            try
            {
                app = made.appWeb(0);
                dynamic web = app!;
                current = web.currentState;
                dynamic state = current!;
                return new(Convert.ToInt32((object)state.stateValue), Convert.ToString((object)state.availableVersion) ?? "", Convert.ToInt64((object)state.bytesDownloaded), Convert.ToInt64((object)state.totalBytesToDownload),
                    Convert.ToInt32((object)state.installProgress), Convert.ToInt32((object)state.errorCode), Convert.ToString((object)state.completionMessage) ?? "");
            }
            finally { Release(current); Release(app); }
        }

        private static void Release(object? com) { if (com is not null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com); }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Release(bundle); Release(session);
        }
    }
}
