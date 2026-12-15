namespace TidyWindow.Next.Core;

/// <summary>Where profiles reach what is not Tune, Quiet, Debloat or PATH: the package managers, Scoop's buckets, the terminal kit and the install queue.</summary>
public interface IProfileHost
{
    /// <summary>Apps the package managers installed (WinGet, Chocolatey, Scoop), not programs Windows merely lists. A manager that is not installed or not ready gives nothing; it never throws.</summary>
    Task<IReadOnlyList<ProfilePackage>> InstalledPackagesAsync(CancellationToken cancellationToken = default);
    bool IsManagerReady(ManagerKind kind);
    /// <summary>The Scoop buckets on this PC and the ones that may be added, or null when Scoop is not ready.</summary>
    ProfileBuckets? Buckets();
    Task<BucketAddResult> AddBucketAsync(string name, CancellationToken cancellationToken = default);
    /// <summary>Adds installs to the same queue the Install page uses.</summary>
    void QueueInstalls(IReadOnlyList<ProfilePackage> packages);
    bool TerminalConfigured();
}

/// <param name="Available">Only the buckets that TidyWindow itself offers to add; nothing else is ever added.</param>
public sealed record ProfileBuckets(IReadOnlyList<string> Added, IReadOnlyList<string> Available, bool GitMissing);

/// <summary>What this PC holds that a profile could carry, read once so the export dialog can show live counts and then build the file from the same reading.</summary>
public sealed record ProfileInventory(IReadOnlyList<string> Tune, IReadOnlyList<string> Quiet, IReadOnlyList<string> Debloat, IReadOnlyList<ProfilePackage> Packages,
    IReadOnlyList<string> ScoopBuckets, IReadOnlyList<string> UserPaths, bool TerminalConfigured)
{
    public int Count(ProfileSection section) => section switch
    {
        ProfileSection.Tune => Tune.Count,
        ProfileSection.Quiet => Quiet.Count,
        ProfileSection.Debloat => Debloat.Count,
        ProfileSection.Packages => Packages.Count,
        ProfileSection.ScoopBuckets => ScoopBuckets.Count,
        ProfileSection.Paths => UserPaths.Count,
        _ => TerminalConfigured ? 1 : 0
    };
}

public enum PlanStatus { Apply, AlreadySet, Unavailable, Manual }

/// <summary>One line of an import preview. <see cref="Reason"/> says why it is skipped, or what happens.</summary>
public sealed record PlanItem(ProfileSection Section, string Id, string Name, PlanStatus Status, string? Reason = null);

public sealed record SectionPlan(ProfileSection Section, IReadOnlyList<PlanItem> Items)
{
    public int ToApply => Items.Count(x => x.Status == PlanStatus.Apply);
    public int AlreadySet => Items.Count(x => x.Status == PlanStatus.AlreadySet);
    public int Skipped => Items.Count(x => x.Status == PlanStatus.Unavailable);
    /// <summary>"3 to apply · 2 already set · 1 unavailable"; empty parts are left out.</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (ToApply > 0) parts.Add($"{ToApply} to apply");
            if (AlreadySet > 0) parts.Add($"{AlreadySet} already set");
            if (Skipped > 0) parts.Add($"{Skipped} unavailable");
            if (Items.Any(x => x.Status == PlanStatus.Manual)) parts.Add("set up by hand");
            return parts.Count == 0 ? "nothing" : string.Join(" · ", parts);
        }
    }
}

/// <summary>What importing a profile would do on this PC, worked out before anything is changed.</summary>
public sealed record ProfilePlan(TidyProfile Profile, IReadOnlyList<SectionPlan> Sections, IReadOnlyList<string> Warnings)
{
    public int ToApply => Sections.Sum(x => x.ToApply);
    public int AlreadySet => Sections.Sum(x => x.AlreadySet);
    public int Skipped => Sections.Sum(x => x.Skipped);
}

public sealed record ApplyLine(ProfileSection Section, string Name, bool Ok, string Message);

/// <summary>Live step progress while applying a profile's chosen sections.</summary>
public sealed record ProfileApplyProgress(int Index, int Total, ProfileSection Section, string Name, bool Finished, bool Ok = true, string? Message = null);

