using System.ComponentModel;
using System.Net;
using Microsoft.UI.Xaml;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class SettingsViewModelTests : IDisposable
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(15);
    private static readonly byte[] Setup = [(byte)'M', (byte)'Z', 1, 2, 3, 4];
    private static readonly byte[] Zip = [(byte)'P', (byte)'K', 3, 4];

    private const string Releases = """
    [
      {"tag_name":"v5.1.0","name":"TidyWindow 5.1.0","draft":false,"prerelease":false,"published_at":"2026-10-01T00:00:00Z","html_url":"https://github.com/Cosmos-0118/TidyWindow/releases/tag/v5.1.0","body":"Notes","assets":[
        {"name":"TidyWindow-Setup-5.1.0.exe","browser_download_url":"https://github.com/Cosmos-0118/TidyWindow/releases/download/v5.1.0/TidyWindow-Setup-5.1.0.exe","size":6},
        {"name":"TidyWindow-5.1.0-win-x64.zip","browser_download_url":"https://github.com/Cosmos-0118/TidyWindow/releases/download/v5.1.0/TidyWindow-5.1.0-win-x64.zip","size":4}
      ]}
    ]
    """;

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-settings-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> owned = [];

    public SettingsViewModelTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        foreach (var item in owned) item.Dispose();
        try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Answers the release list with one newer release and every download with the matching file.</summary>
    private sealed class GitHub(byte[]? setup = null, string? releases = null, HttpStatusCode? failWith = null, Task? holdList = null, Task? holdFile = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!.AbsoluteUri;
            if (address == AppUpdateServiceUrl)
            {
                if (holdList is not null) await holdList;
                return failWith is { } status ? new HttpResponseMessage(status) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releases ?? Releases) };
            }
            if (holdFile is not null) await holdFile;
            var body = address.EndsWith(".zip", StringComparison.Ordinal) ? Zip : setup ?? Setup;
            var content = new ByteArrayContent(body);
            content.Headers.ContentLength = body.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private const string AppUpdateServiceUrl = "https://api.github.com/repos/Cosmos-0118/TidyWindow/releases?per_page=10";

    private SettingsViewModel Model(Func<bool>? queueHasWork = null, Action? before = null, Action<string>? launch = null, byte[]? setup = null,
        bool installed = true, string? releases = null, HttpStatusCode? failWith = null, Task? holdList = null, Task? holdFile = null)
    {
        var http = new HttpClient(new GitHub(setup, releases, failWith, holdList, holdFile)) { Timeout = Timeout.InfiniteTimeSpan };
        owned.Add(http);
        var service = new AppUpdateService(http, new Version(5, 0, 0), () => installed, folder);
        var log = new ActivityLog();
        var toasts = new ToastCenter(action => action(), log);
        owned.Add(toasts);
        // Everything the model posts to the window runs on the spot, so a finished await means the model has settled.
        var model = new SettingsViewModel(log, toasts, queueHasWork ?? (() => false), action => action(), service, before, launch ?? (_ => { }));
        owned.Add(model);
        return model;
    }

    private SettingsViewModel DownloaderModel(Func<WingetDownloaderMode> read, Func<bool, bool> write)
    {
        var http = new HttpClient(new GitHub()) { Timeout = Timeout.InfiniteTimeSpan };
        owned.Add(http);
        var log = new ActivityLog();
        var toasts = new ToastCenter(action => action(), log);
        owned.Add(toasts);
        var model = new SettingsViewModel(log, toasts, () => false, action => action(), new AppUpdateService(http, new Version(5, 0, 0), () => true, folder), readDownloader: read, writeDownloader: write);
        owned.Add(model);
        return model;
    }

    [Theory]
    [InlineData(WingetDownloaderMode.Default, true)]
    [InlineData(WingetDownloaderMode.WinInet, true)]
    [InlineData(WingetDownloaderMode.DeliveryOptimization, false)]
    public void TheFastWingetSwitchReadsWhatWingetIsSetTo(WingetDownloaderMode mode, bool on)
    {
        Assert.Equal(on, DownloaderModel(() => mode, _ => true).FastWingetDownloads);
    }

    [Fact]
    public void TheFastWingetSwitchWritesTheChoiceAndTellsTheViewWhenItCannot()
    {
        var written = new List<bool>();
        var allowed = true;
        var model = DownloaderModel(() => WingetDownloaderMode.Default, useWinInet => { written.Add(useWinInet); return allowed; });
        var changed = new List<string?>();
        ((INotifyPropertyChanged)model).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        model.SetFastWingetDownloads(true);
        Assert.Empty(written);

        model.SetFastWingetDownloads(false);
        Assert.Equal([false], written);
        Assert.False(model.FastWingetDownloads);
        Assert.Equal(Visibility.Collapsed, model.FastWingetNoteVisibility);
        Assert.Contains(nameof(SettingsViewModel.FastWingetDownloads), changed);

        allowed = false;
        model.SetFastWingetDownloads(true);
        Assert.False(model.FastWingetDownloads);
        Assert.Contains("could not be changed", model.FastWingetNote);
        Assert.Equal(Visibility.Visible, model.FastWingetNoteVisibility);

        allowed = true;
        model.SetFastWingetDownloads(true);
        Assert.True(model.FastWingetDownloads);
        Assert.Equal("", model.FastWingetNote);
    }

    [Fact]
    public void QueueBusyFollowsWhetherAnythingThatChangesThePcIsRunning()
    {
        var busy = false;
        var model = Model(() => busy);

        Assert.False(model.QueueBusy);
        busy = true;
        Assert.True(model.QueueBusy);
        busy = false;
        Assert.False(model.QueueBusy);
    }

    [Fact]
    public async Task TheAppLetsGoOfWhatSetupWillReplaceRightBeforeStartingSetup()
    {
        var steps = new List<string>();
        var model = Model(before: () => steps.Add("before"), launch: path => steps.Add("launch " + Path.GetFileName(path)));
        await model.CheckAsync();

        await model.DownloadAndLaunchAsync().WaitAsync(Step);

        Assert.Equal(["before", "launch TidyWindow-Setup-5.1.0.exe"], steps);
        Assert.Contains("The installer is starting", model.StatusDetail);
    }

    [Fact]
    public async Task StartingSetupWorksWhenThereIsNothingToLetGoOf()
    {
        var started = new List<string>();
        var model = Model(before: null, launch: started.Add);
        await model.CheckAsync();

        await model.DownloadAndLaunchAsync().WaitAsync(Step);

        Assert.EndsWith("TidyWindow-Setup-5.1.0.exe", Assert.Single(started));
        Assert.Contains("The installer is starting", model.StatusDetail);
    }

    [Fact]
    public async Task APreparationThatFailsNeverStopsTheUpdate()
    {
        var started = new List<string>();
        var model = Model(before: () => throw new IOException("a helper would not close"), launch: started.Add);
        await model.CheckAsync();

        await model.DownloadAndLaunchAsync().WaitAsync(Step);

        Assert.Single(started);
        Assert.Contains("The installer is starting", model.StatusDetail);
        Assert.Equal(Visibility.Collapsed, model.ErrorVisibility);
    }

    [Fact]
    public async Task SetupThatCannotStartIsReportedAfterTheAppHasLetGo()
    {
        var steps = new List<string>();
        var model = Model(before: () => steps.Add("before"), launch: _ => throw new Win32Exception("Setup is blocked"));
        await model.CheckAsync();

        await model.DownloadAndLaunchAsync().WaitAsync(Step);

        Assert.Equal(["before"], steps);
        Assert.Equal(Visibility.Visible, model.ErrorVisibility);
        Assert.Contains("could not start", model.StatusDetail);
    }

    [Fact]
    public async Task NothingIsLetGoOfWhenTheDownloadItselfFails()
    {
        var steps = new List<string>();
        // Not an executable, so the download is refused before Setup could start.
        var model = Model(before: () => steps.Add("before"), launch: _ => steps.Add("launch"), setup: [1, 2, 3, 4, 5, 6]);
        await model.CheckAsync();

        await model.DownloadAndLaunchAsync().WaitAsync(Step);

        Assert.Empty(steps);
        Assert.Equal(Visibility.Visible, model.ErrorVisibility);
    }

    [Fact]
    public async Task ThePortableDownloadNeverStartsSetupOrLetsGoOfAnything()
    {
        var steps = new List<string>();
        var model = Model(before: () => steps.Add("before"), launch: _ => steps.Add("launch"));
        await model.CheckAsync();

        // The portable copy is only offered next to a copy that was not installed with Setup, but the download itself does not depend on that.
        var path = await model.DownloadPortableAsync().WaitAsync(Step);

        Assert.NotNull(path);
        Assert.EndsWith(".zip", path);
        Assert.Empty(steps);
    }

    [Fact]
    public async Task NothingHappensWhenNoUpdateWasFoundYet()
    {
        var steps = new List<string>();
        var model = Model(before: () => steps.Add("before"), launch: _ => steps.Add("launch"));

        Assert.Null(await model.DownloadPortableAsync().WaitAsync(Step));
        await model.DownloadAndLaunchAsync().WaitAsync(Step);

        Assert.Empty(steps);
    }

    // ---- the sidebar pill ----

    private static string Release(string tag, string assets, string body = "Notes") =>
        $$"""[{"tag_name":"{{tag}}","name":"TidyWindow {{tag.TrimStart('v')}}","draft":false,"prerelease":false,"published_at":"2026-10-01T00:00:00Z","html_url":"https://github.com/Cosmos-0118/TidyWindow/releases/tag/{{tag}}","body":"{{body}}","assets":[{{assets}}]}]""";

    private static string SetupAsset(string version, long size) =>
        $$"""{"name":"TidyWindow-Setup-{{version}}.exe","browser_download_url":"https://github.com/Cosmos-0118/TidyWindow/releases/download/v{{version}}/TidyWindow-Setup-{{version}}.exe","size":{{size}}}""";

    private static string ZipAsset(string version, long size) =>
        $$"""{"name":"TidyWindow-{{version}}-win-x64.zip","browser_download_url":"https://github.com/Cosmos-0118/TidyWindow/releases/download/v{{version}}/TidyWindow-{{version}}-win-x64.zip","size":{{size}}}""";

    [Fact]
    public void BeforeAnyCheckThePillInvitesOne()
    {
        var model = Model();

        Assert.Equal(UpdatePillState.Idle, model.PillState);
        Assert.Equal("Check for updates", model.PillText);
        Assert.False(model.HasUpdateIndicator);
        Assert.False(model.IsChecking);
        Assert.False(model.UpdateAvailable);
        Assert.Null(model.LatestRelease);
        Assert.NotEmpty(model.PillTooltip);
    }

    [Fact]
    public async Task ThePillShowsCheckingWhileGitHubIsAsked()
    {
        var hold = new TaskCompletionSource();
        var model = Model(holdList: hold.Task);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)model).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var check = model.CheckAsync();

        Assert.Equal(UpdatePillState.Checking, model.PillState);
        Assert.Equal("Checking…", model.PillText);
        Assert.True(model.IsChecking);
        Assert.False(model.HasUpdateIndicator);
        Assert.Contains(nameof(SettingsViewModel.PillState), changed);
        Assert.Contains(nameof(SettingsViewModel.PillText), changed);

        hold.SetResult();
        await check.WaitAsync(Step);
        Assert.Equal(UpdatePillState.UpdateAvailable, model.PillState);
        Assert.False(model.IsChecking);
    }

    [Fact]
    public async Task ANewerReleaseTurnsThePillIntoAnUpdateInvitationWithTheOrbDot()
    {
        var model = Model();
        await model.CheckAsync();

        Assert.Equal(UpdatePillState.UpdateAvailable, model.PillState);
        Assert.Equal("Update available", model.PillText);
        Assert.True(model.HasUpdateIndicator);
        Assert.True(model.UpdateAvailable);
        Assert.Contains("v5.1.0 is available", model.PillTooltip);
        Assert.Contains("click to view update", model.PillTooltip);
        Assert.Equal("5.1.0", model.LatestRelease!.Version.ToString());
    }

    [Fact]
    public async Task TheLatestReleaseMakesThePillUpToDate()
    {
        var model = Model(releases: Release("v5.0.0", SetupAsset("5.0.0", 6)));
        await model.CheckAsync();

        Assert.Equal(UpdatePillState.UpToDate, model.PillState);
        Assert.Equal("Up to date", model.PillText);
        Assert.False(model.HasUpdateIndicator);
        Assert.Contains("v5.0.0 is the latest release", model.PillTooltip);
        Assert.Contains("Click to check again", model.PillTooltip);
    }

    [Fact]
    public async Task AFailedCheckShowsInThePillUntilTheNextTry()
    {
        var model = Model(failWith: HttpStatusCode.InternalServerError);
        await model.CheckAsync();

        Assert.Equal(UpdatePillState.Failed, model.PillState);
        Assert.Equal("Check failed", model.PillText);
        Assert.False(model.HasUpdateIndicator);
        Assert.False(model.IsChecking);
        Assert.EndsWith("Click to try again", model.PillTooltip);
        Assert.Contains(model.StatusDetail, model.PillTooltip);
    }

    [Fact]
    public async Task ThePillShowsTheDownloadAndGoesBackToTheInvitationWhenItEnds()
    {
        var hold = new TaskCompletionSource();
        var model = Model(holdFile: hold.Task);
        await model.CheckAsync();

        var download = model.DownloadAndLaunchAsync();

        Assert.Equal(UpdatePillState.Downloading, model.PillState);
        Assert.StartsWith("Downloading", model.PillText);
        Assert.True(model.HasUpdateIndicator);
        Assert.True(model.IsDownloading);
        Assert.False(model.CanStartSelectedDownload);
        Assert.Contains("click to view or cancel", model.PillTooltip);

        hold.SetResult();
        await download.WaitAsync(Step);
        Assert.False(model.IsDownloading);
        Assert.Equal(UpdatePillState.UpdateAvailable, model.PillState);
    }

    [Fact]
    public async Task ACancelledDownloadLeavesTheUpdateAvailable()
    {
        var hold = new TaskCompletionSource();
        var model = Model(holdFile: hold.Task);
        await model.CheckAsync();
        var download = model.DownloadAndLaunchAsync();

        model.CancelDownload();
        hold.SetResult();
        await download.WaitAsync(Step);

        Assert.Equal(UpdatePillState.UpdateAvailable, model.PillState);
        Assert.Equal("Download cancelled.", model.StatusDetail);
    }

    [Fact]
    public async Task AFailedDownloadDoesNotLookLikeAFailedCheck()
    {
        var model = Model(setup: [1, 2, 3, 4, 5, 6]);
        await model.CheckAsync();

        await model.DownloadAndLaunchAsync().WaitAsync(Step);

        Assert.Equal(Visibility.Visible, model.ErrorVisibility);
        Assert.Equal(UpdatePillState.UpdateAvailable, model.PillState);
    }

    // ---- installer or portable ZIP ----

    [Theory]
    [InlineData(true, UpdateDeliveryKind.Installer)]
    [InlineData(false, UpdateDeliveryKind.PortableZip)]
    public async Task TheRecommendedWayFollowsHowThisCopyWasInstalled(bool installed, UpdateDeliveryKind expected)
    {
        var model = Model(installed: installed);
        Assert.Equal(UpdateDeliveryKind.Installer, model.SelectedDelivery);

        await model.CheckAsync();

        Assert.Equal(expected, model.SelectedDelivery);
        Assert.Equal(installed, model.InstallerRecommended);
        Assert.Equal(!installed, model.PortableRecommended);
        Assert.True(model.InstallerAvailable);
        Assert.True(model.PortableAvailable);
        Assert.Equal(installed, model.IsInstalledBuild);
    }

    [Fact]
    public async Task WithOnlyOneFileTheChoiceFallsBackToIt()
    {
        var onlyInstaller = Model(installed: false, releases: Release("v5.1.0", SetupAsset("5.1.0", 6)));
        await onlyInstaller.CheckAsync();
        Assert.Equal(UpdateDeliveryKind.Installer, onlyInstaller.SelectedDelivery);
        Assert.True(onlyInstaller.InstallerAvailable);
        Assert.False(onlyInstaller.PortableAvailable);
        Assert.False(onlyInstaller.PortableRecommended);
        Assert.True(onlyInstaller.CanStartSelectedDownload);

        var onlyZip = Model(installed: true, releases: Release("v5.1.0", ZipAsset("5.1.0", 4)));
        await onlyZip.CheckAsync();
        Assert.Equal(UpdateDeliveryKind.PortableZip, onlyZip.SelectedDelivery);
        Assert.False(onlyZip.InstallerAvailable);
        Assert.False(onlyZip.InstallerRecommended);
        Assert.Equal("Download ZIP", onlyZip.PrimaryActionText);
        Assert.True(onlyZip.CanStartSelectedDownload);
    }

    [Fact]
    public async Task EitherWayCanBeChosenAndTheActionFollows()
    {
        var model = Model(installed: true);
        await model.CheckAsync();
        var changed = new List<string?>();
        ((INotifyPropertyChanged)model).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal("Install v5.1.0", model.PrimaryActionText);

        model.SelectDelivery(UpdateDeliveryKind.PortableZip);
        Assert.Equal(UpdateDeliveryKind.PortableZip, model.SelectedDelivery);
        Assert.Equal("Download ZIP", model.PrimaryActionText);
        Assert.True(model.CanStartSelectedDownload);
        Assert.Contains(nameof(SettingsViewModel.SelectedDelivery), changed);
        Assert.Contains(nameof(SettingsViewModel.PrimaryActionText), changed);

        model.SelectDelivery(UpdateDeliveryKind.Installer);
        Assert.Equal("Install v5.1.0", model.PrimaryActionText);
    }

    [Fact]
    public async Task AChoiceTheOwnerMadeSurvivesTheNextCheck()
    {
        var model = Model(installed: true);
        await model.CheckAsync();
        model.SelectDelivery(UpdateDeliveryKind.PortableZip);

        await model.CheckAsync();

        Assert.Equal(UpdateDeliveryKind.PortableZip, model.SelectedDelivery);
    }

    [Fact]
    public async Task TheChoiceCannotChangeWhileADownloadRuns()
    {
        var hold = new TaskCompletionSource();
        var model = Model(holdFile: hold.Task);
        await model.CheckAsync();
        var download = model.DownloadAndLaunchAsync();

        model.SelectDelivery(UpdateDeliveryKind.PortableZip);

        Assert.Equal(UpdateDeliveryKind.Installer, model.SelectedDelivery);
        hold.SetResult();
        await download.WaitAsync(Step);
    }

    [Fact]
    public async Task DownloadingTheSelectedInstallerStartsSetupAndAnswersNothing()
    {
        var started = new List<string>();
        var model = Model(launch: started.Add);
        await model.CheckAsync();

        var path = await model.DownloadSelectedAsync().WaitAsync(Step);

        Assert.Null(path);
        Assert.EndsWith("TidyWindow-Setup-5.1.0.exe", Assert.Single(started));
    }

    [Fact]
    public async Task DownloadingTheSelectedZipAnswersItsFileAndRemembersIt()
    {
        var started = new List<string>();
        var model = Model(launch: started.Add);
        await model.CheckAsync();
        model.SelectDelivery(UpdateDeliveryKind.PortableZip);
        Assert.Null(model.LastDownloadedZipPath);

        var path = await model.DownloadSelectedAsync().WaitAsync(Step);

        Assert.NotNull(path);
        Assert.EndsWith(".zip", path);
        Assert.Empty(started);
        Assert.Equal(path, model.LastDownloadedZipPath);

        await model.CheckAsync();
        Assert.Null(model.LastDownloadedZipPath);
    }

    [Fact]
    public async Task NothingIsDownloadedForAWayThatHasNoFile()
    {
        var started = new List<string>();
        var model = Model(launch: started.Add, releases: Release("v5.1.0", SetupAsset("5.1.0", 6)));
        await model.CheckAsync();
        model.SelectDelivery(UpdateDeliveryKind.PortableZip);

        Assert.False(model.CanStartSelectedDownload);
        Assert.Null(await model.DownloadSelectedAsync().WaitAsync(Step));
        Assert.Empty(started);
    }

    [Fact]
    public async Task EachFileIsDescribedByNameAndSize()
    {
        const long installer = 44_883_968, zip = 43_200_000;
        var model = Model(releases: Release("v5.1.0", SetupAsset("5.1.0", installer) + "," + ZipAsset("5.1.0", zip)));
        Assert.Equal("", model.InstallerFileName);
        Assert.Equal("", model.InstallerSizeText);

        await model.CheckAsync();

        var megabytes = (double size) => (size / (1024d * 1024d)).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture) + " MB";
        Assert.Equal("TidyWindow-Setup-5.1.0.exe", model.InstallerFileName);
        Assert.Equal(megabytes(installer), model.InstallerSizeText);
        Assert.Equal("TidyWindow-5.1.0-win-x64.zip", model.PortableFileName);
        Assert.Equal(megabytes(zip), model.PortableSizeText);
        Assert.Equal("TidyWindow-Setup-5.1.0.exe · " + megabytes(installer), model.InstallerDetailText);
        Assert.EndsWith(" MB", model.InstallerSizeText);
    }

    [Theory]
    [InlineData(0L, "")]
    [InlineData(512L, "512 B")]
    [InlineData(2048L, "2.0 KB")]
    [InlineData(1_048_576L, "1.0 MB")]
    public void SizesAreShownInTheUnitThatFits(long bytes, string expected)
    {
        var shown = SettingsViewModel.FormatSize(bytes);
        Assert.Equal(expected.Replace('.', System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator[0]), shown);
    }

    [Fact]
    public async Task TheNotesAreTheGitHubBodyOrTheCleanedNotes()
    {
        var model = Model(releases: Release("v5.1.0", SetupAsset("5.1.0", 6), body: "## What's new\\r\\n- one"));
        Assert.Equal("", model.LatestNotesMarkdown);
        await model.CheckAsync();

        Assert.Contains("## What's new", model.LatestNotesMarkdown);
        Assert.Equal(model.LatestNotesMarkdown, Assert.Single(model.Releases).Markdown);
    }

    [Fact]
    public async Task TheListChevronPointsDownWhenClosedAndUpWhenOpenAndEachRowReportsItsOwnState()
    {
        var model = Model();
        await model.CheckAsync();
        var row = Assert.Single(model.Releases);
        var changed = new List<string?>();
        ((INotifyPropertyChanged)model).PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        ((INotifyPropertyChanged)row).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal("ChevronDown", model.ReleasesChevronIcon);
        Assert.False(row.IsExpanded);
        Assert.False(model.ReleasesOpen);

        model.ToggleReleases();
        row.Toggle();

        Assert.Equal("ChevronUp", model.ReleasesChevronIcon);
        Assert.True(row.IsExpanded);
        Assert.True(model.ReleasesOpen);
        Assert.Contains(nameof(SettingsViewModel.ReleasesChevronIcon), changed);
        Assert.Contains(nameof(ReleaseNoteRow.IsExpanded), changed);
        Assert.Contains(nameof(SettingsViewModel.ReleasesOpen), changed);

        model.ToggleReleases();
        Assert.Equal("ChevronDown", model.ReleasesChevronIcon);
    }

    [Fact]
    public async Task TheSettingsUpdateLinkChecksUntilThereIsAnUpdateToView()
    {
        var hold = new TaskCompletionSource();
        var model = Model(holdList: hold.Task);
        Assert.Equal("Check", model.SettingsUpdateActionText);
        Assert.Equal(Visibility.Visible, model.SettingsUpdateActionVisibility);
        Assert.False(model.SettingsUpdateOpensDialog);

        var check = model.CheckAsync();
        Assert.Equal(Visibility.Collapsed, model.SettingsUpdateActionVisibility);

        hold.SetResult();
        await check.WaitAsync(Step);
        Assert.Equal("View", model.SettingsUpdateActionText);
        Assert.Equal(Visibility.Visible, model.SettingsUpdateActionVisibility);
        Assert.True(model.SettingsUpdateOpensDialog);
    }

    [Fact]
    public async Task TheSettingsUpdateLinkChecksAgainWhenUpToDate()
    {
        var model = Model(releases: Release("v5.0.0", SetupAsset("5.0.0", 6)));
        await model.CheckAsync();

        Assert.Equal("Check", model.SettingsUpdateActionText);
        Assert.False(model.SettingsUpdateOpensDialog);
    }

    [Fact]
    public async Task TheSettingsUpdateLinkViewsTheUpdateWhileItDownloads()
    {
        var hold = new TaskCompletionSource();
        var model = Model(holdFile: hold.Task);
        await model.CheckAsync();

        var download = model.DownloadAndLaunchAsync();
        Assert.True(model.SettingsUpdateOpensDialog);
        Assert.Equal("View", model.SettingsUpdateActionText);
        Assert.Equal(Visibility.Visible, model.SettingsUpdateActionVisibility);

        hold.SetResult();
        await download.WaitAsync(Step);
    }

    [Fact]
    public async Task TheReleaseListLoadsOnDemandOnlyWhenEmptyAndIdle()
    {
        var model = Model();
        Assert.Empty(model.Releases);

        await model.EnsureReleasesAsync().WaitAsync(Step);
        Assert.Single(model.Releases);

        // Already loaded: nothing is asked again.
        var first = model.Releases[0];
        await model.EnsureReleasesAsync().WaitAsync(Step);
        Assert.Same(first, model.Releases[0]);
    }
}
