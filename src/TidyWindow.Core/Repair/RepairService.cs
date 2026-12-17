namespace TidyWindow.Next.Core;

public enum RepairStatus { Fixed, FixedAfterRestart, NotFixed }

/// <summary>What happened to one finding: the outcome, a plain sentence about it, and every step that was tried in order.</summary>
public sealed record RepairResult(string Id, string Title, RepairStatus Status, string Summary, IReadOnlyList<string> Steps);

/// <param name="Summary">One plain sentence about what a leftover sweep did, when it was one.</param>
/// <param name="Stopped">Why the repair stopped before every item was tried (the permission prompt was declined part way, or it was cancelled), after something had already been changed; null when it ran to the end.</param>
public sealed record RepairOutcome(int Fixed, IReadOnlyList<string> Problems, RepairBatch? Batch, IReadOnlyList<RepairResult>? Results = null, string? Stopped = null, string? Summary = null)
{
    public bool RestartNeeded => Results?.Any(x => x.Status == RepairStatus.FixedAfterRestart) ?? false;
}

public enum QuarantineKind { Folder, Shortcut }

/// <summary>One thing a repair removed and kept, with where it came from. Exactly one of <see cref="Folder"/> and <see cref="Link"/> is set.</summary>
public sealed record QuarantineItem(string BatchId, string Title, DateTimeOffset Created, string Name, string Original, QuarantineKind Kind, FolderBackup? Folder, ShortcutBackup? Link);

public sealed record QuarantineOutcome(int Done, IReadOnlyList<string> Problems);

/// <summary>What a running repair or undo is doing, for a progress display: which item (Index of Total), what is happening this moment, and the last few things that finished for it.</summary>
public sealed record RepairProgress(int Index, int Total, string Title, string Doing, IReadOnlyList<string> Done);

/// <summary>An undo either put everything back or put nothing back; Problems says exactly what stopped it.</summary>
public sealed record UndoOutcome(int Restored, IReadOnlyList<string> Problems, int FilesRemoved = 0, int ShortcutsRestored = 0, int FoldersRestored = 0)
{
    public bool Complete => Problems.Count == 0;
}

