using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>How a supervised program came to an end.</summary>
public enum ToolEnd
{
    /// <summary>Every process the program started has ended.</summary>
    Finished,
    /// <summary>It ran past its time limit and was ended.</summary>
    TimedOut,
    /// <summary>It did no work (no processor time, no disk reads or writes, in any of its processes) for the whole stall limit, so it was ended.</summary>
    Stalled
}

public sealed record ToolOutcome(int ExitCode, ToolEnd End);

/// <summary>
/// A line-based conversation with a supervised program (our own worker): what it prints is handed over one line at a time and counts as the program being busy;
/// a stop request first asks it to stop by writing <paramref name="CancelLine"/> to its input and gives it <paramref name="Grace"/> to finish what it is doing, and only then ends it.
/// </summary>
internal sealed record ToolChannel(Action<string> OnLine, string? CancelLine = null, TimeSpan Grace = default);

/// <summary>
/// Runs one of Windows' own programs (Disk Cleanup, for one) and does not trust the program to behave. Disk Cleanup hands its real work to child processes and
/// can exit while they are still going, can be closed by the person from its own window, and can sit finished but idle until someone moves the mouse.
/// So the program starts inside a job object, which tracks it and everything it starts: the run is over when the last of them has ended, not when the first
/// one has. The program is created suspended and put in the job before its first instruction runs, so nothing it starts can escape. Its windows are switched off as they appear, so they cannot be closed or cancelled. A run that does no work for the stall limit is ended, and the job dies with this
/// process unless told otherwise, so a crash can never leave a Windows tool running unattended.
/// </summary>
internal static class SupervisedTool
{
    private const int JobObjectBasicProcessIdList = 3, JobObjectBasicAndIoAccounting = 8, JobObjectExtendedLimit = 9;
    private const uint KillOnJobClose = 0x2000;
    private const uint CreateSuspended = 0x4, CreateNoWindow = 0x08000000;
    private const uint StartUseShowWindow = 0x1, StartUseStdHandles = 0x100;
    private const uint ProcessQueryLimited = 0x1000;
    private const uint StillActive = 259;
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodUserTime, ThisPeriodKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public uint Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, byte[] info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out Accounting info, int size, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, byte[] info, int size, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool enable);

    /// <summary>The process the program started with, as a native handle: all that is needed to watch it, ask whether it ended, and end it.</summary>
    private sealed class Started(IntPtr handle, uint id) : IDisposable
    {
        public IntPtr Handle { get; } = handle;
        public uint Id { get; } = id;
        public bool HasExited => WaitForSingleObject(Handle, 0) == 0;
        public void Dispose() => CloseHandle(Handle);
    }

    /// <param name="stallLimit">How long all of the program's processes may do nothing before it is ended; <see cref="Timeout.InfiniteTimeSpan"/> for never.</param>
    /// <param name="lockWindows">Switch off every window the program opens, so nobody can close or cancel it half way. The windows stay showing: Disk Cleanup is no more reliable with its window hidden, and the person can see it is working.</param>
    /// <param name="endWithUs">End the program if this process ends. Off for programs that must be allowed to finish what they started (the component store cleanup).</param>
    /// <param name="alsoWatch">Names of Windows services (without .exe) that do work on the program's behalf outside its own processes, such as the servicing worker behind Disk Cleanup. Their activity counts as the program being busy.</param>
    /// <param name="channel">For our own workers: gives the program a redirected input and output to talk over. Without it the program runs with no redirection.</param>
    /// <exception cref="OperationCanceledException">A stop was requested; the program has been ended.</exception>
    public static async Task<ToolOutcome> RunAsync(string fileName, string[] arguments, TimeSpan timeout, TimeSpan stallLimit, bool lockWindows, bool endWithUs, CancellationToken cancellationToken, string[]? alsoWatch = null, ToolChannel? channel = null, ChildProcessTracker? processes = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Supervised programs run on Windows only.");
        // Held from before the program starts until it has ended and been cleaned up after, so closing the app waits for the end to finish.
        using var lease = (processes ?? ChildProcesses.Shared).Begin();
        var job = CreateJob(endWithUs);
        AnonymousPipeServerStream? output = null, input = null;
        Started? process = null;
        Task? reading = null;
        try
        {
            if (channel is not null)
            {
                output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            }
            var tracked = false;
            process = Launch(fileName, arguments, lockWindows, job, input, output, ref tracked);
            // The program has the pipe ends now; this side's copies must go, or the reader would never see the program close its output.
            output?.DisposeLocalCopyOfClientHandle(); input?.DisposeLocalCopyOfClientHandle();
            var heartbeat = 0L;
            if (channel is not null && output is not null)
            {
                var reader = output;
                reading = Task.Run(() =>
                {
                    try
                    {
                        using var lines = new StreamReader(reader, new UTF8Encoding(false));
                        while (lines.ReadLine() is { } line)
                        {
                            Interlocked.Increment(ref heartbeat);
                            try { channel.OnLine(line); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* A callback must not end the conversation. */ }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                });
            }
            var clock = Stopwatch.StartNew();
            var lastWork = Stopwatch.StartNew();
            var seen = (Cpu: -1L, Io: ulong.MaxValue);
            var beat = 0L;
            var pids = new HashSet<uint>();
            var service = (Cpu: 0L, Io: 0UL); var serviceAt = Stopwatch.StartNew();
            while (true)
            {
                bool running;
                // Work done for the program by Windows services shows in no process of its own, so it is looked at separately, every couple of seconds.
                if (alsoWatch is { Length: > 0 } && serviceAt.Elapsed > TimeSpan.FromSeconds(2))
                {
                    serviceAt.Restart();
                    var now = ServiceWork(alsoWatch);
                    if (now != service) { service = now; lastWork.Restart(); }
                }
                // A line from the program is the program saying it is alive.
                if (Interlocked.Read(ref heartbeat) is var lines && lines != beat) { beat = lines; lastWork.Restart(); }
                if (tracked)
                {
                    if (!QueryInformationJobObject(job, JobObjectBasicAndIoAccounting, out var info, Marshal.SizeOf<Accounting>(), IntPtr.Zero)) { tracked = false; continue; }
                    running = info.ActiveProcesses > 0;
                    var work = (Cpu: info.TotalUserTime + info.TotalKernelTime, Io: info.ReadBytes + info.WriteBytes + info.ReadOps + info.WriteOps);
                    if (work != seen) { seen = work; lastWork.Restart(); }
                }
                else
                {
                    running = !process.HasExited;
                    var cpu = running ? CpuOf(process.Handle) : seen.Cpu;
                    if (cpu != seen.Cpu) { seen = (cpu, 0); lastWork.Restart(); }
                }
                if (!running) break;
                if (cancellationToken.IsCancellationRequested) { await StopAsync(channel, input, job, process, tracked).ConfigureAwait(false); cancellationToken.ThrowIfCancellationRequested(); }
                if (clock.Elapsed > timeout) { End(job, process, tracked); return new ToolOutcome(Exit(process), ToolEnd.TimedOut); }
                if (stallLimit != Timeout.InfiniteTimeSpan && lastWork.Elapsed > stallLimit) { End(job, process, tracked); return new ToolOutcome(Exit(process), ToolEnd.Stalled); }
                if (lockWindows) LockWindows(job, process, tracked, pids);
                try { await Task.Delay(Poll, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { await StopAsync(channel, input, job, process, tracked).ConfigureAwait(false); throw; }
            }
            return new ToolOutcome(Exit(process), ToolEnd.Finished);
        }
        finally
        {
            if (job != IntPtr.Zero) CloseHandle(job);
            // Everything the program printed is delivered before the run is reported over; closing the job above has ended anything that was left.
            if (reading is not null) { try { await reading.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch (TimeoutException) { } }
            input?.Dispose(); output?.Dispose();
            process?.Dispose();
        }
    }

    /// <summary>Starts the program suspended, puts it in the job, and only then lets it run, so nothing it does can happen outside the job.</summary>
    private static Started Launch(string fileName, string[] arguments, bool lockWindows, IntPtr job, AnonymousPipeServerStream? input, AnonymousPipeServerStream? output, ref bool tracked)
    {
        var command = new StringBuilder(Quote(fileName));
        foreach (var argument in arguments) command.Append(' ').Append(Quote(argument));
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        // A window the program may show stays showing; one it is not meant to show is hidden from the start.
        if (!lockWindows) { startup.Flags |= StartUseShowWindow; startup.ShowWindow = 0; }
        var redirect = input is not null && output is not null;
        if (redirect)
        {
            startup.Flags |= StartUseStdHandles;
            startup.StdInput = input!.ClientSafePipeHandle.DangerousGetHandle();
            startup.StdOutput = output!.ClientSafePipeHandle.DangerousGetHandle();
            startup.StdError = startup.StdOutput;
        }
        if (!CreateProcessW(null, command, IntPtr.Zero, IntPtr.Zero, redirect, CreateSuspended | CreateNoWindow, IntPtr.Zero, null, ref startup, out var created))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"{fileName} could not be started.");
        try
        {
            // A process that cannot join a job (one already in a job that forbids it) is still watched, just without its children.
            tracked = job != IntPtr.Zero && AssignProcessToJobObject(job, created.Process);
            if (ResumeThread(created.Thread) == uint.MaxValue)
            {
                var error = Marshal.GetLastWin32Error();
                TerminateProcess(created.Process, 1);
                throw new Win32Exception(error, $"{fileName} could not be started.");
            }
        }
        catch
        {
            CloseHandle(created.Process);
            throw;
        }
        finally { CloseHandle(created.Thread); }
        return new Started(created.Process, created.ProcessId);
    }

    /// <summary>One argument as the Windows command line parser wants it: quoted when it has spaces or quotes, with the backslashes before a quote doubled.</summary>
    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(" \t\n\v\"".AsSpan()) < 0) return argument;
        var quoted = new StringBuilder("\"");
        for (var i = 0; i < argument.Length; i++)
        {
            var slashes = 0;
            while (i < argument.Length && argument[i] == '\\') { slashes++; i++; }
            if (i == argument.Length) quoted.Append('\\', slashes * 2);
            else if (argument[i] == '"') quoted.Append('\\', slashes * 2 + 1).Append('"');
            else quoted.Append('\\', slashes).Append(argument[i]);
        }
        return quoted.Append('"').ToString();
    }

    private static int Exit(Started process)
    {
        WaitForSingleObject(process.Handle, 2000);
        return GetExitCodeProcess(process.Handle, out var code) && code != StillActive ? unchecked((int)code) : -1;
    }

    /// <summary>
    /// Processor time (kernel and user, in 100 ns ticks) and bytes moved so far by every running process of the named services. A service worker such as TiWorker runs as SYSTEM and
    /// refuses full process access, so only the limited-query right is asked for, which Windows grants for exactly this. Anything that still cannot be read counts as nothing.
    /// </summary>
    private static (long Cpu, ulong Io) ServiceWork(string[] names)
    {
        long cpu = 0; ulong io = 0;
        foreach (var name in names)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    var handle = OpenProcess(ProcessQueryLimited, false, (uint)process.Id);
                    if (handle == IntPtr.Zero) continue;
                    try
                    {
                        cpu += Math.Max(0, CpuOf(handle));
                        if (GetProcessIoCounters(handle, out var counters)) io += counters.ReadBytes + counters.WriteBytes + counters.ReadOps + counters.WriteOps;
                    }
                    finally { CloseHandle(handle); }
                }
            }
        }
        return (cpu, io);
    }

    /// <summary>Kernel plus user time of a process in 100 ns ticks, or -1 when it cannot be read.</summary>
    private static long CpuOf(IntPtr process) => GetProcessTimes(process, out _, out _, out var kernel, out var user) ? kernel + user : -1;

    /// <summary>Ends the program. A worker that was given a way to be asked first gets its grace period to finish what it is doing and report; after that it is ended whatever it is doing.</summary>
    private static async Task StopAsync(ToolChannel? channel, AnonymousPipeServerStream? input, IntPtr job, Started process, bool tracked)
    {
        if (channel is { CancelLine: { } line } && input is not null && channel.Grace > TimeSpan.Zero)
        {
            try { input.Write(Encoding.UTF8.GetBytes(line + "\n")); input.Flush(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            var grace = Stopwatch.StartNew();
            while (grace.Elapsed < channel.Grace && IsRunning(job, process, tracked)) await Task.Delay(50).ConfigureAwait(false);
        }
        End(job, process, tracked);
    }

    private static bool IsRunning(IntPtr job, Started process, bool tracked) =>
        tracked && QueryInformationJobObject(job, JobObjectBasicAndIoAccounting, out var info, Marshal.SizeOf<Accounting>(), IntPtr.Zero) ? info.ActiveProcesses > 0 : !process.HasExited;

    private static void End(IntPtr job, Started process, bool tracked)
    {
        if (tracked) TerminateJobObject(job, 1);
        try
        {
            if (!process.HasExited)
            {
                // Without a job the program's own children are only reachable through the process tree.
                using var tree = Process.GetProcessById((int)process.Id);
                tree.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ArgumentException) { }
    }

    private static IntPtr CreateJob(bool endWithUs)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        if (endWithUs)
        {
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION is 144 bytes on 64-bit Windows; LimitFlags sits 16 bytes in.
            var limits = new byte[IntPtr.Size == 8 ? 144 : 112];
            BitConverter.TryWriteBytes(limits.AsSpan(16, 4), KillOnJobClose);
            if (!SetInformationJobObject(job, JobObjectExtendedLimit, limits, limits.Length)) { CloseHandle(job); return IntPtr.Zero; }
        }
        return job;
    }

    private static void LockWindows(IntPtr job, Started process, bool tracked, HashSet<uint> pids)
    {
        pids.Clear();
        if (tracked)
        {
            // JOBOBJECT_BASIC_PROCESS_ID_LIST: two counts, then the ids.
            var list = new byte[8 + IntPtr.Size * 64];
            if (QueryInformationJobObject(job, JobObjectBasicProcessIdList, list, list.Length, IntPtr.Zero))
            {
                var count = Math.Min(BitConverter.ToInt32(list, 4), 64);
                for (var i = 0; i < count; i++) pids.Add((uint)(IntPtr.Size == 8 ? BitConverter.ToInt64(list, 8 + i * 8) : BitConverter.ToInt32(list, 8 + i * 4)));
            }
        }
        else pids.Add(process.Id);
        if (pids.Count == 0) return;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            // Switched off again if the program turns it back on. A window that is already off costs nothing.
            if (pids.Contains(owner) && IsWindowVisible(window) && IsWindowEnabled(window)) EnableWindow(window, false);
            return true;
        }, IntPtr.Zero);
    }

    /// <summary>Processor time and bytes moved by the named services right now. Exposed so the reading of a service worker that refuses full access can be tested.</summary>
    internal static (long Cpu, ulong Io) ReadServiceWork(string[] names) => ServiceWork(names);
}
