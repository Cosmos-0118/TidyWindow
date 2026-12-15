using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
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
    public string Sub => $"{Item.DomainName} · {Item.Detail}";
    public string Glyph => Item.Domain switch { DriftDomain.Quiet => "\uE708", DriftDomain.Debloat => "\uE738", DriftDomain.Startup => "\uE7E8", _ => "\uE9E9" };
    public string Note => Item.Note ?? "";
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool Working { get => working; set { if (Set(ref working, value)) { Changed(nameof(CanReapply)); Changed(nameof(CanDismiss)); } } }
    public bool CanReapply => !working && Item.CanReapply;
    public bool CanDismiss => !working;
    public string ReapplyName => $"Re-apply {Name}";
    public string DismissName => $"Accept Windows' version of {Name}";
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
    private bool checking, busy, loaded, overlayActive, overlayUsesSteps, messageWarns;
    private string windowsLine = "Reading Windows…", checkedText = "Not checked yet", message = "", problems = "", updateNotice = "";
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

    public string WindowsLine { get => windowsLine; private set => Set(ref windowsLine, value); }
    public string CheckedText { get => checkedText; private set => Set(ref checkedText, value); }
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
    public string NoteTitle => NoteWarns ? "Needs a look" : "Done";
    private void NotifyNote()
    {
        foreach (var name in new[] { nameof(NoteVisibility), nameof(NoteInfoVisibility), nameof(NoteWarnVisibility), nameof(NoteTitle) }) Changed(name);
    }
    public string UpdateNotice { get => updateNotice; private set { if (Set(ref updateNotice, value)) Changed(nameof(UpdateVisibility)); } }
    public Visibility MessageVisibility => message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProblemsVisibility => problems.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateVisibility => updateNotice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string TrackedText => tracked.ToString("N0");
    public string DriftedText => drifted.ToString("N0");
    public bool HasDrift => drifted > 0;
    public string StatusLine => !loaded
        ? (checking ? "Checking your changes…" : "Not checked yet")
        : drifted > 0
            ? $"{drifted:N0} item{(drifted == 1 ? "" : "s")} drifted · {CheckedText}"
            : tracked > 0
                ? $"Watching {tracked:N0} change{(tracked == 1 ? "" : "s")} · {CheckedText}"
                : $"Nothing watched yet · {CheckedText}";
    public Visibility GoodIconVisibility => loaded && drifted == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WarnIconVisibility => loaded && drifted > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ListVisibility => Rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => Rows.Count == 0 && loaded ? Visibility.Visible : Visibility.Collapsed;
    public string EmptyTitle => tracked == 0 ? "Nothing is being watched yet" : "Everything is as you set it";
    public string EmptyDetail => tracked == 0
        ? "Changes you make in Tune, Quiet, Debloat and Startup are remembered here, and checked again after Windows updates."
        : $"{tracked:N0} change{(tracked == 1 ? "" : "s")} TidyWindow made {(tracked == 1 ? "is" : "are")} still in place.";
    public string ListTitle => drifted == 1 ? "1 item drifted" : $"{drifted:N0} items drifted";

    public bool CanCheck => !Busy;
    public bool CanReapplyAll => !Busy && Rows.Any(x => x.Item.CanReapply);
    public bool CanTransfer => !Busy;
    public string CheckLabel => checking ? "Checking…" : "Check again";

    private void Notify()
    {
        foreach (var name in new[] { nameof(Busy), nameof(IsChecking), nameof(CanCheck), nameof(CanReapplyAll), nameof(CanTransfer), nameof(CheckLabel), nameof(StatusLine) }) Changed(name);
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
        DriftDomain.Quiet => "Quiet",
        DriftDomain.Debloat => "Debloat",
        DriftDomain.Startup => "Startup",
        _ => "Tune"
    };

    private static string ReapplyVerb(DriftItem item) => item.Domain switch
    {
        DriftDomain.Debloat => "Removing via Windows. This can take a moment…",
        DriftDomain.Quiet => "Switching background item off…",
        DriftDomain.Startup => "Turning startup item off…",
        _ => "Applying Windows setting…"
    };

    private static string SectionVerb(ProfileSection section) => section switch
    {
        ProfileSection.Debloat => "Removing via Windows…",
        ProfileSection.Quiet => "Switching background item off…",
        ProfileSection.ScoopBuckets => "Adding Scoop bucket…",
        ProfileSection.Paths => "Updating user PATH…",
        ProfileSection.Packages => "Adding to the install queue…",
        _ => "Applying Windows setting…"
    };

    private bool Checking { get => checking; set { checking = value; Notify(); } }
    private bool Working { get => busy; set { busy = value; Notify(); foreach (var row in Rows) row.Working = value; } }

    /// <summary>Reads the Windows build and asks every page what drifted. Safe to call again at any time.</summary>
    public async Task CheckAsync()
    {
        if (Busy) return;
        Checking = true;
        BeginOverlay("Checking for drift", "Scanning Tune, Quiet, Debloat and Startup…", steps: true);
        var scanProgress = new Progress<DriftScanProgress>(p =>
        {
            var label = DomainLabel(p.Domain);
            if (!p.Finished) UpdateOverlay(text: $"Checking {label}…");
            else Progress.Add(p.Drifted > 0 ? $"{label} — {p.Drifted} drifted" : label);
        });
        try
        {
            var report = await drift.CheckAsync(progress: scanProgress);
            Show(report);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift could not be checked", ex.ToString());
            Warn("Drift could not be checked. Open Logs for details.");
        }
        finally { EndOverlay(); Checking = false; }
    }

    /// <summary>The check after launch: silent unless Windows updated or something drifted, and then one toast that leads here.</summary>
    public async Task CheckQuietlyAsync(Action reveal)
    {
        try
        {
            if (Busy) return;
            Checking = true;
            DriftReport report;
            try { report = await drift.CheckAsync(); }
            finally { Checking = false; }
            Show(report);
            if (report.Drifted == 0 && report.Updated is null) return;
            var title = report.Drifted > 0
                ? report.Drifted == 1 ? "Windows undid 1 of your changes" : $"Windows undid {report.Drifted:N0} of your changes"
                : report.Updated!.Sentence;
            toasts.Show("drift-found", ToastKind.Info, title, report.Drifted > 0 && report.Updated is not null ? report.Updated.Sentence + "." : "", "Review", () => { reveal(); return Task.CompletedTask; }, 14);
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
        WindowsLine = report.Windows.Known ? report.Windows.Text : "Windows version not reported";
        CheckedText = $"Checked {report.CheckedAt.ToLocalTime():h:mm tt}";
        UpdateNotice = report.Updated is { } update ? update.Sentence : "";
        Problems = report.Problems.Count == 0 ? "" : string.Join(" ", report.Problems);
        Rows.Sync(report.Items.Select(x => new DriftRow(x)), x => x.Item.Key);
        foreach (var row in Rows) row.Working = busy;
        foreach (var name in new[] { nameof(WindowsLine), nameof(TrackedText), nameof(DriftedText), nameof(HasDrift), nameof(StatusLine), nameof(GoodIconVisibility), nameof(WarnIconVisibility), nameof(ListVisibility), nameof(EmptyVisibility), nameof(EmptyTitle), nameof(EmptyDetail), nameof(ListTitle) }) Changed(name);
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
                Message = outcome.Note is { Length: > 0 } note
                    ? $"{row.Name} is back the way you set it. {note}"
                    : $"{row.Name} is back the way you set it.";
                changed(Touched([row.Item]));
            }
            else if (outcome.Declined)
            {
                Message = "Nothing was changed: the permission prompt was declined.";
            }
            else
            {
                Progress.Add($"Failed: {row.Name}");
                Warn($"{row.Name}: {outcome.Error}");
                log.Write(ActivityLevel.Warning, ActivityArea.App, $"Drift: {row.Name} could not be re-applied", outcome.Error ?? "");
            }
            UpdateOverlay(text: "Checking changes…");
            await RefreshAfterChangeAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Warn($"{row.Name} could not be re-applied: {ex.Message}"); log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift re-apply failed", ex.ToString()); }
        finally { EndOverlay(); Working = false; }
    }

    public async Task ReapplyAllAsync()
    {
        if (Busy) return;
        var items = Rows.Select(x => x.Item).Where(x => x.CanReapply).ToList();
        if (items.Count == 0) return;
        Working = true;
        BeginOverlay(items[0].Name, ReapplyVerb(items[0]), steps: true, counter: $"1 of {items.Count}");
        var stepProgress = new Progress<DriftStepProgress>(p =>
        {
            if (!p.Finished)
            {
                UpdateOverlay(heading: p.Item.Name, text: ReapplyVerb(p.Item), counter: $"{p.Index} of {p.Total}");
            }
            else if (p.Outcome is { Ok: true })
            {
                Progress.Add(p.Item.Name);
            }
            else if (p.Outcome is { Declined: false })
            {
                Progress.Add($"Failed: {p.Item.Name}");
            }
        });
        try
        {
            var batch = await drift.ReapplyAllAsync(items, progress: stepProgress);
            var fixedItems = batch.Results.Where(x => x.Outcome.Ok).Select(x => x.Item).ToList();
            var notes = batch.Results.Where(x => x.Outcome.Ok && !string.IsNullOrWhiteSpace(x.Outcome.Note)).Select(x => x.Outcome.Note!).Distinct().ToList();
            var suffix = notes.Count > 0 ? " " + string.Join(" ", notes) : "";
            Message = batch.Declined
                ? fixedItems.Count > 0 ? $"{fixedItems.Count} put back. The rest was not changed: the permission prompt was declined.{suffix}" : "Nothing was changed: the permission prompt was declined."
                : batch.Failed > 0 ? $"{fixedItems.Count} put back, {batch.Failed} could not be. Open Logs for why.{suffix}" : $"{fixedItems.Count} put back the way you set {(fixedItems.Count == 1 ? "it" : "them")}.{suffix}";
            foreach (var (item, outcome) in batch.Results.Where(x => !x.Outcome.Ok && !x.Outcome.Declined))
                log.Write(ActivityLevel.Warning, ActivityArea.App, $"Drift: {item.Name} could not be re-applied", outcome.Error ?? "");
            if (fixedItems.Count > 0) changed(Touched(fixedItems));
            UpdateOverlay(heading: "Checking for drift", text: "Verifying your changes…", counter: "");
            await RefreshAfterChangeAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Warn($"Re-apply stopped: {ex.Message}"); log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift re-apply failed", ex.ToString()); }
        finally { EndOverlay(); Working = false; }
    }

    public async Task DismissAsync(DriftRow row)
    {
        if (Busy) return;
        Working = true;
        BeginOverlay(row.Name, "Accepting Windows' version…");
        try
        {
            var outcome = await drift.DismissAsync(row.Item);
            Message = outcome.Ok ? $"{row.Name} is left as Windows has it, and is no longer watched." : outcome.Declined ? "Nothing was changed: the permission prompt was declined." : $"{row.Name}: {outcome.Error}";
            if (outcome.Ok) changed(Touched([row.Item]));
            UpdateOverlay(text: "Refreshing list…");
            await RefreshAfterChangeAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Warn($"{row.Name} could not be dismissed: {ex.Message}"); log.Write(ActivityLevel.Warning, ActivityArea.App, "Drift dismiss failed", ex.ToString()); }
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
            BeginOverlay("Export profile", "Reading your tweaks, apps and packages…");
            var inventory = await profiles.ReadInventoryAsync();
            EndOverlay();

            var model = new ProfileExportModel(inventory);
            if (!await showExport(model)) return;
            var path = await pickSave(model.SuggestedFileName);
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!path.EndsWith(TidyProfile.Extension, StringComparison.OrdinalIgnoreCase)) path += TidyProfile.Extension;

            BeginOverlay("Export profile", "Writing .tidywindow file…");
            var profile = profiles.Build(inventory, model.Chosen, model.Name, model.Description);
            await TidyProfileFile.WriteAsync(path, profile);
            var total = model.Chosen.Sum(inventory.Count);
            Message = $"Saved {total:N0} item{(total == 1 ? "" : "s")} to {Path.GetFileName(path)}.";
            log.Write(ActivityLevel.Info, ActivityArea.App, "A profile was exported", $"{path}: {string.Join(", ", model.Chosen.Select(x => $"{x} {inventory.Count(x)}"))}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn($"The profile could not be saved: {ex.Message}");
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

            BeginOverlay("Import profile", "Reading and comparing with this PC…");
            var parse = await TidyProfileFile.ReadAsync(path);
            if (!parse.Ok) { EndOverlay(); await showProblem(Path.GetFileName(path), parse.Errors); return; }
            var plan = await profiles.PlanAsync(parse.Profile!);
            EndOverlay();

            var model = new ProfileImportModel(Path.GetFileName(path), plan, parse.Warnings);
            if (!await showImport(model) || model.Chosen.Count == 0) return;

            BeginOverlay("Importing profile", "Starting…", steps: true);
            var applyProgress = new Progress<ProfileApplyProgress>(p =>
            {
                if (!p.Finished)
                {
                    UpdateOverlay(heading: p.Name, text: SectionVerb(p.Section), counter: p.Total > 1 ? $"{p.Index} of {p.Total}" : "");
                }
                else
                {
                    Progress.Add(p.Ok ? p.Name : $"Failed: {p.Name}");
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
                ? $"{result.Applied} applied. The rest was not changed: the permission prompt was declined."
                : result.Failed > 0 ? $"{result.Applied} applied, {result.Failed} could not be. Open Logs for why." : $"{result.Applied} applied from {Path.GetFileName(path)}.";
            foreach (var line in result.Lines.Where(x => !x.Ok)) log.Write(ActivityLevel.Warning, ActivityArea.App, $"Import: {line.Section} {line.Name} was not applied", line.Message);
            log.Write(ActivityLevel.Info, ActivityArea.App, "A profile was imported", $"{path}: {result.Applied} applied, {result.Failed} failed.");

            var terminal = plan.Sections.Any(x => x.Section == ProfileSection.Terminal && x.Items.Any(i => i.Status == PlanStatus.Manual));
            if (terminal) toasts.Show("drift-terminal", ToastKind.Info, "This profile also had a terminal look", "It installs apps and replaces terminal files, so it is set up from the Terminal tab.", "Open Terminal", () => { openTerminal(); return Task.CompletedTask; }, 14);
            if (result.Applied > 0)
            {
                UpdateOverlay(heading: "Checking for drift", text: "Verifying your setup…", counter: "");
                await RefreshAfterChangeAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Warn($"The profile could not be imported: {ex.Message}");
            log.Write(ActivityLevel.Warning, ActivityArea.App, "A profile could not be imported", ex.ToString());
        }
        finally { EndOverlay(); Working = false; }
    }
}
