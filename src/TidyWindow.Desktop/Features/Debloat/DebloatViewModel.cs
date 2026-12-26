using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum DebloatTab { Microsoft, Promoted, Ai, Manufacturer, Components, Removed }

/// <summary>One thing on this PC that can be removed.</summary>
public sealed class DebloatRow(DebloatEntry entry, Action selectionChanged) : ObservableState
{
    private DebloatEntry current = entry;
    private bool selected, expanded;
    private IReadOnlyList<DrawerLine>? lines;
    private IReadOnlyList<DrawerPart>? parts;

    public DebloatEntry Entry => current;
    public string Id => current.Id;
    public string Name => current.Item.DisplayName();
    public string Glyph => GlyphFor(current.Item);

    /// <summary>The app's own picture when one is found, else <see cref="Glyph"/>.</summary>
    public ImageSource? Icon { get; private set; }
    public IconQuery? IconQuery { get; init; }
    public void SetIcon(ImageSource? image) { Icon = image; Changed(nameof(Icon)); }

    public static string GlyphFor(DebloatItem item) => char.ConvertFromUtf32(int.TryParse(item.Icon, System.Globalization.NumberStyles.HexNumber, null, out var code) ? code : item.Group switch
    {
        DebloatGroup.Promoted => 0xE8B2,
        DebloatGroup.Ai => 0xE99A,
        DebloatGroup.Manufacturer => 0xE7F8,
        DebloatGroup.Components => 0xE753,
        _ => 0xE74C
    });

    /// <summary>Ticked by the person. A row that cannot be removed cannot be ticked.</summary>
    public bool Selected
    {
        get => selected;
        set { if (Set(ref selected, value && current.CanRemove)) selectionChanged(); }
    }

    public bool CanSelect => current.CanRemove;

    /// <summary>What it is, in one sentence. The opened row has the rest.</summary>
    public string Sub => FixText.FirstSentence(Summary).TrimEnd('.');
    /// <summary>What kind of thing goes, or how many apps, in a column of its own. "1 app" says little, so a single app names its group instead when it has one.</summary>
    public string Kind => current.Item.Kind switch
    {
        DebloatKind.Appx when current.AppCount == 1 && Topic.Length > 0 => Topic,
        DebloatKind.Appx => L.Plural("debloat.apps_2", current.AppCount),
        DebloatKind.Recall => L.Get("debloat.windows_feature"),
        DebloatKind.Capability => L.Get("debloat.feature_on_demand"),
        DebloatKind.OptionalFeature => L.Get("debloat.optional_feature"),
        _ => L.Get("debloat.built_into_windows")
    };
    /// <summary>The line icon beside <see cref="Kind"/>, a name in <see cref="FixIconPaths"/>.</summary>
    public string KindIcon => current.Item.Kind switch
    {
        DebloatKind.Appx => "Package",
        DebloatKind.Capability or DebloatKind.OptionalFeature or DebloatKind.Recall => "Sliders",
        _ => "AppWindow"
    };
    /// <summary>The group it belongs to, for the few that name one.</summary>
    public string Topic => current.Item.Topic.Length > 0 ? CatalogLocalization.DebloatTopic(current.Item.Topic) : "";

    public string Summary => current.Item.DisplaySummary();
    public string Note => current.Lock ?? "";
    public Visibility LockVisibility => current.Lock is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CheckVisibility => current.Lock is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CarefulVisibility => Careful ? Visibility.Visible : Visibility.Collapsed;
    public string AutomationName => L.Format("debloat.select", ("name", Name));
    public string DetailsName => L.Format("debloat.details_for", ("name", Name));

