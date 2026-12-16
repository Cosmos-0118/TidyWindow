namespace TidyWindow.Next.Core;

/// <summary>One program that is installed (a list entry, a Windows Installer product or a Store app), reduced to the names a leftover could be mistaken for.</summary>
public sealed record ActiveApp(string Name, string NameCompact, string PublisherCompact, string LeafCompact, string Key, string ProductCode);

/// <summary>
/// Everything that is in use on the PC, built once per scan: installed programs (hidden ones too), Windows Installer products, Store apps, running programs, services, shortcuts that still work
/// and the folders on PATH. A folder that is, holds, or sits inside any of them is never a leftover; <see cref="FolderVeto"/> says why not.
/// </summary>
public sealed class InstalledFootprintIndex
{
    private readonly ILeftoverSystem system;
    private readonly LeftoverRoots roots;
    private readonly List<(string Path, string Why)> active = [];
    private readonly List<ActiveApp> apps = [];
    private readonly HashSet<string> bases;

    /// <param name="ignore">List entries that belong to the app being swept for, which is gone: their dead record must not protect the folders it names.</param>
    public InstalledFootprintIndex(ActiveFootprint footprint, ILeftoverSystem system, Func<UninstallEntry, bool>? ignore = null)
    {
        this.system = system;
        roots = system.Roots();
        bases = new(StringComparer.OrdinalIgnoreCase);
        void Base(string? path) { if (LeftoverSafety.Norm(path) is { } full) bases.Add(full); }
        foreach (var root in roots.ProgramFiles) Base(root);
        Base(roots.LocalPrograms); Base(roots.AppDataRoaming); Base(roots.AppDataLocal); Base(roots.AppDataLocalLow); Base(roots.ProgramData); Base(roots.UserProfile); Base(roots.Windows);
        Base(Path.Combine(roots.Windows, "System32")); Base(Path.Combine(roots.Windows, "SysWOW64"));
        foreach (var entry in footprint.Entries)
        {
            if (ignore?.Invoke(entry) == true) continue;
            if (entry.Name.Length > 0 || entry.InstallLocation.Length > 0)
                apps.Add(new(entry.Name, LeftoverMatcher.Compact(entry.Name), LeftoverMatcher.PublisherCompact(entry.Publisher), LeftoverMatcher.Compact(LeftoverMatcher.LeafOf(entry.InstallLocation)), entry.Key, LeftoverMatcher.GuidOf(entry.KeyName)));
            Add(entry.InstallLocation, $"{Label(entry.Name)} is installed here");
            AddFile(entry.DisplayIcon, $"{Label(entry.Name)} is installed here");
            AddFile(entry.UninstallString, $"{Label(entry.Name)} is installed here");
        }
        foreach (var product in footprint.Products)
            apps.Add(new(product.Name, LeftoverMatcher.Compact(product.Name), LeftoverMatcher.PublisherCompact(product.Publisher), "", "", LeftoverMatcher.GuidOf(product.Code)));
        foreach (var package in footprint.Packages)
        {
            apps.Add(new(package.DisplayName, LeftoverMatcher.Compact(package.DisplayName), LeftoverMatcher.PublisherCompact(package.Publisher), LeftoverMatcher.Compact(package.Name), package.FullName, ""));
            Add(package.InstallLocation, $"{Label(package.DisplayName)} is a Store app installed here");
        }
        foreach (var file in footprint.ProcessFiles) AddFile(file, "A program running from here is open right now", parent: true);
        foreach (var file in footprint.ServiceFiles) AddFile(file, "A Windows service runs from here");
        foreach (var link in footprint.Shortcuts)
        {
            if (link.Unreadable || link.ShellTarget || link.Unparsed || link.Target.Length == 0) continue;
            var target = LeftoverSafety.FileIn(link.Target, system.Expand);
            if (target is not null && (system.FileExists(target) || system.FolderExists(target))) AddFile(target, "A working shortcut points here");
        }
        foreach (var folder in footprint.PathFolders) Add(folder, "A folder on PATH");
    }

    private static string Label(string name) => name.Length == 0 ? "A program" : name;

    private void Add(string? path, string why)
    {
        var full = LeftoverSafety.Norm(system.Expand(path ?? ""));
        if (full is null || bases.Contains(full) || LeftoverSafety.IsRoot(full)) return;
        active.Add((full, why));
    }

    private void AddFile(string? command, string why, bool parent = false)
    {
        var file = LeftoverSafety.FileIn(command, system.Expand);
        if (file is null) return;
        var folder = Path.GetDirectoryName(file);
        if (folder is null) return;
        Add(folder, why);
        if (parent && Path.GetDirectoryName(folder) is { } above) Add(above, why);
    }

    public IReadOnlyList<ActiveApp> Apps => apps;
    public IReadOnlyList<string> ActivePaths => [.. active.Select(x => x.Path)];

