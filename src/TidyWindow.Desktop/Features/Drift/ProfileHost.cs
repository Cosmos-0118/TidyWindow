using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// What a profile needs from the rest of the app: which package managers are ready and what they installed, Scoop's buckets, the install queue and the terminal kit.
/// Reads never block on a manager that is missing or not ready, and nothing here installs by itself: installs only join the queue the Install page uses.
/// </summary>
internal sealed class ProfileHost(InstallationService management, Func<IReadOnlyList<ManagerStatus>> statuses, ScoopBuckets buckets, Action<IReadOnlyList<ProfilePackage>> enqueue,
    Func<bool> terminalConfigured, ActivityLog log) : IProfileHost
{
    private ManagerStatus? Ready(ManagerKind kind) =>
        statuses().FirstOrDefault(x => x.Definition.Kind == kind && x.Health == ManagerHealth.Ready);

    public bool IsManagerReady(ManagerKind kind) => Ready(kind) is not null;

    public async Task<IReadOnlyList<ProfilePackage>> InstalledPackagesAsync(CancellationToken cancellationToken = default)
    {
        var found = new List<ProfilePackage>();
        foreach (var kind in Enum.GetValues<ManagerKind>())
        {
            if (Ready(kind) is not { } status) continue;
            try
            {
                // Only what the manager installed (not a program Windows merely lists), and no check for updates: this is a list, not a refresh.
                var inventory = await management.ReadAsync(status, checkUpdates: false, token: cancellationToken).ConfigureAwait(false);
                found.AddRange(inventory.Packages.Where(x => x.Origin == AppOrigin.Package && !string.IsNullOrWhiteSpace(x.Id)).Select(x => new ProfilePackage(kind, x.Id.Trim(), string.IsNullOrWhiteSpace(x.Name) ? null : x.Name.Trim())));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Write(ActivityLevel.Warning, ActivityArea.App, $"{status.Definition.Name} apps could not be listed for a profile", ex.Message);
            }
        }
        return found;
    }

    public ProfileBuckets? Buckets()
    {
        if (Ready(ManagerKind.Scoop) is not { } scoop) return null;
        var overview = buckets.Read(scoop);
        return overview.Usable ? new([.. overview.Added.Select(x => x.Name)], [.. overview.Available.Select(x => x.Name)], overview.GitMissing) : null;
    }

    public async Task<BucketAddResult> AddBucketAsync(string name, CancellationToken cancellationToken = default) =>
        Ready(ManagerKind.Scoop) is { } scoop ? await buckets.AddAsync(scoop, name, cancellationToken).ConfigureAwait(false) : new(false, L.Get("drift.scoop_is_not_ready_refresh_its_status"));

    public void QueueInstalls(IReadOnlyList<ProfilePackage> packages) => enqueue(packages);

    public bool TerminalConfigured()
    {
        try { return terminalConfigured(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }
}
