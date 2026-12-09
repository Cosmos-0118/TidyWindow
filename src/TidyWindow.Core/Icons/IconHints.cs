namespace TidyWindow.Next.Core;

/// <summary>
/// What each page already knows about an item that says where its icon is, gathered into the one <see cref="IconQuery"/> the finder reads, so a Store app's identity or a startup shortcut is
/// never thrown away on the way. (The Installed page's own is <see cref="InstalledHints"/>.)
/// </summary>
public static class IconHints
{
    /// <summary>An item on the Startup page: what starts, and, for a Store app its package family, and for a Startup-folder item the shortcut itself.</summary>
    public static IconQuery ForStartup(StartupEntry entry) => new(entry.Name, entry.Command, entry.ExePath,
        PackageFamilyName: entry.Kind == StartupKind.StoreApp ? entry.Key.Split('|')[0] : "",
        ShortcutPath: entry.Kind == StartupKind.StartupFolder && entry.FolderPath.Length > 0 ? entry.FolderPath : "");

    /// <summary>An app in the "Add startup item" picker: a Store app is known by its id, a desktop app by its program and the Start menu shortcut it was read from.</summary>
    public static IconQuery ForApp(StartupApp app) => app.Kind == StartupAppKind.Store
        ? new(app.Name, AppUserModelId: app.AppId, PackageFamilyName: StartupAppFilter.FamilyOf(app.AppId))
        : new(app.Name, $"\"{app.Target}\"", app.Target, ShortcutPath: app.Shortcut);

    /// <summary>
    /// What to look at to draw a Debloat item's picture: a Store app's package (its logo is in the manifest, found from its folder or, when that is not readable, from its name), or the program of OneDrive and Edge.
    /// Packages are tried in the order the catalog lists them, so an item that covers many apps shows its main one. Recall has no picture of its own.
    /// </summary>
    public static IconQuery? ForDebloat(DebloatEntry entry)
    {
        var item = entry.Item;
        switch (item.Kind)
        {
            case DebloatKind.Appx:
                foreach (var pattern in item.Packages)
                {
                    if (entry.Packages.FirstOrDefault(x => (x.InstallLocation.Length > 0 || x.FamilyName.Length > 0 || x.FullName.Length > 0) && DebloatGuard.Matches(pattern, x.Name)) is { } package)
                        return new(package.Name, InstallLocation: package.InstallLocation, PackageFamilyName: package.FamilyName, PackageFullName: package.FullName);
                    if (entry.Provisioned.FirstOrDefault(x => (x.InstallLocation.Length > 0 || x.PackageName.Length > 0) && DebloatGuard.Matches(pattern, x.DisplayName)) is { } staged)
                        return new(staged.DisplayName, InstallLocation: staged.InstallLocation, PackageFullName: staged.PackageName);
                }
                return null;
            case DebloatKind.OneDrive:
                return FirstExisting(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive", "OneDrive.exe")) is { } oneDrive ? new(item.Name, ExePath: oneDrive) : null;
            case DebloatKind.Edge:
                return FirstExisting(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe")) is { } edge ? new(item.Name, ExePath: edge) : null;
            default:
                return null;
        }
    }

    private static string? FirstExisting(params string[] paths) => paths.FirstOrDefault(File.Exists);
}
