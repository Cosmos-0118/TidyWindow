using System.Runtime.Versioning;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Guard;

/// <summary>
/// Keeps the startup items a person asked TidyWindow to keep off from switching themselves back on. It has two modes and no window:
/// <c>--watch-user</c> waits for changes in that person's session and uses no processor time until one happens, and <c>--enforce-machine</c> is the short-lived SYSTEM sweep
/// that looks at the Windows-wide rules once and leaves. All the decisions are made by <see cref="StartupLockEngine"/> in TidyWindow.Core.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 1) return 64;
        return args[0] switch
        {
            StartupGuardTasks.WatchUserArgument => Run(UserGuard.Run),
            StartupGuardTasks.EnforceMachineArgument => Run(MachineGuard.Run),
            _ => 64
        };
    }

    // Nothing here has a window to show a failure in, so a failure is only an exit code (a task's last result shows it in Task Scheduler).
    [SupportedOSPlatform("windows")]
    private static int Run(Func<int> mode)
    {
        try { return mode(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { return 1; }
    }
}

/// <summary>The SYSTEM sweep: reads only the machine-wide rules from <see cref="ProtectedStore"/>, puts right what came back, records what it did, and exits.</summary>
[SupportedOSPlatform("windows")]
internal static class MachineGuard
{
    public static int Run()
    {
        var store = ProtectedStartupLockStore.ForThisPc();
        // No rules, nothing to do, and no resident process to hold a file open during an upgrade or uninstall.
        if (store.Rules().Count == 0) return 0;
        var engine = new StartupLockEngine(new WindowsStartupSystem(), new WindowsStartupWriter(), StartupLockMode.Machine);
        new StartupLockSweeper(engine, store).Sweep();
        return 0;
    }
}
