using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Decides when the GitHub star request appears. It remembers how much TidyWindow has been used (sessions, days, things that worked), waits until the
/// person has used it enough, checks quietly that they have not starred it already, and then shows the card only at a calm moment: the window is in use
/// but untouched for a while, nothing is running, no dialog is open and nothing has just gone wrong. It asks at most once per session.
/// </summary>
internal sealed class GitHubStarPromptCoordinator : IDisposable
{
    private static readonly TimeSpan MinUptime = TimeSpan.FromSeconds(15), QuietInput = TimeSpan.FromSeconds(12), QuietAfterProblem = TimeSpan.FromSeconds(60), Poll = TimeSpan.FromSeconds(2);

    private readonly ActivityLog log;
    private readonly IGitHubStarClient client;
    private readonly GitHubStarPromptStore store;
    private readonly StarPromptToast toast;
    private readonly UIElement inputRoot;
    private readonly DispatcherQueue queue;
    private readonly Func<bool> windowReady, hasWork, dialogOpen;
    private readonly DispatcherQueueTimer? timer;
    private readonly PointerEventHandler onPointer;
    private readonly KeyEventHandler onKey;
    // Cancelled when the window closes and never disposed: a check or star still in flight may read its token after that.
    private readonly CancellationTokenSource lifetime = new();
    private readonly long launched = Environment.TickCount64;
    private GitHubStarPromptState? state;
    private long lastInput = Environment.TickCount64;
    private long? lastProblem;
    private Task? precheck;
    private bool? canStarInPlace;
    private bool shown, disposed;

    /// <param name="inputRoot">The element whose pointer, key and wheel events say the person is busy, even when something else handled them.</param>
    /// <param name="windowReady">True while the window is in front and not minimized.</param>
    public GitHubStarPromptCoordinator(ActivityLog log, IGitHubStarClient client, GitHubStarPromptStore store, StarPromptToast toast, UIElement inputRoot, DispatcherQueue queue,
        Func<bool> windowReady, Func<bool> hasWork, Func<bool> dialogOpen)
    {
        this.log = log; this.client = client; this.store = store; this.toast = toast; this.inputRoot = inputRoot; this.queue = queue;
        this.windowReady = windowReady; this.hasWork = hasWork; this.dialogOpen = dialogOpen;
        onPointer = (_, _) => lastInput = Environment.TickCount64;
        onKey = (_, _) => lastInput = Environment.TickCount64;

        // A file that exists but cannot be read means the answer may be lost, so there is no asking.
        state = store.Load()?.RecordSession(DateOnly.FromDateTime(DateTime.Now));
        if (state is null) return;
        Persist();
        if (state.Dismissed || state.Starred || state.IgnoredImpressions >= GitHubStarPromptPolicy.MaxIgnoredImpressions) return;

        log.Written += OnWritten;
        inputRoot.AddHandler(UIElement.PointerPressedEvent, onPointer, true);
        inputRoot.AddHandler(UIElement.PointerWheelChangedEvent, onPointer, true);
        inputRoot.AddHandler(UIElement.KeyDownEvent, onKey, true);
        toast.StarAsync = StarAsync;
        toast.Starred += OnStarred;
        toast.Dismissed += OnDismissed;
        timer = queue.CreateTimer();
        timer.Interval = Poll;
        timer.Tick += (_, _) => Evaluate();
        timer.Start();
    }

    private void Persist() { if (state is not null) store.Save(state); }

    // The log is written from any thread.
    private void OnWritten(ActivityEntry entry) => queue.TryEnqueue(() =>
    {
        if (disposed || state is null || shown) return;
        switch (entry.Level)
        {
            case ActivityLevel.Success:
                state = state.RecordSuccess();
                Persist();
                Evaluate();
                break;
            case ActivityLevel.Warning or ActivityLevel.Error:
                lastProblem = Environment.TickCount64;
                break;
        }
    });

    private void Evaluate()
    {
        if (disposed || shown || state is null) return;
        if (!state.IsEligible(DateTimeOffset.UtcNow) || Environment.TickCount64 - launched < MinUptime.TotalMilliseconds) return;
        // Once per session: whoever has starred it already is never shown anything.
        precheck ??= CheckAsync();
        if (canStarInPlace is null || !IsCalm()) return;
        Show();
    }

    private async Task CheckAsync()
    {
        var token = lifetime.Token;
        GitHubStarCheckResult result;
        try { result = await Task.Run(() => client.CheckStarredAsync(token), token); }
        catch (OperationCanceledException) { return; }
        if (disposed || state is null) return;
        if (result == GitHubStarCheckResult.Starred)
        {
            state = state.MarkStarred();
            Persist();
            shown = true;
            timer?.Stop();
            return;
        }
        canStarInPlace = result == GitHubStarCheckResult.NotStarred;
        Evaluate();
    }

    private bool IsCalm()
    {
        var now = Environment.TickCount64;
        return now - lastInput >= QuietInput.TotalMilliseconds
            && (lastProblem is not { } problem || now - problem >= QuietAfterProblem.TotalMilliseconds)
            && windowReady() && !hasWork() && !dialogOpen();
    }

    private void Show()
    {
        shown = true;
        timer?.Stop();
        state = state!.RecordImpression(DateTimeOffset.UtcNow);
        Persist();
        toast.Present(canStarInPlace == true);
    }

    private async Task<bool> StarAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        return await client.StarAsync(linked.Token);
    }

    private void OnStarred() { if (state is null) return; state = state.MarkStarred(); Persist(); }
    private void OnDismissed() { if (state is null) return; state = state.MarkDismissed(); Persist(); }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        timer?.Stop();
        log.Written -= OnWritten;
        inputRoot.RemoveHandler(UIElement.PointerPressedEvent, onPointer);
        inputRoot.RemoveHandler(UIElement.PointerWheelChangedEvent, onPointer);
        inputRoot.RemoveHandler(UIElement.KeyDownEvent, onKey);
        toast.Starred -= OnStarred;
        toast.Dismissed -= OnDismissed;
    }
}
