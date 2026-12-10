using System.ComponentModel;
using System.Diagnostics;

namespace TidyWindow.Next.Core;

/// <summary>What an elevated clean did: the totals, plus plain-language notes about anything unusual. <paramref name="Declined"/> is set when the person said no to the permission prompt, so nothing ran.</summary>
public sealed record SystemCleanReport(CleanupResult Result, string[] Notes, bool Declined = false);

/// <summary>The size the elevated helper found for one rule. <see cref="Unmeasured"/> means Windows reports the size only after it has cleaned; <see cref="Estimated"/> means Windows' own guess, not a count.</summary>
public sealed record MeasuredItem(string Id, long Bytes, int Files, int Unreadable, bool Unmeasured, string? Note = null, bool Estimated = false);

/// <summary>The few machine operations system cleanup needs, replaceable in tests.</summary>
public interface ISystemTools
{
    /// <summary>Runs a program to completion and returns its exit code.</summary>
    Task<int> RunAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken);
    /// <summary>
    /// Runs a Windows program that has a window and starts helpers of its own (Disk Cleanup), and does not rely on it to behave: the run ends when every process it started has
    /// ended, its windows are hidden so nobody can close it half way, and it is ended if it does nothing for <paramref name="stallLimit"/>.
    /// </summary>
    async Task<ToolOutcome> RunWindowToolAsync(string fileName, string[] arguments, TimeSpan timeout, TimeSpan stallLimit, CancellationToken cancellationToken) =>
        new(await RunAsync(fileName, arguments, timeout, cancellationToken).ConfigureAwait(false), ToolEnd.Finished);
    /// <summary>Like <see cref="RunAsync"/>, but also returns what the program printed.</summary>
    Task<(int ExitCode, string Output)> RunForOutputAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken);
    /// <summary>Turns one Disk Cleanup handler on or off for the unattended run that follows.</summary>
    void SetCleanupHandler(string handler, int slot, bool enabled);
    /// <summary>Turns the slot off for every handler, so an interrupted earlier run or another script cannot make the unattended run clean more than was asked for.</summary>
    void ClearCleanupHandlers(int slot);
    long FreeBytes(string drive);
    /// <summary>
    /// Asks one Windows Disk Cleanup handler how much it could free on a drive, directly and without cleaning. <see cref="VolumeCacheStatus.Unavailable"/> means this machine cannot ask (no such handler,
    /// or not Windows), so the size stays unknown until Disk Cleanup has run.
    /// </summary>
    Task<VolumeCacheResult> MeasureVolumeCacheAsync(string drive, string handler, TimeSpan timeout, CancellationToken cancellationToken) =>
        Task.FromResult(new VolumeCacheResult(VolumeCacheStatus.Unavailable, 0, 0));
    /// <summary>
    /// Has one Windows Disk Cleanup handler clean a drive directly, isolated from this process, and report what it freed through <paramref name="onProgress"/>. <see cref="VolumeCacheStatus.Unavailable"/>
    /// tells the caller to use Disk Cleanup itself for this handler.
    /// </summary>
    Task<VolumeCacheResult> PurgeVolumeCacheAsync(string drive, string handler, TimeSpan timeout, TimeSpan stallLimit, Action<VolumeCacheProgress>? onProgress, CancellationToken cancellationToken) =>
        Task.FromResult(new VolumeCacheResult(VolumeCacheStatus.Unavailable, 0, 0));
}

/// <param name="volumeCacheWorker">The program that runs a Disk Cleanup handler in isolation. By default the helper itself (TidyWindow.CleanHost.exe); when this process is not the helper, handlers run on a thread of this process.</param>
public sealed class WindowsSystemTools(string? volumeCacheWorker = null) : ISystemTools
{
    private const string Handlers = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";
    private static readonly TimeSpan MeasureStallLimit = TimeSpan.FromSeconds(60);

    public async Task<int> RunAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
        (await RunForOutputAsync(fileName, arguments, timeout, cancellationToken).ConfigureAwait(false)).ExitCode;

    public Task<ToolOutcome> RunWindowToolAsync(string fileName, string[] arguments, TimeSpan timeout, TimeSpan stallLimit, CancellationToken cancellationToken) =>
        SupervisedTool.RunAsync(fileName, arguments, timeout, stallLimit, lockWindows: true, endWithUs: true, cancellationToken, alsoWatch: ["TiWorker", "TrustedInstaller", "dismhost"]);

