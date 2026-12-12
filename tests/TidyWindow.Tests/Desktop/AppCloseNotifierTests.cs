using System.Collections.Concurrent;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The question "close this app to finish updating?": where it is shown, how it is answered from either place, and that it can never leave the queue waiting for good.</summary>
public sealed class AppCloseNotifierTests : IDisposable
{
    private const string Key = "app-close";
    private readonly object gate = new();
    private readonly ToastCenter toasts;
    private readonly FakeNotifications windows = new();
    private readonly AppCloseNotifier notifier;

    public AppCloseNotifierTests()
    {
        toasts = new ToastCenter(Post);
        notifier = new AppCloseNotifier(toasts, null, Post, windows) { Poll = TimeSpan.FromMilliseconds(20), Timeout = TimeSpan.FromSeconds(30) };
    }

    public void Dispose() { notifier.Dispose(); toasts.Dispose(); }

    // The interface thread: everything that touches the toasts runs under one lock, here and in the checks below.
    private void Post(Action action) { lock (gate) action(); }
    private T Locked<T>(Func<T> read) { lock (gate) return read(); }
    private ToastItem? Toast() => Locked(() => toasts.Items.FirstOrDefault(x => x.Key == Key && !x.Closing));
    private static bool Until(Func<bool> condition, int milliseconds = 5000) => SpinWait.SpinUntil(condition, milliseconds);

    private sealed class FakeNotifications : IWindowsNotifications
    {
        public bool Available { get; set; } = true;
        public bool FailShow { get; set; }
        public event Action<string, string?>? Invoked;
        public ConcurrentQueue<(string Tag, string Title, string Detail, IReadOnlyList<NoticeButton> Buttons)> Shown { get; } = [];
        public ConcurrentQueue<string> Removed { get; } = [];
        public bool Show(string tag, string title, string detail, IReadOnlyList<NoticeButton> buttons)
        {
            if (FailShow) return false;
            Shown.Enqueue((tag, title, detail, buttons));
            return true;
        }
        public Task RemoveAsync(string tag) { Removed.Enqueue(tag); return Task.CompletedTask; }
        public void Press(NoticeButton button) => Invoked?.Invoke(button.Action, button.Value);
        public void Press(string action, string? value) => Invoked?.Invoke(action, value);
    }

    private static AppClosePromptRequest Request(bool canClose = true, Func<bool>? blocked = null, bool deferred = false, bool again = false,
        string[]? windowed = null, BlockingService[]? services = null, string[]? elevated = null) =>
        new("Claude", "Anthropic.Claude", windowed ?? [], [], elevated ?? [], services ?? [new("CoworkVMService", "Claude", true)], canClose, deferred, again, blocked);

    // ---- In TidyWindow ----

