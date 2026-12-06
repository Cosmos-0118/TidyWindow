using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// One fix up close: concise overview and options, the exact commands for those options, and live output. Running a fix that needs no
/// confirmation keeps this open on the output; one that does closes it with <see cref="RunRequested"/> set, so the page can ask first.
/// </summary>
public sealed partial class FixDetailsDialog : ContentDialog
{
    private enum Confirming { None, Stop, StopWaiting }

    private readonly FixRow row;
    private readonly FixesViewModel model;
    private Confirming confirming;
    private bool moreOpen;
    private XamlRoot? watchedRoot;
    // Following the newest output, as the Queue does: on until the person scrolls up, back on when they scroll to the bottom.
    private bool follow = true;
    private double offset = double.NaN;

    /// <summary>The person pressed Run on a fix that has to be confirmed first; the page asks and opens this again on the output.</summary>
    public bool RunRequested { get; private set; }
    /// <summary>The person asked to watch this in the Queue page instead.</summary>
    public bool OpenQueueRequested { get; private set; }

    public FixDetailsDialog(FixRow row, FixesViewModel model, FixDialogTab tab)
    {
        this.row = row;
        this.model = model;
        InitializeComponent();
        DataContext = row;
        if (row.Item.RestartFirst && PendingRestart.Find() is { } pending)
        {
            RestartBannerText.Text = $"Restart pending ({pending}). Restart Windows first for best results.";
            RestartBanner.Visibility = Visibility.Visible;
        }
        // Listening starts when it is actually shown: the window's dialog gate can turn it away, and then Closed never comes.
        Opened += DialogOpened;
        Closed += DialogClosed;
        Show(tab);
    }

    /// <summary>Binds the dialog to the window root, sizes it to the available space, and applies the active theme before showing.</summary>
    public void Prepare(XamlRoot? root)
    {
        if (root is not null)
        {
            XamlRoot = root;
            ApplySize(root.Size);
        }
        ApplyTheme(ThemeEngine.Current, flip: false);
    }