    public Task<VolumeCacheResult> MeasureVolumeCacheAsync(string drive, string handler, TimeSpan timeout, CancellationToken cancellationToken) =>
        VolumeCacheHost.RunAsync("measure", drive, handler, timeout, MeasureStallLimit, null, cancellationToken, volumeCacheWorker);

    public Task<VolumeCacheResult> PurgeVolumeCacheAsync(string drive, string handler, TimeSpan timeout, TimeSpan stallLimit, Action<VolumeCacheProgress>? onProgress, CancellationToken cancellationToken) =>
        VolumeCacheHost.RunAsync("purge", drive, handler, timeout, stallLimit, onProgress, cancellationToken, volumeCacheWorker);

    public async Task<(int ExitCode, string Output)> RunForOutputAsync(string fileName, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(fileName) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var lease = ChildProcesses.Begin();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{fileName} could not be started.");
        // The component store cleanup runs through here and must be allowed to finish even if the app goes; everything else ends with this process.
        if (!ProcessJob.MustFinish(fileName)) ProcessJob.TryAttach(process);
        // Output is always drained so a chatty tool never blocks on a full pipe; the exit code is what decides success.
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); await Task.WhenAll(output, errors).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                // The lease below is held until the program is really gone, so closing the app waits for it.
                process.WaitForExit(2000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException($"{Path.GetFileName(fileName)} did not finish in time.");
        }
        return (process.ExitCode, output.Result);
    }

    public void SetCleanupHandler(string handler, int slot, bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"{Handlers}\{handler}", writable: true) ?? throw new InvalidOperationException($"Windows has no \"{handler}\" cleanup handler.");
        var name = $"StateFlags{slot:D4}";
        if (enabled) key.SetValue(name, 2, Microsoft.Win32.RegistryValueKind.DWord);
        else key.DeleteValue(name, throwOnMissingValue: false);
    }

    public void ClearCleanupHandlers(int slot)
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = $"StateFlags{slot:D4}";
        using var handlers = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Handlers);
        foreach (var handler in handlers?.GetSubKeyNames() ?? [])
        {
            try
            {
                using var key = handlers!.OpenSubKey(handler, writable: true);
                if (key?.GetValue(name) is not null) key.DeleteValue(name, throwOnMissingValue: false);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
    }

    public long FreeBytes(string drive) => new DriveInfo(drive).AvailableFreeSpace;
}

/// <summary>
/// Runs the administrator-only part of a clean: files in protected Windows folders go through the normal cleaner, and the
/// areas Windows must manage itself go through Windows' own tools. Nothing here takes ownership of files or edits permissions.
/// A stop request (the person, or the app going away) ends the run between steps and returns what was done by then.
/// </summary>
public sealed class SystemCleanJob(CleanupContext context, ISystemTools tools)
{
    private const int HandlerSlot = 5099;
    private static readonly TimeSpan ComponentStoreLimit = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan CleanmgrLimit = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan ComponentStoreAnalysisLimit = TimeSpan.FromMinutes(10);
    /// <summary>Disk Cleanup that has done no work at all for this long (a good run takes seconds), neither itself nor the Windows servicing behind it, is finished or stuck (a handler can hang for good, which on some Windows builds it does about half the time); either way it is ended and started again.</summary>
    private static readonly TimeSpan CleanmgrStallLimit = TimeSpan.FromSeconds(45);
    /// <summary>How many times a hung Disk Cleanup is started again before its handlers are tried one at a time, and how many tries each of those gets.</summary>
    private const int CleanmgrAttempts = 3, HandlerAttempts = 2;
    private const string StalledNote = "Windows Disk Cleanup kept stopping responding and was ended. Whatever it had removed stays removed.";
    internal const string StoppedNote = "Cleaning was stopped before it finished. Anything already removed stays removed.";
    private const string FreeSpaceNote = "The space freed here is approximate: it is measured from the change in free space on the system drive while Windows worked.";
    /// <summary>One handler's own cleaning can take a long time (the previous Windows installation is tens of gigabytes), but one that does no work at all for this long is hung.</summary>
    private static readonly TimeSpan VolumeCachePurgeLimit = TimeSpan.FromMinutes(45), VolumeCacheStallLimit = TimeSpan.FromSeconds(90), VolumeCacheMeasureLimit = TimeSpan.FromMinutes(2);

