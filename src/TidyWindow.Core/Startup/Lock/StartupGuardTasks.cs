using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Xml.Linq;

namespace TidyWindow.Next.Core;

/// <summary>The scheduled tasks that run the guard, described as Task Scheduler definitions. Plain text in and out, so they can be checked without Task Scheduler.</summary>
public static class StartupGuardTasks
{
    public const string Folder = @"\TidyWindow";
    public const string UserTaskName = "Startup Guard";
    public const string MachineTaskName = "Startup Guard (Machine)";
    public static string UserTaskPath => $@"{Folder}\{UserTaskName}";
    public static string MachineTaskPath => $@"{Folder}\{MachineTaskName}";
    public const string WatchUserArgument = "--watch-user";
    public const string EnforceMachineArgument = "--enforce-machine";

    /// <summary>SYSTEM and administrators have every right; any signed-in person may read and run it, which is how the person's watcher asks for an immediate sweep. Nobody else can change or delete it.</summary>
    public const string MachineTaskSecurity = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;AU)";

    private static readonly XNamespace Ns = StartupGuard.TaskNamespace;

    /// <summary>The person's own watcher: starts hidden when they sign in, with the rights they already have, and never twice at once.</summary>
    public static string UserTaskXml(string guardExe, string userSid)
    {
        CheckPath(guardExe);
        if (userSid.Length == 0 || userSid.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))) throw new InvalidOperationException("The account this task is for is not known.");
        return Build(
            triggers: [new XElement(Ns + "LogonTrigger", new XElement(Ns + "Enabled", "true"), new XElement(Ns + "UserId", userSid))],
            principal: new XElement(Ns + "Principal", new XAttribute("id", "Author"), new XElement(Ns + "UserId", userSid), new XElement(Ns + "LogonType", "InteractiveToken"), new XElement(Ns + "RunLevel", "LeastPrivilege")),
            guardExe, WatchUserArgument, description: "Keeps the startup items you asked TidyWindow to keep off from switching themselves back on. It does nothing until one of them changes.");
    }

    /// <summary>
    /// The short-lived sweep that runs as SYSTEM: at boot, when anyone unlocks the PC, and only while a scheduled task is kept off, every 15 minutes.
    /// It is started on demand by the person's watcher, so it needs no resident process.
    /// </summary>
    public static string MachineTaskXml(string guardExe, bool periodic)
    {
        CheckPath(guardExe);
        var triggers = new List<XElement>
        {
            new(Ns + "BootTrigger", new XElement(Ns + "Enabled", "true")),
            new(Ns + "SessionStateChangeTrigger", new XElement(Ns + "Enabled", "true"), new XElement(Ns + "StateChange", "SessionUnlock"))
        };
        if (periodic)
            triggers.Add(new(Ns + "TimeTrigger", new XElement(Ns + "Repetition", new XElement(Ns + "Interval", "PT15M")), new XElement(Ns + "StartBoundary", "2000-01-01T00:00:00"), new XElement(Ns + "Enabled", "true")));
        return Build(triggers,
            new XElement(Ns + "Principal", new XAttribute("id", "Author"), new XElement(Ns + "UserId", "S-1-5-18"), new XElement(Ns + "RunLevel", "HighestAvailable")),
            guardExe, EnforceMachineArgument, description: "Keeps the Windows-wide startup items you asked TidyWindow to keep off from switching themselves back on. It runs for a moment and exits.");
    }

    private static string Build(IEnumerable<XElement> triggers, XElement principal, string exe, string argument, string description)
    {
        var settings = new XElement(Ns + "Settings",
            new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
            new XElement(Ns + "DisallowStartIfOnBatteries", "false"),
            new XElement(Ns + "StopIfGoingOnBatteries", "false"),
            new XElement(Ns + "AllowHardTerminate", "true"),
            new XElement(Ns + "StartWhenAvailable", "true"),
            new XElement(Ns + "AllowStartOnDemand", "true"),
            new XElement(Ns + "Enabled", "true"),
            new XElement(Ns + "Hidden", "true"),
            new XElement(Ns + "ExecutionTimeLimit", "PT0S"),
            new XElement(Ns + "Priority", "7"));
        var task = new XElement(Ns + "Task", new XAttribute("version", "1.2"),
            new XElement(Ns + "RegistrationInfo", new XElement(Ns + "Author", "TidyWindow"), new XElement(Ns + "Description", description)),
            new XElement(Ns + "Triggers", triggers),
            new XElement(Ns + "Principals", principal),
            settings,
            new XElement(Ns + "Actions", new XAttribute("Context", "Author"), new XElement(Ns + "Exec", new XElement(Ns + "Command", exe), new XElement(Ns + "Arguments", argument))));
        return new XDocument(new XDeclaration("1.0", "UTF-16", null), task).ToString();
    }

    private static void CheckPath(string exe)
    {
        if (!Path.IsPathFullyQualified(exe) || exe.StartsWith(@"\\", StringComparison.Ordinal) || exe.Any(char.IsControl) || !exe.EndsWith("TidyWindow.Guard.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The guard program is not in a place a task can be made for.");
    }
}