public sealed record ProfileApplyResult(IReadOnlyList<ApplyLine> Lines, bool Declined)
{
    public int Applied => Lines.Count(x => x.Ok);
    public int Failed => Lines.Count(x => !x.Ok);
    public IReadOnlySet<ProfileSection> Touched => Lines.Where(x => x.Ok).Select(x => x.Section).ToHashSet();
}
/// <summary>
/// Makes a profile from this PC and applies one to it. A profile only ever names things from TidyWindow's own catalogs; every change goes through the same managers the
/// pages use, so the permission prompt, the protected copies and Undo are exactly what they are there. Applying works from a fresh look at the PC, so running a profile
/// twice does nothing the second time.
/// </summary>
public sealed class TidyProfileService(
    ITuneSystem tuneSystem, IReadOnlyList<TuneItem> tuneCatalog, TuneManager tune,
    IBackgroundSystem quietSystem, IReadOnlyList<BackgroundItem> quietCatalog, BackgroundManager quiet,
    IDebloatSystem debloatSystem, IReadOnlyList<DebloatItem> debloatCatalog, DebloatManager debloat,
    PathDoctor paths, IProfileHost host, IWindowsBuildReader windows, string appVersion, string userProfile, Func<string, string?>? variable = null, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);
    private readonly Func<string, string?> env = variable ?? (name => name.Equals("USERPROFILE", StringComparison.OrdinalIgnoreCase) ? userProfile : Environment.GetEnvironmentVariable(name));

    // ---------------------------------------------------------------- Export

    /// <summary>Reads what a profile made now would hold. What TidyWindow recorded for Tune, Quiet and Debloat is what was asked for, so that is what is exported.</summary>
    public async Task<ProfileInventory> ReadInventoryAsync(CancellationToken cancellationToken = default)
    {
        var recorded = await Task.Run(() => (
            Tune: Known(tune.History.All().Select(x => x.Id), tuneCatalog.Select(x => x.Id)),
            Quiet: Known(quiet.History.All().Select(x => x.Id), quietCatalog.Select(x => x.Id)),
            Debloat: Known(debloat.History.All().Where(x => string.IsNullOrEmpty(x.Note)).Select(x => x.Id), debloatCatalog.Where(x => !x.Dynamic).Select(x => x.Id)),
            Paths: UserPathFolders()), cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ProfilePackage> packages;
        try { packages = [.. (await host.InstalledPackagesAsync(cancellationToken).ConfigureAwait(false)).DistinctBy(x => x.Key)]; }
        catch (Exception ex) when (ex is not OperationCanceledException) { packages = []; }
        var buckets = host.Buckets()?.Added.Where(x => !x.Equals("main", StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        return new(recorded.Tune, recorded.Quiet, recorded.Debloat, packages, buckets, recorded.Paths, host.TerminalConfigured());
    }

    /// <summary>The profile for the chosen sections. A section that is not chosen is left out of the file altogether, not written empty.</summary>
    public TidyProfile Build(ProfileInventory inventory, IReadOnlySet<ProfileSection> sections, string? name, string? description)
    {
        var build = windows.Read();
        return new TidyProfile
        {
            Name = Clean(name, 120),
            Description = Clean(description, 500),
            ExportedAt = now(),
            AppVersion = appVersion,
            Source = new(build.Known ? build.Text : null, build.Build, build.Revision),
            Tune = sections.Contains(ProfileSection.Tune) ? inventory.Tune : null,
            Quiet = sections.Contains(ProfileSection.Quiet) ? inventory.Quiet : null,
            Debloat = sections.Contains(ProfileSection.Debloat) ? inventory.Debloat : null,
            Packages = sections.Contains(ProfileSection.Packages) ? inventory.Packages : null,
            ScoopBuckets = sections.Contains(ProfileSection.ScoopBuckets) ? inventory.ScoopBuckets : null,
            UserPaths = sections.Contains(ProfileSection.Paths) ? inventory.UserPaths : null,
            TerminalConfigured = sections.Contains(ProfileSection.Terminal) ? inventory.TerminalConfigured : null
        };
    }

    private static string? Clean(string? text, int max) => text?.Trim() is { Length: > 0 } t ? t.Length > max ? t[..max] : t : null;

    private static List<string> Known(IEnumerable<string> recorded, IEnumerable<string> catalog)
    {
        var ids = catalog.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. recorded.Where(ids.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    private List<string> UserPathFolders()
    {
        var found = new List<string>();
        try
        {
            foreach (var entry in paths.Load().User)
            {
                if (!entry.Exists || entry.Duplicate || entry.StoreApps) continue;
                // An entry already written with a variable stays portable as it is; the rest is judged by the folder it points to.
                var portable = entry.Raw.Trim().Trim('"').StartsWith("%USERPROFILE%", StringComparison.OrdinalIgnoreCase) ? entry.Raw.Trim().Trim('"') : ProfilePaths.Portable(entry.Folder, userProfile);
                if (!portable.Contains(';') && !entry.Folder.Contains('%') && !entry.Folder.StartsWith(@"\\", StringComparison.Ordinal)) found.Add(portable);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return [.. found.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    // ---------------------------------------------------------------- Import: preview

    /// <summary>Compares the profile with this PC and says, for every entry, whether applying it would change something. Nothing is changed.</summary>
    public async Task<ProfilePlan> PlanAsync(TidyProfile profile, CancellationToken cancellationToken = default)
    {
        var sections = new List<SectionPlan>();
        var warnings = new List<string>();
        if (profile.Tune is { } t) sections.Add(new(ProfileSection.Tune, await Task.Run(() => PlanTune(t, cancellationToken), cancellationToken).ConfigureAwait(false)));
        if (profile.Quiet is { } q) sections.Add(new(ProfileSection.Quiet, await Task.Run(() => PlanQuiet(q, cancellationToken), cancellationToken).ConfigureAwait(false)));
        if (profile.Debloat is { } d) sections.Add(new(ProfileSection.Debloat, await Task.Run(() => PlanDebloat(d, cancellationToken), cancellationToken).ConfigureAwait(false)));
        if (profile.Packages is { } p) sections.Add(new(ProfileSection.Packages, await PlanPackagesAsync(p, cancellationToken).ConfigureAwait(false)));
        if (profile.ScoopBuckets is { } b) sections.Add(new(ProfileSection.ScoopBuckets, await Task.Run(() => PlanBuckets(b), cancellationToken).ConfigureAwait(false)));
        if (profile.UserPaths is { } u) sections.Add(new(ProfileSection.Paths, await Task.Run(() => PlanPaths(u), cancellationToken).ConfigureAwait(false)));
        if (profile.TerminalConfigured is true) sections.Add(new(ProfileSection.Terminal, [PlanTerminal()]));
        return new(profile, sections, warnings);
    }

    private List<PlanItem> PlanTune(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var items = new List<PlanItem>();
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = tuneCatalog.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (item is null) { items.Add(new(ProfileSection.Tune, id, id, PlanStatus.Unavailable, "Not a setting this version of TidyWindow knows")); continue; }
            var entry = TuneScan.Find(tuneSystem, tuneCatalog, id);
            items.Add(entry is null ? new(ProfileSection.Tune, id, item.Name, PlanStatus.Unavailable, "Not available on this version of Windows")
                : entry.Applied ? new(ProfileSection.Tune, id, item.Name, PlanStatus.AlreadySet)
                : entry.CanChange ? new(ProfileSection.Tune, id, item.Name, PlanStatus.Apply, item.Risk == TuneRisk.Careful ? "Has a trade-off" : null)
                : new(ProfileSection.Tune, id, item.Name, PlanStatus.Unavailable, entry.Lock ?? "Cannot be changed on this PC"));
        }
        return items;
    }

    private List<PlanItem> PlanQuiet(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var items = new List<PlanItem>();
        var entries = BackgroundScan.Run(quietSystem, quietCatalog).Entries.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = quietCatalog.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (item is null) { items.Add(new(ProfileSection.Quiet, id, id, PlanStatus.Unavailable, "Not an item this version of TidyWindow knows")); continue; }
            items.Add(!entries.TryGetValue(id, out var entry) ? new(ProfileSection.Quiet, id, item.Name, PlanStatus.Unavailable, "Not on this PC")
                : !entry.On ? new(ProfileSection.Quiet, id, item.Name, PlanStatus.AlreadySet)
                : entry.CanChange ? new(ProfileSection.Quiet, id, item.Name, PlanStatus.Apply, item.Risk == BackgroundRisk.Careful ? "Has a trade-off" : null)
                : new(ProfileSection.Quiet, id, item.Name, PlanStatus.Unavailable, entry.Lock ?? "Cannot be turned off on this PC"));
        }
        return items;
    }

    private List<PlanItem> PlanDebloat(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var items = new List<PlanItem>();
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = debloatCatalog.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase) && !x.Dynamic);
            if (item is null) { items.Add(new(ProfileSection.Debloat, id, id, PlanStatus.Unavailable, "Not an app this version of TidyWindow knows")); continue; }
            var entry = DebloatScan.Find(debloatSystem, debloatCatalog, id);
            items.Add(entry is null ? new(ProfileSection.Debloat, id, item.Name, PlanStatus.AlreadySet, "Not installed")
                : entry.CanRemove ? new(ProfileSection.Debloat, id, item.Name, PlanStatus.Apply, item.Risk == DebloatRisk.Careful ? "Has a trade-off" : "Needs administrator permission")
                : new(ProfileSection.Debloat, id, item.Name, PlanStatus.Unavailable, entry.Lock ?? "Cannot be removed on this PC"));
        }
        return items;
    }

    private async Task<List<PlanItem>> PlanPackagesAsync(IReadOnlyList<ProfilePackage> wanted, CancellationToken cancellationToken)
    {
        HashSet<string>? installed = null;
        if (wanted.Count > 0)
        {
            try { installed = (await host.InstalledPackagesAsync(cancellationToken).ConfigureAwait(false)).Select(x => x.Key).ToHashSet(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { installed = null; }
        }
        var items = new List<PlanItem>();
        foreach (var package in wanted)
        {
            var name = package.Name ?? package.Id;
            var manager = ManagerDefinition.All.Single(x => x.Kind == package.Manager).Name;
            items.Add(!host.IsManagerReady(package.Manager) ? new(ProfileSection.Packages, package.Key, name, PlanStatus.Unavailable, $"{manager} is not ready on this PC")
                : installed is not null && installed.Contains(package.Key) ? new(ProfileSection.Packages, package.Key, name, PlanStatus.AlreadySet)
                : new(ProfileSection.Packages, package.Key, name, PlanStatus.Apply, $"Installs with {manager}"));
        }
        return items;
    }

    private List<PlanItem> PlanBuckets(IReadOnlyList<string> names)
    {
        var overview = host.Buckets();
        var items = new List<PlanItem>();
        foreach (var name in names)
        {
            items.Add(overview is null ? new(ProfileSection.ScoopBuckets, name, name, PlanStatus.Unavailable, "Scoop is not ready on this PC")
                : overview.Added.Contains(name, StringComparer.OrdinalIgnoreCase) || name.Equals("main", StringComparison.OrdinalIgnoreCase) ? new(ProfileSection.ScoopBuckets, name, name, PlanStatus.AlreadySet)
                : !overview.Available.Contains(name, StringComparer.OrdinalIgnoreCase) ? new(ProfileSection.ScoopBuckets, name, name, PlanStatus.Unavailable, "Not one of the buckets TidyWindow offers")
                : overview.GitMissing ? new(ProfileSection.ScoopBuckets, name, name, PlanStatus.Unavailable, "Git is needed to add buckets")
                : new(ProfileSection.ScoopBuckets, name, name, PlanStatus.Apply));
        }
        return items;
    }

    private List<PlanItem> PlanPaths(IReadOnlyList<string> entries)
    {
        var snapshot = paths.Load();
        var known = snapshot.Search.Select(x => PathAnalyzer.Key(x.Folder)).ToHashSet();
        var items = new List<PlanItem>();
        foreach (var entry in entries)
        {
            var folder = ProfilePaths.Expand(entry, env);
            if (folder is null) { items.Add(new(ProfileSection.Paths, entry, entry, PlanStatus.Unavailable, "Not a local folder TidyWindow can add")); continue; }
            items.Add(known.Contains(PathAnalyzer.Key(folder)) ? new(ProfileSection.Paths, entry, folder, PlanStatus.AlreadySet)
                : !Directory.Exists(folder) ? new(ProfileSection.Paths, entry, folder, PlanStatus.Unavailable, "That folder does not exist on this PC")
                : new(ProfileSection.Paths, entry, folder, PlanStatus.Apply));
        }
        return items;
    }

    private PlanItem PlanTerminal() => host.TerminalConfigured()
        ? new(ProfileSection.Terminal, "terminal", "Terminal kit", PlanStatus.AlreadySet)
        : new(ProfileSection.Terminal, "terminal", "Terminal kit", PlanStatus.Manual, "Set it up from the Terminal tab; it installs apps and replaces your terminal files, so it is never done for you");

    // ---------------------------------------------------------------- Import: apply

    /// <summary>
    /// Applies the chosen sections. Each entry is looked at again first, so one that was set in the meantime is skipped. A declined permission prompt ends the run with what was
    /// done so far; an entry that fails is reported and the rest carry on.
    /// </summary>
    public async Task<ProfileApplyResult> ApplyAsync(ProfilePlan plan, IReadOnlySet<ProfileSection> chosen, CancellationToken cancellationToken = default, IProgress<ProfileApplyProgress>? progress = null)
    {
        var lines = new List<ApplyLine>();
        var selectedSections = plan.Sections.Where(x => chosen.Contains(x.Section)).ToList();
        var total = selectedSections.Sum(s => s.Section is ProfileSection.Paths or ProfileSection.Packages ? (s.Items.Any(i => i.Status == PlanStatus.Apply) ? 1 : 0) : s.Items.Count(i => i.Status == PlanStatus.Apply));
        var index = 0;
        try
        {
            foreach (var section in selectedSections)
            {
                var todo = section.Items.Where(x => x.Status == PlanStatus.Apply).ToList();
                if (todo.Count == 0) continue;
                switch (section.Section)
                {
                    case ProfileSection.Tune: index = await ApplyEachAsync(section.Section, todo, ApplyTuneAsync, lines, index, total, progress, cancellationToken).ConfigureAwait(false); break;
                    case ProfileSection.Quiet: index = await ApplyEachAsync(section.Section, todo, ApplyQuietAsync, lines, index, total, progress, cancellationToken).ConfigureAwait(false); break;
                    case ProfileSection.Debloat: index = await ApplyEachAsync(section.Section, todo, ApplyDebloatAsync, lines, index, total, progress, cancellationToken).ConfigureAwait(false); break;
                    case ProfileSection.ScoopBuckets: index = await ApplyEachAsync(section.Section, todo, ApplyBucketAsync, lines, index, total, progress, cancellationToken).ConfigureAwait(false); break;
                    case ProfileSection.Paths:
                        index++;
                        progress?.Report(new(index, total, ProfileSection.Paths, "User PATH folders", Finished: false));
                        await Task.Run(() => ApplyPaths(todo, lines), cancellationToken).ConfigureAwait(false);
                        progress?.Report(new(index, total, ProfileSection.Paths, "User PATH folders", Finished: true, Ok: lines.Where(x => x.Section == ProfileSection.Paths).All(x => x.Ok)));
                        break;
                    case ProfileSection.Packages:
                        index++;
                        progress?.Report(new(index, total, ProfileSection.Packages, $"{todo.Count} package{(todo.Count == 1 ? "" : "s")}", Finished: false));
                        ApplyPackages(plan.Profile, todo, lines);
                        progress?.Report(new(index, total, ProfileSection.Packages, $"Queued {todo.Count} package{(todo.Count == 1 ? "" : "s")}", Finished: true, Ok: true));
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(lines, true); }
        return new(lines, false);
    }

    private static async Task<int> ApplyEachAsync(ProfileSection section, List<PlanItem> items, Func<PlanItem, CancellationToken, Task<(bool Ok, string Message)>> apply, List<ApplyLine> lines, int index, int total, IProgress<ProfileApplyProgress>? progress, CancellationToken cancellationToken)
    {
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            progress?.Report(new(index, total, section, item.Name, Finished: false));
            try
            {
                var (ok, message) = await apply(item, cancellationToken).ConfigureAwait(false);
                lines.Add(new(section, item.Name, ok, message));
                progress?.Report(new(index, total, section, item.Name, Finished: true, Ok: ok, Message: message));
            }
            // A declined permission prompt stops the run (see ApplyAsync); anything else is this entry's failure only.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lines.Add(new(section, item.Name, false, ex.Message));
                progress?.Report(new(index, total, section, item.Name, Finished: true, Ok: false, Message: ex.Message));
            }
        }
        return index;
    }
    private async Task<(bool, string)> ApplyTuneAsync(PlanItem item, CancellationToken cancellationToken)
    {
        var entry = await Task.Run(() => TuneScan.Find(tuneSystem, tuneCatalog, item.Id), cancellationToken).ConfigureAwait(false);
        if (entry is null) return (false, "Not available on this PC.");
        if (entry.Applied) return (true, "Already set.");
        var outcome = await tune.SetAsync(entry, true).ConfigureAwait(false);
        return (outcome.Ok, outcome.Ok ? "Applied." : outcome.Error ?? "Windows did not accept the change.");
    }

    private async Task<(bool, string)> ApplyQuietAsync(PlanItem item, CancellationToken cancellationToken)
    {
        var entry = await Task.Run(() => BackgroundScan.Find(quietSystem, quietCatalog, item.Id), cancellationToken).ConfigureAwait(false);
        if (entry is null) return (false, "Not on this PC.");
        if (!entry.On) return (true, "Already off.");
        var outcome = await quiet.SetAsync(entry, false).ConfigureAwait(false);
        return (outcome.Ok, outcome.Ok ? "Turned off." : outcome.Error ?? "Windows did not accept the change.");
    }

    private async Task<(bool, string)> ApplyDebloatAsync(PlanItem item, CancellationToken cancellationToken)
    {
        var entry = await Task.Run(() => DebloatScan.Find(debloatSystem, debloatCatalog, item.Id), cancellationToken).ConfigureAwait(false);
        if (entry is null) return (true, "Already gone.");
        var outcome = await debloat.RemoveAsync(entry, cancellationToken).ConfigureAwait(false);
        return (outcome.Ok, outcome.Ok ? "Removed." : outcome.Error ?? "Windows did not accept the change.");
    }

    private async Task<(bool, string)> ApplyBucketAsync(PlanItem item, CancellationToken cancellationToken)
    {
        var result = await host.AddBucketAsync(item.Id, cancellationToken).ConfigureAwait(false);
        return (result.Ok, result.Message);
    }

    private void ApplyPaths(List<PlanItem> items, List<ApplyLine> lines)
    {
        var folders = items.Select(x => ProfilePaths.Expand(x.Id, env)).OfType<string>().ToList();
        if (folders.Count == 0) return;
        try
        {
            var change = paths.AddMany(folders);
            foreach (var item in items) lines.Add(new(ProfileSection.Paths, item.Name, true, change.Changed ? "Added to your PATH." : "Already in your PATH."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            foreach (var item in items) lines.Add(new(ProfileSection.Paths, item.Name, false, ex.Message));
        }
    }

    private void ApplyPackages(TidyProfile profile, List<PlanItem> items, List<ApplyLine> lines)
    {
        var keys = items.Select(x => x.Id).ToHashSet();
        var queue = (profile.Packages ?? []).Where(x => keys.Contains(x.Key)).ToList();
        if (queue.Count == 0) return;
        try
        {
            host.QueueInstalls(queue);
            foreach (var package in queue) lines.Add(new(ProfileSection.Packages, package.Name ?? package.Id, true, "Queued to install. Follow it in Queue."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            foreach (var package in queue) lines.Add(new(ProfileSection.Packages, package.Name ?? package.Id, false, ex.Message));
        }
    }
}
