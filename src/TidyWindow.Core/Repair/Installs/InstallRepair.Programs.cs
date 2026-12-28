namespace TidyWindow.Next.Core;

/// <summary>The program and library files Windows Installer put on the PC for one product (or every file, for a product with none of those): how many were looked at, and the ones that are certainly gone or certainly broken.</summary>
public sealed record ProductFiles(int Checked, IReadOnlyList<string> Missing)
{
    /// <summary>The files that are there but empty, cut short or blank inside.</summary>
    public IReadOnlyList<string> Damaged { get; init; } = [];
}

public static partial class InstallRepair
{
    /// <summary>How many threads a scan reads with: enough to be quick, few enough to leave a small PC usable.</summary>
    internal static readonly int Workers = Math.Clamp(Environment.ProcessorCount, 2, 6);

    /// <summary>
    /// Scans, and when something was found looks once more a moment later and keeps only what is there both times. A program that is being updated right now has its main file missing for a moment,
    /// and Windows may have a restart or an installer pending for as long: neither is a problem to report. A PC with nothing wrong is scanned once.
    /// </summary>
    public static RepairScan ScanSettled(IInstallSystem system, Action<IReadOnlyList<UninstallEntry>, IReadOnlyList<MsiProduct>>? listed = null, TimeSpan? settle = null)
    {
        var first = Scan(system, listed: listed);
        if (first.Findings.Count == 0) return first;
        Thread.Sleep(settle ?? TimeSpan.FromMilliseconds(250));
        var second = Scan(system);
        var seen = first.Findings.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return second with { Findings = [.. second.Findings.Where(x => seen.Contains(x.Id))] };
    }

    /// <summary>Scans after a repair and says what really was fixed (see <see cref="Checked"/>). One look is enough when it agrees with the repair; before contradicting it, a second one is taken.</summary>
    public static RepairOutcome Verify(IInstallSystem system, RepairOutcome outcome) =>
        ReferenceEquals(Checked(outcome, Scan(system)), outcome) ? outcome : Checked(outcome, ScanSettled(system));

    /// <summary>
    /// Holds a repair to its word: anything it reported as fixed that a scan made afterwards still finds is not fixed, whatever Windows Installer answered. What a restart finishes is not judged before it.
    /// </summary>
    public static RepairOutcome Checked(RepairOutcome outcome, RepairScan after)
    {
        var still = after.Findings.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = (outcome.Results ?? []).Select(x => x.Status == RepairStatus.Fixed && still.Contains(x.Id)
            ? x with { Status = RepairStatus.NotFixed, Summary = "The repair finished, but a new scan still finds this problem.", Steps = [.. x.Steps, x.Summary, "Scanned again afterwards: the problem is still there."] } : x).ToList();
        var back = results.Where((x, at) => x.Status != outcome.Results![at].Status).ToList();
        return back.Count == 0 ? outcome : outcome with { Fixed = outcome.Fixed - back.Count, Results = results, Problems = [.. outcome.Problems, .. back.Select(x => $"{x.Title}: {x.Summary}")] };
    }

