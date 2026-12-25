using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The one-time, top-right request to star TidyWindow on GitHub. It asks quietly, stars in place when that can be done without leaving the app (and turns into
/// a thank-you with a little confetti), and otherwise opens the repository in the browser. Whoever shows it decides when; it only reports what the person chose.
/// </summary>
public sealed partial class StarPromptToast : UserControl
{
    private enum Phase { Asking, Starring, Thanks, Closed }

    private const float Elevation = 32f;
    private static readonly TimeSpan EnterTime = TimeSpan.FromMilliseconds(220), ThanksTime = TimeSpan.FromSeconds(5);
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private Phase phase = Phase.Asking;
    private bool canStarInPlace, presented;
    private UIElement? shadowReceiver;
    private CancellationTokenSource? starring;
    private Countdown? countdown;
    private DispatcherQueueTimer? tick, hide;

    public StarPromptToast()
    {
        InitializeComponent();
        Loaded += (_, _) => ApplyShadow();
        ActualThemeChanged += (_, _) => UpdateAppearance();
        Unloaded += (_, _) => Stop();
    }

    /// <summary>Stars the repository without leaving the app; true when it worked. Used only when the card was presented with <c>canStarInPlace</c>.</summary>
    public Func<CancellationToken, Task<bool>>? StarAsync { get; set; }

    /// <summary>A layer over the page that takes no clicks, where the confetti is thrown.</summary>
    public FrameworkElement? ConfettiLayer { get; set; }

    /// <summary>A non-ancestor element behind the card that receives its floating shadow.</summary>
    public UIElement? ShadowReceiver
    {
        get => shadowReceiver;
        set { shadowReceiver = value; ApplyShadow(); }
    }
    /// <summary>The repository is starred.</summary>
    public event Action? Starred;

    /// <summary>The person closed the card, or was sent to the browser: either way it should not come back.</summary>
    public event Action? Dismissed;

    /// <summary>Shows the card once. Does nothing if it was shown before.</summary>
    public void Present(bool canStarInPlace)
    {
        if (presented) return;
        presented = true;
        this.canStarInPlace = canStarInPlace;
        Visibility = Visibility.Visible;
        ThemeEngine.Changed -= Themed; ThemeEngine.Changed += Themed;
        ApplyShadow();
        UpdateAppearance();
        Enter();
    }

    private void Themed(AppTheme theme) => UpdateAppearance();

    private void ApplyShadow()
    {
        if (shadowReceiver is null || Card.Shadow is not null || !IsLoaded) return;
        var shadow = new ThemeShadow();
        try { shadow.Receivers.Add(shadowReceiver); }
        catch (ArgumentException) { return; }
        Card.Shadow = shadow;
        Card.Translation = new Vector3(0, 0, Elevation);
    }

    // ----- Look -----

    // Neutral floating surface matching ToastCard; only the leading glyph carries colour (amber star -> green check).
    private void UpdateAppearance()
    {
        var theme = ThemeEngine.Effective;
        var thanks = phase == Phase.Thanks;
        var colour = thanks ? theme.Good : theme.Warn;
        Mark.Glyph = thanks ? "\uEC61" : "\uE735";
        Mark.Foreground = BrushCache.Of(colour);
        if (SystemUi.HighContrast)
        {
            Card.BorderThickness = new Thickness(2);
            Card.ClearValue(Border.BackgroundProperty);
            Card.ClearValue(Border.BorderBrushProperty);
            return;
        }
        Card.BorderThickness = new Thickness(1);
        Card.Background = BrushCache.Of(theme.IsLight ? theme.Canvas : theme.Elevated);
        Card.BorderBrush = BrushCache.Of(theme.IsLight ? theme.Border : theme.Border.Mix(theme.TextPrimary, 0.10) with { A = 255 });
    }

    // ----- Coming and going -----

    private Visual CardVisual => ElementCompositionPreview.GetElementVisual(Card);

    private void Enter()
    {
        var visual = CardVisual;
        ElementCompositionPreview.SetIsTranslationEnabled(Card, true);
        var rest = new Vector3(0, 0, Elevation);
        if (!animate)
        {
            visual.Opacity = 1;
            visual.Properties.InsertVector3("Translation", rest);
            return;
        }
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f));
        visual.Opacity = 0;
        visual.Properties.InsertVector3("Translation", new(0, -10, Elevation));
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 1f, ease); fade.Duration = EnterTime;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(1f, rest, ease); slide.Duration = EnterTime;
        visual.StartAnimation("Opacity", fade);
        visual.Properties.StartAnimation("Translation", slide);
    }

    /// <summary>Fades away and leaves the layout. Safe to call more than once.</summary>
    private void Close()
    {
        if (phase == Phase.Closed) return;
        phase = Phase.Closed;
        Stop();
        Card.IsHitTestVisible = false;
        var visual = CardVisual;
        if (!animate) { visual.Opacity = 0; Visibility = Visibility.Collapsed; return; }
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.4f, 0f), new(1f, 1f));
        var time = ToastCenter.ExitTime - TimeSpan.FromMilliseconds(20);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 0f, ease); fade.Duration = time;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(1f, new(0, -8, Elevation), ease); slide.Duration = time;
        visual.StartAnimation("Opacity", fade);
        visual.Properties.StartAnimation("Translation", slide);
        hide = DispatcherQueue.CreateTimer();
        hide.Interval = ToastCenter.ExitTime; hide.IsRepeating = false;
        hide.Tick += (_, _) => Visibility = Visibility.Collapsed;
        hide.Start();
    }
    // Everything that outlives a single call: the thanks timer, a star still in flight, the theme listener.
    private void Stop()
    {
        tick?.Stop(); tick = null;
        starring?.Cancel();
        ThemeEngine.Changed -= Themed;
    }

    // ----- Choices -----

    private async void StarClick(object sender, RoutedEventArgs e)
    {
        if (phase != Phase.Asking) return;
        try
        {
            if (!canStarInPlace || StarAsync is null) { await OpenRepositoryAsync(); return; }
            phase = Phase.Starring;
            SetBusy(true);
            // Left for the garbage collector: it has no timer or wait handle, and Close may cancel it at any moment.
            var attempt = starring = new CancellationTokenSource();
            var done = false;
            try { done = await StarAsync(attempt.Token); }
            catch (OperationCanceledException) { return; }
            // Whatever went wrong, the person still gets to star it in the browser.
            catch (Exception) { done = false; }
            if (phase != Phase.Starring) return;
            if (done) ShowThanks();
            else { phase = Phase.Asking; SetBusy(false); await OpenRepositoryAsync(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Close(); }
    }

    private void SetBusy(bool busy)
    {
        StarButton.IsEnabled = !busy;
        StarLabel.Text = busy ? L.Get("control.starring") : L.Get("control.star_on_github");
        Spinner.Visibility = busy && animate ? Visibility.Visible : Visibility.Collapsed;
        Spinner.IsActive = busy && animate;
        AutomationProperties.SetName(StarButton, busy ? L.Get("control.starring_tidywindow_on_github") : L.Get("control.star_tidywindow_on_github"));
    }

    private void ShowThanks()
    {
        phase = Phase.Thanks;
        TitleText.Text = L.Get("control.thanks_for_the_star");
        DetailText.Text = L.Get("control.it_really_helps_tidywindow_grow");
        ActionsRow.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(Card, L.Get("control.thanks_for_the_star_it_really_helps"));
        UpdateAppearance();
        Starred?.Invoke();
        PlayConfetti();
        countdown = new Countdown(ThanksTime, () => Environment.TickCount64);
        tick = DispatcherQueue.CreateTimer();
        tick.Interval = TimeSpan.FromMilliseconds(150);
        tick.Tick += (_, _) => { if (countdown.Expired) Close(); };
        tick.Start();
    }

    private void PlayConfetti()
    {
        if (!animate || ConfettiLayer is not { } layer) return;
        try
        {
            var origin = Card.TransformToVisual(layer).TransformPoint(new(Card.ActualWidth / 2, 8));
            ConfettiBurst.Play(layer, origin, ThemeEngine.Effective);
        }
        // The card and the layer are not in the same window any more; the thanks is enough.
        catch (ArgumentException) { }
    }

    private void DismissClick(object sender, RoutedEventArgs e) => Dismiss();

    private void Dismiss()
    {
        if (phase == Phase.Closed) return;
        // The thanks has already been counted; only a request that was turned down is remembered as dismissed.
        if (phase != Phase.Thanks) Dismissed?.Invoke();
        Close();
    }

    /// <summary>Goes to the repository page in the browser, and does not ask again.</summary>
    private async Task OpenRepositoryAsync()
    {
        Dismissed?.Invoke();
        Close();
        try
        {
            if (await Windows.System.Launcher.LaunchUriAsync(new Uri(GitHubStarClient.RepositoryUrl))) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(GitHubStarClient.RepositoryUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    // ----- The thanks timer -----

    private void Hold(string reason, bool on) => countdown?.Hold(reason, on);

    private void PointerOver(object sender, PointerRoutedEventArgs e) => Hold("pointer", true);
    private void PointerAway(object sender, PointerRoutedEventArgs e) => Hold("pointer", false);
    private void FocusInside(object sender, RoutedEventArgs e) => Hold("focus", true);
    private void FocusOutside(object sender, RoutedEventArgs e) => Hold("focus", false);

    private void CardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        e.Handled = true;
        Dismiss();
    }
}
