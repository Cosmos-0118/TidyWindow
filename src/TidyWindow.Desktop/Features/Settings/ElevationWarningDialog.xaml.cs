using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The warning shown before TidyWindow keeps its administrator helper open for the whole session. Nothing is enabled by showing it: the caller reads <see cref="Confirmed"/> after the
/// dialog closes. "Keep off" has the focus, Escape means no, and the confirm button stays disabled until the person ticks that they understand.
/// </summary>
public sealed partial class ElevationWarningDialog : ContentDialog
{
    private XamlRoot? watchedRoot;

    public ElevationWarningDialog()
    {
        InitializeComponent();
        // Listening starts when it is actually shown: the window's dialog gate can turn it away, and then Closed never comes.
        Opened += DialogOpened;
        Closed += DialogClosed;
    }

    /// <summary>True only when the person ticked the box and chose to enable. Every other way of closing the dialog leaves it false.</summary>
    public bool Confirmed { get; private set; }

    /// <summary>Binds the dialog to the window root, sizes it to the available space, and applies the active theme before showing.</summary>
    public void Prepare(XamlRoot? root)
    {
        if (root is not null)
        {
            XamlRoot = root;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
    }

    private void DialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        Confirmed = false;
        ThemeEngine.Changed += ThemeChanged;
        if (XamlRoot is { } root)
        {
            watchedRoot = root;
            root.Changed += RootChanged;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
        // The safe answer is the one at hand.
        KeepOffButton.Focus(FocusState.Programmatic);
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        ThemeEngine.Changed -= ThemeChanged;
        if (watchedRoot is not null) { watchedRoot.Changed -= RootChanged; watchedRoot = null; }
        Opened -= DialogOpened;
        Closed -= DialogClosed;
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySize(sender.Size);

    private void ThemeChanged(AppTheme theme) => DialogChrome.ApplyTheme(this, theme, flip: true);

    private void ApplySize(Windows.Foundation.Size available)
    {
        var width = Math.Clamp(available.Width - 64, 380, 500);
        var height = Math.Min(Math.Clamp(available.Height - 64, 380, 640), Math.Max(available.Height - 16, 300));
        DialogRoot.Width = width;
        BodyScroll.MaxHeight = Math.Max(140, height - 150);
        DialogChrome.Fit(this, width, height);
    }

    private void AcknowledgeChanged(object sender, RoutedEventArgs e) => EnableButton.IsEnabled = Acknowledge.IsChecked == true;

    private void KeepOffClick(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        Hide();
    }

    private void EnableClick(object sender, RoutedEventArgs e)
    {
        if (Acknowledge.IsChecked != true) return;
        Confirmed = true;
        Hide();
    }

    private void EscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Confirmed = false;
        Hide();
    }
}