    public async Task<SystemCleanReport> RunAsync(IReadOnlyList<CleanupRule> catalog, IReadOnlyCollection<string> ruleIds, IProgress<CleanupProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var timer = Stopwatch.StartNew();
        var notes = new List<string>();
        // Only rules marked for administrators run here: this is the elevated surface, so it never accepts anything else by name.
        var rules = catalog.Where(rule => rule.Admin && ruleIds.Contains(rule.Id)).ToList();
        if (!context.IsAdministrator)
            return new(new CleanupResult(0, 0, 0, 0, rules.Count, null, 0, timer.Elapsed), ["Administrator rights were not available, so nothing was cleaned."]);

        IReadOnlyList<CleanupFinding> findings;
        try { findings = await new CleanupScanner(context).ScanAsync(rules, null, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(new CleanupResult(0, 0, 0, 0, 0, null, 0, timer.Elapsed, Stopped: true), [StoppedNote]); }
        var files = await new CleanupCleaner(context).CleanAsync(findings.Where(x => !x.Rule.IsSystemAction && x.HasContent).ToList(), progress, cancellationToken).ConfigureAwait(false);
        long freed = files.FreedBytes; int removed = files.Removed, failed = files.Failed;
        var stopped = files.Stopped;

        foreach (var finding in findings.Where(x => x.Rule.IsSystemAction && x.HasContent))
        {
            if (stopped || cancellationToken.IsCancellationRequested) { stopped = true; break; }
            // Windows' own tools can run for minutes without output, so say which one has started.
            progress?.Report(new CleanupProgress(finding.Rule.Name, freed, removed, Starting: true));
            try
            {
                var (bytes, count, note) = await RunActionAsync(finding, progress, cancellationToken).ConfigureAwait(false);
                freed += bytes; removed += count;
                if (note is not null) notes.Add(note);
                progress?.Report(new CleanupProgress(finding.Rule.Name, freed, removed));
            }
            catch (OperationCanceledException) { stopped = true; break; }
            catch (Exception ex)
            {
                failed++;
                notes.Add($"{finding.Rule.Name} could not be cleaned: {ex.Message}");
            }
        }
        if (stopped) notes.Add(StoppedNote);
        return new(new CleanupResult(freed, removed, files.InUse, files.Denied, failed, null, 0, timer.Elapsed, stopped), notes.ToArray());
    }

    /// <summary>
    /// Measures what the given administrator rules could free, without cleaning anything. Files areas are scanned with full access, so
    /// nothing is left unreadable. Areas only Windows can size (the component store, driver packages) are reported as sized-after-cleaning,
    /// which keeps the measure a plain folder walk. With <paramref name="estimate"/> the component store is also sized by Windows' own
    /// analysis, which can take minutes, so it goes last and every other size is reported through <paramref name="progress"/> as soon as it is known.
    /// </summary>
    public async Task<IReadOnlyList<MeasuredItem>> MeasureAsync(IReadOnlyList<CleanupRule> catalog, IReadOnlyCollection<string> ruleIds, IProgress<MeasuredItem>? progress = null, bool estimate = false, CancellationToken cancellationToken = default)
    {
        // Same guard as cleaning: only rules marked for administrators are ever looked at here.
        var rules = catalog.Where(rule => rule.Admin && ruleIds.Contains(rule.Id)).ToList();
        if (!context.IsAdministrator) throw new InvalidOperationException("Administrator rights were not available, so nothing was measured.");
        var findings = await new CleanupScanner(context).ScanAsync(rules, null, cancellationToken).ConfigureAwait(false);
        var measured = new Dictionary<string, MeasuredItem>();
        foreach (var finding in findings.OrderBy(x => estimate && x.Rule.Action == CleanupAction.ComponentStore))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rule = finding.Rule;
            MeasuredItem item;
            if (estimate && rule.Action == CleanupAction.ComponentStore) item = await AnalyzeComponentStoreAsync(rule, cancellationToken).ConfigureAwait(false);
            else
            {
                var note = finding.Unmeasured ? "Windows reports the size only after it has cleaned." : null;
                item = new MeasuredItem(rule.Id, finding.Bytes, finding.Files, finding.Unreadable, finding.Unmeasured, note);
                // Windows' cleanup handlers can size themselves when asked directly; only when every one of them answers is the size real.
                if (rule.Action == CleanupAction.DiskCleanup && finding.Unmeasured && await MeasureDiskCleanupAsync(rule, cancellationToken).ConfigureAwait(false) is { } sized) item = sized;
            }
            measured[rule.Id] = item;
            progress?.Report(item);
        }
        return findings.Select(x => measured[x.Rule.Id]).ToList();
    }

