using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>
/// The private pipe between TidyWindow and its administrator helper, and the way the helper is started. Every elevated feature uses the
/// same arrangement: the app makes a pipe with a random name that only this account (and administrators, who approve the prompt) can open,
/// starts the helper through the Windows permission prompt, and the helper connects back by name and checks that the pipe belongs to the
/// account it was started for. Messages are JSON lines; a line longer than <see cref="MaxLineLength"/> ends the conversation instead of
/// being buffered.
/// </summary>
public static class HelperPipe
{
    /// <summary>The most characters one message may have. Startup items carry a shortcut (a few MiB of base64 at most) or a task definition, nothing larger.</summary>
    public const int MaxLineLength = 16 * 1024 * 1024;

    /// <summary>How long the helper waits for the app's pipe. The app creates the pipe before it starts the helper, so this only covers a slow start.</summary>
    public const int ConnectTimeout = 15000;

    /// <summary>A pipe name nobody can guess ahead of time.</summary>
    public static string NewName(string area) => "tidywindow-" + area + "-" + Guid.NewGuid().ToString("N");

    /// <summary>The app side: one pipe for one helper, in this account's name, that no other ordinary account can open.</summary>
    public static NamedPipeServerStream CreateServer(string name)
    {
        if (OperatingSystem.IsWindows()) return CreateWindowsServer(name);
        return new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreateWindowsServer(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The current account has no security identifier.");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        // The helper runs as whoever approved the prompt: this account, or another administrator when this account is not one.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.SetOwner(user);
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    /// <summary>The helper side: connects to the app's pipe and refuses one made by another account.</summary>
    /// <exception cref="TimeoutException">The pipe did not accept the connection in time.</exception>
    /// <exception cref="IOException">The pipe is gone or broken.</exception>
    /// <exception cref="UnauthorizedAccessException">The pipe belongs to another account.</exception>
    public static async Task<NamedPipeClientStream> ConnectAsync(string name, int timeout = ConnectTimeout, CancellationToken cancellationToken = default)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (OperatingSystem.IsWindows()) CheckOwner(pipe);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>Like <see cref="ConnectAsync"/>, but answers null instead of throwing when the pipe cannot be used; a helper then simply exits.</summary>
    public static async Task<NamedPipeClientStream?> TryConnectAsync(string name, int timeout = ConnectTimeout)
    {
        try { return await ConnectAsync(name, timeout).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static void CheckOwner(NamedPipeClientStream pipe)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is not null && identity.User is { } user && owner.Equals(user)) return;
        // An administrator who approved the prompt for another account's TidyWindow is talking to that account's pipe. The helper is bound
        // by the same catalog rules whoever is on the other end, so the only thing refused is a pipe that no account made.
        if (owner is not null && owner.IsAccountSid() && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return;
        throw new UnauthorizedAccessException("The pipe does not belong to the account that started the helper.");
    }

    /// <summary>Starts the helper through the Windows permission prompt. The returned task completes when the helper exits.</summary>
    /// <exception cref="OperationCanceledException">The person declined the prompt.</exception>
    /// <exception cref="IOException">The helper is missing from this installation, or Windows would not start it (a policy that blocks it, a damaged file).</exception>
    public static Task LaunchElevated(string helperPath, string command, params string[] arguments)
    {
        if (!File.Exists(helperPath)) throw new FileNotFoundException("The administrator helper is missing from this installation.", helperPath);
        var info = new ProcessStartInfo(helperPath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(helperPath) ?? ""
        };
        info.ArgumentList.Add(command);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // Counted until the helper has really ended, so closing the app waits for it to let go of its files instead of leaving it behind. It is not tied to this
        // process's job: a helper started through the permission prompt runs with more rights than this process has, so only the helper itself can end it.
        var lease = ChildProcesses.Begin();
        Process? process;
        try { process = Process.Start(info); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { lease.Dispose(); throw new OperationCanceledException("Administrator permission was declined."); }
        catch (Win32Exception ex) { lease.Dispose(); throw new IOException("The administrator helper could not be started: " + ex.Message, ex); }
        catch { lease.Dispose(); throw; }
        if (process is null) { lease.Dispose(); throw new IOException("The administrator helper could not be started."); }
        return WaitForExitAsync(process, lease);
    }

    /// <summary>Completes when the helper has ended, then lets go of it and of its lease. The lease goes in every case, so the count can never stay up for a helper that is gone.</summary>
    private static async Task WaitForExitAsync(Process process, IDisposable lease)
    {
        try { await process.WaitForExitAsync().ConfigureAwait(false); }
        // A helper that cannot be waited on any more is gone as far as anyone can tell; the launch task still ends, as it always did.
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        finally
        {
            try { process.Dispose(); } finally { lease.Dispose(); }
        }
    }

    /// <summary>
    /// Waits until the helper connects (true) or the launch ends first (false: it was declined, failed, or the helper exited early). Whichever side loses is not left behind
    /// unobserved: the wait for a connection is cancelled, so closing the pipe afterwards cannot fault it, and a failed launch stays readable on <paramref name="launched"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException">The caller cancelled while waiting for the connection.</exception>
    public static async Task<bool> ConnectedFirstAsync(NamedPipeServerStream server, Task launched, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connecting = server.WaitForConnectionAsync(stop.Token).ObserveFaults();
        _ = launched.ObserveFaults();
        if (await Task.WhenAny(connecting, launched).ConfigureAwait(false) == connecting)
        {
            await connecting.ConfigureAwait(false);
            return true;
        }
        stop.Cancel();
        return false;
    }

    /// <summary>True when a launch task ended because the person declined the permission prompt, however the launcher reported it.</summary>
    public static bool WasDeclined(Task launched) =>
        launched.IsCanceled || (launched.IsFaulted && launched.Exception?.GetBaseException() is OperationCanceledException);

    private const uint Synchronize = 0x00100000;
    private const uint CtrlCloseEvent = 2, CtrlLogoffEvent = 5, CtrlShutdownEvent = 6;
    private const int InvalidParameter = 87;
    private static readonly object ConsoleGate = new();
    private static readonly CancellationTokenSource ConsoleExitSource = new();
    // Kept in a static so the garbage collector can never free the callback while Windows still holds it.
    private static ConsoleHandler? consoleHandler;

    private delegate bool ConsoleHandler(uint kind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleHandler handler, [MarshalAs(UnmanagedType.Bool)] bool add);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    /// <summary>Completes (is cancelled) when Windows is closing this program's console, signing the person out or shutting down; see <see cref="InstallConsoleExitHandler"/>.</summary>
    public static CancellationToken ConsoleExit => ConsoleExitSource.Token;

    /// <summary>
    /// Has <paramref name="onExit"/> run when Windows is about to end this program because its console is closing, the person is signing out, or the PC is shutting down
    /// (which is also what Restart Manager does to a program an installer needs to replace). <see cref="ConsoleExit"/> is cancelled first, so work that watches it stops.
    /// Windows ends the program the moment the handler returns, so the handler stays a few seconds, which lets the program finish and exit by itself.
    /// </summary>
    public static void InstallConsoleExitHandler(Action onExit)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (ConsoleGate)
        {
            if (consoleHandler is not null) return;
            consoleHandler = kind =>
            {
                if (kind is not (CtrlCloseEvent or CtrlLogoffEvent or CtrlShutdownEvent)) return false;
                try { ConsoleExitSource.Cancel(); onExit(); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* Nothing may stop the exit. */ }
                // Windows allows about five seconds before it ends the program anyway; the program usually has exited by itself well before this ends.
                Thread.Sleep(4000);
                return true;
            };
            if (!SetConsoleCtrlHandler(consoleHandler, true)) consoleHandler = null;
        }
    }

    /// <summary>
    /// Runs <paramref name="onParentExited"/> when the process that made this pipe (TidyWindow) ends, however it ends. The helper is told by Windows itself, not by the
    /// pipe: a program the app started beside it can inherit the pipe's handle and keep it open, so the pipe alone may never report that the app is gone. Which process
    /// made the pipe is read from the pipe handle, so nothing in the conversation has to say. A helper running with administrator rights is allowed to watch
    /// an ordinary program. Dispose the result to stop watching; it does nothing off Windows.
    /// </summary>
    public static IDisposable WatchParentExit(NamedPipeClientStream pipe, Action onParentExited)
    {
        if (!OperatingSystem.IsWindows()) return NoWatch.Instance;
        try { if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server)) return WatchProcessExit((int)server, onParentExited); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException) { }
        return NoWatch.Instance;
    }

    /// <summary>
    /// Runs <paramref name="onExited"/> once the process with this id has ended, on a thread-pool thread; at once when it is already gone. A process that cannot be
    /// watched (Windows refuses) is not reported as ended. Dispose the result to stop watching.
    /// </summary>
    public static IDisposable WatchProcessExit(int processId, Action onExited)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0) return NoWatch.Instance;
        var handle = OpenProcess(Synchronize, false, (uint)processId);
        if (handle == IntPtr.Zero)
        {
            if (Marshal.GetLastWin32Error() == InvalidParameter) ThreadPool.QueueUserWorkItem(_ => Notify(onExited));
            return NoWatch.Instance;
        }
        return new ProcessWatch(handle, onExited);
    }

    private static void Notify(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* A watcher must never take the helper down by itself. */ }
    }

    private sealed class NoWatch : IDisposable
    {
        public static readonly NoWatch Instance = new();
        public void Dispose() { }
    }

    /// <summary>A process handle the thread pool can wait on.</summary>
    private sealed class ProcessWait : WaitHandle
    {
        public ProcessWait(IntPtr handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    private sealed class ProcessWatch : IDisposable
    {
        private readonly ProcessWait wait;
        private readonly RegisteredWaitHandle registration;
        private int disposed;

        public ProcessWatch(IntPtr handle, Action onExited)
        {
            wait = new ProcessWait(handle);
            registration = ThreadPool.RegisterWaitForSingleObject(wait, (_, _) => Notify(onExited), null, Timeout.Infinite, executeOnlyOnce: true);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            // The handle is closed only once the pool has stopped waiting on it. The wait is bounded because this may be called from the very callback being unregistered.
            using var done = new ManualResetEvent(false);
            if (registration.Unregister(done)) done.WaitOne(1000);
            wait.Dispose();
        }
    }
}

/// <summary>
/// Everything that tells a helper to stop, in one token: the app that started it ending (however it ends) and Windows closing the helper's console or shutting down.
/// A helper makes one when it connects and passes <see cref="Token"/> to whatever it is waiting on or running.
/// </summary>
public sealed class HelperLifetime : IDisposable
{
    private readonly CancellationTokenSource source = new();
    private readonly CancellationTokenRegistration console;
    private readonly IDisposable watch;

    public HelperLifetime(NamedPipeClientStream pipe)
    {
        console = HelperPipe.ConsoleExit.Register(Stop);
        watch = HelperPipe.WatchParentExit(pipe, Stop);
    }

    /// <summary>Cancelled when the helper should stop what it is doing and leave.</summary>
    public CancellationToken Token => source.Token;

    private void Stop()
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        watch.Dispose();
        console.Dispose();
        source.Dispose();
    }
}

