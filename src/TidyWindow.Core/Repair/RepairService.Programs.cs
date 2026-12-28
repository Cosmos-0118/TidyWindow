namespace TidyWindow.Next.Core;

public sealed partial class RepairService
{
    // ---- A program repaired in place, from its own installer: nothing is removed ----

    /// <summary>Repairs a product from the saved copy of its installer, and from the program's own original installer when that copy is gone, damaged or not enough.</summary>
    private RepairResult RepairInPlace(RepairFinding finding, MsiProduct product, Run run, Steps steps)
    {
        // The saved copy is the cache a repair runs from. One that is gone or damaged cannot be repaired from, but the program's own installer puts it back.
        var package = product.LocalPackage!;
        var gone = !system.FileExists(package);
        if (gone || system.SavedCopyDamaged(product))
        {
            steps.Add(gone ? "Windows Installer's saved copy of this program's installer is gone." : "Windows Installer's saved copy of this program's installer is damaged (empty, cut short or not its installer).");
            RestorePatchesOf(product, run, steps);
            return Recover(finding, product, run, steps)
                ?? Failed(finding, "Windows Installer's saved copy is " + (gone ? "gone" : "damaged") + ", and TidyWindow could not find the program's own installer to put it back. Use “Locate installer folder…” to point at it, or allow downloading it from WinGet, then try again.", steps);
        }
        RestorePatchesOf(product, run, steps);
        RunResult result;
        if (product.Context == "User") { run.Doing(InPlace); result = ops!.Reinstall(package, product, run.Token); }
        else
        {
            if (elevated is null) return Failed(finding, "Repairing a Windows-wide program needs the administrator helper, which is not available.", steps);
            Elevate(run);
            run.Doing(InPlace);
            result = elevated.Reinstall(package, product, run.Token);
        }
        steps.Add($"Repaired it with Windows Installer; it returned {result.ExitCode}. {result.Output}".TrimEnd());
        if (run.Token.IsCancellationRequested) { ClearStaleLock(run, steps); return Failed(finding, "The repair was stopped before Windows Installer finished.", steps); }
        if (result.ExitCode is 0 or 3010 or 1641)
            return Done(finding, "Windows Installer checked the program and put back what was missing or changed.", steps, restart: result.ExitCode != 0);
        var said = WhyItFailed(result.Output);
        if (said is not null) steps.Add($"Windows Installer said: {said}");
        // The saved copy was not enough: Windows Installer wanted files from the program's original installer. Look for that, the way a broken record is repaired.
        // 1612, 1635, 1636, 1706 and 1714 are Windows Installer asking for a file of the original installer or an update, whether or not its log could be read.
        var needsOriginal = (said is not null && NeedsOriginal().IsMatch(said)) || result.ExitCode is 1612 or 1635 or 1636 or 1706 or 1714;
        if (needsOriginal)
        {
            if (Recover(finding, product, run, steps) is { } restored) return restored;
            if (steps.Any(x => x.StartsWith("Found the program's own installer file at ", StringComparison.Ordinal)))
                return Failed(finding, steps[^1].TrimEnd('.') + ".", steps);
        }
        var hint = needsOriginal ? " Use “Locate installer folder…” to point at the program's original installer, or allow downloading it from WinGet, then try again." : "";
        return Failed(finding, $"Windows Installer could not repair it ({(said is null ? Describe(result.ExitCode) : said.TrimEnd('.'))}).{hint}", steps);
    }

    private const string InPlace = "Repairing the program with Windows Installer, from its saved installer file…";