    // ---- The button at the end of the row, and the popup it opens ----
    // Amber for a trade-off, green for what almost nobody misses, grey for the rest.
    private bool Careful => current.Item.Risk == DebloatRisk.Careful;
    private bool Suggested => current.Item.Recommended && current.CanRemove;
    public StateGlyph NoticeGlyph => Careful ? StateGlyph.Warning : Suggested ? StateGlyph.ShieldCheck : StateGlyph.Info;
    public StateTone NoticeTone => Careful ? StateTone.Warn : Suggested ? StateTone.Good : StateTone.Muted;
    public string NoticeHeaderTone => Careful ? "Warn" : Suggested ? "Good" : "Info";
    public string NoticeTitle => Careful ? L.Get("debloat.has_a_trade_off") : Suggested ? L.Get("debloat.suggested") : L.Get("debloat.what_you_give_up");
    public string NoticeName => $"{NoticeTitle}: {Name}";
    public string Effect => current.Item.DisplayEffect();
    public string HowText => current.Item.Kind switch
    {
        DebloatKind.Appx => L.Get("debloat.for_every_account_on_this_pc_and_windows"),
        DebloatKind.Recall => L.Get("debloat.switched_off_as_a_windows_feature_so_it"),
        DebloatKind.OneDrive => L.Get("debloat.with_onedrives_own_uninstaller_none_of"),
        DebloatKind.Edge => L.Get("debloat.with_edges_own_uninstaller_with_the"),
        DebloatKind.Capability => L.Get("debloat.with_windows_own_capability_tools_windows"),
        DebloatKind.OptionalFeature => L.Get("debloat.switched_off_as_a_windows_feature_so_it_2"),
        _ => ""
    };
    public string PutBackText => current.Item.RestoreIds.Count > 0 ? L.Get("debloat.yes_it_is_installed_again_from_the")
        : current.Item.Kind == DebloatKind.Recall ? L.Get("debloat.yes_from_the_removed_tab")
        : current.Item.Kind is DebloatKind.Capability or DebloatKind.OptionalFeature ? L.Get("debloat.yes_from_the_removed_tab_windows_adds_it")
        : L.Get("debloat.windows_may_install_it_again_you_can_also");

    public bool Expanded => expanded;
    public void ToggleDetails() { expanded = !expanded; Changed(nameof(Expanded)); }

    /// <summary>What the opened row says: what goes, what stays, and how it comes back.</summary>
    public IReadOnlyList<DrawerLine> Lines => lines ??= BuildLines();
    /// <summary>The packages that are removed.</summary>
    public IReadOnlyList<DrawerPart> Parts => parts ??= current.Packages.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
        .Select(x => new DrawerPart("Package", x, L.Get("debloat.package"), Copy: x)).ToList();

    // The lines are kept once they are built, so a new language has to build them again.
    protected override void Relocalize() { lines = null; parts = null; base.Relocalize(); }

    private List<DrawerLine> BuildLines()
    {
        var item = current.Item;
        var list = new List<DrawerLine>();
        if (current.Lock is { } rule) list.Add(new("Lock", DrawerTone.Muted, L.Format("debloat.line_locked", ("text", FixText.FirstSentence(rule))), L.Format("debloat.line_locked", ("text", rule))));
        list.Add(new("Info", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("debloat.what_it_is")), ("text", item.DisplaySummary()))));
        var loses = L.Format("drawer.label", ("label", L.Get("debloat.what_you_give_up")), ("text", Effect));
        if (item.Dynamic) list.Add(new("Info", DrawerTone.Muted, L.Get("debloat.line_unknown"), L.Format("drawer.label", ("label", L.Get("debloat.found_on_this_pc")), ("text", L.Get("debloat.tidywindow_has_no_notes_on_this_app_it")))));
        list.Add(new(Careful ? "Warning" : "Minus", Careful ? DrawerTone.Warn : DrawerTone.Bad, item.DisplayLose() is { Length: > 0 } lose ? L.Format("debloat.line_lose", ("text", lose)) : "", loses));
        if (item.DisplayKeep() is { Length: > 0 } keep) list.Add(new("CircleCheck", DrawerTone.Good, L.Format("debloat.line_keep", ("text", keep)), ""));
        list.Add(new("Undo", DrawerTone.Muted, item.RestoreIds.Count > 0 ? L.Get("debloat.line_back_store")
            : item.Kind is DebloatKind.Recall or DebloatKind.Capability or DebloatKind.OptionalFeature ? L.Get("debloat.line_back_removed") : L.Get("debloat.line_back_none"),
            L.Format("drawer.label", ("label", L.Get("debloat.can_be_put_back")), ("text", PutBackText))));
        if (HowText.Length > 0) list.Add(new("Wrench", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("debloat.how_it_is_removed")), ("text", HowText))));
        if (item.Sources.Length > 0) list.Add(new("FileText", DrawerTone.Muted, "", L.Format("drawer.label", ("label", L.Get("debloat.source")), ("text", string.Join(", ", item.Sources)))));
        return list;
    }

    public void Update(DebloatEntry updated)
    {
        current = updated; lines = null; parts = null;
        if (!updated.CanRemove && selected) { selected = false; Changed(nameof(Selected)); selectionChanged(); }
        foreach (var name in new[] { nameof(Entry), nameof(Kind), nameof(Lines), nameof(Parts), nameof(Note), nameof(LockVisibility), nameof(CheckVisibility), nameof(CanSelect), nameof(NoticeGlyph), nameof(NoticeTone), nameof(NoticeHeaderTone), nameof(NoticeTitle), nameof(NoticeName), nameof(PutBackText) }) Changed(name);
    }
}