    [Fact]
    public async Task AToastThatStaysNamesTheAppAndTheServiceAndOffersCloseAndRetryOrSkip()
    {
        var asking = notifier.AskAsync(Request(windowed: ["Claude.exe"]), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        var toast = Toast()!;

        Assert.Equal(ToastKind.Warning, toast.Kind);
        Assert.Equal(0, toast.Seconds);
        Assert.Equal("Close Claude to finish updating", toast.Title);
        Assert.Contains("CoworkVMService", toast.Detail);
        Assert.Contains("Claude.exe", toast.Detail);
        Assert.Equal("Close & retry", toast.ActionLabel);
        Assert.Equal("Skip", toast.SecondLabel);
        Assert.Empty(windows.Shown);

        await toast.RunAsync();
        Assert.Equal(AppCloseDecision.CloseAndRetry, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(Until(() => Toast() is null));
    }

    [Fact]
    public async Task WithNothingToCloseTheFirstButtonIsRetryAndTheTextSaysWhatToDo()
    {
        var asking = notifier.AskAsync(Request(canClose: false, services: [], blocked: null), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        var toast = Toast()!;
        Assert.Equal("Retry", toast.ActionLabel);
        Assert.Contains("Windows says Claude is still in use", toast.Detail);
        Assert.Contains("tray icon", toast.Detail);
        await toast.RunAsync();
        Assert.Equal(AppCloseDecision.Retry, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TheSkipButtonAndTheDismissCrossBothSkip()
    {
        var first = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        await Toast()!.RunSecondAsync();
        Assert.Equal(AppCloseDecision.Skip, await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(Until(() => Toast() is null));

        var second = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        Locked(() => { Toast()!.Dismiss(); return 0; });
        Assert.Equal(AppCloseDecision.Skip, await second.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ThePersonClosingTheAppByHandResolvesItAndTakesTheToastAway()
    {
        var blocked = true;
        var asking = notifier.AskAsync(Request(blocked: () => Volatile.Read(ref blocked)), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        await Task.Delay(100);
        Assert.False(asking.IsCompleted);
        Volatile.Write(ref blocked, false);
        Assert.Equal(AppCloseDecision.ClosedByUser, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(Until(() => Toast() is null));
    }

    [Fact]
    public async Task AnUnidentifiedBlockerIsNotWatchedSoItWaitsForAnAnswer()
    {
        var asking = notifier.AskAsync(Request(canClose: false, services: []), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        await Task.Delay(150);
        Assert.False(asking.IsCompleted);
        await Toast()!.RunAsync();
        Assert.Equal(AppCloseDecision.Retry, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- At the corner of the screen ----

    [Fact]
    public async Task WithAnotherProgramInFrontTheQuestionIsANotificationWithTheSameButtonsAndNoToast()
    {
        toasts.Attentive = false;
        var asking = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => !windows.Shown.IsEmpty));
        var shown = windows.Shown.Single();

        Assert.Equal("Close Claude to finish updating", shown.Title);
        Assert.Equal(["Close & retry", "Skip"], shown.Buttons.Select(x => x.Label));
        Assert.Null(Toast());

        windows.Press(shown.Buttons[0]);
        Assert.Equal(AppCloseDecision.CloseAndRetry, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(Until(() => windows.Removed.Contains(shown.Tag)));
    }

    [Fact]
    public async Task ANotificationsSkipButtonSkips()
    {
        toasts.Attentive = false;
        var asking = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => !windows.Shown.IsEmpty));
        windows.Press(windows.Shown.Single().Buttons[1]);
        Assert.Equal(AppCloseDecision.Skip, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AnAnswerToAnotherQuestionOrAnotherButtonIsIgnored()
    {
        toasts.Attentive = false;
        var asking = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => !windows.Shown.IsEmpty));
        windows.Press("app-close", "stale:Skip");
        windows.Press("app-close", "no-colon");
        windows.Press("uac", "x");
        windows.Press("app-close", null);
        await Task.Delay(100);
        Assert.False(asking.IsCompleted);
        windows.Press(windows.Shown.Single().Buttons[0]);
        Assert.Equal(AppCloseDecision.CloseAndRetry, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task BringingTidyWindowBackMovesTheQuestionFromTheNotificationToAToast()
    {
        toasts.Attentive = false;
        var asking = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => !windows.Shown.IsEmpty));
        toasts.Attentive = true;
        Assert.True(Until(() => Toast() is not null));
        Assert.True(Until(() => windows.Removed.Contains("app-close")));
        await Toast()!.RunAsync();
        Assert.Equal(AppCloseDecision.CloseAndRetry, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ANotificationThatCannotBeShownFallsBackToTheToast()
    {
        toasts.Attentive = false; windows.FailShow = true;
        var asking = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        await Toast()!.RunSecondAsync();
        Assert.Equal(AppCloseDecision.Skip, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task WithoutWindowsNotificationsEvenAnInactiveWindowGetsTheToast()
    {
        windows.Available = false; toasts.Attentive = false;
        var asking = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        await Toast()!.RunAsync();
        Assert.Equal(AppCloseDecision.CloseAndRetry, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(windows.Shown);
    }

    // ---- It can never wait for good ----

    [Fact]
    public async Task StoppingTheQueueEndsTheQuestionAndRemovesBothSurfaces()
    {
        using var stop = new CancellationTokenSource();
        var asking = notifier.AskAsync(Request(), stop.Token);
        Assert.True(Until(() => Toast() is not null));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(Until(() => Toast() is null));
        Assert.True(Until(() => windows.Removed.Contains("app-close")));
    }

    [Fact]
    public async Task ALongSilenceSkipsTheUpdate()
    {
        using var quick = new AppCloseNotifier(toasts, null, Post, windows) { Poll = TimeSpan.FromMilliseconds(20), Timeout = TimeSpan.FromMilliseconds(150) };
        var decision = await quick.AskAsync(Request(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AppCloseDecision.Skip, decision);
        Assert.True(Until(() => Toast() is null));
    }

    [Fact]
    public async Task ClosingTheWindowSkipsAQuestionThatIsStillOpen()
    {
        var asking = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        notifier.Dispose();
        Assert.Equal(AppCloseDecision.Skip, await asking.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(AppCloseDecision.Skip, await notifier.AskAsync(Request(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TwoQuestionsAreAskedOneAfterTheOther()
    {
        var first = notifier.AskAsync(Request(), CancellationToken.None);
        Assert.True(Until(() => Toast() is not null));
        var second = notifier.AskAsync(Request(canClose: false, services: []), CancellationToken.None);
        await Task.Delay(150);
        Assert.False(second.IsCompleted);
        Assert.Equal("Close & retry", Toast()!.ActionLabel);

        await Toast()!.RunSecondAsync();
        Assert.Equal(AppCloseDecision.Skip, await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(Until(() => Toast() is { ActionLabel: "Retry" }));
        await Toast()!.RunAsync();
        Assert.Equal(AppCloseDecision.Retry, await second.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- The words ----

    [Fact]
    public void TheWordsNameWhatIsInTheWayAndWhatHappensNext()
    {
        var (title, detail) = AppCloseNotifier.Words(Request(deferred: true, elevated: ["cowork-svc.exe"]));
        Assert.Equal("Close Claude to finish updating", title);
        Assert.Contains("background service CoworkVMService", detail);
        Assert.Contains("cowork-svc.exe runs with administrator rights", detail);
        Assert.Contains("already downloaded", detail);

        var (againTitle, againDetail) = AppCloseNotifier.Words(Request(again: true, windowed: ["Claude.exe"], services: []));
        Assert.Equal("Claude is still open", againTitle);
        Assert.Contains("Claude.exe did not close", againDetail);
        Assert.Contains("save your work", againDetail);
    }
}
