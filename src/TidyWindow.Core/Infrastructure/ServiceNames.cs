using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>The names Windows itself shows for its services ("Windows Update" for wuauserv), in the language of Windows. Only reads.</summary>
public static class ServiceNames
{
    private static readonly ConcurrentDictionary<string, string> known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The shown name of <paramref name="service"/>, or <paramref name="fallback"/> when this PC does not have it.</summary>
    public static string Display(string service, string fallback) => known.GetOrAdd(service, Read) is { Length: > 0 } name ? name : fallback;

    private static string Read(string service)
    {
        if (!OperatingSystem.IsWindows()) return "";
        var manager = OpenSCManagerW(null, null, 0x0001);
        if (manager == IntPtr.Zero) return "";
        try
        {
            var size = 512u;
            var text = new StringBuilder((int)size);
            return GetServiceDisplayNameW(manager, service, text, ref size) ? text.ToString().Trim() : "";
        }
        finally { CloseServiceHandle(manager); }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetServiceDisplayNameW(IntPtr manager, string service, StringBuilder name, ref uint size);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
