using System.Security;

namespace TidyWindow.Next.Core;

public sealed partial class RepairService
{
    /// <summary>
    /// Sweeps the leftovers of removed programs: folders and shortcuts go to the Quarantine tab for 30 days, registry keys and values are copied into the Undo tab before they are removed.
    /// Each leftover stands alone (it is put back whole if its own removal fails part way); what was swept is saved as one repair so Undo puts all of it back.
    /// The administrator prompt is asked for once, and only when something swept needs it.
    /// </summary>
    public async Task<RepairOutcome> SweepLeftoversAsync(IReadOnlyList<LeftoverFinding> findings, string title, CancellationToken cancellationToken = default, IProgress<RepairProgress>? progress = null)
    {
        var run = new Run(cancellationToken, new(), progress) { Total = findings.Count };
        if (findings.Any(x => x.NeedsAdmin))
        {
            run.Doing("Asking Windows for administrator permission. Approve the prompt when it appears.");
            await unlock(cancellationToken).ConfigureAwait(false); run.Elevated = true;
        }
        RepairBatch? batch = null;
        var created = DateTimeOffset.Now;
        void Persist() { if (run.Changed) batch = history.Save(title, run.Backups, created, run.Files, run.Links, run.Moved); }
        var swept = new List<LeftoverFinding>();
        try
        {
            await Task.Run(() =>
            {
                foreach (var finding in findings)
                {
                    if (cancellationToken.IsCancellationRequested) { run.Stopped = "The sweep was stopped."; break; }
                    var result = SweepOne(finding, run);
                    run.Results.Add(result);
                    if (result.Status != RepairStatus.NotFixed) swept.Add(finding);
                    try { Persist(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Written again after the next one, and once more at the end. */ }
                    if (run.Stopped is not null) break;
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { relock(); }
        Persist();
        if (run.Stopped is not null && !run.Changed && run.Results.All(x => x.Status == RepairStatus.NotFixed)) throw new OperationCanceledException(run.Stopped);
        var problems = run.Results.Where(x => x.Status == RepairStatus.NotFixed).Select(x => $"{x.Title}: {x.Summary}").ToList();
        return new(run.Results.Count(x => x.Status != RepairStatus.NotFixed), problems, batch, run.Results, run.Stopped, SweepSummary(swept));
    }

    private static string SweepSummary(IReadOnlyList<LeftoverFinding> swept)
    {
        var folders = swept.Where(x => x.Kind == LeftoverKind.Folder).ToList();
        var links = swept.Count(x => x.Kind == LeftoverKind.Shortcut);
        var keys = swept.Count(x => x.Kind == LeftoverKind.RegistryKey);
        var values = swept.Count(x => x.Kind == LeftoverKind.RegistryValue);
        var parts = new List<string>();
        if (folders.Count > 0)
        {
            var size = folders.Sum(x => x.SizeBytes);
            parts.Add($"set {Count(folders.Count, "folder", "folders")} aside to Quarantine" + (size > 0 ? $" ({StorageText.Size(size)})" : ""));
        }
        if (links > 0) parts.Add($"moved {Count(links, "shortcut", "shortcuts")} to Quarantine");
        if (keys + values > 0)
        {
            var what = new List<string>();
            if (keys > 0) what.Add(Count(keys, "registry key", "registry keys"));
            if (values > 0) what.Add(Count(values, "startup or compatibility entry", "startup or compatibility entries"));
            parts.Add($"backed up {string.Join(" and ", what)} to Undo");
        }
        if (parts.Count == 0) return "Nothing was swept.";
        var text = parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    private RepairResult SweepOne(LeftoverFinding finding, Run run)
    {
        var leaf = LeafOf(finding);
        run.Begin(leaf);
        var steps = new Steps(run);
        var title = finding.AppName.Length > 0 && !string.Equals(finding.AppName, leaf, StringComparison.OrdinalIgnoreCase) ? $"{finding.AppName}: {leaf}" : leaf;
        RepairResult Result(RepairStatus status, string summary) => new(finding.Id, title, status, summary, steps);
        try
        {
            switch (finding.Kind)
            {
                case LeftoverKind.Folder:
                    return SweepFolder(finding, run, steps, Result);
                case LeftoverKind.Shortcut:
                    return SweepShortcut(finding, run, steps, Result);
                default:
                    return SweepRegistry(finding, run, steps, Result);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or SecurityException)
        {
            steps.Add($"Stopped: {ex.Message}");
            return Result(RepairStatus.NotFixed, ex.Message);
        }
    }

    private static string LeafOf(LeftoverFinding finding) => finding.Kind == LeftoverKind.RegistryValue ? finding.ValueName ?? finding.Path : Leaf(finding.Path.TrimEnd('\\'));

    private RepairResult SweepFolder(LeftoverFinding finding, Run run, Steps steps, Func<RepairStatus, string, RepairResult> result)
    {
        run.Doing($"Setting {Path.GetFileName(finding.Path)} aside…");
        var done = new List<FolderBackup>();
        try { SetAsideAll([finding.Path], run, done); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or SecurityException)
        {
            steps.Add("Setting the folder aside failed part of the way.");
            var stuck = PutBackAll(done);
            run.Moved.AddRange(stuck);
            return result(RepairStatus.NotFixed, ex.Message + (stuck.Count == 0 ? " What was already moved was put back." : $" {stuck.Count} folders could not be put back; use Undo."));
        }
        run.Moved.AddRange(done);
        if (done.Count == 0) { steps.Add("It was already gone."); return result(RepairStatus.Fixed, "It was already gone."); }
        steps.Add("Set the folder aside. It stays in the Quarantine tab until you put it back or 30 days pass.");
        return result(RepairStatus.Fixed, "Set aside in Quarantine.");
    }

    private RepairResult SweepShortcut(LeftoverFinding finding, Run run, Steps steps, Func<RepairStatus, string, RepairResult> result)
    {
        run.Doing($"Removing the shortcut {Path.GetFileName(finding.Path)} and keeping a copy…");
        var done = new List<ShortcutBackup>();
        try { Delete([finding.Path], run, done); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or SecurityException)
        {
            steps.Add("Removing the shortcut failed.");
            var stuck = PutBack(done);
            run.Links.AddRange(stuck);
            return result(RepairStatus.NotFixed, ex.Message + (stuck.Count == 0 ? "" : $" {stuck.Count} removed items could not be put back; use Undo."));
        }
        system.ShellChanged([finding.Path]);
        run.Links.AddRange(done);
        if (done.Count == 0) { steps.Add("It was already gone."); return result(RepairStatus.Fixed, "It was already gone."); }
        steps.Add("Removed the shortcut and told Windows. A copy stays in the Quarantine tab for 30 days.");
        return result(RepairStatus.Fixed, "Removed; a copy is in Quarantine.");
    }

    private RepairResult SweepRegistry(LeftoverFinding finding, Run run, Steps steps, Func<RepairStatus, string, RepairResult> result)
    {
        var value = finding.Kind == LeftoverKind.RegistryValue;
        run.Doing(value ? $"Removing {finding.ValueName} from {Leaf(finding.Path)} and saving a copy for Undo…" : $"Removing {Leaf(finding.Path)} and saving a copy for Undo…");
        var machineKey = InstallRepair.IsMachine(finding.Path);
        var editor = machineKey ? machine : user;
        if (machineKey) Elevate(run);
        KeyBackup? copy;
        try { copy = Change(editor); }
        // A key in the user's own hive can carry permissions only an administrator can change; the helper reaches the same hive with more rights.
        catch (UnauthorizedAccessException) when (!machineKey)
        {
            steps.Add("The key's permissions kept this account out, so the administrator helper took over.");
            Elevate(run); editor = machine; copy = Change(editor);
        }
        if (copy is null) { steps.Add("It was already gone."); return result(RepairStatus.Fixed, "It was already gone."); }
        run.Backups.Add(copy);
        steps.Add("Removed it and saved a full copy, with its permissions, in the Undo tab.");
        return result(RepairStatus.Fixed, "Removed; a copy is in Undo.");

        KeyBackup? Change(IKeyEditor which) => value ? which.DeleteValue(finding.Path, finding.ValueName ?? "") : which.Delete(finding.Path);
    }
}
