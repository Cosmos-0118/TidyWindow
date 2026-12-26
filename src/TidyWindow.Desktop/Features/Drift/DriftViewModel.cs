using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;
/// <summary>Which pages' data something has just changed behind their back, so the shell can bring them up to date.</summary>
[Flags]
public enum DriftTouched { None = 0, Tune = 1, Quiet = 2, Debloat = 4, Startup = 8, Paths = 16, Installed = 32 }

/// <summary>One drifted item on the Drift tab: a bare dot, its name, what happened, and its two actions.</summary>
public sealed class DriftRow(DriftItem item) : ObservableState
{
    private bool working;

    public DriftItem Item { get; } = item;
    public string Name => Item.Name;
    public string Sub => Item.Detail;
    /// <summary>The page the change was made on, in a column of its own.</summary>
    public string Page => Item.DomainName;
    public string Glyph => Item.Domain switch { DriftDomain.Quiet => "\uE708", DriftDomain.Debloat => "\uE738", DriftDomain.Startup => "\uE7E8", _ => "\uE9E9" };
    /// <summary>Why it cannot be put back. Only an item that cannot be has one.</summary>
    public string Note => Item.CanReapply ? "" : Item.Note is { Length: > 0 } reason ? reason : L.Get("tune.this_cannot_be_changed_on_this_pc");
    public Visibility LockVisibility => Item.CanReapply ? Visibility.Collapsed : Visibility.Visible;
    public double ReapplyOpacity => Item.CanReapply ? 1 : 0;
    public AccessibilityView ReapplyAccess => Item.CanReapply ? AccessibilityView.Content : AccessibilityView.Raw;
    public bool Working { get => working; set { if (Set(ref working, value)) { Changed(nameof(CanReapply)); Changed(nameof(CanDismiss)); } } }
    public bool CanReapply => !working && Item.CanReapply;
    public bool CanDismiss => !working;
    public string ReapplyName => L.Format("drift.re_apply_2", ("name", Name));
    public string DismissName => L.Format("drift.accept_windows_version_of", ("name", Name));
}

/// <summary>
/// The Drift guard tab. It reads nothing itself and changes nothing itself: <see cref="DriftService"/> asks Tune, Quiet, Debloat and Startup whether Windows undid what they
/// recorded, and puts it right (or accepts it) only through those pages' own managers. A declined permission prompt is shown as one calm line, never as an error.
/// </summary>
public sealed class DriftViewModel : ObservableState
{
    private readonly DriftService drift;
    private readonly TidyProfileService profiles;
    private readonly ActivityLog log;
    private readonly ToastCenter toasts;
    private readonly Func<string, Task<string?>> pickSave;
    private readonly Func<Task<string?>> pickOpen;
    private readonly Func<ProfileExportModel, Task<bool>> showExport;
    private readonly Func<ProfileImportModel, Task<bool>> showImport;
    private readonly Func<string, IReadOnlyList<string>, Task> showProblem;
    private readonly Action<DriftTouched> changed;
    private readonly Action openTerminal;
    /// <summary>The least time a check stays on screen, so a quick one reads as a step and not as a flicker.</summary>
    private static readonly TimeSpan ShortestCheck = TimeSpan.FromMilliseconds(700);
    private string checkingText = "";
    private bool checking, busy, loaded, overlayActive, overlayUsesSteps, messageWarns;
    private string? windowsLine, checkedText;
    private string message = "", problems = "", updateNotice = "";
    private string overlayHeading = "", overlayCounter = "", overlayText = "";
    private int tracked, drifted;

    public DriftViewModel(DriftService drift, TidyProfileService profiles, ActivityLog log, ToastCenter toasts, Func<string, Task<string?>> pickSave, Func<Task<string?>> pickOpen,
        Func<ProfileExportModel, Task<bool>> showExport, Func<ProfileImportModel, Task<bool>> showImport, Func<string, IReadOnlyList<string>, Task> showProblem, Action<DriftTouched> changed, Action openTerminal)
    {
        this.drift = drift; this.profiles = profiles; this.log = log; this.toasts = toasts;
        this.pickSave = pickSave; this.pickOpen = pickOpen; this.showExport = showExport; this.showImport = showImport; this.showProblem = showProblem; this.changed = changed; this.openTerminal = openTerminal;
    }