/// <summary>
/// Reads one JSON line at a time from a pipe, with a ceiling on how long a line may be. A reader without a ceiling would hold whatever the
/// other side sends, so a damaged or hostile message could make the helper or the app keep hundreds of megabytes in memory.
/// </summary>
public sealed class PipeLineReader(Stream stream, int maxLength = HelperPipe.MaxLineLength)
{
    private readonly byte[] bytes = new byte[8192];
    private readonly char[] chars = new char[Encoding.UTF8.GetMaxCharCount(8192)];
    private readonly Decoder decoder = new UTF8Encoding(false).GetDecoder();
    private readonly StringBuilder line = new();
    private int start, count;

    /// <returns>The next line without its line ending, or null once the other side has closed the pipe.</returns>
    /// <exception cref="IOException">The pipe broke, or a line went past the ceiling.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (TakeLine(out var done)) return done;
            var read = await stream.ReadAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) return Flush();
            Decode(read);
        }
    }

    /// <returns>The next line without its line ending, or null once the other side has closed the pipe.</returns>
    /// <exception cref="IOException">The pipe broke, or a line went past the ceiling.</exception>
    public string? ReadLine()
    {
        while (true)
        {
            if (TakeLine(out var done)) return done;
            var read = stream.Read(bytes, 0, bytes.Length);
            if (read == 0) return Flush();
            Decode(read);
        }
    }

    private void Decode(int read)
    {
        count = decoder.GetChars(bytes, 0, read, chars, 0);
        start = 0;
    }

    private bool TakeLine(out string? result)
    {
        while (start < count)
        {
            var c = chars[start++];
            if (c == '\n')
            {
                if (line.Length > 0 && line[^1] == '\r') line.Length--;
                result = line.ToString();
                line.Clear();
                return true;
            }
            line.Append(c);
            if (line.Length > maxLength)
            {
                line.Clear();
                throw new IOException("A message on the pipe was too long to be read.");
            }
        }
        result = null;
        return false;
    }

    private string? Flush()
    {
        if (line.Length == 0) return null;
        var text = line.ToString();
        line.Clear();
        return text;
    }
}
