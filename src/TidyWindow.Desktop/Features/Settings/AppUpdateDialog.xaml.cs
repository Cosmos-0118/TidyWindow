using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// The update pop-up. One surface with two stages in the same place: the update options (installer or portable ZIP, with the download's progress) and the release notes.
/// Going from one to the other slides it out and the other in while the pop-up widens or narrows. It never opens a second dialog (the window allows one at a time), so the
/// question about work still running is a banner here, and it reads and drives the same <see cref="SettingsViewModel"/> as the sidebar's Updates pill.
/// </summary>
public sealed partial class AppUpdateDialog : ContentDialog
{
    private enum Stage { Update, Notes }

    private readonly SettingsViewModel model;
    private readonly Visual updateVisual, notesVisual;
    private Stage stage = Stage.Update;
    // Bumped by every move between stages (and by closing), so a finished animation from an earlier move never changes what a later one set up.
    private int transitionGen;
    private Storyboard? shimmer, widthMove;
    private XamlRoot? watchedRoot;
    private Windows.Foundation.Size available = new(1200, 800);
    private double fitHeight;
    private bool open, busyAsked, refreshQueued;
    private string shownNotes = "\0";

    public AppUpdateDialog(SettingsViewModel model)
    {
        this.model = model;
        InitializeComponent();
        updateVisual = ElementCompositionPreview.GetElementVisual(UpdateStage);
        notesVisual = ElementCompositionPreview.GetElementVisual(ReleaseNotesStage);
        ElementCompositionPreview.SetIsTranslationEnabled(UpdateStage, true);
        ElementCompositionPreview.SetIsTranslationEnabled(ReleaseNotesStage, true);
        NotesView.LinkFailed += (_, message) => model.Report(L.Get("settings.the_link_could_not_be_opened"), message, "The link could not be opened");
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
        open = true;
        DataContext = model;
        model.PropertyChanged += ModelChanged;
        ThemeEngine.Changed += ThemeChanged;
        if (XamlRoot is { } root)
        {
            watchedRoot = root;
            root.Changed += RootChanged;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
        Refresh();
        UpdateDownloadBar();
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        open = false;
        transitionGen++;
        model.PropertyChanged -= ModelChanged;
        ThemeEngine.Changed -= ThemeChanged;
        if (watchedRoot is not null) { watchedRoot.Changed -= RootChanged; watchedRoot = null; }
        Opened -= DialogOpened;
        Closed -= DialogClosed;
        StopShimmer();
        CancelWidthMove();
        ResetVisual(updateVisual);
        ResetVisual(notesVisual);
        // The model outlives this dialog; letting go of it drops the bindings' handlers on it too, and the notes' elements go with the dialog.
        DataContext = null;
        NotesView.Markdown = "";
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySize(sender.Size);

    private void ThemeChanged(AppTheme theme)
    {
        DialogChrome.ApplyTheme(this, theme, flip: true);
        ApplySelection();
    }

    // ---- size ----

    private (double Width, double MaxHeight) SizeFor(Stage which) => which == Stage.Update
        ? (Math.Clamp(available.Width - 64, 440, 520), Math.Min(Math.Clamp(available.Height - 64, 380, 640), Math.Max(available.Height - 16, 300)))
        : (Math.Clamp(available.Width - 64, 540, 700), Math.Min(Math.Clamp(available.Height - 64, 460, 680), Math.Max(available.Height - 16, 300)));

    private void ApplySize(Windows.Foundation.Size size)
    {
        available = size;
        CancelWidthMove();
        var current = SizeFor(stage);
        DialogRoot.Width = current.Width;
        UpdateScroll.MaxHeight = Math.Max(140, SizeFor(Stage.Update).MaxHeight - 170);
        NotesScroll.MaxHeight = Math.Max(160, SizeFor(Stage.Notes).MaxHeight - 215);
        fitHeight = current.MaxHeight;
        DialogChrome.Fit(this, current.Width, current.MaxHeight);
    }

    private void StageHostSizeChanged(object sender, SizeChangedEventArgs e) =>
        StageHost.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };

    // ---- keeping the pop-up in step with the model ----

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SettingsViewModel.DownloadFraction) or nameof(SettingsViewModel.DownloadIndeterminate):
                UpdateDownloadBar();
                return;
            // Drawn by bindings, or not shown here.
            case nameof(SettingsViewModel.DownloadProgressText) or nameof(SettingsViewModel.DownloadPaceText) or nameof(SettingsViewModel.DownloadPercentText)
                or nameof(SettingsViewModel.PillText) or nameof(SettingsViewModel.PillTooltip):
                return;
        }
        // A change of state raises dozens of these at once; one redraw covers them all.
        if (refreshQueued) return;
        refreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            refreshQueued = false;
            if (open) Refresh();
        });
    }

    private void Refresh()
    {
        var latest = model.LatestRelease;
        var downloading = model.IsDownloading;
        var delivery = model.SelectedDelivery;
        if (downloading || delivery != UpdateDeliveryKind.Installer) busyAsked = false;

        UpdateTitle.Text = downloading ? L.Get("settings.downloading_update") : L.Get("settings.update_available");
        CurrentVersion.Text = model.CurrentVersionText;
        LatestVersion.Text = model.LatestVersionText;
        ReleasedOn.Text = latest is { PublishedAt: var published } && published != default ? "· " + published.ToLocalTime().ToString("d MMM yyyy") : "";

        InstallerCard.IsEnabled = model.InstallerAvailable && !downloading;
        PortableCard.IsEnabled = model.PortableAvailable && !downloading;
        InstallerFile.Text = model.InstallerAvailable ? model.InstallerDetailText : L.Get("settings.not_published_with_this_release");
        PortableFile.Text = model.PortableAvailable ? model.PortableDetailText : L.Get("settings.not_published_with_this_release");
        ApplySelection();

        BusyBanner.Visibility = busyAsked ? Visibility.Visible : Visibility.Collapsed;
        var failed = model.ErrorVisibility == Visibility.Visible;
        ErrorBanner.Visibility = failed && !downloading ? Visibility.Visible : Visibility.Collapsed;
        if (failed) ErrorText.Text = model.StatusDetail;
        var zip = model.LastDownloadedZipPath;
        ZipBanner.Visibility = !string.IsNullOrEmpty(zip) && !downloading ? Visibility.Visible : Visibility.Collapsed;
        ZipPath.Text = zip ?? "";

        DownloadStrip.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        DownloadLabel.Text = model.DownloadLabel;
        if (downloading) StartShimmer(); else StopShimmer();

        var primary = model.PrimaryActionText;
        var canStart = model.CanStartSelectedDownload && !busyAsked;
        LaterButton.Visibility = PrimaryButton.Visibility = downloading ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        PrimaryText.Text = primary;
        PrimaryButton.IsEnabled = canStart;
        AutomationProperties.SetName(PrimaryButton, primary);

        // The notes stage.
        NotesTitle.Text = latest is null || string.IsNullOrWhiteSpace(latest.Title) || latest.Title == latest.TagName ? L.Get("settings.release_notes") : latest.Title;
        NotesVersion.Text = model.LatestVersionText;
        NotesLatestBadge.Visibility = latest is not null ? Visibility.Visible : Visibility.Collapsed;
        NotesDate.Text = latest is { PublishedAt: var when } && when != default ? when.ToLocalTime().ToString("d MMM yyyy") : "";
        NotesGitHub.Visibility = latest is { HtmlUrl.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        var notes = model.LatestNotesMarkdown;
        if (notes != shownNotes) { shownNotes = notes; NotesView.Markdown = notes; }
        DeliverySummary.Text = L.Get("settings.update_options") + (delivery == UpdateDeliveryKind.Installer ? L.Get("settings.installer") : L.Get("settings.portable_zip"));
        NotesProgress.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        NotesPrimaryButton.Visibility = downloading ? Visibility.Collapsed : Visibility.Visible;
        NotesCancelButton.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        NotesPrimaryText.Text = primary;
        NotesPrimaryButton.IsEnabled = canStart;
        AutomationProperties.SetName(NotesPrimaryButton, primary);
    }

    // The chosen card fills with the accent and shows a filled ring; the other keeps the resting look the style carries. These are local values, so a theme change redraws them.
    private void ApplySelection()
    {
        var theme = ThemeEngine.Effective;
        Select(InstallerCard, InstallerRing, InstallerDot, model.SelectedDelivery == UpdateDeliveryKind.Installer, theme);
        Select(PortableCard, PortableRing, PortableDot, model.SelectedDelivery == UpdateDeliveryKind.PortableZip, theme);
    }

    private static void Select(Button card, Microsoft.UI.Xaml.Shapes.Ellipse ring, Microsoft.UI.Xaml.Shapes.Ellipse dot, bool selected, AppTheme theme)
    {
        if (selected)
        {
            card.Background = BrushCache.Of(theme.AccentSoft);
            card.BorderBrush = BrushCache.Of(theme.Accent);
            ring.Stroke = BrushCache.Of(theme.Accent);
            dot.Fill = BrushCache.Of(theme.Accent);
            dot.Visibility = Visibility.Visible;
        }
        else
        {
            card.ClearValue(Control.BackgroundProperty);
            card.ClearValue(Control.BorderBrushProperty);
            ring.Stroke = BrushCache.Of(theme.BorderStrong);
            dot.Visibility = Visibility.Collapsed;
        }
        AutomationProperties.SetName(card, (card.Name == "InstallerCard" ? L.Get("settings.installer") : L.Get("settings.portable_zip")) + (selected ? L.Get("settings.selected") : ""));
    }

    // ---- the download bars ----

    private void DownloadTrackSizeChanged(object sender, SizeChangedEventArgs e) => UpdateDownloadBar();

    private void UpdateDownloadBar()
    {
        var indeterminate = model.DownloadIndeterminate;
        DownloadFill.Width = DownloadTrack.ActualWidth * (indeterminate ? 1 : model.DownloadFraction);
        DownloadFill.Opacity = indeterminate ? 0.5 : 1;
        NotesBar.IsIndeterminate = indeterminate;
        if (!indeterminate) NotesBar.Value = model.DownloadFraction;
    }

    // A highlight slides across the fill, then rests a moment before the next pass; it only runs while a download does.
    private void StartShimmer()
    {
        if (shimmer is not null) return;
        var sweep = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true, RepeatBehavior = RepeatBehavior.Forever };
        sweep.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = -0.6 });
        sweep.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(1300), Value = 0.6, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        sweep.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(2000), Value = 0.6 });
        Storyboard.SetTarget(sweep, ShimmerShift);
        Storyboard.SetTargetProperty(sweep, "X");
        shimmer = new Storyboard();
        shimmer.Children.Add(sweep);
        shimmer.Begin();
    }

    private void StopShimmer()
    {
        shimmer?.Stop();
        shimmer = null;
    }

    // ---- moving between the stages ----

    private void TransitionTo(Stage target)
    {
        if (target == stage) return;
        var from = stage;
        stage = target;
        var gen = ++transitionGen;
        var outgoing = from == Stage.Update ? UpdateStage : ReleaseNotesStage;
        var incoming = target == Stage.Update ? UpdateStage : ReleaseNotesStage;
        var outgoingVisual = from == Stage.Update ? updateVisual : notesVisual;
        var incomingVisual = target == Stage.Update ? updateVisual : notesVisual;
        var size = SizeFor(target);
        CancelWidthMove();
        ResetVisual(outgoingVisual);
        ResetVisual(incomingVisual);
        outgoing.IsHitTestVisible = false;

        if (!SystemUi.AnimationsEnabled || !open)
        {
            DialogRoot.Width = size.Width;
            fitHeight = size.MaxHeight;
            DialogChrome.Fit(this, size.Width, size.MaxHeight);
            outgoing.Visibility = Visibility.Collapsed;
            incoming.Visibility = Visibility.Visible;
            incoming.IsHitTestVisible = true;
            return;
        }

        // The surface may only get smaller once the move is over: until then it keeps room for the wider of the two stages, so its edge never clips the content.
        var startWidth = DialogRoot.ActualWidth > 0 ? DialogRoot.ActualWidth : DialogRoot.Width;
        DialogChrome.Fit(this, Math.Max(startWidth, size.Width), Math.Max(fitHeight, size.MaxHeight));

        var direction = target == Stage.Notes ? 1 : -1;
        var compositor = outgoingVisual.Compositor;
        var settle = Motion.Decelerate(compositor);
        var leave = compositor.CreateCubicBezierEasingFunction(new Vector2(0.25f, 0.1f), new Vector2(0.25f, 1f));

        // Incoming: in place at once (and able to take clicks), invisible and a little to the side, then it fades and glides home just after the other starts to leave.
        incomingVisual.Opacity = 0;
        incomingVisual.Properties.InsertVector3("Translation", new Vector3(28 * direction, 0, 0));
        incoming.Visibility = Visibility.Visible;
        incoming.IsHitTestVisible = true;

        // Outgoing: fades quickly and slides away the other way; it is collapsed when the batch is done, unless another move has started since.
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var fadeOut = compositor.CreateScalarKeyFrameAnimation();
        fadeOut.InsertKeyFrame(1f, 0f, leave);
        fadeOut.Duration = TimeSpan.FromMilliseconds(130);
        var slideOut = compositor.CreateVector3KeyFrameAnimation();
        slideOut.InsertKeyFrame(1f, new Vector3(-28 * direction, 0, 0), leave);
        slideOut.Duration = TimeSpan.FromMilliseconds(160);
        outgoingVisual.StartAnimation("Opacity", fadeOut);
        outgoingVisual.Properties.StartAnimation("Translation", slideOut);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (gen != transitionGen) return;
            outgoing.Visibility = Visibility.Collapsed;
            ResetVisual(outgoingVisual);
        });

        var delay = TimeSpan.FromMilliseconds(45);
        var fadeIn = compositor.CreateScalarKeyFrameAnimation();
        fadeIn.InsertKeyFrame(1f, 1f, settle);
        fadeIn.Duration = TimeSpan.FromMilliseconds(190);
        fadeIn.DelayTime = delay;
        var slideIn = compositor.CreateVector3KeyFrameAnimation();
        slideIn.InsertKeyFrame(1f, Vector3.Zero, settle);
        slideIn.Duration = TimeSpan.FromMilliseconds(240);
        slideIn.DelayTime = delay;
        incomingVisual.StartAnimation("Opacity", fadeIn);
        incomingVisual.Properties.StartAnimation("Translation", slideIn);

        // The surface widens or narrows alongside. Width is a layout property, hence the dependent animation.
        var widen = new DoubleAnimation
        {
            From = startWidth,
            To = size.Width,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(widen, DialogRoot);
        Storyboard.SetTargetProperty(widen, "Width");
        var board = new Storyboard();
        board.Children.Add(widen);
        board.Completed += (_, _) =>
        {
            if (gen != transitionGen || !ReferenceEquals(widthMove, board)) return;
            CancelWidthMove();
            DialogRoot.Width = size.Width;
            fitHeight = size.MaxHeight;
            DialogChrome.Fit(this, size.Width, size.MaxHeight);
        };
        DialogRoot.Width = startWidth;
        widthMove = board;
        board.Begin();
    }

    private void CancelWidthMove()
    {
        widthMove?.Stop();
        widthMove = null;
    }

    private static void ResetVisual(Visual visual)
    {
        visual.StopAnimation("Opacity");
        visual.Properties.StopAnimation("Translation");
        visual.Opacity = 1;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private void ShowNotesClick(object sender, RoutedEventArgs e) => TransitionTo(Stage.Notes);
    private void BackClick(object sender, RoutedEventArgs e) => TransitionTo(Stage.Update);

    // ---- keys and closing ----

    private void CloseClick(object sender, RoutedEventArgs e) => Hide();

    // Escape steps back from the notes first, and closes from the options.
    private void EscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (stage == Stage.Notes) TransitionTo(Stage.Update); else Hide();
    }

    private void BackInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (stage != Stage.Notes) return;
        args.Handled = true;
        TransitionTo(Stage.Update);
    }

    // ---- choosing and starting ----

    private void InstallerCardClick(object sender, RoutedEventArgs e) => model.SelectDelivery(UpdateDeliveryKind.Installer);
    private void PortableCardClick(object sender, RoutedEventArgs e) => model.SelectDelivery(UpdateDeliveryKind.PortableZip);

    private async void PrimaryClick(object sender, RoutedEventArgs e)
    {
        if (!model.CanStartSelectedDownload) return;
        // From the notes the download starts back on the options, where its progress (or the question about running work) is.
        if (stage == Stage.Notes) TransitionTo(Stage.Update);
        await StartAsync(confirmed: false);
    }

    private async void BusyConfirmClick(object sender, RoutedEventArgs e)
    {
        busyAsked = false;
        Refresh();
        await StartAsync(confirmed: true);
    }

    private void BusyCancelClick(object sender, RoutedEventArgs e)
    {
        busyAsked = false;
        Refresh();
    }

    private async Task StartAsync(bool confirmed)
    {
        if (!model.CanStartSelectedDownload) return;
        var zip = model.SelectedDelivery == UpdateDeliveryKind.PortableZip;
        if (!zip && !confirmed && model.QueueBusy)
        {
            busyAsked = true;
            Refresh();
            BusyCancel.Focus(FocusState.Programmatic);
            return;
        }
        var path = await model.DownloadSelectedAsync();
        if (zip)
        {
            // The folder opens so the ZIP can be extracted; the banner stays for opening it again.
            if (!string.IsNullOrWhiteSpace(path)) await OpenFolderAsync(path);
        }
        else if (open && model.InstallerLaunched) Hide();
    }

    private void CancelDownloadClick(object sender, RoutedEventArgs e) => model.CancelDownload();

    private async void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (model.LastDownloadedZipPath is { Length: > 0 } path) await OpenFolderAsync(path);
    }

    private async Task OpenFolderAsync(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(folder)) return;
        try
        {
            if (!await Launcher.LaunchFolderPathAsync(folder)) throw new IOException(L.Get("settings.file_explorer_could_not_open_the_download"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
            model.Report(L.Get("settings.the_download_folder_could_not_be_opened"), ex.Message, "The download folder could not be opened");
        }
    }

    private async void OpenOnGitHubClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Uri.TryCreate(model.ReleasePageUrl, UriKind.Absolute, out var uri)) throw new UriFormatException(model.ReleasePageUrl);
            if (!await Launcher.LaunchUriAsync(uri)) throw new IOException(L.Get("settings.the_browser_could_not_open_this_link"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or UriFormatException or ArgumentException)
        {
            model.Report(L.Get("settings.the_link_could_not_be_opened"), ex.Message, "The link could not be opened");
        }
    }
}