/// <summary>Something TidyWindow removed earlier, with the button that puts it back.</summary>
public sealed class DebloatRemovedRow(DebloatRemoved removed, DebloatItem? item) : ObservableState
{
    private bool busy;
    public DebloatRemoved Removed { get; } = removed;
    public DebloatItem? Item { get; } = item;
    public string Id => Removed.Id;
    public string Name => Item?.DisplayName() ?? Removed.Name;
    public string Glyph => Item is null ? "" : DebloatRow.GlyphFor(Item);
    /// <summary>The picture the app had in the list before it was removed, while this session still remembers it.</summary>
    public ImageSource? Icon { get; private set; }
    public void SetIcon(ImageSource? image) { Icon = image; Changed(nameof(Icon)); }
    public string Sub => L.Format("debloat.removed_2", ("toLocalTime", Removed.When.ToLocalTime().ToString("d MMM yyyy, h:mm tt", L.Culture))) + (Removed.Note is { Length: > 0 } note ? " · " + note : "");
    public bool Busy { get => busy; set { if (Set(ref busy, value)) Changed(nameof(CanPutBack)); } }
    public bool CanPutBack => !busy && Item is not null;
    public string AutomationName => L.Format("debloat.put_back_2", ("name", Name));
}

public sealed class DebloatViewModel(IDebloatSystem system, IReadOnlyList<DebloatItem> catalog, DebloatManager manager, ActivityLog log, ToastCenter toasts, IconService? iconService = null) : ObservableState, IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private bool stopRequested, removing;
    private readonly IconService icons = iconService ?? IconService.Shared;
    // Where each item's picture came from, kept so that an item that has been removed can still be shown with it for the rest of the session.
    private readonly Dictionary<string, IconQuery> iconQueries = new(StringComparer.OrdinalIgnoreCase);
    private bool listening;
    private bool scanning, scanned, working;
    private string query = "", checkedAt = "", workHeading = "", workCounter = "", workText = L.Get("debloat.removing");
    private DebloatTab tab = DebloatTab.Microsoft;
    private List<DebloatRow> all = [];
    private int notOnThisPc;

    /// <summary>Raised after apps were removed or put back, so pages that list what is installed know their list is out of date.</summary>
    public event Action? AppsChanged;

    /// <summary>The rows of the open tab, already narrowed by the search.</summary>
    public BulkObservableCollection<DebloatRow> Rows { get; } = new();
    public BulkObservableCollection<DebloatRemovedRow> Removed { get; } = new();
    /// <summary>The Removed list as shown: what its search matches. <see cref="Removed"/> keeps everything, so the count and the button that undoes all of it never depend on a search.</summary>
    public BulkObservableCollection<DebloatRemovedRow> ShownRemoved { get; } = new();
    private string removedQuery = "";
    public string RemovedQuery { get => removedQuery; set { if (Set(ref removedQuery, value)) FilterRemoved(); } }
    public Visibility NoRemovedMatchesVisibility => Removed.Count > 0 && ShownRemoved.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    private void FilterRemoved()
    {
        ShownRemoved.Reset(SmartSearch.Rank(Removed.ToList(), removedQuery, x => [new(x.Name, 4), new(x.Sub, 2), .. x.Removed.Families.Select(f => new SearchField(f, 1))], related: false));
        Changed(nameof(NoRemovedMatchesVisibility));
    }
    /// <summary>What has been removed so far in the run in progress, shown as a checklist.</summary>
    public ObservableCollection<string> Progress { get; } = [];

    public bool Scanned => scanned;
    public bool Busy => scanning || working;
    public bool CanScan => !Busy;
    public string ScanLabel => scanning ? L.Get("debloat.checking") : L.Get("common.refresh");
    public string CheckedText => checkedAt;
    public bool ScanOverlay => scanning && all.Count == 0;
    public bool WorkOverlay => working || ScanOverlay;
    public string WorkHeading => working ? workHeading : "";
    public string WorkCounter => working ? workCounter : "";
    public string WorkText => working ? workText : L.Get("debloat.checking_what_is_installed");

    public string MicrosoftCount => Count(DebloatGroup.Microsoft);
    public string PromotedCount => Count(DebloatGroup.Promoted);
    public string AiCount => Count(DebloatGroup.Ai);
    public string ManufacturerCount => Count(DebloatGroup.Manufacturer);
    public string ComponentsCount => Count(DebloatGroup.Components);
    public string RemovedCount => Removed.Count.ToString("N0");
    public bool CanPutAllBack => !Busy && Removed.Any(x => x.Item is not null);
    private string Count(DebloatGroup group) => scanned ? all.Count(x => x.Entry.Item.Group == group).ToString("N0") : "–";

    public int SelectedCount => all.Count(x => x.Selected);
    public bool HasSelection => SelectedCount > 0;
    public bool CanRemove => !Busy && HasSelection;
    /// <summary>While apps are being removed the remove button asks to stop. It stops between apps, never part-way through one, so nothing is left half removed.</summary>
    public bool CanStop => removing && !stopRequested;
    /// <summary>Apps are being removed: the floating bar stays up so Stop is in reach even once nothing is ticked.</summary>
    public bool Removing => removing;
    public bool CanRemoveOrStop => CanRemove || CanStop;
    public string RemoveLabel => removing ? (stopRequested ? L.Get("debloat.stopping") : L.Get("debloat.stop_after_this_one")) : SelectedCount switch { 0 => L.Get("debloat.remove_selected"), 1 => L.Get("debloat.remove_1"), var n => L.Format("debloat.remove_2", ("n", n.ToString("N0", L.Culture))) };
    public bool CanSuggest => !Busy && all.Any(x => x.Entry.Item.Recommended && x.Entry.CanRemove && !x.Selected);

    public string TabNote => tab switch
    {
        DebloatTab.Microsoft => L.Get("debloat.apps_microsoft_installs_for_you_select"),
        DebloatTab.Promoted => L.Get("debloat.games_and_apps_that_windows_installs_and"),
        DebloatTab.Ai => L.Get("debloat.copilot_recall_and_the_ai_helpers_of"),
        DebloatTab.Manufacturer => L.Get("debloat.extras_the_pc_maker_added_some_manage"),
        DebloatTab.Components => L.Get("debloat.parts_of_windows_with_their_own"),
        DebloatTab.Removed => L.Get("debloat.everything_tidywindow_has_removed_is_kept"),
        _ => ""
    };

    /// <summary>The name of the open tab, for the heading in the page's (i) note.</summary>
    public string TabTitle => tab switch
    {
        DebloatTab.Microsoft => L.Get("debloat.microsoft"),
        DebloatTab.Promoted => L.Get("debloat.promoted"),
        DebloatTab.Ai => L.Get("debloat.copilot_recall"),
        DebloatTab.Manufacturer => L.Get("debloat.pc_maker"),
        DebloatTab.Components => L.Get("debloat.components"),
        _ => L.Get("debloat.removed")
    };

    public Visibility ListVisibility => tab == DebloatTab.Removed ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RemovedVisibility => tab == DebloatTab.Removed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => scanned && tab != DebloatTab.Removed && Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoRemovedVisibility => Removed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public EmptyScene Scene => query.Length > 0 ? EmptyScene.Search : EmptyScene.Debloat;
    public string EmptyTitle => query.Length > 0 ? L.Get("debloat.no_matches") : L.Get("debloat.nothing_to_remove_here");
    public string EmptyText => query.Length > 0 ? L.Get("debloat.try_a_different_word") : L.Get("debloat.this_pc_has_none_of_what_this_list_covers");

    public string FooterNote => L.Get("debloat.footer_note") + (notOnThisPc > 0 ? " " + L.Plural("debloat.more_not_on_this_pc", notOnThisPc) : "");

    public string Query { get => query; set { if (Set(ref query, value)) ApplyFilter(); } }
    public DebloatTab Tab { get => tab; set { if (Set(ref tab, value)) ApplyFilter(); } }

    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(CanScan), nameof(CanRemove), nameof(CanStop), nameof(Removing), nameof(CanRemoveOrStop), nameof(RemoveLabel), nameof(CanSuggest), nameof(CanPutAllBack), nameof(ScanLabel), nameof(ScanOverlay), nameof(WorkOverlay), nameof(WorkHeading), nameof(WorkCounter), nameof(WorkText), nameof(EmptyVisibility) }) Changed(name);
    }

    private void SelectionChanged()
    {
        foreach (var name in new[] { nameof(SelectedCount), nameof(HasSelection), nameof(CanRemove), nameof(CanRemoveOrStop), nameof(CanSuggest), nameof(RemoveLabel) }) Changed(name);
    }

    public async Task ScanAsync()
    {
        if (Busy || lifetime.IsCancellationRequested) return;
        scanning = true; Notify();
        try
        {
            var scan = await Task.Run(() => DebloatScan.Run(system, catalog), lifetime.Token);
            var kept = all.Where(x => x.Selected).Select(x => x.Id).ToHashSet();
            // Recall stays installed when it is switched off, and a capability or optional feature that Windows finishes after a restart stays listed until then,
            // so what TidyWindow has already switched off is not offered again.
            var done = manager.History.All().Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            all = scan.Entries.Where(x => !(x.Item.Kind is DebloatKind.Recall or DebloatKind.Capability or DebloatKind.OptionalFeature && done.Contains(x.Id))).Select(x => new DebloatRow(x, SelectionChanged) { Selected = kept.Contains(x.Id), IconQuery = IconQueryFor(x) }).ToList();
            foreach (var row in all)
                if (row.IconQuery is { } query)
                {
                    iconQueries[row.Id] = query;
                    if (icons.TryGet(query, out var cached) && cached is not null) row.SetIcon(cached);
                }
            notOnThisPc = scan.NotOnThisPc;
            scanned = true;
            checkedAt = L.Format("debloat.checked", ("now", DateTime.Now.ToString("h:mm tt", L.Culture)));
            ApplyFilter(keepPosition: true);
            RefreshRemoved();
            foreach (var name in new[] { nameof(FooterNote), nameof(CheckedText) }) Changed(name);
            SelectionChanged();
            log.Write(ActivityLevel.Info, ActivityArea.App, "Apps scan finished", $"{all.Count} removable items found on this PC.");
            if (!listening) { IconService.DarkChanged += ReloadIcons; listening = true; }
            _ = LoadIconsAsync(all);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("debloat-scan", ToastKind.Warning, L.Get("debloat.installed_apps_could_not_be_read"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Apps scan could not finish", ex.Message);
        }
        finally { scanning = false; Notify(); }
    }

    private void ApplyFilter(bool keepPosition = false)
    {
        var group = tab switch { DebloatTab.Microsoft => DebloatGroup.Microsoft, DebloatTab.Promoted => DebloatGroup.Promoted, DebloatTab.Ai => DebloatGroup.Ai, DebloatTab.Manufacturer => DebloatGroup.Manufacturer, _ => DebloatGroup.Components };
        var inTab = tab == DebloatTab.Removed ? [] : all.Where(x => x.Entry.Item.Group == group);
        // What is suggested comes first, then A to Z; a locked row goes last, since there is nothing to do with it.
        // A search then puts the best match first and leaves ties in that order.
        var shown = SmartSearch.Rank(inTab.OrderBy(x => x.Entry.CanRemove ? 0 : 1).ThenByDescending(x => x.Entry.Item.Recommended).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), query, x =>
        {
            var fields = new List<SearchField> { new(x.Name, 4), new(x.Topic, 2), new(x.Kind, 2), new(x.Summary, 1.5) };
            fields.AddRange(x.Entry.Packages.Select(p => new SearchField(p.Name, 1)));
            return fields;
        });
        if (keepPosition) Rows.Sync(shown, x => x.Id); else Rows.Reset(shown);
        foreach (var name in new[]
        {
            nameof(MicrosoftCount), nameof(PromotedCount), nameof(AiCount), nameof(ManufacturerCount), nameof(ComponentsCount), nameof(TabNote), nameof(TabTitle),
            nameof(ListVisibility), nameof(RemovedVisibility), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyText), nameof(Scene)
        }) Changed(name);
    }

    /// <summary>Reads the saved history off the interface thread, then shows it. A newer call wins, so quick revisits never apply stale rows.</summary>
    public void RefreshRemoved() => _ = RefreshRemovedAsync();

    private int removedRefreshes;

    private async Task RefreshRemovedAsync()
    {
        var mine = ++removedRefreshes;
        IReadOnlyList<DebloatRemoved> saved;
        try { saved = await Task.Run(() => manager.History.All()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "The saved changes could not be read", ex.Message);
            return;
        }
        if (mine != removedRefreshes) return;
        // An app TidyWindow found on this PC is not in the catalog; it is rebuilt from what was saved so that it can still be put back after the app was closed.
        var rows = saved.Select(x => new DebloatRemovedRow(x, catalog.FirstOrDefault(c => string.Equals(c.Id, x.Id, StringComparison.OrdinalIgnoreCase)) ?? DebloatDiscovery.ForSaved(x))).ToList();
        foreach (var row in rows)
            if (iconQueries.TryGetValue(row.Id, out var query) && icons.TryGet(query, out var cached) && cached is not null) row.SetIcon(cached);
        Removed.Reset(rows);
        FilterRemoved();
        foreach (var name in new[] { nameof(RemovedCount), nameof(NoRemovedVisibility), nameof(CanPutAllBack) }) Changed(name);
    }

    /// <summary>What to look at to draw an item's picture: a Store app's package, or the program of OneDrive and Edge. See <see cref="IconHints.ForDebloat"/>.</summary>
    public static IconQuery? IconQueryFor(DebloatEntry entry) => IconHints.ForDebloat(entry);

    private void ReloadIcons() => _ = LoadIconsAsync(all, everyRow: true);

    private async Task LoadIconsAsync(IReadOnlyList<DebloatRow> rows, bool everyRow = false)
    {
        try
        {
            await Task.WhenAll(rows.Where(x => x.IconQuery is not null && (everyRow || x.Icon is null)).Select(async row =>
            {
                if (await icons.LoadAsync(row.IconQuery!, lifetime.Token) is { } image) row.SetIcon(image);
            }));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Ticks everything that is suggested: apps nobody misses. Nothing marked Careful is ever ticked.</summary>
    public void SelectSuggested()
    {
        foreach (var row in all.Where(x => x.Entry.Item.Recommended && x.Entry.CanRemove)) row.Selected = true;
    }

    public void ClearSelection()
    {
        foreach (var row in all.Where(x => x.Selected)) row.Selected = false;
    }

    public IReadOnlyList<DebloatRow> Selected() => all.Where(x => x.Selected && x.Entry.CanRemove).ToList();

    /// <summary>What the person is told before they confirm. Names what goes, and spells out what each careful item costs.</summary>
    public static string Warning(IReadOnlyList<DebloatRow> rows)
    {
        var lines = new List<string> { rows.Count == 1 ? L.Format("debloat.will_be_removed_for_every_account_on_this", ("name", rows[0].Name)) : L.Plural("debloat.these_items_will_be_removed_for_every", rows.Count, ("count", rows.Count.ToString("N0", L.Culture))) };
        if (rows.Count > 1) lines.AddRange(rows.Select(x => "• " + x.Name));
        foreach (var careful in rows.Where(x => x.Entry.Item.Risk == DebloatRisk.Careful))
            lines.Add($"{careful.Name}: {careful.Entry.Item.DisplayEffect()}");
        lines.Add(AdminPrompts.WillAsk ? L.Get("debloat.windows_will_ask_for_administrator") : L.Get("debloat.you_can_put_each_item_back_from_the"));
        return string.Join("\n\n", lines);
    }

    /// <summary>Removes the ticked items one after another, showing the run as a checklist. One item that fails does not stop the others.</summary>
    public void Stop() { if (!CanStop) return; stopRequested = true; Notify(); }

    public async Task RemoveSelectedAsync() => await RemoveAsync(Selected());

    public async Task RemoveAsync(IReadOnlyList<DebloatRow> rows)
    {
        if (Busy || rows.Count == 0) return;
        working = true; removing = true; stopRequested = false; Progress.Clear(); workText = L.Get("debloat.removing"); workHeading = ""; workCounter = ""; Notify();
        int done = 0, failed = 0, skipped = 0;
        string? firstError = null;
        var restartFor = new List<string>();
        try
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (stopRequested) { skipped = rows.Count - i; break; }
                var row = rows[i];
                workHeading = row.Name; workCounter = rows.Count > 1 ? L.Format("debloat.of", ("i", i + 1), ("count", rows.Count)) : "";
                workText = row.Entry.Item.Kind switch
                {
                    DebloatKind.Edge => L.Get("debloat.this_can_take_a_few_minutes"),
                    DebloatKind.OneDrive => L.Get("debloat.running_its_uninstaller"),
                    DebloatKind.Capability => L.Get("debloat.removing_the_windows_capability_this_can"),
                    DebloatKind.OptionalFeature => L.Get("debloat.switching_the_windows_feature_off_this"),
                    _ => L.Get("debloat.removing_for_every_account")
                };
                Notify();
                var outcome = await manager.RemoveAsync(row.Entry);
                if (outcome.Ok)
                {
                    done++; Progress.Add(row.Name);
                    // Recall always finishes after a restart; a capability or feature only when Windows said so.
                    if (row.Entry.Item.Kind == DebloatKind.Recall || (row.Entry.Item.Kind is DebloatKind.Capability or DebloatKind.OptionalFeature && outcome.Note?.Contains("Restart", StringComparison.OrdinalIgnoreCase) == true)) restartFor.Add(row.Name);
                    log.Write(ActivityLevel.Success, ActivityArea.App, "Removed", $"{row.Entry.Item.Name}.{(outcome.Note is { } note ? " " + note : "")}");
                }
                else
                {
                    failed++; firstError ??= $"{row.Name}: {outcome.ErrorKey?.Render() ?? outcome.Error}";
                    log.Write(ActivityLevel.Warning, ActivityArea.App, "Could not remove", $"{row.Entry.Item.Name}: {outcome.Error}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            toasts.Show("debloat", ToastKind.Info, L.Get("debloat.administrator_permission_was_declined"), done == 0 ? L.Get("debloat.nothing_was_removed") : L.Format("debloat.removed_before_that", ("done", done)));
            log.Write(ActivityLevel.Info, ActivityArea.App, "Removal stopped", "Administrator permission was declined.");
            failed = -1;
        }
        // Whatever the helper or WinGet threw (a helper Windows would not start, a reply that was not JSON, a timeout) ends as a toast; an unhandled exception here would end the app.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            toasts.Show("debloat", ToastKind.Warning, L.Get("debloat.removal_stopped"), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Removal could not finish", ex.ToString());
            failed = -1;
        }
        finally { working = false; removing = false; stopRequested = false; Notify(); }

        if (failed >= 0)
        {
            if (skipped > 0) toasts.Show("debloat", ToastKind.Info, L.Get("debloat.removal_stopped"), L.Format("debloat.removed_left_as_they_were", ("done", done.ToString("N0", L.Culture)), ("skipped", skipped.ToString("N0", L.Culture))) + (failed > 0 ? L.Format("debloat.could_not_be_removed", ("failed", failed.ToString("N0", L.Culture))) : ""), seconds: 12);
            else if (failed == 0) toasts.Show("debloat", ToastKind.Success, done == 1 ? L.Format("debloat.removed_3", ("name", rows[0].Name)) : L.Plural("debloat.items_removed", done, ("count", done.ToString("N0", L.Culture))), restartFor.Count > 0 ? L.Format("debloat.restart_windows_to_finish_removing", ("value", string.Join(", ", restartFor))) : L.Get("debloat.you_can_put_them_back_from_the_removed"), seconds: 12);
            else toasts.Show("debloat", ToastKind.Warning, L.Format("debloat.removed_could_not_be", ("done", done.ToString("N0", L.Culture)), ("failed", failed.ToString("N0", L.Culture))), ToastCenter.Flat(firstError ?? ""), seconds: 15);
        }
        // One read of the PC settles what is really gone, whatever each step reported.
        AppsChanged?.Invoke();
        await ScanAsync();
    }

    /// <summary>Lets Windows have the item back and installs it again where that is possible.</summary>
    public async Task PutBackAsync(DebloatRemovedRow row)
    {
        if (Busy || row.Item is not { } item) return;
        working = true; row.Busy = true; workHeading = row.Name; workCounter = ""; workText = L.Get("debloat.putting_it_back"); Progress.Clear(); Notify();
        try
        {
            var outcome = await manager.RestoreAsync(item, lifetime.Token);
            if (outcome.Ok && outcome.AllowedOnly)
            {
                // Windows may have it again, but nothing installed it: said plainly, not as "it is back".
                toasts.Show("debloat", ToastKind.Info, L.Format("debloat.is_allowed_again", ("name", row.Name)), outcome.NoteKey?.Render() ?? outcome.Note ?? L.Get("debloat.it_was_not_installed"), seconds: 12);
                log.Write(ActivityLevel.Info, ActivityArea.App, "Allowed again, not installed", $"{row.Removed.Name}.{(outcome.Note is { } note ? " " + note : "")}");
            }
            else if (outcome.Ok)
            {
                toasts.Show("debloat", ToastKind.Success, L.Format("debloat.is_back", ("name", row.Name)), outcome.NoteKey?.Render() ?? outcome.Note ?? L.Get("debloat.installed_again"), seconds: 10);
                log.Write(ActivityLevel.Success, ActivityArea.App, "Put back", $"{row.Removed.Name}.{(outcome.Note is { } note ? " " + note : "")}");
            }
            else
            {
                toasts.Show("debloat", ToastKind.Warning, L.Format("debloat.could_not_be_put_back", ("name", row.Name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("debloat.windows_did_not_accept_it")));
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Could not put back", $"{row.Removed.Name}: {outcome.Error}");
            }
        }
        catch (OperationCanceledException) { toasts.Show("debloat", ToastKind.Info, L.Get("debloat.administrator_permission_was_declined"), L.Get("debloat.nothing_was_changed")); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            toasts.Show("debloat", ToastKind.Warning, L.Format("debloat.could_not_be_put_back", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Could not put back", ex.ToString());
        }
        finally { row.Busy = false; working = false; Notify(); }
        RefreshRemoved();
        AppsChanged?.Invoke();
        await ScanAsync();
    }

    /// <summary>Puts back everything that was removed, one item after another, after a single permission prompt.</summary>
    public async Task PutAllBackAsync()
    {
        var rows = Removed.Where(x => x.Item is not null).ToList();
        if (Busy || rows.Count == 0) return;
        working = true; Progress.Clear(); workText = L.Get("debloat.putting_it_back"); workHeading = ""; workCounter = "";
        foreach (var row in rows) row.Busy = true;
        Notify();
        DebloatRestoreBatch? batch = null;
        var started = 0;
        try
        {
            batch = await manager.RestoreAllAsync(rows.Select(x => x.Item!).ToList(), (item, outcome) =>
            {
                if (outcome is null) { started++; workHeading = item.Name; workCounter = rows.Count > 1 ? L.Format("debloat.of_2", ("started", started), ("count", rows.Count)) : ""; Notify(); }
                else if (outcome.Ok) Progress.Add(item.Name);
            }, lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            toasts.Show("debloat", ToastKind.Warning, L.Get("debloat.putting_things_back_stopped"), ToastCenter.Flat(LocalizableText.Describe(ex)), seconds: 15);
            log.Write(ActivityLevel.Error, ActivityArea.App, "Put everything back could not finish", ex.ToString());
        }
        finally
        {
            foreach (var row in rows) row.Busy = false;
            working = false; Notify();
        }
        if (batch is not null) ReportPutBack(batch, rows.Count);
        RefreshRemoved();
        AppsChanged?.Invoke();
        await ScanAsync();
    }

    private void ReportPutBack(DebloatRestoreBatch batch, int asked)
    {
        var done = batch.Results.Count(x => x.Outcome.Ok);
        var failed = batch.Results.Where(x => !x.Outcome.Ok).ToList();
        var title = L.Plural("debloat.items_put_back", done, ("count", done.ToString("N0", L.Culture)));
        if (batch.Declined) toasts.Show("debloat", ToastKind.Info, L.Get("debloat.administrator_permission_was_declined"), done > 0 ? L.Format("debloat.before_that_the_rest_were_not_changed", ("title", title)) : L.Get("debloat.nothing_was_changed"), seconds: 12);
        else if (failed.Count == 0) toasts.Show("debloat", ToastKind.Success, title, L.Get("debloat.installed_again_where_that_is_possible"), seconds: 10);
        else toasts.Show("debloat", ToastKind.Warning, L.Format("debloat.of_put_back", ("done", done.ToString("N0", L.Culture)), ("asked", asked.ToString("N0", L.Culture))), ToastCenter.Flat(string.Join(" ", failed.Select(x => $"{x.Item.Name}: {x.Outcome.ErrorKey?.Render() ?? x.Outcome.Error}"))), seconds: 15);
        log.Write(failed.Count == 0 && !batch.Declined ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, "Put everything back", $"{done} of {asked}.{(batch.Declined ? " Administrator permission was declined." : "")}{(failed.Count > 0 ? " Not put back: " + string.Join(", ", failed.Select(x => x.Item.Name)) + "." : "")}");
    }

    public void Dispose() { IconService.DarkChanged -= ReloadIcons; lifetime.Cancel(); }
}
