using Windows.ApplicationModel;
using Windows.Management.Deployment;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The Store (MSIX) apps installed for the current user, read in process. The packages Windows has registered are listed from the registry (a few milliseconds), and only a package never seen before
/// is asked of Windows' own package manager API (a name needs a resource lookup, about 5 ms each); everything learned is kept on disk (see <see cref="CachedAppxInventory"/>). Without a readable
/// registry the package manager is asked for every package, which takes about 185 ms and starts nothing. Frameworks (VCLibs, UI.Xaml…), resource packages and bundles are not apps and are left out;
/// everything else is returned, including Windows' own packages (marked <see cref="AppxPackageInfo.SystemSigned"/>) so callers can choose.
/// </summary>
public sealed class WindowsAppxInventory : IAppxInventory
{
    private readonly CachedAppxInventory cached;

    /// <param name="cachePath">Where the details of known packages are kept. Null keeps them for this run only.</param>
    public WindowsAppxInventory(string? cachePath = null) => cached = new(WindowsPackageRegistry.Enumerate, ReadNamed, ReadAll, cachePath);

    public IReadOnlyList<AppxPackageInfo> Read() => cached.Read();

    private static IReadOnlyList<AppxPackageInfo> ReadAll()
    {
        Windows.ApplicationModel.Package[] packages;
        try { packages = [.. new PackageManager().FindPackagesForUser("")]; }
        // No package manager (a very old or locked-down Windows): there is simply no Store list from here.
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or PlatformNotSupportedException) { return []; }
        // Each package's display name and folder are separate calls into Windows (a name needs a resource lookup), about 5 ms each; the packages are independent, so they are read side by side.
        var read = new AppxPackageInfo?[packages.Length];
        Parallel.For(0, packages.Length, i => read[i] = Describe(packages[i])?.Info);
        return [.. read.Where(x => x is not null).Select(x => x!)];
    }

    /// <summary>For each full name, what the package manager says: details, "not an app", or null when it knows no such package for this user.</summary>
    private static IReadOnlyList<AppxLookup?> ReadNamed(IReadOnlyList<string> fullNames)
    {
        PackageManager manager;
        try { manager = new(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or PlatformNotSupportedException) { return new AppxLookup?[fullNames.Count]; }
        var read = new AppxLookup?[fullNames.Count];
        Parallel.For(0, fullNames.Count, i =>
        {
            try { read[i] = manager.FindPackageForUser("", fullNames[i]) is { } package ? Describe(package) : null; }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or FileNotFoundException or ArgumentException) { }
        });
        return read;
    }

    /// <summary>The package's details, <c>Info</c> null for a framework, resource package or bundle, or null when they cannot be read.</summary>
    private static AppxLookup? Describe(Windows.ApplicationModel.Package package)
    {
        try
        {
            if (package.IsFramework || package.IsResourcePackage || package.IsBundle) return new(null);
            var id = package.Id;
            var version = id.Version;
            var system = package.SignatureKind == PackageSignatureKind.System;
            // Windows' own packages are never listed as apps, so what only an app list needs (its name) is not read for them.
            return new(new(id.Name, !system && Safe(() => package.DisplayName) is { Length: > 0 } display ? display : id.Name,
                !system && Safe(() => package.PublisherDisplayName) is { Length: > 0 } publisher ? publisher : id.Publisher, id.FamilyName, id.FullName, $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}",
                StoreSigned: package.SignatureKind == PackageSignatureKind.Store, SystemSigned: system, InstallLocation: Safe(() => package.InstalledLocation.Path)));
        }
        // One package whose details cannot be read (removed while listing, or no access) is skipped; the rest are still good.
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or FileNotFoundException) { return null; }
    }

    private static string? Safe(Func<string?> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or FileNotFoundException) { return null; }
    }
}
