using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public enum StartupTab { Apps, Background, Protected, Changes }
public enum StartupFilter { All, Running, On, Off }

/// <param name="pageBusy">Whether the page is in the middle of a change. Every switch waits for it, so a second flip cannot be lost while the first is still being made.</param>
public sealed class StartupRow(StartupEntry entry, Func<bool>? pageBusy = null) : ObservableState
{
    private StartupEntry current = entry;
    private bool busy, expanded, reverted;
    private ImageSource? icon;
    private IReadOnlyList<DrawerLine>? lines;
    private IReadOnlyList<DrawerPart>? parts;
    private StartupLockRule? rule;
    private StartupLockStatus? lockStatus;

    public StartupEntry Entry => current;
    public string Id => current.Id;
    public string Name => current.Name;
    // Two-way only so the switch stays attached to this value after the person flips it; the change itself is made by the page, and the switch snaps to the real state when this is raised.
    public bool Enabled { get => current.Enabled; set { } }
    public bool CanToggle => current.CanToggle && !busy && pageBusy?.Invoke() != true;
    public bool Busy { get => busy; set { if (Set(ref busy, value)) { Changed(nameof(CanToggle)); Changed(nameof(CanRemove)); Changed(nameof(CanKeepOff)); Changed(nameof(CanStopKeeping)); Changed(nameof(CanResume)); Changed(nameof(CanActOnGroup)); } } }
    public bool CanRemove => current.CanRemove && !busy && pageBusy?.Invoke() != true;
    /// <summary>The page started or finished a change; the switch follows.</summary>
    public void PageBusyChanged() { Changed(nameof(CanToggle)); Changed(nameof(CanRemove)); Changed(nameof(CanKeepOff)); Changed(nameof(CanStopKeeping)); Changed(nameof(CanResume)); Changed(nameof(CanActOnGroup)); }

    // ---- Keep off ----
    public bool KeptOff => rule is not null;
    public bool Paused => rule is not null && lockStatus?.State == StartupLockState.Conflict;
    /// <summary>Offered on a row that is switched off and can be switched, and is not already being kept off.</summary>
    public Visibility KeepOffVisibility => current.CanChange && current.CanToggle && !current.Enabled && rule is null ? Visibility.Visible : Visibility.Collapsed;
    public bool CanKeepOff => KeepOffVisibility == Visibility.Visible && !busy && pageBusy?.Invoke() != true;
    public Visibility StopKeepingVisibility => rule is not null ? Visibility.Visible : Visibility.Collapsed;
    public bool CanStopKeeping => rule is not null && !busy && pageBusy?.Invoke() != true;
    public Visibility KeptBadgeVisibility => rule is not null && !Paused ? Visibility.Visible : Visibility.Collapsed;
    public string KeptBadge => StartupLockText.Badge(lockStatus);
    public string KeptTip => StartupLockText.Tip(lockStatus);
    public Visibility PausedVisibility => Paused ? Visibility.Visible : Visibility.Collapsed;
    public string PausedText => StartupLockText.Conflict(Name, lockStatus, current.Kind) ?? "";
    public string ResumeTip => L.Get(StartupLockText.IsBackground(current.Kind) ? "startup.lock.resume_background_tip" : "startup.close_the_app_or_turn_off_its_built_in");

    // ---- One heading over a maker's paused tasks, carried by the first of them in the list ----
    public string? GroupFolder => Paused ? StartupLockText.GroupFolder(current.Kind, current.Key) : null;
    public IReadOnlyList<string> GroupIds { get; private set; } = [];
    public Visibility GroupVisibility => GroupIds.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    public string GroupTitle => GroupIds.Count > 1 && GroupFolder is { } folder ? StartupLockText.GroupTitle(folder, GroupIds.Count) : "";
    public bool CanActOnGroup => GroupIds.Count > 1 && !busy && pageBusy?.Invoke() != true;
    public void SetGroup(IReadOnlyList<string> ids)
    {
        if (GroupIds.SequenceEqual(ids)) return;
        GroupIds = ids;
        Changed(nameof(GroupVisibility)); Changed(nameof(GroupTitle)); Changed(nameof(CanActOnGroup));
    }
    public bool CanResume => Paused && !busy && pageBusy?.Invoke() != true;
    public string KeepOffName => L.Format("startup.keep_off_2", ("name", Name));
    public string StopKeepingName => L.Format("startup.stop_keeping_off_2", ("name", Name));
    public string ResumeName => L.Format("startup.resume_keeping_off", ("name", Name));

    public void SetLock(StartupLockRule? ruleNow, StartupLockStatus? status)
    {
        rule = ruleNow; lockStatus = ruleNow is null ? null : status;
        foreach (var name in new[]
        {
            nameof(KeptOff), nameof(Paused), nameof(KeepOffVisibility), nameof(CanKeepOff), nameof(StopKeepingVisibility), nameof(CanStopKeeping), nameof(KeptBadgeVisibility), nameof(KeptBadge), nameof(KeptTip),
            nameof(PausedVisibility), nameof(PausedText), nameof(CanResume)
        }) Changed(name);
    }
    /// <summary>TidyWindow turned this off and something since (an app update, Windows) turned it back on.</summary>
    public bool Reverted { get => reverted; set { if (Set(ref reverted, value)) Changed(nameof(RevertedVisibility)); } }
    public Visibility RevertedVisibility => reverted && current.Enabled ? Visibility.Visible : Visibility.Collapsed;
    // Items that are off stay in the list, but step back so the ones that still start are easy to spot.
    public double Dim => current.Enabled ? 1 : 0.7;

    public string Kind => current.Kind switch
    {
        StartupKind.RunKey => L.Get("startup.startup_entry"),
        StartupKind.StartupFolder => L.Get("startup.startup_folder"),
        StartupKind.ScheduledTask => L.Get("startup.scheduled_task"),
        StartupKind.Service => L.Get("startup.background_service"),
        StartupKind.StoreApp => L.Get("startup.store_app"),
        _ => L.Get("startup.windows_setting")
    };
    /// <summary>The line icon beside <see cref="Kind"/>, a name in <see cref="FixIconPaths"/>.</summary>
    public string KindIcon => current.Kind switch
    {
        StartupKind.RunKey => "LogIn",
        StartupKind.StartupFolder => "Folder",
        StartupKind.ScheduledTask => "Clock",
        StartupKind.Service => "Server",
        StartupKind.StoreApp => "ShoppingBag",
        _ => "Sliders"
    };

    // A setting of this user that can be cleared is not Windows' own, so it is not credited to Windows.
    private bool WindowsOwnSetting => current.Kind == StartupKind.WindowsSetting && !current.CanChange;
    public string Publisher => current.Publisher.Length > 0 ? current.Publisher : WindowsOwnSetting ? "Windows" : L.Get("startup.unknown_publisher");
    /// <summary>The whole reason, for the tooltip.</summary>
    public string Note => current.Reason;
    /// <summary>The reason in a few words. An item with no switch shows it where the switch would be, so nobody has to guess.</summary>
    public string Brief => StartupReasons.Brief(current.Reason) ?? FixText.FirstSentence(current.Reason);
    public Visibility BriefVisibility => current.CanToggle ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>Something is wrong with this one: its program is gone, or it looks suspicious. The reason is on hover. An item that is merely Careful has no mark, since turning it off asks first.</summary>
    public Visibility AttentionVisibility => AttentionText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string AttentionText => string.Join("\n", new[]
    {
        current.FileMissing ? L.Get("startup.file_missing_the_program_this_points_to") : "",
        StartupGuard.NeedsChecking(current) ? current.Reason : ""
    }.Where(x => x.Length > 0));
    public Visibility ToggleVisibility => current.CanToggle ? Visibility.Visible : Visibility.Collapsed;
    // Where there is no switch, taking the item out is the only way to stop it, so the button is on the row itself.
    public Visibility InlineRemoveVisibility => current.CanChange && !current.CanToggle && current.CanRemove ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RemoveVisibility => current.CanRemove ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LockVisibility => current.CanChange ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RunningVisibility => current.Running ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Said on the switch itself, since that is what asks for permission. No tooltip at all when it does not.</summary>
    public string? ToggleTip => current.CanChange && current.Scope == StartupScope.Machine ? L.Get("startup.admin_changing_this_needs_administrator") : null;
    public string ToggleHelp => ToggleTip ?? "";
    public Visibility FolderVisibility => RevealPath.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// What "Show in folder" selects: the program, or, when the scan found it gone, the shortcut in the Startup folder that points to it. It is worked out from what the scan already knows,
    /// because this is read for every row as the list is drawn; whether the file is really there is only checked when the person clicks.
    /// </summary>
    public string RevealPath => !current.FileMissing && current.ExePath.Length > 0 ? current.ExePath : current.FolderPath;
    public string RemoveName => L.Format("startup.remove_from_startup_3", ("name", Name));
    public string RemoveWhere => current.Kind switch
    {
        StartupKind.StartupFolder => L.Get("startup.the_startup_folder"),
        StartupKind.ScheduledTask => L.Get("startup.task_scheduler"),
        StartupKind.WindowsSetting => L.Get("startup.your_sign_in_settings_in_the_registry"),
        _ => L.Get("startup.the_registry_list_of_programs_that_start")
    };
    public string AutomationName => L.Format("startup.starts_with_windows", ("name", Name));
    public string DetailsName => L.Format("startup.details_for", ("name", Name));