    private async Task<MeasuredItem> AnalyzeComponentStoreAsync(CleanupRule rule, CancellationToken token)
    {
        var windows = context.Variable("WINDIR");
        MeasuredItem Unknown(string note) => new(rule.Id, 0, 0, 0, true, note);
        if (string.IsNullOrWhiteSpace(windows)) return Unknown("The Windows folder is unknown.");
        try
        {
            var (exit, output) = await tools.RunForOutputAsync(Path.Combine(windows, "System32", "Dism.exe"), ["/Online", "/Cleanup-Image", "/AnalyzeComponentStore"], ComponentStoreAnalysisLimit, token).ConfigureAwait(false);
            if (exit != 0) return Unknown(DismAnalyzeFailure(exit));
            return ComponentStoreAnalysis.Reclaimable(output) is { } bytes
                ? new MeasuredItem(rule.Id, bytes, bytes > 0 ? 1 : 0, 0, false, "Estimated by Windows; the space actually freed is shown afterwards.", Estimated: true)
                : Unknown("Windows did not give a size for this.");
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception) { return Unknown(ex.Message); }
    }

    /// <summary>
    /// Runs Disk Cleanup under watch (see <see cref="SupervisedTool"/>) and says how it ended. One that goes idle is hung, so it is ended and started again, up to
    /// <paramref name="attempts"/> times, and the person is told each time: its handlers can hang at random, and a restart usually gets past it. A program that ran out of
    /// time is an error. Any other failure is an error code. A run still hung after its last try is returned as stalled for the caller to deal with.
    /// </summary>
    private async Task<ToolOutcome> RunDiskCleanupAsync(string system32, string step, int attempts, IProgress<CleanupProgress>? progress, CancellationToken token)
    {
        ToolOutcome run;
        var attempt = 0;
        do
        {
            if (attempt > 0) progress?.Report(new CleanupProgress(step, 0, 0, Starting: true, Detail: $"Windows Disk Cleanup stopped responding, so it was ended and started again (try {attempt + 1} of {attempts})."));
            run = await tools.RunWindowToolAsync(Path.Combine(system32, "cleanmgr.exe"), [$"/sagerun:{HandlerSlot}"], CleanmgrLimit, CleanmgrStallLimit, token).ConfigureAwait(false);
        }
        while (run.End == ToolEnd.Stalled && ++attempt < attempts);
        if (run.End == ToolEnd.TimedOut) throw new TimeoutException("Windows Disk Cleanup did not finish in time.");
        if (run.End == ToolEnd.Finished && run.ExitCode != 0) throw new InvalidOperationException($"Windows Disk Cleanup reported error code {run.ExitCode}.");
        return run;
    }

    /// <summary>
    /// Has one Disk Cleanup handler clean the drive directly (see <see cref="VolumeCacheHost"/>), telling the person which handler is working and what it has freed so far.
    /// A stop request ends the whole action; every other outcome is returned for the caller to judge.
    /// </summary>
    private async Task<VolumeCacheResult> PurgeHandlerAsync(string drive, string handler, string step, long freedSoFar, int total, int index, IProgress<CleanupProgress>? progress, CancellationToken token)
    {
        progress?.Report(new CleanupProgress(step, 0, 0, Starting: true, Detail: total > 1 ? $"Cleaning {handler} ({index + 1} of {total})…" : $"Cleaning {handler}…"));
        var result = await tools.PurgeVolumeCacheAsync(drive, handler, VolumeCachePurgeLimit, VolumeCacheStallLimit,
            p => progress?.Report(new CleanupProgress(step, freedSoFar + p.SpaceFreed, 0, Partial: true, Detail: string.IsNullOrWhiteSpace(p.Status) ? handler : $"{handler}: {p.Status}")), token).ConfigureAwait(false);
        if (result.Status == VolumeCacheStatus.Cancelled) throw new OperationCanceledException(token);
        return result;
    }

