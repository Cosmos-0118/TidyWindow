using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>What the app asks the administrator helper to do with the Windows services of Store packages: only package full names (and, to start, service names), never a path or a command.</summary>
public sealed record ServiceRequest(IReadOnlyList<string> PackageFullNames, IReadOnlyList<string>? ServiceNames = null);

/// <summary>A Store package's full name (<c>Name_1.2.3.4_x64__publisherid</c>). Anything else, a path or a traversal included, is not one.</summary>
public static partial class PackageFullName
{
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.\-]{0,49}_\d{1,5}(\.\d{1,5}){3}_[A-Za-z0-9]{1,16}_[A-Za-z0-9\-]{0,30}_[a-z0-9]{13}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    public static bool IsValid(string? name) => name is { Length: > 0 and <= 150 } && Shape().IsMatch(name);
}

/// <summary>Where a Store package is installed: the person's own package list first, else the machine-wide folder every package lives in.</summary>
public static class PackageFolders
{
    public static string WindowsAppsRoot() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");

    /// <param name="repository">The folder the current user's package list holds for the package, or null.</param>
    /// <param name="windowsApps">The folder machine-wide packages live in. Replaceable in tests.</param>
    /// <param name="exists">Whether a folder exists. Replaceable in tests.</param>
    public static string? Resolve(string? fullName, Func<string, string?> repository, string? windowsApps = null, Func<string, bool>? exists = null)
    {
        if (!PackageFullName.IsValid(fullName)) return null;
        if (repository(fullName!) is { Length: > 0 } registered) return registered;
        var folder = Path.Combine(windowsApps ?? WindowsAppsRoot(), fullName!);
        try { return (exists ?? Directory.Exists)(folder) ? folder : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>The program a service runs, read out of its <c>ImagePath</c>: quoted or not, with environment variables and the <c>\??\</c> prefix resolved.</summary>
public static class ServiceImagePath
{
    public static string? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = Environment.ExpandEnvironmentVariables(raw.Trim());
        if (text.StartsWith(@"\??\", StringComparison.Ordinal)) text = text[4..];
        if (text.Length == 0) return null;
        string program;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            if (end < 0) return null;
            program = text[1..end];
        }
        else
        {
            // An unquoted path may hold spaces ("C:\Program Files\x\y.exe /run"): it ends at the program's extension, else at the first space.
            var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            program = exe >= 0 ? text[..(exe + 4)] : text.Split(' ')[0];
        }
        try { return Path.IsPathRooted(program) ? Path.GetFullPath(program) : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>True when the program of <paramref name="imagePath"/> lies strictly inside <paramref name="root"/>.</summary>
    public static bool IsInside(string? imagePath, string root) =>
        Parse(imagePath) is { } program && program.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}

/// <param name="ProcessId">The process the service runs in while it runs, else 0.</param>
public sealed record ServiceInfo(string Name, string DisplayName, string ImagePath, bool AutoStart, uint ProcessId = 0);

/// <summary>The Windows services on this PC. Replaceable in tests.</summary>
public interface IServiceBackend
{
    /// <summary>The services that are running or starting.</summary>
    IReadOnlyList<ServiceInfo> Running();
    ServiceInfo? Find(string name);
    /// <summary>Asks the service to stop and waits for it. True when it is stopped.</summary>
    bool Stop(string name, TimeSpan wait);
    /// <summary>True when the service was started (or already runs).</summary>
    bool Start(string name);
}

/// <summary>
/// The services work of the administrator helper. A request names packages; the helper checks each name against the package full-name pattern, finds the package's folder under
/// <c>Program Files\WindowsApps</c> itself (a plain folder, not a link), and touches only services whose program lies inside that folder. It cannot be asked to stop or start anything else.
/// </summary>
public sealed class PackageServiceOps(IServiceBackend backend, string? windowsApps = null)
{
    public const int MaxPackages = 8, MaxServices = 32;
    private readonly string windowsApps = Path.GetFullPath(windowsApps ?? PackageFolders.WindowsAppsRoot()).TrimEnd('\\');
    public TimeSpan StopWait { get; init; } = TimeSpan.FromSeconds(15);

    /// <exception cref="PackageHostException">The request named something that is not a package, or a package folder that is a link.</exception>
    public PackageServiceReply Stop(ServiceRequest? request)
    {
        var roots = Roots(request?.PackageFullNames);
        var done = new List<BlockingService>(); var failed = new List<BlockingService>();
        foreach (var service in backend.Running())
        {
            if (!roots.Any(root => ServiceImagePath.IsInside(service.ImagePath, root))) continue;
            var fact = new BlockingService(service.Name, service.DisplayName, service.AutoStart);
            (backend.Stop(service.Name, StopWait) ? done : failed).Add(fact);
        }
        return new(done, failed);
    }

    /// <exception cref="PackageHostException">The request named something that is not a package or a service name, or a package folder that is a link.</exception>
    public PackageServiceReply Start(ServiceRequest? request)
    {
        var roots = Roots(request?.PackageFullNames);
        var names = request?.ServiceNames;
        if (names is null || names.Count == 0 || names.Count > MaxServices || names.Any(x => !ValidServiceName(x))) throw new PackageHostException("That request did not name services the helper can start.");
        var done = new List<BlockingService>(); var failed = new List<BlockingService>();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // The service must still run from the package's folder: a name that now points elsewhere is not started.
            if (backend.Find(name) is not { } service || !roots.Any(root => ServiceImagePath.IsInside(service.ImagePath, root))) continue;
            var fact = new BlockingService(service.Name, service.DisplayName, service.AutoStart);
            (backend.Start(service.Name) ? done : failed).Add(fact);
        }
        return new(done, failed);
    }

    private static bool ValidServiceName(string? name) => name is { Length: > 0 and <= 256 } && name.All(c => !char.IsControl(c) && c is not ('\\' or '/'));

    private List<string> Roots(IReadOnlyList<string>? names)
    {
        if (names is null || names.Count == 0 || names.Count > MaxPackages) throw new PackageHostException("That request named no packages, or too many.");
        var roots = new List<string>();
        foreach (var name in names)
        {
            if (!PackageFullName.IsValid(name)) throw new PackageHostException("That is not a package full name.");
            var root = Path.GetFullPath(Path.Combine(windowsApps, name));
            if (!string.Equals(Path.GetDirectoryName(root), windowsApps, StringComparison.OrdinalIgnoreCase)) throw new PackageHostException("That package is not in the Windows apps folder.");
            var info = new DirectoryInfo(root);
            // A package that is not installed has no services to stop.
            if (!info.Exists) continue;
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new PackageHostException("That package folder is a link, not a package.");
            roots.Add(root);
        }
        return roots;
    }
}

/// <summary>Reads services unelevated (the service list can be read by anyone) and stops or starts them (which needs administrator rights, so only the helper does).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsServiceBackend : IServiceBackend
{
    private const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";

    public IReadOnlyList<ServiceInfo> Running()
    {
        var found = new List<ServiceInfo>();
        var manager = OpenSCManager(null, null, 0x0004);
        if (manager == IntPtr.Zero) return found;
        var size = 1 << 18;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var list = root.OpenSubKey(ServicesPath);
            uint resume = 0;
            var stride = Marshal.SizeOf<EnumServiceStatusProcess>();
            while (true)
            {
                var ok = EnumServicesStatusEx(manager, 0, 0x30, 3, buffer, (uint)size, out _, out var count, ref resume, null);
                if (!ok && Marshal.GetLastWin32Error() != 234) break;
                for (var i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<EnumServiceStatusProcess>(buffer + i * stride);
                    if (item.Status.CurrentState is not (4 or 2) || Marshal.PtrToStringUni(item.ServiceName) is not { } name) continue;
                    var display = Marshal.PtrToStringUni(item.DisplayName) ?? name;
                    if (Read(list, name, display, item.Status.ProcessId) is { } service) found.Add(service);
                }
                if (ok) break;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            CloseServiceHandle(manager);
        }
        return found;
    }

    public ServiceInfo? Find(string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var list = root.OpenSubKey(ServicesPath);
            return Read(list, name, name, 0);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    private static ServiceInfo? Read(RegistryKey? list, string name, string display, uint processId)
    {
        if (list is null || name.Contains('\\') || name.Contains('/')) return null;
        try
        {
            using var key = list.OpenSubKey(name);
            if (key is null || key.GetValue("Type") is not int type || (type & 0x30) == 0) return null;
            var image = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            return new(name, display, image, key.GetValue("Start") as int? == 2, processId);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    public bool Stop(string name, TimeSpan wait)
    {
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero) return false;
        try
        {
            var service = OpenService(manager, name, 0x0020 | 0x0004);
            if (service == IntPtr.Zero) return false;
            try
            {
                if (!ControlService(service, 1, out _) && Marshal.GetLastWin32Error() != 1062) return false;
                var deadline = DateTime.UtcNow + wait;
                while (true)
                {
                    if (QueryServiceStatus(service, out var status) && status.CurrentState == 1) return true;
                    if (DateTime.UtcNow >= deadline) return false;
                    Thread.Sleep(250);
                }
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public bool Start(string name)
    {
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero) return false;
        try
        {
            var service = OpenService(manager, name, 0x0010 | 0x0004);
            if (service == IntPtr.Zero) return false;
            try { return StartService(service, 0, IntPtr.Zero) || Marshal.GetLastWin32Error() == 1056; }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess { public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, Flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumServiceStatusProcess { public IntPtr ServiceName; public IntPtr DisplayName; public ServiceStatusProcess Status; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusEx(IntPtr manager, int infoLevel, uint serviceType, uint serviceState, IntPtr buffer, uint size, out uint bytesNeeded, out uint count, ref uint resume, string? group);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(IntPtr service, uint argc, IntPtr argv);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}

/// <summary>The app side of <see cref="PackageServiceOps"/>: asks the administrator helper that already runs the elevated package operations, starting it (one permission prompt) only if it is not there.</summary>
public sealed class PackageSessionServices(PackageSession session) : IPackageServiceController
{
    public async Task<PackageServiceReply> StopPackageServicesAsync(IReadOnlyList<string> packageFullNames, CancellationToken token)
    {
        if (!session.IsOpen) await session.OpenAsync(token).ConfigureAwait(false);
        return await session.ServicesAsync(new("stop-package-services", Services: new(packageFullNames)), token).ConfigureAwait(false);
    }

    public async Task<PackageServiceReply> StartPackageServicesAsync(IReadOnlyList<string> packageFullNames, IReadOnlyList<string> serviceNames, CancellationToken token)
    {
        if (!session.IsOpen) await session.OpenAsync(token).ConfigureAwait(false);
        return await session.ServicesAsync(new("start-package-services", Services: new(packageFullNames, serviceNames)), token).ConfigureAwait(false);
    }
}
