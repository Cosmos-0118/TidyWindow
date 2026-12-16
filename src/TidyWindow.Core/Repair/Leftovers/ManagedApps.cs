using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Reads the programs that a launcher or package manager keeps without a list entry of their own: Steam games (only those with an <c>appmanifest_*.acf</c>, which is what
/// Steam writes for an installed game), Scoop apps and Chocolatey packages. Read-only, and every read that fails counts as nothing found.
/// </summary>
public static partial class ManagedAppReader
{
    private const int MaxApps = 4000;

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex LibraryPath();
    [GeneratedRegex("\"installdir\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex InstallDir();
    [GeneratedRegex("\"name\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex GameName();

    /// <summary>Every Steam library folder (the Steam folder itself, and each <c>path</c> in its <c>libraryfolders.vdf</c>) that exists.</summary>
    public static IReadOnlyList<string> SteamLibraries(IEnumerable<string> steamRoots)
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in steamRoots)
        {
            if (LeftoverSafety.Norm(root) is not { } steam) continue;
            libraries.Add(steam);
            var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            try
            {
                if (!File.Exists(vdf)) continue;
                foreach (Match match in LibraryPath().Matches(File.ReadAllText(vdf)))
                    if (LeftoverSafety.Norm(match.Groups[1].Value.Replace(@"\\", @"\")) is { } library) libraries.Add(library);
            }
            catch (Exception ex) when (IsReadFailure(ex)) { }
        }
        return [.. libraries.Where(x => SafeExists(Path.Combine(x, "steamapps")))];
    }

    /// <summary>The <c>steamapps\common</c> folder of each library.</summary>
    public static IReadOnlyList<string> SteamCommonFolders(IEnumerable<string> libraries) => [.. libraries.Select(x => Path.Combine(x, "steamapps", "common")).Where(SafeExists)];

    /// <summary>The Steam games that really are installed: one per <c>appmanifest_*.acf</c>, with the folder the manifest names. A folder in <c>common</c> with no manifest is not listed.</summary>
    public static IReadOnlyList<ManagedApp> Steam(IEnumerable<string> libraries)
    {
        var games = new List<ManagedApp>();
        foreach (var library in libraries)
        {
            var steamapps = Path.Combine(library, "steamapps");
            try
            {
                if (!Directory.Exists(steamapps)) continue;
                foreach (var manifest in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
                {
                    if (games.Count >= MaxApps) return games;
                    var text = File.ReadAllText(manifest);
                    var installDir = InstallDir().Match(text) is { Success: true } dir ? dir.Groups[1].Value.Trim() : "";
                    var name = GameName().Match(text) is { Success: true } title ? title.Groups[1].Value.Trim() : "";
                    if (installDir.Length == 0 || installDir.IndexOfAny(['\\', '/']) >= 0 || installDir.Contains("..")) continue;
                    games.Add(new(name.Length > 0 ? name : installDir, "Steam", Path.Combine(steamapps, "common", installDir)));
                }
            }
            catch (Exception ex) when (IsReadFailure(ex)) { }
        }
        return games;
    }

    /// <summary>The Scoop apps under each Scoop folder (<c>apps\*</c>); Scoop itself is not one of them.</summary>
    public static IReadOnlyList<ManagedApp> Scoop(IEnumerable<string> scoopRoots) =>
        Folders(scoopRoots, "apps", "Scoop", name => !name.Equals("scoop", StringComparison.OrdinalIgnoreCase));

    /// <summary>The Chocolatey packages under each Chocolatey folder (<c>lib\*</c>).</summary>
    public static IReadOnlyList<ManagedApp> Chocolatey(IEnumerable<string> chocolateyRoots) => Folders(chocolateyRoots, "lib", "Chocolatey", _ => true);

    private static List<ManagedApp> Folders(IEnumerable<string> roots, string sub, string source, Func<string, bool> keep)
    {
        var found = new List<ManagedApp>();
        foreach (var root in roots)
        {
            try
            {
                var folder = Path.Combine(root, sub);
                if (!Directory.Exists(folder)) continue;
                foreach (var app in Directory.EnumerateDirectories(folder))
                {
                    var name = Path.GetFileName(app);
                    if (found.Count < MaxApps && name.Length > 0 && keep(name)) found.Add(new(name, source, app));
                }
            }
            catch (Exception ex) when (IsReadFailure(ex)) { }
        }
        return found;
    }

    private static bool SafeExists(string path)
    {
        try { return Directory.Exists(path); }
        catch (Exception ex) when (IsReadFailure(ex)) { return false; }
    }

    private static bool IsReadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
