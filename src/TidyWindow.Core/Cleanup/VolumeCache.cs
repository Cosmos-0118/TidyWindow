using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TidyWindow.Next.Core;

/// <summary>How one Windows Disk Cleanup handler's turn ended.</summary>
public enum VolumeCacheStatus
{
    /// <summary>The handler measured or cleaned what it holds.</summary>
    Ok,
    /// <summary>The handler reports nothing to clean on this drive.</summary>
    NothingToClean,
    /// <summary>This Windows has no such handler, or it cannot be started the direct way; the caller can fall back to Disk Cleanup itself.</summary>
    Unavailable,
    /// <summary>The handler did no work for the whole stall limit and its worker was ended.</summary>
    Stalled,
    /// <summary>The handler ran past its time limit and its worker was ended.</summary>
    TimedOut,
    /// <summary>A stop was requested; the handler was asked to stop and whatever it removed stays removed.</summary>
    Cancelled,
    /// <summary>The handler, or its worker, reported an error. See the detail.</summary>
    Failed
}

/// <summary>A running tally from a handler that is cleaning.</summary>
public sealed record VolumeCacheProgress(long SpaceFreed, long SpaceToFree, string? Status);

/// <summary>What a handler found (<paramref name="SpaceUsed"/>) and removed (<paramref name="FreedBytes"/>, as the handler itself counted it).</summary>
public sealed record VolumeCacheResult(VolumeCacheStatus Status, long SpaceUsed, long FreedBytes, string? Detail = null);

/// <summary>One line on the pipe between the app and a volume cache worker.</summary>
public sealed record VolumeCacheMessage(string Kind, VolumeCacheProgress? Progress = null, VolumeCacheResult? Result = null);

