using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The one registration of TidyWindow with Windows' notification system, shared by everything that sends a notification. Registering twice, or unregistering while another sender
/// still needs it, would lose a button press, so it happens here once and ends when the window closes.
/// </summary>
internal sealed class WindowsNotificationBridge : IWindowsNotifications, IDisposable
{
    private readonly ActivityLog log;
    private bool disposed;

    public WindowsNotificationBridge(ActivityLog log)
    {
        this.log = log;
        try
        {
            // Handler first: a click that arrives while registering must not be lost.
            AppNotificationManager.Default.NotificationInvoked += OnInvoked;
            AppNotificationManager.Default.Register();
            Available = true;
        }
        catch (Exception ex)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "Windows notifications are unavailable", ex.Message + "\nWhat needs you is still announced inside TidyWindow.");
        }
    }

    public bool Available { get; }
    public event Action<string, string?>? Invoked;

    private void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (disposed || !args.Arguments.TryGetValue("action", out var action)) return;
        args.Arguments.TryGetValue("value", out var value);
        try { Invoked?.Invoke(action, value); }
        catch (Exception ex) { log.Write(ActivityLevel.Warning, ActivityArea.App, "A notification button could not be handled", ex.Message); }
    }

    public bool Show(string tag, string title, string detail, IReadOnlyList<NoticeButton> buttons)
    {
        if (!Available || disposed) return false;
        try
        {
            var builder = new AppNotificationBuilder().AddText(title).AddText(detail);
            foreach (var button in buttons)
            {
                var item = new AppNotificationButton(button.Label).AddArgument("action", button.Action);
                if (button.Value is not null) item.AddArgument("value", button.Value);
                builder.AddButton(item);
            }
            var notification = builder.SetScenario(AppNotificationScenario.Reminder).BuildNotification();
            notification.Tag = tag;
            notification.ExpiresOnReboot = true;
            AppNotificationManager.Default.Show(notification);
            return true;
        }
        catch (Exception ex)
        {
            log.Write(ActivityLevel.Warning, ActivityArea.App, "A Windows notification could not be shown", ex.Message);
            return false;
        }
    }

    public async Task RemoveAsync(string tag)
    {
        if (!Available || disposed) return;
        try { await AppNotificationManager.Default.RemoveByTagAsync(tag); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (!Available) return;
        // A notification left behind would start the app if it were clicked later.
        try { AppNotificationManager.Default.NotificationInvoked -= OnInvoked; AppNotificationManager.Default.RemoveAllAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); AppNotificationManager.Default.Unregister(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }
}
