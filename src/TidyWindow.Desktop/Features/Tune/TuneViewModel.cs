using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum TuneTab { Speed, Cleaner, Comfort, Changes }
public enum TuneFilter { All, On, Off }

/// <param name="pageBusy">Whether the page is in the middle of a change. Every switch waits for it, so a second flip cannot be lost while the first is still being made.</param>
public sealed class TuneRow(TuneEntry entry, Func<bool>? pageBusy = null) : ObservableState
{
    private TuneEntry current = entry;
    private bool busy, expanded, reverted;
    private IReadOnlyList<DrawerLine>? lines;
    private IReadOnlyList<DrawerPart>? parts;

    public TuneEntry Entry => current;
    public string Id => current.Id;
    public string Name => current.Item.DisplayName();
    // Two-way only so the switch stays attached to this value after the person flips it; the change itself is made by the page, and the switch snaps to the real state when this is raised.
    public bool Enabled { get => current.Applied; set { } }
    /// <summary>Rows that are off step back, so what is on stands out at a glance.</summary>
    public double Dim => current.Applied || current.Partly ? 1 : 0.7;
    public bool CanToggle => current.CanChange && !busy && pageBusy?.Invoke() != true;
    public bool Busy { get => busy; set { if (Set(ref busy, value)) Changed(nameof(CanToggle)); } }
    /// <summary>The page started or finished a change; the switch follows.</summary>
    public void PageBusyChanged() => Changed(nameof(CanToggle));

    public string Glyph => GlyphFor(current.Item);

    /// <summary>The icon the catalog gives an item, or one for its group when it names none.</summary>
    public static string GlyphFor(TuneItem item) => char.ConvertFromUtf32(int.TryParse(item.Icon, System.Globalization.NumberStyles.HexNumber, null, out var code) ? code : item.Group switch
    {
        TuneGroup.Speed => 0xE945,
        TuneGroup.Cleaner => 0xE74D,
        _ => 0xE713
    });

    /// <summary>What it gives, in a few words. The catalog writes it to follow "You get", so here it gets its own capital.</summary>
    public string Sub => current.Item.DisplayGain() is { Length: > 0 } gain ? char.ToUpper(gain[0], L.Culture) + gain[1..] : "";
    /// <summary>The part of Windows it belongs to, in a column of its own.</summary>
    public string Area => current.Item.Topic.Length > 0 ? CatalogLocalization.TuneTopic(current.Item.Topic) : "";

    public Visibility LockVisibility => current.Lock is not null && !current.CanChange ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToggleVisibility => current.Lock is not null && !current.CanChange ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CarefulVisibility => Careful ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PartlyVisibility => current.Partly ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RevertedVisibility => reverted && !current.Applied && !current.Partly ? Visibility.Visible : Visibility.Collapsed;

    // ---- The button beside the switch, and the popup it opens ----
    // Three weights, so a glance down the column finds the rows to read first: amber for a trade-off, the accent for something to know (a wait, administrator permission, a lock), grey for neither.
    private bool Careful => current.Item.Risk == TuneRisk.Careful;
    private bool Notable => current.Item.Takes != TuneEffect.Now || current.Item.Scope == TuneScope.Machine || current.Lock is not null;
    public StateGlyph NoticeGlyph => Careful ? StateGlyph.Warning : StateGlyph.Info;
    public StateTone NoticeTone => Careful ? StateTone.Warn : Notable ? StateTone.Accent : StateTone.Muted;
    public string NoticeHeaderTone => Careful ? "Warn" : Notable ? "Info" : "Good";
    public string NoticeTitle => Careful ? L.Get("tune.has_a_trade_off") : Notable ? L.Get("tune.good_to_know") : L.Get("tune.nothing_to_watch_out_for");
    public string NoticeName => $"{NoticeTitle}: {Name}";
    public string Effect => current.Item.DisplayEffect();
    public string TakesIcon => current.Item.Takes == TuneEffect.Now ? "Clock" : "Restart";
    public string TakesText => current.Item.Takes switch
    {
        TuneEffect.Explorer => L.Get("tune.when_file_explorer_restarts_tidywindow"),
        TuneEffect.SignOut => L.Get("tune.the_next_time_you_sign_in"),
        TuneEffect.Restart => L.Get("tune.the_next_time_you_restart_windows"),
        _ => L.Get("tune.straight_away")
    };
    public string ScopeText => current.Item.Scope == TuneScope.Machine ? L.Get("tune.settings_for_every_user_needs") : L.Get("tune.settings_for_your_account_only");
    public string LockText => current.Lock ?? "";
    public Visibility LockTextVisibility => current.Lock is not null ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => L.Format("tune.is_on", ("name", Name));
    public string DetailsName => L.Format("tune.details_for", ("name", Name));