    /// <summary>Why this folder must not be touched, or null. Checked in this order: where it is, what it is, whether it is a link, whether its drive is there, and whether anything uses it.</summary>
    public string? FolderVeto(string path, FolderFacts? facts = null)
    {
        var full = LeftoverSafety.Norm(path);
        if (full is null) return "That is not a full path.";
        foreach (var own in roots.Self)
            if (LeftoverSafety.Norm(own) is { } mine && LeftoverSafety.Related(full, mine)) return "That is TidyWindow's own folder.";
        if (full.Contains("TidyWindow", StringComparison.OrdinalIgnoreCase)) return "That is TidyWindow's own folder.";
        if (bases.Contains(full) || LeftoverSafety.IsRoot(full)) return "That is a folder Windows keeps for every program.";
        if (LeftoverSafety.IsProtectedFolderName(Path.GetFileName(full))) return "That is a folder Windows or a shared runtime owns.";
        if (Path.GetDirectoryName(full) is { } parent && !bases.Contains(parent) && Path.GetFileName(parent) is { Length: > 0 } vendor && LeftoverSafety.IsProtectedFolderName(vendor)) return "That sits inside a folder Windows or a shared runtime owns.";
        if (facts is { IsReparsePoint: true } || facts is { HasReparseAncestor: true }) return "That folder is a link to somewhere else.";
        if (!system.DriveAvailable(full)) return "Its drive is not connected right now.";
        foreach (var (root, why) in active)
            if (LeftoverSafety.Related(full, root)) return why + ".";
        return null;
    }

    public bool Blocks(string path) => FolderVeto(path) is not null;

    /// <summary>Whether this key's name is one Windows, a driver or TidyWindow owns, or which sits inside one.</summary>
    public static string? KeyVeto(string key)
    {
        var parts = key.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return "That is not a program's own key.";
        if (!parts[0].Equals("HKCU", StringComparison.OrdinalIgnoreCase) && !parts[0].Equals("HKLM", StringComparison.OrdinalIgnoreCase)) return "That is not in the registry hives TidyWindow reads.";
        var index = 1;
        while (index < parts.Length && IsStructural(parts, index)) index++;
        if (index >= parts.Length) return "That is not a program's own key.";
        if (parts[index..].Any(x => x.Contains("TidyWindow", StringComparison.OrdinalIgnoreCase))) return "That is TidyWindow's own key.";
        // The vendor and the program name: either being a Windows or driver key puts the whole key off limits.
        if (LeftoverSafety.IsProtectedKeyName(parts[index])) return "That is a key Windows or a driver owns.";
        return null;
    }

    // SOFTWARE, WOW6432Node and the VirtualStore prefix are the way in to a program's key, not part of its name.
    private static bool IsStructural(string[] parts, int index)
    {
        var name = parts[index];
        if (name.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase) && index == 1) return true;
        if (name.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Equals("Classes", StringComparison.OrdinalIgnoreCase) && index == 2 && index + 2 < parts.Length && parts[index + 1].Equals("VirtualStore", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Equals("VirtualStore", StringComparison.OrdinalIgnoreCase) && index == 3) return true;
        if (name.Equals("MACHINE", StringComparison.OrdinalIgnoreCase) && index == 4 && parts[3].Equals("VirtualStore", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase) && index == 5 && parts[4].Equals("MACHINE", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The apps still installed that go by something like <paramref name="compact"/>: another program with the same or an overlapping name. <paramref name="own"/> are the app's own records, which do not count.</summary>
    public IReadOnlyList<ActiveApp> Similar(string compact, Func<ActiveApp, bool>? own = null)
    {
        if (compact.Length < 4) return [];
        var found = new List<ActiveApp>();
        foreach (var app in apps)
        {
            if (own?.Invoke(app) == true) continue;
            if (app.NameCompact.Length == 0) continue;
            var same = app.NameCompact == compact || app.LeafCompact == compact;
            var overlap = compact.Length >= 5 && app.NameCompact.Length >= 5 && (app.NameCompact.Contains(compact, StringComparison.Ordinal) || compact.Contains(app.NameCompact, StringComparison.Ordinal));
            if (same || overlap) found.Add(app);
        }
        return found;
    }

    /// <summary>Whether another installed program is made by this publisher.</summary>
    public bool OtherAppBy(string publisherCompact, Func<ActiveApp, bool>? own = null) =>
        publisherCompact.Length >= 3 && apps.Any(x => own?.Invoke(x) != true && x.PublisherCompact == publisherCompact);

    /// <summary>Whether a program called this is installed or has a Store package right now.</summary>
    public bool IsInstalled(string compact) => compact.Length >= 4 && apps.Any(x => x.NameCompact == compact || x.LeafCompact == compact);
}
