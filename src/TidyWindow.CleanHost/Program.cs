// The elevated half of TidyWindow. All behavior lives in TidyWindow.Next.Core so it can be tested without a permission prompt.
// Windows closing this program's console, signing out, or shutting down (which is also how an installer's Restart Manager asks) stops whatever is running through
// HelperPipe.ConsoleExit, which every host watches, and the host then leaves by itself; nothing is left running with administrator rights.
TidyWindow.Next.Core.HelperPipe.InstallConsoleExitHandler(static () => { });
var code = args.Length > 0 && args[0] == TidyWindow.Next.Core.RepairHost.Command
    ? await TidyWindow.Next.Core.RepairHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.StartupHost.Command
    ? await TidyWindow.Next.Core.StartupHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.BackgroundHost.Command
    ? await TidyWindow.Next.Core.BackgroundHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.FixHost.Command
    ? await TidyWindow.Next.Core.FixHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.PackageHost.Command
    ? await TidyWindow.Next.Core.PackageHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.TuneHost.Command
    ? await TidyWindow.Next.Core.TuneHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.DebloatHost.Command
    ? await TidyWindow.Next.Core.DebloatHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.MachinePathHost.Command
    ? await TidyWindow.Next.Core.MachinePathHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.StorageHost.Command
    ? await TidyWindow.Next.Core.StorageHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.FontHost.Command
    ? await TidyWindow.Next.Core.FontHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.ElevationBrokerHost.Command
    ? await TidyWindow.Next.Core.ElevationBrokerHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.VolumeCacheHost.Command
    ? await TidyWindow.Next.Core.VolumeCacheHost.RunAsync(args)
    : await TidyWindow.Next.Core.SystemCleanHost.RunAsync(args);

// A host that was stopped has ended the programs it started, but that happens a moment later on another thread. Leaving now would leave them running with nobody
// reading their output, so the process stays until they are gone, for a few seconds at most.
if (TidyWindow.Next.Core.ChildProcesses.Active > 0) await TidyWindow.Next.Core.ChildProcesses.WaitIdleAsync(TimeSpan.FromSeconds(3));
return code;