    /// <summary>What to tell the person about a handler that did not finish, or null when it did (or had nothing to do).</summary>
    private static string? HandlerProblem(string handler, VolumeCacheResult result) => result.Status switch
    {
        VolumeCacheStatus.Stalled => $"Windows stopped responding while cleaning “{handler}”, so it was ended and skipped.",
        VolumeCacheStatus.TimedOut => $"Windows was still cleaning “{handler}” after {VolumeCachePurgeLimit.TotalMinutes:0} minutes, so it was ended.",
        VolumeCacheStatus.Failed => $"Windows could not clean “{handler}”{(string.IsNullOrWhiteSpace(result.Detail) ? "." : ": " + result.Detail)}",
        _ => null
    };

    /// <summary>
    /// Disk Cleanup itself, for the handlers that could not be asked directly: they are switched on for the unattended run, the run is watched and started again if it hangs,
    /// and every handler is switched back off whatever happens. Returns whether it stayed hung, and the handlers given up on when it was run for each of them in turn.
    /// </summary>
    private async Task<(bool Stalled, List<string> Skipped)> RunCleanmgrAsync(string system32, string step, IReadOnlyList<string> handlers, IProgress<CleanupProgress>? progress, CancellationToken token)
    {
        var armed = new List<string>();
        var skipped = new List<string>();
        var stalled = false;
        try
        {
            tools.ClearCleanupHandlers(HandlerSlot);
            foreach (var handler in handlers) { tools.SetCleanupHandler(handler, HandlerSlot, true); armed.Add(handler); }
            var run = await RunDiskCleanupAsync(system32, step, CleanmgrAttempts, progress, token).ConfigureAwait(false);
            if (run.End == ToolEnd.Stalled)
            {
                // Still hung after every try with everything switched on. One handler is the likely cause, so each gets a run of its own: the others are still cleaned,
                // and only the one that hangs is given up on.
                stalled = handlers.Count == 1;
                if (handlers.Count > 1)
                    foreach (var handler in handlers)
                    {
                        tools.ClearCleanupHandlers(HandlerSlot);
                        tools.SetCleanupHandler(handler, HandlerSlot, true);
                        if ((await RunDiskCleanupAsync(system32, step, HandlerAttempts, progress, token).ConfigureAwait(false)).End == ToolEnd.Stalled) skipped.Add(handler);
                    }
            }
        }
        finally
        {
            foreach (var handler in armed)
                try { tools.SetCleanupHandler(handler, HandlerSlot, false); } catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return (stalled, skipped);
    }

    /// <summary>
    /// Sizes a Disk Cleanup rule by asking each of its handlers directly. Null (the size stays unknown until Windows has cleaned) unless every present handler gave a real answer:
    /// one that cannot be asked, hangs or fails could be hiding any amount.
    /// </summary>
    private async Task<MeasuredItem?> MeasureDiskCleanupAsync(CleanupRule rule, CancellationToken token)
    {
        if (context.Variable("SYSTEMDRIVE") is not { Length: > 0 } drive) return null;
        long total = 0;
        var answered = 0;
        foreach (var handler in rule.Handlers.Where(handler => context.HandlerFolders(handler) is not null))
        {
            token.ThrowIfCancellationRequested();
            var result = await tools.MeasureVolumeCacheAsync(drive, handler, VolumeCacheMeasureLimit, token).ConfigureAwait(false);
            switch (result.Status)
            {
                case VolumeCacheStatus.Ok: total += result.SpaceUsed; answered++; break;
                case VolumeCacheStatus.NothingToClean: answered++; break;
                case VolumeCacheStatus.Cancelled: throw new OperationCanceledException(token);
                default: return null;
            }
        }
        return answered > 0 ? new MeasuredItem(rule.Id, total, total > 0 ? 1 : 0, 0, Unmeasured: false) : null;
    }

    private async Task<(long Freed, int Removed, string? Note)> RunActionAsync(CleanupFinding finding, IProgress<CleanupProgress>? progress, CancellationToken token)
    {
        var windows = context.Variable("WINDIR") ?? throw new InvalidOperationException("The Windows folder is unknown.");
        var drive = context.Variable("SYSTEMDRIVE") ?? throw new InvalidOperationException("The system drive is unknown.");
        var system32 = Path.Combine(windows, "System32");
        switch (finding.Rule.Action)
        {
            case CleanupAction.ComponentStore:
            {
                // The component store is mostly hard links, so its size cannot be added up; free space before and after is the honest measure.
                var before = tools.FreeBytes(drive);
                // DISM stopped part-way through its cleanup can leave the component store with a pending operation that only a restart resolves, so a stop
                // request lets it finish and takes effect before the next action. Only the time limit ends it early, and then the note says what to do.
                int exit;
                try { exit = await tools.RunAsync(Path.Combine(system32, "Dism.exe"), ["/Online", "/Cleanup-Image", "/StartComponentCleanup"], ComponentStoreLimit, CancellationToken.None).ConfigureAwait(false); }
                catch (TimeoutException) { throw new InvalidOperationException($"Windows was still cleaning its update files after {ComponentStoreLimit.TotalMinutes:0} minutes and was stopped. If Windows Update reports a pending operation, restart the PC."); }
                var needsRestart = exit is 3010 or unchecked((int)0x80070BC2);
                if (exit != 0 && !needsRestart) throw new InvalidOperationException(DismCleanupFailure(exit));
                var gained = Math.Max(0, tools.FreeBytes(drive) - before);
                return (gained, gained > 0 ? 1 : 0, (needsRestart ? "Windows needs a restart to finish cleaning its update files. " : "") + FreeSpaceNote);
            }
            case CleanupAction.PreviousWindows:
            {
                var folder = finding.Roots.FirstOrDefault() ?? Path.Combine(drive + Path.DirectorySeparatorChar, "Windows.old");
                const string handler = "Previous Installations";
                var result = await PurgeHandlerAsync(drive, handler, finding.Rule.Name, 0, 1, 0, progress, token).ConfigureAwait(false);
                string? problem = null;
                if (result.Status == VolumeCacheStatus.Unavailable)
                {
                    // This Windows cannot be asked directly, so Disk Cleanup itself is used, for this one handler.
                    var (cleanmgrStalled, _) = await RunCleanmgrAsync(system32, finding.Rule.Name, [handler], progress, token).ConfigureAwait(false);
                    if (cleanmgrStalled) problem = StalledNote;
                }
                else if (HandlerProblem(handler, result) is { } text) problem = text;
                return Directory.Exists(folder)
                    ? (0, 0, "Windows did not remove the previous Windows installation. It may need a restart first." + (problem is null ? "" : " " + problem))
                    : (finding.Bytes, finding.Files, problem);
            }
            case CleanupAction.DiskCleanup:
            {
                var handlers = finding.Rule.Handlers.Where(handler => context.HandlerFolders(handler) is not null).ToList();
                var before = tools.FreeBytes(drive);
                long comFreed = 0;
                var answered = 0;
                var unavailable = new List<string>();
                var problems = new List<string>();
                // Each handler is asked directly and in a worker of its own, so one that hangs or fails costs only itself and the rest are still cleaned.
                for (var i = 0; i < handlers.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var handler = handlers[i];
                    var result = await PurgeHandlerAsync(drive, handler, finding.Rule.Name, comFreed, handlers.Count, i, progress, token).ConfigureAwait(false);
                    switch (result.Status)
                    {
                        case VolumeCacheStatus.Ok:
                            comFreed += result.FreedBytes > 0 ? result.FreedBytes : result.SpaceUsed;
                            answered++;
                            break;
                        case VolumeCacheStatus.NothingToClean:
                            break;
                        case VolumeCacheStatus.Unavailable:
                            unavailable.Add(handler);
                            break;
                        default:
                            comFreed += result.FreedBytes;
                            if (HandlerProblem(handler, result) is { } text) problems.Add(text);
                            break;
                    }
                }
                // Only a handler Windows could not be asked directly is left to Disk Cleanup itself, as before.
                var cleanmgrRan = unavailable.Count > 0;
                var stalled = false;
                var skipped = new List<string>();
                if (cleanmgrRan) (stalled, skipped) = await RunCleanmgrAsync(system32, finding.Rule.Name, unavailable, progress, token).ConfigureAwait(false);
                // Handlers count what they freed. When Disk Cleanup itself ran, or a handler cleaned but counted nothing, free space before and after is the honest measure instead.
                var delta = Math.Max(0, tools.FreeBytes(drive) - before);
                var gained = comFreed;
                var estimated = false;
                if (cleanmgrRan) { gained = Math.Max(delta, comFreed); estimated = true; }
                else if (comFreed == 0 && answered > 0 && delta > 0) { gained = delta; estimated = true; }
                var note = estimated ? FreeSpaceNote : "";
                if (stalled) note += " " + StalledNote;
                if (skipped.Count > 0) note += $" Windows Disk Cleanup kept hanging on {string.Join(", ", skipped)} even after a retry, so {(skipped.Count == 1 ? "that one was" : "those were")} skipped. The rest was cleaned.";
                if (problems.Count > 0) note += " " + string.Join(" ", problems) + " The rest was cleaned.";
                return (gained, gained > 0 ? 1 : 0, note.Trim().Length == 0 ? null : note.Trim());
            }
            case CleanupAction.Hibernation:
            {
                var exit = await tools.RunAsync(Path.Combine(system32, "powercfg.exe"), ["/hibernate", "off"], TimeSpan.FromMinutes(2), token).ConfigureAwait(false);
                if (exit != 0) throw new InvalidOperationException($"powercfg reported error code {exit}.");
                // Windows removes hiberfil.sys when hibernate goes off. The file is looked at again rather than the size from the scan being taken on trust.
                var file = Path.Combine(drive + Path.DirectorySeparatorChar, "hiberfil.sys");
                return File.Exists(file)
                    ? (0, 0, "Hibernate is off, but Windows has not removed the hibernation file yet; it may go after a restart. Turn hibernate back on any time with: powercfg /hibernate on")
                    : (finding.Bytes, 1, "Hibernate and Fast Startup are now off. Turn them back on with: powercfg /hibernate on");
            }
            default: throw new InvalidOperationException("This is not a system action.");
        }
    }
    /// <summary>Turns DISM's raw exit code (often a negative HRESULT such as 0x800F0806 / CBS_E_PENDING) into a plain-language explanation.</summary>
    internal static string DismCleanupFailure(int exit) => unchecked((uint)exit) switch
    {
        0x800F0806 => "Windows has a pending update that needs a restart first. Restart the PC and try again (0x800F0806).",
        0x80070020 or 0x800F0805 or 0x800F080D => $"Windows Update is busy right now. Wait a moment for it to finish and try again (0x{exit:X8}).",
        0x80070422 => "The Windows Modules Installer service is disabled, so Windows could not clean its update files (0x80070422).",
        0x800F081F or 0x800F0906 or 0x800F0907 or 0x800F0831 => $"The Windows component store needs repair before it can be cleaned (0x{exit:X8}).",
        _ => exit < 0 ? $"Windows reported error code 0x{exit:X8}." : $"Windows reported error code {exit}."
    };

    private static string DismAnalyzeFailure(int exit) => unchecked((uint)exit) switch
    {
        0x800F0806 => "Windows has a pending update that needs a restart first (0x800F0806).",
        0x80070422 => "The Windows Modules Installer service is disabled (0x80070422).",
        _ => exit < 0 ? $"Windows could not estimate this (error code 0x{exit:X8})." : $"Windows could not estimate this (error code {exit})."
    };
}

/// <summary>Reads the report of <c>Dism /AnalyzeComponentStore</c>.</summary>
public static partial class ComponentStoreAnalysis
{
    [System.Text.RegularExpressions.GeneratedRegex(@":\s*(?<n>\d+(?:[.,]\d+)?)\s*(?<u>[KMGT]B)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Size();

    /// <summary>
    /// Space Windows can give back: "Backups and Disabled Features" plus "Cache and Temporary Data", the 4th and 5th sizes in the report.
    /// The labels are translated, so the sizes are taken by position. Null when the report does not look as expected: too few sizes, or parts that add up
    /// to more than the store itself (the 2nd size), which means the lines are not laid out the way this expects.
    /// </summary>
    public static long? Reclaimable(string output)
    {
        var sizes = new List<long>();
        foreach (var line in output.Split('\n'))
        {
            var match = Size().Match(line.TrimEnd());
            if (!match.Success) continue;
            var number = double.Parse(match.Groups["n"].Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture);
            var scale = char.ToUpperInvariant(match.Groups["u"].Value[0]) switch { 'K' => 1024d, 'M' => 1048576d, 'G' => 1073741824d, _ => 1099511627776d };
            sizes.Add((long)(number * scale));
        }
        if (sizes.Count < 5) return null;
        var reclaimable = sizes[3] + sizes[4];
        return reclaimable <= sizes[1] ? reclaimable : null;
    }
}