    /// <summary>Runs checks that only read at the same time. The first thing that goes wrong is thrown as it was, not wrapped.</summary>
    internal static void Together(params Action[] checks)
    {
        try { Task.WaitAll([.. checks.Select(Task.Run)]); }
        catch (AggregateException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.Flatten().InnerExceptions[0]).Throw(); }
    }

    // ---- Installed programs that have lost files ----

    /// <summary>
    /// Whether the files a product has lost mean it is broken. A library is never optional. Programs do drop an extra tool of their own now and then, so a lone program file counts only when it is the main one
    /// (<paramref name="main"/>: what its shortcuts and its list entry point at) or at least half of the program went with it. A file that is there and broken was never left out on purpose.
    /// </summary>
    internal static bool LooksDamaged(ProductFiles files, Func<string, bool> main) =>
        files.Damaged.Count > 0 || (files.Missing.Count > 0 && (files.Missing.Count >= 5 || files.Missing.Count * 2 >= files.Checked || files.Missing.Any(x => Library(x) || main(x))));

    /// <summary>A library, or a script that is the program itself: Python cannot start without os.py. Tests are the part of a program people do remove to save space.</summary>
    private static bool Library(string file) =>
        file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".pyd", StringComparison.OrdinalIgnoreCase) || (IsScript(file) && !TestFolder().IsMatch(file));

    /// <summary>Whether a file is one a runtime runs, so a program that lost it is short of code and not of a document.</summary>
    internal static bool IsScript(string file) => ScriptFiles.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    [System.Text.RegularExpressions.GeneratedRegex(@"\\(?:tests?|[^\\]*_tests?)\\", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex TestFolder();

    /// <summary>Every product with a file gone or broken, before it is judged. Nothing is looked at while something is installing: its files come and go.</summary>
    private static List<(MsiProduct Product, ProductFiles Files)> LostFiles(IInstallSystem system, IReadOnlyList<MsiProduct> products, IReadOnlyList<UninstallEntry> entries, Action<(string, string, RuntimeNeed)> needs)
    {
        if (system.InstallerBusy()) return [];
        var mains = entries.Where(x => ProductCode(x) is not null && MainFile(system, x) is { } file && !UninstallerLike().IsMatch(Path.GetFileName(file)))
            .GroupBy(x => x.KeyName, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => MainFile(system, x.First())!, StringComparer.OrdinalIgnoreCase);
        // Windows Installer notes one file of each part it installs, so the main program is also asked what it cannot start without.
        ProductFiles Look(MsiProduct product)
        {
            var files = system.FilesOf(product);
            if (!mains.TryGetValue(product.Code, out var main) || system.FileGone(main)) return files;
            var loss = LostToStart(system, main);
            foreach (var need in loss.Needs) needs((product.Name, main, need));
            if (!loss.Any) return files;
            var all = new Loss(files.Missing, files.Damaged).With(loss);
            return new(files.Checked, all.Missing) { Damaged = all.Damaged };
        }
        return [.. products.AsParallel().AsOrdered().WithDegreeOfParallelism(Workers).Select(x => (Product: x, Files: Look(x))).Where(x => x.Files.Missing.Count + x.Files.Damaged.Count > 0)];
    }

    /// <summary>
    /// Adds the files dead shortcuts wait for that belong to a program Windows Installer still has. They need not be programs themselves (a script, a help file), but a shortcut is only a leftover when
    /// its program is gone, and this one's is installed and can put the file back.
    /// </summary>
    private static void AddOwned(IInstallSystem system, List<(MsiProduct Product, ProductFiles Files)> lost, IReadOnlyList<MsiProduct> products, HashSet<string> dead)
    {
        if (dead.Count == 0 || system.InstallerBusy()) return;
        foreach (var (file, code) in system.OwnersOf(dead))
        {
            var at = lost.FindIndex(x => string.Equals(x.Product.Code, code, StringComparison.OrdinalIgnoreCase));
            if (at < 0 && products.FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)) is { } product) { at = lost.Count; lost.Add((product, system.FilesOf(product))); }
            if (at < 0 || lost[at].Files.Missing.Contains(file, StringComparer.OrdinalIgnoreCase)) continue;
            lost[at] = (lost[at].Product, new(lost[at].Files.Checked + 1, [.. lost[at].Files.Missing, file]) { Damaged = lost[at].Files.Damaged });
        }
    }

    /// <summary>Windows Installer programs whose record is fine but whose files are not: deleted by hand, by a cleaner or by an antivirus. Windows lists them as installed and says nothing until they fail to start.</summary>
    private static IEnumerable<RepairFinding> DamagedProducts(IInstallSystem system, IReadOnlyList<(MsiProduct Product, ProductFiles Files)> lost, IReadOnlyList<UninstallEntry> entries, HashSet<string> deadTargets)
    {
        foreach (var (product, files) in lost)
        {
            var entry = entries.FirstOrDefault(x => string.Equals(x.KeyName, product.Code, StringComparison.OrdinalIgnoreCase));
            var icon = entry is null ? null : MainFile(system, entry);
            if (!LooksDamaged(files, x => deadTargets.Contains(x) || string.Equals(x, icon, StringComparison.OrdinalIgnoreCase))) continue;
            var name = string.IsNullOrWhiteSpace(product.Name) ? entry?.Name ?? product.Code : product.Name;
            var gone = files.Damaged.Count > 0
                ? $"{Tell(new(files.Missing, files.Damaged))}, so the program can fail to start or crash. {WhyDamaged}"
                : files.Missing.Count == files.Checked
                ? $"Windows still lists this program as installed, but all of its files are gone ({Names(files.Missing)})."
                : $"{files.Missing.Count} of the {files.Checked} program files its installer put on this PC {(files.Missing.Count == 1 ? "is" : "are")} missing ({Names(files.Missing)}), so it can fail to start or crash.";
            // Visual Studio's own packages refuse to be repaired one by one, so there is nothing to offer here but the way that works.
            var studio = (entry?.NamedFromVisualStudio ?? false) || system.RefusesWithoutVisualStudio(product);
            yield return new($"files:{product.Code}", RepairKind.DamagedProgram, name,
                studio ? $"{gone} Visual Studio installed it: open the Visual Studio Installer and choose Repair there."
                    : $"{gone} TidyWindow has Windows Installer put them back from the program's own installer, and checks afterwards that they are there. If you deleted the program on purpose, uninstall it instead.",
                files.Missing.Concat(files.Damaged).First(), studio ? RepairLevel.Info : RepairLevel.Review, [], Product: product, Alive: true, Entry: entry, Missing: files.Missing, Damaged: files.Damaged);
        }
    }

    /// <summary>The program file a list entry shows the icon of, which is the program's main one; null when the icon is a picture, or lives in Windows, a Store app or an installer cache.</summary>
    private static string? MainFile(IInstallSystem system, UninstallEntry entry)
    {
        if (IconCommand.Location(entry.DisplayIcon) is not { } icon) return null;
        var path = system.Expand(icon.Path.Trim().Trim('"'));
        return path.Length > 3 && path[1] == ':' && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && !Array.Exists(NotAProgram, x => path.Contains(x, StringComparison.OrdinalIgnoreCase)) ? path : null;
    }

    private static readonly string[] NotAProgram = [@"\Package Cache\", @"\Windows\", @"\WindowsApps\", @"\SystemApps\", @"\Temp\"];

    private static string Names(IReadOnlyList<string> files) =>
        string.Join(", ", files.Take(3).Select(Path.GetFileName)) + (files.Count > 3 ? $" and {files.Count - 3} more" : "");

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:unins|uninst|setup|install|update\.exe)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex UninstallerLike();
}
