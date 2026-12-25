using Microsoft.UI.Xaml;

namespace TidyWindow.Next.Desktop;

/// <summary>A message that appears over the page, optionally with one button. It goes away on its own unless it has no time limit, and waits while it is being read.</summary>
public sealed class ToastItem : ObservableState
{
    private readonly Action<ToastItem> close;
    private readonly Action<ToastItem, Exception> failed;
    private Func<Task>? action, secondAction;
    private Action? onDismiss;

    /// <param name="failed">Told when the action throws, so a button on a toast can never end the app from the click that pressed it.</param>
    /// <param name="secondLabel">An optional second button, for a message that offers two ways forward.</param>
    /// <param name="onDismiss">Called when the person dismisses the toast with its Dismiss button. Not called when a button on it is used, or when the toast is taken away by the program.</param>
    public ToastItem(string key, ToastKind kind, string title, string detail, string actionLabel, Func<Task>? action, Action<ToastItem> close, Action<ToastItem, Exception> failed, double seconds, Func<long> now,
        string secondLabel = "", Func<Task>? secondAction = null, Action? onDismiss = null)
    {
        Key = key; this.close = close; this.failed = failed; Kind = kind; Title = title; Detail = detail; ActionLabel = actionLabel; this.action = action;
        SecondLabel = secondLabel; this.secondAction = secondAction; this.onDismiss = onDismiss;
        Countdown = new(TimeSpan.FromSeconds(seconds), now);
    }

    public string Key { get; }
    public ToastKind Kind { get; private set; }
    public string Title { get; private set; }
    public string Detail { get; private set; }
    public string ActionLabel { get; private set; }
    public string SecondLabel { get; private set; }
    public Countdown Countdown { get; }
    /// <summary>Figures shown in place of the detail when the toast is opened; empty for most messages.</summary>
    public IReadOnlyList<StatItem> Rows { get; private set; } = [];
    /// <summary>Text under the figures.</summary>
    public string Notes { get; private set; } = "";
    internal void Show(IReadOnlyList<StatItem>? rows, string notes) { Rows = rows ?? []; Notes = notes; }
    /// <summary>How long the toast stays before it goes away on its own; 0 means until it is dismissed.</summary>
    public double Seconds => Countdown.Total.TotalSeconds;

    private int count = 1;
    /// <summary>How many times this same message has come up while it was still showing.</summary>
    public int Count { get => count; private set { if (Set(ref count, value)) { Changed(nameof(CountText)); Changed(nameof(CountVisibility)); } } }
    public string CountText => "×" + Count;
    public Visibility CountVisibility => Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    private bool closing;
    /// <summary>Set once the toast has been told to go; the card plays its exit and the toast is removed right after.</summary>
    public bool Closing { get => closing; internal set => Set(ref closing, value); }

    /// <summary>Raised when the message or its time was renewed, so the card can show it and restart its timer bar.</summary>
    public event Action<bool>? Renewed;
    /// <summary>Raised when the countdown stopped or carried on.</summary>
    public event Action? HoldChanged;

    public Visibility TimerVisibility => Seconds > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DetailVisibility => Detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActionVisibility => action is not null && ActionLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SecondVisibility => secondAction is not null && SecondLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Spoken by screen readers when the toast appears.</summary>
    public string Announcement => Detail.Length > 0 ? Title + ". " + Detail : Title;
    /// <summary>What copying puts on the clipboard.</summary>
    public string CopyText => string.Join("\n\n", new[] { Title, Detail, string.Join("\n", Rows.Select(x => x.Label + ": " + x.Value)), Notes }.Where(x => x.Length > 0));

    /// <summary>Stops or restarts the countdown for a reason (the pointer is over the toast, it is open for reading, the window is not in use).</summary>
    public void Hold(string reason, bool on) { if (Countdown.Hold(reason, on)) HoldChanged?.Invoke(); }

    /// <summary>The same message came up again, or the thing it is about changed: show the new text in the same toast and give it its full time again.</summary>
    internal void Renew(ToastKind kind, string title, string detail, string actionLabel, Func<Task>? run, double seconds, string secondLabel = "", Func<Task>? runSecond = null, Action? dismissed = null, IReadOnlyList<StatItem>? rows = null, string notes = "")
    {
        Show(rows, notes);
        var same = Kind == kind && Title == title && Detail == detail;
        Kind = kind; Title = title; Detail = detail; ActionLabel = actionLabel; action = run; SecondLabel = secondLabel; secondAction = runSecond; onDismiss = dismissed;
        if (same) Count++; else Count = 1;
        Countdown.Restart(TimeSpan.FromSeconds(seconds));
        foreach (var name in new[] { nameof(Kind), nameof(Title), nameof(Detail), nameof(ActionLabel), nameof(TimerVisibility), nameof(DetailVisibility), nameof(ActionVisibility), nameof(SecondLabel), nameof(SecondVisibility), nameof(Announcement), nameof(CopyText), nameof(Rows) })
            Changed(name);
        Renewed?.Invoke(same);
    }

    /// <summary>The person's own Dismiss: tells whoever asked to know, then takes the toast away. A toast already on its way out was taken away by the program, so nobody is told.</summary>
    public void Dismiss()
    {
        if (!Closing) { try { onDismiss?.Invoke(); } catch { /* What the owner does with a dismissal must not keep the toast on screen. */ } }
        close(this);
    }

    /// <summary>Takes the toast away and runs its action. What the action throws is reported through the center, never to the caller.</summary>
    public Task RunAsync() => RunAsync(action);

    /// <summary>The same for the second button.</summary>
    public Task RunSecondAsync() => RunAsync(secondAction);

    private async Task RunAsync(Func<Task>? run)
    {
        close(this);
        if (run is null) return;
        try { await run(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { failed(this, ex); }
    }
}
