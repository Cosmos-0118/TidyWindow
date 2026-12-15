namespace TidyWindow.Next.Core;

/// <summary>Tells whether a Visual Studio program in the installed list is only a leftover list entry of an instance Visual Studio's installer has removed.</summary>
public static class VisualStudioLeftovers
{
    /// <summary>Checked against this PC: its folders and the installer's own instance records, read fresh each time because the installer changes them.</summary>
    public static bool Check(ManagedPackage app) => OperatingSystem.IsWindows() && Check(app, new WindowsInstallSystem());

    /// <summary>Checked against <paramref name="system"/>, so the answer can be tested without a real PC. The caller has already found the program to be a Visual Studio one (<see cref="NativeUpdate.IsVisualStudioId"/>).</summary>
    public static bool Check(ManagedPackage app, IInstallSystem system)
    {
        var path = VisualStudioEntries.InstallPath(app.UninstallString) ?? app.InstallLocation;
        if (string.IsNullOrWhiteSpace(path)) return false;
        // The registry key is only known while the program is listed by it (ARP\Machine\X86\0dbc7732); WinGet's own id has none.
        var key = app.Id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase) ? app.Id : "";
        var entry = new UninstallEntry(key, app.Name, app.Version, app.Publisher ?? "", app.UninstallString ?? "", "", app.InstallLocation ?? "", app.DisplayIcon ?? "", false, false, false, false);
        return InstallRepair.StudioLeftover(system, entry, path) is not null;
    }
}
