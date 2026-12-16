namespace TidyWindow.Next.Core;

/// <summary>
/// What is never flagged, whatever matches it: Windows' own folders and registry keys, the shared runtime and vendor folders, and TidyWindow itself.
/// These lists only ever say no. The deciding rules for what may be changed at all are in <see cref="RepairFolders"/> and <see cref="RegistryRepair"/>.
/// </summary>
public static class LeftoverSafety
{
    /// <summary>Folder names that belong to Windows, to a runtime or to every program, at the top of Program Files, ProgramData and the profile's AppData folders.</summary>
    private static readonly HashSet<string> Folders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "System32", "SysWOW64", "Program Files", "Program Files (x86)", "ProgramData", "Users", "Default", "Public", "Desktop", "Documents", "Downloads", "Pictures", "Videos", "Music", "OneDrive",
        "AppData", "Roaming", "Local", "LocalLow", "Low", "Temp", "Start Menu", "Programs", "Startup", "Templates", "Application Data", "Microsoft", "WindowsApps", "ModifiableWindowsApps", "Common Files",
        "Microsoft.NET", "dotnet", "Packages", "Package Cache", "CrashDumps", "D3DSCache", "ElevatedDiagnostics", "VirtualStore", "NuGet", "npm", "npm-cache", "pip", "uv", "cargo", "rustup", "go", "scoop",
        "chocolatey", "winget", "SquirrelTemp", "ConnectedDevicesPlatform", "History", "INetCache", "INetCookies", "PeerDistRepub", "Publishers", "Speech", "USOShared", "USOPrivate", "ssh", "Comms",
        "Recent", "SendTo", "Cookies", "Fonts", "Intel", "AMD", "NVIDIA", "NVIDIA Corporation", "Realtek", "Qualcomm", "Reference Assemblies", "MSBuild", "Windows Kits", "Uninstall Information",
        "InstallShield Installation Information", "TidyWindow", "TidyWindow.Next", "Windows Defender", "Windows Defender Advanced Threat Protection", "Windows Mail", "Windows Media Player", "Windows NT",
        "Windows Photo Viewer", "Windows Portable Devices", "Windows Security", "Windows Sidebar", "WindowsPowerShell", "Internet Explorer", "Microsoft Update Health Tools", "Application Verifier",
        "Installer", "Config.Msi", "System Volume Information", "$Recycle.Bin", "Recovery", "SoftwareDistribution", "Boot", "PerfLogs", "inetpub", "Temporary Internet Files"
    };

    /// <summary>Registry keys directly under SOFTWARE that Windows, a driver or a shared component owns.</summary>
    private static readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        "SOFTWARE", "Microsoft", "Windows", "Windows NT", "Classes", "Clients", "Policies", "RegisteredApplications", "WOW6432Node", "ODBC", "AppDataLow", "DirectX", "Driver", "Drivers", "Fonts", "System",
        "Khronos", "Vulkan", "OpenCL", "OpenGL", "Intel", "AMD", "NVIDIA Corporation", "ATI", "Realtek", "Qualcomm", "TidyWindow.Next", "TidyWindow", "TidyWindowTests", "VirtualStore", "MACHINE"
    };

    public static bool IsProtectedFolderName(string name) => name.Length == 0 || Folders.Contains(name.Trim()) || name.Contains("TidyWindow", StringComparison.OrdinalIgnoreCase);
    public static bool IsProtectedKeyName(string name) => name.Length == 0 || Keys.Contains(name.Trim()) || name.Contains("TidyWindow", StringComparison.OrdinalIgnoreCase);

    /// <summary>A rooted path in one spelling: full, no trailing separator, no quotes.</summary>
    public static string? Norm(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var text = path.Trim().Trim('"');
        if (!Path.IsPathRooted(text)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>Whether this is a drive's top (<c>C:\</c>), which is never a leftover and never a place anything is "inside".</summary>
    public static bool IsRoot(string path) => Path.GetPathRoot(path) is { Length: > 0 } root && string.Equals(root.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    public static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="path"/> is strictly inside <paramref name="root"/>.</summary>
    public static bool Under(string? path, string? root) =>
        path is not null && root is not null && path.Length > root.Length && path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    public static bool Related(string path, string other) => Same(path, other) || Under(path, other) || Under(other, path);

    /// <summary>The folder a command line or path value names: <c>"C:\A B\x.exe" -arg</c> gives <c>C:\A B\x.exe</c>. Null when it names nothing rooted.</summary>
    public static string? FileIn(string? text, Func<string, string> expand)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = expand(text.Trim());
        string candidate;
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            candidate = end > 1 ? value[1..end] : value.Trim('"');
        }
        else
        {
            // Unquoted: the longest run that ends in a program extension, so "C:\Program Files\A\a.exe /s" stops at ".exe".
            var match = System.Text.RegularExpressions.Regex.Match(value, @"^(.*?\.(?:exe|com|bat|cmd|msi|dll|sys|scr|lnk|ps1|vbs|js))(?=$|[\s,""])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            candidate = match.Success ? match.Groups[1].Value : value;
            // A trailing icon index ("app.exe,0").
            var comma = candidate.LastIndexOf(',');
            if (comma > 3 && int.TryParse(candidate[(comma + 1)..].Trim(), out _)) candidate = candidate[..comma];
        }
        var comma2 = candidate.LastIndexOf(',');
        if (comma2 > 3 && int.TryParse(candidate[(comma2 + 1)..].Trim(), out _)) candidate = candidate[..comma2];
        return Norm(candidate);
    }
}
