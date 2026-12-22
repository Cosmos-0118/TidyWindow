using System.Diagnostics;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Asks the person to deal with an app that keeps an update from finishing: close it (or let TidyWindow close it), try again, or skip it. Inside TidyWindow it is a toast that stays
/// until it is answered; with another program in front it is a notification at the corner of the screen with the same buttons. Whichever is answered first wins and the other goes away.
/// While it waits it watches the app, so a person who simply closes it is not kept waiting: the update carries on by itself. It can never wait forever: stopping the queue, closing
/// the window, dismissing the toast and a long silence all end it.
/// </summary>
public sealed class AppCloseNotifier : IAppClosePrompt, IDisposable
{
    private const string Key = "app-close", Tag = "app-close", ActionName = "app-close";
    private readonly ToastCenter toasts;
    private readonly ActivityLog? log;
    private readonly Action<Action> post;
    private readonly IWindowsNotifications? notifications;
    private readonly SemaphoreSlim one = new(1, 1);
    private readonly object gate = new();
    private (string Id, TaskCompletionSource<AppCloseDecision> Answer)? current;
    private bool disposed, notificationFailed;

    /// <param name="post">Runs something on the interface thread, where toasts are changed.</param>
    /// <param name="notifications">The shared Windows notifications, or null when there are none.</param>
    public AppCloseNotifier(ToastCenter toasts, ActivityLog? log, Action<Action> post, IWindowsNotifications? notifications)
    {
        this.toasts = toasts; this.log = log; this.post = post; this.notifications = notifications;
        if (notifications is not null) notifications.Invoked += Invoked;
    }

    /// <summary>How long a question waits for an answer before the update is skipped, so a queue left unattended is never stuck on it.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>How often the app is looked at while waiting.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(1500);

    private enum Surface { None, Toast, Notification }