    /// <summary>TidyWindow changed this earlier and something has put it back, as a Windows update or a policy sometimes does.</summary>
    public bool Reverted { get => reverted; set { if (Set(ref reverted, value)) Changed(nameof(RevertedVisibility)); } }

    public bool Expanded => expanded;
    public void ToggleDetails() { expanded = !expanded; Changed(nameof(Expanded)); }

    /// <summary>What the opened row says: what you get, what it costs, and when it shows.</summary>
    public IReadOnlyList<DrawerLine> Lines => lines ??= BuildLines();
    /// <summary>Every setting it changes, from what it is now to what it would be.</summary>
    public IReadOnlyList<DrawerPart> Parts => parts ??= current.Targets.Select(Part).ToList();

    // The lines are kept once they are built, so a new language has to build them again.
    protected override void Relocalize() { lines = null; parts = null; base.Relocalize(); }

    private List<DrawerLine> BuildLines()
    {
        var item = current.Item;
        var list = new List<DrawerLine>
        {
            // The row itself already says what it gives in a few words, so only the whole explanation is added here.
            new("Plus", DrawerTone.Good, "", L.Format("drawer.label", ("label", L.Get("tune.what_you_notice")), ("text", item.DisplaySummary()))),
            new(Careful ? "Warning" : "Minus", Careful ? DrawerTone.Warn : DrawerTone.Muted, L.Format("tune.line_give_up", ("text", item.DisplayCost())), L.Format("drawer.label", ("label", L.Get("tune.what_you_give_up")), ("text", Effect)))
        };
        var takes = item.Takes switch { TuneEffect.Explorer => L.Get("tune.line_explorer"), TuneEffect.SignOut => L.Get("tune.line_sign_out"), TuneEffect.Restart => L.Get("tune.line_restart"), _ => "" };
        list.Add(new("Clock", item.Takes == TuneEffect.Now ? DrawerTone.Muted : DrawerTone.Warn, takes, L.Format("drawer.label", ("label", L.Get("tune.takes_effect")), ("text", TakesText))));
        if (current.Lock is { } rule) list.Add(new("Lock", DrawerTone.Muted, L.Format("tune.line_locked", ("text", FixText.FirstSentence(rule))), L.Format("tune.line_locked", ("text", rule))));
        list.Add(new("Shield", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("tune.changes")), ("text", ScopeText))));
        if (item.Sources.Length > 0) list.Add(new("FileText", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("tune.source")), ("text", string.Join(", ", item.Sources)))));
        return list;
    }

    private DrawerPart Part(TuneTargetState state)
    {
        var target = state.Target;
        var name = target.Name.Length > 0 ? target.Name : "(Default)";
        var key = (current.Item.Scope == TuneScope.Machine ? @"HKLM\" : @"HKCU\") + target.Key;
        var now = state.Current is { Kind: not TuneKind.Other } value ? (value.Text.Length > 0 ? value.Text : L.Get("tune.empty")) : state.Current is null ? L.Get("tune.not_set") : L.Get("tune.other");
        if (state.Applied) return new("Sliders", name, "", key, now, Copy: $@"{key}\{name}");
        var wanted = TuneRules.Wanted(target, state.Current) is { Length: > 0 } text ? text : L.Get("tune.empty");
        return new("Sliders", name, "", key, wanted, now, Copy: $@"{key}\{name}");
    }

    public void Update(TuneEntry updated)
    {
        current = updated; lines = null; parts = null;
        foreach (var name in new[]
        {
            nameof(Enabled), nameof(Entry), nameof(Dim), nameof(CanToggle), nameof(Lines), nameof(Parts), nameof(LockVisibility), nameof(ToggleVisibility), nameof(PartlyVisibility), nameof(RevertedVisibility),
            nameof(NoticeTone), nameof(NoticeHeaderTone), nameof(NoticeTitle), nameof(NoticeName), nameof(LockText), nameof(LockTextVisibility)
        }) Changed(name);
    }
}

