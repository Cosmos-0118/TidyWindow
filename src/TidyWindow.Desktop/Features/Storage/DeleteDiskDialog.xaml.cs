using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// Compact confirmation shown before a virtual disk is deleted permanently. Nothing is deleted by showing it: the caller reads <see cref="Confirmed"/> after the dialog closes.
/// "Cancel" keeps initial focus, Escape closes, and "Delete" stays disabled until the person ticks the checkbox.
/// </summary>
public sealed partial class DeleteDiskDialog : ContentDialog
{
    private XamlRoot? watchedRoot;

    public DeleteDiskDialog(DiskRow row)
    {
        InitializeComponent();
        var name = row.Name;
        TitleText.Text = L.Format("storage.delete_2", ("name", name));
        SummaryText.Text = row.DeleteSummaryText;
        StorageIcon.SetKind(DiskIconPath, row.Icon);
        TargetNameText.Text = name;
        TargetMetaText.Text = $"{row.KindText} · {row.FileName}";
        TargetSizeText.Text = row.OnDiskText;
        ToolTipService.SetToolTip(TargetCard, row.Path);

        if (row.DeleteRunningNotice is { Length: > 0 } runningNotice)
        {
            RunningText.Text = runningNotice;
            RunningBanner.Visibility = Visibility.Visible;
        }

        var consent = L.Format("storage.permanently_delete", ("name", name));
        Acknowledge.Content = consent;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Acknowledge, consent);
        // Listening starts when it is actually shown: the window's dialog gate can turn it away, and then Closed never comes.
        Opened += DialogOpened;
        Closed += DialogClosed;
    }

    /// <summary>True only when the person ticked the box and chose to delete. Every other way of closing the dialog leaves it false.</summary>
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
        CancelButton.Focus(FocusState.Programmatic);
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
        var width = Math.Clamp(available.Width - 64, 340, 420);
        var height = Math.Min(Math.Clamp(available.Height - 64, 240, 520), Math.Max(available.Height - 16, 240));
        DialogRoot.Width = width;
        DialogChrome.Fit(this, width, height);
    }

    private void AcknowledgeChanged(object sender, RoutedEventArgs e) => DeleteButton.IsEnabled = Acknowledge.IsChecked == true;

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        Hide();
    }

    private void DeleteClick(object sender, RoutedEventArgs e)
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