    public BulkObservableCollection<DriftRow> Rows { get; } = [];
    public ObservableCollection<string> Progress { get; } = [];

    public bool Loaded => loaded;
    public bool IsChecking => checking;
    public bool Busy => checking || busy;
    public bool OverlayActive => overlayActive;
    public string OverlayHeading => overlayHeading;
    public string OverlayCounter => overlayCounter;
    public string OverlayText => overlayText;
    public object? OverlaySteps => overlayUsesSteps ? Progress : null;

    public string WindowsLine { get => windowsLine ?? L.Get("drift.reading_windows"); private set => Set(ref windowsLine, value); }
    public string CheckedText { get => checkedText ?? L.Get("drift.not_checked_yet"); private set => Set(ref checkedText, value); }
    public string Message { get => message; private set { messageWarns = false; if (Set(ref message, value)) Changed(nameof(MessageVisibility)); NotifyNote(); } }
    public string Problems { get => problems; private set { if (Set(ref problems, value)) Changed(nameof(ProblemsVisibility)); NotifyNote(); } }

    /// <summary>The result of the last action, or something that failed. It is told by one quiet icon at the top right, blue for a result and amber when something needs a look.</summary>
    private void Warn(string text)
    {
        Message = text;
        messageWarns = true;
        NotifyNote();
    }

    private bool NoteWarns => problems.Length > 0 || messageWarns;
    private bool HasNote => message.Length > 0 || problems.Length > 0;
    public Visibility NoteVisibility => HasNote ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoteInfoVisibility => HasNote && !NoteWarns ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoteWarnVisibility => HasNote && NoteWarns ? Visibility.Visible : Visibility.Collapsed;
    public string NoteTitle => NoteWarns ? L.Get("drift.needs_a_look") : L.Get("common.done");
    /// <summary>The tone name the popup header understands: Warn or Info.</summary>
    public string NoteTone => NoteWarns ? "Warn" : "Info";
    private void NotifyNote()
    {
        foreach (var name in new[] { nameof(NoteVisibility), nameof(NoteInfoVisibility), nameof(NoteWarnVisibility), nameof(NoteTitle), nameof(NoteTone) }) Changed(name);
    }
    public string UpdateNotice { get => updateNotice; private set { if (Set(ref updateNotice, value)) Changed(nameof(UpdateVisibility)); } }
    public Visibility MessageVisibility => message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProblemsVisibility => problems.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateVisibility => updateNotice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string TrackedText => tracked.ToString("N0");
    public string DriftedText => drifted.ToString("N0");
    public bool HasDrift => drifted > 0;
    // While a check runs the body says only that, so an old answer is never shown as if it were the new one.
    public Visibility CheckingVisibility => checking ? Visibility.Visible : Visibility.Collapsed;
    public string CheckingText => checkingText;
    public Visibility ListVisibility => !checking && Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => !checking && Rows.Count == 0 && loaded ? Visibility.Visible : Visibility.Collapsed;
    public string EmptyTitle => tracked == 0 ? L.Get("drift.nothing_is_being_watched_yet") : L.Get("drift.everything_is_as_you_set_it");
    public string EmptyDetail => tracked == 0
        ? L.Get("drift.changes_you_make_in_tune_quiet_debloat")
        : L.Plural("drift.changes_tidywindow_made_are_still_in", tracked, ("count", tracked.ToString("N0", L.Culture)));
    public string ListTitle => L.Plural("drift.items_drifted", drifted, ("count", drifted.ToString("N0", L.Culture)));

