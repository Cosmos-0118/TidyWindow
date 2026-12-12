namespace TidyWindow.Next.Desktop;

/// <summary>A button on a Windows notification. <paramref name="Action"/> says what it is for, <paramref name="Value"/> carries an answer.</summary>
public sealed record NoticeButton(string Label, string Action, string? Value = null);

/// <summary>Notifications at the corner of the screen, for what needs a person while TidyWindow is not the window in use. Kept behind an interface so the pieces that use it can be tested.</summary>
public interface IWindowsNotifications
{
    /// <summary>False when Windows would not register TidyWindow for notifications; everything is then shown inside TidyWindow only.</summary>
    bool Available { get; }
    /// <summary>A button was pressed: its action and value. Raised on a thread of Windows' own, not the interface thread.</summary>
    event Action<string, string?>? Invoked;
    /// <summary>Shows a notification that stays until it is answered or removed. False when it could not be shown.</summary>
    bool Show(string tag, string title, string detail, IReadOnlyList<NoticeButton> buttons);
    Task RemoveAsync(string tag);
}
