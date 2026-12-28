namespace TidyWindow.Next.Core;

/// <summary>The program and library files Windows Installer put on the PC for one product (or every file, for a product with none of those): how many were looked at, and the ones that are certainly gone.</summary>
public sealed record ProductFiles(int Checked, IReadOnlyList<string> Missing);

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
    /// (<paramref name="main"/>: what its shortcuts and its list entry point at) or at least half of the program went with it.
    /// </summary>
    internal static bool LooksDamaged(ProductFiles files, Func<string, bool> main) =>
        files.Missing.Count > 0 && (files.Missing.Count >= 5 || files.Missing.Count * 2 >= files.Checked || files.Missing.Any(x => x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || main(x)));

    /// <summary>Every product with a file gone, before it is judged. Nothing is looked at while something is installing: its files come and go.</summary>
    private static List<(MsiProduct Product, ProductFiles Files)> LostFiles(IInstallSystem system, IReadOnlyList<MsiProduct> products) =>
        system.InstallerBusy() ? [] : [.. products.AsParallel().AsOrdered().WithDegreeOfParallelism(Workers).Select(x => (Product: x, Files: system.FilesOf(x))).Where(x => x.Files.Missing.Count > 0)];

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
            lost[at] = (lost[at].Product, new(lost[at].Files.Checked + 1, [.. lost[at].Files.Missing, file]));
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
            var gone = files.Missing.Count == files.Checked
                ? $"Windows still lists this program as installed, but all of its files are gone ({Names(files.Missing)})."
                : $"{files.Missing.Count} of the {files.Checked} program files its installer put on this PC {(files.Missing.Count == 1 ? "is" : "are")} missing ({Names(files.Missing)}), so it can fail to start or crash.";
            // Visual Studio's own packages refuse to be repaired one by one, so there is nothing to offer here but the way that works.
            var studio = (entry?.NamedFromVisualStudio ?? false) || system.RefusesWithoutVisualStudio(product);
            yield return new($"files:{product.Code}", RepairKind.DamagedProgram, name,
                studio ? $"{gone} Visual Studio installed it: open the Visual Studio Installer and choose Repair there."
                    : $"{gone} TidyWindow has Windows Installer put them back from the program's own installer, and checks afterwards that they are there. If you deleted the program on purpose, uninstall it instead.",
                files.Missing[0], studio ? RepairLevel.Info : RepairLevel.Review, [], Product: product, Alive: true, Entry: entry, Missing: files.Missing);
        }
    }

    /// <summary>Programs with their own installer (Inno Setup, NSIS and others) whose uninstaller works but whose main program file is gone.</summary>
    private static IEnumerable<RepairFinding> DamagedEntries(IInstallSystem system, IReadOnlyList<UninstallEntry> entries)
    {
        if (system.InstallerBusy()) yield break;
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || entry.IsUpdate || entry.SystemComponent || ProductCode(entry) is not null || VisualStudioEntries.InstallPath(entry) is not null) continue;
            if (MainFile(system, entry) is not { } file || !system.FileGone(file)) continue;
            // An icon that is only the uninstaller's says nothing about the program, and an entry without a working uninstaller is reported as that.
            if (UninstallerLike().IsMatch(Path.GetFileName(file)) || !HasUninstaller(system, entry)) continue;
            // A program that updates itself keeps each version in its own folder and may leave the entry naming the last one.
            var folder = system.Expand(entry.InstallLocation.Trim().Trim('"')).TrimEnd('\\');
            if (!ShortcutPlaces.Under(file, folder)) folder = Path.GetDirectoryName(file) ?? "";
            if (Path.GetDirectoryName(folder) is { } parent && !system.FolderExists(folder) && IsSpecificFolder(parent)) folder = parent;
            if (system.ContainsFile(folder, Path.GetFileName(file))) continue;
            yield return new($"files:{entry.Key}", RepairKind.DamagedProgram, entry.Name,
                $"Its main program file, {Path.GetFileName(file)}, is gone while the rest of the program is still installed, so it cannot start. An antivirus or a cleaner may have removed it. TidyWindow has WinGet install the same version over it, when downloading is allowed, and checks afterwards that the file is back.",
                file, RepairLevel.Review, [], Alive: true, Entry: entry, Missing: [file]);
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
