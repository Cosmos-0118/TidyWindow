using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Tells the person when Windows is waiting for them to approve an administrator prompt that TidyWindow's work needs. Inside TidyWindow it is a toast over whatever page is open;
/// anywhere else in Windows it is a notification at the corner of the screen. Either one has a button that brings the prompt forward, and goes away by itself when the prompt does.
/// </summary>
internal sealed class UacNotifier : IDisposable
{
    private const string Key = "uac-waiting", Tag = "uac-waiting", ActionName = "uac";
    private readonly ToastCenter toasts;
    private readonly ActivityLog log;
    private readonly Action<Action> post;
    private readonly IWindowsNotifications notifications;
    private readonly UacPromptWatcher watcher;
    private bool disposed;

    /// <param name="notifications">The shared Windows notifications; this class never registers or unregisters them.</param>
    public UacNotifier(ToastCenter toasts, ActivityLog log, Func<bool> hasWork, Action<Action> post, IWindowsNotifications notifications)
    {
        this.toasts = toasts; this.log = log; this.post = post; this.notifications = notifications;
        notifications.Invoked += Invoked;
        watcher = new UacPromptWatcher(UacPrompt.IsOpen, hasWork);
        watcher.Changed += open => post(() => Changed(open));
    }

    private void Changed(bool open)
    {
        if (disposed) return;
        if (!open)
        {
            toasts.Remove(Key);
            if (notifications.Available) _ = notifications.RemoveAsync(Tag);
            return;
        }
        // The prompt is waiting. In TidyWindow a toast says so; with another program in front, so does a notification, since the toast would be unseen.
        if (toasts.Attentive || !notifications.Available) ShowToast();
        else ShowNotification();
    }

    private void ShowToast() => toasts.Show(Key, ToastKind.Warning, L.Get("app.windows_is_waiting_for_your_approval"),
        L.Get("app.a_permission_prompt_is_open_and_the_work"), L.Get("app.show_prompt"), ShowPromptAsync, seconds: 0);

    private void ShowNotification()
    {
        if (!notifications.Show(Tag, L.Get("app.windows_is_waiting_for_your_approval"), L.Get("app.tidywindow_is_paused_until_a_permission"), [new(L.Get("app.show_prompt"), ActionName)])) ShowToast();
    }

    private void Invoked(string action, string? value)
    {
        if (action == ActionName) post(() => _ = ShowPromptAsync());
    }

    private Task ShowPromptAsync()
    {
        if (UacPrompt.TryShow()) return Task.CompletedTask;
        // On Windows' own dimmed screen it is already in front of everything; anywhere else the prompt was not found, which is worth a line in the log.
        log.Write(ActivityLevel.Info, ActivityArea.App, "The permission prompt could not be brought forward", "Windows keeps it on a screen other programs cannot reach, or it was answered already.");
        toasts.Show("uac-hint", ToastKind.Info, L.Get("app.look_for_the_windows_permission_prompt"),
            L.Get("app.if_it_is_not_on_screen_press_alt_tab_or"), seconds: 12);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        watcher.Dispose();
        notifications.Invoked -= Invoked;
        // The notification itself is taken down with the shared registration, which the window ends.
    }
}
