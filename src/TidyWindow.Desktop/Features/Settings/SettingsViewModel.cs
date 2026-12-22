using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

internal static class SettingsLinks
{
    public const string RepositoryUrl = "https://github.com/Cosmos-0118/TidyWindow";
    public const string IssuesUrl = "https://github.com/Cosmos-0118/TidyWindow/issues";
    public const string ReleasesUrl = "https://github.com/Cosmos-0118/TidyWindow/releases";
    public const string LicenseUrl = "https://github.com/Cosmos-0118/TidyWindow/blob/main/LICENSE";
    public const string BuyMeACoffeeUrl = "https://buymeacoffee.com/cosmos0118";
}

/// <summary>What the sidebar's Updates pill (and the update pop-up) shows for the current state of checking and downloading.</summary>
public enum UpdatePillState { Idle, Checking, UpdateAvailable, UpToDate, Downloading, Failed }

/// <summary>How the person wants to receive an update.</summary>
public enum UpdateDeliveryKind { Installer, PortableZip }

public sealed class ReleaseNoteRow : ObservableState
{
    private bool expanded;

    public ReleaseNoteRow(AppRelease release, bool current, bool latest, bool expanded)
    {
        Release = release;
        this.expanded = expanded;
        CurrentVisibility = current ? Visibility.Visible : Visibility.Collapsed;
        LatestVisibility = latest ? Visibility.Visible : Visibility.Collapsed;
    }

    public AppRelease Release { get; }
    public string Tag => Release.TagName;
    public string Title => string.IsNullOrWhiteSpace(Release.Title) || Release.Title == Release.TagName ? "" : Release.Title;
    public Visibility TitleVisibility => Title.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string When => Release.PublishedAt == default ? "" : Release.PublishedAt.ToLocalTime().ToString("d MMM yyyy");
    public string Notes => string.IsNullOrWhiteSpace(Release.CleanNotes) ? L.Get("settings.no_notes_were_published_with_this_release") : Release.CleanNotes;
    /// <summary>The release's GitHub Markdown as published, or its cleaned notes when the body is empty. Empty when nothing was published.</summary>
    public string Markdown => SettingsViewModel.MarkdownOf(Release);
    public string Url => Release.HtmlUrl;
    public bool IsExpanded => expanded;
    public Visibility CurrentVisibility { get; }
    public Visibility LatestVisibility { get; }

    public void Toggle()
    {
        expanded = !expanded;
        Changed(nameof(IsExpanded));
    }
}

public sealed class SettingsViewModel : ObservableState, IDisposable
{
    private enum Phase { Idle, Checking, Downloading }

    private readonly ActivityLog log;
    private readonly ToastCenter toasts;
    private readonly Func<bool> queueHasWork;
    private readonly Action<Action> post;
    private readonly AppUpdateService updates;
    private readonly Action? beforeInstallLaunch;
    private readonly Action<string> launchInstaller;
    private readonly bool installed;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? download;
    private UpdateCheckResult? result;
    private Phase phase;
    private bool attempted;
    private bool disposed;
    private bool downloadingZip;
    private bool checkFailed;
    private bool deliveryChosen;
    private UpdateDeliveryKind delivery = UpdateDeliveryKind.Installer;
    private string? lastZipPath;
    private bool launched;
    private string lastPillText = "";
    private string error = "";
    private string note = "";
    private DateTimeOffset? checkedAt;
    private readonly DownloadMeter meter = new();
    private int tickPending;
    private bool releasesOpen;
    private readonly Func<WingetDownloaderMode> readDownloader;
    private readonly Func<bool, bool> writeDownloader;
    private bool? fastWinget;
    private string fastWingetNote = "";
    private readonly ElevationSettings? elevationSettings;
    private readonly ElevationBrokerSession? elevationBroker;
    private readonly Action? dropIdleHelpers;
    private bool elevateAtLaunch;
    private string elevationSaveNote = "";

