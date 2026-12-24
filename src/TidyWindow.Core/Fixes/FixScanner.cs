using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>What the scan has to say about one fix.</summary>
/// <param name="Answered">False when none of its checks could tell, which is said plainly and never shown as "fine".</param>
public sealed record FixScanResult(FixItem Item, IReadOnlyList<FixFinding> Findings, bool Answered)
{
    public IReadOnlyList<FixFinding> Problems => Findings.Where(x => x.Kind == FixFindingKind.Problem).ToList();
    public IReadOnlyList<FixFinding> Maybes => Findings.Where(x => x.Kind == FixFindingKind.Maybe).ToList();
    public bool HasProblem => Problems.Count > 0;
    /// <summary>What the person can do about it, in the words of the check.</summary>
    public IReadOnlyList<string> Advice => Findings.Where(x => x.Kind == FixFindingKind.Next).Select(x => x.Text).ToList();
    /// <summary>
    /// Whether running the fix does something about what was found. A diagnosis changes nothing, and something only worth a look is changed by the fix
    /// just when one of its options is for it; otherwise what to do is up to the person.
    /// </summary>
    public bool CanRepair => !Item.IsDiagnosis && (HasProblem || Maybes.Any(x => x.Options is { Length: > 0 }));

    /// <summary>The options to start the fix with: the ones it always starts with, and the ones its findings say deal with them.</summary>
    public IReadOnlyList<string> Options => FixPlan.DefaultOptions(Item)
        .Concat(Problems.Concat(Problems.Count > 0 ? [] : Maybes).SelectMany(x => x.Options ?? []).Where(x => Item.Options.Any(o => o.Id.Equals(x, StringComparison.OrdinalIgnoreCase))))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>
/// Finds out which fixes this PC needs. It runs the checks marked for it in the catalog, a few at a time, as the signed-in user: every one of them
/// only reads (the guard refuses a catalog where one does not), so a scan changes nothing and asks for no permission.
/// </summary>
/// <param name="limit">The longest one check may take before the scan goes on without its answer.</param>
/// <param name="lastRun">When a fix last put things right: trouble in the logs from before then has been dealt with, so it is not reported again.</param>
public sealed class FixScanner(IReadOnlyList<FixItem> catalog, IFixStepExecutor executor, TimeSpan? limit = null, Func<FixItem, DateTimeOffset?>? lastRun = null)
{
    private const int AtOnce = 4;
    private readonly TimeSpan limit = limit ?? TimeSpan.FromSeconds(45);

    /// <summary>The fixes the scan can say something about.</summary>
    public IReadOnlyList<FixItem> Covered { get; } = catalog.Where(x => x.Steps.Any(s => s.Scan)).ToList();

    /// <summary>Checks every covered fix and reports each one as its answer comes in. A check that breaks or hangs never ends the scan.</summary>
    /// <exception cref="OperationCanceledException">The scan was stopped.</exception>
    public async Task<IReadOnlyList<FixScanResult>> RunAsync(IProgress<FixScanResult>? progress, CancellationToken cancellationToken)
    {
        using var room = new SemaphoreSlim(AtOnce, AtOnce);
        return await Task.WhenAll(Covered.Select(async item =>
        {
            await room.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var result = await CheckAsync(item, cancellationToken).ConfigureAwait(false);
                progress?.Report(result);
                return result;
            }
            finally { room.Release(); }
        })).ConfigureAwait(false);
    }