    public ImageSource? Icon => icon;
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    /// <summary>Shown while the real icon loads, and kept when the item has none: what kind of thing it is.</summary>
    public string Glyph => StartupGlyph.For(current.Kind);
    public IconQuery IconQuery => IconHints.ForStartup(current);

    public bool Expanded => expanded;
    public void ToggleDetails() { expanded = !expanded; Changed(nameof(Expanded)); }

    /// <summary>What the opened row says: whether its maker can be trusted, whether it can go, and when it starts.</summary>
    public IReadOnlyList<DrawerLine> Lines => lines ??= BuildLines();
    /// <summary>The command it runs, by the program's own name; the folder shows when it is pointed at.</summary>
    public IReadOnlyList<DrawerPart> Parts => parts ??= BuildParts();

    // The lines are kept once they are built, so a new language has to build them again.
    protected override void Relocalize() { lines = null; parts = null; base.Relocalize(); }

    private List<DrawerPart> BuildParts()
    {
        if (current.Command.Length == 0) return [];
        var (program, arguments) = IconCommand.Split(current.Command);
        var (name, folder) = DrawerPart.SplitPath(program);
        // A command that is not a program and its arguments (a script, a shell address) is shown as it is.
        return [folder.Length > 0 ? new("Terminal", $"{name} {arguments}".TrimEnd(), "", folder, Copy: current.Command) : new("Terminal", current.Command, Copy: current.Command)];
    }

    private List<DrawerLine> BuildLines()
    {
        static string Label(string label, string text) => L.Format("drawer.label", ("label", label), ("text", text));
        var list = new List<DrawerLine>();
        if (current.Description.Length > 0 && !string.Equals(current.Description, Name, StringComparison.OrdinalIgnoreCase)) list.Add(new("Info", DrawerTone.Muted, "", Label(L.Get("startup.about"), current.Description)));

        // The Store re-signs a package as a whole, and not every helper program inside it carries a signature of its own, so a Store app is vouched for by its package.
        if (current.Kind == StartupKind.StoreApp && current.PublisherFrom == PublisherSource.Package && current.Trust != StartupTrust.Verified)
            list.Add(new("ShieldCheck", DrawerTone.Good, L.Get("startup.line_store"), Label(L.Get("startup.signature"), L.Get("startup.verified_by_its_microsoft_store_package"))));
        else if (current.Trust == StartupTrust.Verified)
            // Only a name read from the signature is what the signature vouches for; any other is just what the program says of itself.
            list.Add(new("ShieldCheck", DrawerTone.Good, current.Publisher.Length == 0 ? L.Get("startup.line_signed")
                : current.PublisherFrom == PublisherSource.Signature ? L.Format("startup.line_signed_by", ("publisher", current.Publisher)) : L.Format("startup.line_signed_listed", ("publisher", current.Publisher)),
                Label(L.Get("startup.signature"), L.Get("startup.signed_and_the_signature_checks_out"))));
        else if (current.Trust == StartupTrust.Unsigned)
            list.Add(new("Shield", DrawerTone.Warn, L.Get("startup.line_unsigned"), Label(L.Get("startup.signature"), L.Get("startup.not_signed"))));
        else if (current.Trust == StartupTrust.Invalid)
            list.Add(new("Shield", DrawerTone.Bad, L.Get("startup.line_bad_signature"), Label(L.Get("startup.signature"), L.Get("startup.the_signature_does_not_check_out"))));
        if (PublisherFact() is { Length: > 0 } publisher) list.Add(new("FileText", DrawerTone.Muted, "", Label(L.Get("common.publisher"), publisher)));

        var (icon, tone) = !current.CanChange ? ("Lock", DrawerTone.Muted) : !current.CanToggle ? ("CircleMinus", DrawerTone.Muted) : !current.Enabled ? ("Power", DrawerTone.Muted)
            : current.Risk == StartupRisk.Careful || AttentionText.Length > 0 ? ("Warning", DrawerTone.Warn) : ("CircleCheck", DrawerTone.Good);
        list.Add(new(icon, tone, Verdict(Brief), Verdict(current.Reason)));

        var forYou = current.Scope == StartupScope.User;
        var starts = !current.Enabled ? "" : current.Kind switch
        {
            StartupKind.Service => L.Get("startup.line_starts_service"),
            StartupKind.ScheduledTask => L.Get("startup.line_starts_task"),
            StartupKind.WindowsSetting => "",
            _ => forYou ? L.Get("startup.line_starts_you") : L.Get("startup.line_starts_all")
        };
        list.Add(new("Clock", DrawerTone.Muted, starts, current.Location.Length > 0 ? Label(L.Get("startup.where"), current.Location) : ""));
        if (current.Kind != StartupKind.StoreApp) list.Add(new("Monitor", DrawerTone.Muted, "", Label(L.Get("startup.applies_to"), forYou ? L.Get("startup.just_you") : L.Get("startup.everyone_who_uses_this_pc"))));
        return list;
    }

    private string Verdict(string text) => !current.CanChange ? L.Format("drawer.locked", ("text", text))
        : !current.CanToggle ? L.Format("startup.line_remove_only", ("text", text))
        : !current.Enabled ? L.Format("drawer.is_off", ("text", text))
        : current.Risk == StartupRisk.Careful || AttentionText.Length > 0 ? L.Format("drawer.care", ("text", text)) : L.Format("drawer.safe", ("text", text));

    // Says where the name came from, so a person can tell a signed company from a guess, and admits it when nothing could name the publisher.
    private string PublisherFact() => WindowsOwnSetting ? "" : current.PublisherFrom switch
    {
        PublisherSource.FileProperties => L.Format("startup.as_the_programs_own_file_details_say", ("publisher", current.Publisher)),
        PublisherSource.Package => L.Format("startup.as_its_store_package_says", ("publisher", current.Publisher)),
        PublisherSource.Signature => L.Format("startup.who_signed_the_program", ("publisher", current.Publisher)),
        PublisherSource.InstalledApp => L.Format("startup.as_listed_in_installed_apps", ("publisher", current.Publisher)),
        PublisherSource.TaskAuthor => L.Format("startup.as_named_by_the_scheduled_task", ("publisher", current.Publisher)),
        _ => L.Get("startup.not_named_by_the_program_its_signature")
    };

