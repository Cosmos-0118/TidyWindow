using Windows.ApplicationModel;
using Windows.Management.Deployment;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The Store (MSIX) apps installed for the current user, read in process through Windows' own package manager API. It takes about 15 ms and starts nothing, where
/// <c>Get-AppxPackage</c> in PowerShell takes a second or two just to start. Frameworks (VCLibs, UI.Xaml…), resource packages and bundles are not apps and are left out;
/// everything else is returned, including Windows' own packages (marked <see cref="AppxPackageInfo.SystemSigned"/>) so callers can choose.
/// </summary>
public sealed class WindowsAppxInventory : IAppxInventory
{
    public IReadOnlyList<AppxPackageInfo> Read()
    {
        Windows.ApplicationModel.Package[] packages;
        try { packages = [.. new PackageManager().FindPackagesForUser("")]; }
        // No package manager (a very old or locked-down Windows): there is simply no Store list from here.
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or PlatformNotSupportedException) { return []; }
        // Each package's display name and folder are separate calls into Windows (a name needs a resource lookup), about 5 ms each; the packages are independent, so they are read side by side.
        var read = new AppxPackageInfo?[packages.Length];
        Parallel.For(0, packages.Length, i =>
        {
            try
            {
                var package = packages[i];
                if (package.IsFramework || package.IsResourcePackage || package.IsBundle) return;
                var id = package.Id;
                var version = id.Version;
                var system = package.SignatureKind == PackageSignatureKind.System;
                // Windows' own packages are never listed as apps, so what only an app list needs (its name) is not read for them.
                read[i] = new(id.Name, !system && Safe(() => package.DisplayName) is { Length: > 0 } display ? display : id.Name,
                    !system && Safe(() => package.PublisherDisplayName) is { Length: > 0 } publisher ? publisher : id.Publisher, id.FamilyName, id.FullName, $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}",
                    StoreSigned: package.SignatureKind == PackageSignatureKind.Store, SystemSigned: system, InstallLocation: Safe(() => package.InstalledLocation.Path));
            }
            // One package whose details cannot be read (removed while listing, or no access) is skipped; the rest are still good.
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or FileNotFoundException) { }
        });
        return [.. read.Where(x => x is not null).Select(x => x!)];
    }

    private static string? Safe(Func<string?> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or FileNotFoundException) { return null; }
    }
}
