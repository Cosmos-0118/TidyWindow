using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>One line of the terminal checklist: what it is, whether it is done, and what the person can do about it.</summary>
public sealed class TerminalRow(string title, string glyph) : ObservableState
{
    private string detail = "", action = "", secondary = "";
    private bool good, canAct, canSecondary;

    public string Title { get; } = title;
    public string Glyph { get; } = glyph;
    public string Detail { get => detail; set => Set(ref detail, value); }
    public bool Good { get => good; set { if (Set(ref good, value)) { Changed(nameof(GoodVisibility)); Changed(nameof(PendingVisibility)); Changed(nameof(StateName)); } } }
    public Visibility GoodVisibility => good ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PendingVisibility => good ? Visibility.Collapsed : Visibility.Visible;
    public string StateName => Title + (good ? L.Get("terminal.done") : L.Get("terminal.not_done"));

    public string Action { get => action; set { if (Set(ref action, value)) { Changed(nameof(ActionVisibility)); Changed(nameof(ActionName)); } } }
    public Visibility ActionVisibility => action.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool CanAct { get => canAct; set => Set(ref canAct, value); }
    public string Secondary { get => secondary; set { if (Set(ref secondary, value)) { Changed(nameof(SecondaryVisibility)); Changed(nameof(SecondaryName)); } } }
    public Visibility SecondaryVisibility => secondary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool CanSecondary { get => canSecondary; set => Set(ref canSecondary, value); }
    public string ActionName => $"{action}: {Title}";
    public string SecondaryName => $"{secondary}: {Title}";

    private bool progressShown, progressIndeterminate;
    private double progressValue;
    public Visibility ProgressVisibility => progressShown ? Visibility.Visible : Visibility.Collapsed;
    public bool ProgressIndeterminate => progressIndeterminate;
    public double ProgressValue => progressValue;

    /// <summary>Shows the bar: filled to <paramref name="percent"/>, or running without an end when it cannot be said how far along the work is.</summary>
    internal void ShowProgress(int? percent)
    {
        progressShown = true; progressIndeterminate = percent is null; progressValue = percent ?? 0;
        Changed(nameof(ProgressVisibility)); Changed(nameof(ProgressIndeterminate)); Changed(nameof(ProgressValue));
    }

    internal void HideProgress()
    {
        progressShown = false; progressIndeterminate = false; progressValue = 0;
        Changed(nameof(ProgressVisibility)); Changed(nameof(ProgressIndeterminate)); Changed(nameof(ProgressValue));
    }

    internal Func<Task>? Run { get; set; }
    internal Func<Task>? RunSecondary { get; set; }
}

/// <summary>The "Configure your terminal" section of Overview: install what the look needs, apply it, and put the old setup back.</summary>
public sealed class TerminalViewModel : ObservableState, IDisposable
{
    private readonly TerminalSetup setup;
    private readonly ICommandRunner runner;
    private readonly OperationQueueViewModel queue;
    private readonly ActivityLog log;
    private readonly ToastCenter toasts;
    private readonly Func<bool> wingetReady;
    private readonly Func<string, string, string, Task<bool>> confirm;
    private readonly FontSession fonts;
    private readonly CancellationTokenSource lifetime = new();
    private TerminalStatus? status;
    private bool busy;
    private string message = "", detail = "";
    private InfoBarSeverity severity = InfoBarSeverity.Informational;

    public TerminalViewModel(TerminalSetup setup, ICommandRunner runner, OperationQueueViewModel queue, ActivityLog log, ToastCenter toasts, Func<bool> wingetReady, Func<string, string, string, Task<bool>> confirm, FontSession fonts)
    {
        this.setup = setup; this.runner = runner; this.queue = queue; this.log = log; this.toasts = toasts; this.wingetReady = wingetReady; this.confirm = confirm; this.fonts = fonts;
        Apps = new(L.Get("terminal.command_line_apps"), "") { Run = InstallAppsAsync, RunSecondary = RemoveAppsAsync };
        Module = new(L.Get("terminal.fuzzy_search_for_powershell"), "") { Run = InstallModuleAsync, RunSecondary = RemoveModuleAsync };
        Font = new(L.Get("terminal.nerd_font"), "") { Run = InstallFontAsync, RunSecondary = RemoveFontAsync };
        Look = new(L.Get("terminal.colours_prompt_and_shortcuts"), "") { Run = ApplyAsync, RunSecondary = RestoreAsync };
        Rows = [Apps, Module, Font, Look];
        Apply(null);
    }

