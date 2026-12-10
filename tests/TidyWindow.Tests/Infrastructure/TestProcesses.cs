using System.Diagnostics;

namespace TidyWindow.Next.Tests;

/// <summary>Small real programs for tests that need a process to start, run for a while and end.</summary>
internal static class TestProcesses
{
    /// <summary>Starts a program that does nothing for about <paramref name="seconds"/> seconds (ping, which every Windows PC has) and then ends by itself.</summary>
    public static Process Start(int seconds)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), $"-n {seconds + 1} 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var process = Process.Start(info) ?? throw new InvalidOperationException("ping.exe did not start.");
        // Nobody reads the output; draining it keeps the program from ever blocking on a full pipe.
        process.OutputDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        return process;
    }

    /// <summary>Ends a test program, whatever state it is in.</summary>
    public static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        try { process.WaitForExit(5000); } catch (InvalidOperationException) { }
        process.Dispose();
    }
}