    /// <summary>
    /// An installed program that has lost files: its own installer puts them back, and each file is then looked for on disk. An installer that says it succeeded without the files being there has not fixed anything.
    /// </summary>
    private RepairResult RestoreFiles(RepairFinding finding, Run run, Steps steps)
    {
        if (finding.Store is { } app) return RestoreStoreApp(finding, app, run, steps);
        var missing = finding.Lost;
        // A library may also come back in Windows itself, where the program finds it just as well.
        bool Lost(string file) => system.UninstallerDamaged(file) || system.Altered(file) || (system.FileGone(file) && !(finding.Product is null && finding.Pip is null && system.LibraryElsewhere(file, Path.GetFileName(file))));
        var before = missing.Count(Lost);
        if (before == 0) return Done(finding, "The files are back already.", steps);
        steps.Add($"{Count(before, "program file is", "program files are")} missing or damaged: {string.Join(", ", missing.Take(4).Select(Path.GetFileName))}{(missing.Count > 4 ? "…" : "")}.");
        var result = finding.Product is { } product
            ? ops is null || string.IsNullOrWhiteSpace(product.LocalPackage) ? Failed(finding, "Windows Installer has no saved copy of this program's installer, so it cannot be repaired from here.", steps) : RepairInPlace(finding, product, run, steps)
            : finding.Pip is { } pip ? RestorePip(finding, pip, run, steps) : ReinstallOver(finding, run, steps);
        if (result.Status == RepairStatus.NotFixed) return result;

        run.Doing("Checking that the files are back…");
        var still = missing.Where(Lost).ToList();
        if (still.Count == 0)
        {
            steps.Add($"Checked afterwards: {(before == 1 ? "the file is" : $"all {before} files are")} back and whole.");
            return result with { Summary = $"{(before == 1 ? $"{Path.GetFileName(missing[0])} was" : $"{before} files were")} put back from the program's own {(finding.Pip is null ? "installer" : "copy")}." };
        }
        // A file in use is replaced when Windows restarts; only then can it be judged.
        if (result.Status == RepairStatus.FixedAfterRestart) return result;
        steps.Add($"Checked afterwards: still missing or damaged: {string.Join(", ", still.Take(4))}{(still.Count > 4 ? $" and {still.Count - 4} more" : "")}.");
        return Failed(finding, $"The installer finished, but {Count(still.Count, "file is", "files are")} still missing or damaged. Uninstall the program and install it again.", steps);
    }

    /// <summary>
    /// The damaged programs in the order they are best repaired, everything else staying where it is. A program made of several packages (Python is six) has some that look for the executable another one owns,
    /// and Windows Installer's own service crashes on a package whose search for it never ends; so what lost mostly executables goes first.
    /// </summary>
    internal static IReadOnlyList<RepairFinding> ExecutablesFirst(IReadOnlyList<RepairFinding> findings)
    {
        static bool Damaged(RepairFinding x) => x.Kind == RepairKind.DamagedProgram;
        static double Share(RepairFinding x) => x.Pip is not null ? -1 : x.Lost is { Count: > 0 } missing ? (double)missing.Count(y => y.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) / missing.Count : 0;
        var ordered = new Queue<RepairFinding>(findings.Where(Damaged).OrderByDescending(Share));
        return [.. findings.Select(x => Damaged(x) ? ordered.Dequeue() : x)];
    }

    /// <summary>A part that could not be repaired gets a second go when another part was repaired after it: what it was missing may be back now.</summary>
    private void RepairPartsAgain(IReadOnlyList<RepairFinding> findings, Run run)
    {
        for (var i = 0; i < run.Results.Count && run.Stopped is null && !run.Token.IsCancellationRequested; i++)
        {
            if (findings[i].Kind != RepairKind.DamagedProgram || run.Results[i].Status != RepairStatus.NotFixed) continue;
            if (!Enumerable.Range(i + 1, run.Results.Count - i - 1).Any(x => findings[x].Kind == RepairKind.DamagedProgram && run.Results[x].Status != RepairStatus.NotFixed)) continue;
            run.Total++;
            var again = FixOne(findings[i], run);
            run.Results[i] = again with { Steps = [.. run.Results[i].Steps, "Tried once more, now that other programs' files are back.", .. again.Steps] };
        }
    }

    /// <summary>Which of these shortcuts and folders are still leftovers. Once one of the program's own shortcuts works again, its web links and folders stay with it.</summary>
    private IReadOnlyList<string> StillStale(IReadOnlyList<string> paths)
    {
        var now = system.Shortcuts().Where(x => paths.Contains(x.Path, StringComparer.OrdinalIgnoreCase)).ToList();
        var back = now.Where(x => !InstallRepair.Companion(x) && !x.Unparsed && InstallRepair.JudgeShortcut(system, x) is null).ToList();
        if (back.Count == 0) return paths;
        return [.. now.Where(x => InstallRepair.JudgeShortcut(system, x) is not null).Select(x => x.Path)];
    }