    private void DialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        row.PropertyChanged += RowChanged;
        ThemeEngine.Changed += ThemeChanged;
        if (XamlRoot is { } root)
        {
            watchedRoot = root;
            root.Changed += RootChanged;
            ApplySize(root.Size);
        }
        ApplyTheme(ThemeEngine.Current, flip: false);
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        row.PropertyChanged -= RowChanged;
        ThemeEngine.Changed -= ThemeChanged;
        if (watchedRoot is not null) { watchedRoot.Changed -= RootChanged; watchedRoot = null; }
        Opened -= DialogOpened;
        Closed -= DialogClosed;
        // The row outlives this dialog; letting go of it drops the bindings' handlers on it too.
        DataContext = null;
    }
    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySize(sender.Size);

    private void ThemeChanged(AppTheme theme) => ApplyTheme(theme, flip: true);

    private void ApplyTheme(AppTheme theme, bool flip)
    {
        var target = theme.IsLight ? ElementTheme.Light : ElementTheme.Dark;
        if (flip && RequestedTheme == target)
            RequestedTheme = target == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        RequestedTheme = target;
        PaintSurface();
    }

    /// <summary>Paints WinUI's ContentDialog chrome directly with the active theme and hides the unused default button bar.</summary>
    private void PaintSurface()
    {
        if (FindTemplatePart(this, "BackgroundElement") is Border surface)
        {
            if (SystemUi.HighContrast)
            {
                surface.ClearValue(Border.BackgroundProperty);
                surface.ClearValue(Border.BorderBrushProperty);
            }
            else
            {
                var theme = ThemeEngine.Effective;
                surface.Background = BrushCache.Of(theme.Elevated);
                surface.BorderBrush = BrushCache.Of(theme.Border);
            }
            surface.CornerRadius = new CornerRadius(12);
        }
        if (FindTemplatePart(this, "CommandSpace") is FrameworkElement commandSpace)
            commandSpace.Visibility = Visibility.Collapsed;
    }

    private void ApplySize(Windows.Foundation.Size available)
    {
        var size = FixText.DialogSizeFor(available.Width, available.Height);
        // Never set MaxWidth/MaxHeight on the ContentDialog itself — ContentDialog is the full-window overlay that centers BackgroundElement.
        Resources["ContentDialogMaxWidth"] = size.MaxWidth;
        Resources["ContentDialogMaxHeight"] = size.MaxHeight;
        DialogRoot.Width = size.MaxWidth;
        OverviewPanel.MaxHeight = size.BodyHeight;
        CommandsPanel.MaxHeight = size.BodyHeight;
        OutputPanel.Height = Math.Clamp(size.BodyHeight, 260, 520);
        if (FindTemplatePart(this, "BackgroundElement") is FrameworkElement surface)
        {
            surface.MaxWidth = size.MaxWidth;
            surface.MaxHeight = size.MaxHeight;
        }
    }

    private static DependencyObject? FindTemplatePart(DependencyObject root, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (FindTemplatePart(child, name) is { } found) return found;
        }
        return null;
    }

    private void ToggleMoreClick(object sender, RoutedEventArgs e)
    {
        moreOpen = !moreOpen;
        MorePanel.Visibility = moreOpen ? Visibility.Visible : Visibility.Collapsed;
        MoreChevron.Glyph = moreOpen ? "\uE70E" : "\uE70D";
        MoreLabel.Text = moreOpen ? "Hide details" : "More details";
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A confirmation for something that no longer applies (the fix ended meanwhile) is put away.
        if (confirming == Confirming.Stop && !row.CanStop || confirming == Confirming.StopWaiting && !row.CanStopWaiting) HideConfirm();
    }

    // ---- Tabs ----

    private void Show(FixDialogTab tab)
    {
        var button = tab switch { FixDialogTab.Commands => CommandsTab, FixDialogTab.Output => OutputTab, _ => OverviewTab };
        if (button.IsChecked == true) SetPanels(tab); else button.IsChecked = true;
    }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<FixDialogTab>(tag, out var tab)) SetPanels(tab);
    }

    private void SetPanels(FixDialogTab tab)
    {
        OverviewPanel.Visibility = tab == FixDialogTab.Overview ? Visibility.Visible : Visibility.Collapsed;
        CommandsPanel.Visibility = tab == FixDialogTab.Commands ? Visibility.Visible : Visibility.Collapsed;
        OutputPanel.Visibility = tab == FixDialogTab.Output ? Visibility.Visible : Visibility.Collapsed;
        if (tab != FixDialogTab.Output) return;
        follow = true;
        offset = double.NaN;
        ScrollToEnd();
    }

    private void ViewCommandsClick(object sender, RoutedEventArgs e) => Show(FixDialogTab.Commands);
    private void ChangeOptionsClick(object sender, RoutedEventArgs e) => Show(FixDialogTab.Overview);

    // ---- Run & Close ----

    private void CloseClick(object sender, RoutedEventArgs e) => Hide();

    private void EscapeInvoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Hide();
    }

    private void RunFixClick(object sender, RoutedEventArgs e)
    {
        if (row.Busy) return;
        if (FixesViewModel.Warning(row) is null)
        {
            // Nothing to confirm: queue it and stay, on the output, so the person sees it start.
            model.Run(row);
            Show(FixDialogTab.Output);
            return;
        }
        // The confirmation is a dialog of its own, and only one can be up, so this one closes and the page asks.
        RunRequested = true;
        Hide();
    }

    private async void CopyAllClick(object sender, RoutedEventArgs e)
    {
        var ok = TryCopy(row.AllCommandsText);
        CopyAllLabel.Text = ok ? "Copied" : "Clipboard busy";
        CopyAllIcon.Glyph = ok ? "" : "";
        await Task.Delay(1500);
        CopyAllLabel.Text = "Copy all";
        CopyAllIcon.Glyph = "";
    }

    private async void CopyStepClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FixStepView step || !TryCopy(step.Command)) return;
        step.SetCopied(true);
        await Task.Delay(1500);
        step.SetCopied(false);
    }

    private void ToggleCommandClick(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as FixStepView)?.ToggleCommand();

    // ---- Output ----

    private async void CopyOutputClick(object sender, RoutedEventArgs e)
    {
        var ok = TryCopy(row.OutputText);
        CopyOutputLabel.Text = ok ? "Copied" : "Clipboard busy";
        CopyOutputIcon.Glyph = ok ? "\uE73E" : "\uE8C8";
        await Task.Delay(1500);
        CopyOutputLabel.Text = "Copy";
        CopyOutputIcon.Glyph = "\uE8C8";
    }

    private void StopClick(object sender, RoutedEventArgs e) => Confirm(Confirming.Stop, FixesViewModel.StopNote, "Stop it", "Keep running");
    private void StopWaitingClick(object sender, RoutedEventArgs e) => Confirm(Confirming.StopWaiting, FixesViewModel.StopWaitingNote, "Stop waiting", "Keep waiting");
    private void RemoveClick(object sender, RoutedEventArgs e) => model.CancelQueued(row);

    private void OpenQueueClick(object sender, RoutedEventArgs e)
    {
        OpenQueueRequested = true;
        Hide();
    }

    private void Confirm(Confirming what, string text, string yes, string no)
    {
        confirming = what;
        ConfirmText.Text = text;
        ConfirmYes.Content = yes;
        ConfirmNo.Content = no;
        ConfirmBar.Visibility = Visibility.Visible;
        ConfirmNo.Focus(FocusState.Programmatic);
    }

    private void ConfirmYesClick(object sender, RoutedEventArgs e)
    {
        if (confirming == Confirming.Stop) model.Stop(row);
        else if (confirming == Confirming.StopWaiting) model.StopWaiting(row);
        HideConfirm();
    }

    private void ConfirmNoClick(object sender, RoutedEventArgs e) => HideConfirm();

    private void HideConfirm()
    {
        confirming = Confirming.None;
        ConfirmBar.Visibility = Visibility.Collapsed;
    }

    private void OutputViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate) return;
        // The first position seen is the baseline. After that, content growing is not a request to stop following; only a changed scroll position is.
        if (double.IsNaN(offset)) { offset = OutputScroll.VerticalOffset; return; }
        if (Math.Abs(OutputScroll.VerticalOffset - offset) > 0.5) follow = OutputScroll.ScrollableHeight - OutputScroll.VerticalOffset < 24;
        offset = OutputScroll.VerticalOffset;
    }

    private void OutputSizeChanged(object sender, SizeChangedEventArgs e) { if (follow) ScrollToEnd(); }

    private void ScrollToEnd() => DispatcherQueue.TryEnqueue(() => { if (follow) OutputScroll.ChangeView(null, OutputScroll.ScrollableHeight, null, true); });

    private static bool TryCopy(string text)
    {
        if (text.Length == 0) return false;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return false; }
    }
}
