using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The round settings orb at the bottom left of the shell, and the Settings, Appearance, Logs, Queue and Updates chips that fly out of it into one straight column.
/// It floats over the page and the sidebar, so opening it never moves anything. Hovering the orb previews the chips; clicking it (or Enter/Space) holds them open until
/// something else is clicked, Escape is pressed or a chip is used. The rules for that live in <see cref="RadialMenuState"/>; the motion runs on the compositor and is skipped
/// (the chips just appear and go) when Windows has animations off.
/// </summary>
public sealed partial class UtilityOrbMenu : UserControl
{
    private const float Elevation = 32f;
    private static readonly TimeSpan OpenTime = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan CloseTime = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan SpinOutTime = TimeSpan.FromMilliseconds(180);
    private const int OpenStaggerMs = 28;
    private const int CloseStaggerMs = 18;

    private sealed record Chip(RadialItem Item, Grid Host, Button Button, Border Caster, Visual Visual, ChipSlot Slot);

    private readonly RadialMenuState state = new();
    private readonly Chip[] chips;
    private readonly Visual iconVisual, backdropVisual;
    private readonly HashSet<object> hoveredSurfaces = [];
    private DispatcherQueueTimer? hoverTimer, graceTimer;
    private OperationQueueViewModel? queue;
    private SettingsViewModel? updates;
    private RadialItem? activeItem;
    private Brush? selectedBrush, primaryBrush, accentBrush;
    // The menu is drawn open (it may still be on its way in or out), and the chips are on screen at all, including while they fade out.
    private bool rendered, chipsShown;
    // Bumped by every open and close, so a close that finished after the menu was opened again does not collapse the chips.
    private int generation;

    /// <summary>Raised as the menu opens, so the main sidebar can close at once and the two never overlap.</summary>
    internal event EventHandler? MenuOpening;
    /// <summary>A chip that leaves the menu (Settings, Logs, Queue, or Updates when there is an update to view) was used; the menu has already closed.</summary>
    internal event EventHandler<RadialItem>? ItemInvoked;

    public UtilityOrbMenu()
    {
        InitializeComponent();
        var slots = RadialMenuLayout.Slots(5);
        chips =
        [
            MakeChip(RadialItem.Settings, SettingsHost, SettingsButton, SettingsCaster, slots[0]),
            MakeChip(RadialItem.Appearance, AppearanceHost, AppearanceButton, AppearanceCaster, slots[1]),
            MakeChip(RadialItem.Logs, LogsHost, LogsButton, LogsCaster, slots[2]),
            MakeChip(RadialItem.Queue, QueueHost, QueueButton, QueueCaster, slots[3]),
            MakeChip(RadialItem.Updates, UpdatesHost, UpdatesButton, UpdatesCaster, slots[4])
        ];
        ElementCompositionPreview.SetIsTranslationEnabled(OrbHost, true);
        iconVisual = ElementCompositionPreview.GetElementVisual(OrbIcon);
        backdropVisual = ElementCompositionPreview.GetElementVisual(Backdrop);
        backdropVisual.Opacity = 0;
        AppearanceMenu.Opened += (_, _) => Apply(state.FlyoutOpened());
        AppearanceMenu.Closed += (_, _) => Apply(state.FlyoutClosed());
        Loaded += (_, _) => { ApplyShadows(); UpdateBackdropShade(); };
        Unloaded += (_, _) => { hoverTimer?.Stop(); graceTimer?.Stop(); hoveredSurfaces.Clear(); };
    }

    private static Chip MakeChip(RadialItem item, Grid host, Button button, Border caster, ChipSlot slot)
    {
        host.Margin = new Thickness(slot.Left, 0, 0, slot.Bottom);
        ElementCompositionPreview.SetIsTranslationEnabled(host, true);
        var visual = ElementCompositionPreview.GetElementVisual(host);
        // Scale grows from the chip's left cap, which is the part that sits on the orb's centre while the chip is folded in.
        visual.CenterPoint = new Vector3((float)(RadialMenuLayout.ChipHeight / 2), (float)(RadialMenuLayout.ChipHeight / 2), 0);
        visual.Opacity = 0;
        return new(item, host, button, caster, visual, slot);
    }