    public async Task<FixScanResult> CheckAsync(FixItem item, CancellationToken cancellationToken)
    {
        var findings = new List<FixFinding>();
        var answered = false;
        foreach (var step in item.Steps.Where(x => x.Scan))
        {
            // The guard has already refused a catalog with a scan step that changes anything; this holds for one built by hand as well.
            if (step.Phase != FixPhase.Check || !FixGuard.OnlyReads(step)) throw new InvalidOperationException("Only a check that changes nothing can be part of the scan.");
            var heard = new Listener();
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timer.CancelAfter(limit);
            int code;
            try { code = await executor.ExecuteAsync(new(item, [], Array.IndexOf(item.Steps, step), step, lastRun?.Invoke(item)), heard, timer.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { continue; }
            catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { continue; }
            // What a check said before it broke half way is not trusted: half an answer is how a healthy PC gets a false alarm.
            if (!step.Ok.Contains(code) && !step.Warn.Contains(code)) continue;
            answered = true;
            findings.AddRange(heard.Findings);
        }
        return new(item, findings.DistinctBy(x => (x.Kind, x.Text)).ToList(), answered);
    }

    private sealed class Listener : IProgress<CommandOutput>
    {
        private readonly List<FixFinding> findings = [];
        public IReadOnlyList<FixFinding> Findings { get { lock (findings) return findings.ToArray(); } }
        public void Report(CommandOutput value) { if (FixReport.Parse(value.Text) is { } finding) lock (findings) findings.Add(finding); }
    }
}

/// <summary>What the page suggests after a scan: the fixes that are needed, what is only worth a look, what is fine, and what could not be checked.</summary>
public sealed record FixAdvice(IReadOnlyList<FixScanResult> Needed, IReadOnlyList<FixScanResult> WorthALook, IReadOnlyList<FixScanResult> Fine, IReadOnlyList<FixScanResult> Unknown)
{
    /// <summary>Sorts the results of a scan into advice. What the person chose to ignore is counted as fine.</summary>
    public static FixAdvice From(IEnumerable<FixScanResult> results, Func<FixItem, FixFinding, bool>? ignored = null)
    {
        var all = results.Select(x => ignored is null ? x : x with { Findings = x.Findings.Where(f => !ignored(x.Item, f)).ToList() }).ToList();
        var broken = all.Where(x => x.HasProblem).Select(x => x.Item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A diagnosis repairs nothing itself. When a fix it would send the person to has already found the trouble, the diagnosis only says it twice.
        bool SaidByAFix(FixScanResult x) => x.Item.IsDiagnosis && x.Item.Then.Any(broken.Contains);
        return new(
            all.Where(x => x.HasProblem && !SaidByAFix(x)).OrderBy(x => x.Item.Restart == FixRestart.Always).ThenBy(x => x.Item.Risk).ThenBy(x => x.Item.IsDiagnosis).ToList(),
            all.Where(x => !x.HasProblem && x.Maybes.Count > 0).ToList(),
            all.Where(x => x.Answered && !x.HasProblem && x.Maybes.Count == 0 || x.HasProblem && SaidByAFix(x)).ToList(),
            all.Where(x => !x.Answered).ToList());
    }
}

/// <summary>What the person told the scan not to mention again, kept on disk.</summary>
public sealed partial class FixIgnoreStore(string folder)
{
    private readonly object gate = new();
    private HashSet<string>? keys;
    private string FilePath => Path.Combine(folder, "ignored.json");

    [GeneratedRegex(@"\d+")]
    private static partial Regex Numbers();

    // A number in a sentence (a count, a percentage, days) changes from scan to scan; the thing that was ignored does not.
    private static string Key(string id, string text) => id + "|" + Numbers().Replace(text, "#");

    public bool Contains(FixItem item, FixFinding finding) { lock (gate) return Load().Contains(Key(item.Id, finding.Text)); }

    public int Count { get { lock (gate) return Load().Count; } }

    public void Add(FixItem item, IEnumerable<FixFinding> findings)
    {
        lock (gate) { foreach (var finding in findings) Load().Add(Key(item.Id, finding.Text)); Save(); }
    }

    public void Clear() { lock (gate) { Load().Clear(); Save(); } }

    private HashSet<string> Load()
    {
        if (keys is not null) return keys;
        try { return keys = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(FilePath)) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return keys = []; }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(keys));
            File.Move(FilePath + ".tmp", FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* It is still ignored until the app closes. */ }
    }
}