    public TerminalRow Apps { get; }
    public TerminalRow Module { get; }
    public TerminalRow Font { get; }
    public TerminalRow Look { get; }
    public ObservableCollection<TerminalRow> Rows { get; }

    public string Message { get => message; private set { if (Set(ref message, value)) Changed(nameof(MessageVisibility)); } }
    public string Detail { get => detail; private set { if (Set(ref detail, value)) Changed(nameof(DetailVisibility)); } }
    public InfoBarSeverity MessageSeverity => severity;
    public Visibility MessageVisibility => message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DetailVisibility => detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool Busy { get => busy; private set { if (Set(ref busy, value)) Apply(status); } }

    public Task Act(TerminalRow row, bool secondary) => (secondary ? row.RunSecondary : row.Run)?.Invoke() ?? Task.CompletedTask;

    /// <summary>Reads what is installed and applied. Cheap, and safe to call whenever something may have changed.</summary>
    public async Task RefreshAsync()
    {
        if (lifetime.IsCancellationRequested) return;
        TerminalStatus read;
        try { read = await Task.Run(() => setup.Inspect(id => queue.Contains(ManagerKind.Winget, id)), lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (lifetime.IsCancellationRequested) return;
        Apply(read);
    }

    private void Apply(TerminalStatus? value)
    {
        status = value;
        if (value is null)
        {
            foreach (var row in Rows) { row.Detail = L.Get("terminal.checking"); row.Good = false; row.CanAct = false; row.CanSecondary = false; }
            return;
        }
        var pwsh = value.Missing.All(x => x.Command != "pwsh");
        var queued = value.Missing.Count(x => queue.Contains(ManagerKind.Winget, x.WingetId));

        Apps.Good = value.AllTools;
        Apps.Detail = value.AllTools ? L.Format("terminal.all_are_installed", ("toolCount", value.ToolCount)) : L.Format("terminal.of_installed_missing", ("count", value.ToolCount - value.Missing.Count), ("toolCount", value.ToolCount), ("value", string.Join(", ", value.Missing.Select(x => x.Name))));
        Apps.Action = value.AllTools ? "" : queued == value.Missing.Count ? L.Get("terminal.in_the_queue") : L.Format("terminal.install_missing", ("queued", value.Missing.Count - queued));
        Apps.CanAct = !busy && !value.AllTools && queued < value.Missing.Count && wingetReady();
        Apps.Secondary = value.Added.Count > 0 ? L.Format("terminal.remove_added", ("count", value.Added.Count)) : "";
        Apps.CanSecondary = !busy && value.Added.Count > 0 && wingetReady() && !value.Added.Any(x => queue.Contains(ManagerKind.Winget, x.WingetId));

        Module.Good = value.PsFzf;
        Module.Detail = value.PsFzf ? L.Get("terminal.psfzf_is_installed_ctrl_r_searches") : L.Get("terminal.psfzf_adds_ctrl_r_history_search_and_ctrl") + (pwsh ? "" : L.Get("terminal.it_needs_powershell_7_first"));
        Module.Action = value.PsFzf ? "" : busy && working == nameof(Module) ? L.Get("terminal.installing") : L.Get("common.install");
        Module.CanAct = !busy && pwsh && !value.PsFzf;
        Module.Secondary = value.ModuleAdded ? L.Get("common.uninstall") : "";
        Module.CanSecondary = !busy && value.ModuleAdded && pwsh;

        Font.Good = value.Font;
        Font.Detail = busy && working == nameof(Font) ? fontStep : value.Font
            ? L.Format("terminal.is_installed_so_the_icons_in_the_prompt", ("fontFace", TerminalKit.FontFace))
            : L.Format("terminal.the_icons_need_installing_downloads_it", ("fontFace", TerminalKit.FontFace));
        Font.Action = value.Font ? "" : busy && working == nameof(Font) ? L.Get("terminal.installing") : L.Get("terminal.install_font");
        Font.CanAct = !busy && !value.Font;
        Font.Secondary = value.FontAdded ? L.Get("common.uninstall") : "";
        Font.CanSecondary = !busy && value.FontAdded;

        Look.Good = value.LookApplied;
        Look.Detail = value.LookApplied ? L.Get("terminal.applied_powershell_profile_starship")
            : L.Get("terminal.sets_the_powershell_7_profile_the") + (value.TerminalFound ? "" : L.Get("terminal.open_windows_terminal_once_to_include_its"))
            + (value.CanRestore ? "" : L.Get("terminal.your_current_files_are_backed_up_first"));
        Look.Action = value.LookApplied ? L.Get("terminal.applied") : busy && working == nameof(Look) ? L.Get("terminal.applying") : L.Get("common.apply");
        Look.CanAct = !busy && !value.LookApplied;
        Look.Secondary = value.CanRestore ? L.Get("terminal.restore_previous") : "";
        Look.CanSecondary = !busy && value.CanRestore;
        if (value.RestorePoint is { } when) Look.Detail += L.Format("terminal.backed_up", ("localDateTime", when.LocalDateTime.ToString("d MMM, h:mm tt", L.Culture)));
    }

    private string working = "";
    private string fontStep = "";

    private async Task InstallAppsAsync()
    {
        if (lifetime.IsCancellationRequested || status is null || !wingetReady()) return;
        var wanted = status.Missing.Where(x => !queue.Contains(ManagerKind.Winget, x.WingetId)).ToList();
        if (wanted.Count == 0) return;
        // Remembered first, so every app the setup adds can be taken away again, and nothing that was already on the PC ever is.
        setup.RememberInstalled(wanted);
        queue.Enqueue(wanted.Select(x => PackageOperation.Install(x.ToPackage())));
        log.Write(ActivityLevel.Info, ActivityArea.Install, $"Queued {wanted.Count} terminal apps", string.Join(", ", wanted.Select(x => x.WingetId)));
        Show(InfoBarSeverity.Success, L.Plural("terminal.queued_apps_with_winget_follow_them_in", wanted.Count));
        Apply(status);
        await Task.CompletedTask;
    }

    private async Task RemoveAppsAsync()
    {
        if (lifetime.IsCancellationRequested || status is null || !wingetReady()) return;
        var added = status.Added.Where(x => !queue.Contains(ManagerKind.Winget, x.WingetId)).ToList();
        if (added.Count == 0) return;
        if (!await confirm(L.Plural("terminal.uninstall_apps_added_by_this_setup", added.Count),
            L.Get("terminal.only_the_apps_this_setup_installed_are") + string.Join(", ", added.Select(x => x.Name)) + L.Get("terminal.apps_you_already_had_are_never_touched"), L.Get("common.uninstall"))) return;
        queue.Enqueue(added.Select(x => PackageOperation.Manage(new ManagedPackage(ManagerKind.Winget, x.WingetId, x.Name, ""), PackageAction.Uninstall)));
        log.Write(ActivityLevel.Info, ActivityArea.Install, $"Queued removal of {added.Count} terminal apps", string.Join(", ", added.Select(x => x.WingetId)));
        Show(InfoBarSeverity.Success, L.Plural("terminal.queued_uninstalls_follow_them_in_queue", added.Count));
        Apply(status);
    }

    private async Task RemoveModuleAsync()
    {
        if (busy || lifetime.IsCancellationRequested) return;
        if (!await confirm(L.Get("terminal.uninstall_psfzf"), L.Get("terminal.this_removes_the_psfzf_powershell_module"), L.Get("common.uninstall"))) return;
        working = nameof(Module); Busy = true;
        try { Report(await setup.UninstallPsFzfAsync(runner, null, lifetime.Token), L.Get("terminal.psfzf_removal")); }
        finally { Busy = false; working = ""; if (!lifetime.IsCancellationRequested) await RefreshAsync(); }
    }

    private async Task InstallModuleAsync()
    {
        if (busy || lifetime.IsCancellationRequested) return;
        working = nameof(Module); Busy = true;
        try
        {
            var result = await setup.InstallPsFzfAsync(runner, null, lifetime.Token);
            Report(result, "PSFzf");
        }
        finally { Busy = false; working = ""; if (!lifetime.IsCancellationRequested) await RefreshAsync(); }
    }

    private async Task InstallFontAsync()
    {
        if (busy || lifetime.IsCancellationRequested || status is null || status.Font) return;
        if (!await confirm(L.Format("terminal.install", ("fontFace", TerminalKit.FontFace)),
            L.Get("terminal.this_downloads_the_caskaydia_cove_nerd"), L.Get("common.install"))) return;
        // Remembered only when it was missing before, so a font the person already had is never offered for removal.
        await RunFontAsync(progress => fonts.InstallAsync(null, progress, lifetime.Token), L.Get("terminal.nerd_font"), ok => setup.RememberFont(true));
    }

    private async Task RemoveFontAsync()
    {
        if (busy || lifetime.IsCancellationRequested) return;
        if (!await confirm(L.Format("terminal.uninstall", ("fontFace", TerminalKit.FontFace)), L.Get("terminal.this_removes_the_four_font_files_this"), L.Get("common.uninstall"))) return;
        await RunFontAsync(progress => fonts.RemoveAsync(null, progress, lifetime.Token), L.Get("terminal.nerd_font_removal"), ok => setup.RememberFont(false));
    }

    /// <summary>Runs a font change with a progress bar on its row: running without an end while Windows asks for permission, then filling as the helper reports.</summary>
    private async Task RunFontAsync(Func<IProgress<FontProgress>, Task<TerminalResult>> run, string what, Action<TerminalResult> onSuccess)
    {
        if (lifetime.IsCancellationRequested) return;
        // Made here, on the interface thread, so the helper's updates arrive on it.
        var progress = new Progress<FontProgress>(step =>
        {
            if (working != nameof(Font)) return;   // an update that arrives after the work has ended must not bring the bar back
            fontStep = step.Step; Font.Detail = step.Step; Font.ShowProgress(step.Percent);
        });
        working = nameof(Font); fontStep = L.Get("terminal.waiting_for_windows_permission"); Font.ShowProgress(null); Busy = true;
        try
        {
            var result = await run(progress);
            if (result.Ok) onSuccess(result);
            Report(result, what);
        }
        finally { Font.HideProgress(); fontStep = ""; Busy = false; working = ""; if (!lifetime.IsCancellationRequested) await RefreshAsync(); }
    }

    private async Task ApplyAsync()
    {
        if (busy || lifetime.IsCancellationRequested || status is null) return;
        var extra = status.Font ? "" : L.Format("terminal.the_font_is_not_installed_yet_so_icons", ("fontFace", TerminalKit.FontFace));
        if (!await confirm(L.Get("terminal.apply_this_terminal_look"),
            L.Get("terminal.this_replaces_your_powershell_7_profile") + extra, L.Get("common.apply"))) return;
        working = nameof(Look); Busy = true;
        try
        {
            var result = await Task.Run(setup.Apply, lifetime.Token);
            Report(result, L.Get("terminal.terminal_setup"));
        }
        finally { Busy = false; working = ""; if (!lifetime.IsCancellationRequested) await RefreshAsync(); }
    }

    private async Task RestoreAsync()
    {
        if (busy || lifetime.IsCancellationRequested) return;
        if (!await confirm(L.Get("terminal.restore_your_previous_terminal_setup"),
            L.Get("terminal.this_puts_back_the_powershell_profile"), L.Get("common.restore"))) return;
        working = nameof(Look); Busy = true;
        try
        {
            var result = await Task.Run(setup.Restore, lifetime.Token);
            Report(result, L.Get("terminal.terminal_restore"));
        }
        finally { Busy = false; working = ""; if (!lifetime.IsCancellationRequested) await RefreshAsync(); }
    }

    private void Report(TerminalResult result, string what)
    {
        log.Write(result.Ok ? ActivityLevel.Info : ActivityLevel.Warning, ActivityArea.App, result.Message, result.Detail.Length > 0 ? result.Detail : null);
        var shown = result.MessageKey?.Render() ?? result.Message;
        Show(result.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning, shown, result.Detail);
        toasts.Show("terminal:" + what, result.Ok ? ToastKind.Success : ToastKind.Warning, result.Ok ? what + " finished" : what + L.Get("terminal.needs_attention"), shown);
    }

    private void Show(InfoBarSeverity kind, string text, string more = "")
    {
        severity = kind; Changed(nameof(MessageSeverity));
        Message = text; Detail = more;
    }

    // Cancelled but not disposed: a plain CancellationTokenSource owns no unmanaged resources, and late continuations still read lifetime.Token.
    public void Dispose() => lifetime.Cancel();
}
