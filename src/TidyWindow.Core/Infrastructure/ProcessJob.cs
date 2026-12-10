using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TidyWindow.Next.Core;

/// <summary>
/// One Windows job object for the whole process, set to end everything in it when the last handle to it closes. Programs this process starts and supervises
/// (PowerShell, package managers, the search worker) join it, so however this process ends (a crash, a kill from Task Manager, Windows shutting down) the
/// programs it started do not outlive it holding files open. Programs that must be allowed to finish on their own (the installer that replaces this app,
/// DISM and SFC, Windows Installer repairs, Explorer) never join.
/// </summary>
public static class ProcessJob
{
    private const int JobObjectExtendedLimit = 9;
    private const uint KillOnJobClose = 0x2000;
    private static readonly object Gate = new();
    private static IntPtr job;
    private static bool tried;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, byte[] info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Puts a program this process just started into the job, so it ends with this process. Safe to call twice and for a program that has already ended; a program
    /// that cannot join (it is already in a job that forbids it, or Windows refuses) simply stays outside, and nothing is thrown. Does nothing off Windows.
    /// </summary>
    /// <returns>True when the program is now in the job.</returns>
    public static bool TryAttach(Process process)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var handle = Handle();
            if (handle == IntPtr.Zero || process.HasExited) return false;
            return AssignProcessToJobObject(handle, process.Handle);
        }
        // Ended or disposed in the meantime, or never started: there is nothing left to tie to this process.
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// True for the programs that change Windows in place (DISM, SFC) or run an install transaction (Windows Installer): ended half way they leave Windows or a program
    /// damaged, which is worse than finishing after the app has gone. They are never put in the job.
    /// </summary>
    internal static bool MustFinish(string fileName)
    {
        var name = Path.GetFileName(fileName);
        return name.Equals("dism.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("sfc.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static IntPtr Handle()
    {
        lock (Gate)
        {
            if (tried) return job;
            tried = true;
            // No security attributes, so the handle is not inheritable: a program that inherited it would hold the job open after this process was gone, and it would never end.
            var created = CreateJobObjectW(IntPtr.Zero, null);
            if (created == IntPtr.Zero) return IntPtr.Zero;
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION is 144 bytes on 64-bit Windows; LimitFlags sits 16 bytes in.
            var limits = new byte[IntPtr.Size == 8 ? 144 : 112];
            BitConverter.TryWriteBytes(limits.AsSpan(16, 4), KillOnJobClose);
            if (!SetInformationJobObject(created, JobObjectExtendedLimit, limits, limits.Length)) { CloseHandle(created); return IntPtr.Zero; }
            // Never closed on purpose: it closes when this process ends, and that is the moment everything in it should end.
            return job = created;
        }
    }
}
