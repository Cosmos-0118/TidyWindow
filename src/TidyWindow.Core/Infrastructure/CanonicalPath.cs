using System.Runtime.InteropServices;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// One spelling for a program's file, so two paths that name the same file compare equal: the quotes, the <c>\??\</c> and <c>\\?\</c> prefixes, <c>\SystemRoot\</c>, forward slashes,
/// doubled backslashes, <c>..</c>, 8.3 short names and the App Execution Alias that stands in for a Store app's program all come out the same way. It never throws and never
/// needs the file to exist (a path that cannot be improved is returned as it is).
/// </summary>
public static class CanonicalPath
{
    private const uint ReparseTagAppExecLink = 0x8000001B, FsctlGetReparsePoint = 0x000900A8;
    private const uint ReadAttributes = 0x80, ShareAll = 7, OpenExisting = 3, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private static readonly IntPtr InvalidHandle = new(-1);

    /// <summary>The path in its one spelling, or "" when there is nothing to name.</summary>
    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var text = path.Trim().Trim('"').Trim();
        if (text.Length == 0) return "";
        text = StripPrefix(text).Replace('/', '\\');
        if (text.Length == 0) return "";
        // A bare name such as "cmd.exe" or a path that is relative to something unknown cannot be named any better.
        if (!Path.IsPathFullyQualified(text)) return text;
        try { text = Path.GetFullPath(text); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException or IOException) { return text; }
        if (!OperatingSystem.IsWindows()) return text;
        if (text.Contains('~')) text = LongName(text);
        if (text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && text.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            && ResolveAppExecutionAlias(text) is { Target.Length: > 0 } alias)
            text = Path.GetFullPath(alias.Target);
        return text;
    }

    private static string StripPrefix(string text)
    {
        if (text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), text[12..]);
        string rest;
        if (text.StartsWith(@"\??\", StringComparison.Ordinal) || text.StartsWith(@"\\?\", StringComparison.Ordinal)) rest = text[4..];
        else if (text.StartsWith(@"\\.\", StringComparison.Ordinal)) rest = text[4..];
        else return text;
        if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + rest[4..];
        // Only a drive path is understood; a volume GUID or a device name is left exactly as it came.
        return rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' ? rest : text;
    }

    private static string LongName(string path)
    {
        try
        {
            var buffer = new StringBuilder(path.Length + 64);
            var length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
            if (length > buffer.Capacity)
            {
                buffer = new StringBuilder((int)length + 1);
                length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
            }
            return length > 0 && length <= buffer.Capacity ? buffer.ToString() : path;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return path; }
    }

    /// <summary>
    /// The program and Store package behind an App Execution Alias (the small stand-in files in <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c>), or null when the file is not one.
    /// Best effort: any failure just means "not an alias".
    /// </summary>
    public static (string? Target, string? PackageFamily)? ResolveAppExecutionAlias(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var handle = CreateFileW(path, ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            if (handle == InvalidHandle || handle == IntPtr.Zero) return null;
            try
            {
                var data = new byte[16 * 1024];
                if (!DeviceIoControl(handle, FsctlGetReparsePoint, IntPtr.Zero, 0, data, (uint)data.Length, out var returned, IntPtr.Zero) || returned < 16) return null;
                if (BitConverter.ToUInt32(data, 0) != ReparseTagAppExecLink) return null;
                // Header (tag, length, reserved) and a version, then three zero-ended strings: the package, the app's id and the program.
                var parts = Encoding.Unicode.GetString(data, 12, (int)returned - 12).Split('\0');
                return parts.Length >= 3 ? (parts[2].Length > 0 ? parts[2] : null, parts[0].Length > 0 ? parts[0] : null) : null;
            }
            finally { CloseHandle(handle); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException) { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(IntPtr handle, uint code, IntPtr input, uint inputSize, byte[] output, uint outputSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