[ComImport, Guid("6E793361-73C6-11D0-8469-00AA00442901"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCacheCallBack
{
    [PreserveSig] int ScanProgress(ulong dwlSpaceUsed, uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszStatus);
    [PreserveSig] int PurgeProgress(ulong dwlSpaceFreed, ulong dwlSpaceToFree, uint dwFlags, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszStatus);
}

[ComImport, Guid("8FCE5227-04DA-11d1-A004-00805F8ABE06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCache
{
    [PreserveSig] int Initialize(IntPtr hkRegKey, [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume, out IntPtr ppwszDisplayName, out IntPtr ppwszDescription, ref uint pdwFlags);
    [PreserveSig] int GetSpaceUsed(out ulong pdwlSpaceUsed, IEmptyVolumeCacheCallBack? picb);
    [PreserveSig] int Purge(ulong dwlSpaceToFree, IEmptyVolumeCacheCallBack? picb);
    [PreserveSig] int ShowProperties(IntPtr hwnd);
    [PreserveSig] int Deactivate(out uint pdwFlags);
}

/// <summary>A COM interface does not inherit its base's slots in this interop, so every method of <see cref="IEmptyVolumeCache"/> is repeated, in order, before the new one.</summary>
[ComImport, Guid("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCache2
{
    [PreserveSig] int Initialize(IntPtr hkRegKey, [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume, out IntPtr ppwszDisplayName, out IntPtr ppwszDescription, ref uint pdwFlags);
    [PreserveSig] int GetSpaceUsed(out ulong pdwlSpaceUsed, IEmptyVolumeCacheCallBack? picb);
    [PreserveSig] int Purge(ulong dwlSpaceToFree, IEmptyVolumeCacheCallBack? picb);
    [PreserveSig] int ShowProperties(IntPtr hwnd);
    [PreserveSig] int Deactivate(out uint pdwFlags);
    [PreserveSig] int InitializeEx(IntPtr hkRegKey, [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume, [MarshalAs(UnmanagedType.LPWStr)] string pcwszKeyName, out IntPtr ppwszDisplayName, out IntPtr ppwszDescription, out IntPtr ppwszBtnText, ref uint pdwFlags);
}

/// <summary>
/// Asks one of Windows' Disk Cleanup handlers (the <c>IEmptyVolumeCache</c> COM objects listed under VolumeCaches in the registry) to measure or clean, directly, with
/// none of cleanmgr.exe's window, drive sweep or registry flags. Runs on a thread of its own, in a single-threaded apartment, as the handlers expect.
/// Nothing is asked of the person: the handlers are told the consent has been obtained (<c>EVCF_USERCONSENTOBTAINED</c>), which is the caller's job to have got.
/// </summary>
internal static class VolumeCacheComRunner
{
    private const int SFalse = 1;
    private const int EAbort = unchecked((int)0x80004004), NoInterface = unchecked((int)0x80004002);
    private const int ClassNotRegistered = unchecked((int)0x80040154), ClassNotAvailable = unchecked((int)0x80040111);
    private const uint UserConsentObtained = 0x0080, LastNotification = 0x0001;
    private const uint InprocOrLocalServer = 0x1 | 0x4;
    private const string VolumeCaches = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";
    private static readonly Guid IidVolumeCache = new("8FCE5227-04DA-11d1-A004-00805F8ABE06"), IidVolumeCache2 = new("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c");
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMilliseconds(200);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr instance);

    public static VolumeCacheResult Measure(string drive, string handler, CancellationToken cancellationToken = default) =>
        Run(drive, handler, purge: false, null, cancellationToken);

    public static VolumeCacheResult Purge(string drive, string handler, Action<VolumeCacheProgress>? onProgress, CancellationToken cancellationToken = default) =>
        Run(drive, handler, purge: true, onProgress, cancellationToken);

    /// <summary>A handler name is one registry key name: never a path.</summary>
    internal static bool IsValidHandler(string handler) => handler.Length > 0 && handler.AsSpan().IndexOfAny('\\', '/') < 0;

    /// <summary>The drive as handlers want it: letter, colon and a trailing backslash. Null when it is not a drive.</summary>
    internal static string? Volume(string drive)
    {
        var trimmed = drive.Trim().TrimEnd('\\', '/');
        return trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':' ? trimmed + "\\" : null;
    }

    private static VolumeCacheResult Run(string drive, string handler, bool purge, Action<VolumeCacheProgress>? onProgress, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) return new(VolumeCacheStatus.Unavailable, 0, 0, "Windows cleanup handlers need Windows.");
        if (!IsValidHandler(handler)) return new(VolumeCacheStatus.Failed, 0, 0, $"“{handler}” is not the name of a Disk Cleanup handler.");
        if (Volume(drive) is not { } volume) return new(VolumeCacheStatus.Failed, 0, 0, $"“{drive}” is not a drive.");
        VolumeCacheResult? result = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { if (OperatingSystem.IsWindows()) result = Execute(volume, handler, purge, onProgress, cancellationToken); }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true, Name = "Volume cache " + handler };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result ?? new(VolumeCacheStatus.Failed, 0, 0, error?.Message ?? "The handler stopped unexpectedly.");
    }

    private static bool IsMissingClass(int hr) => hr is ClassNotRegistered or ClassNotAvailable or NoInterface;

    [SupportedOSPlatform("windows")]
    private static VolumeCacheResult Execute(string volume, string handler, bool purge, Action<VolumeCacheProgress>? onProgress, CancellationToken cancellationToken)
    {
        // The key stays open until the handler has been deactivated and released: handlers read their own settings through it.
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"{VolumeCaches}\{handler}");
        if (key is null) return new(VolumeCacheStatus.Unavailable, 0, 0, $"Windows has no “{handler}” cleanup handler.");
        if (key.GetValue(null) as string is not { } text || !Guid.TryParse(text, out var clsid)) return new(VolumeCacheStatus.Unavailable, 0, 0, $"“{handler}” has no handler object registered.");

        var instance = IntPtr.Zero;
        var iid = IidVolumeCache2;
        var hr = CoCreateInstance(ref clsid, IntPtr.Zero, InprocOrLocalServer, ref iid, out instance);
        var newer = hr >= 0;
        if (hr == NoInterface)
        {
            iid = IidVolumeCache;
            hr = CoCreateInstance(ref clsid, IntPtr.Zero, InprocOrLocalServer, ref iid, out instance);
        }
        if (hr < 0 || instance == IntPtr.Zero)
            return new(IsMissingClass(hr) ? VolumeCacheStatus.Unavailable : VolumeCacheStatus.Failed, 0, 0, $"“{handler}” could not be started (0x{hr:X8}).");

        object com;
        try { com = Marshal.GetObjectForIUnknown(instance); }
        finally { Marshal.Release(instance); }
        var v2 = newer ? com as IEmptyVolumeCache2 : null;
        var v1 = v2 is null ? com as IEmptyVolumeCache : null;
        if (v1 is null && v2 is null)
        {
            Marshal.ReleaseComObject(com);
            return new(VolumeCacheStatus.Unavailable, 0, 0, $"“{handler}” does not offer the cleanup interface.");
        }

        IntPtr name = IntPtr.Zero, description = IntPtr.Zero, button = IntPtr.Zero;
        var initialized = false;
        var callback = new Callback(onProgress, cancellationToken);
        try
        {
            var flags = UserConsentObtained;
            var handle = key.Handle.DangerousGetHandle();
            hr = v2 is not null
                ? v2.InitializeEx(handle, volume, handler, out name, out description, out button, ref flags)
                : v1!.Initialize(handle, volume, out name, out description, ref flags);
            if (hr == SFalse) return new(VolumeCacheStatus.NothingToClean, 0, 0);
            if (hr < 0) return new(IsMissingClass(hr) ? VolumeCacheStatus.Unavailable : VolumeCacheStatus.Failed, 0, 0, $"“{handler}” could not start on {volume} (0x{hr:X8}).");
            initialized = true;

            ulong used;
            hr = v2 is not null ? v2.GetSpaceUsed(out used, callback) : v1!.GetSpaceUsed(out used, callback);
            if (hr == SFalse) return new(VolumeCacheStatus.NothingToClean, 0, 0);
            if (hr == EAbort || cancellationToken.IsCancellationRequested) return new(VolumeCacheStatus.Cancelled, Clamp(used), 0);
            if (hr < 0) return new(VolumeCacheStatus.Failed, 0, 0, $"“{handler}” could not measure {volume} (0x{hr:X8}).");
            var spaceUsed = Clamp(used);
            if (!purge) return new(VolumeCacheStatus.Ok, spaceUsed, 0);
            if (spaceUsed == 0) return new(VolumeCacheStatus.NothingToClean, 0, 0);

            hr = v2 is not null ? v2.Purge(used, callback) : v1!.Purge(used, callback);
            callback.ReportNow();
            if (hr == EAbort || cancellationToken.IsCancellationRequested) return new(VolumeCacheStatus.Cancelled, spaceUsed, callback.Freed);
            if (hr < 0) return new(VolumeCacheStatus.Failed, spaceUsed, callback.Freed, $"“{handler}” could not clean {volume} (0x{hr:X8}).");
            return new(VolumeCacheStatus.Ok, spaceUsed, callback.Freed);
        }
        finally
        {
            if (initialized)
            {
                try { _ = v2 is not null ? v2.Deactivate(out _) : v1!.Deactivate(out _); }
                catch (Exception ex) when (ex is COMException or InvalidComObjectException) { }
            }
            try { Marshal.ReleaseComObject(com); } catch (ArgumentException) { }
            foreach (var text2 in new[] { name, description, button })
                if (text2 != IntPtr.Zero) Marshal.FreeCoTaskMem(text2);
        }
    }

    private static long Clamp(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

    /// <summary>The handler's progress sink. It is how a stop request reaches a handler: returning E_ABORT from a callback asks it to stop at its next step.</summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Callback(Action<VolumeCacheProgress>? onProgress, CancellationToken token) : IEmptyVolumeCacheCallBack
    {
        private readonly Stopwatch sinceReport = Stopwatch.StartNew();
        private long toFree;
        private string? status;
        public long Freed;

        public int ScanProgress(ulong dwlSpaceUsed, uint dwFlags, string? pcwszStatus) => token.IsCancellationRequested ? EAbort : 0;

        public int PurgeProgress(ulong dwlSpaceFreed, ulong dwlSpaceToFree, uint dwFlags, string? pcwszStatus)
        {
            Freed = Clamp(dwlSpaceFreed); toFree = Clamp(dwlSpaceToFree); status = pcwszStatus;
            // Handlers can report for every file; the person needs a few tallies a second, and the last one always.
            if ((dwFlags & LastNotification) != 0 || sinceReport.Elapsed >= ReportEvery) ReportNow();
            return token.IsCancellationRequested ? EAbort : 0;
        }

        public void ReportNow()
        {
            sinceReport.Restart();
            try { onProgress?.Invoke(new VolumeCacheProgress(Freed, toFree, status)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* A display callback must not stop the handler. */ }
        }
    }
}

/// <summary>
/// Runs a volume cache handler away from the process that wants its answer: <c>TidyWindow.CleanHost.exe --volume-cache &lt;measure|purge&gt; &lt;drive&gt; &lt;handler&gt;</c>. A handler is a Windows
/// DLL that loads into whatever calls it and can hang for good, crash, or leave the process unstable, so each one gets a worker of its own, inside a job object (see <see cref="SupervisedTool"/>).
/// A worker that hangs or crashes is ended with everything it started, and only that handler is lost. The worker inherits the helper's elevation, so there is no extra permission prompt.
/// It tells its progress and its result as one JSON line each; it stops when it is told to (a line on its input) or when its input closes, which is what it sees if the parent dies.
/// </summary>
public static class VolumeCacheHost
{
    public const string Command = "--volume-cache";
    private const string WorkerName = "TidyWindow.CleanHost.exe";
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>The worker side: <c>--volume-cache &lt;measure|purge&gt; &lt;drive&gt; &lt;handler&gt;</c>. Writes progress and one result as JSON lines. Returns 64 for a request it does not understand.</summary>
    public static async Task<int> RunAsync(string[] args, TextReader? input = null, TextWriter? output = null)
    {
        if (args.Length < 4 || args[0] != Command || args[1] is not ("measure" or "purge")) return 64;
        input ??= Console.In;
        output ??= new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var gate = new object();
        void Send(VolumeCacheMessage message)
        {
            lock (gate)
            {
                try { output.WriteLine(JsonSerializer.Serialize(message, Json)); output.Flush(); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            }
        }

        using var cancel = new CancellationTokenSource();
        // Any line is a stop request, and so is an input that closes or breaks: nothing keeps cleaning once nobody is watching.
        _ = Task.Run(async () =>
        {
            try { await input.ReadLineAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
            try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        });

        VolumeCacheResult result;
        try
        {
            var drive = args[2];
            var handler = args[3];
            result = await Task.Run(() => args[1] == "purge"
                ? VolumeCacheComRunner.Purge(drive, handler, progress => Send(new VolumeCacheMessage("progress", Progress: progress)), cancel.Token)
                : VolumeCacheComRunner.Measure(drive, handler, cancel.Token)).ConfigureAwait(false);
        }
        catch (Exception ex) { result = new VolumeCacheResult(VolumeCacheStatus.Failed, 0, 0, ex.Message); }
        Send(new VolumeCacheMessage("result", Result: result));
        return 0;
    }

    /// <summary>The worker program to start, or null when this process is not the helper and no worker was named (then the handler runs in this process).</summary>
    internal static string? WorkerPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return explicitPath;
        var self = Environment.ProcessPath;
        return self is not null && string.Equals(Path.GetFileName(self), WorkerName, StringComparison.OrdinalIgnoreCase) ? self : null;
    }

    /// <summary>
    /// Measures or cleans through one handler. With a worker (see <see cref="WorkerPath"/>) the handler runs in its own supervised process; without one it runs on a
    /// thread of this process, still with a time limit, a stall limit and a stop request, but a hang then costs a thread instead of a process.
    /// </summary>
    internal static async Task<VolumeCacheResult> RunAsync(string mode, string drive, string handler, TimeSpan timeout, TimeSpan stallLimit, Action<VolumeCacheProgress>? onProgress, CancellationToken cancellationToken, string? workerPath = null)
    {
        if (!OperatingSystem.IsWindows()) return new(VolumeCacheStatus.Unavailable, 0, 0, "Windows cleanup handlers need Windows.");
        var worker = WorkerPath(workerPath);
        if (worker is null) return await RunDirectAsync(mode, drive, handler, timeout, stallLimit, onProgress, cancellationToken).ConfigureAwait(false);

        VolumeCacheResult? result = null;
        var freed = 0L;
        var channel = new ToolChannel(line =>
        {
            VolumeCacheMessage? message;
            try { message = JsonSerializer.Deserialize<VolumeCacheMessage>(line, Json); }
            catch (JsonException) { return; }
            if (message?.Progress is { } progress) { Volatile.Write(ref freed, progress.SpaceFreed); onProgress?.Invoke(progress); }
            else if (message?.Result is { } final) result = final;
        }, "cancel", Grace);
        try
        {
            var outcome = await SupervisedTool.RunAsync(worker, [Command, mode, drive, handler], timeout, stallLimit, lockWindows: false, endWithUs: true, cancellationToken,
                alsoWatch: ["TiWorker", "TrustedInstaller", "dismhost"], channel).ConfigureAwait(false);
            var partial = Volatile.Read(ref freed);
            return outcome.End switch
            {
                ToolEnd.TimedOut => new(VolumeCacheStatus.TimedOut, result?.SpaceUsed ?? 0, partial, $"“{handler}” did not finish in time and was ended."),
                ToolEnd.Stalled => new(VolumeCacheStatus.Stalled, result?.SpaceUsed ?? 0, partial, $"“{handler}” stopped responding and was ended."),
                _ => result ?? new(VolumeCacheStatus.Failed, 0, partial, $"The worker for “{handler}” ended (code {outcome.ExitCode}) without an answer.")
            };
        }
        catch (OperationCanceledException)
        {
            // A worker that was asked to stop usually answered on its way out, with what it had removed by then.
            return result is { Status: VolumeCacheStatus.Cancelled or VolumeCacheStatus.Ok } ? result : new(VolumeCacheStatus.Cancelled, result?.SpaceUsed ?? 0, Volatile.Read(ref freed));
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new(VolumeCacheStatus.Unavailable, 0, 0, $"The worker for “{handler}” could not be started: {ex.Message}");
        }
    }

    /// <summary>The handler runs on a thread of this process. A stop, a time limit or a stall asks it to stop through its callbacks; one that does not answer within the grace period is left behind.</summary>
    internal static async Task<VolumeCacheResult> RunDirectAsync(string mode, string drive, string handler, TimeSpan timeout, TimeSpan stallLimit, Action<VolumeCacheProgress>? onProgress, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lastBeat = Environment.TickCount64;
        var freed = 0L;
        void Relay(VolumeCacheProgress progress) { Interlocked.Exchange(ref lastBeat, Environment.TickCount64); Volatile.Write(ref freed, progress.SpaceFreed); onProgress?.Invoke(progress); }
        var work = Task.Factory.StartNew(() => mode == "purge"
            ? VolumeCacheComRunner.Purge(drive, handler, Relay, stop.Token)
            : VolumeCacheComRunner.Measure(drive, handler, stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var clock = Stopwatch.StartNew();
        VolumeCacheStatus? reason = null;
        while (!work.IsCompleted && reason is null)
        {
            await Task.WhenAny(work, Task.Delay(100, CancellationToken.None)).ConfigureAwait(false);
            if (work.IsCompleted) break;
            if (cancellationToken.IsCancellationRequested) reason = VolumeCacheStatus.Cancelled;
            else if (clock.Elapsed > timeout) reason = VolumeCacheStatus.TimedOut;
            else if (stallLimit != Timeout.InfiniteTimeSpan && TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref lastBeat)) > stallLimit && clock.Elapsed > stallLimit) reason = VolumeCacheStatus.Stalled;
        }
        if (reason is null) return await work.ConfigureAwait(false);
        try { stop.Cancel(); } catch (ObjectDisposedException) { }
        // A handler that is left behind may still fail later; nobody is waiting for that.
        _ = work.ObserveFaults();
        var finished = await Task.WhenAny(work, Task.Delay(Grace, CancellationToken.None)).ConfigureAwait(false) == work;
        var answer = finished ? await work.ConfigureAwait(false) : null;
        var detail = reason switch
        {
            VolumeCacheStatus.TimedOut => $"“{handler}” did not finish in time and was stopped.",
            VolumeCacheStatus.Stalled => $"“{handler}” stopped responding and was stopped.",
            _ => null
        };
        return new(reason.Value, answer?.SpaceUsed ?? 0, Math.Max(answer?.FreedBytes ?? 0, Volatile.Read(ref freed)), detail);
    }
}