    public void Update(StartupEntry updated)
    {
        current = updated;
        // An open drawer rebuilds itself when the lines are raised, so they are only raised when one of them differs.
        var (oldLines, oldParts) = (lines, parts);
        lines = null; parts = null;
        if (oldLines is not null && oldLines.SequenceEqual(BuildLines())) lines = oldLines; else Changed(nameof(Lines));
        if (oldParts is not null && oldParts.SequenceEqual(BuildParts())) parts = oldParts; else Changed(nameof(Parts));
        foreach (var name in new[]
        {
            nameof(Enabled), nameof(Entry), nameof(Name), nameof(Publisher), nameof(Kind), nameof(KindIcon), nameof(Note), nameof(Brief), nameof(BriefVisibility), nameof(RunningVisibility), nameof(CanToggle), nameof(CanRemove), nameof(Dim),
            nameof(RevealPath), nameof(FolderVisibility), nameof(AttentionVisibility), nameof(AttentionText), nameof(ToggleVisibility), nameof(InlineRemoveVisibility), nameof(RemoveVisibility),
            nameof(LockVisibility), nameof(ToggleTip), nameof(ToggleHelp), nameof(RevertedVisibility), nameof(KeepOffVisibility), nameof(CanKeepOff)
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
    public void PageBusyChanged() { Changed(nameof(CanTurnBackOn)); Changed(nameof(CanKeepOff)); Changed(nameof(CanResume)); }
    public string Name => Change.Name;
    public string When => Change.When.ToLocalTime().ToString("d MMM yyyy, h:mm tt");
    public string Kind => Change.Kind switch
    {
        StartupKind.ScheduledTask => L.Get("startup.scheduled_task"),
        StartupKind.Service => L.Get("startup.background_service"),
        StartupKind.StoreApp => L.Get("startup.microsoft_store_app"),
        StartupKind.StartupFolder => L.Get("startup.startup_folder"),
        StartupKind.WindowsSetting => L.Get("startup.windows_setting"),
        _ => L.Get("startup.startup_entry")
    };
    public string Sub => $"{Kind} · {(Change.Removed ? L.Get("startup.removed_2") : L.Get("startup.turned_off_2"))} {When}";
    public ImageSource? Icon => icon;
    public void SetIcon(ImageSource? image) { icon = image; Changed(nameof(Icon)); }
    public string Glyph => StartupGlyph.For(Change.Kind);
    public string ActionText => Change.Removed ? L.Get("startup.put_back") : L.Get("startup.turn_back_on");
    public string ActionTip => Change.Removed ? L.Get("startup.put_this_back_where_it_was_so_it_starts") : L.Get("startup.start_this_with_windows_again");
    public string AutomationName => Change.Removed ? L.Format("startup.put_back_2", ("name", Name)) : L.Format("startup.turn_back_on_2", ("name", Name));

    // ---- Keep off ----
    private StartupLockRule? rule;
    private StartupLockStatus? lockStatus;
    public bool KeptOff => rule is not null;
    public bool Paused => rule is not null && lockStatus?.State == StartupLockState.Conflict;
    /// <summary>A removed item can be kept removed when it came from a Run key or a Startup folder; an item that is only switched off can be kept off unless it is a sign-in setting.</summary>
    private bool Keepable => Change.Removed ? Change.Vault is { Kind: StartupKind.RunKey or StartupKind.StartupFolder } : Change.Kind != StartupKind.WindowsSetting;
    public Visibility KeepOffVisibility => Keepable && rule is null ? Visibility.Visible : Visibility.Collapsed;
    public bool CanKeepOff => KeepOffVisibility == Visibility.Visible && pageBusy?.Invoke() != true;
    public Visibility KeptBadgeVisibility => rule is not null && !Paused ? Visibility.Visible : Visibility.Collapsed;
    public string KeptBadge => StartupLockText.Badge(lockStatus);
    public string KeptTip => StartupLockText.Tip(lockStatus);
    public Visibility PausedVisibility => Paused ? Visibility.Visible : Visibility.Collapsed;
    public string PausedText => StartupLockText.Conflict(Name, lockStatus, Change.Kind) ?? "";
    public string ResumeTip => L.Get(StartupLockText.IsBackground(Change.Kind) ? "startup.lock.resume_background_tip" : "startup.close_the_app_or_turn_off_its_built_in");
    public bool CanResume => Paused && pageBusy?.Invoke() != true;
    public string KeepOffText => Change.Removed ? L.Get("startup.keep_removed") : L.Get("startup.keep_off");
    public string KeepOffTip => Change.Removed ? L.Get("startup.if_it_comes_back_take_it_out_again") : L.Get("startup.if_it_switches_itself_back_on_switch_it");
    public string KeepOffName => L.Format("startup.keep_off_2", ("name", Name));
    public string ResumeName => L.Format("startup.resume_keeping_off", ("name", Name));

    public void SetLock(StartupLockRule? ruleNow, StartupLockStatus? status)
    {
        rule = ruleNow; lockStatus = ruleNow is null ? null : status;
        foreach (var name in new[] { nameof(KeptOff), nameof(Paused), nameof(KeepOffVisibility), nameof(CanKeepOff), nameof(KeptBadgeVisibility), nameof(KeptBadge), nameof(KeptTip), nameof(PausedVisibility), nameof(PausedText), nameof(CanResume) }) Changed(name);
    }
}

public sealed class StartupViewModel(IStartupSystem system, StartupService service, ActivityLog log, ToastCenter toasts, IconService? iconService = null,
    IStartupAppCatalog? appCatalog = null, Func<IReadOnlyList<string>, Task<string?>>? pickFile = null, Func<Task<string?>>? pickFolder = null, IProcessMonitor? processMonitor = null) : ObservableState, IDisposable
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
    private string query = "", checkedAt = "";
    private StartupTab tab = StartupTab.Apps;
    private StartupFilter filter = StartupFilter.All;
    private IReadOnlyList<StartupRow> all = [];
    private int hiddenTasks, hiddenServices;
    // The open page watches the places startup items live in, and the delayed re-check after a switch-off catches an app that flips itself straight back on.
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    private readonly Dictionary<string, CancellationTokenSource> verifying = new(StringComparer.OrdinalIgnoreCase);
    private StartupLiveWatcher? watcher;
    private bool pageActive, liveDirty, liveRunning;
    // While the page shows, what is running is followed live: processes by the shared monitor, services by Windows' own change notifications.
    private IDisposable? processSubscription;
    private ServiceStatusWatcher? serviceWatcher;
    private readonly HashSet<string> pausedShown = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, (StartupLockRule Rule, StartupLockStatus Status)> locks = new Dictionary<string, (StartupLockRule, StartupLockStatus)>();

    /// <summary>How long after a switch-off the item is read again. Long enough for a running app to notice and switch itself back on.</summary>
    public TimeSpan VerifyDelay { get; init; } = TimeSpan.FromSeconds(2.5);

    /// <summary>The rows of the open tab, already narrowed by the search and the On/Off filter.</summary>
    public BulkObservableCollection<StartupRow> Rows { get; } = new();
    public BulkObservableCollection<ChangeRow> Changes { get; } = new();
    /// <summary>The Turned off list as shown: what its search matches. <see cref="Changes"/> keeps everything, so the count and "Turn everything back on" never depend on a search.</summary>
    public BulkObservableCollection<ChangeRow> ShownChanges { get; } = new();
    private string changesQuery = "";
    public string ChangesQuery { get => changesQuery; set { if (Set(ref changesQuery, value)) FilterChanges(); } }
    public Visibility NoChangeMatchesVisibility => Changes.Count > 0 && ShownChanges.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    private void FilterChanges()
    {
        ShownChanges.Reset(SmartSearch.Rank(Changes.ToList(), changesQuery, x => [new(x.Name, 4), new(x.Sub, 2)], related: false));
        Changed(nameof(NoChangeMatchesVisibility));
    }

    public bool Scanned => scanned;
    public bool Busy => scanning || working;
    public bool CanScan => !Busy;
    public bool CanAddItem => !Busy && scanned;
    public bool CanRestore => !Busy && Changes.Count > 0;
    public string ScanLabel => scanning ? L.Get("startup.checking") : L.Get("common.refresh");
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
    public EmptyScene Scene => query.Length > 0 ? EmptyScene.Search : EmptyScene.Startup;
    public string EmptyTitle => query.Length > 0 ? L.Get("startup.no_matches") : filter switch { StartupFilter.Running => L.Get("startup.nothing_is_running"), StartupFilter.On => L.Get("startup.nothing_is_turned_on"), StartupFilter.Off => L.Get("startup.nothing_is_turned_off"), _ => tab == StartupTab.Background ? L.Get("startup.no_background_items") : L.Get("startup.nothing_starts_here") };
    public string EmptyText => query.Length > 0 ? L.Get("startup.try_a_different_name_publisher_or_part_of") : filter switch
    {
        StartupFilter.Running => L.Get("startup.none_of_the_items_in_this_list_is_running"),
        StartupFilter.On => L.Get("startup.everything_in_this_list_is_already"),
        StartupFilter.Off => L.Get("startup.everything_in_this_list_still_starts_with"),
        _ => tab == StartupTab.Background ? L.Get("startup.no_scheduled_tasks_or_services_from_other") : L.Get("startup.no_apps_start_with_windows")
    };
    public string TabNote => tab switch
    {
        StartupTab.Apps => L.Get("startup.programs_that_open_when_you_sign_in_to_2"),
        StartupTab.Background => L.Get("startup.scheduled_tasks_and_services_from_other_2"),
        StartupTab.Protected => L.Get("startup.windows_and_security_software_shown_so_2"),
        _ => L.Get("startup.everything_tidywindow_has_turned_off_or")
    };

    /// <summary>The name of the open tab, for the heading in the page's (i) note.</summary>
    public string TabTitle => tab switch
    {
        StartupTab.Apps => L.Get("startup.apps"),
        StartupTab.Background => L.Get("startup.background"),
        StartupTab.Protected => L.Get("startup.protected"),
        _ => L.Get("startup.turned_off")
    };

    public string HiddenNote => L.Format("startup.these_belong_to_windows_or_to_security", ("hiddenTasks", hiddenTasks.ToString("N0", L.Culture)), ("hiddenServices", hiddenServices.ToString("N0", L.Culture)));

    // Switched on, can be switched, and nothing but start-up time is at stake. A Careful item is never part of this.
    private static bool IsSafe(StartupRow row) => row.Entry.Enabled && row.Entry.CanToggle && row.Entry.Risk == StartupRisk.Optional;

    // Turned off by TidyWindow earlier and switched back on since, such as by an app's update. Only those that can be switched again are offered.
    private IReadOnlyList<StartupRow> RevertedRows => all.Where(x => x.Reverted && x.Entry.Enabled && x.Entry.CanToggle).ToList();
    public int RevertedCount => RevertedRows.Count;
    public Visibility RevertedVisibility => RevertedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string RevertedTitle => L.Plural("startup.items_turned_themselves_back_on", RevertedCount, ("count", RevertedCount.ToString("N0", L.Culture)));
    public bool CanTurnOffAgain => !Busy && RevertedCount > 0;
    /// <summary>"Turn off & keep off" is offered wherever "Turn off again" is, once this build has a watcher to keep things off with.</summary>
    public bool CanKeepOffAgain => CanTurnOffAgain && Locks is not null;
    public Visibility KeepOffAgainVisibility => Locks is not null ? Visibility.Visible : Visibility.Collapsed;

    // Rules paused by the circuit breaker because the app kept turning itself back on. Surfaced via a compact critical warning button in the page header (and opened in a pop-up) so it stays clutter-free across every tab.
    public sealed record ConflictItem(string Id, string Name, string Kind, string Detail, int BlockedCount, bool Running);

    private IReadOnlyList<(StartupLockRule Rule, StartupLockStatus Status)> ConflictLocks =>
        locks.Values.Where(x => x.Status.State == StartupLockState.Conflict).OrderBy(x => x.Rule.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    public int ConflictCount => ConflictLocks.Count;
    public Visibility ConflictVisibility => ConflictCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ConflictButtonName => L.Plural("startup.startup_conflicts_open_details", ConflictCount, ("count", ConflictCount.ToString("N0", L.Culture)));
    public string ConflictTitle => StartupLockText.ConflictBannerTitle(ConflictLocks.Select(x => x.Rule.Name).ToList());
    public string ConflictButtonTip => ConflictCount == 0 ? "" : L.Format("startup.click_to_review", ("conflictTitle", ConflictTitle));
    public string ConflictNote => StartupLockText.ConflictBannerNote(ConflictCount, ConflictLocks.All(x => StartupLockText.IsBackground(x.Rule.Kind)));
    public string ConflictResumeLabel => ConflictCount == 1 ? L.Get("startup.resume") : L.Get("startup.resume_all");
    public bool CanResumeConflicts => !Busy && ConflictCount > 0 && Locks is not null;

    /// <summary>Every conflicting item ready for the header pop-up, with live Running status when the row is in the current scan.</summary>
    public IReadOnlyList<ConflictItem> ConflictItems => ConflictLocks.Select(x =>
    {
        var row = all.FirstOrDefault(r => string.Equals(r.Id, x.Rule.Id, StringComparison.OrdinalIgnoreCase));
        var kind = x.Rule.Kind switch
        {
            StartupKind.ScheduledTask => L.Get("startup.scheduled_task"),
            StartupKind.Service => L.Get("startup.background_service"),
            StartupKind.StoreApp => L.Get("startup.microsoft_store_app"),
            StartupKind.StartupFolder => L.Get("startup.startup_folder"),
            StartupKind.WindowsSetting => L.Get("startup.windows_setting"),
            _ => L.Get("startup.startup_entry")
        };
        var running = row?.Entry.Running ?? x.Status.RunningWhenPaused;
        var detail = StartupLockText.Conflict(x.Rule.Name, x.Status, x.Rule.Kind) ?? "";
        return new ConflictItem(x.Rule.Id, x.Rule.Name, kind, detail, x.Status.BlockedCount, running);
    }).ToList();
    public IReadOnlyList<StartupRow> SafeRows => tab is StartupTab.Apps or StartupTab.Background
        ? (tab == StartupTab.Apps ? Apps() : Background()).Where(IsSafe).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
        : [];
    public string SafeLabel => SafeRows.Count > 0 ? L.Format("startup.turn_off_safe_items_2", ("count", SafeRows.Count.ToString("N0", L.Culture))) : L.Get("startup.turn_off_safe_items");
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
        foreach (var name in new[] { nameof(Busy), nameof(CanScan), nameof(CanAddItem), nameof(CanRestore), nameof(CanTurnOffAgain), nameof(CanKeepOffAgain), nameof(CanResumeConflicts), nameof(CanTurnOffSafe), nameof(ScanLabel), nameof(ScanOverlay), nameof(EmptyVisibility) }) Changed(name);
        foreach (var row in all) row.PageBusyChanged();
        foreach (var change in Changes) change.PageBusyChanged();
        // What the watcher saw while a change was being made is looked at now.
        if (!Busy && liveDirty && pageActive) { liveDirty = false; _ = RefreshLiveAsync(); }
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
            var (scan, kept, problem, keeping) = await Task.Run(() =>
            {
                var saved = service.History.All();
                var services = saved.Where(x => x.Kind == StartupKind.Service).Select(x => x.Id.Split('|')[^1]).ToList();
                var found = StartupScan.Run(system, services);
                var keeping = ReadLocks();
                // Anything gone from this PC no longer counts as turned off by TidyWindow. An item that was removed is expected to be gone; if it is back (put back by hand or reinstalled),
                // the saved copy is no longer needed. An item turned off that is on again (an app's update, Windows) is kept, and pointed out, so it can be turned off again.
                var drop = new List<string>();
                foreach (var change in saved)
                {
                    var present = found.Entries.FirstOrDefault(x => string.Equals(x.Id, change.Id, StringComparison.OrdinalIgnoreCase));
                    // An item that is being kept removed is expected to turn up again, and its saved copy is what a later put-back uses.
                    if (keeping.TryGetValue(change.Id, out var keptRule) && keptRule.Rule.KeepRemoved) continue;
                    if (change.Removed ? present is not null : present is null) drop.Add(change.Id);
                }
                string? trouble = null;
                try { service.History.RemoveMany(drop); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { trouble = ex.Message; }
                return (found, saved.Where(x => !drop.Contains(x.Id)).GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase), trouble, keeping);
            }, lifetime.Token);
            if (problem is not null) log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup history could not be tidied", problem);
            locks = keeping;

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
            checkedAt = L.Format("startup.checked", ("now", DateTime.Now.ToString("h:mm tt", L.Culture)));
            ApplyLocks();
            ApplyFilter(keepPosition: true);
            RefreshChanges();
            if (pageActive) StartWatching();
            foreach (var name in new[] { nameof(HiddenNote), nameof(CheckedText) }) Changed(name);
            if (!listening) { IconService.DarkChanged += ReloadIcons; listening = true; }
            _ = LoadIconsAsync(all);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup scan finished", $"{scan.Entries.Count} items; {scan.Entries.Count(x => x.CanChange && x.Enabled)} can be turned off.");
            ShowReverted(all.Where(x => x.Reverted && x.Entry.Enabled).ToList());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            toasts.Show("startup-scan", ToastKind.Warning, L.Get("startup.startup_could_not_be_read"), ToastCenter.Flat(LocalizableText.Describe(ex)));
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
            x => [new(x.Name, 4), new(x.Publisher, 2), new(x.Kind, 2), new(x.Entry.Command, 1)], related: false);
        shown = Grouped(shown);
        if (keepPosition) Rows.Sync(shown, x => x.Id); else Rows.Reset(shown);
        foreach (var name in new[]
        {
            nameof(AppsCount), nameof(BackgroundCount), nameof(ProtectedCount), nameof(TabNote), nameof(TabTitle),
            nameof(ListVisibility), nameof(ChangesVisibility), nameof(ProtectedNoteVisibility), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyText), nameof(Scene),
            nameof(RevertedCount), nameof(RevertedVisibility), nameof(RevertedTitle), nameof(CanTurnOffAgain), nameof(CanKeepOffAgain), nameof(SafeLabel), nameof(CanTurnOffSafe), nameof(SafeVisibility)
        }) Changed(name);
    }

