using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// One fix up close, as a small app of its own: a calm first page with the choices, and pages behind it for how it works, what it changes, the exact
/// commands and the run. It keeps one width, and the footer always holds the one main action. What has to be confirmed is asked in the footer.
/// </summary>
public sealed partial class FixDetailsDialog : ContentDialog
{
    private enum Confirming { None, Run, Stop, StopWaiting }

    private readonly FixRow row;
    private readonly FixesViewModel model;
    private readonly List<(Border Bar, FixTone Tone)> segments = [];
    private readonly List<Button> allButtons = [];
    private FixPage page;
    private Confirming confirming;
    private int step;
    private bool logOpen;
    private XamlRoot? watchedRoot;
    // Following the newest output, as the Queue does: on until the person scrolls up, back on when they scroll to the bottom.
    private bool follow = true;
    private double offset = double.NaN;

    /// <summary>The person asked to watch this in the Queue page instead.</summary>
    public bool OpenQueueRequested { get; private set; }

    public FixDetailsDialog(FixRow row, FixesViewModel model, FixPage page)
    {
        this.row = row;
        this.model = model;
        InitializeComponent();
        row.CloseStages();
        DataContext = row;
        if (row.Item.RestartFirst && PendingRestart.Find() is { } pending)
        {
            RestartBannerText.Text = L.Format("fixes.restart_pending_restart_windows_first_for", ("pending", pending));
            RestartBanner.Visibility = Visibility.Visible;
        }
        // Listening starts when it is actually shown: the window's dialog gate can turn it away, and then Closed never comes.
        Opened += DialogOpened;
        Closed += DialogClosed;
        Show(page);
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
        row.PropertyChanged += RowChanged;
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
        row.PropertyChanged -= RowChanged;
        ThemeEngine.Changed -= ThemeChanged;
        if (watchedRoot is not null) { watchedRoot.Changed -= RootChanged; watchedRoot = null; }
        Opened -= DialogOpened;
        Closed -= DialogClosed;
        // The row outlives this dialog; letting go of it drops the bindings' handlers on it too.
        DataContext = null;
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySize(sender.Size);

    private void ThemeChanged(AppTheme theme)
    {
        DialogChrome.ApplyTheme(this, theme, flip: true);
        row.Repaint();
        Paint();
        if (page == FixPage.Commands) ShowStep(step);
    }

    private void ApplySize(Windows.Foundation.Size available)
    {
        var (width, height, body) = FixText.PopupSizeFor(available.Width, available.Height);
        DialogRoot.Width = width;
        HomePanel.MaxHeight = HowPanel.MaxHeight = ChangesPanel.MaxHeight = SummaryScroll.MaxHeight = body;
        LogHost.Height = Math.Min(body, 440);
        CodeBox.Height = Math.Clamp(body - 172, 90, 250);
        DialogChrome.Fit(this, width, height);
    }

    // The colours that depend on more than the theme's own brushes.
    private void Paint()
    {
        NothingTile.Background = FixTint.Of(FixTone.Good, "Soft");
        NothingTile.BorderBrush = FixTint.Of(FixTone.Good, "Edge");
        NothingFill.Fill = NothingLine.Stroke = FixTint.Of(FixTone.Good, "Ink");
        var tone = row.Busy ? FixTone.Repair : row.RunRowTone;
        VerdictTile.Background = FixTint.Of(tone, "Soft");
        VerdictTile.BorderBrush = FixTint.Of(tone, "Edge");
        VerdictLine.Stroke = FixTint.Of(tone, "Ink");
        if (!row.Busy) FixIcon.SetKind(VerdictLine, row.RunRowIcon);
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        var all = string.IsNullOrEmpty(e.PropertyName);
        if (all || e.PropertyName is nameof(FixRow.BusyVisibility) or nameof(FixRow.RunRowTone)) { Paint(); ShowFooter(); }
        if (all || e.PropertyName is nameof(FixRow.AllOptionsText)) foreach (var button in allButtons) button.Content = row.AllOptionsText;
        if (all) ShowTitle();
        // A confirmation for something that no longer applies (the fix ended meanwhile) is put away.
        if (confirming == Confirming.Stop && !row.CanStop || confirming == Confirming.StopWaiting && !row.CanStopWaiting || confirming == Confirming.Run && row.Busy) HideConfirm();
    }

    // ---- Pages ----

    private void Show(FixPage next)
    {
        var deeper = next > page;
        page = next;
        HideConfirm();
        HomePanel.Visibility = On(next == FixPage.Home);
        HowPanel.Visibility = On(next == FixPage.How);
        ChangesPanel.Visibility = On(next == FixPage.Changes);
        CommandsPanel.Visibility = On(next == FixPage.Commands);
        RunPanel.Visibility = On(next == FixPage.Run);
        BackButton.Visibility = On(next != FixPage.Home);
        FixGlyph.Visibility = On(next == FixPage.Home);
        if (next == FixPage.Commands) { BuildChapters(); ShowStep(0); }
        if (next == FixPage.Run) { logOpen = false; follow = true; offset = double.NaN; }
        ShowTitle();
        Paint();
        ShowFooter();
        FrameworkElement body = next switch { FixPage.How => HowPanel, FixPage.Changes => ChangesPanel, FixPage.Commands => CommandsPanel, FixPage.Run => RunPanel, _ => HomePanel };
        Motion.RevealTab(body, deeper ? 1 : -1);
        // The button that led here is gone, so the way back takes the keyboard.
        if (IsLoaded) (next == FixPage.Home ? RunButton : BackButton).Focus(FocusState.Programmatic);
    }

    private static Visibility On(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private void ShowTitle()
    {
        PageTitle.Text = page switch { FixPage.How => L.Get("fixes.how_it_works"), FixPage.Changes => L.Get("fixes.what_it_changes"), FixPage.Commands => L.Get("fixes.commands"), _ => row.Name };
        PageSub.Text = page is FixPage.Home or FixPage.Run ? "" : row.Name;
    }

    private void ShowFooter()
    {
        var running = page == FixPage.Run;
        DurationLine.Visibility = On(page == FixPage.Home && row.DurationText.Length > 0);
        ViewCommands.Visibility = On(page == FixPage.How);
        CopyAll.Visibility = On(page == FixPage.Commands);
        RunTools.Visibility = RunActions.Visibility = On(running);
        RunButton.Visibility = On(!running);
        var log = running && logOpen;
        LogHost.Visibility = On(log);
        SummaryScroll.Visibility = On(!log);
        LogToggle.Visibility = On(row.HasOutput);
        LogToggle.Content = L.Get(logOpen ? "fixes.hide_log" : "fixes.show_log");
        CopyLog.Visibility = On(log && row.HasOutput);
    }

    private void BackClick(object sender, RoutedEventArgs e) => Back();
    private void BackInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; Back(); }
    // The commands are reached from "How it works", so that is where they lead back to.
    private void Back() { if (page != FixPage.Home) Show(page == FixPage.Commands ? FixPage.How : FixPage.Home); }

    private void HowClick(object sender, RoutedEventArgs e) => Show(FixPage.How);
    private void ChangesClick(object sender, RoutedEventArgs e) => Show(FixPage.Changes);
    private void CommandsClick(object sender, RoutedEventArgs e) => Show(FixPage.Commands);
    private void LastRunClick(object sender, RoutedEventArgs e) => Show(FixPage.Run);
    private void StageClick(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is FixStageView stage) row.ToggleStage(stage); }

