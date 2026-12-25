using Microsoft.UI.Xaml;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>The Leftovers tab: what removed programs left behind, found by a sweep and put away through the same Quarantine and Undo as every other repair.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class RepairViewModel
{
    private LeftoversViewModel? leftovers;

    /// <summary>Everything the Leftovers tab shows and does. Its settings, rows and groups are read from here.</summary>
    public LeftoversViewModel Leftovers => leftovers ?? Build();

    private LeftoversViewModel Build()
    {
        var scanner = leftoverScanner ?? new LeftoverScanner(new WindowsLeftoverSystem(system, new WindowsAppxInventory()));
        var store = recentUninstalls ?? new RecentUninstallStore(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "recent-uninstalls.json"));
        leftovers = new LeftoversViewModel(scanner, store, log, toasts, (findings, title, token, progress) => service.SweepLeftoversAsync(findings, title, token, progress), batch => UndoAsync(batch));
        leftovers.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LeftoversViewModel.Busy)) Notify();
            else if (e.PropertyName == nameof(LeftoversViewModel.LeftoversTabTitle)) { Changed(nameof(LeftoversTabTitle)); Changed(nameof(LeftoversTabCount)); Changed(nameof(LeftoversTabCountVisibility)); }
        };
        leftovers.RefreshRecent();
        return leftovers;
    }

    /// <summary>The tab's name: "Leftovers", or with how many are waiting.</summary>
    public string LeftoversTabTitle => Leftovers.LeftoversTabTitle;
    public string LeftoversTabCount => Leftovers.ShownCount.ToString("N0", L.Culture);
    public Visibility LeftoversTabCountVisibility => Leftovers.ShownCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    public System.Collections.ObjectModel.ObservableCollection<LeftoverGroup> LeftoverGroups => Leftovers.Groups;
    public BulkObservableCollection<RecentUninstallRow> RecentUninstalls => Leftovers.RecentUninstalls;
    public int SelectedLeftoverCount => Leftovers.SelectedLeftoverCount;
    public string SelectedLeftoverSizeText => Leftovers.SelectedLeftoverSizeText;

    /// <summary>Sweeps the whole PC for orphans and for what recently removed programs left.</summary>
    /// <summary>Sweeps the whole PC for orphans and for what recently removed programs left.</summary>
    public async Task ScanLeftoversAsync()
    {
        if (fixing || Leftovers.Busy || lifetime.IsCancellationRequested) return;
        await Leftovers.ScanLeftoversAsync(lifetime.Token);
    }

    public async Task ScanLeftoversForAppAsync(UninstalledAppFingerprint app)
    {
        if (fixing || Leftovers.Busy || lifetime.IsCancellationRequested) return;
        await Leftovers.ScanLeftoversForAppAsync(app, lifetime.Token);
    }

    public async Task ScanLeftoversForQueryAsync(string query)
    {
        if (fixing || Leftovers.Busy || lifetime.IsCancellationRequested) return;
        await Leftovers.ScanLeftoversForQueryAsync(query, lifetime.Token);
    }
    /// <summary>Sweeps what is ticked: folders and shortcuts to the Quarantine tab, registry keys to the Undo tab. Both lists are refreshed when it is done.</summary>
    public async Task SweepSelectedLeftoversAsync()
    {
        if (Busy || Leftovers.SelectedLeftoverCount == 0 || lifetime.IsCancellationRequested) return;
        ResetProgress();
        var token = BeginOperation();
        fixing = true; Notify();
        try { await Leftovers.SweepAsync(token, new Progress<RepairProgress>(OnProgress)); }
        finally { EndOperation(); fixing = false; RefreshHistory(); Notify(); }
    }

    /// <summary>Lists what a just-finished uninstall left, ready to look over on the Leftovers tab.</summary>
    public void LoadPostUninstallFindings(UninstalledAppFingerprint app, LeftoverScanResult result) => Leftovers.LoadPostUninstallFindings(app, result);

    public void ClearRecentUninstalls() => Leftovers.ClearRecentUninstalls();
}
