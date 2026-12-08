using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed record StartupFact(string Label, string Value, bool Mono)
{
    public Visibility MonoVisibility => Mono ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlainVisibility => Mono ? Visibility.Collapsed : Visibility.Visible;
}

public enum StartupTab { Apps, Background, Protected, Changes }
public enum StartupFilter { All, Running, On, Off }

/// <param name="pageBusy">Whether the page is in the middle of a change. Every switch waits for it, so a second flip cannot be lost while the first is still being made.</param>
public sealed class StartupRow(StartupEntry entry, Func<bool>? pageBusy = null) : ObservableState
{
    private StartupEntry current = entry;
    private bool busy, expanded, reverted;
    private ImageSource? icon;
    private IReadOnlyList<StartupFact>? facts;

    public StartupEntry Entry => current;
    public string Id => current.Id;
    public string Name => current.Name;
    // Two-way only so the switch stays attached to this value after the person flips it; the change itself is made by the page, and the switch snaps to the real state when this is raised.
    public bool Enabled { get => current.Enabled; set { } }
    public bool CanToggle => current.CanToggle && !busy && pageBusy?.Invoke() != true;
    public bool Busy { get => busy; set { if (Set(ref busy, value)) { Changed(nameof(CanToggle)); Changed(nameof(CanRemove)); } } }
    public bool CanRemove => current.CanRemove && !busy && pageBusy?.Invoke() != true;
    /// <summary>The page started or finished a change; the switch follows.</summary>
    public void PageBusyChanged() { Changed(nameof(CanToggle)); Changed(nameof(CanRemove)); }
    /// <summary>TidyWindow turned this off and something since (an app update, Windows) turned it back on.</summary>
    public bool Reverted { get => reverted; set { if (Set(ref reverted, value)) Changed(nameof(RevertedVisibility)); } }
    public Visibility RevertedVisibility => reverted && current.Enabled ? Visibility.Visible : Visibility.Collapsed;
    // Items that are off stay in the list, but step back so the ones that still start are easy to spot.
    public double Dim => current.Enabled ? 1 : 0.7;

    public string Kind => current.Kind switch
    {
        StartupKind.RunKey => "Startup entry",
        StartupKind.StartupFolder => "Startup folder",
        StartupKind.ScheduledTask => "Scheduled task",
        StartupKind.Service => "Background service",
        StartupKind.StoreApp => "Store app",
        _ => "Windows setting"
    };

    // A setting of this user that can be cleared is not Windows' own, so it is not credited to Windows.
    private bool WindowsOwnSetting => current.Kind == StartupKind.WindowsSetting && !current.CanChange;
    private string Publisher => current.Publisher.Length > 0 ? current.Publisher : WindowsOwnSetting ? "Windows" : "Unknown publisher";
    public string Sub => $"{Publisher} · {Kind}";
    // Locked items say why right on the row, so nobody has to guess why there is no switch.
    public string Note => current.Reason;
    // Items with no switch say why (and what to do instead) right on the row too.
    public Visibility NoteVisibility => current.CanToggle ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CarefulVisibility => current.Risk == StartupRisk.Careful ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProtectedVisibility => current.CanChange ? Visibility.Collapsed : Visibility.Visible;
    public Visibility MissingVisibility => current.FileMissing ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVisibility => current.CanToggle ? Visibility.Visible : Visibility.Collapsed;
    // Where there is no switch, taking the item out is the only way to stop it, so the button is on the row itself.
    public Visibility InlineRemoveVisibility => current.CanChange && !current.CanToggle && current.CanRemove ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RemoveVisibility => current.CanRemove ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LockVisibility => ProtectedVisibility;
    public Visibility RunningVisibility => current.Running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AdminVisibility => current.CanChange && current.Scope == StartupScope.Machine ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FolderVisibility => RevealPath.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// What "Show in folder" selects: the program, or, when the scan found it gone, the shortcut in the Startup folder that points to it. It is worked out from what the scan already knows,
    /// because this is read for every row as the list is drawn; whether the file is really there is only checked when the person clicks.
    /// </summary>
    public string RevealPath => !current.FileMissing && current.ExePath.Length > 0 ? current.ExePath : current.FolderPath;
    public string RemoveName => $"Remove {Name} from startup";
    public string RemoveWhere => current.Kind switch
    {
        StartupKind.StartupFolder => "the Startup folder",
        StartupKind.ScheduledTask => "Task Scheduler",
        StartupKind.WindowsSetting => "your sign-in settings in the registry",
        _ => "the registry list of programs that start with Windows"
    };
    public string AutomationName => $"{Name} starts with Windows";
    public string DetailsName => $"Details for {Name}";

    public ImageSource? Icon => icon;
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    /// <summary>Shown while the real icon loads, and kept when the item has none: what kind of thing it is.</summary>
    public string Glyph => StartupGlyph.For(current.Kind);
    public IconQuery IconQuery => new(current.Name, current.Command, current.ExePath);

    public bool Expanded => expanded;
    public Visibility DetailsVisibility => expanded ? Visibility.Visible : Visibility.Collapsed;
    public string Chevron => expanded ? "\uE70E" : "\uE70D";
    public void ToggleDetails() { expanded = !expanded; Changed(nameof(Expanded)); Changed(nameof(DetailsVisibility)); Changed(nameof(Chevron)); }