/// <summary>Task Scheduler, through its COM interface. Everything lands in TidyWindow's own folder; nothing here can reach anyone else's task.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStartupTaskScheduler : IStartupTaskScheduler
{
    public void EnsureUserGuard(string guardExe, string userSid) => Register(StartupGuardTasks.UserTaskName, StartupGuardTasks.UserTaskXml(guardExe, userSid), machine: false);

    public void RemoveUserGuard() => Delete(StartupGuardTasks.UserTaskName);

    public void EnsureMachineGuard(string guardExe, bool periodic) => Register(StartupGuardTasks.MachineTaskName, StartupGuardTasks.MachineTaskXml(guardExe, periodic), machine: true);

    public void RemoveMachineGuard() => Delete(StartupGuardTasks.MachineTaskName);

    public bool MachineGuardInstalled() => Exists(StartupGuardTasks.MachineTaskName);

    public bool RunMachineGuard() => Run(StartupGuardTasks.MachineTaskName);

    public bool RunUserGuard() => Run(StartupGuardTasks.UserTaskName);

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler is not available.");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    private static dynamic OurFolder(dynamic service, bool create)
    {
        try { return service.GetFolder(StartupGuardTasks.Folder); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException || (ex is COMException com && (uint)com.HResult == 0x80070002))
        {
            if (!create) throw;
            dynamic root = service.GetFolder("\\");
            return root.CreateFolder(StartupGuardTasks.Folder[1..]);
        }
    }

    private static void Register(string name, string xml, bool machine)
    {
        try
        {
            dynamic service = Connect();
            dynamic folder = OurFolder(service, create: true);
            // 6 = create or update. A SYSTEM task is registered for the service account and carries a security descriptor that lets any signed-in person start it.
            if (machine) folder.RegisterTask(name, xml, 6, "SYSTEM", null, 5, StartupGuardTasks.MachineTaskSecurity);
            else folder.RegisterTask(name, xml, 6, null, null, 0, null);
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) { throw new UnauthorizedAccessException(ex.Message, ex); }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ex) when (ex.Message.Contains("0x80070005", StringComparison.Ordinal) || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    private static void Delete(string name)
    {
        try
        {
            dynamic service = Connect();
            dynamic folder = OurFolder(service, create: false);
            folder.DeleteTask(name, 0);
        }
        // Already gone is the state that was wanted.
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException || (ex is COMException com && (uint)com.HResult == 0x80070002)) { }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) { throw new UnauthorizedAccessException(ex.Message, ex); }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ex) when (ex.Message.Contains("0x80070002", StringComparison.Ordinal)) { }
    }

    private static bool Exists(string name)
    {
        try
        {
            dynamic service = Connect();
            dynamic folder = OurFolder(service, create: false);
            _ = folder.GetTask(name);
            return true;
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
    }

    private static bool Run(string name)
    {
        try
        {
            dynamic service = Connect();
            dynamic folder = OurFolder(service, create: false);
            dynamic task = folder.GetTask(name);
            _ = task.Run(null);
            return true;
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
    }
}

/// <summary>The named events a running watcher listens on, one pair per signed-in person: "Reload" (the rules changed) and "Stop" (there are none left).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsGuardSignal(string userSid) : IStartupGuardSignal
{
    public static string ReloadName(string sid) => $@"Local\TidyWindow.Guard.Reload.{sid}";
    public static string StopName(string sid) => $@"Local\TidyWindow.Guard.Stop.{sid}";
    public static string MutexName(string sid) => $@"Local\TidyWindow.Guard.Running.{sid}";

    public void Reload() => Set(ReloadName(userSid));
    public void Stop() => Set(StopName(userSid));

    private static void Set(string name)
    {
        try
        {
            // Only an event that already exists: a watcher that is not running has nothing to tell.
            using var handle = EventWaitHandle.OpenExisting(name);
            handle.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException) { }
    }
}