/// <summary>
/// Applies repairs, safest first: a program that is still installed gets its saved installer copy restored from its own installer files;
/// only when that cannot be done is its whole Windows Installer record removed, in every place, as one step that is undone again if any part fails.
/// Every removed key is copied first and kept, so the whole repair can be undone.
/// </summary>
public sealed partial class RepairService(IInstallSystem system, IKeyEditor user, IKeyEditor machine, Func<CancellationToken, Task> unlock, Action relock, RepairHistory history,
    IInstallerOps? ops = null, IElevatedOps? elevated = null, IInstallerFetcher? fetcher = null, IShortcutEditor? userLinks = null, IShortcutEditor? machineLinks = null, IFolderEditor? userFolders = null, IFolderEditor? machineFolders = null)
{
    private const int Unknown = InstallRepair.Unknown;

    /// <summary>The state of one run: whether the helper is already approved, and what has been read so far.</summary>
    private sealed class Run(CancellationToken token, RepairOptions options, IProgress<RepairProgress>? sink = null)
    {
        public readonly RepairOptions Options = options;
        public bool Elevated;
        public bool Indexed;
        public readonly List<KeyBackup> Backups = [];
        public readonly List<string> Files = [];
        public readonly List<ShortcutBackup> Links = [];
        public readonly List<FolderBackup> Moved = [];
        /// <summary>The program's record was actually removed from the registry by the item being repaired (it can also be repaired in place, which removes nothing).</summary>
        public bool Removed;
        /// <summary>The program's folder that a removal of its list entry left in place: said in the summary unless the same run then set that folder aside.</summary>
        public string? LeftIn;
        /// <summary>Tokens of the helper's own copies that only an undo's own rollback used; they are let go when the undo ends, whatever its outcome.</summary>
        public readonly List<string> Spare = [];
        /// <summary>Updates this run already looked for the saved file of, and whether it put it back, so each is looked for once.</summary>
        public readonly Dictionary<string, bool> Patches = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<RepairResult> Results = [];
        public CancellationToken Token = token;
        /// <summary>Set when the run stopped before every item was tried: the permission prompt was declined part way, or the run was cancelled.</summary>
        public string? Stopped;
        /// <summary>Whether anything on the PC has been changed so far, which is what there is to undo.</summary>
        public bool Changed => Backups.Count > 0 || Files.Count > 0 || Links.Count > 0 || Moved.Count > 0;

        // What the person sees while it runs: which item, what is being done this moment, and what already finished for this item.
        public int Total;
        private int index;
        private string title = "", doing = "";
        private readonly List<string> done = [];

        public void Begin(string itemTitle) { index++; title = itemTitle; done.Clear(); doing = ""; Removed = false; LeftIn = null; Send(); }
        public void Doing(string text) { doing = text; Send(); }
        public void Finished(string line) { done.Add(line); Send(); }
        private void Send() => sink?.Report(new(index, Total, title, doing, done.TakeLast(4).ToList()));
    }

    /// <summary>The steps tried for one item. Each one is also shown, as it is added, in the progress display.</summary>
    private sealed class Steps(Run run) : List<string>
    {
        public new void Add(string step) { base.Add(step); run.Finished(step); }
        public new void AddRange(IEnumerable<string> steps) { foreach (var step in steps) Add(step); }
    }

    public async Task<RepairOutcome> FixAsync(IReadOnlyList<RepairFinding> findings, string title, CancellationToken cancellationToken = default, RepairOptions? options = null, IProgress<RepairProgress>? progress = null)
    {
        var run = new Run(cancellationToken, options ?? new(), progress) { Total = findings.Count };
        if (findings.Any(NeedsAdminNow))
        {
            run.Doing("Asking Windows for administrator permission. Approve the prompt when it appears.");
            await unlock(cancellationToken).ConfigureAwait(false); run.Elevated = true;
        }
        // The copies of what was removed are written to the Undo history after every item, under one batch, so a run that is cut short (the prompt declined part way,
        // the window closed) leaves Undo for what it had already changed. A repair that changed nothing leaves nothing to undo.
        RepairBatch? batch = null;
        var created = DateTimeOffset.Now;
        void Persist() { if (run.Changed) batch = history.Save(title, run.Backups, created, run.Files, run.Links, run.Moved); }
        try
        {
            // The registry work waits on the helper for every key, so it runs off the caller's thread.
            await Task.Run(() =>
            {
                foreach (var finding in findings)
                {
                    if (cancellationToken.IsCancellationRequested) { run.Stopped = "The repair was stopped."; break; }
                    run.Results.Add(FixOne(finding, run));
                    try { Persist(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Written again after the next item, and once more at the end. */ }
                    if (run.Stopped is not null) break;
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { relock(); }
        Persist();
        // Stopped before anything was changed: the caller hears that nothing happened, as it always did.
        if (run.Stopped is not null && !run.Changed && run.Results.All(x => x.Status == RepairStatus.NotFixed)) throw new OperationCanceledException(run.Stopped);
        var problems = run.Results.Where(x => x.Status == RepairStatus.NotFixed).Select(x => $"{x.Title}: {x.Summary}").ToList();
        return new(run.Results.Count(x => x.Status != RepairStatus.NotFixed), problems, batch, run.Results, run.Stopped);
    }

    /// <summary>
    /// Whether the permission prompt is needed before the first item. A per-user program that is still installed is repaired with its own installer file by this account;
    /// the helper is only asked for if that does not work and its record has to be removed (or an update's file put back), so a repair that works never shows the prompt.
    /// </summary>
    private static bool NeedsAdminNow(RepairFinding finding) => finding.NeedsAdmin && !(finding.Alive && finding.Product is { Context: "User" });

    /// <summary>
    /// Repairs a program that works as far as Windows Installer is concerned, from the saved copy of its own installer, the way Windows' own Repair does (<c>msiexec /femus</c>).
    /// What the repair puts back (an update's file, Windows Installer's saved copy) is kept for Undo; the repair itself removes nothing from the registry.
    /// </summary>
    public async Task<RepairResult> RepairProgramAsync(MsiProduct product, string title, CancellationToken cancellationToken = default, IProgress<RepairProgress>? progress = null, RepairOptions? options = null)
    {
        var run = new Run(cancellationToken, options ?? new(), progress) { Total = 1 };
        run.Begin(title);
        var steps = new Steps(run);
        var finding = new RepairFinding($"repair:{product.Code}", RepairKind.InstallerRecord, title, "", product.Code, RepairLevel.Review, []);
        var package = product.LocalPackage;
        // Visual Studio's packages refuse to run on their own, so repairing one here only ends in an administrator prompt and a refusal.
        if (system.RefusesWithoutVisualStudio(product) || system.Entries().Any(x => x.NamedFromVisualStudio && string.Equals(InstallRepair.ProductCode(x), product.Code, StringComparison.OrdinalIgnoreCase)))
            return Failed(finding, "Visual Studio installed this program and keeps it up to date itself. Open the Visual Studio Installer and choose Modify or Repair there.", steps);
        if (ops is null || string.IsNullOrWhiteSpace(package))
            return Failed(finding, "Windows Installer has no saved copy of this program's installer, so it cannot be repaired from here.", steps);
        var elevate = product.Context != "User";
        if (elevate && elevated is null) return Failed(finding, "Repairing a Windows-wide program needs the administrator helper, which is not available.", steps);
        if (elevate)
        {
            run.Doing("Asking Windows for administrator permission. Approve the prompt when it appears.");
            await unlock(cancellationToken).ConfigureAwait(false); run.Elevated = true;
        }
        try
        {
            // The saved copy is the cache a repair runs from. One that is gone or damaged cannot be repaired from, but the program's own installer puts it back.
            var gone = !system.FileExists(package);
            if (gone || system.SavedCopyDamaged(product))
            {
                steps.Add(gone ? "Windows Installer's saved copy of this program's installer is gone." : "Windows Installer's saved copy of this program's installer is damaged (empty, cut short or not its installer).");
                return await Task.Run(() =>
                {
                    RestorePatchesOf(product, run, steps);
                    return Recover(finding, product, run, steps)
                        ?? Failed(finding, "Windows Installer's saved copy is " + (gone ? "gone" : "damaged") + ", and TidyWindow could not find the program's own installer to put it back. Use “Locate installer folder…” to point at it, or allow downloading it from WinGet, then try again.", steps);
                }, CancellationToken.None).ConfigureAwait(false);
            }
            await Task.Run(() => RestorePatchesOf(product, run, steps), CancellationToken.None).ConfigureAwait(false);
            run.Doing("Repairing the program with Windows Installer, from its saved installer file…");
            var result = await Task.Run(() => elevate ? elevated!.Reinstall(package, product, run.Token) : ops.Reinstall(package, product, run.Token), CancellationToken.None).ConfigureAwait(false);
            steps.Add($"Repaired it with Windows Installer; it returned {result.ExitCode}. {result.Output}".TrimEnd());
            if (run.Token.IsCancellationRequested) { await Task.Run(() => ClearStaleLock(run, steps), CancellationToken.None).ConfigureAwait(false); return Failed(finding, "The repair was stopped before Windows Installer finished.", steps); }
            if (result.ExitCode is 0 or 3010 or 1641)
                return Done(finding, "Windows Installer checked the program and put back what was missing or changed.", steps, restart: result.ExitCode != 0);
            var said = WhyItFailed(result.Output);
            if (said is not null) steps.Add($"Windows Installer said: {said}");
            // The saved copy was not enough: Windows Installer wanted files from the program's original installer. Look for that, the way a broken record is repaired.
            // 1612, 1635, 1636, 1706 and 1714 are Windows Installer asking for a file of the original installer or an update, whether or not its log could be read.
            var needsOriginal = (said is not null && NeedsOriginal().IsMatch(said)) || result.ExitCode is 1612 or 1635 or 1636 or 1706 or 1714;
            if (needsOriginal)
            {
                // Looking through bundles and downloading take minutes: never on the thread that called, which is the screen's.
                if (await Task.Run(() => Recover(finding, product, run, steps), CancellationToken.None).ConfigureAwait(false) is { } restored) return restored;
                if (steps.Any(x => x.StartsWith("Found the program's own installer file at ", StringComparison.Ordinal)))
                    return Failed(finding, steps[^1].TrimEnd('.') + ".", steps);
            }
            var hint = needsOriginal ? " Use “Locate installer folder…” to point at the program's original installer, or allow downloading it from WinGet, then try again." : "";
            return Failed(finding, $"Windows Installer could not repair it ({(said is null ? Describe(result.ExitCode) : said.TrimEnd('.'))}).{hint}", steps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Failed(finding, ex.Message, steps);
        }
        finally
        {
            if (run.Elevated) relock();
            // A file the repair put back (an update's saved file, Windows Installer's saved copy) is undone from the Undo tab like any other change.
            try { if (run.Changed) history.Save($"Repaired {title}", run.Backups, DateTimeOffset.Now, run.Files, run.Links, run.Moved); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The repair itself worked; there is only no Undo entry for it. */ }
        }
    }

    /// <summary>The first error Windows Installer wrote to the log a repair left (its "Log: path" line), in its own words; null when there is no log to read.</summary>
    internal static string? WhyItFailed(string output)
    {
        if (LogLine().Match(output) is not { Success: true } line) return null;
        try
        {
            return WhyFromLog(MsiLogDiagnosis.Decode(File.ReadAllBytes(line.Groups[1].Value.Trim())));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The first error Windows Installer wrote to the text of a verbose log, in its own words, or null when the log names none of the failures that are recognized. Also used to read the log WinGet leaves for an MSI install (<see cref="MsiLogDiagnosis"/>).</summary>
    internal static string? WhyFromLog(string text)
    {
        if (ErrorLine().Match(text) is { Success: true } error) return error.Groups[1].Value.Trim();
        if ((text.Contains("SOURCEMGMT: Failed to resolve source", StringComparison.Ordinal) || text.Contains("Repair: Could not resolve source", StringComparison.Ordinal))
            && MissingPackageNote().Match(text) is { Success: true } missing)
            return $"Error 1706. An installation package for the product cannot be found ('{missing.Groups[1].Value.Trim()}').";
        if (text.Contains("SECUREREPAIR: SecureRepair Failed", StringComparison.Ordinal) && SecureRepairNote().Match(text) is { Success: true } secure)
            return $"Error 1316. Windows Installer expected the installer file to be named '{Path.GetFileName(secure.Groups[1].Value.Trim())}'.";
        if (text.Contains("Backup folder is created by user", StringComparison.Ordinal) && text.Contains("Error in rollback skipped", StringComparison.Ordinal))
            return "Windows' rollback folder (C:\\Config.Msi) had locked permissions from an earlier interrupted install.";
        // A launch condition refused to run before anything was changed: the package says in its own words why (often "use the Visual Studio Installer").
        if (LaunchConditionNote().Match(text) is { Success: true } refused)
            return $"the program's own installer refused to run: {refused.Groups[1].Value.Trim()}";
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"Log: (.+)$", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex LogLine();
    // The first "Error 1706. An installation package ..." line a product reports about itself.
    [System.Text.RegularExpressions.GeneratedRegex(@"-- (Error \d{4}\.[^\r\n]+)")]
    private static partial System.Text.RegularExpressions.Regex ErrorLine();
    [System.Text.RegularExpressions.GeneratedRegex(@"Note: 1: 1706 2: [^\r\n]*?3: ([^\r\n]+)")]
    private static partial System.Text.RegularExpressions.Regex MissingPackageNote();
    [System.Text.RegularExpressions.GeneratedRegex(@"Note: 1: 1316 2: ([^\r\n]+)")]
    private static partial System.Text.RegularExpressions.Regex SecureRepairNote();
    // The message a package's launch condition gives when it stops the run (action LaunchConditions, return value 3).
    [System.Text.RegularExpressions.GeneratedRegex(@"Doing action: LaunchConditions[\s\S]*?Product: [^\r\n]*? -- ([^\r\n]+)[\s\S]*?Action ended [^\r\n]*?LaunchConditions\. Return value 3")]
    private static partial System.Text.RegularExpressions.Regex LaunchConditionNote();
    // 1706 and 1707 cannot find the installation package, 1708 and 1612 its source files, 1714 an update's saved file.
    [System.Text.RegularExpressions.GeneratedRegex(@"^Error (?:1706|1707|1612|1714)\b")]
    private static partial System.Text.RegularExpressions.Regex NeedsOriginal();

    private void Elevate(Run run)
    {
        if (run.Elevated) return;
        run.Doing("Asking Windows for administrator permission. Approve the prompt when it appears.");
        unlock(run.Token).GetAwaiter().GetResult();
        run.Elevated = true;
    }

    private RepairResult FixOne(RepairFinding finding, Run run)
    {
        run.Begin(finding.Title);
        var steps = new Steps(run);
        try
        {
            if (finding.ProcessId is { } id)
            {
                run.Doing("Ending the stuck Windows Installer process…");
                var ended = system.EndProcess(id);
                // An installer started with administrator rights cannot be ended by this account; the helper can.
                if (!ended && elevated is not null)
                {
                    steps.Add("This account could not end it, so the administrator helper tries.");
                    Elevate(run);
                    ended = elevated.EndInstallerProcess(id);
                }
                if (ended) steps.Add("Ended the stuck Windows Installer process.");
                else steps.Add("Windows would not let TidyWindow end the Windows Installer process.");
                return ended ? Done(finding, "It is no longer running.", steps) : Failed(finding, "Windows would not let TidyWindow end it.", steps);
            }
            if (finding.ServiceDisabled) return EnableService(finding, run, steps);
            if (finding.ServiceStuck) return StopService(finding, run, steps);
            if (finding.Shortcuts is { Count: > 0 } stale) return RemoveStale(finding, stale, run, steps);
            if (finding.Folders is { Count: > 0 } leftover) return SetAsideFound(finding, leftover, run, steps);
            if (finding.Entry is not null && finding.Alive && Revive(finding, run, steps) is { } revived) return revived;
            if (finding.Entry is not null && finding.Alive && run.Options.RestoreOnly) return LeftAlone(finding, steps);
            if (finding.Footprint is { Kind: "bundle" } bundle) return Swept(finding, Purge(finding, bundle, run, steps), run, steps);
            if (finding.Footprint is { } request) return Swept(finding, FixProduct(finding, request, run, steps), run, steps);
            if (finding.Links is { Count: > 0 } links) return RemoveLinks(finding, links, run, steps);
            if (finding.Kind == RepairKind.MissingPatch && finding.Patch is { } dead && ops is not null)
            {
                if (RestorePatchFile(dead, run, steps))
                    return Done(finding, "Put the update's saved file back, so Windows Installer can repair, update and remove the program again. Nothing was removed from the registry.", steps);
                steps.Add("Without a copy of the update's file, removing the update's registration is what lets Windows Installer carry on.");
            }
            return Swept(finding, RemoveKeys(finding, run, steps), run, steps);
        }
        catch (OperationCanceledException)
        {
            // The item it stopped on is reported as not fixed, with what was tried; the run ends here and the caller says so.
            run.Stopped = run.Token.IsCancellationRequested ? "The repair was stopped." : "Administrator permission was declined.";
            return Failed(finding, run.Stopped, steps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            return Failed(finding, ex.Message, steps);
        }
    }

    private static RepairResult Done(RepairFinding finding, string summary, Steps steps, bool restart = false) =>
        new(finding.Id, finding.Title, restart ? RepairStatus.FixedAfterRestart : RepairStatus.Fixed, summary, steps);

    private static RepairResult Failed(RepairFinding finding, string reason, Steps steps) =>
        new(finding.Id, finding.Title, RepairStatus.NotFixed, reason, steps);

    private static RepairResult LeftAlone(RepairFinding finding, Steps steps)
    {
        steps.Add("The program is still on this PC and its record could not be restored, so the record was left as it was.");
        return Failed(finding, "It could not be restored, and the program is still on this PC, so nothing was removed.", steps);
    }

    // ---- A program that is still installed, with something missing that it needs ----

    /// <summary>
    /// A list entry whose uninstaller is gone, for a program that is still installed: point it at an uninstaller that is still there, and failing that
    /// (when the person allowed downloading) have WinGet's copy of the same version put the program's own uninstaller back. Null means neither worked.
    /// </summary>
    private RepairResult? Revive(RepairFinding finding, Run run, Steps steps)
    {
        var entry = finding.Entry!;
        if (InstallRepair.ProductCode(entry) is not null) return null;

        run.Doing("Looking for the program's own uninstaller…");
        var innoData = InstallRepair.MissingInnoData(system, string.IsNullOrWhiteSpace(entry.UninstallString) ? entry.QuietUninstallString : entry.UninstallString);
        if (innoData is not null) steps.Add($"The uninstaller is there, but {Path.GetFileName(innoData)} beside it is {(system.FileExists(innoData) ? "empty or damaged" : "gone")}. Inno Setup writes that file when the program is installed, so it cannot be rebuilt; the same version installed over the program puts it back.");
        if (innoData is null && FindUninstaller(entry) is { } found)
        {
            var editor = InstallRepair.IsMachine(entry.Key) ? machine : user;
            var done = new List<KeyBackup>();
            try
            {
                foreach (var (name, old) in new[] { ("UninstallString", entry.UninstallString), ("QuietUninstallString", entry.QuietUninstallString) })
                {
                    if (name == "QuietUninstallString" && old.Length == 0) continue;
                    if (old.Length > 0 && InstallRepair.Candidates(old).Any(x => InstallRepair.Usable(system, x))) continue;
                    KeyBackup? copy;
                    try { copy = editor.SetText(entry.Key, name, Repoint(old, found)); }
                    catch (UnauthorizedAccessException) when (!InstallRepair.IsMachine(entry.Key)) { Elevate(run); editor = machine; copy = machine.SetText(entry.Key, name, Repoint(old, found)); }
                    if (copy is not null) done.Add(copy);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
            {
                steps.Add($"Could not point the entry at {found}: {ex.Message}");
                RollBack(done, editor, steps);
                return null;
            }
            if (done.Count > 0 && Uninstallable(entry.Key))
            {
                steps.Add($"Found the uninstaller that is still on the PC, {found}, and pointed the entry at it.");
                run.Backups.AddRange(done);
                return Done(finding, $"It could not be uninstalled because the entry named a missing uninstaller. It now points at {found}, so Windows can uninstall the program again.", steps);
            }
            steps.Add("Pointed the entry at the uninstaller it found, but Windows still does not see it there.");
            RollBack(done, editor, steps);
        }
        else if (innoData is null) steps.Add("Looked in the program's folder for an uninstaller; none is there.");

        // A bundle whose cached setup program is gone gets one back: from a folder the person chose first, then from WinGet.
        var bundleTarget = finding.Kind == RepairKind.BundleRecord && ops is not null ? CachedSetup(entry) : null;
        if (bundleTarget is not null && run.Options.Folders is { Count: > 0 } chosen)
        {
            run.Doing($"Checking {chosen.Count} folder{(chosen.Count == 1 ? "" : "s")} you chose for the program's setup program…");
            var setups = chosen.SelectMany(ops!.FilesIn).Where(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
            if (PutBackSetup(finding, entry, setups, bundleTarget, run, steps, quiet: true) is { } restored) return restored;
            steps.Add(setups.Count == 0 ? $"Looked in {chosen.Count} folder{(chosen.Count == 1 ? "" : "s")} the person chose; no setup program is there." : $"Looked in {chosen.Count} folder{(chosen.Count == 1 ? "" : "s")} the person chose; none of the {setups.Count} setup programs there is this program's.");
        }

        if (!run.Options.Download || fetcher is null) { steps.Add("Getting the original installer was not allowed, so nothing was downloaded."); return null; }
        run.Doing("Asking WinGet for this program's original installer…");
        if (fetcher.Match(entry.Name, entry.Version, run.Token) is not { } match) { steps.Add($"WinGet does not list {entry.Name} {entry.Version} as a package, so there is no original installer to get."); return null; }
        steps.Add($"WinGet knows it as {match.Id} {match.Version}.");
        var work = Path.Combine(Path.GetTempPath(), "TidyWindow-repair-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            if (finding.Kind == RepairKind.BundleRecord && ops is not null)
            {
                if (bundleTarget is null) steps.Add("The entry does not name a setup program in Windows' package cache, so there is nowhere to put one back.");
                else
                {
                    run.Doing($"Downloading {match.Id} {match.Version} from WinGet…");
                    var downloads = fetcher.Download(match, work, ArchitectureOf(entry), run.Token).Where(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (PutBackSetup(finding, entry, downloads, bundleTarget, run, steps, quiet: false) is { } downloaded) return downloaded;
                }
            }
            else
            {
                run.Doing($"Reinstalling {match.Id} {match.Version} over the program with WinGet. This can take a couple of minutes…");
                var result = fetcher.Reinstall(match, run.Token);
                steps.Add($"Ran the original installer over the program with WinGet; it returned {result.ExitCode}.");
                if (result.ExitCode is 0 or 3010 or 1641 && Uninstallable(entry.Key))
                    return Done(finding, "The original installer was run over the program, which put its uninstaller back, so Windows can uninstall it normally.", steps, restart: result.ExitCode != 0);
            }
        }
        finally { Cleanup(work); }
        steps.Add("The entry still names an uninstaller that is not there.");
        return null;
    }

    /// <summary>
    /// Puts the first of these setup programs that is this program's back in the package cache. A Windows-wide bundle's cache needs administrator rights, so the helper does it;
    /// <paramref name="quiet"/> skips the ones that are simply another program's, as a folder full of downloads is mostly.
    /// </summary>
    private RepairResult? PutBackSetup(RepairFinding finding, UninstallEntry entry, IEnumerable<string> files, string target, Run run, Steps steps, bool quiet)
    {
        foreach (var file in files)
        {
            run.Doing("Checking the setup program's signature and putting it back in Windows' package cache…");
            RunResult result;
            if (InstallRepair.IsMachine(entry.Key) && elevated is not null) { Elevate(run); result = elevated.RestoreBundleCopy(file, entry.Name, entry.Publisher, target); }
            else result = ops!.RestoreBundleCopy(file, entry.Name, entry.Publisher, target);
            // 87 is "not this program's"; a folder of downloads is full of those.
            if (quiet && result.ExitCode == 87) continue;
            steps.Add(result.ExitCode == 0 ? $"Put the setup program back as {target}." : $"Could not put the setup program back as {target}: {result.Output}".TrimEnd());
            if (result.ExitCode != 0) continue;
            run.Files.Add(target);
            if (Uninstallable(entry.Key))
                return Done(finding, "The program's own setup program was put back in Windows' package cache, so it can be uninstalled and repaired from the Windows list again.", steps);
        }
        return null;
    }

    /// <summary>The architecture a program was built for, from what its entry says about itself, so WinGet is asked for that build and not the one for another processor.</summary>
    internal static string? ArchitectureOf(UninstallEntry entry)
    {
        var setup = InstallRepair.Candidates(string.IsNullOrWhiteSpace(entry.UninstallString) ? entry.QuietUninstallString : entry.UninstallString).Select(x => Path.GetFileName(x.Trim().Trim('"'))).FirstOrDefault() ?? "";
        var text = entry.Name + " " + setup;
        if (Arm64().IsMatch(text)) return "arm64";
        if (X64().IsMatch(text)) return "x64";
        if (X86().IsMatch(text)) return "x86";
        return entry.Key.Contains(@"\WOW6432Node\", StringComparison.OrdinalIgnoreCase) ? "x86" : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![A-Za-z0-9])(?:arm64|aarch64)(?![A-Za-z0-9])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Arm64();
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![A-Za-z0-9])(?:x64|amd64|x86[-_]64|64-bit)(?![A-Za-z0-9])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex X64();
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![A-Za-z0-9])(?:x86|win32|32-bit)(?![A-Za-z0-9])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex X86();

    /// <summary>Whether putting this repair back needs the administrator helper: it changed Windows-wide keys, files under ProgramData or C:\Windows\Installer, the all-users Start menu or Public Desktop, or folders under Program Files.</summary>
    public static bool NeedsAdmin(RepairBatch batch) =>
        batch.Keys.Any(x => InstallRepair.IsMachine(x.Path)) || batch.PutBack.Any(NeedsAdminFile) || batch.Shortcuts.Any(x => IsMachineShortcut(x.Path)) || batch.SetAside.Any(x => RepairFolders.IsMachine(x.Original));

    /// <summary>Whether keeping or removing this quarantined item needs the administrator helper: a folder under Program Files, or a shortcut in the all-users Start menu or Public Desktop.</summary>
    public static bool NeedsAdmin(QuarantineItem item) => item.Folder is not null ? RepairFolders.IsMachine(item.Original) : IsMachineShortcut(item.Original);

    private static bool IsMachineShortcut(string path) => ShortcutPlaces.Roots().Any(x => x.Machine && ShortcutPlaces.Under(path, x.Path));

    /// <summary>A file under C:\ProgramData is only reachable with administrator rights.</summary>
    public static bool NeedsAdminFile(string path) =>
        path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer").TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The setup program in Windows' package cache that the entry's uninstall command names.</summary>
    private string? CachedSetup(UninstallEntry entry)
    {
        foreach (var command in new[] { entry.UninstallString, entry.QuietUninstallString })
            foreach (var candidate in InstallRepair.Candidates(command))
                if (system.Expand(candidate.Trim().Trim('"')) is { } path && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && path.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase)) return path;
        return null;
    }

    private bool Uninstallable(string key) => system.Entries().FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase)) is { } now && InstallRepair.HasUninstaller(system, now);

    /// <summary>An uninstaller that Inno Setup, NSIS or another installer left in the program's own folder, next to where the entry says it should be.</summary>
    private string? FindUninstaller(UninstallEntry entry)
    {
        var folders = new List<string>();
        foreach (var command in new[] { entry.UninstallString, entry.QuietUninstallString })
            foreach (var candidate in InstallRepair.Candidates(command))
                if (system.Expand(candidate.Trim().Trim('"')) is { Length: > 0 } path && Path.GetDirectoryName(path) is { Length: > 0 } folder) folders.Add(folder);
        if (system.Expand(entry.InstallLocation.Trim().Trim('"')) is { Length: > 0 } location) folders.Add(location);
        var icon = entry.DisplayIcon.Trim().Trim('"');
        if (icon.LastIndexOf(',') is > 0 and var comma && int.TryParse(icon[(comma + 1)..], out _)) icon = icon[..comma];
        if (system.Expand(icon.Trim('"')) is { Length: > 0 } iconPath && Path.GetDirectoryName(iconPath) is { Length: > 0 } iconFolder) folders.Add(iconFolder);

        var wanted = InstallRepair.Candidates(string.IsNullOrWhiteSpace(entry.UninstallString) ? entry.QuietUninstallString : entry.UninstallString).Select(x => Path.GetFileName(system.Expand(x.Trim().Trim('"')))).FirstOrDefault() ?? "";
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!system.FolderExists(folder)) continue;
            // A candidate that is empty or cut short is no better than none, and an Inno Setup uninstaller does nothing without the .dat beside it.
            var files = system.FilesIn(folder).Where(x => UninstallerName().IsMatch(Path.GetFileName(x)) && !system.UninstallerDamaged(x) && InstallRepair.InnoDataProblem(system, x) is null).OrderBy(x => string.Equals(Path.GetFileName(x), wanted, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count > 0) return files[0];
        }
        return null;
    }

    // Inno Setup (unins000.exe), NSIS (uninst.exe, uninstall.exe) and electron-builder (Uninstall T3 Code (Nightly).exe, Uninstall WinSCP.exe).
    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:unins\d*|uninst(?:all)?[\w\-]*(?:[\s._()]+[\w\s._\-()]*)?)\.exe$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex UninstallerName();

    /// <summary>The old command with its program swapped for the new one, so its switches (such as /SILENT) stay.</summary>
    private static string Repoint(string old, string file)
    {
        var text = old.Trim();
        if (text.Length == 0) return $"\"{file}\"";
        if (text[0] == '"' && text.IndexOf('"', 1) is > 0 and var end) return $"\"{file}\"{text[(end + 1)..]}";
        var program = InstallRepair.Candidates(text).FirstOrDefault() ?? text;
        return $"\"{file}\"{text[Math.Min(program.Length, text.Length)..]}";
    }

    private static void Cleanup(string folder) { try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    // ---- A program Windows Installer has a record of ----

    private RepairResult FixProduct(RepairFinding finding, FootprintRequest request, Run run, Steps steps)
    {
        // A program that is still installed is repaired, not unregistered, whenever its own installer file can be found.
        if (finding.Alive && finding.Product is { } product && ops is not null)
        {
            var recovered = Recover(finding, product, run, steps);
            if (recovered is not null) return recovered;
            if (run.Options.RestoreOnly) return LeftAlone(finding, steps);
        }
        return Purge(finding, request, run, steps);
    }

    private RepairResult? Recover(RepairFinding finding, MsiProduct product, Run run, Steps steps)
    {
        var registered = ops!.RegisteredPackageCode(product);
        var work = Path.Combine(Path.GetTempPath(), "TidyWindow-repair-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // A repair from the original stops with 1612 or 1714 while an update the program wears has no saved file: put those back first.
            RestorePatchesOf(product, run, steps);
            string? Matching(IEnumerable<string> files)
            {
                var count = 0;
                foreach (var file in files)
                {
                    IEnumerable<string> candidates;
                    if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) candidates = ops.ExpandBundle(file, Path.Combine(work, "layout" + count++), product.Name, product.Publisher);
                    // WinGet sometimes downloads the installer inside a .zip.
                    else if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) candidates = ops.ExpandArchive(file, Path.Combine(work, "zip" + count++)).Where(x => x.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
                    else candidates = [file];
                    foreach (var candidate in candidates)
                    {
                        var info = ops.ReadPackage(candidate);
                        if (info is null || !string.Equals(info.ProductCode, product.Code, StringComparison.OrdinalIgnoreCase)) continue;
                        if (registered is not null && info.PackageCode.Length > 0 && !string.Equals(info.PackageCode, registered, StringComparison.OrdinalIgnoreCase)) continue;
                        return candidate;
                    }
                }
                return null;
            }

            run.Doing("Looking for the program's own installer file in its source list and the installer caches…");
            var match = Matching(ops.CandidatePackages(product));
            if (match is null) steps.Add("Looked for the program's own installer file in its source list and the installer caches; none matches this exact build.");
            if (match is null && run.Options.Folders is { Count: > 0 } folders)
            {
                run.Doing($"Checking {folders.Count} folder{(folders.Count == 1 ? "" : "s")} you chose for the installer…");
                match = Matching(folders.SelectMany(ops.FilesIn));
                steps.Add(match is null ? $"Looked in {folders.Count} folder{(folders.Count == 1 ? "" : "s")} the person chose; nothing there is this exact build." : "Found it in a folder the person chose.");
            }
            if (match is null && run.Options.Download && fetcher is not null)
            {
                match = Download(product, run, work, Matching, steps);
            }
            else if (match is null && !run.Options.Download) steps.Add("Getting the original installer was not allowed, so nothing was downloaded.");
            if (match is null) return null;
            steps.Add($"Found the program's own installer file at {match}.");
            return Reinstall(finding, product, match, run, steps);
        }
        finally { Cleanup(work); }
    }

    /// <summary>Asks WinGet for the exact version of the program (or of the setup program that installed it) and checks what it gives back against the program.</summary>
    private string? Download(MsiProduct product, Run run, string work, Func<IEnumerable<string>, string?> matching, Steps steps)
    {
        var entries = system.Entries();
        var first = product.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var queries = new List<UninstallEntry>();
        queries.AddRange(entries.Where(x => string.Equals(x.KeyName, product.Code, StringComparison.OrdinalIgnoreCase)));
        // Burn programs (Python, Visual C++) list the setup program as the entry, and its packages as separate products.
        queries.AddRange(entries.Where(x => x.BundleProvider.Length > 0 && first.Length >= 3 && x.Name.StartsWith(first, StringComparison.OrdinalIgnoreCase)));
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var architecture = product.Name.Contains("(64-bit)", StringComparison.OrdinalIgnoreCase) ? "x64" : product.Name.Contains("(32-bit)", StringComparison.OrdinalIgnoreCase) ? "x86" : null;
        foreach (var query in queries.Take(4))
        {
            run.Doing($"Asking WinGet for {query.Name}…");
            if (fetcher!.Match(query.Name, query.Version, run.Token) is not { } package || !tried.Add(package.Id + " " + package.Version)) continue;
            run.Doing($"Downloading {package.Id} {package.Version} from WinGet…");
            steps.Add($"WinGet knows {query.Name} as {package.Id} {package.Version}; downloaded that version.");
            var found = matching(fetcher.Download(package, Path.Combine(work, "download" + tried.Count), architecture, run.Token));
            if (found is not null) return found;
            steps.Add("What it downloaded is not this exact build of the program, so it was not used.");
        }
        if (tried.Count == 0) steps.Add("WinGet does not list this program at its installed version, so there is no original installer to get.");
        return null;
    }

    private RepairResult? Reinstall(RepairFinding finding, MsiProduct product, string match, Run run, Steps steps)
    {
        RunResult result;
        run.Doing("Repairing the program with Windows Installer, from its own installer file…");
        if (product.Context == "User") result = ops!.Reinstall(match, product, run.Token);
        else if (elevated is not null) { Elevate(run); result = elevated.Reinstall(match, product, run.Token); }
        else { steps.Add("Repairing a Windows-wide program needs the administrator helper, which is not available."); return null; }
        steps.Add($"Repaired it with Windows Installer; it returned {result.ExitCode}. {result.Output}".TrimEnd());
        if (run.Token.IsCancellationRequested) { ClearStaleLock(run, steps); throw new OperationCanceledException(run.Token); }

        if (result.ExitCode is 0 or 3010 or 1641)
        {
            var now = system.Products().FirstOrDefault(x => string.Equals(x.Code, product.Code, StringComparison.OrdinalIgnoreCase));
            if (now is not null && !string.IsNullOrWhiteSpace(now.LocalPackage) && system.FileExists(now.LocalPackage) && !system.SavedCopyDamaged(now))
                return Done(finding, "Windows Installer has its saved copy again, so the program can be repaired, removed and updated normally.", steps, restart: result.ExitCode != 0);
            steps.Add("Windows Installer reported success, but the saved copy is still missing.");
        }
        else
        {
            var said = WhyItFailed(result.Output);
            steps.Add(said is null ? $"Windows Installer could not repair it ({Describe(result.ExitCode)})." : $"Windows Installer could not repair it ({said.TrimEnd('.')}).");
        }
        // The saved copy is all Windows' own Uninstall, Modify and Repair need: when msiexec could not put it back, the verified installer file is put there directly.
        return RestoreSavedCopy(finding, product, match, run, steps);
    }

    /// <summary>
    /// When Windows Installer could not finish a repair (or finished without putting its saved copy back), puts the program's own installer file there directly, the way FixMissingMSI does.
    /// The helper checks it is this program's build and signed when it came from a place anyone could write to. Null when there is nothing to put back or it did not work, so the record is dealt with as before.
    /// </summary>
    private RepairResult? RestoreSavedCopy(RepairFinding finding, MsiProduct product, string match, Run run, Steps steps)
    {
        var now = system.Products().FirstOrDefault(x => string.Equals(x.Code, product.Code, StringComparison.OrdinalIgnoreCase)) ?? product;
        var target = now.LocalPackage;
        if (string.IsNullOrWhiteSpace(target) || elevated is null || !InInstallerCache(target)) return null;
        // A saved copy that is there and usable is what Windows Installer repairs from; it is never replaced.
        if (system.FileExists(target) && !system.SavedCopyDamaged(now)) return null;
        run.Doing("Putting the program's own installer file back as Windows Installer's saved copy…");
        Elevate(run);
        var put = elevated.RestoreMsiCopy(match, product, target);
        if (put.ExitCode is not (0 or 183))
        {
            steps.Add($"Could not put the installer file back as {target}: {(put.Output.Length > 0 ? put.Output : "Windows would not accept it")}.");
            return null;
        }
        if (put.ExitCode == 0) run.Files.Add(target);
        var after = system.Products().FirstOrDefault(x => string.Equals(x.Code, product.Code, StringComparison.OrdinalIgnoreCase)) ?? now;
        if (!system.FileExists(target) || system.SavedCopyDamaged(after))
        {
            steps.Add("Put the installer file back, but Windows Installer's saved copy is still missing or damaged.");
            return null;
        }
        steps.Add($"Windows Installer could not finish the repair, so TidyWindow put the verified installer file back directly as Windows Installer's saved copy ({target}).");
        return Done(finding, "Windows Installer's saved copy of the program's installer is back, so the program can be repaired, modified and uninstalled from Windows' own list again.", steps);
    }

    /// <summary>A program's saved installer: an .msi directly in C:\Windows\Installer.</summary>
    private static bool InInstallerCache(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return full.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetDirectoryName(full), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer"), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>
    /// After a repair was stopped part way: Windows Installer unwinds it in its service, and once that is quiet a marker it left behind would block every install,
    /// so the marker is removed (and kept for Undo) when the helper is already approved. Without the helper the next scan offers it.
    /// </summary>
    private void ClearStaleLock(Run run, Steps steps)
    {
        for (var i = 0; i < 20 && system.InstallerBusy(); i++) Thread.Sleep(500);
        if (!system.InstallLockExists() || system.InstallerBusy()) return;
        if (!run.Elevated) { steps.Add("The stopped repair left Windows' install marker behind; the next scan offers to remove it."); return; }
        try
        {
            if (machine.Delete(InstallRepair.InstallLockKey) is { } copy) { run.Backups.Add(copy); steps.Add("Removed the install marker the stopped repair left behind."); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            steps.Add($"The install marker the stopped repair left behind could not be removed ({ex.Message}); the next scan offers it.");
        }
    }

    private static string Describe(int code) => code switch
    {
        1618 => "another install is running", 1612 => "the installer's source files are not all there", 1603 => "the install failed",
        1605 => "Windows Installer does not know the program", 1925 => "it needs administrator rights", 87 => "that file does not match the program",
        1635 or 1636 => "an update's saved file cannot be opened", 1706 => "the program's own installer cannot be found", 1714 => "an update's saved file is missing", _ => "error " + code
    };

    // ---- An update whose saved file is gone ----

    /// <summary>Looks for the saved update files of every update this program wears that has lost its own, and puts back the ones it finds.</summary>
    private void RestorePatchesOf(MsiProduct product, Run run, Steps steps)
    {
        if (ops is null || elevated is null) return;
        var marker = $@"\Products\{InstallRepair.Pack(product.Code)}\Patches\";
        foreach (var dead in system.DeadPatches().Where(x => x.Keys.Any(key => key.Contains(marker, StringComparison.OrdinalIgnoreCase))))
            RestorePatchFile(dead, run, steps);
    }

    /// <summary>
    /// Puts an update's own .msp file back where Windows Installer registered it. A candidate has to carry the very patch code Windows Installer registered.
    /// The helper decides the rest itself: a file from anywhere an ordinary program could have written it needs its publisher's signature, even in a folder the person chose,
    /// and the place it goes comes from Windows Installer's own record. Each update is looked for once per run.
    /// </summary>
    private bool RestorePatchFile(DeadPatch dead, Run run, Steps steps)
    {
        if (run.Patches.TryGetValue(dead.Patch, out var known)) return known;
        run.Patches[dead.Patch] = false;
        if (ops is null || elevated is null) { steps.Add("Putting an update's saved file back needs the administrator helper, which is not available."); return false; }
        string code;
        try { code = InstallRepair.Unpack(dead.Patch); }
        catch (ArgumentException) { return false; }

        var name = Path.GetFileName(dead.File);
        run.Doing($"Looking for the update's own file ({name})…");
        var chosen = run.Options.Folders is { Count: > 0 } folders ? folders.SelectMany(ops.PatchesIn).ToList() : [];
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in chosen.Concat(ops.CandidatePatches(code)))
        {
            if (!tried.Add(file) || !string.Equals(ops.ReadPatchCode(file), code, StringComparison.OrdinalIgnoreCase)) continue;
            Elevate(run);
            run.Doing($"Putting the update's file back ({name})…");
            var result = elevated.RestorePatchCopy(file, code, dead.File);
            if (result.ExitCode is 0 or 183 && system.FileExists(dead.File))
            {
                run.Files.Add(dead.File);
                steps.Add($"Found the update's own file at {file} and put it back as {dead.File}.");
                run.Patches[dead.Patch] = true;
                return true;
            }
            steps.Add($"Found a file for this update at {file}, but it was not put back: {(result.Output.Length > 0 ? result.Output : "Windows would not accept it")}.");
        }
        steps.Add($"Looked for the update's own file ({name}) in the places bundles and downloads keep copies{(chosen.Count > 0 ? $" and in the {Count(run.Options.Folders!.Count, "folder", "folders")} you chose" : "")}; none carries this update's code.");
        return false;
    }

    // ---- Removing a record completely ----

    private RepairResult Purge(RepairFinding finding, FootprintRequest request, Run run, Steps steps, bool helper = false)
    {
        // A per-user Burn bundle lives entirely in its own hive (its list entry and its dependency records), so this account removes it without the permission prompt.
        // When a key's permissions refuse that, the helper takes over (see the catch below).
        var own = !helper && request.Kind == "bundle" && !finding.Keys.Any(InstallRepair.IsMachine) && !(request.Keys?.Any(InstallRepair.IsMachine) ?? false);
        var editor = own ? user : machine;
        if (!own) Elevate(run);
        run.Doing("Finding every place Windows Installer keeps this program's record…");
        var plan = editor.Footprint(request with { Fresh = !run.Indexed });
        run.Indexed = true;
        if (own && plan.Unreadable.Count > 0) return Purge(finding, request, run, steps, helper: true);
        if (plan.Unreadable.Count > 0)
        {
            steps.Add("Looked for every place Windows Installer keeps this record.");
            return Failed(finding, $"Windows would not let TidyWindow read {plan.Unreadable[0]}, so it removed nothing rather than leave a half-removed record.", steps);
        }
        steps.AddRange(plan.Notes);
        var code = request.Code;
        if (plan.IsEmpty && (code.Length == 0 || system.ProductState(code) == Unknown || plan.Elsewhere))
            return Done(finding, "No record of it was left to remove.", steps);
        steps.Add($"Found {plan.Keys.Count} registry {(plan.Keys.Count == 1 ? "key" : "keys")} and {plan.Values.Count} shared {(plan.Values.Count == 1 ? "link" : "links")} that make up its record.");

        var done = new List<KeyBackup>();
        run.Doing($"Removing {plan.Keys.Count} registry {(plan.Keys.Count == 1 ? "key" : "keys")} and saving a copy of each for Undo…");
        try
        {
            foreach (var key in plan.Keys) if (editor.Delete(key) is { } copy) done.Add(copy);
            foreach (var link in plan.Values) if (editor.DeleteValue(link.Path, link.Name) is { } copy) done.Add(copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            steps.Add("Removing the record failed part of the way.");
            var undone = RollBack(done, editor, steps);
            if (own && ex is UnauthorizedAccessException && !undone.Contains("could not be put back", StringComparison.Ordinal))
            {
                steps.Add("A key's permissions kept this account out, so the administrator helper took over.");
                return Purge(finding, request, run, steps, helper: true);
            }
            return Failed(finding, ex.Message + undone, steps);
        }

        run.Doing("Checking that Windows no longer sees the program and nothing is left behind…");
        var left = Leftovers(plan, editor);
        if (left.Count == 0 && code.Length > 0 && !plan.Elsewhere && system.ProductState(code) != Unknown)
            left.Add($"Windows Installer still reports the program (state {system.ProductState(code)})");
        if (left.Count > 0)
        {
            steps.Add("Checked afterwards that nothing was left.");
            return Failed(finding, left[0] + ", so the removal was undone." + RollBack(done, editor, steps), steps);
        }
        steps.Add("Checked afterwards: Windows Installer no longer knows the program and none of its keys are left.");
        run.Backups.AddRange(done);
        run.Removed = true;
        return Done(finding, $"Removed the whole record ({plan.Keys.Count} keys, {plan.Values.Count} shared links). The program can be installed again.", steps);
    }

    private static List<string> Leftovers(FootprintPlan plan, IKeyEditor editor)
    {
        var left = new List<string>();
        foreach (var key in plan.Keys) if (editor.Exists(key)) { left.Add($"{key} is still there"); break; }
        foreach (var link in plan.Values)
            if (editor.Snapshot(link.Path) is { } snapshot && snapshot.Values.Any(x => string.Equals(x.Name, link.Name, StringComparison.OrdinalIgnoreCase))) { left.Add($"The link in {link.Path} is still there"); break; }
        return left;
    }

    /// <summary>Puts back what a failed step had already removed. Returns a sentence to add to the reason, empty when everything went back.</summary>
    private static string RollBack(List<KeyBackup> done, IKeyEditor editor, Steps steps)
    {
        var failed = new List<string>();
        foreach (var copy in Enumerable.Reverse(done))
        {
            try { editor.Restore(copy); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { failed.Add(Leaf(copy.Path)); }
        }
        done.Clear();
        if (failed.Count == 0) { steps.Add("Put back everything it had removed, so nothing is half removed."); return " Everything it had removed was put back."; }
        steps.Add($"Could not put back {failed.Count} of the keys it had removed: {string.Join(", ", failed.Take(5))}.");
        return $" {failed.Count} removed keys could not be put back ({string.Join(", ", failed.Take(3))}); use Undo.";
    }

    private static string Leaf(string path) => path[(path.LastIndexOf('\\') + 1)..];

    // ---- Leftover links, plain keys, services ----

    private RepairResult RemoveLinks(RepairFinding finding, IReadOnlyList<ValueRef> links, Run run, Steps steps)
    {
        Elevate(run);
        run.Doing($"Removing {links.Count} leftover {(links.Count == 1 ? "link" : "links")}…");
        var done = new List<KeyBackup>();
        try { foreach (var link in links) if (machine.DeleteValue(link.Path, link.Name) is { } copy) done.Add(copy); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            return Failed(finding, ex.Message + RollBack(done, machine, steps), steps);
        }
        steps.Add($"Removed {done.Count} {(done.Count == 1 ? "link" : "links")}.");
        run.Backups.AddRange(done);
        return Done(finding, $"Removed {done.Count} {(done.Count == 1 ? "link" : "links")}.", steps);
    }

    private RepairResult RemoveKeys(RepairFinding finding, Run run, Steps steps)
    {
        var done = new List<(KeyBackup Copy, IKeyEditor Editor)>();
        run.Doing($"Removing {finding.Keys.Count} registry {(finding.Keys.Count == 1 ? "key" : "keys")} and saving a copy for Undo…");

        void Change(string path, Func<IKeyEditor, KeyBackup?> change)
        {
            var editor = InstallRepair.IsMachine(path) ? machine : user;
            KeyBackup? copy;
            try { copy = change(editor); }
            // A key in the user's own hive can carry permissions only an administrator can change; the helper reaches the same hive with more rights.
            catch (UnauthorizedAccessException) when (!InstallRepair.IsMachine(path))
            {
                steps.Add("The key's permissions kept this account out, so the administrator helper took over.");
                Elevate(run); editor = machine; copy = change(machine);
            }
            if (copy is not null) done.Add((copy, editor));
        }

        try
        {
            foreach (var key in finding.Keys) Change(key, editor => editor.Delete(key));
            // An update's registration is more than its keys: the program's own lists of updates and the update's transform are values in keys the program keeps, and one left dangling
            // still names the update. They go with the keys, in the same step, so a failure puts every one of them back.
            if (finding.Patch is { } patch)
            {
                foreach (var value in patch.TransformValues ?? []) Change(value.Path, editor => editor.DeleteValue(value.Path, value.Name));
                foreach (var value in patch.MultiStringValues ?? []) Change(value.Path, editor => editor.RemoveMultiStringItem(value.Path, value.Name, patch.Patch));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            var failed = new List<string>();
            foreach (var (copy, editor) in Enumerable.Reverse(done))
            {
                try { editor.Restore(copy); } catch (Exception back) when (back is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { failed.Add(Leaf(copy.Path)); }
            }
            return Failed(finding, ex.Message + (done.Count > 0 && failed.Count == 0 ? " The keys already removed were put back." : failed.Count > 0 ? $" {failed.Count} removed keys could not be put back; use Undo." : ""), steps);
        }
        run.Backups.AddRange(done.Select(x => x.Copy));
        run.Removed = done.Count > 0;
        // Said once the folders are dealt with (see SweptFolders): the program's own folder may be set aside next, and then it is not left anywhere.
        run.LeftIn = done.Count > 0 && finding.Alive && finding.Entry is { InstallLocation.Length: > 0 } entry ? entry.InstallLocation : null;
        var keys = done.Count(x => !x.Copy.ValuesOnly);
        var values = done.Count - keys;
        var removed = keys > 0 ? $"{keys} registry {(keys == 1 ? "key" : "keys")}" : "";
        if (values > 0) removed += (removed.Length > 0 ? " and " : "") + $"{values} {(values == 1 ? "value" : "values")} that name the update";
        return Done(finding, done.Count == 0 ? "It was already gone." : $"Removed {removed}.", steps);
    }

    private RepairResult StopService(RepairFinding finding, Run run, Steps steps)
    {
        if (elevated is null) return Failed(finding, "The administrator helper is not available.", steps);
        Elevate(run);
        run.Doing("Stopping the Windows Installer service…");
        if (!elevated.StopInstallerService())
        {
            steps.Add("The Windows Installer service would not stop.");
            return Failed(finding, "The service would not stop. Restarting Windows clears it.", steps);
        }
        steps.Add("Stopped the Windows Installer service so Windows starts a fresh one.");
        return Done(finding, "The service was stopped. Windows starts it again the next time an install needs it.", steps);
    }

    private RepairResult EnableService(RepairFinding finding, Run run, Steps steps)
    {
        if (elevated is null) return Failed(finding, "The administrator helper is not available.", steps);
        Elevate(run);
        run.Doing("Setting the Windows Installer service back to start when needed…");
        if (!elevated.EnableInstallerService())
        {
            steps.Add("Windows would not let the helper change the Windows Installer service.");
            return Failed(finding, "The service is still disabled. Group policy or security software may be keeping it that way.", steps);
        }
        steps.Add("Set the Windows Installer service to start when an install needs it, which is how Windows ships it.");
        return Done(finding, "The service is switched on again, so installs, repairs and uninstalls can start it.", steps);
    }

    // ---- Shortcuts and Start menu folders ----

    private bool IsMachineLink(string path) =>
        system.ShortcutRoots().Where(x => ShortcutPlaces.Under(path, x.Path)).OrderByDescending(x => x.Path.Length).FirstOrDefault()?.Machine ?? false;

    private IShortcutEditor Editor(string path) =>
        (IsMachineLink(path) ? machineLinks : userLinks) ?? throw new InvalidOperationException("Removing shortcuts is not available here.");

    /// <summary>Removes each shortcut or empty folder, keeping a copy of every one in <paramref name="done"/> as it goes so a failure can be taken back.</summary>
    private void Delete(IReadOnlyList<string> paths, Run run, List<ShortcutBackup> done)
    {
        foreach (var path in paths)
        {
            var editor = Editor(path);
            if (IsMachineLink(path)) Elevate(run);
            done.AddRange(editor.RemoveShortcut(path));
        }
    }

    /// <summary>Puts back what a failed step had already removed. Returns what could not be put back, which stays in the Undo tab.</summary>
    private List<ShortcutBackup> PutBack(List<ShortcutBackup> done)
    {
        var stuck = new List<ShortcutBackup>();
        foreach (var copy in Enumerable.Reverse(done))
        {
            try { Editor(copy.Path).RestoreShortcut(copy); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { stuck.Add(copy); }
        }
        done.Clear();
        return stuck;
    }

    private static string Count(int number, string one, string many) => number == 1 ? $"1 {one}" : $"{number} {many}";

    private static bool IsShortcutFile(string path) => path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".url", StringComparison.OrdinalIgnoreCase);

    private static string Describe(IReadOnlyList<string> paths)
    {
        var files = paths.Count(IsShortcutFile);
        var parts = new List<string>();
        if (files > 0) parts.Add(Count(files, "shortcut", "shortcuts"));
        if (paths.Count - files > 0) parts.Add(Count(paths.Count - files, "empty folder", "empty folders"));
        return string.Join(" and ", parts);
    }

    private RepairResult RemoveStale(RepairFinding finding, IReadOnlyList<string> paths, Run run, Steps steps)
    {
        run.Doing($"Removing {Describe(paths)} and saving a copy of each for Undo…");
        var done = new List<ShortcutBackup>();
        try { Delete(paths, run, done); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            steps.Add("Removing the shortcuts failed part of the way.");
            var stuck = PutBack(done);
            run.Links.AddRange(stuck);
            return Failed(finding, ex.Message + (stuck.Count == 0 ? " What was already removed was put back." : $" {stuck.Count} removed items could not be put back; use Undo."), steps);
        }
        system.ShellChanged(paths);
        run.Links.AddRange(done);
        var unsaved = paths.Count(IsShortcutFile) - done.Count(x => x.Data is not null && IsShortcutFile(x.Path));
        steps.Add($"Removed {Describe(paths)}; told Windows, so the Start menu and search drop {(paths.Count == 1 ? "it" : "them")} now.");
        if (unsaved > 0) steps.Add($"{Count(unsaved, "file was", "files were")} OneDrive placeholders that could not be read, so there is no copy of {(unsaved == 1 ? "it" : "them")} to put back.");
        return Done(finding, $"Removed {Describe(paths)}.", steps);
    }

    /// <summary>
    /// After a program's registry record is removed, takes away the shortcuts that started it and that are broken now, so Windows Search and the Start menu stop listing it.
    /// Shortcuts that still work are never touched, and the all-users Start menu is left for the next scan unless the helper is already approved.
    /// </summary>
    private RepairResult Swept(RepairFinding finding, RepairResult result, Run run, Steps steps) =>
        SweptFolders(finding, SweptShortcuts(finding, result, run, steps), run, steps);

    private RepairResult SweptShortcuts(RepairFinding finding, RepairResult result, Run run, Steps steps)
    {
        if (result.Status == RepairStatus.NotFixed || (finding.Entry is null && finding.Product is null)) return result;
        try
        {
            var picked = InstallRepair.SweepOf(system, InstallRepair.MarksOf(system, finding.Entry, finding.Product));
            if (picked.Count == 0) return result;
            var paths = picked.Where(x => run.Elevated || !x.Machine).Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var skipped = picked.Count(x => !run.Elevated && x.Machine);
            if (skipped > 0) steps.Add($"{Count(skipped, "leftover shortcut", "leftover shortcuts")} in the all-users Start menu were left alone, because removing them needs administrator permission. Scan again to clean them up.");
            if (paths.Count == 0) return result;

            run.Doing("Removing the shortcuts the program left behind…");
            var done = new List<ShortcutBackup>();
            try { Delete(paths, run, done); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
            {
                run.Links.AddRange(PutBack(done));
                steps.Add($"Could not remove the program's leftover shortcuts ({ex.Message}); they were left as they were.");
                return result;
            }
            system.ShellChanged(paths);
            run.Links.AddRange(done);
            steps.Add($"Also removed {Describe(paths)} that started the removed program, so Windows Search stops listing it.");
            return result with { Summary = result.Summary + $" Its leftover {Describe(paths)} {(paths.Count == 1 ? "was" : "were")} removed too." };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            steps.Add($"Could not look for the program's leftover shortcuts: {ex.Message}");
            return result;
        }
    }

    // ---- Installer files and program folders ----

    private IFolderEditor FolderEditor(string path) =>
        (RepairFolders.IsMachine(path) ? machineFolders : userFolders) ?? throw new InvalidOperationException("Setting folders aside is not available here.");

    /// <summary>Sets each folder aside, keeping where it went in <paramref name="done"/> as it goes so a failure can be taken back.</summary>
    private void SetAsideAll(IReadOnlyList<string> paths, Run run, List<FolderBackup> done)
    {
        foreach (var path in paths)
        {
            var editor = FolderEditor(path);
            if (RepairFolders.IsMachine(path)) Elevate(run);
            if (editor.SetAside(path, history.SetAsideFolder) is { } kept) done.Add(kept);
        }
    }

    /// <summary>Puts back what a failed step had already set aside. Returns what could not be put back, which stays in the Undo tab.</summary>
    private List<FolderBackup> PutBackAll(List<FolderBackup> done)
    {
        var stuck = new List<FolderBackup>();
        foreach (var kept in Enumerable.Reverse(done))
        {
            try { FolderEditor(kept.Original).PutBack(kept); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { stuck.Add(kept); }
        }
        done.Clear();
        return stuck;
    }

    private RepairResult SetAsideFound(RepairFinding finding, IReadOnlyList<string> paths, Run run, Steps steps)
    {
        run.Doing($"Setting {Count(paths.Count, "folder", "folders")} aside and keeping them for Undo…");
        var done = new List<FolderBackup>();
        try { SetAsideAll(paths, run, done); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            steps.Add("Setting the folders aside failed part of the way.");
            var stuck = PutBackAll(done);
            run.Moved.AddRange(stuck);
            return Failed(finding, ex.Message + (stuck.Count == 0 ? " What was already set aside was put back." : $" {stuck.Count} folders could not be put back; use Undo."), steps);
        }
        run.Moved.AddRange(done);
        steps.Add($"Set {Count(done.Count, "folder", "folders")} aside. They stay in the Quarantine tab until you put them back or 30 days pass.");
        return Done(finding, $"Set {Count(done.Count, "folder", "folders")} aside.", steps);
    }

    /// <summary>
    /// After a program's record is removed: sets aside the installer files its record left (icon folders, and the Package Cache of a program that is gone), the program's own folder when the person asked for that,
    /// and the rollback files of an interrupted install whose marker was just removed. Everything is kept for Undo.
    /// </summary>
    private RepairResult SweptFolders(RepairFinding finding, RepairResult result, Run run, Steps steps)
    {
        var left = run.LeftIn;
        run.LeftIn = null;
        var swept = SweepFolders(finding, result, run, steps);
        if (left is null || swept.Status == RepairStatus.NotFixed) return swept;
        // The program's own folder is only said to be left when it was: a removal the person asked to take the folder too has set it aside, and the summary says that instead.
        var kept = left.TrimEnd('\\');
        return run.Moved.Any(x => string.Equals(x.Original.TrimEnd('\\'), kept, StringComparison.OrdinalIgnoreCase) || ShortcutPlaces.Under(kept, x.Original))
            ? swept
            : swept with { Summary = swept.Summary + $" The program's own files were left in {left}; reinstall it to get them under Windows' control again, or delete that folder." };
    }

    private RepairResult SweepFolders(RepairFinding finding, RepairResult result, Run run, Steps steps)
    {
        var removed = run.Removed;
        run.Removed = false;
        if (!removed || result.Status == RepairStatus.NotFixed) return result;
        try
        {
            var found = new List<string>();
            if (finding.Entry is not null || finding.Product is not null)
            {
                var bundle = finding.Footprint is { Kind: "bundle" };
                // A program that is still on this PC keeps its installer files, which are what repairs and updates it, unless the person said to remove the program for good.
                if (!finding.Alive || run.Options.RemoveProgramFolders)
                    foreach (var code in InstallRepair.CodesOf(finding.Entry, finding.Product, bundle))
                    {
                        if (!bundle && system.ProductState(code) != Unknown) continue;
                        // The cached packages of a hidden sub-package belong to the setup program that installed it, which still uses them.
                        found.AddRange(system.InstallerLeftovers(code, packageCache: bundle || finding.Entry is { SystemComponent: false }));
                    }
                if (run.Options.RemoveProgramFolders) found.AddRange(InstallRepair.ProgramFolders(system, finding.Entry, finding.Product));
            }
            if (finding.Kind == RepairKind.InstallLock && !system.InstallerBusy() && system.RollbackFolder() is { } rollback) found.Add(rollback);

            // The person's own choice to remove a program's folder may ask for the helper; the installer files are only taken when it is already approved.
            var wanted = found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var paths = wanted.Where(x => run.Elevated || run.Options.RemoveProgramFolders || !RepairFolders.IsMachine(x)).ToList();
            if (wanted.Count > paths.Count) steps.Add($"{Count(wanted.Count - paths.Count, "leftover installer folder", "leftover installer folders")} were left alone, because setting them aside needs administrator permission. Scan again to clean them up.");
            if (paths.Count == 0) return result;

            run.Doing("Setting aside what the program left behind…");
            var done = new List<FolderBackup>();
            try { SetAsideAll(paths, run, done); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
            {
                run.Moved.AddRange(PutBackAll(done));
                steps.Add($"Could not set the program's leftover folders aside ({ex.Message}); they were left as they were.");
                return result;
            }
            run.Moved.AddRange(done);
            steps.Add($"Also set {Count(done.Count, "leftover folder", "leftover folders")} aside ({string.Join(", ", done.Take(3).Select(x => Path.GetFileName(x.Original)))}{(done.Count > 3 ? "…" : "")}). Undo puts them back.");
            return result with { Summary = result.Summary + $" Its {Count(done.Count, "leftover folder was", "leftover folders were")} set aside too." };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            steps.Add($"Could not look for the program's leftover folders: {ex.Message}");
            return result;
        }
    }

    // ---- Quarantine: what repairs removed, one thing at a time ----

    /// <summary>Everything the saved repairs removed that can be put back by itself: the folders they set aside and the shortcut files they removed, newest first.</summary>
    public IReadOnlyList<QuarantineItem> Quarantine()
    {
        var items = new List<QuarantineItem>();
        foreach (var batch in history.All())
        {
            foreach (var folder in batch.SetAside)
                items.Add(new(batch.Id, batch.Title, batch.Created, Path.GetFileName(folder.Original), folder.Original, QuarantineKind.Folder, folder, null));
            foreach (var link in batch.Shortcuts.Where(x => x.Data is not null))
                items.Add(new(batch.Id, batch.Title, batch.Created, Path.GetFileNameWithoutExtension(link.Path), link.Path, QuarantineKind.Shortcut, null, link));
        }
        return items;
    }

    /// <summary>
    /// Keeps (puts back) or removes for good each of these. Each one stands alone: one that cannot be done is reported and the rest carry on.
    /// A kept item leaves the repair it came from, so undoing that repair later does not put it back a second time.
    /// </summary>
    public async Task<QuarantineOutcome> ResolveAsync(IReadOnlyList<QuarantineItem> items, bool keep, CancellationToken cancellationToken = default, IProgress<RepairProgress>? progress = null)
    {
        var run = new Run(cancellationToken, new(), progress) { Total = items.Count };
        if (items.Any(IsMachineItem))
        {
            run.Doing("Asking Windows for administrator permission. Approve the prompt when it appears.");
            await unlock(cancellationToken).ConfigureAwait(false); run.Elevated = true;
        }
        var problems = new List<string>();
        var done = 0;
        try
        {
            await Task.Run(() =>
            {
                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    run.Begin(item.Name);
                    run.Doing(keep ? "Putting it back…" : "Removing it for good…");
                    try { Resolve(item, keep, run); done++; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { problems.Add($"{item.Name}: {ex.Message}"); }
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { relock(); }
        return new(done, problems);
    }

    private bool IsMachineItem(QuarantineItem item) => item.Folder is not null ? RepairFolders.IsMachine(item.Original) : IsMachineLink(item.Original);

    private void Resolve(QuarantineItem item, bool keep, Run run)
    {
        if (IsMachineItem(item)) Elevate(run);
        if (item.Folder is { } folder)
        {
            if (keep) FolderEditor(folder.Original).PutBack(folder); else FolderEditor(folder.Original).Discard(folder);
            history.Update(item.BatchId, batch => batch with { Moved = batch.SetAside.Where(x => x != folder).ToList() });
            return;
        }
        if (item.Link is not { } link) return;
        if (keep)
        {
            Editor(link.Path).RestoreShortcut(link);
            system.ShellChanged([link.Path]);
        }
        history.Update(item.BatchId, batch => batch with { Links = batch.Shortcuts.Where(x => x != link).ToList() });
    }

    // ---- Undo ----

    /// <summary>
    /// Puts back everything one repair removed, with the original permissions. It is all or nothing: if any key cannot be put back,
    /// the keys that were put back in this attempt are removed again, the repair stays in the Undo tab, and the reasons are returned.
    /// </summary>
    public async Task<UndoOutcome> UndoAsync(RepairBatch batch, CancellationToken cancellationToken = default, IProgress<RepairProgress>? progress = null)
    {
        var run = new Run(cancellationToken, new(), progress) { Total = 1 };
        run.Begin(batch.Title);
        if (batch.Keys.Any(x => InstallRepair.IsMachine(x.Path)) || batch.PutBack.Any(NeedsAdminFile) || batch.Shortcuts.Any(x => IsMachineLink(x.Path)) || batch.SetAside.Any(x => RepairFolders.IsMachine(x.Original)))
        {
            run.Doing("Asking Windows for administrator permission. Approve the prompt when it appears.");
            await unlock(cancellationToken).ConfigureAwait(false); run.Elevated = true;
        }
        run.Doing(batch.Keys.Count > 0 ? $"Putting back {batch.Keys.Count} registry {(batch.Keys.Count == 1 ? "key" : "keys")} with their original permissions…" : "Taking back what the repair put in place…");
        UndoOutcome outcome;
        try
        {
            outcome = await Task.Run(() =>
            {
                var result = Undo(batch, run);
                // Before the helper is let go: its copies of what was put back are only let go once the undo is whole, so one that failed part way can be tried again with the same copies.
                ForgetCopies(batch, run, result);
                return result;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { relock(); }
        if (outcome.Complete) history.Remove(batch.Id);
        return outcome;
    }

    private void ForgetCopies(RepairBatch batch, Run run, UndoOutcome outcome)
    {
        var tokens = new List<string>(run.Spare);
        if (outcome.Complete)
        {
            tokens.AddRange(batch.Keys.Select(x => x.Token ?? ""));
            tokens.AddRange(batch.Shortcuts.Select(x => x.Token ?? ""));
            tokens.AddRange(batch.SetAside.Select(x => x.Token ?? ""));
        }
        tokens = tokens.Where(x => RepairVault.IsToken(x)).Distinct().ToList();
        if (tokens.Count == 0 || elevated is null || !run.Elevated) return;
        try { elevated.ForgetCopies(tokens); }
        // The helper clears copies nobody names any more by itself, so one that stays does no harm.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    private UndoOutcome Undo(RepairBatch batch, Run run)
    {
        var applied = new List<(KeyBackup Copy, KeyBackup? Before, IKeyEditor Editor)>();
        var problems = new List<string>();
        foreach (var copy in Enumerable.Reverse(batch.Keys))
        {
            var editor = InstallRepair.IsMachine(copy.Path) ? machine : user;
            try
            {
                KeyBackup? before;
                try { before = editor.Snapshot(copy.Path); editor.Restore(copy); }
                catch (UnauthorizedAccessException) when (!InstallRepair.IsMachine(copy.Path))
                {
                    Elevate(run); editor = machine; before = editor.Snapshot(copy.Path); editor.Restore(copy);
                }
                applied.Add((copy, before, editor));
                // The snapshot is the helper's own copy, kept only for this undo's own rollback.
                if (before?.Token is { } spare) run.Spare.Add(spare);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
            {
                problems.Add($"{Leaf(copy.Path)}: {ex.Message}");
            }
        }
        var keyProblems = problems.Count;
        // The shortcuts come back once the registry has; the last one first removed is the first put back, so a folder exists before the file in it.
        var restored = new List<ShortcutBackup>();
        if (problems.Count == 0 && batch.Shortcuts.Count > 0)
        {
            run.Doing($"Putting back {Count(batch.Shortcuts.Count(x => x.Data is not null), "shortcut", "shortcuts")}…");
            foreach (var copy in Enumerable.Reverse(batch.Shortcuts))
            {
                try { Editor(copy.Path).RestoreShortcut(copy); restored.Add(copy); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
                {
                    problems.Add($"{Path.GetFileName(copy.Path)}: {ex.Message}");
                    break;
                }
            }
        }
        // The folders that were set aside come back last of the things a repair removed, the last one set aside first.
        var movedBack = new List<FolderBackup>();
        if (problems.Count == 0 && batch.SetAside.Count > 0)
        {
            run.Doing($"Moving {Count(batch.SetAside.Count, "folder", "folders")} back…");
            foreach (var kept in Enumerable.Reverse(batch.SetAside))
            {
                try { FolderEditor(kept.Original).PutBack(kept); movedBack.Add(kept); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
                {
                    problems.Add($"{Path.GetFileName(kept.Original)}: {ex.Message}");
                    break;
                }
            }
        }
        if (problems.Count == 0)
        {
            if (restored.Count > 0) system.ShellChanged(restored.Select(x => x.Path).ToList());
            // The files a repair put back go last, once everything else is back; one that cannot be removed leaves the repair in the Undo tab to try again.
            var removed = 0;
            foreach (var file in batch.PutBack)
            {
                run.Doing($"Removing the setup program the repair put back ({Path.GetFileName(file)})…");
                var remover = NeedsAdminFile(file) && elevated is not null ? elevated : ops;
                if (remover is null || remover.RemoveCopy(file)) removed++;
                else problems.Add($"{Path.GetFileName(file)}: Windows would not let TidyWindow remove the setup program it put back. The registry keys were put back.");
            }
            return new(applied.Count, problems, removed, restored.Count(x => x.Data is not null), movedBack.Count);
        }

        // Something could not be put back: take back what was, so the PC is exactly as it was before the undo.
        var stuck = new List<string>();
        foreach (var kept in Enumerable.Reverse(movedBack))
        {
            try { FolderEditor(kept.Original).TakeAgain(kept); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { stuck.Add($"{Path.GetFileName(kept.Original)}: {ex.Message}"); }
        }
        foreach (var copy in Enumerable.Reverse(restored))
        {
            try { Editor(copy.Path).RemoveShortcut(copy.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { stuck.Add($"{Path.GetFileName(copy.Path)}: {ex.Message}"); }
        }
        foreach (var (copy, before, editor) in Enumerable.Reverse(applied))
        {
            try
            {
                // Values put back into a list every program shares (the startup list): only those values go again, never the list itself.
                if (copy.ValuesOnly && !editor.IsAllowed(copy.Path)) foreach (var value in copy.Values) editor.DeleteValue(copy.Path, value.Name);
                else { editor.Delete(copy.Path); if (before is not null) editor.Restore(before); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException) { stuck.Add($"{Leaf(copy.Path)}: {ex.Message}"); }
        }
        var head = keyProblems > 0 ? $"{keyProblems} of {batch.Keys.Count} registry keys could not be put back, so nothing was restored." : "A shortcut or folder could not be put back, so nothing was restored.";
        if (stuck.Count > 0) problems.Add($"{stuck.Count} keys restored before the failure could not be taken out again and may still be there ({stuck[0]}).");
        problems.Insert(0, head);
        return new(0, problems);
    }
}