    /// <summary>
    /// Has WinGet run a package's installer over the program that is there: the same kind of copy, in the same place. One installed for everyone needs administrator rights, which the helper has: without them
    /// WinGet refuses an unpacked program outright, and an installer brings up a second permission prompt.
    /// </summary>
    private RunResult InstallOver(UninstallEntry entry, WingetMatch match, Run run)
    {
        var everyone = InstallRepair.IsMachine(entry.Key);
        return Install(match with { Portable = entry.Portable, Machine = everyone }, everyone, run);
    }

    private RunResult Install(WingetMatch match, bool everyone, Run run)
    {
        if (everyone && elevated is not null)
        {
            Elevate(run);
            // 87 is the helper declining to run WinGet at all: an administrator's own account may not have it.
            if (elevated.InstallPackage(match, run.Token) is { ExitCode: not 87 } done) return done;
        }
        return fetcher!.Reinstall(match, run.Token);
    }

    internal const string DirectX = "Microsoft.DirectX";

    /// <summary>A runtime that programs share and that is not on the PC: the newest build of that very version, from Microsoft, by WinGet.</summary>
    private RepairResult AddRuntime(RepairFinding finding, RuntimeNeed need, Run run, Steps steps)
    {
        if (!run.Options.Download || fetcher is null)
            return Failed(finding, $"{need.Name} has to be downloaded. Allow downloading, or get it from Microsoft's website yourself.", steps);
        run.Doing($"Installing {need.Name}. This can take a minute…");
        RunResult result;
        // WinGet's DirectX package only serves Store apps. Microsoft's own setup is what other programs need.
        if (need.Package == DirectX)
        {
            if (elevated is null) return Failed(finding, "Installing it needs the administrator helper, which is not available.", steps);
            Elevate(run);
            result = elevated.InstallDirectX(run.Token);
            steps.Add($"Ran Microsoft's own DirectX setup; it returned {result.ExitCode}. {result.Output}".TrimEnd());
        }
        else
        {
            result = Install(new(need.Package, need.Name, "", Architecture: need.Bits64 ? "x64" : "x86"), everyone: true, run);
            steps.Add($"Had WinGet install {need.Package}; it returned {result.ExitCode}.");
        }
        run.Token.ThrowIfCancellationRequested();
        var there = need.Package.StartsWith("Microsoft.DotNet.", StringComparison.Ordinal)
            ? need.Wanted.Split(' ') is [var name, var asked] && Version.TryParse(asked, out var version) && system.DotNetRuntimes(need.Bits64).Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) && x.Version.Major == version.Major)
            : system.LibraryInWindows(need.Wanted, need.Bits64);
        if (there) return Done(finding, $"{need.Name} is installed, so the programs that wait for it can start.", steps, restart: result.ExitCode is 3010 or 1641);
        steps.Add($"Looked for {need.Wanted} afterwards; it is still not there.");
        return Failed(finding, $"{need.Name} could not be installed. Get it from Microsoft's website and install it yourself.", steps);
    }

    /// <summary>
    /// A Store-style app: marked as damaged by the helper, then installed again by this account. Windows would otherwise answer that it is installed already, and say so with success. The package is looked up first, so an
    /// app that cannot be had again is not marked, and one whose installation fails is unmarked: a marked app does not open at all.
    /// </summary>
    private RepairResult RestoreStoreApp(RepairFinding finding, BrokenStoreApp app, Run run, Steps steps)
    {
        const string Self = "Uninstall the app and install it again from the Microsoft Store or its website.";
        if (elevated is null) return Failed(finding, "Repairing an app like this needs the administrator helper, which is not available.", steps);
        if (!run.Options.Download || fetcher is null) return Failed(finding, $"The app has to be downloaded again. Allow downloading, then try again. {Self}", steps);
        run.Doing("Asking WinGet where this app comes from…");
        if (fetcher.MatchStoreApp(app.Title, run.Token) is not { } match) return Failed(finding, $"WinGet does not know where this app comes from. {Self}", steps);
        steps.Add($"WinGet knows it as {match.Id}{(match.Source == "msstore" ? " in the Microsoft Store" : "")}.");
        Elevate(run);
        run.Doing("Telling Windows that the app is damaged…");
        var marked = elevated.MarkStoreApp(app.FullName, true, run.Token);
        if (marked.ExitCode != 0) { steps.Add($"Windows would not have the app marked as damaged. {marked.Output}".TrimEnd()); return Failed(finding, $"Windows would not let the app be repaired. {Self}", steps); }
        steps.Add("Told Windows that the app is damaged, so that it replaces its files.");
        run.Doing($"Installing {match.Name} again with WinGet. This can take a couple of minutes…");
        var result = fetcher.Reinstall(match, run.Token);
        steps.Add($"Had WinGet install it again; it returned {result.ExitCode}.");
        // An update may have come along with it, in a folder of its own, so the app is looked for by its family.
        var still = system.BrokenStoreApps().FirstOrDefault(x => string.Equals(x.Family, app.Family, StringComparison.OrdinalIgnoreCase));
        if (result.ExitCode is 0 or 3010 or 1641 && still is null)
        {
            steps.Add("Checked afterwards: every program file the package lists is there and whole.");
            return Done(finding, "The app's files were put back. Your data in it was kept.", steps, restart: result.ExitCode != 0);
        }
        elevated.MarkStoreApp(app.FullName, false, CancellationToken.None);
        run.Token.ThrowIfCancellationRequested();
        return Failed(finding, $"WinGet could not put the app's files back. {Self}", steps);
    }

    /// <summary>pip is made again from the copy its Python carries.</summary>
    private RepairResult RestorePip(RepairFinding finding, PythonPip pip, Run run, Steps steps)
    {
        if (ops is null) return Failed(finding, "pip cannot be put back from here.", steps);
        run.Doing("Putting pip back from the copy this Python carries…");
        var result = new RunResult(87, "");
        if (pip.Machine && elevated is not null) { Elevate(run); result = elevated.RestorePip(pip.Folder, run.Token); }
        // A Python in a folder everyone can write to needs no administrator rights, and is never started with them.
        if (result.ExitCode == 87) result = ops.RestorePip(pip.Folder, run.Token);
        steps.Add($"Had Python install pip from its own copy; it returned {result.ExitCode}. {(result.ExitCode == 0 ? "" : result.Output)}".TrimEnd());
        run.Token.ThrowIfCancellationRequested();
        return result.ExitCode == 0 ? Done(finding, "pip was put back.", steps) : Failed(finding, $"Python could not put pip back ({(result.Output.Length > 0 ? result.Output.TrimEnd('.') : $"it returned {result.ExitCode}")}).", steps);
    }

    /// <summary>A program with its own installer: WinGet runs the same version's installer over it. Its record and files are otherwise left as they are, whatever happens.</summary>
    private RepairResult ReinstallOver(RepairFinding finding, Run run, Steps steps)
    {
        var entry = finding.Entry!;
        if (!run.Options.Download || fetcher is null)
            return Failed(finding, "Only the program's original installer can put the file back. Allow downloading it from WinGet, or install the program again yourself.", steps);
        run.Doing("Asking WinGet for this program's original installer…");
        // A portable package's entry names the package itself, so nothing has to be matched by name.
        var match = entry.WingetId.Length > 0 && PackageOutputParser.IsSafeId(entry.WingetId) && PackageOutputParser.IsSafeId(entry.Version) ? new(entry.WingetId, entry.Name, entry.Version) : fetcher.Match(entry.Name, entry.Version, run.Token);
        if (match is null)
            return Failed(finding, $"WinGet does not list {entry.Name} {entry.Version}, so there is no original installer to get. Install the program again from its own website.", steps);
        steps.Add($"WinGet knows it as {match.Id} {match.Version}.");
        run.Doing($"Reinstalling {match.Id} {match.Version} over the program with WinGet. This can take a couple of minutes…");
        var result = InstallOver(entry, match, run);
        steps.Add($"Ran the original installer over the program with WinGet; it returned {result.ExitCode}.");
        run.Token.ThrowIfCancellationRequested();
        return result.ExitCode is 0 or 3010 or 1641
            ? Done(finding, "The original installer was run over the program.", steps, restart: result.ExitCode != 0)
            : Failed(finding, "WinGet could not install the program over itself. Install it again from its own website.", steps);
    }
}
