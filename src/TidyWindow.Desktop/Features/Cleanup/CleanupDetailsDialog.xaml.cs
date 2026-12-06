using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// One cleanup item up close: its whole description, what to know before ticking it, and the folders it cleans. Rows show only the
/// opening sentence so the page stays readable on small windows; this popup carries the rest, in the same style as the Fixes popup.
/// </summary>
public sealed partial class CleanupDetailsDialog : ContentDialog
{
    private const double MaxDialogWidth = 640;
    private XamlRoot? watchedRoot;

    /// <summary>The person asked to see the folders listed under the row.</summary>
    public bool ShowFoldersRequested { get; private set; }

    public CleanupDetailsDialog(CleanupRow row)
    {
        InitializeComponent();
        DataContext = row;
        // Listening starts when it is actually shown: the window's dialog gate can turn it away, and then Closed never comes.
        Opened += DialogOpened;
        Closed += DialogClosed;
    }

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
        ThemeEngine.Changed += ThemeChanged;
        if (XamlRoot is { } root)
        {
            watchedRoot = root;
            root.Changed += RootChanged;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        ThemeEngine.Changed -= ThemeChanged;
        if (watchedRoot is not null) { watchedRoot.Changed -= RootChanged; watchedRoot = null; }
        Opened -= DialogOpened;
        Closed -= DialogClosed;
        // The row outlives this dialog; letting go of it drops the bindings' handlers on it too.
        DataContext = null;
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySize(sender.Size);
    private void ThemeChanged(AppTheme theme) => DialogChrome.ApplyTheme(this, theme, flip: true);

    private void ApplySize(Windows.Foundation.Size available)
    {
        var size = FixText.DialogSizeFor(available.Width, available.Height);
        var width = Math.Min(size.MaxWidth, MaxDialogWidth);
        DialogRoot.Width = width;
        BodyPanel.MaxHeight = size.BodyHeight;
        DialogChrome.Fit(this, width, size.MaxHeight);
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Hide();

    private void ShowFoldersClick(object sender, RoutedEventArgs e)
    {
        ShowFoldersRequested = true;
        Hide();
    }

    private void EscapeInvoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Hide();
    }
}
