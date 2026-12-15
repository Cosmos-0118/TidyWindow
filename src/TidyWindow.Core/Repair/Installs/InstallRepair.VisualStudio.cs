namespace TidyWindow.Next.Core;

public static partial class InstallRepair
{
    // ---- Visual Studio list entries whose instance is gone ----

    /// <summary>
    /// Whether this Windows list entry is a leftover of Visual Studio: its uninstall command runs the shared Visual Studio Installer (which stays while any instance exists) with <c>--installPath</c>
    /// aimed at an instance the installer no longer has. Returns what to tell the person, or null when the entry is not one, or when anything is uncertain: the installer or Visual Studio is running,
    /// the drive is not plugged in, or the installer's own records cannot be read while the folder is still there. Calling a healthy program broken is worse than missing a broken one.
    /// </summary>
    public static string? StudioLeftover(IInstallSystem system, UninstallEntry entry) =>
        VisualStudioEntries.InstallPath(entry) is { } raw ? StudioLeftover(system, entry, raw) : null;

    /// <summary>The same check for an entry whose instance folder is already known (<paramref name="installPath"/>), whatever command the entry runs.</summary>
    public static string? StudioLeftover(IInstallSystem system, UninstallEntry entry, string installPath)
    {
        var raw = installPath.Trim();
        if (raw.Length == 0) return null;
        string path;
        try { path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(system.Expand(raw))); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (!Path.IsPathFullyQualified(path)) return null;
        try
        {
            if (system.VisualStudioBusy() || !system.DriveAvailable(path)) return null;
            var records = system.VisualStudioInstances();
            var key = entry.KeyName;
            if (!system.FolderExists(path))
            {
                // Windows' own entry says the program lives nowhere any more, and the installer's records do not name it either.
                if (StillThere(system, entry)) return null;
                if (records is not null && (records.Names(path) || records.HasInstance(key))) return null;
                return "Visual Studio Installer has no installation there any more, only this leftover entry in Windows’ list. It makes Windows and WinGet keep offering updates that fail, and removing it does not touch the Visual Studio you still have.";
            }
            // The folder is there, so only the installer's own records can tell that another instance took this entry's place there.
            if (records is null || !VisualStudioEntries.IsInstanceId(key) || records.HasInstance(key)) return null;
            if (records.OwnerOf(path) is not { Length: > 0 } owner || owner.Equals(key, StringComparison.OrdinalIgnoreCase)) return null;
            return $"Visual Studio Installer keeps this folder under another entry ({owner}), so this one is only a leftover in Windows’ list. It makes Windows and WinGet keep offering updates that fail, and removing it does not touch the Visual Studio you still have.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
