using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Tells an app's own program apart from the helper binaries that sit beside it: installers, bootstrappers, updaters, uninstallers, crash reporters. Windows apps often register
/// such a helper as their icon (Roblox: <c>RobloxPlayerInstaller.exe</c>, version 1.6.0.0, while the client is <c>RobloxPlayerBeta.exe</c>, version 0.749.0.7491426; Squirrel apps:
/// <c>Update.exe</c>), so reading "the version of the icon's program" reports the installer framework's version instead of the app's. The one classification here is shared by the
/// version reader, the portable-app scan and everything else that has to choose "the program" of a folder.
/// </summary>
public static partial class AppBinaryClassifier
{
    // Names that are a helper whatever else surrounds them (RobloxPlayerInstaller, VBCABLE_Setup_x64, unins000, MicrosoftEdgeUpdater, BraveCrashHandler).
    [GeneratedRegex(@"installer|setup|uninstall|updater|bootstrap|crash_?handler|crash_?reporter|crashpad|squirrel", RegexOptions.IgnoreCase)]
    private static partial Regex Anywhere();

    // Names that are a helper only as a whole word or as the start of the name (unins000, update, dotnet-install, vc_redist.x64).
    [GeneratedRegex(@"^(?:unins\w*|update\w*|vc_?redist[\w.\-]*|crash\w*|notification_helper|elevat\w*|chrome_proxy|dotnet\w*|msiexec|cmd|powershell|pwsh_?update|install\w*)\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex Prefix();

    // What an installer's own version details say about the file ("Roblox Player Installer", "Setup Launcher"), judged as whole words.
    [GeneratedRegex(@"\b(?:installer|setup|uninstaller|uninstall|updater|bootstrapper)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DescribedAs();

    /// <summary>
    /// True for an installer, bootstrapper, setup program, uninstaller, updater (Squirrel's <c>Update.exe</c>), crash handler or stub, judged by its file name and, when the file's version
    /// details are given, by what they call the file.
    /// </summary>
    public static bool IsAuxiliaryExecutable(string fileName, FileVersionInfo? info = null) =>
        IsAuxiliaryExecutable(fileName, info is null ? null : new FileDetails(info.ProductVersion, info.FileVersion, info.FileDescription, info.OriginalFilename, info.ProductName, info.CompanyName));

    /// <summary>The same, with the file's version details as <see cref="LocalMetadataCache"/> keeps them.</summary>
    public static bool IsAuxiliaryExecutable(string fileName, FileDetails? info)
    {
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(name)) return false;
        if (Prefix().IsMatch(name) || Anywhere().IsMatch(Path.GetFileNameWithoutExtension(name))) return true;
        if (info is null) return false;
        return DescribedAs().IsMatch(info.FileDescription ?? "") || Anywhere().IsMatch(Path.GetFileNameWithoutExtension(info.OriginalFilename ?? ""));
    }

    /// <summary>A file whose job is to install or remove something (Setup, Installer, Unins…): never an app's own version, even as a last resort.</summary>
    public static bool IsInstallerStub(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return Regex.IsMatch(name, @"installer|setup|uninstall|^unins", RegexOptions.IgnoreCase);
    }

    /// <summary>A dotted version taken from a file's version text ("1, 2, 3, 4" and "1.2.3+build" both work), or null when it has none or is all zeros.</summary>
    public static string? CleanVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = Regex.Match(text.Replace(", ", ".").Replace(',', '.').Trim(), @"^\d+(?:\.\d+){0,3}");
        return match.Success && match.Value.Any(c => c is >= '1' and <= '9') ? match.Value : null;
    }

    /// <summary>
    /// The version of a program file: its product version, or its file version when that is the more specific of the two (a product version of "1" or "1.0.0.0" beside a file version of
    /// "5.3.2.1"). Comma-separated forms ("0, 749, 0, 7491426") are written with dots.
    /// </summary>
    public static string? VersionOf(string file)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(file);
            return Prefer(CleanVersion(info.ProductVersion), CleanVersion(info.FileVersion));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static string? Prefer(string? product, string? file)
    {
        if (product is null) return file;
        if (file is null) return product;
        return Specific(file) > Specific(product) ? file : product;
    }

    private static int Specific(string version) => version.Split('.').Count(x => x.Any(c => c is >= '1' and <= '9'));

    /// <summary>
    /// The program of an install folder, for reading its version: the executables of the folder itself and, for a Squirrel or Velopack app, of its newest <c>app-*</c> folder and its
    /// <c>current</c> folder, without the helpers. The one named like the app wins; failing that the only one; failing that the biggest, which is the program and not a launcher.
    /// </summary>
    public static string? FindApplication(string folder, string? displayName)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            var found = new List<string>();
            void Collect(string where) => found.AddRange(Directory.EnumerateFiles(where, "*.exe", SearchOption.TopDirectoryOnly).Where(x => !IsAuxiliaryExecutable(x)).Take(32));
            Collect(folder);
            foreach (var inner in InnerAppFolders(folder)) Collect(inner);
            if (found.Count == 0) return null;
            if (found.Count == 1) return found[0];
            var key = Alnum(displayName);
            if (key.Length >= 3)
            {
                var named = found.Where(x => Alnum(Path.GetFileNameWithoutExtension(x)) is { Length: >= 3 } stem && (stem == key || key.Contains(stem, StringComparison.Ordinal) || stem.Contains(key, StringComparison.Ordinal)))
                    .OrderBy(x => Math.Abs(Alnum(Path.GetFileNameWithoutExtension(x)).Length - key.Length)).ToArray();
                if (named.Length > 0) return named[0];
            }
            return found.OrderByDescending(x => new FileInfo(x).Length).First();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The folders a Squirrel/Velopack app keeps its program in: the highest <c>app-1.2.3</c> and <c>current</c>.</summary>
    private static IEnumerable<string> InnerAppFolders(string folder)
    {
        var apps = Directory.EnumerateDirectories(folder, "app-*").Select(x => (Path: x, Version: Path.GetFileName(x)[4..].TrimStart('v', 'V')))
            .Where(x => PackageVersionComparer.IsComparable(x.Version)).ToList();
        apps.Sort((a, b) => PackageVersionComparer.Compare(b.Version, a.Version) ?? 0);
        if (apps.Count > 0) yield return apps[0].Path;
        var current = Path.Combine(folder, "current");
        if (Directory.Exists(current)) yield return current;
    }

    private static string Alnum(string? text) => text is null ? "" : new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
