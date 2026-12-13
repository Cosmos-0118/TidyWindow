using Package = Windows.ApplicationModel.Package;
using Windows.Management.Deployment;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Lists the current user's Store (MSIX) apps for the Debloat page in this process, through Windows' own package manager: a few dozen milliseconds, where starting Windows PowerShell for
/// Get-AppxPackage takes about a second. Only what the page needs is read for each package (its name, full name, family, whether it is a framework and its folder); the name a package shows is a separate
/// resource lookup costing about 5 ms, so it is only read for the few apps that nothing in the catalog speaks for (see <see cref="DisplayNames"/>).
/// Resource packages and bundles are not apps and are left out. Anything the package manager refuses ends in null, and the page falls back to PowerShell.
/// </summary>
public static class WindowsDebloatPackageReader
{
    private static readonly object Gate = new();
    // The packages of the last read, by name, so a display name can be asked of the package that was already found instead of listing them all again.
    private static Dictionary<string, Package> last = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<AppxFact>? Read()
    {
        Package[] packages;
        try { packages = [.. new PackageManager().FindPackagesForUser("")]; }
        catch (Exception ex) when (IsExpected(ex)) { return null; }
        var facts = new List<AppxFact>(packages.Length);
        var byName = new Dictionary<string, Package>(packages.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            try
            {
                if (package.IsResourcePackage || package.IsBundle) continue;
                var id = package.Id;
                facts.Add(new(id.Name, id.FullName, id.FamilyName, false, package.IsFramework, [], Safe(() => package.InstalledPath) ?? ""));
                byName[id.Name] = package;
            }
            // One package that cannot be read (removed while listing) is skipped; the rest are still good.
            catch (Exception ex) when (IsExpected(ex)) { }
        }
        lock (Gate) last = byName;
        return facts;
    }

    /// <summary>The name each of these packages shows, for the ones found by the last <see cref="Read"/>. A name that is only a resource reference, or cannot be read, is left out.</summary>
    public static IReadOnlyDictionary<string, string> DisplayNames(IReadOnlyList<string> packageNames)
    {
        Dictionary<string, Package> known;
        lock (Gate) known = last;
        var wanted = packageNames.Where(known.ContainsKey).ToList();
        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // A handful of packages, each about 5 ms and independent of the others.
        Parallel.ForEach(wanted, name =>
        {
            if (Safe(() => known[name].DisplayName) is { Length: > 0 } text && !text.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) found[name] = text;
        });
        return found;
    }

    private static string? Safe(Func<string?> read)
    {
        try { return read(); }
        catch (Exception ex) when (IsExpected(ex)) { return null; }
    }

    private static bool IsExpected(Exception ex) =>
        ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or FileNotFoundException or NotSupportedException or PlatformNotSupportedException or ArgumentException;
}