public sealed class TuneChangeRow(TuneChange change, string glyph) : ObservableState
{
    public TuneChange Change { get; } = change;
    public string Glyph { get; } = glyph;
    public string Name => Change.Name;
    public string Sub => L.Format("tune.changed_2", ("toLocalTime", Change.When.ToLocalTime().ToString("d MMM yyyy, h:mm tt", L.Culture)));
    public string AutomationName => L.Format("tune.put_back_2", ("name", Name));
}

public sealed class TuneViewModel(ITuneSystem system, IReadOnlyList<TuneItem> catalog, TuneManager manager, ActivityLog log, ToastCenter toasts, Func<Task>? restartExplorer = null) : ObservableState, IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private bool scanning, scanned, working;
    private string query = "", checkedAt = "";
    private TuneTab tab = TuneTab.Speed;
    private TuneFilter filter = TuneFilter.All;
    private IReadOnlyList<TuneRow> all = [];
    private int notOnThisPc;
    private bool explorerStale;

    /// <summary>The rows of the open tab, already narrowed by the search and the On/Off filter.</summary>
    public BulkObservableCollection<TuneRow> Rows { get; } = new();
    public BulkObservableCollection<TuneChangeRow> Changes { get; } = new();
    /// <summary>The Changed list as shown: what its search matches. <see cref="Changes"/> keeps everything, so the count and the button that undoes all of it never depend on a search.</summary>
    public BulkObservableCollection<TuneChangeRow> ShownChanges { get; } = new();
    private string changesQuery = "";
    public string ChangesQuery { get => changesQuery; set { if (Set(ref changesQuery, value)) FilterChanges(); } }
    public Visibility NoChangeMatchesVisibility => Changes.Count > 0 && ShownChanges.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    private void FilterChanges()
    {
        ShownChanges.Reset(SmartSearch.Rank(Changes.ToList(), changesQuery, x => [new(x.Name, 4), new(x.Sub, 2), .. x.Change.Saved.Select(s => new SearchField(s.Name, 1))], related: false));
        Changed(nameof(NoChangeMatchesVisibility));
    }

    public bool Scanned => scanned;
    public bool Busy => scanning || working;
    public bool CanScan => !Busy;
    public bool CanRestore => !Busy && Changes.Count > 0;
    public string ScanLabel => scanning ? L.Get("tune.checking") : L.Get("common.refresh");
    public string CheckedText => checkedAt;
    public bool ScanOverlay => scanning && all.Count == 0;

    public string SpeedCount => Count(TuneGroup.Speed);
    public string CleanerCount => Count(TuneGroup.Cleaner);
    public string ComfortCount => Count(TuneGroup.Comfort);
    public string ChangesCount => Changes.Count.ToString("N0");
    private string Count(TuneGroup group) => scanned ? all.Count(x => x.Entry.Item.Group == group).ToString("N0") : "–";

    public string TabNote => tab switch
    {
        TuneTab.Speed => L.Get("tune.things_you_wait_for_big_folders"),
        TuneTab.Cleaner => L.Get("tune.stop_windows_suggesting_installing_and"),
        TuneTab.Comfort => L.Get("tune.small_annoyances_fixed_so_windows_behaves"),
        _ => L.Get("tune.everything_tidywindow_has_changed_is_kept")
    };

    /// <summary>The name of the open tab, for the heading in the page's (i) note.</summary>
    public string TabTitle => tab switch
    {
        TuneTab.Speed => L.Get("tune.speed"),
        TuneTab.Cleaner => L.Get("tune.cleaner"),
        TuneTab.Comfort => L.Get("tune.comfort"),
        _ => L.Get("tune.changed")
    };

    public Visibility ListVisibility => tab == TuneTab.Changes ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ChangesVisibility => tab == TuneTab.Changes ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => scanned && tab != TuneTab.Changes && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoChangesVisibility => Changes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public EmptyScene Scene => query.Length > 0 ? EmptyScene.Search : EmptyScene.Sliders;
    public string EmptyTitle => query.Length > 0 ? L.Get("tune.no_matches") : filter switch { TuneFilter.On => L.Get("tune.nothing_is_on"), TuneFilter.Off => L.Get("tune.nothing_is_off"), _ => L.Get("tune.nothing_here_on_this_pc") };
    public string EmptyText => query.Length > 0 ? L.Get("tune.try_a_different_word") : filter switch
    {
        TuneFilter.On => L.Get("tune.none_of_these_tweaks_is_on_yet"),
        TuneFilter.Off => L.Get("tune.every_tweak_in_this_list_is_already_on"),
        _ => L.Get("tune.none_of_these_settings_exist_on_this_pc")
    };

    public string FooterNote => L.Get("tune.footer_note") + (notOnThisPc > 0 ? " " + L.Plural("tune.more_for_other_versions", notOnThisPc) : "");

    // Turned on by TidyWindow earlier and put back since, such as by a Windows update. Only those that can be changed again are offered.
    private IReadOnlyList<TuneRow> RevertedRows => all.Where(x => x.Reverted && !x.Entry.Applied && !x.Entry.Partly && x.Entry.CanChange).ToList();
    public int RevertedCount => RevertedRows.Count;
    public Visibility RevertedVisibility => RevertedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RevertedTitle => L.Plural("tune.something_turned_tweaks_back_off", RevertedCount, ("count", RevertedCount.ToString("N0", L.Culture)));
    public bool CanTurnOnAgain => !Busy && RevertedCount > 0;

    // A tweak that is read by File Explorer was changed since Explorer last restarted, so the person can change several and restart once.
    public bool NeedsExplorerRestart => explorerStale && restartExplorer is not null;
    public Visibility ExplorerVisibility => NeedsExplorerRestart ? Visibility.Visible : Visibility.Collapsed;
    public bool CanRestartExplorer => !Busy && NeedsExplorerRestart;

    /// <summary>
    /// Asks before File Explorer is restarted, from the banner and from a toast alike: every Explorer window closes and a copy running in one of
    /// them is cut short. The view provides it, because only the view can show a dialog; without one the restart goes ahead.
    /// </summary>
    public Func<Task<bool>>? ConfirmRestart { get; set; }

    public string Query { get => query; set { if (Set(ref query, value)) ApplyFilter(); } }
    public TuneTab Tab { get => tab; set { if (Set(ref tab, value)) ApplyFilter(); } }
    public TuneFilter Filter { get => filter; set { if (Set(ref filter, value)) ApplyFilter(); } }

    private void Notify()
    {
        foreach (var name in new[]
        {
            nameof(Busy), nameof(CanScan), nameof(CanRestore), nameof(CanTurnOnAgain), nameof(CanRestartExplorer), nameof(ScanLabel), nameof(ScanOverlay), nameof(EmptyVisibility),
            nameof(RevertedCount), nameof(RevertedVisibility), nameof(RevertedTitle), nameof(NeedsExplorerRestart), nameof(ExplorerVisibility)
        }) Changed(name);
        foreach (var row in all) row.PageBusyChanged();
    }

    public async Task ScanAsync()
    {
        if (Busy || lifetime.IsCancellationRequested) return;
        scanning = true; Notify();
        try
        {
            var scan = await Task.Run(() => TuneScan.Run(system, catalog), lifetime.Token);
            all = scan.Entries.Select(x => new TuneRow(x, () => Busy)).ToList();
            notOnThisPc = scan.NotOnThisPc;
            scanned = true;
            foreach (var change in manager.History.All())
            {
                // Gone from this PC (a Windows version without it): nothing to put back.
                if (all.FirstOrDefault(x => x.Id == change.Id) is { } row) { row.Reverted = !row.Entry.Applied && !row.Entry.Partly; continue; }
                // The scan itself succeeded; a record that cannot be dropped right now is tried again next time.
                try { manager.History.Remove(change.Id); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Tune history could not be tidied", $"{change.Name}: {ex.Message}"); }
            }
            checkedAt = L.Format("tune.checked", ("now", DateTime.Now.ToString("h:mm tt", L.Culture)));
            ApplyFilter(keepPosition: true);
            RefreshChanges();
            foreach (var name in new[] { nameof(FooterNote), nameof(CheckedText) }) Changed(name);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Tune scan finished", $"{all.Count} tweaks on this PC; {all.Count(x => x.Entry.Applied)} on.");
            var back = all.Where(x => x.Reverted).ToList();
            if (back.Count > 0)
            {
                var title = back.Count == 1 ? L.Format("tune.was_changed_back", ("name", back[0].Name)) : L.Plural("tune.tweaks_were_changed_back", back.Count);
                var why = L.Get("tune.something_such_as_a_windows_update_put_2");
                if (RevertedRows.Count > 0) toasts.Show("tune-reverted", ToastKind.Info, title, why, L.Get("tune.turn_on_again"), TurnOnAgainAsync, 12);
                else toasts.Show("tune-reverted", ToastKind.Info, title, why + L.Get("tune.you_can_turn_them_on_again_here"), seconds: 10);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("tune-scan", ToastKind.Warning, L.Get("tune.settings_could_not_be_read"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Tune scan could not finish", ex.Message);
        }
        finally { scanning = false; Notify(); }
    }

    /// <param name="keepPosition">The list is being refreshed under the person, not re-filtered by them: change only the rows that differ, so the scroll position stays.</param>
    private void ApplyFilter(bool keepPosition = false)
    {
        bool Wanted(TuneRow row) => filter switch { TuneFilter.On => row.Enabled, TuneFilter.Off => !row.Enabled, _ => true };
        var group = tab switch { TuneTab.Speed => TuneGroup.Speed, TuneTab.Cleaner => TuneGroup.Cleaner, _ => TuneGroup.Comfort };
        var inTab = tab == TuneTab.Changes ? [] : all.Where(x => x.Entry.Item.Group == group);
        // What can still be switched on comes first, so there is something to do at the top; what is already on follows, A to Z.
        // A search then puts the best match first and leaves ties in that order.
        var shown = SmartSearch.Rank(inTab.Where(Wanted).OrderBy(x => x.Enabled).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), query, x => TuneSearch.Fields(x.Entry));
        if (keepPosition) Rows.Sync(shown, x => x.Id); else Rows.Reset(shown);
        foreach (var name in new[]
        {
            nameof(SpeedCount), nameof(CleanerCount), nameof(ComfortCount), nameof(TabNote), nameof(TabTitle),
            nameof(ListVisibility), nameof(ChangesVisibility), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyText), nameof(Scene)
        }) Changed(name);
    }

    /// <summary>Reads the saved history off the interface thread, then shows it. A newer call wins, so quick revisits never apply stale rows.</summary>
    public void RefreshChanges() => _ = RefreshChangesAsync();

    private int changeRefreshes;

    private async Task RefreshChangesAsync()
    {
        var mine = ++changeRefreshes;
        IReadOnlyList<TuneChange> saved;
        try { saved = await Task.Run(() => manager.History.All()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The saved changes could not be read", ex.Message);
            return;
        }
        if (mine != changeRefreshes) return;
        // An item something else has already put back is not "changed" any more; it shows in its list with a notice instead.
        var stillOn = saved.Where(x => all.FirstOrDefault(r => r.Id == x.Id) is not { Reverted: true }).Select(x =>
        {
            var item = catalog.FirstOrDefault(c => string.Equals(c.Id, x.Id, StringComparison.OrdinalIgnoreCase));
            return new TuneChangeRow(x, item is null ? "" : TuneRow.GlyphFor(item));
        }).ToList();
        Changes.Reset(stillOn);
        FilterChanges();
        foreach (var name in new[] { nameof(ChangesCount), nameof(NoChangesVisibility), nameof(CanRestore) }) Changed(name);
    }

    /// <summary>What turning this on will mean, shown before the person confirms. Null when no confirmation is needed.</summary>
    public static string? Warning(TuneRow row) => row.Entry.Item.Risk == TuneRisk.Careful
        ? row.Entry.Item.DisplayEffect() + L.Get("tune.you_can_turn_it_off_from_this_page_at_any")
        : null;

    /// <summary>Turns one tweak on or off. Returns false if nothing changed, so the switch can go back to where it was.</summary>
    public async Task<bool> SetAsync(TuneRow row, bool enable)
    {
        if (Busy) return false;
        // A locked item has no switch, but its Changes entry still has a Put back button; say why nothing happens.
        if (!row.Entry.CanChange) { if (row.Entry.Lock is { } why) toasts.Show("tune", ToastKind.Info, L.Format("tune.is_left_alone", ("name", row.Name)), why); return false; }
        // Nothing to do when it is already fully on, or already off everywhere; a partly applied item can still be put back in full.
        if (enable ? row.Entry.Applied : !row.Entry.Applied && !row.Entry.Partly) return false;
        working = true; Notify();
        try { return await ChangeAsync(row, enable, announce: true) == Attempt.Done; }
        finally { Finish(); }
    }

    /// <summary>The row an item has now; a toast or a Changes entry may hold one from before a refresh.</summary>
    private Task<bool> SetByIdAsync(string id, bool enable) =>
        all.FirstOrDefault(x => x.Id == id) is { } row ? SetAsync(row, enable) : Task.FromResult(false);

    private enum Attempt { Done, Failed, Declined }

    private void Finish()
    {
        working = false;
        RefreshChanges(); Notify();
        // A rescan is not needed for a switch; the filtered lists only need the new order, and the person keeps their place in them.
        ApplyFilter(keepPosition: true);
    }

    /// <param name="announce">Say so in a toast. Off when many are changed together, which then say it once.</param>
    private async Task<Attempt> ChangeAsync(TuneRow row, bool enable, bool announce)
    {
        row.Busy = true;
        try
        {
            var outcome = await manager.SetAsync(row.Entry, enable);
            if (outcome.Ok)
            {
                var item = row.Entry.Item;
                if (await Task.Run(() => TuneScan.Find(system, catalog, row.Id)) is { } after) row.Update(after);
                row.Reverted = false;
                // Kept until Explorer is restarted, so changing several tweaks needs one restart at the end, not one per toast.
                if (item.Takes == TuneEffect.Explorer) explorerStale = true;
                var restart = item.Takes == TuneEffect.Explorer && restartExplorer is not null;
                if (announce)
                {
                    // The toast outlives a refresh, so it finds the row again by id rather than keeping one that may since have been replaced.
                    if (enable) toasts.Show("tune", ToastKind.Success, L.Format("tune.is_on", ("name", row.Name)), outcome.NoteKey?.Render() ?? outcome.Note ?? L.Get("tune.you_can_turn_it_off_any_time"), restart ? L.Get("tune.restart_explorer_2") : L.Get("tune.turn_off"), restart ? RestartExplorerAsync : () => SetByIdAsync(row.Id, false), 12);
                    else toasts.Show("tune", ToastKind.Success, L.Format("tune.is_off", ("name", row.Name)), outcome.NoteKey?.Render() ?? outcome.Note ?? L.Get("tune.put_back_the_way_it_was"), restart ? L.Get("tune.restart_explorer_2") : "", restart ? RestartExplorerAsync : null, 12);
                }
                log.Write(ActivityLevel.Success, ActivityArea.App, enable ? "Tweak turned on" : "Tweak turned off", $"{row.Entry.Item.Name}.{(outcome.Note is { } note ? " " + note : "")}");
                return Attempt.Done;
            }
            toasts.Show("tune", ToastKind.Warning, L.Format("tune.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("tune.windows_did_not_accept_the_change")));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Tweak could not be changed", $"{row.Entry.Item.Name}: {outcome.Error}");
            if (await Task.Run(() => TuneScan.Find(system, catalog, row.Id)) is { } current) row.Update(current);
            return Attempt.Failed;
        }
        catch (OperationCanceledException)
        {
            toasts.Show("tune", ToastKind.Info, L.Get("tune.administrator_permission_was_declined"), L.Get("tune.nothing_was_changed"));
            log.Write(ActivityLevel.Info, ActivityArea.App, "Tweak change stopped", "Administrator permission was declined.");
            return Attempt.Declined;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            toasts.Show("tune", ToastKind.Warning, L.Format("tune.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Tweak could not be changed", ex.Message);
            return Attempt.Failed;
        }
        catch (Exception ex)
        {
            // Anything else is a fault in the app, not in Windows. It is reported like a failure rather than ending the app from a switch.
            toasts.Show("tune", ToastKind.Warning, L.Format("tune.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Tweak could not be changed", ex.ToString());
            return Attempt.Failed;
        }
        finally { row.Busy = false; }
    }

    /// <summary>Turns on again everything TidyWindow turned on that something else has since put back.</summary>
    public async Task TurnOnAgainAsync()
    {
        var rows = RevertedRows;
        if (Busy || rows.Count == 0) return;
        working = true; Notify();
        var done = 0;
        try
        {
            foreach (var row in rows)
            {
                var result = await ChangeAsync(row, true, announce: false);
                if (result == Attempt.Done) done++;
                // Declining the permission prompt once means the rest would only ask again.
                else if (result == Attempt.Declined) break;
            }
            if (done == rows.Count) toasts.Show("tune", ToastKind.Success, L.Plural("tune.tweaks_turned_on_again", done), L.Get("tune.you_can_turn_any_of_them_off_here"), seconds: 12);
            else if (done > 0) toasts.Show("tune", ToastKind.Warning, L.Format("tune.of_turned_on_again", ("done", done), ("count", rows.Count)), L.Get("tune.the_rest_could_not_be_changed_they_are"), seconds: 12);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Tweaks turned on again", $"{done} of {rows.Count}.");
        }
        finally { Finish(); }
    }

    /// <summary>Restarts File Explorer so the changes that need it show up, after the person has agreed to every Explorer window closing.</summary>
    public async Task RestartExplorerAsync()
    {
        if (restartExplorer is null || Busy) return;
        try
        {
            if (ConfirmRestart is { } confirm && !await confirm()) return;
            working = true; Notify();
            await restartExplorer();
            explorerStale = false;
            log.Write(ActivityLevel.Info, ActivityArea.App, "File Explorer restarted", "From the Tune page.");
        }
        catch (Exception ex)
        {
            toasts.Show("tune-explorer", ToastKind.Warning, L.Get("tune.file_explorer_could_not_be_restarted"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "File Explorer could not be restarted", ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException ? ex.Message : ex.ToString());
        }
        finally { working = false; Notify(); }
    }

    public Task<bool> PutBackAsync(TuneChangeRow change) => SetByIdAsync(change.Change.Id, false);

    /// <summary>Puts back everything TidyWindow changed.</summary>
    public async Task RestoreAllAsync()
    {
        if (Busy) return;
        working = true; Notify();
        try
        {
            var results = await manager.RestoreAllAsync(system, catalog);
            var done = results.Count(x => x.Outcome.Ok);
            if (results.Any(x => x.Outcome.Ok && catalog.FirstOrDefault(c => string.Equals(c.Id, x.Change.Id, StringComparison.OrdinalIgnoreCase)) is { Takes: TuneEffect.Explorer })) explorerStale = true;
            if (results.Count == 0) toasts.Show("tune", ToastKind.Info, L.Get("tune.nothing_to_put_back"));
            else if (done == results.Count) toasts.Show("tune", ToastKind.Success, L.Plural("tune.tweaks_put_back", done));
            else toasts.Show("tune", ToastKind.Warning, L.Format("tune.of_put_back", ("done", done), ("count", results.Count)), ToastCenter.Flat(string.Join(" ", results.Where(x => !x.Outcome.Ok).Select(x => $"{x.Change.Name}: {x.Outcome.ErrorKey?.Render() ?? x.Outcome.Error}"))), seconds: 15);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Tweaks put back", $"{done} of {results.Count}.");
        }
        catch (OperationCanceledException) { toasts.Show("tune", ToastKind.Info, L.Get("tune.administrator_permission_was_declined"), L.Get("tune.nothing_was_changed")); }
        catch (Exception ex)
        {
            toasts.Show("tune", ToastKind.Warning, L.Get("tune.could_not_put_everything_back"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Tweaks could not all be put back", ex is IOException or UnauthorizedAccessException or InvalidOperationException ? ex.Message : ex.ToString());
        }
        finally { working = false; Notify(); }
        await ScanAsync();
    }

    public void Dispose() { lifetime.Cancel(); }
}