    /// <summary>The small print, kept out of sight until the row is opened.</summary>
    public IReadOnlyList<StartupFact> Facts => facts ??= BuildFacts();

    private List<StartupFact> BuildFacts()
    {
        var list = new List<StartupFact>();
        void Add(string label, string value, bool mono = false) { if (value.Length > 0) list.Add(new(label, value, mono)); }
        if (!string.Equals(current.Description, Name, StringComparison.OrdinalIgnoreCase)) Add("About", current.Description);
        Add("Safety", current.Reason);
        Add("Publisher", PublisherFact());
        Add("Runs", current.Command, true);
        Add("Where", current.Location);
        if (current.Kind != StartupKind.StoreApp) Add("Applies to", current.Scope == StartupScope.User ? "Just you" : "Everyone who uses this PC");
        // The Store re-signs a package as a whole, and not every helper program inside it carries a signature of its own, so a Store app is vouched for by its package.
        Add("Signature", current.Kind == StartupKind.StoreApp && current.PublisherFrom == PublisherSource.Package && current.Trust != StartupTrust.Verified ? "Verified by its Microsoft Store package" : current.Trust switch
        {
            StartupTrust.Verified => "Signed, and the signature checks out",
            StartupTrust.Unsigned => "Not signed",
            StartupTrust.Invalid => "The signature does not check out",
            _ => ""
        });
        return list;
    }

    // Says where the name came from, so a person can tell a signed company from a guess, and admits it when nothing could name the publisher.
    private string PublisherFact() => WindowsOwnSetting ? "" : current.PublisherFrom switch
    {
        PublisherSource.FileProperties => $"{current.Publisher}, as the program's own file details say",
        PublisherSource.Package => $"{current.Publisher}, as its Store package says",
        PublisherSource.Signature => $"{current.Publisher}, who signed the program",
        PublisherSource.InstalledApp => $"{current.Publisher}, as listed in Installed apps",
        PublisherSource.TaskAuthor => $"{current.Publisher}, as named by the scheduled task",
        _ => "Not named by the program, its signature, its Store package or the Installed apps list"
    };

    public void Update(StartupEntry updated)
    {
        current = updated; facts = null;
        foreach (var name in new[]
        {
            nameof(Enabled), nameof(Entry), nameof(Name), nameof(Sub), nameof(Note), nameof(NoteVisibility), nameof(RunningVisibility), nameof(CanToggle), nameof(CanRemove), nameof(Dim), nameof(Facts),
            nameof(RevealPath), nameof(FolderVisibility), nameof(CarefulVisibility), nameof(MissingVisibility), nameof(ToggleVisibility), nameof(InlineRemoveVisibility), nameof(RemoveVisibility),
            nameof(ProtectedVisibility), nameof(LockVisibility), nameof(AdminVisibility), nameof(RevertedVisibility)
        }) Changed(name);
    }
}

public static class StartupGlyph
{
    public static string For(StartupKind kind) => kind switch
    {
        StartupKind.ScheduledTask => "",
        StartupKind.Service => "",
        StartupKind.StoreApp => "",
        StartupKind.WindowsSetting => "",
        _ => AppIcon.DefaultGlyph
    };
}

public sealed class ChangeRow(StartupChange change, Func<bool>? pageBusy = null) : ObservableState
{
    private ImageSource? icon;
    public StartupChange Change { get; } = change;
    /// <summary>The button waits while the page is making another change, so two cannot run at once and one be lost.</summary>
    public bool CanTurnBackOn => pageBusy?.Invoke() != true;
    public void PageBusyChanged() => Changed(nameof(CanTurnBackOn));
    public string Name => Change.Name;
    public string When => Change.When.ToLocalTime().ToString("d MMM yyyy, h:mm tt");
    public string Kind => Change.Kind switch
    {
        StartupKind.ScheduledTask => "Scheduled task",
        StartupKind.Service => "Background service",
        StartupKind.StoreApp => "Microsoft Store app",
        StartupKind.StartupFolder => "Startup folder",
        StartupKind.WindowsSetting => "Windows setting",
        _ => "Startup entry"
    };
    public string Sub => $"{Kind} · {(Change.Removed ? "removed" : "turned off")} {When}";
    public ImageSource? Icon => icon;
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    public string Glyph => StartupGlyph.For(Change.Kind);
    public string ActionText => Change.Removed ? "Put back" : "Turn back on";
    public string ActionTip => Change.Removed ? "Put this back where it was, so it starts with Windows again" : "Start this with Windows again";
    public string AutomationName => Change.Removed ? $"Put {Name} back" : $"Turn {Name} back on";
}

