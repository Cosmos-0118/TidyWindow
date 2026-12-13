using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>The real PC: the service list and what is running, Task Scheduler, and Windows policy values.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsBackgroundSystem : IBackgroundSystem
{
    private const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";
    private Dictionary<string, ServiceFact>? services;
    private dynamic? scheduler;

    public string WindowsFolder { get; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public string Edition { get; } = ReadEdition("EditionID");

    public int Build { get; } = int.TryParse(ReadEdition("CurrentBuild"), out var build) ? build : 0;

    public string Expand(string text) => Environment.ExpandEnvironmentVariables(text);

    /// <summary>UCPD is a kernel driver, so it is not in the service list (which keeps only Windows services). It is on while its start value is anything but disabled (4).</summary>
    public bool UcpdActive { get; } = ReadUcpd();

    private static bool ReadUcpd()
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(ServicesPath + @"\UCPD");
            return key is not null && key.GetValue("Start") is int start && start != 4;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return false; }
    }

    private static string ReadEdition(string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return key?.GetValue(name) as string ?? "";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return ""; }
    }

    public void Refresh()
    {
        services = ReadServices();
        scheduler = null;
    }

    /// <summary>
    /// Reads only which services are running, from the Service Control Manager (about a fifth of a millisecond), and keeps everything else about them as it was: the 300 service
    /// keys in the registry are not read again.
    /// </summary>
    public void RefreshRunning()
    {
        if (services is null) { services = ReadServices(); return; }
        var running = ServiceStatusSnapshot.Read();
        // A new table replaces the old one, so a reader on another thread always sees one whole table.
        var fresh = new Dictionary<string, ServiceFact>(services, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, fact) in services)
        {
            var isRunning = running.TryGetValue(name, out var processId);
            if (fact.Running != isRunning || fact.ProcessId != processId) fresh[name] = fact with { Running = isRunning, ProcessId = processId };
        }
        services = fresh;
    }

    public ServiceFact? Service(string name)
    {
        services ??= ReadServices();
        return services.GetValueOrDefault(name);
    }

    public IReadOnlyList<ServiceFact> Dependents(string name)
    {
        services ??= ReadServices();
        // Per-user services (such as BluetoothUserService) are Windows' own helpers for the same feature, not other programs relying on it.
        return services.Values.Where(x => x.Start != 4 && (x.Type & 0xC0) == 0 && x.DependsOn.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    private static Dictionary<string, ServiceFact> ReadServices()
    {
        var running = ServiceStatusSnapshot.Read();
        var found = new Dictionary<string, ServiceFact>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var list = root.OpenSubKey(ServicesPath);
            if (list is null) return found;
            foreach (var name in list.GetSubKeyNames())
            {
                try
                {
                    using var key = list.OpenSubKey(name);
                    if (key is null || key.GetValue("Type") is not int type || (type & 0x30) == 0) continue;
                    var depends = (key.GetValue("DependOnService") as string[] ?? []).Where(x => x.Length > 0 && x[0] != '+').ToArray();
                    var trigger = key.GetSubKeyNames().Contains("TriggerInfo", StringComparer.OrdinalIgnoreCase);
                    var isRunning = running.TryGetValue(name, out var processId);
                    found[name] = new(name, Text(key, "DisplayName"), key.GetValue("Start") as int? ?? 3, key.GetValue("DelayedAutostart") as int? == 1, isRunning, trigger, Text(key, "ImagePath"), type, depends, processId);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return found;
    }

    private static string Text(RegistryKey key, string name) => key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";

    public TaskFact? Task(string path)
    {
        try
        {
            var split = path.LastIndexOf('\\');
            dynamic folder = Scheduler().GetFolder(split == 0 ? "\\" : path[..split]);
            dynamic task = folder.GetTask(path[(split + 1)..]);
            return new(path, (bool)task.Enabled, (int)task.State == 4, WakesPc((object)task));
        }
        catch (Exception ex) when (ex is IOException or COMException or UnauthorizedAccessException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
    }

    // Reading the definition parses the task's XML, which a task with a locked-down ACL can refuse. That must not hide the task, so it just reads as "does not wake the PC".
    private static bool WakesPc(object task)
    {
        try { return (bool)((dynamic)task).Definition.Settings.WakeToRun; }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
    }

    private dynamic Scheduler()
    {
        if (scheduler is not null) return scheduler;
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler is not available.");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        scheduler = service;
        return service;
    }

    public int? Policy(string key, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var policy = root.OpenSubKey(key);
            return policy?.GetValue(name) as int?;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}

/// <summary>What Windows means when it refuses to stop a service. The start type is already set by then, so most refusals only mean "until the next restart".</summary>
public static class ServiceStopReply
{
    /// <returns>
    /// True: it is not running (1062). False: it keeps running until Windows restarts, because other running services depend on it (1051),
    /// it does not accept a stop request (1052), or it is busy starting or stopping right now (1061). Null: a real failure.
    /// </returns>
    public static bool? Stopped(int error) => error switch { 1062 => true, 1051 or 1052 or 1061 => false, _ => null };
}

/// <summary>The only writes the background page makes: a service's start type and a stop or start, a task's Enabled flag, and a policy value.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsBackgroundWriter : IBackgroundWriter
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.\- ]{0,127}$")]
    private static partial Regex ServiceName();

    private static Exception Failure()
    {
        var code = Marshal.GetLastWin32Error();
        return code == 5 ? new UnauthorizedAccessException("Administrator permission is needed to change a service.") : new Win32Exception(code);
    }

    private static void Check(string name)
    {
        if (!ServiceName().IsMatch(name)) throw new InvalidOperationException("That service cannot be changed.");
    }

    public void SetServiceStart(string name, int start, bool delayed)
    {
        Check(name);
        if (start is not (2 or 3 or 4)) throw new InvalidOperationException("That service cannot be changed.");
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero) throw Failure();
        try
        {
            var service = OpenService(manager, name, 0x0001 | 0x0002);
            if (service == IntPtr.Zero) throw Failure();
            try
            {
                if (!ChangeServiceConfig(service, 0xFFFFFFFF, (uint)start, 0xFFFFFFFF, null, null, IntPtr.Zero, null, null, null, null)) throw Failure();
                var info = new DelayedAutoStart { Delayed = delayed && start == 2 };
                if (!ChangeServiceConfig2(service, 3, ref info)) throw Failure();
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public bool StopService(string name)
    {
        Check(name);
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero) throw Failure();
        try
        {
            var service = OpenService(manager, name, 0x0004 | 0x0020);
            if (service == IntPtr.Zero) throw Failure();
            try
            {
                if (!QueryServiceStatus(service, out var status)) throw Failure();
                if (status.CurrentState == 1) return true;
                if (!ControlService(service, 1, out status))
                {
                    var code = Marshal.GetLastWin32Error();
                    if (ServiceStopReply.Stopped(code) is { } stopped) return stopped;
                    throw Failure();
                }
                var clock = Stopwatch.StartNew();
                while (status.CurrentState != 1 && clock.Elapsed < TimeSpan.FromSeconds(10))
                {
                    Thread.Sleep(250);
                    if (!QueryServiceStatus(service, out status)) break;
                }
                return status.CurrentState == 1;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public void StartService(string name)
    {
        Check(name);
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero) throw Failure();
        try
        {
            var service = OpenService(manager, name, 0x0010);
            if (service == IntPtr.Zero) throw Failure();
            try
            {
                if (!StartServiceW(service, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != 1056) throw Failure();
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public void SetTask(string path, bool enabled)
    {
        if (path.Length < 3 || path[0] != '\\' || path.EndsWith('\\') || path.IndexOfAny(['*', '?']) >= 0) throw new InvalidOperationException("That task cannot be changed.");
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler is not available.");
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            var split = path.LastIndexOf('\\');
            dynamic task = service.GetFolder(split == 0 ? "\\" : path[..split]).GetTask(path[(split + 1)..]);
            task.Enabled = enabled;
            if (!enabled && (int)task.State == 4) task.Stop(0);
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80070005) { throw new UnauthorizedAccessException(ex.Message, ex); }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ex) when (ex.Message.Contains("0x80070005", StringComparison.Ordinal) || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    public void SetPolicy(string key, string name, int? value)
    {
        // The same list the catalog is checked against, so the helper cannot be talked into any other key or value.
        if (!BackgroundGuard.IsAllowedPolicy(key, name)) throw new InvalidOperationException("That setting cannot be changed.");
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            if (value is null)
            {
                using var existing = root.OpenSubKey(key, writable: true);
                existing?.DeleteValue(name, throwOnMissingValue: false);
                return;
            }
            using var policy = root.CreateSubKey(key, writable: true);
            policy.SetValue(name, value.Value, RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException ex) { throw new UnauthorizedAccessException(ex.Message, ex); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DelayedAutoStart { [MarshalAs(UnmanagedType.Bool)] public bool Delayed; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(IntPtr service, uint type, uint start, uint errorControl, string? path, string? group, IntPtr tag, string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint level, ref DelayedAutoStart info);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr service, uint argc, IntPtr argv);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
