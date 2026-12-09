using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>Which installed apps the Installed page shows.</summary>
public enum InstalledFilterMode
{
    All,
    /// <summary>Apps that have a newer version, whether TidyWindow can install it or can only point to it.</summary>
    Updates,
    /// <summary>Apps TidyWindow can update: a package manager installed them, or the WinGet catalog was verified to know them.</summary>
    Managed,
    /// <summary>Everything else Windows lists: programs and apps with no package-manager update path.</summary>
    Other
}

/// <summary>One thing the "more" menu of a row can do. <see cref="Id"/> is what the page acts on.</summary>
public sealed record RowAction(string Id, string Label, string Glyph);

/// <summary>The rules behind the Installed page that do not need a window to be tested: what each filter shows, how an update is described, and what a row offers when it has no update of its own.</summary>
public static class InstalledViews
{
    public static bool Matches(ManagedPackage package, InstalledFilterMode mode) => mode switch
    {
        InstalledFilterMode.Updates => package.HasUpdateInfo,
        InstalledFilterMode.Managed => package.Updatable || package.CanUpdateFromStore,
        InstalledFilterMode.Other => !(package.Updatable || package.CanUpdateFromStore),
        _ => true
    };

    /// <summary>The line under the page title: how many apps, and how many have an update.</summary>
    public static string Summary(int apps, int updates) =>
        apps == 0 ? "No apps yet" : $"{apps} app{(apps == 1 ? "" : "s")} · " + (updates == 0 ? "up to date" : $"{updates} update{(updates == 1 ? "" : "s")} available");

    /// <summary>What "Update all" queues: apps with an update TidyWindow can install, not pinned ones, and not ones whose only update is in the Microsoft Store's own page.</summary>
    public static IReadOnlyList<ManagedPackage> Updatable(IEnumerable<ManagedPackage> packages) =>
        packages.Where(x => x.CanQueueUpdate && !(x.AvailableVersion is null && x.HasStoreUpdate && !x.CanUpdateFromStore)).ToArray();

    /// <summary>Who updates the app, in words: the update path a person would otherwise have to guess.</summary>
    public static string UpdatePath(ManagedPackage package)
    {
        if (package.Held) return "Pinned in package manager";
        // A game a launcher installs is updated by that launcher; neither WinGet nor TidyWindow can do it.
        // An environment that updates itself (MSYS2, Conda, Rustup) is never run through its fresh-only installer.
        if (SelfManagedEnvironments.Find(package) is { } environment) return environment.Note;
        if (LauncherGames.UpdatedBy(package.Id, package.Publisher, package.InstallLocation, package.UninstallString) is { } launcher) return $"Updated by {launcher}. Open {launcher} to update it.";
        if (package.AvailableVersion is { Length: > 0 } latest)
        {
            if (package.Origin == AppOrigin.Package) return $"Update to {latest} using {(package.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) ? "WinGet and the Microsoft Store" : package.ManagerName)}";
            if (package.HasNativeUpdater)
                return package.IsCorrelated ? $"Update to {latest} with the app’s own updater, matched to WinGet’s {package.CatalogId}" : $"Update to {latest} with the app’s own updater";
            if (package.IsCorrelated) return $"Update to {latest} using WinGet, matched to its catalog package {package.CatalogId}";
            return $"Update to {latest}";
        }
        if (package.HasExternalUpdate) return $"Version {package.ExternalVersion} is out on GitHub. TidyWindow does not install downloads it cannot verify: use Get update to open the release page.";
        if (package.CanUpdateFromStore) return $"The Microsoft Store has version {package.StoreVersion}. Update installs it from the Microsoft Store.";
        if (package.HasStoreUpdate) return $"The Microsoft Store has version {package.StoreVersion}. {package.ManagerName} can’t install it: update it in the Microsoft Store or in the app itself.";
        if (package.Note.Length > 0) return package.Note;
        if (package.HasNativeUpdater) return "Keeps itself up to date. Use the ⋯ menu to run its updater.";
        if (package.Origin == AppOrigin.Portable) return "Found in a folder; it has no installer or uninstaller. Use the ⋯ menu to open its folder.";
        if (package.IsCorrelated) return $"Matched to WinGet’s {package.CatalogId}: up to date.";
        return "";
    }

    /// <summary>
    /// What a row offers beside Update and Uninstall, so an app with no package-manager update still has a way forward without every row growing a button.
    /// Empty when there is nothing worth a menu. Whatever is listed also gets "Copy details".
    /// </summary>
    public static IReadOnlyList<RowAction> Fallbacks(ManagedPackage package)
    {
        var actions = new List<RowAction>();
        // The command is only copied: pacman.exe is unsigned and can end its own terminal, so TidyWindow never runs it in the background.
        if (SelfManagedEnvironments.Find(package) is { Command: { Length: > 0 } command }) actions.Add(new("copy-update-cmd", $"Copy “{command}”", ""));
        if (package.ExternalLink is not null) actions.Add(new("release", "Get update (open the release page)", ""));
        // The app's own updater is always worth running for an app that keeps itself current, even when no newer version was found.
        if (package.HasNativeUpdater && !package.CanQueueUpdate && !package.Held && package.Updatable) actions.Add(new("run-updater", "Check for updates (run its updater)", ""));
        if (package.Origin == AppOrigin.StoreApp && !package.CanUpdateFromStore) actions.Add(new("store", "Open in Microsoft Store", ""));
        if (package.UpdateUrl is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !package.CanQueueUpdate)
            actions.Add(new("website", "Open website", ""));
        if (package.InstallLocation is { Length: > 0 } && Path.IsPathFullyQualified(package.InstallLocation) && (package.Origin != AppOrigin.Package || actions.Count > 0))
            actions.Add(new("folder", "Open install folder", ""));
        if (actions.Count > 0) actions.Add(new("copy", "Copy details", ""));
        return actions;
    }

    /// <summary>The text "Copy details" puts on the clipboard: everything the page knows that helps someone find or fix the app.</summary>
    public static string Details(ManagedPackage package)
    {
        var lines = new List<string> { package.Name, $"Id: {package.Id}", $"Version: {(package.Version.Length > 0 ? package.Version : "Unknown")}" };
        if (package.AvailableVersion is { Length: > 0 } available) lines.Add($"Available: {available}");
        if (package.CatalogId is { Length: > 0 } catalog) lines.Add($"WinGet package: {catalog}");
        if (package.Publisher is { Length: > 0 } publisher) lines.Add($"Publisher: {publisher}");
        if (package.InstallLocation is { Length: > 0 } location) lines.Add($"Folder: {location}");
        if (package.UpdateUrl is { Length: > 0 } update) lines.Add($"Website: {update}");
        if (package.ProductCode is { Length: > 0 } code) lines.Add($"Product code: {code}");
        return string.Join(Environment.NewLine, lines);
    }
}
