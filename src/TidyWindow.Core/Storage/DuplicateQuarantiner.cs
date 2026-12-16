namespace TidyWindow.Next.Core;

/// <summary>Which copy of a group is kept when the rest are cleared.</summary>
public enum DuplicateKeep { Oldest, Newest, ShortestPath }

public static class DuplicateSelection
{
    /// <summary>The one copy to keep. Ties go to the shorter path, then the name, so the answer never changes between runs.</summary>
    public static DuplicateFile Keeper(DuplicateGroup group, DuplicateKeep rule)
    {
        IOrderedEnumerable<DuplicateFile> ordered = rule switch
        {
            DuplicateKeep.Newest => group.Files.OrderByDescending(x => x.Modified),
            DuplicateKeep.ShortestPath => group.Files.OrderBy(x => x.Path.Length),
            _ => group.Files.OrderBy(x => x.Modified)
        };
        return ordered.ThenBy(x => x.Path.Length).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).First();
    }

    /// <summary>Every copy but the kept one. Always one fewer than the group has, so a group is never emptied.</summary>
    public static IReadOnlyList<DuplicateFile> Extras(DuplicateGroup group, DuplicateKeep rule)
    {
        var keeper = Keeper(group, rule);
        return group.Files.Where(x => !ReferenceEquals(x, keeper)).ToList();
    }
}

/// <param name="Held">Copies moved to the undo folder.</param>
/// <param name="Refused">Copies left alone because moving them would have left a group with no copy at all, or because they are in a protected place.</param>
/// <param name="Changed">Copies left alone because they were changed or removed after the scan, so they may no longer be copies.</param>
/// <param name="Failed">Copies that could not be moved (open in another program, or the undo folder could not be written).</param>
public sealed record DuplicateHoldResult(int Held, long HeldBytes, int Refused, int Changed, int Failed, string? BatchId);

/// <summary>
/// Moves chosen copies into TidyWindow's undo folder instead of deleting them, where they stay for 14 days and can be put back exactly where they were. Whatever the page says
/// is chosen, three things are checked again here: a group is never left without a copy (unless the person has said so, once, for that very request), nothing in a protected
/// place is touched, and a file that changed since the scan is left alone, since it may no longer be a copy.
/// </summary>
public sealed class DuplicateQuarantiner(CleanupQuarantine quarantine)
{
    public const string Source = "duplicates", LargeFileSource = "storage";
    /// <summary>Every kind of batch this page puts in the undo folder, so one strip can undo or empty them all.</summary>
    public static readonly IReadOnlyList<string> Sources = [Source, LargeFileSource];
    private static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    private enum Outcome { Held, Refused, Changed, Failed }

    /// <summary>Moves one file picked from the largest-files list into the undo folder, with the same checks as a duplicate.</summary>
    public DuplicateHoldResult HoldFile(DuplicateFile file)
    {
        var batch = quarantine.Begin(LargeFileSource);
        var outcome = HoldOne(batch, [], file);
        batch.Commit();
        return new DuplicateHoldResult(outcome == Outcome.Held ? 1 : 0, outcome == Outcome.Held ? file.Length : 0, outcome == Outcome.Refused ? 1 : 0, outcome == Outcome.Changed ? 1 : 0, outcome == Outcome.Failed ? 1 : 0, outcome == Outcome.Held ? batch.Id : null);
    }

    /// <param name="selected">The paths chosen to be cleared.</param>
    /// <param name="allowWholeGroups">The person confirmed that a group may lose every copy. Without it such a group is skipped entirely.</param>
    public DuplicateHoldResult Hold(IEnumerable<DuplicateGroup> groups, IReadOnlySet<string> selected, bool allowWholeGroups, CancellationToken cancellationToken)
    {
        var batch = quarantine.Begin(Source);
        var roots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int held = 0, refused = 0, changed = 0, failed = 0;
        long bytes = 0;
        try
        {
            foreach (var group in groups)
            {
                var chosen = group.Files.Where(x => selected.Contains(x.Path)).ToList();
                if (chosen.Count == 0) continue;
                // A copy that is left must still be there, or "keep one" is only on paper.
                var someLeft = group.Files.Except(chosen).Any(x => File.Exists(x.Path));
                if (!allowWholeGroups && !someLeft) { refused += chosen.Count; continue; }
                foreach (var file in chosen)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    switch (HoldOne(batch, roots, file))
                    {
                        case Outcome.Held: held++; bytes += file.Length; break;
                        case Outcome.Refused: refused++; break;
                        case Outcome.Changed: changed++; break;
                        default: failed++; break;
                    }
                }
            }
        }
        finally { batch.Commit(); }
        return new DuplicateHoldResult(held, bytes, refused, changed, failed, held > 0 ? batch.Id : null);
    }

    private Outcome HoldOne(CleanupQuarantine.Batch batch, Dictionary<string, int> roots, DuplicateFile file)
    {
        if (DuplicatePathGuard.IsProtected(file.Path, [quarantine.Folder])) return Outcome.Refused;
        if (!StillTheSame(file)) return Outcome.Changed;
        try
        {
            var root = Path.GetPathRoot(file.Path)!;
            if (!roots.TryGetValue(root, out var index)) roots[root] = index = roots.Count;
            batch.Hold(Source, index, root, file.Path, file.Length);
            return Outcome.Held;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Outcome.Failed; }
    }

    private static bool StillTheSame(DuplicateFile file)
    {
        try
        {
            var info = new FileInfo(file.Path);
            return info.Exists && info.Length == file.Length && (new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) - file.Modified).Duration() <= TimeTolerance;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
