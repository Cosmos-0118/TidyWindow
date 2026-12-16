using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>Whether a folder the person picked may be searched for projects, and if not, why (in words fit to show them).</summary>
/// <param name="Path">The full path, when valid; otherwise what was given.</param>
public sealed record ProjectRootValidation(bool IsValid, string Path, string? Reason);

/// <summary>The build outputs found for one project, ready to be scanned as one cleanup item.</summary>
/// <param name="Rule">A Review rule named after the project; it cleans whole folders and removes each once it is empty.</param>
/// <param name="ProjectPath">The folder the project is named after: its Git repository, or the outermost folder with project files.</param>
/// <param name="Roots">The proven build output folders, which are the only folders the rule may touch.</param>
public sealed record ProjectArtifacts(CleanupRule Rule, string ProjectPath, IReadOnlyList<string> Roots);

/// <summary>
/// Finds build caches in folders the person added for their own code, with no false positives. It never matches a folder because of its name alone, and it works in three layers:
/// <list type="number">
/// <item>The added folder itself must be a sane place (not a drive, not Windows, not the profile, not a link, not inside version control).</item>
/// <item>A folder is a build output only when its project's marker file is next to it <em>and</em> it carries the build tool's own signature (<see cref="ProjectArtifactRules"/>).</item>
/// <item>Every candidate then passes the universal invariants (no links on the way, no version control inside, still a safe folder) and Git is asked whether it tracks any file in it. A folder with one tracked file
/// is left alone; if Git cannot answer, the folder is left alone too.</item>
/// </list>
/// Nothing is ever descended into once it is matched (a 60 GB <c>target</c> is not walked), links are never followed, and nothing is changed: the result is only a list of folders.
/// </summary>
public sealed class ProjectArtifactDiscovery(CleanupContext context)
{
    /// <summary>How many folders below the added one are searched.</summary>
    public const int MaxDepth = 10;

    /// <summary>Only used to ask the safety question every cleanup root goes through; the rules it makes are described below.</summary>
    private static readonly CleanupRule Probe = new() { Id = "project", Group = "Projects", Name = "Project", Level = CleanupLevel.Review, RemoveRoot = true };

    private sealed record Candidate(string Path, string Ecosystem, string ProjectDir);
    private sealed record Verified(string UserRoot, Candidate Candidate, string? GitRoot);

    // ---- Layer 1: the folder the person added ----

