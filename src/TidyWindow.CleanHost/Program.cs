// The elevated half of TidyWindow. All behavior lives in TidyWindow.Next.Core so it can be tested without a permission prompt.
return args.Length > 0 && args[0] == TidyWindow.Next.Core.RepairHost.Command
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
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.FontHost.Command
    ? await TidyWindow.Next.Core.FontHost.RunAsync(args)
    : args.Length > 0 && args[0] == TidyWindow.Next.Core.VolumeCacheHost.Command
    ? await TidyWindow.Next.Core.VolumeCacheHost.RunAsync(args)
    : await TidyWindow.Next.Core.SystemCleanHost.RunAsync(args);