    // Paused tasks from one folder are pulled together where the first of them falls, and that one carries the heading.
    private List<StartupRow> Grouped(IReadOnlyList<StartupRow> shown)
    {
        var groups = shown.Where(x => x.GroupFolder is not null).GroupBy(x => x.GroupFolder!, StringComparer.OrdinalIgnoreCase)
            .Where(x => x.Count() > 1).ToDictionary(x => x.Key, x => x.ToList(), StringComparer.OrdinalIgnoreCase);
        var ordered = new List<StartupRow>(shown.Count);
        var heads = new Dictionary<StartupRow, IReadOnlyList<string>>();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in shown)
        {
            if (row.GroupFolder is not { } folder || !groups.TryGetValue(folder, out var members)) { ordered.Add(row); continue; }
            if (!placed.Add(folder)) continue;
            heads[row] = members.Select(x => x.Id).ToList();
            ordered.AddRange(members);
        }
        foreach (var row in all) row.SetGroup(heads.GetValueOrDefault(row) ?? []);
        return ordered;
    }

    private void ShowReverted(IReadOnlyList<StartupRow> back)
    {
        if (back.Count == 0) return;
        var title = back.Count == 1 ? L.Format("startup.turned_itself_back_on", ("name", back[0].Name)) : L.Plural("startup.items_turned_themselves_back_on_2", back.Count);
        const string why = "Something, such as an app update or Windows, switched them back on.";
        if (RevertedRows.Count > 0) toasts.Show("startup-reverted", ToastKind.Info, title, why, L.Get("startup.turn_off_again"), TurnOffAgainAsync, 12, L.Get("startup.turn_off_keep_off"), TurnOffAndKeepOffAsync);
        else toasts.Show("startup-reverted", ToastKind.Info, title, why, seconds: 12);
    }

    /// <summary>Reads the saved history off the interface thread, then shows it. A newer call wins, so quick revisits never apply stale rows.</summary>
    public void RefreshChanges() => _ = RefreshChangesAsync();

    private int changeRefreshes;

    private async Task RefreshChangesAsync()
    {
        var mine = ++changeRefreshes;
        IReadOnlyList<StartupChange> saved;
        IReadOnlyDictionary<string, (StartupLockRule Rule, StartupLockStatus Status)> held;
        try { (saved, held) = await Task.Run(() => (service.History.All(), ReadLocks())); }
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
        FilterChanges();
        locks = held;
        ApplyLocks();
        foreach (var name in new[] { nameof(ChangesCount), nameof(NoChangesVisibility), nameof(CanRestore) }) Changed(name);
    }

    // ---- Keep off ----

    /// <summary>"Keep off", or null where this build has no watcher to keep things off with.</summary>
    private StartupLockService? Locks => service.Locks;

    private IReadOnlyDictionary<string, (StartupLockRule Rule, StartupLockStatus Status)> ReadLocks()
    {
        var none = new Dictionary<string, (StartupLockRule, StartupLockStatus)>(StringComparer.OrdinalIgnoreCase);
        if (Locks is not { } keeper) return none;
        try { foreach (var (rule, status) in keeper.Snapshot()) none[rule.Id] = (rule, status); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Keep off could not be read", ex.Message); }
        return none;
    }

    // Marks every row and Turned off entry that has a rule, and says once (in the log and a message) when a rule is paused because an app will not stay off.
    private void ApplyLocks()
    {
        foreach (var row in all)
        {
            if (locks.TryGetValue(row.Id, out var held)) row.SetLock(held.Rule, held.Status);
            else row.SetLock(null, null);
        }
        foreach (var change in Changes)
        {
            if (locks.TryGetValue(change.Change.Id, out var held)) change.SetLock(held.Rule, held.Status);
            else change.SetLock(null, null);
        }
        foreach (var (id, held) in locks)
        {
            if (held.Status.State != StartupLockState.Conflict) { pausedShown.Remove(id); continue; }
            if (!pausedShown.Add(id)) continue;
            var text = StartupLockText.Conflict(held.Rule.Name, held.Status, held.Rule.Kind) ?? "";
            var targetId = id;
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Keep off paused", $"{held.Rule.Name}: {StartupLockText.ConflictForLog(held.Rule.Name, held.Status, held.Rule.Kind)} Blocked {held.Status.BlockedCount:N0} times in all.");
            toasts.Show("startup-paused", ToastKind.Warning, L.Format("startup.keeps_turning_itself_back_on", ("name", held.Rule.Name)), text, L.Get("startup.show"), () => { ShowConflict(targetId); return Task.CompletedTask; }, 20);
        }
        foreach (var name in new[] { nameof(ConflictCount), nameof(ConflictVisibility), nameof(ConflictButtonName), nameof(ConflictTitle), nameof(ConflictButtonTip), nameof(ConflictNote), nameof(ConflictResumeLabel), nameof(CanResumeConflicts) }) Changed(name);
        if (scanned) ApplyFilter(keepPosition: true);
    }

    private async Task RefreshLocksAsync()
    {
        try { locks = await Task.Run(ReadLocks); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        ApplyLocks();
        Changed(nameof(CanTurnOffAgain));
    }

    /// <summary>Keeps an item that is switched off from being switched back on. Asks for administrator permission only for a Windows-wide item.</summary>
    public async Task<bool> KeepOffAsync(StartupRow row)
    {
        if (Busy || Locks is null) return false;
        working = true; row.Busy = true; Notify();
        var kept = false;
        // The kept-off state is applied before anything is enabled again, or the old buttons come back for a moment.
        try { kept = await KeepOffCoreAsync(row.Entry, row.Name, toast: true); await RefreshLocksAsync(); }
        finally { row.Busy = false; working = false; Notify(); }
        return kept;
    }

    /// <summary>The same from the Turned off list: an item taken out of startup is kept removed, one that is only switched off is kept off.</summary>
    public async Task<bool> KeepOffAsync(ChangeRow change)
    {
        if (Busy || Locks is not { } keeper) return false;
        if (!change.Change.Removed)
        {
            if (all.FirstOrDefault(x => string.Equals(x.Id, change.Change.Id, StringComparison.OrdinalIgnoreCase)) is { } known) return await KeepOffAsync(known);
            StartupEntry? found;
            try { found = await Task.Run(() => StartupScan.Find(system, change.Change.Id)); }
            catch (Exception ex) { toasts.Show("startup", ToastKind.Warning, L.Get("startup.couldnt_keep_it_off"), ToastCenter.Flat(LocalizableText.Describe(ex)) + "\n\n" + change.Name); log.Write(ActivityLevel.Error, ActivityArea.App, "Startup item could not be looked up", Detail(ex)); return false; }
            if (found is null) { toasts.Show("startup", ToastKind.Info, L.Format("startup.is_no_longer_on_this_pc", ("name", change.Name)), L.Get("startup.there_is_nothing_to_keep_off")); return false; }
            return await KeepOffAsync(AddOrUpdate(found));
        }
        working = true; Notify();
        var kept = false;
        try
        {
            var outcome = await keeper.KeepRemovedAsync(change.Change);
            kept = ReportKept(outcome, change.Name, removed: true);
            await RefreshLocksAsync();
        }
        catch (OperationCanceledException) { Declined(); }
        catch (Exception ex) { Failed(change.Name, ex); }
        finally { working = false; Notify(); }
        return kept;
    }

    private async Task<bool> KeepOffCoreAsync(StartupEntry entry, string name, bool toast = false)
    {
        try
        {
            var outcome = await Locks!.KeepOffAsync(entry);
            return ReportKept(outcome, name, removed: false, quiet: !toast);
        }
        catch (OperationCanceledException) { Declined(); return false; }
        catch (Exception ex) { Failed(name, ex); return false; }
    }

    private bool ReportKept(StartupOutcome outcome, string name, bool removed, bool quiet = false)
    {
        if (outcome.Ok)
        {
            if (!quiet) toasts.Show("startup-keep", ToastKind.Success, removed ? L.Format("startup.will_be_kept_removed", ("name", name)) : L.Format("startup.will_be_kept_off", ("name", name)), L.Get("startup.if_it_comes_back_or_switches_itself_back"), seconds: 10);
            log.Write(ActivityLevel.Success, ActivityArea.App, "Startup item kept off", name);
            return true;
        }
        var why = outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("startup.windows_did_not_accept_the_change");
        toasts.Show("startup-keep", outcome.Lock?.State == StartupLockState.UnsupportedInstall ? ToastKind.Info : ToastKind.Warning, L.Get("startup.couldnt_keep_it_off"), ToastCenter.Flat(why) + "\n\n" + name, seconds: 15);
        log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be kept off", $"{name}: {outcome.Lock?.Note ?? outcome.Error ?? "Windows did not accept the change."}");
        return false;
    }

    private void Declined()
    {
        toasts.Show("startup", ToastKind.Info, L.Get("startup.administrator_permission_was_declined"), L.Get("startup.nothing_was_changed"));
        log.Write(ActivityLevel.Info, ActivityArea.App, "Startup change stopped", "Administrator permission was declined.");
    }

    private void Failed(string name, Exception ex, string action = "kept off")
    {
        toasts.Show("startup-keep", ToastKind.Warning, L.Format("startup.could_not_be", ("name", name), ("action", ActionWords(action))), ToastCenter.Flat(LocalizableText.Describe(ex)));
        log.Write(ActivityLevel.Error, ActivityArea.App, $"Startup item could not be {action}", Detail(ex));
    }

    // The log keeps the English word; the toast says it in the language on screen.
    private static string ActionWords(string action) => action switch { "released" => L.Get("startup.released"), "resumed" => L.Get("startup.resumed"), _ => L.Get("startup.kept_off") };

    /// <summary>Stops keeping an item off. It stays as it is now (off or removed); the person can turn it back on whenever they like.</summary>
    public async Task<bool> StopKeepingOffAsync(string id, string name)
    {
        if (Busy || Locks is not { } keeper) return false;
        working = true; Notify();
        var done = false;
        try
        {
            var outcome = await keeper.ClearAsync(id);
            done = outcome.Ok;
            if (done) toasts.Show("startup-keep", ToastKind.Success, L.Format("startup.is_no_longer_kept_off", ("name", name)), L.Get("startup.it_stays_as_it_is_now_you_can_turn_it"), seconds: 8);
            else toasts.Show("startup-keep", ToastKind.Warning, L.Format("startup.could_not_be_released", ("name", name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("startup.windows_did_not_accept_the_change")));
        }
        catch (OperationCanceledException) { Declined(); }
        catch (Exception ex) { Failed(name, ex, "released"); }
        finally { working = false; Notify(); await RefreshLocksAsync(); }
        return done;
    }

    /// <summary>Moves to the tab and clears any search or filter that would hide a conflicting item.</summary>
    public void ShowFirstConflict()
    {
        if (ConflictLocks.FirstOrDefault() is { Rule: { } rule }) ShowConflict(rule.Id);
    }

    /// <summary>Moves straight to one conflicting item (either its live row or its Turned off entry for a kept-removed item).</summary>
    public void ShowConflict(string id)
    {
        if (all.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) is { } row)
        {
            var target = !row.Entry.CanChange ? StartupTab.Protected
                : row.Entry.Kind is StartupKind.ScheduledTask or StartupKind.Service ? StartupTab.Background
                : StartupTab.Apps;
            if (query.Length > 0) Query = "";
            if (filter != StartupFilter.All) Filter = StartupFilter.All;
            Tab = target;
            return;
        }
        if (Changes.Any(x => string.Equals(x.Change.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            ChangesQuery = "";
            Tab = StartupTab.Changes;
        }
    }

    /// <summary>Starts keeping an item off again after TidyWindow paused because it kept coming back. The count of how often it came back starts from nothing.</summary>
    public Task<bool> ResumeAsync(StartupRow row) => ResumeByIdAsync(row.Id, row.Name, row);

    /// <summary>Starts keeping a removed or turned-off item off again from the Turned off tab.</summary>
    public Task<bool> ResumeAsync(ChangeRow change) => ResumeByIdAsync(change.Change.Id, change.Name, all.FirstOrDefault(x => string.Equals(x.Id, change.Change.Id, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Starts keeping one conflicting item off again from the conflicts pop-up.</summary>
    public Task<bool> ResumeByIdAsync(string id, string name) => ResumeByIdAsync(id, name, all.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)));

    private async Task<bool> ResumeByIdAsync(string id, string name, StartupRow? row)
    {
        if (Busy || Locks is not { } keeper) return false;
        working = true; if (row is not null) row.Busy = true; Notify();
        var done = false;
        try
        {
            var outcome = await keeper.ResumeAsync(id);
            done = outcome.Ok;
            if (done) { pausedShown.Remove(id); toasts.Show("startup-keep", ToastKind.Success, L.Format("startup.keeping_off_again", ("name", name)), seconds: 8); }
            else toasts.Show("startup-keep", ToastKind.Warning, L.Format("startup.could_not_be_resumed", ("name", name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("startup.windows_did_not_accept_the_change")));
            log.Write(done ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, done ? "Keep off resumed" : "Keep off could not be resumed", $"{name}: {outcome.Error}".TrimEnd(' ', ':'));
        }
        catch (OperationCanceledException) { Declined(); }
        catch (Exception ex) { Failed(name, ex, "resumed"); }
        finally { if (row is not null) row.Busy = false; working = false; Notify(); await RefreshLocksAsync(); }
        return done;
    }

    /// <summary>Stops keeping every item of one group off. Ends at the first that is refused or declined.</summary>
    public async Task StopKeepingGroupAsync(IReadOnlyList<string> ids, string folder)
    {
        var rules = ConflictLocks.Where(x => ids.Contains(x.Rule.Id, StringComparer.OrdinalIgnoreCase)).Select(x => x.Rule).ToList();
        foreach (var rule in rules)
            if (!await StopKeepingOffAsync(rule.Id, rule.Name)) return;
        toasts.Show("startup-keep", ToastKind.Success, L.Format("startup.is_no_longer_kept_off", ("name", folder[(folder.LastIndexOf('\\') + 1)..])), L.Get("startup.it_stays_as_it_is_now_you_can_turn_it"), seconds: 8);
    }

    /// <summary>Resumes every paused Keep-off rule in one go, or only those with the given ids.</summary>
    public async Task ResumeAllConflictsAsync(IReadOnlyList<string>? only = null)
    {
        var paused = only is null ? ConflictLocks : ConflictLocks.Where(x => only.Contains(x.Rule.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        if (Busy || Locks is not { } keeper || paused.Count == 0) return;
        if (paused.Count == 1) { await ResumeByIdAsync(paused[0].Rule.Id, paused[0].Rule.Name, all.FirstOrDefault(x => string.Equals(x.Id, paused[0].Rule.Id, StringComparison.OrdinalIgnoreCase))); return; }
        working = true;
        var rows = paused.Select(x => all.FirstOrDefault(r => string.Equals(r.Id, x.Rule.Id, StringComparison.OrdinalIgnoreCase))).Where(x => x is not null).ToList();
        foreach (var r in rows) r!.Busy = true;
        Notify();
        var done = 0; var declined = false; var failed = new List<string>();
        try
        {
            foreach (var (rule, _) in paused)
            {
                if (declined && rule.Scope == StartupScope.Machine && !rule.UserShadowMachine) continue;
                try
                {
                    var outcome = await keeper.ResumeAsync(rule.Id);
                    if (outcome.Ok) { done++; pausedShown.Remove(rule.Id); }
                    else failed.Add($"{rule.Name}: {outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("startup.windows_did_not_accept_the_change")}");
                }
                catch (OperationCanceledException) { declined = true; }
                catch (Exception ex) { failed.Add($"{rule.Name}: {LocalizableText.Describe(ex)}"); }
            }
        }
        finally
        {
            foreach (var r in rows) r!.Busy = false;
            working = false; Notify(); await RefreshLocksAsync();
        }
        if (declined) toasts.Show("startup-keep", ToastKind.Info, L.Get("startup.administrator_permission_was_declined"), done > 0 ? L.Format("startup.resumed_before_that_the_rest_that_need_it", ("done", done.ToString("N0", L.Culture))) : L.Get("startup.nothing_was_changed"), seconds: 12);
        else if (failed.Count == 0) toasts.Show("startup-keep", ToastKind.Success, L.Plural("startup.keeping_items_off_again", done, ("count", done.ToString("N0", L.Culture))), seconds: 8);
        else toasts.Show("startup-keep", ToastKind.Warning, L.Format("startup.resumed_of", ("done", done.ToString("N0", L.Culture)), ("count", paused.Count.ToString("N0", L.Culture))), ToastCenter.Flat(string.Join(" ", failed)), seconds: 15);
        log.Write(failed.Count == 0 && !declined ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, "Keep off resumed", $"{done} of {paused.Count}.{(declined ? " Administrator permission was declined." : "")}{(failed.Count > 0 ? " Failed: " + string.Join(", ", failed) : "")}");
    }
    // ---- Live watching and the re-check after a switch-off ----

    /// <summary>The page is shown or hidden. Only while it is shown are the places startup items live in watched, and the list catches up with whatever changed while it was away.</summary>
    public void SetPageActive(bool active)
    {
        if (pageActive == active) return;
        pageActive = active;
        if (!active) { StopWatching(); return; }
        if (scanned) { StartWatching(); _ = RefreshRunningStatesAsync(null); _ = RefreshLiveAsync(); }
    }

    private void StartWatching()
    {
        if (!OperatingSystem.IsWindows() || lifetime.IsCancellationRequested) return;
        try
        {
            StopWatching();
            var live = new StartupLiveWatcher();
            live.Changed += LiveChanged;
            live.Watch(StartupWatchPlan.ForPage(all.Select(x => x.Entry), Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)), Locks?.StatusFile);
            watcher = live;
            StartFollowingProcesses();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup could not be watched", ex.Message);
        }
    }

    private void StopWatching()
    {
        StopFollowingProcesses();
        var live = watcher;
        watcher = null;
        if (live is null) return;
        live.Changed -= LiveChanged;
        live.Dispose();
    }

    // ---- What is running, live ----

    private void StartFollowingProcesses()
    {
        StopFollowingProcesses();
        if (processMonitor is null) return;
        processSubscription = processMonitor.Subscribe(snapshot => ui?.TryEnqueue(() => { if (pageActive && !lifetime.IsCancellationRequested) _ = RefreshRunningStatesAsync(snapshot); }));
        var services = all.Where(x => x.Entry.Kind == StartupKind.Service).Select(x => x.Entry.Key).ToList();
        if (services.Count == 0) return;
        var follower = new ServiceStatusWatcher(services, watchDatabase: false);
        follower.Changed += ServicesChanged;
        serviceWatcher = follower;
    }

    private void StopFollowingProcesses()
    {
        processSubscription?.Dispose();
        processSubscription = null;
        processMonitor?.WatchPids(this, []);
        var follower = serviceWatcher;
        serviceWatcher = null;
        if (follower is null) return;
        follower.Changed -= ServicesChanged;
        follower.Dispose();
    }

    private void ServicesChanged() => ui?.TryEnqueue(() => { if (pageActive && !lifetime.IsCancellationRequested) _ = RefreshRunningStatesAsync(null); });

    /// <summary>
    /// Brings only the "running" mark of every row up to date, from what is running now (the snapshot the monitor just took, or a fresh read when a service changed or the page
    /// just came into view). The read runs off the interface thread so SCM and a cold cache never hold up drawing; the list is touched only if a row's answer really changed, and
    /// keeps its scroll position.
    /// </summary>
    public async Task RefreshRunningStatesAsync(ProcessSnapshot? snapshot)
    {
        if (!scanned || lifetime.IsCancellationRequested) return;
        var entries = all.Select(x => x.Entry).ToList();
        ProcessSnapshot? resolved;
        Dictionary<string, bool> now;
        try
        {
            (resolved, now) = await Task.Run(() =>
            {
                var snap = snapshot ?? (processMonitor is not null ? ProcessSnapshot.Capture() : null);
                return (snap, StartupRunning.Evaluate(system, entries, snap));
            }, lifetime.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { return; }
        if (!scanned || lifetime.IsCancellationRequested) return;
        var changed = false;
        foreach (var row in all)
        {
            if (!now.TryGetValue(row.Id, out var running) || row.Entry.Running == running) continue;
            row.Update(row.Entry with { Running = running });
            changed = true;
        }
        if (changed) ApplyFilter(keepPosition: true);
        // An app that closes is noticed the instant it does, not at the next look.
        if (resolved is not null && processMonitor is not null && pageActive)
            processMonitor.WatchPids(this, all.Where(x => x.Entry.Running).SelectMany(x => StartupRunning.Pids(system, x.Entry, resolved)).Distinct().Take(64).ToList());
    }

    // Raised on a thread-pool thread once a burst of changes has settled; the list is only touched on the interface thread.
    private void LiveChanged()
    {
        if (!pageActive || lifetime.IsCancellationRequested) return;
        // Only the interface thread may touch the list. Without a dispatcher there is nowhere safe to run, so the change waits for the next refresh.
        ui?.TryEnqueue(() => { if (pageActive && !lifetime.IsCancellationRequested) _ = RefreshLiveAsync(); });
    }

    /// <summary>
    /// Reads again each listed item that something other than a scheduled task's definition can change, and shows what it finds. It never starts while a change or a scan is under way (it runs afterwards instead),
    /// and it reads only those items, one at a time, so the page stays as it is.
    /// </summary>
    public async Task RefreshLiveAsync()
    {
        if (!scanned || lifetime.IsCancellationRequested) return;
        if (Busy || liveRunning) { liveDirty = true; return; }
        liveRunning = true;
        try
        {
            var rows = all.Where(x => x.Entry.Kind is StartupKind.RunKey or StartupKind.StartupFolder or StartupKind.StoreApp or StartupKind.Service || x.KeptOff).ToList();
            var (found, saved, held) = await Task.Run(() =>
            {
                var entries = new List<(string Id, StartupEntry? Entry)>(rows.Count);
                foreach (var row in rows) entries.Add((row.Id, StartupScan.Find(system, row.Id)));
                return (entries, service.History.All(), ReadLocks());
            }, lifetime.Token);
            if (Busy || !scanned || lifetime.IsCancellationRequested) { liveDirty = true; return; }
            var back = new List<StartupRow>();
            var turnedOff = saved.Where(x => !x.Removed).Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, entry) in found)
            {
                if (entry is null || all.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) is not { } row) continue;
                var wasOn = row.Entry.Enabled;
                if (row.Entry != entry) row.Update(entry);
                // Turned off here earlier and on again now: flagged, and offered to be turned off again.
                var reverted = entry.Enabled && turnedOff.Contains(id);
                if (reverted && !row.Reverted && !wasOn) back.Add(row);
                row.Reverted = reverted;
            }
            locks = held;
            ApplyLocks();
            ApplyFilter(keepPosition: true);
            RefreshChanges();
            ShowReverted(back);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup could not be checked again", ex.Message);
        }
        finally { liveRunning = false; }
    }

    // Reads the items again a moment after they were switched off: an app that is running can switch itself straight back on, and this is how that is caught at once.
    private void ScheduleVerify(IReadOnlyList<string> ids)
    {
        if (lifetime.IsCancellationRequested) return;
        foreach (var id in ids)
        {
            CancelVerify(id);
            var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            verifying[id] = source;
            _ = VerifyAsync(id, source);
        }
    }

    private void CancelVerify(string id)
    {
        if (!verifying.Remove(id, out var source)) return;
        source.Cancel();
        source.Dispose();
    }

    private void CancelVerify(IEnumerable<string> ids) { foreach (var id in ids) CancelVerify(id); }

    private async Task VerifyAsync(string id, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            await Task.Delay(VerifyDelay, token);
            var entry = await Task.Run(() => StartupScan.Find(system, id), token);
            // Switched again, or the page went away, while this was reading.
            if (token.IsCancellationRequested || entry is not { Enabled: true } || all.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) is not { } row) return;
            row.Update(entry);
            row.Reverted = true;
            ApplyFilter(keepPosition: true);
            RefreshChanges();
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item switched itself back on", $"{row.Name} turned itself back on within moments of being turned off.");
            ShowReverted(all.Where(x => x.Reverted && x.Entry.Enabled).ToList());
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be checked again", ex.Message);
        }
        finally { if (verifying.TryGetValue(id, out var current) && ReferenceEquals(current, source)) { verifying.Remove(id); source.Dispose(); } }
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
        ? row.Entry.Reason + (row.Entry.Kind == StartupKind.Service ? L.Get("startup.windows_can_still_start_it_when_an_app") : "") + L.Get("startup.you_can_turn_it_back_on_from_this_page_at")
        : null;

    /// <summary>Turns one item on or off. Returns false if nothing changed, so the switch can go back to where it was.</summary>
    public async Task<bool> SetAsync(StartupRow row, bool enable)
    {
        if (Busy || !row.Entry.CanChange || row.Enabled == enable) return false;
        working = true; row.Busy = true; Notify();
        var changed = false;
        try
        {
            CancelVerify(row.Id);
            var outcome = await service.SetAsync(row.Entry, enable);
            if (outcome.Ok && outcome.Entry is { } after)
            {
                row.Update(after); changed = true;
                // Whatever it was before, it is what the person chose now.
                row.Reverted = false;
                // Turning it back on ended its Keep off rule first; the row and the Turned off list stop showing it as kept.
                if (enable) { locks = locks.Where(x => !string.Equals(x.Key, row.Id, StringComparison.OrdinalIgnoreCase)).ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase); row.SetLock(null, null); }
                else ScheduleVerify([row.Id]);
                var note = !enable && row.Entry.Running ? L.Get("startup.it_is_running_now_so_this_takes_effect") : "";
                if (enable) toasts.Show("startup", ToastKind.Success, L.Format("startup.will_start_with_windows", ("name", row.Name)));
                // The toast outlives a refresh, so it finds the row again by id rather than keeping one that may since have been replaced.
                else toasts.Show("startup", ToastKind.Success, L.Format("startup.will_not_start_with_windows", ("name", row.Name)), (row.Entry.Kind == StartupKind.Service ? L.Get("startup.it_starts_only_when_something_needs_it") : "") + L.Get("startup.you_can_turn_it_back_on_any_time") + note, L.Get("startup.turn_back_on"), () => SetByIdAsync(row.Id, true), 12);
                log.Write(ActivityLevel.Success, ActivityArea.App, enable ? "Startup item turned on" : "Startup item turned off", $"{row.Name} ({row.Kind}).");
            }
            else
            {
                toasts.Show("startup", ToastKind.Warning, L.Format("startup.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("startup.windows_did_not_accept_the_change")));
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be changed", $"{row.Name}: {outcome.Error}");
                if (outcome.Entry is { } current) row.Update(current);
            }
        }
        catch (OperationCanceledException)
        {
            toasts.Show("startup", ToastKind.Info, L.Get("startup.administrator_permission_was_declined"), L.Get("startup.nothing_was_changed"));
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup change stopped", "Administrator permission was declined.");
        }
        catch (Exception ex)
        {
            // Whatever stopped the change (the helper could not start, a policy, a damaged file), the page is told and stays up.
            toasts.Show("startup", ToastKind.Warning, L.Format("startup.could_not_be_changed", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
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
            toasts.Show("startup", ToastKind.Warning, L.Format("startup.could_not_be_turned_back_on", ("name", change.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
            log.Write(ActivityLevel.Error, ActivityArea.App, "Startup item could not be looked up", Detail(ex));
            return false;
        }
        if (found is null)
        {
            // Uninstalled since: there is nothing to turn back on, and the note about it can go.
            try { await Task.Run(() => service.History.Remove(change.Change.Id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup history could not be tidied", ex.Message); }
            toasts.Show("startup", ToastKind.Info, L.Format("startup.is_no_longer_on_this_pc", ("name", change.Name)), L.Get("startup.there_is_nothing_to_turn_back_on"));
            RefreshChanges();
            return false;
        }
        var row = AddOrUpdate(found);
        if (found.Enabled)
        {
            // Already back on by itself.
            try { await Task.Run(() => service.History.Remove(change.Change.Id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup history could not be tidied", ex.Message); }
            toasts.Show("startup", ToastKind.Info, L.Format("startup.already_starts_with_windows", ("name", change.Name)));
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

    /// <summary>The same, and keeps them off: if one switches itself back on, TidyWindow switches it off again (and stops, politely, if it will not stay off).</summary>
    public async Task TurnOffAndKeepOffAsync()
    {
        var rows = RevertedRows;
        await TurnOffManyAsync(rows, "turned off");
        if (Locks is null) return;
        var kept = 0;
        foreach (var row in rows.Where(x => !x.Entry.Enabled && !x.KeptOff).ToList())
            if (await KeepOffCoreAsync(row.Entry, row.Name)) kept++;
        if (kept > 0) toasts.Show("startup-keep", ToastKind.Success, L.Plural("startup.items_will_be_kept_off", kept), L.Get("startup.if_one_switches_itself_back_on_tidywindow"), seconds: 12);
        await RefreshLocksAsync();
    }

    /// <summary>Turns off the safe items of the open tab. The page has already shown the person exactly which ones (<see cref="SafeRows"/>).</summary>
    public Task TurnOffSafeAsync(IReadOnlyList<StartupRow> rows) => TurnOffManyAsync(rows, "turned off");

    // The log keeps the English words; the toast says them in the language on screen.
    private static string Words(string what) => what == "turned off again" ? L.Get("startup.turned_off_again") : L.Get("startup.turned_off_2");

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
            toasts.Show("startup", ToastKind.Warning, L.Format("startup.items_could_not_be", ("what", Words(what))), ToastCenter.Flat(LocalizableText.Describe(ex)), seconds: 15);
            log.Write(ActivityLevel.Error, ActivityArea.App, $"Startup items could not be {what}", Detail(ex));
        }
        finally
        {
            // Show what Windows really did, even if the batch stopped part-way: the outcome carries the item as it is now, and an item that was never tried is read again.
            CancelVerify(todo.Select(x => x.Id));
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
            ScheduleVerify(todo.Where(x => batch?.Results.Any(r => r.Entry.Id == x.Id && r.Outcome.Ok) == true).Select(x => x.Id).ToList());
        }
        if (batch is { } done) Report(done, todo.Count, what);
    }

    private void Report((IReadOnlyList<(StartupEntry Entry, StartupOutcome Outcome)> Results, bool Declined) batch, int asked, string what)
    {
        var done = batch.Results.Count(x => x.Outcome.Ok);
        var failed = batch.Results.Where(x => !x.Outcome.Ok).ToList();
        var title = L.Plural("startup.items", done, ("what", Words(what)));
        if (batch.Declined) toasts.Show("startup", ToastKind.Info, L.Get("startup.administrator_permission_was_declined"), done > 0 ? L.Format("startup.before_that_the_rest_that_need_it_were", ("title", title)) : L.Get("startup.nothing_was_changed"), seconds: 12);
        else if (failed.Count == 0) toasts.Show("startup", ToastKind.Success, title, L.Get("startup.find_them_under_turned_off_to_undo"), seconds: 12);
        else toasts.Show("startup", ToastKind.Warning, L.Format("startup.of", ("done", done), ("asked", asked), ("what", Words(what))), ToastCenter.Flat(string.Join(" ", failed.Select(x => $"{x.Entry.Name}: {x.Outcome.ErrorKey?.Render() ?? x.Outcome.Error}"))), seconds: 15);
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
        if (Busy) return new(false, L.Get("startup.another_change_is_still_being_made_wait_a"), null);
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
                toasts.Show("startup", ToastKind.Success, L.Format("startup.will_start_with_windows", ("name", row.Name)), L.Format("startup.added_you_can_switch_it_off_or_remove_it", ("location", entry.Location)), seconds: 10);
                log.Write(ActivityLevel.Success, ActivityArea.App, "Startup item added", $"{row.Name} ({row.Kind}): {entry.Command}");
            }
            else
            {
                var why = outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("startup.windows_did_not_accept_the_change");
                result = new(false, why, null);
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be added", $"{spec.Name}: {outcome.Error ?? "Windows did not accept the change."}");
            }
        }
        catch (OperationCanceledException)
        {
            result = new(false, L.Get("startup.administrator_permission_was_declined_so"), null);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup change stopped", "Administrator permission was declined.");
        }
        catch (Exception ex)
        {
            result = new(false, ex is IOException or UnauthorizedAccessException or InvalidOperationException ? LocalizableText.Describe(ex) : L.Get("startup.the_item_could_not_be_added") + ex.Message, null);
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
                toasts.Show("startup", ToastKind.Success, L.Format("startup.removed_from_startup", ("name", row.Name)), L.Get("startup.it_no_longer_starts_with_windows_you_can"), saved is null ? "" : L.Get("startup.put_back"), saved is null ? null : () => PutBackAsync(saved), 12);
                log.Write(ActivityLevel.Success, ActivityArea.App, "Startup item removed", $"{row.Name} ({row.Kind}).");
            }
            else
            {
                toasts.Show("startup", ToastKind.Warning, L.Format("startup.could_not_be_removed", ("name", row.Name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("startup.windows_did_not_accept_the_change")));
                log.Write(ActivityLevel.Warning, ActivityArea.App, "Startup item could not be removed", $"{row.Name}: {outcome.Error}");
            }
        }
        catch (OperationCanceledException)
        {
            toasts.Show("startup", ToastKind.Info, L.Get("startup.administrator_permission_was_declined"), L.Get("startup.nothing_was_changed"));
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup change stopped", "Administrator permission was declined.");
        }
        catch (Exception ex)
        {
            toasts.Show("startup", ToastKind.Warning, L.Format("startup.could_not_be_removed", ("name", row.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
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
            if (done) toasts.Show("startup", ToastKind.Success, L.Format("startup.will_start_with_windows", ("name", change.Name)));
            else toasts.Show("startup", ToastKind.Warning, L.Format("startup.could_not_be_put_back", ("name", change.Name)), ToastCenter.Flat(outcome.ErrorKey?.Render() ?? outcome.Error ?? L.Get("startup.windows_did_not_accept_the_change")));
            log.Write(done ? ActivityLevel.Success : ActivityLevel.Warning, ActivityArea.App, done ? "Startup item put back" : "Startup item could not be put back", $"{change.Name}: {outcome.Error}".TrimEnd(' ', ':'));
        }
        catch (OperationCanceledException) { toasts.Show("startup", ToastKind.Info, L.Get("startup.administrator_permission_was_declined"), L.Get("startup.nothing_was_changed")); }
        catch (Exception ex)
        {
            toasts.Show("startup", ToastKind.Warning, L.Format("startup.could_not_be_put_back", ("name", change.Name)), ToastCenter.Flat(LocalizableText.Describe(ex)));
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
            if (results.Count == 0) toasts.Show("startup", ToastKind.Info, L.Get("startup.nothing_to_turn_back_on"));
            else if (done == results.Count) toasts.Show("startup", ToastKind.Success, L.Plural("startup.items_turned_back_on", done));
            else toasts.Show("startup", ToastKind.Warning, L.Format("startup.of_turned_back_on", ("done", done), ("count", results.Count)), ToastCenter.Flat(string.Join(" ", results.Where(x => !x.Outcome.Ok).Select(x => $"{x.Change.Name}: {x.Outcome.ErrorKey?.Render() ?? x.Outcome.Error}"))), seconds: 15);
            log.Write(ActivityLevel.Info, ActivityArea.App, "Startup items turned back on", $"{done} of {results.Count}.");
        }
        catch (OperationCanceledException) { toasts.Show("startup", ToastKind.Info, L.Get("startup.administrator_permission_was_declined"), L.Get("startup.nothing_was_changed")); }
        catch (Exception ex)
        {
            toasts.Show("startup", ToastKind.Warning, L.Get("startup.could_not_turn_everything_back_on"), ToastCenter.Flat(LocalizableText.Describe(ex)));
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
            toasts.Show("startup-copy", ToastKind.Success, L.Get("startup.command_copied"), seconds: 4);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            toasts.Show("startup-copy", ToastKind.Warning, L.Get("startup.the_command_could_not_be_copied"), ToastCenter.Flat(LocalizableText.Describe(ex)));
        }
    }

    public void Dispose()
    {
        IconService.DarkChanged -= ReloadIcons;
        StopWatching();
        lifetime.Cancel();
        foreach (var pending in verifying.Values) { pending.Cancel(); pending.Dispose(); }
        verifying.Clear();
    }
}