    /// <summary>Judges a folder the person picked. A folder is refused when it could hold more than projects: a drive, Windows, the user profile or a personal folder such as Documents, or anything that contains one.</summary>
    public ProjectRootValidation ValidateProjectRoot(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return Reject(folder ?? "", "No folder was chosen.");
        var text = folder.Trim().Trim('"');
        if (!Path.IsPathRooted(text)) return Reject(text, "That is not a full folder path.");
        string full;
        try { full = CleanupPaths.Normalize(text); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return Reject(text, "That is not a usable folder path."); }
        var drive = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(drive) || string.Equals(full, Path.TrimEndingDirectorySeparator(drive), StringComparison.OrdinalIgnoreCase)) return Reject(full, "A whole drive is too broad. Add the folder that holds your projects instead.");
        if (!Directory.Exists(full)) return Reject(full, "That folder is not there.");
        if (!CleanupPaths.IsPlainFolder(full)) return Reject(full, "That folder is a link or shortcut to another place. Add the real folder instead.");
        if (CleanupPaths.InVisualStudioDatastore(full)) return Reject(full, "That is Visual Studio's installer data, which is never cleaned.");
        var segments = full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(ProjectArtifactRules.IsVersionControl)) return Reject(full, "That folder is inside a version control folder (.git, .hg or .svn). Add the project folder instead.");
        foreach (var system in SystemFolders())
            if (CleanupPaths.IsInside(full, system) || string.Equals(full, system, StringComparison.OrdinalIgnoreCase)) return Reject(full, $"That folder belongs to Windows or installed programs ({system}), not to your projects.");
        foreach (var guarded in CleanupPaths.Protected(context))
        {
            if (string.Equals(full, guarded, StringComparison.OrdinalIgnoreCase)) return Reject(full, $"“{Path.GetFileName(guarded)}” is one of your personal or system folders, which is never scanned as a whole. Add a folder inside it that holds your projects instead.");
            if (CleanupPaths.IsInside(guarded, full)) return Reject(full, $"That folder holds {guarded}, which is never scanned as a whole. Add the folders that hold your projects instead.");
        }
        return CleanupPaths.IsSafeRoot(full, Probe, CleanupPaths.Protected(context)) ? new ProjectRootValidation(true, full, null) : Reject(full, "That folder cannot be scanned safely.");
    }

    private static ProjectRootValidation Reject(string path, string reason) => new(false, path, reason);

    private IEnumerable<string> SystemFolders()
    {
        foreach (var name in new[] { "WINDIR", "SystemRoot", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432" })
            if (context.Variable(name) is { Length: > 0 } value && Path.IsPathRooted(value)) yield return CleanupPaths.Normalize(value);
    }

    /// <summary>The valid folders, in full form and without repeats. A folder inside another one is dropped, so every project is walked once.</summary>
    public IReadOnlyList<string> NormalizeRoots(IEnumerable<string> folders)
    {
        var valid = folders.Select(ValidateProjectRoot).Where(x => x.IsValid).Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x.Length).ToList();
        var kept = new List<string>();
        foreach (var root in valid)
            if (!kept.Any(parent => CleanupPaths.IsInside(root, parent))) kept.Add(root);
        return kept;
    }

    // ---- Layers 2 and 3, and grouping ----

    /// <summary>Everything verified inside the folders, one result per project. Stops when asked.</summary>
    /// <param name="workers">Folders walked at once; the walk goes in Windows' background mode when <paramref name="background"/> is set.</param>
    public IReadOnlyList<ProjectArtifacts> Discover(IEnumerable<string> userFolders, int workers, bool background, CancellationToken cancellationToken = default)
    {
        var roots = NormalizeRoots(userFolders);
        var protectedPaths = CleanupPaths.Protected(context);
        var found = new List<(string Root, Candidate Candidate)>();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var candidate in Find(root, workers, background, cancellationToken)) found.Add((root, candidate));
        }
        var safe = found.Where(x => PassesInvariants(x.Root, x.Candidate.Path, protectedPaths)).DistinctBy(x => x.Candidate.Path, StringComparer.OrdinalIgnoreCase).ToList();
        // A folder inside another match can only come from a folder matched twice by different rules; the outer one wins.
        safe = safe.Where(x => !safe.Any(other => CleanupPaths.IsInside(x.Candidate.Path, other.Candidate.Path))).ToList();
        var verified = ExcludeTracked(safe, workers, background, cancellationToken);
        return Group(verified);
    }

    /// <summary>Layer 2: walks one added folder and returns what the ecosystem rules accept.</summary>
    private static List<Candidate> Find(string root, int workers, bool background, CancellationToken cancellationToken)
    {
        var found = new ConcurrentBag<Candidate>();
        if (DirListing.Read(root) is not { } listing) return [];
        var top = new DirNode(root, listing, null);
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers), CancellationToken = cancellationToken };
        // The background mode is set once per worker thread, not per folder.
        Parallel.ForEach(listing.Dirs.ToArray(), options, () => CleanupIo.Background.Begin(background), (name, _, scope) => { Visit(top, name, found, cancellationToken); return scope; }, scope => scope.Dispose());
        return [.. found];
    }

    private static void Visit(DirNode parent, string name, ConcurrentBag<Candidate> found, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ProjectArtifactRules.IsVersionControl(name)) return;
        var path = Path.Combine(parent.Path, name);
        if (DirListing.Read(path) is not { } listing) return;
        // A virtual environment holds a whole Python install: it is never searched and never matched.
        if (listing.HasFile("pyvenv.cfg")) return;
        var node = new DirNode(path, listing, parent);
        if (ProjectArtifactRules.Match(node) is { } match) { found.Add(new Candidate(path, match.Ecosystem, match.ProjectDir)); return; }
        // Installed packages hold no projects of the person's, and a node_modules that failed its check is not worth a walk of its own.
        if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || node.Depth >= MaxDepth) return;
        foreach (var child in listing.Dirs) Visit(node, child, found, cancellationToken);
    }

    /// <summary>Layer 3, the part that needs only the disk: never the added folder itself, no link on the way, a safe root, and no version control inside.</summary>
    private static bool PassesInvariants(string userRoot, string candidate, IReadOnlyList<string> protectedPaths)
    {
        if (!CleanupPaths.IsInside(candidate, userRoot) || string.Equals(candidate, userRoot, StringComparison.OrdinalIgnoreCase)) return false;
        if (!CleanupPaths.IsSafeRoot(candidate, Probe, protectedPaths)) return false;
        for (var folder = candidate; folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (!CleanupPaths.IsPlainFolder(folder)) return false;
            if (string.Equals(folder, userRoot, StringComparison.OrdinalIgnoreCase)) break;
        }
        return !(Exists(Path.Combine(candidate, ".git")) || Exists(Path.Combine(candidate, ".hg")) || Exists(Path.Combine(candidate, ".svn")));
    }

    private static bool Exists(string path) => Directory.Exists(path) || File.Exists(path);

    /// <summary>
    /// The Git guard. Candidates are grouped by the repository that holds them (a <c>.git</c> folder, or a file in a worktree or submodule) and Git is asked which of them hold tracked files; those are dropped.
    /// Without Git installed the checks above stand alone; when Git is there but fails or takes too long, the whole repository's candidates are dropped rather than risk a tracked file.
    /// </summary>
    private List<Verified> ExcludeTracked(List<(string Root, Candidate Candidate)> candidates, int workers, bool background, CancellationToken cancellationToken)
    {
        var repositories = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? RepositoryOf(string? folder)
        {
            if (string.IsNullOrEmpty(folder)) return null;
            if (repositories.TryGetValue(folder, out var known)) return known;
            var result = Exists(Path.Combine(folder, ".git")) ? folder : RepositoryOf(Path.GetDirectoryName(folder));
            repositories[folder] = result;
            return result;
        }

        var kept = new ConcurrentBag<Verified>();
        var byRepository = new Dictionary<string, List<(string Root, Candidate Candidate)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in candidates)
        {
            var repository = RepositoryOf(Path.GetDirectoryName(item.Candidate.Path));
            if (repository is null) { kept.Add(new Verified(item.Root, item.Candidate, null)); continue; }
            if (!byRepository.TryGetValue(repository, out var list)) byRepository[repository] = list = [];
            list.Add(item);
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers), CancellationToken = cancellationToken };
        Parallel.ForEach(byRepository, options, () => CleanupIo.Background.Begin(background), (entry, _, scope) =>
        {
            var (repository, items) = (entry.Key, entry.Value);
            var relative = items.ToDictionary(x => x.Candidate.Path, x => Path.GetRelativePath(repository, x.Candidate.Path).Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
            GitTrackedResult answer;
            try { answer = context.GitTracked(repository, [.. relative.Values], cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { answer = GitTrackedResult.Failed; }
            switch (answer.Status)
            {
                // Git is not installed: the proof of the layers above stands alone.
                case GitTrackedStatus.Unavailable:
                    foreach (var item in items) kept.Add(new Verified(item.Root, item.Candidate, repository));
                    break;
                case GitTrackedStatus.Checked:
                    foreach (var item in items)
                    {
                        var folder = relative[item.Candidate.Path];
                        if (!answer.TrackedFiles.Any(file => file.Equals(folder, StringComparison.OrdinalIgnoreCase) || file.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)))
                            kept.Add(new Verified(item.Root, item.Candidate, repository));
                    }
                    break;
                // Fail closed: a repository Git could not answer for keeps all its folders.
            }
            return scope;
        }, scope => scope.Dispose());
        return [.. kept];
    }

    /// <summary>One rule per project. The project is its Git repository when that lies inside the added folder, otherwise the outermost folder that carries project files.</summary>
    private static List<ProjectArtifacts> Group(List<Verified> verified)
    {
        var groups = new Dictionary<string, List<Verified>>(StringComparer.OrdinalIgnoreCase);
        foreach (var byRoot in verified.GroupBy(x => x.UserRoot, StringComparer.OrdinalIgnoreCase))
        {
            var projectDirs = new HashSet<string>(byRoot.Where(x => !InsideRoot(x.GitRoot, x.UserRoot)).Select(x => x.Candidate.ProjectDir), StringComparer.OrdinalIgnoreCase);
            foreach (var item in byRoot)
            {
                var key = item.GitRoot is { } repository && InsideRoot(repository, item.UserRoot) ? repository : OutermostProject(item.Candidate.ProjectDir, item.UserRoot, projectDirs);
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
                list.Add(item);
            }
        }

        var names = groups.Keys.ToDictionary(x => x, x => Path.GetFileName(x), StringComparer.OrdinalIgnoreCase);
        // Two projects with the same folder name get enough of their path to tell them apart (Work\api, Personal\api).
        for (var depth = 2; depth <= 12; depth++)
        {
            var clashing = names.GroupBy(x => x.Value, StringComparer.OrdinalIgnoreCase).Where(x => x.Count() > 1).SelectMany(x => x.Select(y => y.Key)).ToList();
            if (clashing.Count == 0) break;
            foreach (var path in clashing) names[path] = Tail(path, depth);
        }

        return groups.Select(group =>
        {
            var roots = group.Value.Select(x => x.Candidate.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            var kinds = group.Value.GroupBy(x => x.Candidate.Ecosystem).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kind => $"{kind.Key} ({string.Join(", ", kind.Select(x => Path.GetRelativePath(x.Candidate.ProjectDir, x.Candidate.Path)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))})");
            var rule = new CleanupRule
            {
                Id = "project-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(group.Key.ToLowerInvariant())), 0, 5).ToLowerInvariant(),
                Group = "Projects",
                Name = names[group.Key],
                Detail = $"{string.Join(", ", kinds)}. Verified build outputs in {group.Key} — your next build recreates them. Source files and Git-tracked files are not touched.",
                // Folders of someone's own work are never ticked for them.
                Level = CleanupLevel.Review,
                RemoveRoot = true
            };
            return new ProjectArtifacts(rule, group.Key, roots);
        }).OrderBy(x => x.Rule.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool InsideRoot(string? folder, string userRoot) => folder is not null && (string.Equals(folder, userRoot, StringComparison.OrdinalIgnoreCase) || CleanupPaths.IsInside(folder, userRoot));

    private static string OutermostProject(string projectDir, string userRoot, HashSet<string> projectDirs)
    {
        var outermost = projectDir;
        for (var folder = projectDir; folder is not null && InsideRoot(folder, userRoot); folder = Path.GetDirectoryName(folder))
            if (projectDirs.Contains(folder)) outermost = folder;
        return outermost;
    }

    private static string Tail(string path, int depth)
    {
        var parts = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(Path.DirectorySeparatorChar, parts.Skip(Math.Max(0, parts.Length - depth)));
    }
}