    /// <param name="queueHasWork">Whether anything that changes the PC is running, which the installer closing the app would cut short.</param>
    /// <param name="beforeInstallLaunch">Runs on a background thread just before Setup is started, so the app can let go of what Setup is going to replace (idle administrator helpers).</param>
    /// <param name="launchInstaller">Starts Setup. <see cref="AppUpdateService.LaunchInstaller"/> unless a test supplies its own.</param>
    /// <param name="elevationSettings">Where the "elevate once at launch" choice is kept. Without it the choice is off and cannot be changed.</param>
    /// <param name="elevationBroker">The administrator session the choice controls.</param>
    /// <param name="dropIdleHelpers">Lets go of the tools' administrator helpers that are not in use, so turning the session off takes effect now.</param>
    public SettingsViewModel(ActivityLog log, ToastCenter toasts, Func<bool> queueHasWork, Action<Action> post, AppUpdateService? updates = null, Action? beforeInstallLaunch = null, Action<string>? launchInstaller = null,
        Func<WingetDownloaderMode>? readDownloader = null, Func<bool, bool>? writeDownloader = null, ElevationSettings? elevationSettings = null, ElevationBrokerSession? elevationBroker = null, Action? dropIdleHelpers = null)
    {
        this.elevationSettings = elevationSettings;
        this.elevationBroker = elevationBroker;
        this.dropIdleHelpers = dropIdleHelpers;
        elevateAtLaunch = elevationSettings?.Load().ElevateAtLaunch ?? false;
        if (elevationBroker is not null) elevationBroker.StateChanged += BrokerChanged;
        this.readDownloader = readDownloader ?? (() => WingetDownloaderSettings.ReadMode());
        this.writeDownloader = writeDownloader ?? (useWinInet => WingetDownloaderSettings.SetDownloader(useWinInet));
        this.beforeInstallLaunch = beforeInstallLaunch;
        this.launchInstaller = launchInstaller ?? AppUpdateService.LaunchInstaller;
        this.log = log;
        this.toasts = toasts;
        this.queueHasWork = queueHasWork;
        this.post = post;
        this.updates = updates ?? new AppUpdateService();
        installed = this.updates.IsInstalledBuild();
    }

    public BulkObservableCollection<ReleaseNoteRow> Releases { get; } = [];