    public bool CanCheck => !Busy;
    public bool CanReapplyAll => !Busy && Rows.Any(x => x.Item.CanReapply);
    public bool CanTransfer => !Busy;
    public string CheckLabel => checking ? L.Get("drift.checking") : L.Get("drift.check_again");

    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(IsChecking), nameof(CanCheck), nameof(CanReapplyAll), nameof(CanTransfer), nameof(CheckLabel), nameof(CheckingVisibility), nameof(ListVisibility), nameof(EmptyVisibility) }) Changed(name);
    }

    private void BeginOverlay(string heading, string text, bool steps = false, string counter = "")
    {
        Progress.Clear();
        overlayHeading = heading;
        overlayCounter = counter;
        overlayText = text;
        overlayUsesSteps = steps;
        overlayActive = true;
        NotifyOverlay();
    }

    private void UpdateOverlay(string? heading = null, string? text = null, string? counter = null)
    {
        if (heading is not null) overlayHeading = heading;
        if (text is not null) overlayText = text;
        if (counter is not null) overlayCounter = counter;
        NotifyOverlay();
    }

    private void EndOverlay()
    {
        if (!overlayActive && !overlayUsesSteps && overlayHeading.Length == 0) return;
        overlayActive = false;
        overlayUsesSteps = false;
        overlayHeading = "";
        overlayCounter = "";
        overlayText = "";
        NotifyOverlay();
    }

    private void NotifyOverlay()
    {
        foreach (var name in new[] { nameof(OverlayActive), nameof(OverlayHeading), nameof(OverlayCounter), nameof(OverlayText), nameof(OverlaySteps) }) Changed(name);
    }

    private static string DomainLabel(DriftDomain domain) => domain switch
    {
        DriftDomain.Quiet => L.Get("drift.quiet"),
        DriftDomain.Debloat => L.Get("drift.debloat"),
        DriftDomain.Startup => L.Get("drift.startup"),
        _ => L.Get("drift.tune")
    };

    private static string ReapplyVerb(DriftItem item) => item.Domain switch
    {
        DriftDomain.Debloat => L.Get("drift.removing_via_windows_this_can_take_a"),
        DriftDomain.Quiet => L.Get("drift.switching_background_item_off"),
        DriftDomain.Startup => L.Get("drift.turning_startup_item_off"),
        _ => L.Get("drift.applying_windows_setting")
    };

    private static string SectionVerb(ProfileSection section) => section switch
    {
        ProfileSection.Debloat => L.Get("drift.removing_via_windows"),
        ProfileSection.Quiet => L.Get("drift.switching_background_item_off"),
        ProfileSection.ScoopBuckets => L.Get("drift.adding_scoop_bucket"),
        ProfileSection.Paths => L.Get("drift.updating_user_path"),
        ProfileSection.Packages => L.Get("drift.adding_to_the_install_queue"),
        _ => L.Get("drift.applying_windows_setting")
    };

    private bool Checking { get => checking; set { if (value) SetCheckingText(L.Get("drift.scanning_tune_quiet_debloat_and_startup")); checking = value; Notify(); } }
    private void SetCheckingText(string text) { checkingText = text; Changed(nameof(CheckingText)); }
    private bool Working { get => busy; set { busy = value; Notify(); foreach (var row in Rows) row.Working = value; } }

    /// <summary>Reads the Windows build and asks every page what drifted. Safe to call again at any time.</summary>
    public async Task CheckAsync()
    {
        if (Busy) return;
        Checking = true;
        var scanProgress = new Progress<DriftScanProgress>(p =>
        {
            if (checking && !p.Finished) SetCheckingText(L.Format("drift.checking_2", ("label", DomainLabel(p.Domain))));
        });
        try
        {
            var shortest = Task.Delay(ShortestCheck);
            var report = await drift.CheckAsync(progress: scanProgress);
            await shortest;
            Show(report);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift could not be checked", ex.ToString());
            Warn(L.Get("drift.drift_could_not_be_checked_open_logs_for"));
        }
        finally { Checking = false; }
    }

    /// <summary>The check after launch: silent unless Windows updated or something drifted, and then one toast that leads here.</summary>
    public async Task CheckQuietlyAsync(Action reveal)
    {
        try
        {
            if (Busy) return;
            Checking = true;
            DriftReport report;
            // Shown before the checking state ends, so the last answer never comes back for a frame.
            try { report = await drift.CheckAsync(); Show(report); }
            finally { Checking = false; }
            if (report.Drifted == 0 && report.Updated is null) return;
            var title = report.Drifted > 0
                ? L.Plural("drift.windows_undid_of_your_changes", report.Drifted, ("count", report.Drifted.ToString("N0", L.Culture)))
                : report.Updated!.Sentence;
            toasts.Show("drift-found", ToastKind.Info, title, report.Drifted > 0 && report.Updated is not null ? report.Updated.Sentence + "." : "", L.Get("drift.review"), () => { reveal(); return Task.CompletedTask; }, 14);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift could not be checked at startup", ex.Message);
        }
    }

    private void Show(DriftReport report)
    {
        loaded = true;
        tracked = report.Tracked; drifted = report.Drifted;
        WindowsLine = report.Windows.Known ? report.Windows.Text : L.Get("drift.windows_version_not_reported");
        CheckedText = L.Format("drift.checked", ("toLocalTime", report.CheckedAt.ToLocalTime().ToString("h:mm tt", L.Culture)));
        UpdateNotice = report.Updated is { } update ? update.Sentence : "";
        Problems = report.Problems.Count == 0 ? "" : string.Join(" ", report.Problems);
        Rows.Sync(report.Items.Select(x => new DriftRow(x)), x => x.Item.Key);
        foreach (var row in Rows) row.Working = busy;
        foreach (var name in new[] { nameof(WindowsLine), nameof(TrackedText), nameof(DriftedText), nameof(HasDrift), nameof(ListVisibility), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyDetail), nameof(ListTitle) }) Changed(name);
        Notify();
    }

    public void AcknowledgeUpdate()
    {
        drift.AcknowledgeUpdate();
        UpdateNotice = "";
    }

    // ---- Re-apply, dismiss ----

    public async Task ReapplyAsync(DriftRow row)
    {
        if (Busy) return;
        Working = true;
        BeginOverlay(row.Name, ReapplyVerb(row.Item), steps: true);
        try
        {
            var outcome = await drift.ReapplyAsync(row.Item);
            if (outcome.Ok)
            {
                Progress.Add(row.Name);
                Message = (outcome.NoteKey?.Render() ?? outcome.Note) is { Length: > 0 } note
                    ? L.Format("drift.is_back_the_way_you_set_it", ("name", row.Name), ("note", note))
                    : L.Format("drift.is_back_the_way_you_set_it_2", ("name", row.Name));
                changed(Touched([row.Item]));
            }
            else if (outcome.Declined)
            {
                Message = L.Get("drift.nothing_was_changed_the_permission_prompt");
            }
            else
            {
                Progress.Add(L.Format("drift.failed", ("name", row.Name)));
                Warn($"{row.Name}: {outcome.ErrorKey?.Render() ?? outcome.Error}");
                log.Write(ActivityLevel.Warning, ActivityArea.App, $"Drift: {row.Name} could not be re-applied", outcome.Error ?? "");
            }
            UpdateOverlay(text: L.Get("drift.checking_changes"));
            await RefreshAfterChangeAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Warn(L.Format("drift.could_not_be_re_applied", ("name", row.Name), ("message", ex.Message))); log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift re-apply failed", ex.ToString()); }
        finally { EndOverlay(); Working = false; }
    }

    public async Task ReapplyAllAsync()
    {
        if (Busy) return;
        var items = Rows.Select(x => x.Item).Where(x => x.CanReapply).ToList();
        if (items.Count == 0) return;
        Working = true;
        BeginOverlay(items[0].Name, ReapplyVerb(items[0]), steps: true, counter: L.Format("drift.1_of", ("count", items.Count)));
        var stepProgress = new Progress<DriftStepProgress>(p =>
        {
            if (!p.Finished)
            {
                UpdateOverlay(heading: p.Item.Name, text: ReapplyVerb(p.Item), counter: L.Format("drift.of", ("index", p.Index), ("total", p.Total)));
            }
            else if (p.Outcome is { Ok: true })
            {
                Progress.Add(p.Item.Name);
            }
            else if (p.Outcome is { Declined: false })
            {
                Progress.Add(L.Format("drift.failed", ("name", p.Item.Name)));
            }
        });
        try
        {
            var batch = await drift.ReapplyAllAsync(items, progress: stepProgress);
            var fixedItems = batch.Results.Where(x => x.Outcome.Ok).Select(x => x.Item).ToList();
            var notes = batch.Results.Where(x => x.Outcome.Ok && !string.IsNullOrWhiteSpace(x.Outcome.Note)).Select(x => x.Outcome.NoteKey?.Render() ?? x.Outcome.Note!).Distinct().ToList();
            var suffix = notes.Count > 0 ? " " + string.Join(" ", notes) : "";
            Message = batch.Declined
                ? fixedItems.Count > 0 ? L.Format("drift.put_back_the_rest_was_not_changed_the", ("count", fixedItems.Count), ("suffix", suffix)) : L.Get("drift.nothing_was_changed_the_permission_prompt")
                : batch.Failed > 0 ? L.Format("drift.put_back_could_not_be_open_logs_for_why", ("count", fixedItems.Count), ("failed", batch.Failed), ("suffix", suffix)) : L.Plural("drift.put_back_the_way_you_set_them", fixedItems.Count, ("suffix", suffix));
            foreach (var (item, outcome) in batch.Results.Where(x => !x.Outcome.Ok && !x.Outcome.Declined))
                log.Write(ActivityLevel.Warning, ActivityArea.App, $"Drift: {item.Name} could not be re-applied", outcome.Error ?? "");
            if (fixedItems.Count > 0) changed(Touched(fixedItems));
            UpdateOverlay(heading: L.Get("drift.checking_for_drift"), text: L.Get("drift.verifying_your_changes"), counter: "");
            await RefreshAfterChangeAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Warn(L.Format("drift.re_apply_stopped", ("message", ex.Message))); log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift re-apply failed", ex.ToString()); }
        finally { EndOverlay(); Working = false; }
    }

    public async Task DismissAsync(DriftRow row)
    {
        if (Busy) return;
        Working = true;
        BeginOverlay(row.Name, L.Get("drift.accepting_windows_version"));
        try
        {
            var outcome = await drift.DismissAsync(row.Item);
            Message = outcome.Ok ? L.Format("drift.is_left_as_windows_has_it_and_is_no", ("name", row.Name)) : outcome.Declined ? L.Get("drift.nothing_was_changed_the_permission_prompt") : $"{row.Name}: {outcome.ErrorKey?.Render() ?? outcome.Error}";
            if (outcome.Ok) changed(Touched([row.Item]));
            UpdateOverlay(text: L.Get("drift.refreshing_list"));
            await RefreshAfterChangeAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Warn(L.Format("drift.could_not_be_dismissed", ("name", row.Name), ("message", ex.Message))); log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift dismiss failed", ex.ToString()); }
        finally { EndOverlay(); Working = false; }
    }

    private async Task RefreshAfterChangeAsync()
    {
        try { Show(await drift.CheckAsync()); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift could not be checked again", ex.Message); }
    }

    private static DriftTouched Touched(IEnumerable<DriftItem> items)
    {
        var touched = DriftTouched.None;
        foreach (var item in items)
            touched |= item.Domain switch
            {
                DriftDomain.Tune => DriftTouched.Tune,
                DriftDomain.Quiet => DriftTouched.Quiet,
                DriftDomain.Debloat => DriftTouched.Debloat | DriftTouched.Installed,
                _ => DriftTouched.Startup
            };
        return touched;
    }

    // ---- Profiles ----

    public async Task ExportAsync()
    {
        if (Busy) return;
        Working = true;
        try
        {
            BeginOverlay(L.Get("drift.export_profile"), L.Get("drift.reading_your_tweaks_apps_and_packages"));
            var inventory = await profiles.ReadInventoryAsync();
            EndOverlay();

            var model = new ProfileExportModel(inventory);
            if (!await showExport(model)) return;
            var path = await pickSave(model.SuggestedFileName);
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!path.EndsWith(TidyProfile.Extension, StringComparison.OrdinalIgnoreCase)) path += TidyProfile.Extension;

            BeginOverlay(L.Get("drift.export_profile"), L.Get("drift.writing_tidywindow_file"));
            var profile = profiles.Build(inventory, model.Chosen, model.Name, model.Description);
            await TidyProfileFile.WriteAsync(path, profile);
            var total = model.Chosen.Sum(inventory.Count);
            Message = L.Plural("drift.saved_items_to", total, ("count", total.ToString("N0", L.Culture)), ("getFileName", Path.GetFileName(path)));
            log.Write(ActivityLevel.Info, ActivityArea.App, "A profile was exported", $"{path}: {string.Join(", ", model.Chosen.Select(x => $"{x} {inventory.Count(x)}"))}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(L.Format("drift.the_profile_could_not_be_saved", ("message", LocalizableText.Describe(ex))));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "A profile could not be exported", ex.ToString());
        }
        finally { EndOverlay(); Working = false; }
    }

    public async Task ImportAsync()
    {
        if (Busy) return;
        Working = true;
        try
        {
            var path = await pickOpen();
            if (string.IsNullOrWhiteSpace(path)) return;

            BeginOverlay(L.Get("drift.import_profile"), L.Get("drift.reading_and_comparing_with_this_pc"));
            var parse = await TidyProfileFile.ReadAsync(path);
            if (!parse.Ok) { EndOverlay(); await showProblem(Path.GetFileName(path), parse.Errors); return; }
            var plan = await profiles.PlanAsync(parse.Profile!);
            EndOverlay();

            var model = new ProfileImportModel(Path.GetFileName(path), plan, parse.Warnings);
            if (!await showImport(model) || model.Chosen.Count == 0) return;

            BeginOverlay(L.Get("drift.importing_profile"), L.Get("drift.starting"), steps: true);
            var applyProgress = new Progress<ProfileApplyProgress>(p =>
            {
                if (!p.Finished)
                {
                    UpdateOverlay(heading: p.Name, text: SectionVerb(p.Section), counter: p.Total > 1 ? L.Format("drift.of", ("index", p.Index), ("total", p.Total)) : "");
                }
                else
                {
                    Progress.Add(p.Ok ? p.Name : L.Format("drift.failed", ("name", p.Name)));
                }
            });
            var result = await profiles.ApplyAsync(plan, model.Chosen, progress: applyProgress);
            var touched = DriftTouched.None;
            foreach (var section in result.Touched)
                touched |= section switch
                {
                    ProfileSection.Tune => DriftTouched.Tune,
                    ProfileSection.Quiet => DriftTouched.Quiet,
                    ProfileSection.Debloat => DriftTouched.Debloat | DriftTouched.Installed,
                    ProfileSection.Paths => DriftTouched.Paths,
                    _ => DriftTouched.None
                };
            if (touched != DriftTouched.None) changed(touched);

            Message = result.Declined
                ? L.Format("drift.applied_the_rest_was_not_changed_the", ("applied", result.Applied))
                : result.Failed > 0 ? L.Format("drift.applied_could_not_be_open_logs_for_why", ("applied", result.Applied), ("failed", result.Failed)) : L.Format("drift.applied_from", ("applied", result.Applied), ("getFileName", Path.GetFileName(path)));
            foreach (var line in result.Lines.Where(x => !x.Ok)) log.Write(ActivityLevel.Warning, ActivityArea.App, $"Import: {line.Section} {line.Name} was not applied", line.Message);
            log.Write(ActivityLevel.Info, ActivityArea.App, "A profile was imported", $"{path}: {result.Applied} applied, {result.Failed} failed.");

            var terminal = plan.Sections.Any(x => x.Section == ProfileSection.Terminal && x.Items.Any(i => i.Status == PlanStatus.Manual));
            if (terminal) toasts.Show("drift-terminal", ToastKind.Info, L.Get("drift.this_profile_also_had_a_terminal_look"), L.Get("drift.it_installs_apps_and_replaces_terminal"), L.Get("drift.open_terminal"), () => { openTerminal(); return Task.CompletedTask; }, 14);
            if (result.Applied > 0)
            {
                UpdateOverlay(heading: L.Get("drift.checking_for_drift"), text: L.Get("drift.verifying_your_setup"), counter: "");
                await RefreshAfterChangeAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Warn(L.Format("drift.the_profile_could_not_be_imported", ("message", LocalizableText.Describe(ex))));
            log.Write(ActivityLevel.Warning, ActivityArea.App, "A profile could not be imported", ex.ToString());
        }
        finally { EndOverlay(); Working = false; }
    }
}