    // ---- Options ----

    // A flyout is not part of the tree it opens over, so what it shows is handed to it.
    private void OptionInfoOpening(object? sender, object e)
    {
        if (sender is Flyout { Content: FrameworkElement content, Target.DataContext: FixOptionRow option }) content.DataContext = option;
    }

    private void ToggleAllLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (!allButtons.Contains(button)) allButtons.Add(button);
        button.Content = row.AllOptionsText;
    }

    private void ToggleAllClick(object sender, RoutedEventArgs e) => row.ToggleAllOptions();

    // ---- Commands ----

    /// <summary>The bar over the commands: a piece for every step in the colour of its stage, with a gap between stages.</summary>
    private void BuildChapters()
    {
        Chapters.Children.Clear();
        Chapters.ColumnDefinitions.Clear();
        segments.Clear();
        FixStageView? before = null;
        foreach (var line in row.Lines)
        {
            Chapters.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            var bar = new Border { CornerRadius = new(2), Height = 4, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            // Only the pointer uses these: the arrows and the list of steps are there for the keyboard.
            var piece = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Margin = new(before is null ? 0 : ReferenceEquals(before, line.Stage) ? 2 : 8, 0, 0, 0) };
            piece.Children.Add(bar);
            ToolTipService.SetToolTip(piece, line.Title);
            AutomationProperties.SetAccessibilityView(piece, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            var index = line.Index;
            piece.Tapped += (_, _) => ShowStep(index);
            Grid.SetColumn(piece, index);
            Chapters.Children.Add(piece);
            segments.Add((bar, line.Stage.Tone));
            before = line.Stage;
        }
    }

    private void ShowStep(int index)
    {
        var lines = row.Lines;
        if (lines.Count == 0) return;
        step = Math.Clamp(index, 0, lines.Count - 1);
        var line = lines[step];
        StepStage.Text = line.Stage.Title;
        StepStage.Foreground = FixTint.Of(line.Stage.Tone, "Ink");
        StepTitle.Text = line.Title;
        ToolTipService.SetToolTip(StepTitle, line.Title);
        AutomationProperties.SetName(StepPicker, $"{line.Stage.Title}: {line.Title}");
        StepAbout.Text = line.About;
        ToolTipService.SetToolTip(StepAbout, line.About);
        StepPlace.Text = L.Format("fixes.step_place", ("number", step + 1), ("count", lines.Count));
        PreviousStep.IsEnabled = step > 0;
        NextStep.IsEnabled = step < lines.Count - 1;
        CodeLines.ItemsSource = null;
        CodeLines.ItemsSource = line.Code;
        CodeScroll.ChangeView(null, 0, null, true);
        CopyStepIcon.Glyph = "\uE8C8";
        for (var i = 0; i < segments.Count; i++)
        {
            segments[i].Bar.Background = FixTint.Of(segments[i].Tone, "Ink");
            segments[i].Bar.Opacity = i == step ? 1 : i < step ? 0.5 : 0.22;
            segments[i].Bar.Height = i == step ? 6 : 4;
        }
    }

    private void PreviousStepClick(object sender, RoutedEventArgs e) => ShowStep(step - 1);
    private void NextStepClick(object sender, RoutedEventArgs e) => ShowStep(step + 1);

    private void CommandsKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right)) return;
        var forward = e.Key == Windows.System.VirtualKey.Right != (DialogChrome.Direction == FlowDirection.RightToLeft);
        ShowStep(step + (forward ? 1 : -1));
        e.Handled = true;
    }

    private void StepListOpening(object? sender, object e)
    {
        StepList.Children.Clear();
        FixStageView? before = null;
        Button? here = null;
        foreach (var line in row.Lines)
        {
            if (!ReferenceEquals(before, line.Stage))
                StepList.Children.Add(new TextBlock { Text = line.Stage.Title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = FixTint.Of(line.Stage.Tone, "Ink"), Margin = new(11, before is null ? 5 : 11, 11, 3) });
            before = line.Stage;
            var index = line.Index;
            var item = new Button
            {
                Style = (Style)Resources["RowButton"], Padding = new(11, 7, 11, 7), Content = new TextBlock { Text = line.Title, FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                    FontWeight = index == step ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal, Foreground = index == step ? FixTint.Of(line.Stage.Tone, "Ink") : BrushCache.Of(ThemeEngine.Effective.TextPrimary) }
            };
            AutomationProperties.SetName(item, line.Title);
            item.Click += (_, _) => { StepFlyout.Hide(); ShowStep(index); };
            StepList.Children.Add(item);
            if (index == step) here = item;
        }
        DispatcherQueue.TryEnqueue(() => here?.StartBringIntoView(new() { AnimationDesired = false }));
    }

    private async void CopyStepClick(object sender, RoutedEventArgs e)
    {
        var lines = row.Lines;
        if (step >= lines.Count || !TryCopy(lines[step].CopyText)) return;
        CopyStepIcon.Glyph = "\uE73E";
        await Task.Delay(1500);
        CopyStepIcon.Glyph = "\uE8C8";
    }

    private async void CopyAllClick(object sender, RoutedEventArgs e)
    {
        CopyAllLabel.Text = TryCopy(row.AllCommandsText) ? L.Get("common.copied") : L.Get("fixes.clipboard_busy");
        await Task.Delay(1500);
        CopyAllLabel.Text = L.Get("fixes.copy_all");
    }

    // ---- Run and close ----

    private void CloseClick(object sender, RoutedEventArgs e) => Hide();

    private void EscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (confirming != Confirming.None) HideConfirm(); else Hide();
    }

    private void RunFixClick(object sender, RoutedEventArgs e)
    {
        if (row.Busy) return;
        if (FixesViewModel.ShortWarning(row) is { } question) Confirm(Confirming.Run, question, L.Get("fixes.yes_run_it"), L.Get("common.not_now"));
        else Run();
    }

    private void Run()
    {
        model.Run(row);
        Show(FixPage.Run);
    }

    private void Confirm(Confirming what, string text, string yes, string no)
    {
        confirming = what;
        ConfirmText.Text = text;
        ConfirmYes.Content = yes;
        ConfirmNo.Content = no;
        Footer.Visibility = Visibility.Collapsed;
        ConfirmBar.Visibility = Visibility.Visible;
        ConfirmNo.Focus(FocusState.Programmatic);
    }

    private void ConfirmYesClick(object sender, RoutedEventArgs e)
    {
        var what = confirming;
        HideConfirm();
        if (what == Confirming.Run) Run();
        else if (what == Confirming.Stop) model.Stop(row);
        else if (what == Confirming.StopWaiting) model.StopWaiting(row);
    }

    private void ConfirmNoClick(object sender, RoutedEventArgs e) => HideConfirm();

    private void HideConfirm()
    {
        confirming = Confirming.None;
        ConfirmBar.Visibility = Visibility.Collapsed;
        Footer.Visibility = Visibility.Visible;
    }

    // ---- Output ----

    private void ToggleLogClick(object sender, RoutedEventArgs e)
    {
        logOpen = !logOpen;
        ShowFooter();
        if (logOpen) { follow = true; offset = double.NaN; ScrollToEnd(); }
    }

    private async void CopyOutputClick(object sender, RoutedEventArgs e)
    {
        CopyOutputLabel.Text = TryCopy(row.OutputText) ? L.Get("common.copied") : L.Get("fixes.clipboard_busy");
        await Task.Delay(1500);
        CopyOutputLabel.Text = L.Get("common.copy");
    }

    private void StopClick(object sender, RoutedEventArgs e) => Confirm(Confirming.Stop, FixesViewModel.StopNote, L.Get("fixes.stop_it"), L.Get("fixes.keep_running"));
    private void StopWaitingClick(object sender, RoutedEventArgs e) => Confirm(Confirming.StopWaiting, FixesViewModel.StopWaitingNote, L.Get("fixes.stop_waiting"), L.Get("fixes.keep_waiting"));
    private void RemoveClick(object sender, RoutedEventArgs e) => model.CancelQueued(row);

    private void OpenQueueClick(object sender, RoutedEventArgs e)
    {
        OpenQueueRequested = true;
        Hide();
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