public sealed class StartupViewModel(IStartupSystem system, StartupService service, ActivityLog log, ToastCenter toasts, IconService? iconService = null,
    IStartupAppCatalog? appCatalog = null, Func<IReadOnlyList<string>, Task<string?>>? pickFile = null, Func<Task<string?>>? pickFolder = null) : ObservableState, IDisposable
{
    /// <summary>Stands in where the installed apps cannot be listed: the other ways to add an item still work.</summary>
    private sealed class NoApps : IStartupAppCatalog
    {
        public IReadOnlyList<StartupApp> Apps() => [];
        public StartupApp? ReadShortcut(string path) => null;
    }

    private readonly CancellationTokenSource lifetime = new();
    private readonly IconService icons = iconService ?? IconService.Shared;
    private bool scanning, scanned, working, listening;
    private string query = "", checkedAt = "", summary = "";
    private StartupTab tab = StartupTab.Apps;
    private StartupFilter filter = StartupFilter.All;
    private IReadOnlyList<StartupRow> all = [];
    private int hiddenTasks, hiddenServices;

    /// <summary>The rows of the open tab, already narrowed by the search and the On/Off filter.</summary>
    public BulkObservableCollection<StartupRow> Rows { get; } = new();
    public BulkObservableCollection<ChangeRow> Changes { get; } = new();

    public bool Scanned => scanned;
    public bool Busy => scanning || working;
    public bool CanScan => !Busy;
    public bool CanAddItem => !Busy && scanned;
    public bool CanRestore => !Busy && Changes.Count > 0;
    public string ScanLabel => scanning ? "Checking…" : "Refresh";
    public string CheckedText => checkedAt;
    public bool ScanOverlay => scanning && all.Count == 0;

    public string AppsCount => scanned ? Apps().Count().ToString("N0") : "–";
    public string BackgroundCount => scanned ? Background().Count().ToString("N0") : "–";
    public string ProtectedCount => scanned ? Locked().Count().ToString("N0") : "–";
    public string ChangesCount => Changes.Count.ToString("N0");

    public Visibility ListVisibility => tab == StartupTab.Changes ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ChangesVisibility => tab == StartupTab.Changes ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProtectedNoteVisibility => tab == StartupTab.Protected ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => scanned && tab != StartupTab.Changes && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoChangesVisibility => Changes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string EmptyGlyph => query.Length > 0 ? "" : "";
    public string EmptyTitle => query.Length > 0 ? "No matches" : filter switch { StartupFilter.Running => "Nothing is running", StartupFilter.On => "Nothing is turned on", StartupFilter.Off => "Nothing is turned off", _ => tab == StartupTab.Background ? "No background items" : "Nothing starts here" };
    public string EmptyText => query.Length > 0 ? "Try a different name, publisher or part of the command." : filter switch
    {
        StartupFilter.Running => "None of the items in this list is running right now.",
        StartupFilter.On => "Everything in this list is already switched off.",
        StartupFilter.Off => "Everything in this list still starts with Windows.",
        _ => tab == StartupTab.Background ? "No scheduled tasks or services from other companies start with Windows." : "No apps start with Windows."
    };
    public string TabNote => tab switch
    {
        StartupTab.Apps => "Programs that open when you sign in to Windows. Switching one off keeps it installed; it just stops starting with Windows.",
        StartupTab.Background => "Scheduled tasks and services from other companies. Switching one off stops it starting; nothing is deleted.",
        StartupTab.Protected => "Windows and security software. Shown so nothing is hidden, but never changed here.",
        _ => "Everything TidyWindow has turned off or removed is kept here, even after you close the app. Turning an item back on puts it exactly as it was."
    };

    /// <summary>The name of the open tab, for the heading in the page's (i) note.</summary>
    public string TabTitle => tab switch
    {
        StartupTab.Apps => "Apps",
        StartupTab.Background => "Background",
        StartupTab.Protected => "Protected",
        _ => "Turned off"
    };

    public string HiddenNote => $"These belong to Windows or to security software, so they cannot be changed here. Also left out: {hiddenTasks:N0} Windows tasks and {hiddenServices:N0} Windows services.";

    /// <summary>One line on how much starts with Windows, shown above the list. Worked out when the list changes, not every time it is drawn.</summary>
    public string Summary => summary;

    private void RefreshSummary()
    {
        if (!scanned) { summary = ""; return; }
        var mine = all.Where(x => x.Entry.CanChange).ToList();
        var running = mine.Count(x => x.Entry.Running);
        var on = mine.Count(x => x.Entry.Enabled);
        var safe = mine.Count(IsSafe);
        summary = $"{running:N0} running now · {on:N0} of {mine.Count:N0} start with Windows · {safe:N0} safe to turn off";
    }

    // Switched on, can be switched, and nothing but start-up time is at stake. A Careful item is never part of this.
    private static bool IsSafe(StartupRow row) => row.Entry.Enabled && row.Entry.CanToggle && row.Entry.Risk == StartupRisk.Optional;

    // Turned off by TidyWindow earlier and switched back on since, such as by an app's update. Only those that can be switched again are offered.
    private IReadOnlyList<StartupRow> RevertedRows => all.Where(x => x.Reverted && x.Entry.Enabled && x.Entry.CanToggle).ToList();
    public int RevertedCount => RevertedRows.Count;
    public Visibility RevertedVisibility => RevertedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RevertedTitle => RevertedCount == 1 ? "1 item turned itself back on" : $"{RevertedCount:N0} items turned themselves back on";
    public bool CanTurnOffAgain => !Busy && RevertedCount > 0;

    /// <summary>What "Turn off safe items" would switch off in the open tab: switched on, can be changed, and not marked Careful. The search and filter do not narrow it, so the person always sees the whole set.</summary>
    public IReadOnlyList<StartupRow> SafeRows => tab is StartupTab.Apps or StartupTab.Background
        ? (tab == StartupTab.Apps ? Apps() : Background()).Where(IsSafe).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
        : [];
    public string SafeLabel => SafeRows.Count > 0 ? $"Turn off safe items ({SafeRows.Count:N0})" : "Turn off safe items";
    public bool CanTurnOffSafe => !Busy && SafeRows.Count > 0;
    public Visibility SafeVisibility => tab is StartupTab.Apps or StartupTab.Background ? Visibility.Visible : Visibility.Collapsed;

    public string Query { get => query; set { if (Set(ref query, value)) ApplyFilter(); } }
    public StartupTab Tab { get => tab; set { if (Set(ref tab, value)) ApplyFilter(); } }
    public StartupFilter Filter { get => filter; set { if (Set(ref filter, value)) ApplyFilter(); } }

    private IEnumerable<StartupRow> Apps() => all.Where(x => x.Entry.CanChange && x.Entry.Kind is StartupKind.RunKey or StartupKind.StartupFolder or StartupKind.StoreApp or StartupKind.WindowsSetting);
    private IEnumerable<StartupRow> Background() => all.Where(x => x.Entry.CanChange && x.Entry.Kind is StartupKind.ScheduledTask or StartupKind.Service);
    private IEnumerable<StartupRow> Locked() => all.Where(x => !x.Entry.CanChange);
    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(CanScan), nameof(CanAddItem), nameof(CanRestore), nameof(CanTurnOffAgain), nameof(CanTurnOffSafe), nameof(ScanLabel), nameof(ScanOverlay), nameof(EmptyVisibility) }) Changed(name);
        foreach (var row in all) row.PageBusyChanged();
        foreach (var change in Changes) change.PageBusyChanged();
    }

    // Expected failures are explained by their message; anything else keeps its stack for the log.
    private static string Detail(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException ? ex.Message : ex.ToString();

    public async Task ScanAsync()
    {
        if (Busy || lifetime.IsCancellationRequested) return;
        scanning = true; Notify();
        try
        {
            // The saved history is read, and tidied against what the scan finds, off the interface thread.
            var (scan, kept, problem) = await Task.Run(() =>
            {
                var saved = service.History.All();
                var services = saved.Where(x => x.Kind == StartupKind.Service).Select(x => x.Id.Split('|')[^1]).ToList();
                var found = StartupScan.Run(system, services);
                // Anything gone from this PC no longer counts as turned off by TidyWindow. An item that was removed is expected to be gone; if it is back (put back by hand or reinstalled),
                // the saved copy is no longer needed. An item turned off that is on again (an app's update, Windows) is kept, and pointed out, so it can be turned off again.
                var drop = new List<string>();
                foreach (var change in saved)
                {
                    var present = found.Entries.FirstOrDefault(x => string.Equals(x.Id, change.Id, StringComparison.OrdinalIgnoreCase));
                    if (change.Removed ? present is not null : present is null) drop.Add(change.Id);
                }
                string? trouble = null;
                try { service.History.RemoveMany(drop); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { trouble = ex.Message; }
                return (found, saved.Where(x => !drop.Contains(x.Id)).GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase), trouble);
            }, lifetime.Token);
            if (problem is not null) log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup history could not be tidied", problem);

            // Rows that are already on the page are kept and updated, so an open details card or a loaded icon stays as it is.
            var known = new Dictionary<string, StartupRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in all) known[row.Id] = row;
            var rows = new List<StartupRow>(scan.Entries.Count);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in scan.Entries)
            {
                if (used.Add(entry.Id) && known.TryGetValue(entry.Id, out var existing)) { existing.Update(entry); rows.Add(existing); }
                else rows.Add(new StartupRow(entry, () => Busy));
            }
            all = rows;
            // Icons seen before come back with the list, so a refresh does not blank them.
            foreach (var row in all) if (row.Icon is null && icons.TryGet(row.IconQuery, out var cached) && cached is not null) row.SetIcon(cached);
            hiddenTasks = scan.WindowsTasks; hiddenServices = scan.WindowsServices;
            scanned = true;
            foreach (var row in all) row.Reverted = row.Entry.Enabled && kept.TryGetValue(row.Id, out var change) && !change.Removed;
            checkedAt = $"Checked {DateTime.Now:h:mm tt}";
            ApplyFilter(keepPosition: true);
            RefreshChanges();
            foreach (var name in new[] { nameof(HiddenNote), nameof(CheckedText) }) Changed(name);
            if (!listening) { IconService.DarkChanged += ReloadIcons; listening = true; }
            _ = LoadIconsAsync(all);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup scan finished", $"{scan.Entries.Count} items; {scan.Entries.Count(x => x.CanChange && x.Enabled)} can be turned off.");
            var back = all.Where(x => x.Reverted && x.Entry.Enabled).ToList();
            if (back.Count > 0)
            {
                var title = back.Count == 1 ? $"{back[0].Name} turned itself back on" : $"{back.Count} items turned themselves back on";
                const string why = "Something, such as an app update or Windows, switched them back on.";
                if (RevertedRows.Count > 0) toasts.Show("startup-reverted", ToastKind.Info, title, why, "Turn off again", TurnOffAgainAsync, 12);
                else toasts.Show("startup-reverted", ToastKind.Info, title, why, seconds: 12);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("startup-scan", ToastKind.Warning, "Startup could not be read", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup scan could not finish", ex.Message);
        }
        finally { scanning = false; Notify(); }
    }

    /// <param name="keepPosition">The list is being refreshed under the person, not re-filtered by them: change only the rows that differ, so the scroll position stays.</param>
    private void ApplyFilter(bool keepPosition = false)
    {
        bool Wanted(StartupRow row) => filter switch { StartupFilter.Running => row.Entry.Running, StartupFilter.On => row.Enabled, StartupFilter.Off => !row.Enabled, _ => true };
        var inTab = tab switch { StartupTab.Apps => Apps(), StartupTab.Background => Background(), StartupTab.Protected => Locked(), _ => [] };
        // What still starts comes first, running before idle, then A to Z.
        // A search then puts the best match first and leaves ties in that order. Names of programs, so words that merely mean the same are not used.
        var shown = SmartSearch.Rank(inTab.Where(Wanted).OrderByDescending(x => x.Enabled).ThenByDescending(x => x.Entry.Running).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), query,
            x => [new(x.Name, 4), new(x.Sub, 2), new(x.Entry.Command, 1)], related: false);
        if (keepPosition) Rows.Sync(shown, x => x.Id); else Rows.Reset(shown);
        RefreshSummary();
        foreach (var name in new[]
        {
            nameof(AppsCount), nameof(BackgroundCount), nameof(ProtectedCount), nameof(TabNote), nameof(TabTitle), nameof(Summary),
            nameof(ListVisibility), nameof(ChangesVisibility), nameof(ProtectedNoteVisibility), nameof(EmptyVisibility), nameof(EmptyGlyph), nameof(EmptyTitle), nameof(EmptyText),
            nameof(RevertedCount), nameof(RevertedVisibility), nameof(RevertedTitle), nameof(CanTurnOffAgain), nameof(SafeLabel), nameof(CanTurnOffSafe), nameof(SafeVisibility)
        }) Changed(name);
    }

    /// <summary>Reads the saved history off the interface thread, then shows it. A newer call wins, so quick revisits never apply stale rows.</summary>
    public void RefreshChanges() => _ = RefreshChangesAsync();

    private int changeRefreshes;

    private async Task RefreshChangesAsync()
    {
        var mine = ++changeRefreshes;
        IReadOnlyList<StartupChange> saved;
        try { saved = await Task.Run(() => service.History.All()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The saved changes could not be read", ex.Message);
            return;
        }
        if (mine != changeRefreshes) return;
        // An item that has been switched back on since is not "turned off" any more; it shows in its own list with a notice instead.
        var remembered = saved.Where(x => x.Removed || all.FirstOrDefault(r => string.Equals(r.Id, x.Id, StringComparison.OrdinalIgnoreCase)) is not { Entry.Enabled: true }).Select(x => new ChangeRow(x, () => Busy)).ToList();
        foreach (var change in remembered) if (all.FirstOrDefault(x => string.Equals(x.Id, change.Change.Id, StringComparison.OrdinalIgnoreCase)) is { Icon: { } image }) change.SetIcon(image);
        Changes.Reset(remembered);
        foreach (var name in new[] { nameof(ChangesCount), nameof(NoChangesVisibility), nameof(CanRestore) }) Changed(name);
    }

    // Real icons make an unfamiliar list readable at a glance. They arrive a moment after the list, a few at a time, and a row without one keeps its glyph.
    private void ReloadIcons() => _ = LoadIconsAsync(all, everyRow: true);

    private async Task LoadIconsAsync(IReadOnlyList<StartupRow> rows, bool everyRow = false)
    {
        // What is on screen first.
        var shown = Rows.ToHashSet();
        var queue = rows.Where(x => everyRow || x.Icon is null).OrderBy(x => shown.Contains(x) ? 0 : 1).ToList();
        try { await Task.WhenAll(queue.Select(LoadIconAsync)); }
        catch (OperationCanceledException) { }
    }

    private async Task LoadIconAsync(StartupRow row)
    {
        var image = await icons.LoadAsync(row.IconQuery, lifetime.Token);
        if (image is null) return;
        row.SetIcon(image);
        foreach (var change in Changes.Where(x => x.Change.Id == row.Id)) change.SetIcon(image);
    }

    /// <summary>What turning this off will mean, shown before the person confirms. Null when no confirmation is needed.</summary>
    public static string? Warning(StartupRow row) => row.Entry.Risk == StartupRisk.Careful
        ? row.Entry.Reason + (row.Entry.Kind == StartupKind.Service ? " Windows can still start it when an app asks for it." : "") + " You can turn it back on from this page at any time."
        : null;

    /// <summary>Turns one item on or off. Returns false if nothing changed, so the switch can go back to where it was.</summary>
    public async Task<bool> SetAsync(StartupRow row, bool enable)
    {
        if (Busy || !row.Entry.CanChange || row.Enabled == enable) return false;
        working = true; row.Busy = true; Notify();
        var changed = false;
        try
        {
            var outcome = await service.SetAsync(row.Entry, enable);
            if (outcome.Ok && outcome.Entry is { } after)
            {
                row.Update(after); changed = true;
                // Whatever it was before, it is what the person chose now.
                row.Reverted = false;
                var note = !enable && row.Entry.Running ? " It is running now, so this takes effect the next time you start Windows." : "";
                if (enable) toasts.Show("startup", ToastKind.Success, $"{row.Name} will start with Windows");
                // The toast outlives a refresh, so it finds the row again by id rather than keeping one that may since have been replaced.
                else toasts.Show("startup", ToastKind.Success, $"{row.Name} will not start with Windows", (row.Entry.Kind == StartupKind.Service ? "It starts only when something needs it. " : "") + "You can turn it back on any time." + note, "Turn back on", () => SetByIdAsync(row.Id, true), 12);
                log.Write(ActivityLevel.Success, ActivityArea.App, enable ? "Startup item turned on" : "Startup item turned off", $"{row.Name} ({row.Kind}).");
            }
            else
            {
                toasts.Show("startup", ToastKind.Warning, $"{row.Name} could not be changed", ToastCenter.Flat(outcome.Error ?? "Windows did not accept the change."));
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be changed", $"{row.Name}: {outcome.Error}");
                if (outcome.Entry is { } current) row.Update(current);
            }
        }
        catch (OperationCanceledException)
        {
            toasts.Show("startup", ToastKind.Info, "Administrator permission was declined", "Nothing was changed.");
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup change stopped", "Administrator permission was declined.");
        }
        catch (Exception ex)
        {
            // Whatever stopped the change (the helper could not start, a policy, a damaged file), the page is told and stays up.
            toasts.Show("startup", ToastKind.Warning, $"{row.Name} could not be changed", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Startup item could not be changed", Detail(ex));
        }
        finally
        {
            row.Busy = false; working = false;
            RefreshChanges(); Notify();
            // A rescan is not needed for one switch; the filtered lists only need the new order, and the person keeps their place in them.
            ApplyFilter(keepPosition: true);
        }
        return changed;
    }

    /// <summary>The row an item has now; a toast or a Turned off entry may hold one from before a refresh.</summary>
    private Task<bool> SetByIdAsync(string id, bool enable) =>
        all.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) is { } row ? SetAsync(row, enable) : Task.FromResult(false);

    /// <summary>Turns an item that was turned off, not removed, back on. When the list has no row for it yet, the item is looked up on the PC instead of the click doing nothing.</summary>
    public async Task<bool> TurnBackOnAsync(ChangeRow change)
    {
        if (change.Change.Removed) return await PutBackAsync(change.Change);
        if (all.FirstOrDefault(x => string.Equals(x.Id, change.Change.Id, StringComparison.OrdinalIgnoreCase)) is { } known) return await SetAsync(known, true);
        if (Busy) return false;
        StartupEntry? found;
        try { found = await Task.Run(() => StartupScan.Find(system, change.Change.Id)); }
        catch (Exception ex)
        {
            toasts.Show("startup", ToastKind.Warning, $"{change.Name} could not be turned back on", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Startup item could not be looked up", Detail(ex));
            return false;
        }
        if (found is null)
        {
            // Uninstalled since: there is nothing to turn back on, and the note about it can go.
            try { await Task.Run(() => service.History.Remove(change.Change.Id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup history could not be tidied", ex.Message); }
            toasts.Show("startup", ToastKind.Info, $"{change.Name} is no longer on this PC", "There is nothing to turn back on.");
            RefreshChanges();
            return false;
        }
        var row = AddOrUpdate(found);
        if (found.Enabled)
        {
            // Already back on by itself.
            try { await Task.Run(() => service.History.Remove(change.Change.Id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup history could not be tidied", ex.Message); }
            toasts.Show("startup", ToastKind.Info, $"{change.Name} already starts with Windows");
            RefreshChanges();
            ApplyFilter(keepPosition: true);
            return true;
        }
        var turned = await SetAsync(row, true);
        _ = LoadIconAsync(row);
        return turned;
    }

    /// <summary>Turns off again everything that turned itself back on, in one go. The person turned them off before, so they are not asked about one by one.</summary>
    public Task TurnOffAgainAsync() => TurnOffManyAsync(RevertedRows, "turned off again");

    /// <summary>Turns off the safe items of the open tab. The page has already shown the person exactly which ones (<see cref="SafeRows"/>).</summary>
    public Task TurnOffSafeAsync(IReadOnlyList<StartupRow> rows) => TurnOffManyAsync(rows, "turned off");

    private async Task TurnOffManyAsync(IReadOnlyList<StartupRow> rows, string what)
    {
        var todo = rows.Where(x => x.Entry.CanChange && x.Entry.CanToggle).ToList();
        if (Busy || todo.Count == 0) return;
        working = true; foreach (var row in todo) row.Busy = true; Notify();
        (IReadOnlyList<(StartupEntry Entry, StartupOutcome Outcome)> Results, bool Declined)? batch = null;
        try { batch = await service.SetManyAsync(todo.Select(x => x.Entry).ToList(), false); }
        catch (Exception ex)
        {
            // Each item's own failure is in the batch, so only a fault in the app gets here. It runs from a toast as well as a button, so it must never end the app.
            toasts.Show("startup", ToastKind.Warning, $"Items could not be {what}", ToastCenter.Flat(ex.Message), seconds: 15);
            log.Write(ActivityLevel.Error, ActivityArea.App, $"Startup items could not be {what}", Detail(ex));
        }
        finally
        {
            // Show what Windows really did, even if the batch stopped part-way: the outcome carries the item as it is now, and an item that was never tried is read again.
            foreach (var row in todo)
            {
                var result = batch?.Results.FirstOrDefault(x => x.Entry.Id == row.Id);
                try
                {
                    var now = result?.Outcome.Entry ?? (result is null ? await Task.Run(() => StartupScan.Find(system, row.Id)) : null);
                    if (now is not null) row.Update(now);
                }
                catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be read back", $"{row.Name}: {ex.Message}"); }
                row.Busy = false;
                if (result?.Outcome.Ok == true) row.Reverted = false;
            }
            working = false;
            RefreshChanges(); Notify(); ApplyFilter(keepPosition: true);
        }
        if (batch is { } done) Report(done, todo.Count, what);
    }

    private void Report((IReadOnlyList<(StartupEntry Entry, StartupOutcome Outcome)> Results, bool Declined) batch, int asked, string what)
    {
        var done = batch.Results.Count(x => x.Outcome.Ok);
        var failed = batch.Results.Where(x => !x.Outcome.Ok).ToList();
        var title = done == 1 ? $"1 item {what}" : $"{done} items {what}";
        if (batch.Declined) toasts.Show("startup", ToastKind.Info, "Administrator permission was declined", done > 0 ? $"{title} before that. The rest that need it were not changed." : "Nothing was changed.", seconds: 12);
        else if (failed.Count == 0) toasts.Show("startup", ToastKind.Success, title, "Find them under Turned off to undo.", seconds: 12);
        else toasts.Show("startup", ToastKind.Warning, $"{done} of {asked} {what}", ToastCenter.Flat(string.Join(" ", failed.Select(x => $"{x.Entry.Name}: {x.Outcome.Error}"))), seconds: 15);
        log.Write(failed.Count == 0 && !batch.Declined ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, $"Startup items {what}", $"{done} of {asked}.{(batch.Declined ? " Administrator permission was declined." : "")}{(failed.Count > 0 ? " Not changed: " + string.Join(", ", failed.Select(x => x.Entry.Name)) + "." : "")}");
    }

    /// <summary>The "Add startup item" window's model, wired to this page's PC, icons, file pickers and list.</summary>
    public AddStartupViewModel CreateAddViewModel() => new(system, appCatalog ?? new NoApps(), icons, () => all.Select(x => x.Entry).ToList(), AddItemAsync,
        pickFile ?? (_ => Task.FromResult<string?>(null)), pickFolder ?? (() => Task.FromResult<string?>(null)));

    /// <summary>
    /// Adds an item to startup and shows it. It comes back with the outcome, so only that one row is added to the list; the page then moves to the tab it belongs in and clears
    /// anything (the On/Off filter, a search) that would hide it. A failure is returned for the window to show, so the person can fix it without starting again.
    /// </summary>
    public async Task<StartupAddResult> AddItemAsync(StartupAddSpec spec)
    {
        if (Busy) return new(false, "Another change is still being made. Wait a moment and try again.", null);
        working = true; Notify();
        StartupAddResult result;
        try
        {
            var outcome = await service.AddAsync(spec);
            if (outcome.Ok && outcome.Entry is { } entry)
            {
                var row = AddOrUpdate(entry);
                row.Reverted = false;
                result = new(true, null, row);
                toasts.Show("startup", ToastKind.Success, $"{row.Name} will start with Windows", $"Added: {entry.Location}. You can switch it off or remove it from this page any time.", seconds: 10);
                log.Write(ActivityLevel.Success, ActivityArea.App, "Startup item added", $"{row.Name} ({row.Kind}): {entry.Command}");
            }
            else
            {
                var why = outcome.Error ?? "Windows did not accept the change.";
                result = new(false, why, null);
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be added", $"{spec.Name}: {why}");
            }
        }
        catch (OperationCanceledException)
        {
            result = new(false, "Administrator permission was declined, so nothing was added.", null);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup change stopped", "Administrator permission was declined.");
        }
        catch (Exception ex)
        {
            result = new(false, ex is IOException or UnauthorizedAccessException or InvalidOperationException ? ex.Message : "The item could not be added. " + ex.Message, null);
            log.Write(ActivityLevel.Error, ActivityArea.App, "Startup item could not be added", Detail(ex));
        }
        finally { working = false; Notify(); }
        if (result.Row is { } added) Reveal(added);
        return result;
    }

    // Shows a new item where it belongs, even when the page was looking at another tab, or filtered or searched it out of sight.
    private void Reveal(StartupRow row)
    {
        var home = !row.Entry.CanChange ? StartupTab.Protected : row.Entry.Kind is StartupKind.ScheduledTask or StartupKind.Service ? StartupTab.Background : StartupTab.Apps;
        tab = home; Changed(nameof(Tab));
        ApplyFilter();
        if (!Rows.Contains(row) && filter != StartupFilter.All) { filter = StartupFilter.All; Changed(nameof(Filter)); ApplyFilter(); }
        if (!Rows.Contains(row) && query.Length > 0) { query = ""; Changed(nameof(Query)); ApplyFilter(); }
        if (!row.Expanded) row.ToggleDetails();
        _ = LoadIconAsync(row);
    }

    /// <summary>Takes an item out of startup. A copy is kept, so it can be put back from the Turned off tab.</summary>
    public async Task<bool> RemoveAsync(StartupRow row)
    {
        if (Busy || !row.Entry.CanRemove) return false;
        working = true; row.Busy = true; Notify();
        var removed = false;
        try
        {
            var outcome = await service.RemoveAsync(row.Entry);
            if (outcome.Ok)
            {
                removed = true;
                all = all.Where(x => x.Id != row.Id).ToList();
                var saved = service.History.Get(row.Id);
                toasts.Show("startup", ToastKind.Success, $"{row.Name} removed from startup", "It no longer starts with Windows. You can put it back any time from Turned off.", saved is null ? "" : "Put back", saved is null ? null : () => PutBackAsync(saved), 12);
                log.Write(ActivityLevel.Success, ActivityArea.App, "Startup item removed", $"{row.Name} ({row.Kind}).");
            }
            else
            {
                toasts.Show("startup", ToastKind.Warning, $"{row.Name} could not be removed", ToastCenter.Flat(outcome.Error ?? "Windows did not accept the change."));
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be removed", $"{row.Name}: {outcome.Error}");
            }
        }
        catch (OperationCanceledException)
        {
            toasts.Show("startup", ToastKind.Info, "Administrator permission was declined", "Nothing was changed.");
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup change stopped", "Administrator permission was declined.");
        }
        catch (Exception ex)
        {
            toasts.Show("startup", ToastKind.Warning, $"{row.Name} could not be removed", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Startup item could not be removed", Detail(ex));
        }
        finally
        {
            row.Busy = false; working = false;
            RefreshChanges(); Notify();
            ApplyFilter(keepPosition: true);
        }
        return removed;
    }

    /// <summary>Puts back an item that was removed from startup. The item comes back with the outcome, so only that one row is added to the list; a full read is the fallback.</summary>
    private async Task<bool> PutBackAsync(StartupChange change)
    {
        if (Busy) return false;
        working = true; Notify();
        var done = false;
        StartupRow? restoredRow = null;
        try
        {
            var outcome = await service.RestoreAsync(change);
            done = outcome.Ok;
            if (outcome.Ok && outcome.Entry is { } restored) restoredRow = AddOrUpdate(restored);
            if (done) toasts.Show("startup", ToastKind.Success, $"{change.Name} will start with Windows");
            else toasts.Show("startup", ToastKind.Warning, $"{change.Name} could not be put back", ToastCenter.Flat(outcome.Error ?? "Windows did not accept the change."));
            log.Write(done ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, done ? "Startup item put back" : "Startup item could not be put back", $"{change.Name}: {outcome.Error}".TrimEnd(' ', ':'));
        }
        catch (OperationCanceledException) { toasts.Show("startup", ToastKind.Info, "Administrator permission was declined", "Nothing was changed."); }
        catch (Exception ex)
        {
            toasts.Show("startup", ToastKind.Warning, $"{change.Name} could not be put back", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Startup item could not be put back", Detail(ex));
        }
        finally { working = false; Notify(); }
        if (restoredRow is not null)
        {
            RefreshChanges();
            ApplyFilter(keepPosition: true);
            _ = LoadIconAsync(restoredRow);
        }
        else await ScanAsync();
        return done;
    }

    // The row for an item the page already lists, brought up to date, or a new one added where the list is not yet aware of it.
    private StartupRow AddOrUpdate(StartupEntry entry)
    {
        if (all.FirstOrDefault(x => string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase)) is { } known) { known.Update(entry); return known; }
        var row = new StartupRow(entry, () => Busy);
        if (icons.TryGet(row.IconQuery, out var cached) && cached is not null) row.SetIcon(cached);
        all = [.. all, row];
        return row;
    }

    /// <summary>Turns back on everything TidyWindow turned off.</summary>
    public async Task RestoreAllAsync()
    {
        if (Busy) return;
        working = true; Notify();
        try
        {
            var results = await service.RestoreAllAsync(system);
            var done = results.Count(x => x.Outcome.Ok);
            if (results.Count == 0) toasts.Show("startup", ToastKind.Info, "Nothing to turn back on");
            else if (done == results.Count) toasts.Show("startup", ToastKind.Success, done == 1 ? "1 item turned back on" : $"{done} items turned back on");
            else toasts.Show("startup", ToastKind.Warning, $"{done} of {results.Count} turned back on", ToastCenter.Flat(string.Join(" ", results.Where(x => !x.Outcome.Ok).Select(x => $"{x.Change.Name}: {x.Outcome.Error}"))), seconds: 15);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup items turned back on", $"{done} of {results.Count}.");
        }
        catch (OperationCanceledException) { toasts.Show("startup", ToastKind.Info, "Administrator permission was declined", "Nothing was changed."); }
        catch (Exception ex)
        {
            toasts.Show("startup", ToastKind.Warning, "Could not turn everything back on", ToastCenter.Flat(ex.Message));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Startup restore could not finish", Detail(ex));
        }

        finally { working = false; Notify(); }
        await ScanAsync();
    }

    /// <summary>Opens Explorer on the item. Whether the file is really there is only looked at here, on the click, never while the list is drawn.</summary>
    public static void ShowInFolder(StartupRow row)
    {
        var path = row.RevealPath;
        // The program may have gone since the scan; the shortcut that starts it may still be there.
        if (!File.Exists(path)) path = row.Entry.FolderPath;
        if (path.Length == 0 || !File.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    /// <summary>Puts the command the item runs on the clipboard.</summary>
    public void CopyCommand(StartupRow row)
    {
        var text = row.Entry.Command;
        if (text.Length == 0) return;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            toasts.Show("startup-copy", ToastKind.Success, "Command copied", seconds: 4);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            toasts.Show("startup-copy", ToastKind.Warning, "The command could not be copied", ToastCenter.Flat(ex.Message));
        }
    }

    public void Dispose() { IconService.DarkChanged -= ReloadIcons; lifetime.Cancel(); lifetime.Dispose(); }
}
