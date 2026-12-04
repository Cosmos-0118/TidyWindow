using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace TidyWindow.Next.Desktop;

public sealed partial class HealthView : UserControl
{
    /// <summary>Below this width the cards stack in one column and the four headline numbers go two by two.</summary>
    private const double WideFrom = 760;

    private static readonly Vector3 FromLeft = new(-16, 0, 0), FromRight = new(24, 0, 0);

    private HealthViewModel? watched;
    private bool? wide;
    private bool spinning;

    public HealthView()
    {
        InitializeComponent();

        // Going into a part's details slides in from the right; coming back slides the overview in from the left.
        Slide(ListHeader, FromLeft); Slide(ListScroll, FromLeft);
        Slide(DetailsHeader, FromRight); Slide(SectionScroll, FromRight); Slide(BatteryScroll, FromRight);
        // When the first read lands, the header and the cards rise in one after another, in reading order.
        HeroCard.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => { if (HeroCard.Visibility == Visibility.Visible) HealthMotion.Stagger(RevealOrder()); });

        DataContextChanged += (_, _) => Watch(DataContext as HealthViewModel);
        Unloaded += (_, _) => Spin(false);
    }

    private HealthViewModel? Model => DataContext as HealthViewModel;

    private IEnumerable<UIElement> RevealOrder() => [HeroCard, ProcessorCard, MemoryCard, GraphicsCard, StorageCard, BatteryCard, NetworkCard, SystemCard];

    private static void Slide(UIElement element, Vector3 from) =>
        element.RegisterPropertyChangedCallback(VisibilityProperty, (changed, _) =>
        {
            var target = (UIElement)changed;
            if (target.Visibility != Visibility.Visible) return;
            // Details always open at the top, whichever part was open before.
            if (target is ScrollViewer scroll) scroll.ChangeView(null, 0, null, true);
            HealthMotion.Enter(target, from, default, 220);
        });

    // ---- Busy: the refresh icons turn while anything is being read ----

    private void Watch(HealthViewModel? model)
    {
        if (ReferenceEquals(model, watched)) return;
        if (watched is not null) watched.PropertyChanged -= ModelChanged;
        watched = model;
        if (model is not null) model.PropertyChanged += ModelChanged;
        Spin(model is { CanRefresh: false });
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HealthViewModel.CanRefresh)) Spin(watched is { CanRefresh: false });
    }

    private void Spin(bool on)
    {
        if (on == spinning) return;
        spinning = on;
        foreach (var glyph in new FrameworkElement[] { RefreshGlyph, SectionRefreshGlyph, BatteryRefreshGlyph })
        {
            if (on) HealthMotion.Spin(glyph); else HealthMotion.StopSpin(glyph);
        }
    }

    // ---- Layout: two columns of cards, or one when narrow ----

    private void ListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var isWide = e.NewSize.Width >= WideFrom;
        if (wide == isWide) return;
        wide = isWide;

        UIElement[] cards = [ProcessorCard, MemoryCard, GraphicsCard, StorageCard, BatteryCard, NetworkCard, SystemCard];
        Bento.RowDefinitions.Clear();
        for (var i = 0; i < (isWide ? (cards.Length + 1) / 2 : cards.Length); i++) Bento.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var i = 0; i < cards.Length; i++)
        {
            var last = i == cards.Length - 1;
            Grid.SetRow((FrameworkElement)cards[i], isWide ? i / 2 : i);
            Grid.SetColumn((FrameworkElement)cards[i], isWide ? i % 2 : 0);
            // The last card spans the row on its own, so the grid never ends with a gap.
            Grid.SetColumnSpan((FrameworkElement)cards[i], !isWide || last ? 2 : 1);
        }

        Columns(SpecStrip, [SpecProcessor, SpecMemory, SpecGraphics, SpecStorage], isWide);
        Columns(AboutStrip, [AboutA, AboutB, AboutC, AboutD], isWide);

        // The security chips sit top-right when there is room, and under the PC's name when there is not.
        Grid.SetRow(HeroChips, isWide ? 0 : 1);
        Grid.SetColumn(HeroChips, isWide ? 2 : 1);
        Grid.SetColumnSpan(HeroChips, isWide ? 1 : 2);
        // An empty second row would still add its spacing under the name.
        HeroTop.RowSpacing = isWide ? 0 : 14;
    }

    /// <summary>Four label-over-value cells in four equal columns, or two by two when narrow.</summary>
    private static void Columns(Grid strip, FrameworkElement[] cells, bool isWide)
    {
        strip.RowSpacing = isWide ? 0 : 16;
        strip.ColumnDefinitions[2].Width = strip.ColumnDefinitions[3].Width = isWide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], isWide ? i : i % 2);
            Grid.SetRow(cells[i], isWide ? 0 : i / 2);
        }
    }

    // ---- Going in and out ----

    private void CardClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        switch ((sender as FrameworkElement)?.DataContext)
        {
            case HealthSectionRow row: model.OpenSection(row.Id); break;
            case BatteryDeviceRow: model.OpenBattery(); break;
        }
    }

    private void BackClick(object sender, RoutedEventArgs e) => Model?.ShowDevices();

    // The battery card's button and the battery details' button both end up here: one check, whichever asked.
    private async void CheckClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.CheckBatteryAsync(); }

    // Reads everything again, battery included. Failures are logged by the view model, so there is nothing to catch here.
    private async void RefreshClick(object sender, RoutedEventArgs e) { if (Model is { } model) await model.RefreshAsync(); }

    // ---- Copying ----

    private async void CopyClick(object sender, RoutedEventArgs e)
    {
        if (Model?.CopyText() is not { } text) return;
        await Confirm(TryCopy(text), CopyLabel, CopyGlyph, CopyDone, "Copy specs");
    }

    private async void CopySectionClick(object sender, RoutedEventArgs e)
    {
        if (Model?.CopySectionText() is not { } text) return;
        await Confirm(TryCopy(text), SectionCopyLabel, SectionCopyGlyph, SectionCopyDone, "Copy section");
    }

    /// <summary>Says it worked (a check that pops in, and the word Copied), then goes back to how it was.</summary>
    private static async Task Confirm(bool ok, TextBlock label, UIElement idle, FrameworkElement done, string resting)
    {
        label.Text = ok ? "Copied" : "Clipboard busy";
        if (ok)
        {
            idle.Visibility = Visibility.Collapsed;
            done.Visibility = Visibility.Visible;
            HealthMotion.Pop(done);
        }
        await Task.Delay(1600);
        label.Text = resting;
        idle.Visibility = Visibility.Visible;
        done.Visibility = Visibility.Collapsed;
    }

    private static bool TryCopy(string text)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return false; }
    }

    // ---- A detail row tints under the pointer ----

    private void FactEnter(object sender, PointerRoutedEventArgs e) => Tint(sender, 1);
    private void FactExit(object sender, PointerRoutedEventArgs e) => Tint(sender, 0);
    private static void Tint(object sender, double opacity) { if (sender is Grid { Children.Count: > 0 } row) row.Children[0].Opacity = opacity; }
}