    /// <summary>
    /// Whether WinGet downloads directly (WinINet) instead of through Windows' Delivery Optimization. On unless the WinGet settings file says <c>"do"</c>: TidyWindow switches an unset WinGet to the faster way
    /// the first time it installs or updates something.
    /// </summary>
    public bool FastWingetDownloads => fastWinget ??= ReadFast();
    public string FastWingetNote => fastWingetNote;
    public Visibility FastWingetNoteVisibility => fastWingetNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Switches WinGet's downloader, keeping its other settings. When the settings file cannot be written the switch goes back and says why.</summary>
    public void SetFastWingetDownloads(bool fast)
    {
        if (disposed || fast == FastWingetDownloads) return;
        var saved = false;
        try { saved = writeDownloader(fast); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        if (saved) { fastWinget = fast; fastWingetNote = ""; }
        else fastWingetNote = L.Get("settings.wingets_settings_file_could_not_be");
        Changed(nameof(FastWingetDownloads));
        Changed(nameof(FastWingetNote));
        Changed(nameof(FastWingetNoteVisibility));
    }

    private bool ReadFast()
    {
        try { return readDownloader() != WingetDownloaderMode.DeliveryOptimization; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return true; }
    }
    // ---- administrator access: one Windows prompt for the whole session ----

    /// <summary>Whether TidyWindow asks Windows for administrator permission once, when it opens. Off until the person turns it on.</summary>
    public bool ElevateAtLaunch => elevateAtLaunch;
    private ElevationBrokerState BrokerState => elevationBroker?.State ?? ElevationBrokerState.Inactive;
    private bool BrokerOpen => elevationBroker?.IsOpen ?? false;
    public string ElevationNote => elevationSaveNote.Length > 0 ? elevationSaveNote : elevationBroker?.LastError ?? "";
    public Visibility ElevationNoteVisibility => Show(ElevationNote.Length > 0);
    public Visibility ElevationStatusVisibility => Show(elevateAtLaunch || BrokerOpen || BrokerState == ElevationBrokerState.Starting || ElevationNote.Length > 0);
    public string ElevationStatusText => BrokerState switch
    {
        ElevationBrokerState.Active => L.Get("settings.active_for_this_session_tools_wont_ask"),
        ElevationBrokerState.Starting => L.Get("settings.waiting_for_windows_permission_2"),
        ElevationBrokerState.Declined => L.Get("settings.not_active_the_windows_prompt_was"),
        ElevationBrokerState.Failed => L.Get("settings.could_not_start_the_administrator_helper"),
        _ => elevateAtLaunch ? L.Get("settings.not_active_will_ask_next_time_tidywindow") : ""
    };
    public string ElevationSubtitle => ElevationStatusText.Length > 0
        ? ElevationStatusText
        : L.Get("settings.approve_windows_administrator_prompt_once");
    public Visibility ElevationActiveVisibility => Show(BrokerState == ElevationBrokerState.Active);
    public Visibility ElevationDefaultIconVisibility => Show(BrokerState != ElevationBrokerState.Active);
    public Visibility ElevationWarnVisibility => Show(BrokerState is ElevationBrokerState.Declined or ElevationBrokerState.Failed);
    public Visibility ElevationStartingVisibility => Show(BrokerState == ElevationBrokerState.Starting);
    public Visibility ElevationMutedVisibility => Show(BrokerState == ElevationBrokerState.Inactive);
    public Visibility ElevateNowVisibility => Show(elevateAtLaunch && BrokerState is ElevationBrokerState.Inactive or ElevationBrokerState.Declined or ElevationBrokerState.Failed);
    public Visibility DropNowVisibility => Show(BrokerState == ElevationBrokerState.Active);

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Remembers the choice and starts the administrator session now, so the one Windows prompt comes straight away. False when the choice could not be saved, which leaves it off.</summary>
    public async Task<bool> EnableElevateAtLaunchAsync()
    {
        if (disposed || elevationSettings is null) return false;
        try { elevationSettings.Save(new ElevationPreference(true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            elevateAtLaunch = false;
            elevationSaveNote = L.Get("settings.the_setting_could_not_be_saved_so_it") + ex.Message;
            NotifyElevation();
            return false;
        }
        elevateAtLaunch = true;
        elevationSaveNote = "";
        log.Write(ActivityLevel.Info, ActivityArea.App, "Administrator session at launch turned on", "TidyWindow asks Windows for administrator permission once, when it opens.");
        NotifyElevation();
        await ElevateNowAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>Forgets the choice and lets go of the administrator session and the idle helpers now. Turning protection back on needs no warning.</summary>
    public void DisableElevateAtLaunch()
    {
        if (disposed) return;
        try
        {
            elevationSettings?.Save(new ElevationPreference(false));
            elevationSaveNote = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            elevationSaveNote = L.Get("settings.the_setting_could_not_be_saved_so") + ex.Message;
        }
        elevateAtLaunch = false;
        CloseElevation();
        log.Write(ActivityLevel.Info, ActivityArea.App, "Administrator session at launch turned off", "Each tool asks Windows for permission when it needs it.");
        NotifyElevation();
    }

    /// <summary>Starts the administrator session now (the one Windows prompt) when the choice is on but nothing is running.</summary>
    public async Task ElevateNowAsync()
    {
        if (disposed || elevationBroker is null) return;
        // Asking for permission waits for the person, so it never runs on the interface thread.
        var opened = await Task.Run(() => elevationBroker.OpenAsync()).ConfigureAwait(false);
        if (disposed) return;
        if (opened) log.Write(ActivityLevel.Info, ActivityArea.App, "Administrator session started", "Tools no longer ask for permission until TidyWindow is closed.");
        else if (elevationBroker.State == ElevationBrokerState.Declined) log.Write(ActivityLevel.Info, ActivityArea.App, "Administrator prompt was declined", "TidyWindow will ask Windows for permission only when a tool needs it.");
        else if (elevationBroker.State == ElevationBrokerState.Failed) log.Write(ActivityLevel.Warning, ActivityArea.App, "Administrator session could not start", elevationBroker.LastError);
        post(NotifyElevation);
    }

    /// <summary>Ends this session's administrator access now. The choice stays on, so the next launch asks again.</summary>
    public void DropElevationNow()
    {
        if (disposed) return;
        CloseElevation();
        log.Write(ActivityLevel.Info, ActivityArea.App, "Administrator session ended", "Each tool asks Windows for permission when it needs it, until the next launch.");
        NotifyElevation();
    }

    private void CloseElevation()
    {
        elevationBroker?.Close();
        try { dropIdleHelpers?.Invoke(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
    }

    private void BrokerChanged()
    {
        if (!disposed) post(NotifyElevation);
    }

    private void NotifyElevation()
    {
        if (disposed) return;
        Changed(nameof(ElevateAtLaunch));
        Changed(nameof(ElevationNote));
        Changed(nameof(ElevationNoteVisibility));
        Changed(nameof(ElevationStatusVisibility));
        Changed(nameof(ElevationStatusText));
        Changed(nameof(ElevationSubtitle));
        Changed(nameof(ElevationActiveVisibility));
        Changed(nameof(ElevationDefaultIconVisibility));
        Changed(nameof(ElevationWarnVisibility));
        Changed(nameof(ElevationStartingVisibility));
        Changed(nameof(ElevationMutedVisibility));
        Changed(nameof(ElevateNowVisibility));
        Changed(nameof(DropNowVisibility));
    }
    public bool ReleasesOpen => releasesOpen;
    public bool QueueBusy => queueHasWork();
    public string CurrentVersionText => "v" + updates.CurrentVersion;
    public string InstallKind => installed ? L.Get("settings.installed_with_setup") : L.Get("settings.portable_copy");
    public string LatestVersionText => result?.LatestRelease is { } latest ? "v" + latest.Version : "—";
    public string Headline => phase switch
    {
        Phase.Checking => L.Get("settings.checking_for_updates"),
        Phase.Downloading => result?.LatestRelease is { } target ? L.Format("settings.downloading_tidywindow", ("version", target.Version)) : L.Get("settings.downloading_the_update"),
        _ when result is { UpdateAvailable: true, LatestRelease: { } next } => L.Format("settings.tidywindow_is_available", ("version", next.Version)),
        _ when error.Length > 0 => L.Get("settings.couldnt_check_for_updates"),
        _ when result?.LatestRelease is not null => L.Get("settings.tidywindow_is_up_to_date"),
        _ => L.Get("settings.updates")
    };
    public Visibility UpdateVisibility => result?.UpdateAvailable == true ? Visibility.Visible : Visibility.Collapsed;
    public string StatusDetail => phase switch
    {
        Phase.Checking => L.Get("settings.checking_github_for_a_newer_release"),
        Phase.Downloading => downloadingZip ? L.Get("settings.downloading_the_portable_zip") : L.Get("settings.downloading_the_installer"),
        _ when error.Length > 0 => error,
        _ when note.Length > 0 => note,
        _ when result?.LatestRelease is null && result is not null => L.Get("settings.no_tidywindow_5_release_was_found_on"),
        _ when result is { UpdateAvailable: true } => "",
        _ when result is { LatestRelease: { } found } && found.Version == updates.CurrentVersion => checkedAt is DateTimeOffset stamp
            ? L.Format("settings.this_is_the_latest_release_checked", ("toLocalTime", stamp.ToLocalTime().ToString("t", L.Culture)))
            : L.Get("settings.this_is_the_latest_release"),
        _ when result?.LatestRelease is { } older => L.Format("settings.this_build_is_newer_than_the_latest", ("tagName", older.TagName)),
        _ => L.Get("settings.not_checked_yet")
    };
    public Visibility StatusGoodVisibility => result is { UpdateAvailable: false, LatestRelease: { } found } && found.Version == updates.CurrentVersion && error.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusWarnVisibility => result?.UpdateAvailable == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusMutedVisibility => StatusGoodVisibility == Visibility.Collapsed && StatusWarnVisibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NormalDetailVisibility => (phase == Phase.Idle && error.Length > 0) || StatusDetail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ErrorVisibility => error.Length > 0 && phase == Phase.Idle ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CheckingVisibility => phase == Phase.Checking ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CheckVisibility => phase == Phase.Idle && result?.UpdateAvailable != true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RecheckVisibility => phase == Phase.Idle && result?.UpdateAvailable == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CancelVisibility => phase == Phase.Downloading ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProgressVisibility => phase == Phase.Downloading ? Visibility.Visible : Visibility.Collapsed;
    public string DownloadText => result?.LatestRelease is { } latest ? L.Format("settings.update_to_v", ("version", latest.Version)) : L.Get("common.update");
    public Visibility InstallerPrimaryVisibility => CanInstall && installed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InstallerSecondaryVisibility => CanInstall && !installed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ZipVisibility => phase == Phase.Idle && !installed && result is { UpdateAvailable: true, LatestRelease.PortableAsset: not null } ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReleasePageVisibility => phase == Phase.Idle && result?.UpdateAvailable == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActionButtonsVisibility => phase == Phase.Idle && result?.UpdateAvailable == true ? Visibility.Visible : Visibility.Collapsed;
    public string ReleasePageUrl => result?.LatestRelease?.HtmlUrl is { Length: > 0 } url ? url : SettingsLinks.ReleasesUrl;

    // ---- the sidebar pill and the update pop-up ----

    public UpdatePillState PillState => phase switch
    {
        Phase.Checking => UpdatePillState.Checking,
        Phase.Downloading => UpdatePillState.Downloading,
        _ when checkFailed => UpdatePillState.Failed,
        _ when result?.UpdateAvailable == true => UpdatePillState.UpdateAvailable,
        _ when result is not null => UpdatePillState.UpToDate,
        _ => UpdatePillState.Idle
    };

    public string PillText => PillState switch
    {
        UpdatePillState.Checking => L.Get("settings.checking"),
        UpdatePillState.UpdateAvailable => L.Get("settings.update_available"),
        UpdatePillState.UpToDate => L.Get("settings.up_to_date"),
        UpdatePillState.Downloading => meter.Percent() is { Length: > 0 } percent ? L.Format("settings.downloading", ("percent", percent)) : L.Get("settings.downloading_2"),
        UpdatePillState.Failed => L.Get("settings.check_failed"),
        _ => L.Get("settings.check_for_updates")
    };

    public string PillTooltip => PillState switch
    {
        UpdatePillState.Checking => L.Get("settings.checking_github_for_a_newer_release"),
        UpdatePillState.UpdateAvailable => L.Format("settings.tidywindow_is_available_click_to_view", ("latestVersionText", LatestVersionText)),
        UpdatePillState.UpToDate => L.Format("settings.tidywindow_is_the_latest_release_click_to", ("currentVersionText", CurrentVersionText)),
        UpdatePillState.Downloading => L.Format("settings.downloading_tidywindow_click_to_view_or", ("latestVersionText", LatestVersionText)),
        UpdatePillState.Failed => L.Format("settings.click_to_try_again", ("error", error.Length > 0 ? error : L.Get("settings.the_check_failed"))),
        _ => L.Get("settings.check_github_for_a_newer_release_of")
    };

    /// <summary>Whether the orb should show its dot: an update is waiting, or one is being downloaded.</summary>
    public bool HasUpdateIndicator => PillState is UpdatePillState.UpdateAvailable or UpdatePillState.Downloading;
    public bool IsChecking => phase == Phase.Checking;
    public bool IsDownloading => phase == Phase.Downloading;
    public bool UpdateAvailable => result?.UpdateAvailable == true;
    public AppRelease? LatestRelease => result?.LatestRelease;
    public bool IsInstalledBuild => installed;

    /// <summary>The GitHub Markdown of the latest release, or its cleaned notes when the body is empty; empty when there is no release.</summary>
    public string LatestNotesMarkdown => result?.LatestRelease is { } latest ? MarkdownOf(latest) : "";

    internal static string MarkdownOf(AppRelease release) =>
        !string.IsNullOrWhiteSpace(release.Body) ? release.Body : release.CleanNotes ?? "";

    public UpdateDeliveryKind SelectedDelivery => delivery;
    public bool InstallerAvailable => result?.LatestRelease?.InstallerAsset is not null;
    public bool PortableAvailable => result?.LatestRelease?.PortableAsset is not null;
    /// <summary>An installed copy is best updated by Setup, which replaces it in place.</summary>
    public bool InstallerRecommended => installed && InstallerAvailable;
    /// <summary>A portable copy has nothing for Setup to replace, so the ZIP is the match.</summary>
    public bool PortableRecommended => !installed && PortableAvailable;
    public string InstallerFileName => result?.LatestRelease?.InstallerAsset?.Name ?? "";
    public string InstallerSizeText => FormatSize(result?.LatestRelease?.InstallerAsset?.SizeBytes ?? 0);
    public string InstallerDetailText => Detail(result?.LatestRelease?.InstallerAsset);
    public string PortableFileName => result?.LatestRelease?.PortableAsset?.Name ?? "";
    public string PortableSizeText => FormatSize(result?.LatestRelease?.PortableAsset?.SizeBytes ?? 0);
    public string PortableDetailText => Detail(result?.LatestRelease?.PortableAsset);
    public string PrimaryActionText => delivery == UpdateDeliveryKind.Installer
        ? (result?.LatestRelease is { } latest ? L.Format("settings.install_v", ("version", latest.Version)) : L.Get("common.install"))
        : L.Get("settings.download_zip");
    public string DownloadLabel => downloadingZip ? L.Get("settings.downloading_portable_zip") : L.Get("settings.downloading_installer");
    /// <summary>Where the portable ZIP landed once it has downloaded; null until then, and again once another check or download starts.</summary>
    public string? LastDownloadedZipPath => lastZipPath;
    /// <summary>Whether Setup has just been started by the last download, so the update pop-up can close.</summary>
    public bool InstallerLaunched => launched;
    public bool CanStartSelectedDownload => phase == Phase.Idle && (delivery == UpdateDeliveryKind.Installer ? InstallerAvailable : PortableAvailable);

    /// <summary>Chooses the installer or the portable ZIP. Not while a download runs.</summary>
    public void SelectDelivery(UpdateDeliveryKind kind)
    {
        if (disposed || phase == Phase.Downloading) return;
        deliveryChosen = true;
        if (delivery == kind) return;
        delivery = kind;
        NotifyDelivery();
    }

    /// <summary>Downloads whichever of the installer and the ZIP is selected. The installer then starts (answering null); the ZIP answers the file it saved, or null when it did not.</summary>
    public async Task<string?> DownloadSelectedAsync()
    {
        if (delivery == UpdateDeliveryKind.Installer)
        {
            await DownloadAndLaunchAsync();
            return null;
        }
        return await DownloadPortableAsync();
    }

    private UpdateDeliveryKind Recommended() =>
        installed && InstallerAvailable ? UpdateDeliveryKind.Installer
        : PortableAvailable ? UpdateDeliveryKind.PortableZip
        : UpdateDeliveryKind.Installer;

    private bool Available(UpdateDeliveryKind kind) => kind == UpdateDeliveryKind.Installer ? InstallerAvailable : PortableAvailable;

    private static string Detail(AppReleaseAsset? asset) =>
        asset is null ? "" : asset.SizeBytes > 0 ? $"{asset.Name} · {FormatSize(asset.SizeBytes)}" : asset.Name;

    /// <summary>"42.8 MB", "310.0 KB" or "512 B"; empty when the size is not known.</summary>
    internal static string FormatSize(long bytes) => bytes switch
    {
        <= 0 => "",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => (bytes / 1024d).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " KB",
        _ => (bytes / (1024d * 1024d)).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " MB"
    };
    public double DownloadFraction => meter.Fraction;
    public bool DownloadIndeterminate => meter.Indeterminate;
    public string DownloadProgressText => meter.Progress();
    public string DownloadPaceText => meter.Pace();
    public string DownloadPercentText => meter.Percent();
    public string ReleasesChevron => releasesOpen ? "" : "";
    public string ReleasesChevronIcon => releasesOpen ? "ChevronUp" : "ChevronDown";
    /// <summary>The About card's update link: opens the update window when there is something to see, otherwise runs a check.</summary>
    public bool SettingsUpdateOpensDialog => phase == Phase.Downloading || result?.UpdateAvailable == true;
    public string SettingsUpdateActionText => SettingsUpdateOpensDialog ? L.Get("settings.view") : L.Get("settings.check");
    public Visibility SettingsUpdateActionVisibility => phase == Phase.Checking ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ReleasesBodyVisibility => releasesOpen ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReleasesLoadingVisibility => phase == Phase.Checking && Releases.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReleasesEmptyVisibility => phase != Phase.Checking && Releases.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReleasesListVisibility => Releases.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string ReleasesEmptyTitle => error.Length > 0 ? L.Get("settings.release_notes_could_not_be_loaded") : L.Get("settings.no_release_notes_yet");
    public string ReleasesEmptyDetail => error.Length > 0 ? L.Get("settings.check_your_connection_and_try_again") : L.Get("settings.they_load_when_github_is_checked");
    private bool CanInstall => phase == Phase.Idle && result is { UpdateAvailable: true, LatestRelease.InstallerAsset: not null };

    /// <summary>Loads the release list when it is empty and nothing is running, for the Release notes card opened before any check.</summary>
    public Task EnsureReleasesAsync() => Releases.Count == 0 && phase == Phase.Idle ? CheckAsync() : Task.CompletedTask;

    public async Task EnsureLoadedAsync()
    {
        if (attempted || phase != Phase.Idle) return;
        attempted = true;
        await CheckAsync();
    }

    public async Task CheckAsync()
    {
        if (phase != Phase.Idle) return;
        phase = Phase.Checking;
        error = "";
        note = "";
        checkFailed = false;
        lastZipPath = null;
        launched = false;
        Notify();
        try
        {
            var next = await updates.CheckAsync(lifetime.Token).ConfigureAwait(false);
            post(() => Apply(next));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        // Whatever went wrong, the panel must not stay on "Checking" with its button gone: every failure ends the check and says so.
        catch (Exception ex) { post(() => FailCheck(ex)); }
    }

    public Task DownloadAndLaunchAsync() => RunDownload(zip: false, launch: true);

    public async Task<string?> DownloadPortableAsync()
    {
        var path = await RunDownload(zip: true, launch: false);
        return path;
    }

    public void CancelDownload() => download?.Cancel();

    public void ToggleReleases()
    {
        releasesOpen = !releasesOpen;
        Changed(nameof(ReleasesOpen));
        Changed(nameof(ReleasesChevron));
        Changed(nameof(ReleasesChevronIcon));
        Changed(nameof(ReleasesBodyVisibility));
    }

    /// <param name="logged">The title in English, for the log.</param>
    public void Report(string title, string detail, string logged)
    {
        if (disposed) return;
        log.Write(ActivityLevel.Warning, ActivityArea.App, logged, detail);
        toasts.Show("settings-link", ToastKind.Warning, title, ToastCenter.Flat(detail));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (elevationBroker is not null) elevationBroker.StateChanged -= BrokerChanged;
        lifetime.Cancel();
        download?.Cancel();
    }

    private async Task<string?> RunDownload(bool zip, bool launch)
    {
        if (disposed || phase != Phase.Idle) return null;
        var asset = zip ? result?.LatestRelease?.PortableAsset : result?.LatestRelease?.InstallerAsset;
        if (asset is null) return null;
        download = new CancellationTokenSource();
        var token = download.Token;
        downloadingZip = zip;
        phase = Phase.Downloading;
        error = "";
        note = "";
        lastZipPath = null;
        launched = false;
        meter.Reset(asset.SizeBytes > 0 ? asset.SizeBytes : null);
        Notify();
        using var animation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _ = AnimateAsync(animation.Token);
        // Without a checksum from the release the download is checked by its size and file type only, which is worth knowing when something goes wrong later.
        if (asset.Sha256 is null) log.Write(ActivityLevel.Warning, ActivityArea.App, "The update's checksum was not published", $"GitHub lists no SHA-256 for {asset.Name}, so the download is checked by size and file type only.");
        // Not Progress<T>: that posts every report to the UI thread, hundreds a second. The meter just takes the number; the timer below draws it.
        var progress = new DirectProgress(report => meter.Report(report.BytesReceived, report.TotalBytes));
        try
        {
            var path = zip
                ? await updates.DownloadPortableAsync(asset, progress, token).ConfigureAwait(false)
                : await updates.DownloadInstallerAsync(asset, progress, token).ConfigureAwait(false);
            if (launch)
            {
                // Whatever Setup is about to replace is let go of first; a failure here must never stop the update.
                try { beforeInstallLaunch?.Invoke(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { log.Write(ActivityLevel.Warning, ActivityArea.App, "Preparing for the update failed", ex.Message); }
                try { launchInstaller(path); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException or InvalidOperationException)
                {
                    post(() => FailDownload(ex, L.Get("settings.the_installer_downloaded_but_it_could_not"), "The installer downloaded, but it could not start."));
                    return path;
                }
            }
            post(() => FinishDownload(path, launch));
            return path;
        }
        catch (OperationCanceledException)
        {
            post(() => StopDownload(L.Get("settings.download_cancelled")));
            return null;
        }
        // A stalled connection, a checksum that does not match, or anything unforeseen: the panel goes back to idle and says what happened.
        catch (Exception ex)
        {
            post(() => FailDownload(ex, L.Get("settings.the_update_could_not_be_downloaded"), "The update could not be downloaded."));
            return null;
        }
        finally { animation.Cancel(); }
    }

    private sealed class DirectProgress(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }

    /// <summary>Redraws the download numbers about thirty times a second until the download ends.</summary>
    private async Task AnimateAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var last = TimeSpan.Zero;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var now = clock.Elapsed;
                var step = (now - last).TotalSeconds;
                last = now;
                // A busy UI thread skips frames rather than queueing them.
                if (Interlocked.Exchange(ref tickPending, 1) == 1) continue;
                post(() => { Interlocked.Exchange(ref tickPending, 0); Tick(step); });
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Tick(double seconds)
    {
        if (disposed || phase != Phase.Downloading) return;
        meter.Tick(seconds);
        Changed(nameof(DownloadFraction));
        Changed(nameof(DownloadIndeterminate));
        Changed(nameof(DownloadProgressText));
        Changed(nameof(DownloadPaceText));
        Changed(nameof(DownloadPercentText));
        // The pill shows the percentage, but only the whole numbers; the rest of the ticks change nothing it draws.
        if (PillText != lastPillText) NotifyPill();
    }

    private void NotifyPill()
    {
        lastPillText = PillText;
        foreach (var name in new[] { nameof(PillState), nameof(PillText), nameof(PillTooltip), nameof(HasUpdateIndicator), nameof(IsChecking), nameof(IsDownloading), nameof(UpdateAvailable) }) Changed(name);
    }

    private void NotifyDelivery()
    {
        foreach (var name in new[] { nameof(SelectedDelivery), nameof(PrimaryActionText), nameof(CanStartSelectedDownload) }) Changed(name);
    }

    private void Apply(UpdateCheckResult next)
    {
        if (disposed) return;
        var hadRows = Releases.Count > 0;
        // Every release starts collapsed; a refresh keeps whichever ones the person had opened.
        var open = Releases.Where(x => x.IsExpanded).Select(x => x.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
        result = next;
        phase = Phase.Idle;
        error = "";
        note = "";
        checkFailed = false;
        checkedAt = DateTimeOffset.Now;
        // An untouched choice follows the recommendation; a choice the person made stays unless this release has no such file.
        if (!deliveryChosen || !Available(delivery)) delivery = Recommended();
        var latest = next.LatestRelease?.TagName;
        Releases.Reset(next.RecentReleases.Select(release =>
        {
            var current = release.Version == next.CurrentVersion;
            var expanded = hadRows && open.Contains(release.TagName);
            return new ReleaseNoteRow(release, current, release.TagName == latest, expanded);
        }));
        Notify();
    }
    private void FailCheck(Exception ex)
    {
        if (disposed) return;
        phase = Phase.Idle;
        error = Explain(ex);
        checkFailed = true;
        log.Write(ActivityLevel.Warning, ActivityArea.App, "Could not check for updates", ex.Message);
        Notify();
    }

    private void FinishDownload(string path, bool launch)
    {
        if (disposed) return;
        phase = Phase.Idle;
        lastZipPath = launch ? null : path;
        launched = launch;
        note = launch
            ? L.Get("settings.the_installer_is_starting_tidywindow")
            : L.Format("settings.portable_zip_downloaded_to", ("path", path));
        log.Write(ActivityLevel.Success, ActivityArea.App, launch ? "Update installer started" : "Portable update downloaded", path);
        toasts.Show("settings-update", launch ? ToastKind.Info : ToastKind.Success, launch ? L.Get("settings.starting_the_installer") : L.Get("settings.portable_zip_downloaded"),
            launch ? L.Get("settings.tidywindow_closes_if_setup_needs_to") : L.Get("settings.the_folder_opens_so_you_can_extract_it"), seconds: 12);
        Notify();
    }

    private void FailDownload(Exception ex, string title, string logged)
    {
        if (disposed) return;
        phase = Phase.Idle;
        error = title + " " + Explain(ex);
        log.Write(ActivityLevel.Warning, ActivityArea.App, logged, ex.Message);
        toasts.Show("settings-update", ToastKind.Warning, title, ToastCenter.Flat(LocalizableText.Describe(ex)));
        Notify();
    }

    private void StopDownload(string message)
    {
        if (disposed) return;
        phase = Phase.Idle;
        error = "";
        note = message;
        Notify();
    }

    private void Notify()
    {
        if (disposed) return;
        foreach (var name in new[]
        {
            nameof(CurrentVersionText), nameof(InstallKind), nameof(LatestVersionText), nameof(Headline), nameof(UpdateVisibility), nameof(StatusDetail),
            nameof(StatusGoodVisibility), nameof(StatusWarnVisibility), nameof(StatusMutedVisibility),
            nameof(SettingsUpdateActionText), nameof(SettingsUpdateActionVisibility), nameof(SettingsUpdateOpensDialog),
            nameof(NormalDetailVisibility), nameof(ErrorVisibility), nameof(CheckingVisibility), nameof(CheckVisibility), nameof(RecheckVisibility), nameof(CancelVisibility),
            nameof(ProgressVisibility), nameof(DownloadText), nameof(InstallerPrimaryVisibility), nameof(InstallerSecondaryVisibility),
            nameof(ZipVisibility), nameof(ReleasePageVisibility), nameof(ActionButtonsVisibility), nameof(ReleasePageUrl),
            nameof(DownloadFraction), nameof(DownloadIndeterminate), nameof(DownloadProgressText), nameof(DownloadPaceText), nameof(DownloadPercentText),
            nameof(ReleasesLoadingVisibility), nameof(ReleasesEmptyVisibility), nameof(ReleasesListVisibility), nameof(ReleasesEmptyTitle), nameof(ReleasesEmptyDetail),
            nameof(LatestRelease), nameof(LatestNotesMarkdown), nameof(InstallerAvailable), nameof(PortableAvailable), nameof(InstallerRecommended), nameof(PortableRecommended),
            nameof(InstallerFileName), nameof(InstallerSizeText), nameof(InstallerDetailText), nameof(PortableFileName), nameof(PortableSizeText), nameof(PortableDetailText),
            nameof(DownloadLabel), nameof(LastDownloadedZipPath), nameof(InstallerLaunched), nameof(SelectedDelivery), nameof(PrimaryActionText), nameof(CanStartSelectedDownload)
        }) Changed(name);
        NotifyPill();
    }

    private static string Explain(Exception ex) => ex switch
    {
        TimeoutException { Message.Length: > 0 } slow => slow.Message,
        TimeoutException => L.Get("settings.github_took_too_long_to_answer_try_again"),
        HttpRequestException => L.Get("settings.github_could_not_be_reached_check_your"),
        InvalidOperationException { Message.Length: > 0 } invalid => invalid.Message,
        InvalidDataException { Message.Length: > 0 } unusable => unusable.Message,
        _ => L.Get("settings.the_update_information_could_not_be_read")
    };
}