    private void ApplyShadows()
    {
        foreach (var caster in chips.Select(x => x.Caster).Prepend(OrbCaster))
        {
            if (caster.Shadow is not null) continue;
            var shadow = new ThemeShadow();
            try { shadow.Receivers.Add(ShadowPlane); }
            catch (ArgumentException) { return; }
            caster.Shadow = shadow;
            caster.Translation = new Vector3(0, 0, Elevation);
        }
    }

    // ---- what the shell tells the orb ----

    /// <summary>The page now showing, when it is one of the orb's own (Settings, Logs, Queue); null for any other page. The orb lights up while it is.</summary>
    internal void SetActivePage(RadialItem? item)
    {
        if (activeItem == item) return;
        activeItem = item;
        Restyle();
    }

    /// <summary>The theme's brushes for the page that is open: the soft fill, the primary text and the accent. Only high contrast uses them: otherwise the orb draws its open look from the theme itself (see <see cref="Mark"/>).</summary>
    internal void UpdateThemeChrome(Brush selected, Brush primary, Brush accent)
    {
        selectedBrush = selected; primaryBrush = primary; accentBrush = accent;
        UpdateBackdropShade();
        RefreshUpdates();
        Restyle();
    }

    private void UpdateBackdropShade()
    {
        var canvas = ThemeEngine.Effective.Canvas;
        var shade = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            Center = new Windows.Foundation.Point(0, 1),
            GradientOrigin = new Windows.Foundation.Point(0, 1),
            RadiusX = 1.0,
            RadiusY = 1.0
        };
        shade.GradientStops.Add(new GradientStop { Color = ThemeEngine.ToColor(canvas.WithAlpha(0xEB)), Offset = 0.0 });
        shade.GradientStops.Add(new GradientStop { Color = ThemeEngine.ToColor(canvas.WithAlpha(0xCC)), Offset = 0.48 });
        shade.GradientStops.Add(new GradientStop { Color = ThemeEngine.ToColor(canvas.WithAlpha(0x80)), Offset = 0.68 });
        shade.GradientStops.Add(new GradientStop { Color = ThemeEngine.ToColor(canvas.WithAlpha(0x26)), Offset = 0.86 });
        shade.GradientStops.Add(new GradientStop { Color = ThemeEngine.ToColor(canvas.WithAlpha(0x00)), Offset = 1.0 });
        Backdrop.Background = shade;
    }
    internal void BindThemes(object themes) => ThemePicker.DataContext = themes;

    internal void BindQueue(OperationQueueViewModel model)
    {
        queue = model;
        model.PropertyChanged += QueueChanged;
        RefreshQueue();
    }

    /// <summary>Shows the update state in the Updates pill and the orb's dot, and checks for updates when the pill is used while nothing is known yet.</summary>
    internal void BindUpdates(SettingsViewModel model)
    {
        updates = model;
        model.PropertyChanged += UpdatesChanged;
        RefreshUpdates();
    }

    internal void SetAppearanceSaveError(string? message) => ToolTipService.SetToolTip(AppearanceButton, message);

    /// <summary>The pointer entered the main sidebar: the radial menu goes (unless the theme menu is showing from it).</summary>
    internal void CloseForSidebar()
    {
        if (state.IsOpen) Apply(state.SidebarEntered());
    }

    private void QueueChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(OperationQueueViewModel.HasWork) or nameof(OperationQueueViewModel.Label))) return;
        if (DispatcherQueue.HasThreadAccess) RefreshQueue(); else DispatcherQueue.TryEnqueue(RefreshQueue);
    }

    private void RefreshQueue()
    {
        if (queue is null) return;
        QueueText.Text = queue.Label;
        QueueDot.Visibility = queue.HasWork ? Visibility.Visible : Visibility.Collapsed;
        RefreshOrbDot();
    }

    private void RefreshOrbDot() =>
        OrbDot.Visibility = queue?.HasWork == true || updates?.HasUpdateIndicator == true ? Visibility.Visible : Visibility.Collapsed;

    private static readonly string[] UpdateProperties =
    [
        nameof(SettingsViewModel.PillState), nameof(SettingsViewModel.PillText), nameof(SettingsViewModel.PillTooltip), nameof(SettingsViewModel.HasUpdateIndicator)
    ];

    private void UpdatesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "") && !UpdateProperties.Contains(e.PropertyName)) return;
        if (DispatcherQueue.HasThreadAccess) { RefreshUpdates(); Restyle(); } else DispatcherQueue.TryEnqueue(() => { RefreshUpdates(); Restyle(); });
    }

    private bool UpdateAccented => updates?.PillState is UpdatePillState.UpdateAvailable or UpdatePillState.Downloading;

    /// <summary>Draws the Updates pill for the state the view model is in: glyph or spinner, text, tooltip and the little dot. Its accent look is applied by <see cref="Restyle"/>.</summary>
    private void RefreshUpdates()
    {
        RefreshOrbDot();
        if (updates is null) return;
        var theme = ThemeEngine.Effective;
        var state = updates.PillState;
        var busy = state is UpdatePillState.Checking or UpdatePillState.Downloading;
        UpdatesText.Text = updates.PillText;
        UpdatesText.FontWeight = state is UpdatePillState.UpdateAvailable or UpdatePillState.Downloading ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        UpdatesRing.IsActive = busy;
        UpdatesRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdatesIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        UpdatesDot.Visibility = state == UpdatePillState.UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
        switch (state)
        {
            case UpdatePillState.UpdateAvailable:
                UpdatesIcon.Glyph = "";
                UpdatesIcon.Foreground = BrushCache.Of(theme.AccentText);
                break;
            case UpdatePillState.UpToDate:
                UpdatesIcon.Glyph = "";
                UpdatesIcon.Foreground = BrushCache.Of(theme.GoodIcon);
                break;
            case UpdatePillState.Failed:
                UpdatesIcon.Glyph = "";
                UpdatesIcon.Foreground = BrushCache.Of(theme.WarnIcon);
                break;
            default:
                UpdatesIcon.Glyph = "";
                UpdatesIcon.ClearValue(IconElement.ForegroundProperty);
                break;
        }
        ToolTipService.SetToolTip(UpdatesButton, updates.PillTooltip);
        AutomationProperties.SetName(UpdatesButton, updates.PillText);
    }

    // ---- look ----

    // The open look (the page's soft accent pill with an accent border) is a local value; clearing it returns to the resting brushes the style carries.
    // The Updates pill takes the same look while an update is waiting or downloading, so a restyle for a new theme or page never wipes it.
    private void Restyle()
    {
        Mark(OrbButton, state.IsOpen || activeItem is not null);
        foreach (var chip in chips) Mark(chip.Button, chip.Item == activeItem);
    }

    // Two looks, both drawn from the theme so no page colour is needed:
    //  - the open page: the pill lifts a step toward the text colour, with a firmer hairline, primary text and an accent icon. No tint, so it never turns muddy against the other pills.
    //  - an update waiting or downloading: the pill keeps its resting fill; only its edge takes a measured accent, and its icon and dot carry the rest.
    // High contrast keeps the person's own colours (the shell's brushes).
    private void Mark(Button button, bool page)
    {
        var update = ReferenceEquals(button, UpdatesButton) && UpdateAccented;
        var icon = ChipIcon(button);
        if (SystemUi.HighContrast)
        {
            if (page && selectedBrush is not null && primaryBrush is not null && accentBrush is not null)
            {
                button.Background = selectedBrush;
                button.BorderBrush = accentBrush;
                button.Foreground = primaryBrush;
            }
            else ClearLook(button, icon);
            return;
        }
        var theme = ThemeEngine.Effective;
        if (page)
        {
            button.Background = BrushCache.Of(theme.Elevated.Mix(theme.TextPrimary, 0.10));
            button.BorderBrush = BrushCache.Of(theme.Elevated.Mix(theme.TextPrimary, 0.30));
            button.Foreground = BrushCache.Of(theme.TextPrimary);
            if (icon is not null) icon.Foreground = BrushCache.Of(theme.AccentText);
        }
        else if (update)
        {
            button.ClearValue(Control.BackgroundProperty);
            button.BorderBrush = BrushCache.Of(theme.Elevated.Mix(theme.Accent, 0.50));
            button.Foreground = BrushCache.Of(theme.TextPrimary);
        }
        else ClearLook(button, icon);
    }

    private static void ClearLook(Button button, FontIcon? icon)
    {
        button.ClearValue(Control.BackgroundProperty);
        button.ClearValue(Control.BorderBrushProperty);
        button.ClearValue(Control.ForegroundProperty);
        icon?.ClearValue(IconElement.ForegroundProperty);
    }

    /// <summary>The chip's own icon (a FontIcon directly in its content), or null for the round orb and for the Updates chip, whose icon is set by its state.</summary>
    private static FontIcon? ChipIcon(Button button) =>
        button.Content is Grid grid ? grid.Children.OfType<FontIcon>().FirstOrDefault() : null;

    private void OrbIconResized(object sender, SizeChangedEventArgs e) =>
        iconVisual.CenterPoint = new Vector3((float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);

    // ---- the state machine's host ----

    private static long Now => Environment.TickCount64;

    private void Apply(RadialStep step)
    {
        switch (step.Timer)
        {
            case RadialTimer.Cancel:
                hoverTimer?.Stop(); graceTimer?.Stop();
                break;
            case RadialTimer.HoverIntent:
                graceTimer?.Stop();
                StartTimer(ref hoverTimer, RadialMenuState.HoverIntentMs, () => Apply(state.HoverIntentElapsed(Now)));
                break;
            case RadialTimer.CloseGrace:
                hoverTimer?.Stop();
                StartTimer(ref graceTimer, RadialMenuState.CloseGraceMs, () => Apply(state.CloseGraceElapsed()));
                break;
        }
        if (step.Changed) Render();
    }

    private void StartTimer(ref DispatcherQueueTimer? slot, int milliseconds, Action elapsed)
    {
        if (slot is null)
        {
            if (DispatcherQueue?.CreateTimer() is not { } created) return;
            created.IsRepeating = false;
            created.Tick += (_, _) => { created.Stop(); elapsed(); };
            slot = created;
        }
        slot.Interval = TimeSpan.FromMilliseconds(milliseconds);
        slot.Start();
    }

    private void Render()
    {
        var open = state.IsOpen;
        Scrim.Visibility = state.ScrimVisible ? Visibility.Visible : Visibility.Collapsed;
        Bridge.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        // Once the menu is held open the scrim handles every click outside the pills, so the bridge no longer takes the pointer.
        Bridge.IsHitTestVisible = state.Mode == RadialMenuMode.HoverOpen;
        if (!Bridge.IsHitTestVisible) hoveredSurfaces.Remove(Bridge);
        if (open != rendered)
        {
            rendered = open;
            if (open) { MenuOpening?.Invoke(this, EventArgs.Empty); ShowChips(); }
            else HideChips();
        }
        Restyle();
    }

    // ---- motion ----

    private void ShowChips()
    {
        generation++;
        var fresh = !chipsShown;
        chipsShown = true;
        var animate = SystemUi.AnimationsEnabled;
        Backdrop.Visibility = Visibility.Visible;
        foreach (var chip in chips)
        {
            chip.Host.Visibility = Visibility.Visible;
            chip.Host.IsHitTestVisible = true;
        }
        if (!animate)
        {
            backdropVisual.Opacity = 1;
            foreach (var chip in chips) Settle(chip);
            iconVisual.RotationAngleInDegrees = 90;
            return;
        }
        var compositor = iconVisual.Compositor;
        var smooth = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f));
        if (fresh) backdropVisual.Opacity = 0;
        var backdropFade = compositor.CreateScalarKeyFrameAnimation();
        backdropFade.InsertKeyFrame(1f, 1f, smooth); backdropFade.Duration = OpenTime;
        backdropVisual.StartAnimation("Opacity", backdropFade);
        // A touch of overshoot on the flight, so the chips settle into place instead of stopping dead.
        var spring = compositor.CreateCubicBezierEasingFunction(new(0.20f, 1.06f), new(0.32f, 1f));
        for (var i = 0; i < chips.Length; i++)
        {
            var chip = chips[i];
            var delay = TimeSpan.FromMilliseconds(i * OpenStaggerMs);
            if (fresh)
            {
                chip.Visual.Opacity = 0;
                chip.Visual.Scale = new Vector3(0.72f, 0.72f, 1f);
                chip.Visual.Properties.InsertVector3("Translation", Origin(chip));
            }
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f, smooth); fade.Duration = OpenTime; fade.DelayTime = delay;
            var grow = compositor.CreateVector3KeyFrameAnimation();
            grow.InsertKeyFrame(1f, Vector3.One, smooth); grow.Duration = OpenTime; grow.DelayTime = delay;
            var fly = compositor.CreateVector3KeyFrameAnimation();
            fly.InsertKeyFrame(1f, Vector3.Zero, spring); fly.Duration = OpenTime; fly.DelayTime = delay;
            chip.Visual.StartAnimation("Opacity", fade);
            chip.Visual.StartAnimation("Scale", grow);
            chip.Visual.Properties.StartAnimation("Translation", fly);
        }
        var spin = compositor.CreateScalarKeyFrameAnimation();
        spin.InsertKeyFrame(1f, 90f, smooth); spin.Duration = OpenTime;
        iconVisual.StartAnimation("RotationAngleInDegrees", spin);
    }

    private void HideChips()
    {
        var mine = ++generation;
        ClearOpenSurfaces();
        if (!chipsShown) { iconVisual.RotationAngleInDegrees = 0; return; }
        foreach (var chip in chips) chip.Host.IsHitTestVisible = false;
        if (!SystemUi.AnimationsEnabled)
        {
            iconVisual.RotationAngleInDegrees = 0;
            CollapseChips();
            return;
        }
        var compositor = iconVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.4f, 0f), new(1f, 1f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        // The top chip leaves first, so they fold back into the orb one after another.
        for (var i = 0; i < chips.Length; i++)
        {
            var chip = chips[i];
            var delay = TimeSpan.FromMilliseconds((chips.Length - 1 - i) * CloseStaggerMs);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 0f, ease); fade.Duration = CloseTime; fade.DelayTime = delay;
            var shrink = compositor.CreateVector3KeyFrameAnimation();
            shrink.InsertKeyFrame(1f, new Vector3(0.78f, 0.78f, 1f), ease); shrink.Duration = CloseTime; shrink.DelayTime = delay;
            var retract = compositor.CreateVector3KeyFrameAnimation();
            retract.InsertKeyFrame(1f, Origin(chip), ease); retract.Duration = CloseTime; retract.DelayTime = delay;
            chip.Visual.StartAnimation("Opacity", fade);
            chip.Visual.StartAnimation("Scale", shrink);
            chip.Visual.Properties.StartAnimation("Translation", retract);
        }
        var backdropOut = compositor.CreateScalarKeyFrameAnimation();
        backdropOut.InsertKeyFrame(1f, 0f, ease); backdropOut.Duration = CloseTime;
        backdropVisual.StartAnimation("Opacity", backdropOut);
        var spin = compositor.CreateScalarKeyFrameAnimation();
        spin.InsertKeyFrame(1f, 0f, compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.3f, 1f))); spin.Duration = SpinOutTime;
        iconVisual.StartAnimation("RotationAngleInDegrees", spin);
        batch.End();
        // Opening again while the chips were folding in must not take them off the page.
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mine == generation && !state.IsOpen) CollapseChips(); });
    }
    private static Vector3 Origin(Chip chip) => new((float)chip.Slot.OriginX, (float)chip.Slot.OriginY, 0);

    private static void Settle(Chip chip)
    {
        chip.Visual.Opacity = 1;
        chip.Visual.Scale = Vector3.One;
        chip.Visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private void CollapseChips()
    {
        chipsShown = false;
        ClearOpenSurfaces();
        backdropVisual.Opacity = 0;
        Backdrop.Visibility = Visibility.Collapsed;
        foreach (var chip in chips) chip.Host.Visibility = Visibility.Collapsed;
    }

    // Sibling surfaces (Bridge, OrbHost and the chip hosts) overlap, so WinUI can fire PointerEntered on the next one before PointerExited on the previous one.
    // Tracking the set of hovered surfaces ensures moving from the orb across the bridge onto a chip never drops PointerInside to false.
    private void ClearOpenSurfaces()
    {
        hoveredSurfaces.Remove(Bridge);
        foreach (var chip in chips) hoveredSurfaces.Remove(chip.Host);
    }

    // ---- input ----

    private void OrbEntered(object sender, PointerRoutedEventArgs e)
    {
        hoveredSurfaces.Add(sender);
        Apply(state.OrbEntered());
    }

    private void SurfaceEntered(object sender, PointerRoutedEventArgs e)
    {
        hoveredSurfaces.Add(sender);
        Apply(state.SurfaceEntered());
    }

    private void SurfaceExited(object sender, PointerRoutedEventArgs e)
    {
        hoveredSurfaces.Remove(sender);
        if (hoveredSurfaces.Count == 0) Apply(state.PointerExited());
    }
    private void OrbClicked(object sender, RoutedEventArgs e) => Apply(state.OrbClicked(Now));
    private void ScrimPressed(object sender, PointerRoutedEventArgs e) { Apply(state.Close()); e.Handled = true; }

    private void ChipClicked(object sender, RoutedEventArgs e)
    {
        var chip = chips.FirstOrDefault(x => ReferenceEquals(x.Button, sender));
        if (chip is null) return;
        if (chip.Item == RadialItem.Updates) { UpdatesInvoked(); return; }
        Apply(state.Close());
        ItemInvoked?.Invoke(this, chip.Item);
    }

    /// <summary>
    /// With an update waiting or downloading the pill opens the update pop-up. Otherwise it checks in place: the menu is held open so the pill can be watched going from
    /// "Checking…" to its result, and a click while it is checking does nothing.
    /// </summary>
    private void UpdatesInvoked()
    {
        switch (updates?.PillState)
        {
            case UpdatePillState.UpdateAvailable or UpdatePillState.Downloading:
                Apply(state.Close());
                ItemInvoked?.Invoke(this, RadialItem.Updates);
                break;
            case UpdatePillState.Checking:
                break;
            case null:
                break;
            default:
                Apply(state.PinOpen());
                _ = updates.CheckAsync();
                break;
        }
    }

    private void LayerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || !state.IsOpen || state.FlyoutOpen) return;
        Apply(state.Close());
        OrbButton.Focus(FocusState.Keyboard);
        e.Handled = true;
    }

    // Tabbing out of a menu that a click holds open closes it; a hover preview is left to the pointer.
    private void LayerLostFocus(object sender, RoutedEventArgs e)
    {
        if (state.Mode != RadialMenuMode.PinnedOpen || state.FlyoutOpen) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (state.Mode != RadialMenuMode.PinnedOpen || state.FlyoutOpen || XamlRoot is null) return;
            if (FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused && Contains(focused)) return;
            Apply(state.Close());
        });
    }

    private bool Contains(DependencyObject element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, this)) return true;
        return false;
    }
}