    public async Task<AppCloseDecision> AskAsync(AppClosePromptRequest request, CancellationToken token)
    {
        await one.WaitAsync(token).ConfigureAwait(false);
        var id = Guid.NewGuid().ToString("N");
        var answer = new TaskCompletionSource<AppCloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var surface = Surface.None;
        try
        {
            if (disposed) return AppCloseDecision.Skip;
            lock (gate) current = (id, answer);
            var (title, detail) = Words(request);
            var primary = request.CanAutoClose ? AppCloseDecision.CloseAndRetry : AppCloseDecision.Retry;
            var primaryLabel = request.CanAutoClose ? L.Get("app.close_retry") : L.Get("common.retry");
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var wanted = toasts.Attentive || notificationFailed || notifications is not { Available: true } ? Surface.Toast : Surface.Notification;
                if (wanted != surface) surface = Present(wanted, surface, id, answer, title, detail, primaryLabel, primary);
                var tick = Task.Delay(Poll, token);
                var first = await Task.WhenAny(answer.Task, tick).ConfigureAwait(false);
                if (first == answer.Task) return await answer.Task.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // The person closed the app themselves: nothing is in the way any more.
                if (request.StillBlocked is { } stillBlocked && !IsBlocked(stillBlocked)) { answer.TrySetResult(AppCloseDecision.ClosedByUser); continue; }
                if (clock.Elapsed >= Timeout)
                {
                    log?.Write(ActivityLevel.Info, ActivityArea.App, $"Updating {request.AppName} was skipped", $"Nobody answered the question about closing it within {Timeout.TotalMinutes:0} minutes.");
                    post(() => toasts.Show("app-close-timeout", ToastKind.Info, L.Format("app.skipped_updating", ("appName", request.AppName)), L.Get("app.no_one_answered_in_time_update_it_again")));
                    answer.TrySetResult(AppCloseDecision.Skip);
                }
            }
        }
        finally
        {
            lock (gate) current = null;
            // Neither surface may outlive the question: a notification left behind would offer an answer nobody is waiting for.
            Withdraw(Surface.Toast); Withdraw(Surface.Notification);
            one.Release();
        }
    }

    // A check that fails is taken as "still there": the person is then asked rather than the update run into a blocker.
    private static bool IsBlocked(Func<bool> check)
    {
        try { return check(); }
        catch { return true; }
    }

    private Surface Present(Surface wanted, Surface shown, string id, TaskCompletionSource<AppCloseDecision> answer, string title, string detail, string primaryLabel, AppCloseDecision primary)
    {
        if (wanted == Surface.Notification)
        {
            var buttons = new NoticeButton[] { new(primaryLabel, ActionName, id + ":" + primary), new(L.Get("app.skip"), ActionName, id + ":" + AppCloseDecision.Skip) };
            if (notifications!.Show(Tag, title, detail, buttons)) { if (shown == Surface.Toast) Withdraw(Surface.Toast); return Surface.Notification; }
            // It could not be shown, so the toast carries the question from now on.
            notificationFailed = true;
        }
        post(() => toasts.Show(Key, ToastKind.Warning, title, detail, primaryLabel, () => { answer.TrySetResult(primary); return Task.CompletedTask; }, seconds: 0,
            secondAction: L.Get("app.skip"), runSecond: () => { answer.TrySetResult(AppCloseDecision.Skip); return Task.CompletedTask; }, onDismiss: () => answer.TrySetResult(AppCloseDecision.Skip)));
        if (shown == Surface.Notification) Withdraw(Surface.Notification);
        return Surface.Toast;
    }

    private void Withdraw(Surface surface)
    {
        if (surface == Surface.Toast) post(() => toasts.Remove(Key));
        else if (notifications is { Available: true }) _ = notifications.RemoveAsync(Tag);
    }

    // A notification's button: "<question id>:<decision>". An answer to a question that is no longer asked is ignored.
    private void Invoked(string action, string? value)
    {
        if (action != ActionName || value is null) return;
        var split = value.IndexOf(':');
        if (split <= 0 || !Enum.TryParse<AppCloseDecision>(value[(split + 1)..], out var decision)) return;
        lock (gate) { if (current is { } now && now.Id == value[..split]) now.Answer.TrySetResult(decision); }
    }

    /// <summary>The question in plain words: what is in the way, and what happens next.</summary>
    public static (string Title, string Detail) Words(AppClosePromptRequest request)
    {
        var app = request.AppName;
        var lines = new List<string>();
        if (request.RetriedAfterWindowStayedOpen && request.WindowedProcesses.Count > 0)
            lines.Add(L.Format("app.did_not_close_it_may_be_asking_you_to", ("value", string.Join(", ", request.WindowedProcesses))));
        else if (request.WindowedProcesses.Count > 0)
            lines.Add(L.Format("app.is_open_save_your_work_first", ("app", app), ("value", string.Join(", ", request.WindowedProcesses))));
        if (request.Services.Count > 0)
            lines.Add(L.Format("app.the_background_service_is_running_from_s", ("value", string.Join(", ", request.Services.Select(x => x.ServiceName))), ("app", app)));
        if (request.BackgroundProcesses.Count > 0)
            lines.Add(L.Format("app.is_running_in_the_background", ("value", string.Join(", ", request.BackgroundProcesses))));
        if (request.ElevatedProcesses.Count > 0)
            lines.Add(L.Format("app.runs_with_administrator_rights_so_only", ("value", string.Join(", ", request.ElevatedProcesses))));
        if (lines.Count == 0) lines.Add(L.Format("app.windows_says_is_still_in_use_close_it", ("app", app)));
        else lines.Add(request.CanAutoClose ? L.Format("app.close_retry_closes_what_it_can_and", ("app", app)) : L.Get("app.close_it_then_retry"));
        if (request.IsDeferredUpgrade) lines.Add(L.Get("app.the_new_version_is_already_downloaded_and"));
        var title = request.RetriedAfterWindowStayedOpen ? L.Format("app.is_still_open", ("app", app)) : L.Format("app.close_to_finish_updating", ("app", app));
        return (title, string.Join(" ", lines));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (notifications is not null) notifications.Invoked -= Invoked;
        // A question still being asked ends as a skip, so nothing waits on a window that has closed.
        lock (gate) current?.Answer.TrySetResult(AppCloseDecision.Skip);
    }
}
