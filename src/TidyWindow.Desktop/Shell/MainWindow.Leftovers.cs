using System.Collections.Concurrent;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>What happens after an app is uninstalled from the Installed page: the sweep for what it left behind, and the toast that says so.</summary>
public sealed partial class MainWindow
{
    // Each uninstall that started: what the app looked like before its uninstaller removed it, by queue entry.
    private readonly ConcurrentDictionary<Guid, UninstalledAppFingerprint> pendingUninstalls = new();
    private readonly CancellationTokenSource leftoverLifetime = new();

    private void WatchUninstalls(PackageOperationQueue queue, IInstallSystem system, LeftoverScanner scanner, RecentUninstallStore store)
    {
        // Read before the uninstaller runs: its install folder and program names are gone afterwards.
        queue.Started += entry =>
        {
            if (entry.Operation.Kind != PackageOperationKind.Uninstall) return;
            try
            {
                if (RecentUninstallStore.CaptureFingerprint(entry.Operation.InstalledPackage, system) is { } fingerprint) pendingUninstalls[entry.Id] = fingerprint;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { log.Write(ActivityLevel.Info, ActivityArea.App, "Leftover sweep skipped", ex.Message); }
        };
        queue.Finished += entry =>
        {
            if (entry.Operation.Kind != PackageOperationKind.Uninstall || !pendingUninstalls.TryRemove(entry.Id, out var fingerprint)) return;
            // Only an uninstall that finished counts: one that failed or only warned may have left the app where it was.
            if (entry.Result?.Outcome is not (ActionOutcome.Completed or ActionOutcome.RestartRequired)) return;
            var removed = fingerprint with { UninstalledAt = DateTimeOffset.Now };
            store.Add(removed);
            Post(() => repair.Leftovers.RefreshRecent());
            _ = SweepAfterUninstallAsync(removed, scanner);
        };
        Closed += (_, _) => leftoverLifetime.Cancel();
    }

    // A moment after the uninstaller returns (so its own clean-up is done), on a background thread: look for what it left.
    private async Task SweepAfterUninstallAsync(UninstalledAppFingerprint fingerprint, LeftoverScanner scanner)
    {
        try
        {
            await Task.Delay(1500, leftoverLifetime.Token).ConfigureAwait(false);
            var result = await scanner.ScanForAppAsync(fingerprint, leftoverLifetime.Token).ConfigureAwait(false);
            var found = result.Shown;
            if (found.Count == 0) return;
            var bytes = found.Where(x => x.Kind == LeftoverKind.Folder).Sum(x => x.SizeBytes);
            Post(() =>
            {
                repair.LoadPostUninstallFindings(fingerprint, result);
                toasts.Show("leftovers:" + fingerprint.Id, ToastKind.Info, $"Leftovers found for {fingerprint.Name}",
                    $"{found.Count} {(found.Count == 1 ? "item" : "items")}{(bytes > 0 ? $" ({StorageText.Size(bytes)})" : "")} left in AppData, ProgramData, or Registry.",
                    "Review leftovers", () => { ShowPage(Page.Repair); (PageElement(Page.Repair) as RepairView)?.SelectLeftoversTab(); return Task.CompletedTask; }, 12);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, $"Leftover sweep for {fingerprint.Name} could not finish", ex.Message);
        }
    }
}
