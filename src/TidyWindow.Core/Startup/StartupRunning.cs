namespace TidyWindow.Next.Core;

/// <summary>
/// Decides whether a startup item is running right now. A program is found by its file (spelled one way, so <c>CNext\\cncmd.exe</c> is <c>CNext\cncmd.exe</c>); a service by its
/// name, because many live inside a shared host that says nothing about them; a Store app by its package, because the program its startup task names is often a launcher that
/// starts the real app and ends.
/// </summary>
public static class StartupRunning
{
    /// <summary>What is running on the PC, read once and asked about many times.</summary>
    public sealed record State(Func<string, bool> Image, Func<string, bool> Service, Func<string, bool> Family);

    public static State Read(IStartupSystem system)
    {
        ISet<string> images = system.RunningImages(), services = system.RunningServices(), families = system.RunningPackageFamilies();
        return new(images.Contains, services.Contains, families.Contains);
    }

    /// <summary>
    /// What is running, taken from a process snapshot someone has just read (so the process list is not read again) and the services from the system. Same answers as
    /// <see cref="Read"/> on a real PC, in about a quarter of the time.
    /// </summary>
    public static State Read(IStartupSystem system, ProcessSnapshot snapshot)
    {
        var services = system.RunningServices();
        return new(snapshot.CanonicalPaths.Contains, services.Contains, snapshot.ActivePackageFamilies.Contains);
    }

    private static bool IsVersionFolder(string name) => name.StartsWith("app-", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "current", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The files that mean this item is running: the program itself in canonical spelling and, for an app that keeps each version in its own folder (Squirrel and Velopack:
    /// <c>app-1.0.9001</c>, <c>current</c>), the same program in the folders beside it, because an app that updated itself while it ran is still running from the old folder.
    /// Nothing else in the folders around a program counts: a game under Steam does not make Steam run.
    /// </summary>
    public static IReadOnlyList<string> Candidates(IStartupSystem system, string exe)
    {
        var canonical = CanonicalPath.Normalize(exe);
        if (canonical.Length == 0) return [];
        var files = new List<string> { canonical };
        if (!string.Equals(exe, canonical, StringComparison.Ordinal)) files.Add(exe);
        var folder = Path.GetDirectoryName(canonical);
        var parent = folder is null ? null : Path.GetDirectoryName(folder);
        if (folder is null || parent is null || !IsVersionFolder(Path.GetFileName(folder))) return files;
        var leaf = Path.GetFileName(canonical);
        foreach (var sibling in system.Subfolders(parent))
            if (IsVersionFolder(Path.GetFileName(sibling.TrimEnd('\\'))) && Path.Combine(sibling, leaf) is var other && !files.Contains(other, StringComparer.OrdinalIgnoreCase)) files.Add(other);
        return files;
    }

    /// <summary>The answer for one item, with each fact asked for only when the kind of item needs it.</summary>
    public static bool Is(IStartupSystem system, StartupKind kind, string exe, string key, Func<string, bool> pathRunning, Func<string, bool> serviceRunning, Func<string, bool> packageRunning)
    {
        if (kind == StartupKind.Service && key.Length > 0 && serviceRunning(key)) return true;
        if (kind == StartupKind.StoreApp && FamilyOf(key) is { Length: > 0 } family && packageRunning(family)) return true;
        // A launcher (cmd, PowerShell...) with nothing found behind it says nothing about the item.
        if (exe.Length == 0 || StartupGuard.IsLauncher(exe)) return false;
        foreach (var file in Candidates(system, exe)) if (pathRunning(file)) return true;
        return false;
    }

    /// <summary>The package family of a Store startup item's key (<c>Family|TaskId</c>).</summary>
    public static string FamilyOf(string key)
    {
        var split = key.IndexOf('|');
        return split < 0 ? key : key[..split];
    }

    public static bool Is(IStartupSystem system, StartupEntry entry, State state) => Is(system, entry.Kind, entry.ExePath, entry.Key, state.Image, state.Service, state.Family);

    /// <summary>Whether each entry is running, by id, from one read of what is running (or from <paramref name="snapshot"/> when one was just read). Nothing about the entries is read again.</summary>
    public static Dictionary<string, bool> Evaluate(IStartupSystem system, IEnumerable<StartupEntry> entries, ProcessSnapshot? snapshot = null)
    {
        var state = snapshot is null ? Read(system) : Read(system, snapshot);
        var answers = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries) answers[entry.Id] = Is(system, entry, state);
        return answers;
    }

    /// <summary>The processes that make an entry count as running, for the monitor to wait on. Services are watched by name instead, so they give none.</summary>
    public static IEnumerable<int> Pids(IStartupSystem system, StartupEntry entry, ProcessSnapshot snapshot)
    {
        if (entry.Kind == StartupKind.Service) return [];
        var found = new HashSet<int>();
        if (entry.ExePath.Length > 0 && !StartupGuard.IsLauncher(entry.ExePath))
            foreach (var pid in snapshot.PidsOfPaths(Candidates(system, entry.ExePath).ToHashSet(StringComparer.OrdinalIgnoreCase))) found.Add(pid);
        if (entry.Kind == StartupKind.StoreApp && FamilyOf(entry.Key) is { Length: > 0 } family && snapshot.ActivePackageFamilies.Contains(family))
            foreach (var process in snapshot.Processes)
                if (string.Equals(process.PackageFamily, family, StringComparison.OrdinalIgnoreCase) && snapshot.ActivePackageFamilies.Contains(family) && process.Path is not null && !IsWindowsHost(process)) found.Add(process.Pid);
        return found;
    }

    private static bool IsWindowsHost(ProcessRecord process) =>
        process.Name is "RuntimeBroker" or "backgroundTaskHost" or "ApplicationFrameHost" or "svchost" or "dllhost"
        || process.Path!.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase);
}
