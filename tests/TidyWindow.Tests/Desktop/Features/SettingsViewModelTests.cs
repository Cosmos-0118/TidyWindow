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
    private sealed class GitHub(byte[]? setup = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!.AbsoluteUri;
            if (address == AppUpdateServiceUrl) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Releases) });
            var body = address.EndsWith(".zip", StringComparison.Ordinal) ? Zip : setup ?? Setup;
            var content = new ByteArrayContent(body);
            content.Headers.ContentLength = body.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private const string AppUpdateServiceUrl = "https://api.github.com/repos/Cosmos-0118/TidyWindow/releases?per_page=10";

    private SettingsViewModel Model(Func<bool>? queueHasWork = null, Action? before = null, Action<string>? launch = null, byte[]? setup = null)
    {
        var http = new HttpClient(new GitHub(setup)) { Timeout = Timeout.InfiniteTimeSpan };
        owned.Add(http);
        var service = new AppUpdateService(http, new Version(5, 0, 0), () => true, folder);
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
}
