using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The Space Map: every folder and file as a tile whose area is its size, laid out by <see cref="SquarifiedTreemap"/>. Tiles are tinted from the theme's own colours (by the kind
/// of file in them, or one colour per folder), lit softly from above, and say what they are in as much type as fits: a header with the share for the big ones, a name and size for
/// the middling ones, a single line for the small ones. The biggest folders also show what is inside them as small blocks. Hovering lifts a tile and opens its details; clicking
/// asks the page to go into it; right-clicking offers Open in Explorer, Copy path and Find duplicates here. The tiles are plain elements on a canvas, reused when the size or the
/// contents change, so resizing the window moves them without rebuilding anything. Going into a folder is one layout and one short glide on the compositor, started after the new
/// tiles are already in place, so clicking again at once never waits. The tiles are for looking; the ranked list beside them does everything the tiles do and can be reached from the keyboard.
/// </summary>
public sealed class TreemapControl : UserControl
{
    /// <summary>The gutter between neighbouring tiles. Each shared edge takes two pixels from the tile after it and one from the tile before, so the gutter is exactly this wide and every edge stays on a whole pixel.</summary>
    private const double Gap = 3;
    /// <summary>A tile smaller than this many square pixels is too small to read and joins "Other items".</summary>
    private const double MinTileArea = 2200;
    private static readonly TimeSpan DrillIn = TimeSpan.FromMilliseconds(165), ZoomOut = TimeSpan.FromMilliseconds(150);

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(nameof(Items), typeof(IReadOnlyList<TreemapItem>), typeof(TreemapControl), new PropertyMetadata(null, (s, _) => ((TreemapControl)s).Changed(0)));
    public static readonly DependencyProperty RemainderBytesProperty = DependencyProperty.Register(nameof(RemainderBytes), typeof(long), typeof(TreemapControl), new PropertyMetadata(0L, (s, _) => ((TreemapControl)s).Changed(0)));
    public static readonly DependencyProperty SnapshotProperty = DependencyProperty.Register(nameof(Snapshot), typeof(TreemapSnapshot), typeof(TreemapControl), new PropertyMetadata(null, (s, e) => ((TreemapControl)s).Changed((e.NewValue as TreemapSnapshot)?.Direction ?? 0, fromSnapshot: true)));
    public static readonly DependencyProperty ColorModeProperty = DependencyProperty.Register(nameof(ColorMode), typeof(TreemapColorMode), typeof(TreemapControl), new PropertyMetadata(TreemapColorMode.Category, (s, _) => ((TreemapControl)s).Restyle()));

    /// <summary>What to draw. Setting a new list lays it out again. Ignored while a <see cref="Snapshot"/> is set.</summary>
    public IReadOnlyList<TreemapItem>? Items { get => (IReadOnlyList<TreemapItem>?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    /// <summary>Bytes inside the space that belong to nothing listed (the smaller files of a folder); they are drawn as part of "Other items".</summary>
    public long RemainderBytes { get => (long)GetValue(RemainderBytesProperty); set => SetValue(RemainderBytesProperty, value); }
    /// <summary>The tiles, what is left over and which way the page moved, in one piece: one layout per change, and the glide that fits the direction.</summary>
    public TreemapSnapshot? Snapshot { get => (TreemapSnapshot?)GetValue(SnapshotProperty); set => SetValue(SnapshotProperty, value); }
    /// <summary>How tiles are tinted. Changing it repaints the tiles where they are; nothing is laid out again.</summary>
    public TreemapColorMode ColorMode { get => (TreemapColorMode)GetValue(ColorModeProperty); set => SetValue(ColorModeProperty, value); }
    /// <summary>One line of extra detail for a tile's tooltip, such as how many files a folder holds. Asked for when the pointer reaches the tile.</summary>
    public Func<TreemapTile, string>? Describe { get; set; }

    public event Action<TreemapTile>? TileInvoked;
    public event Action<TreemapTile, TreemapCommand>? TileCommand;

    private readonly Canvas canvas = new();
    private readonly List<Tile> tiles = [];
    private Tile? hovered, tipOwner;
    // While the pointer is over the map, every tile but the one under it sits back a little. It stays on in the gutters, so moving between tiles never flickers.
    private bool dimming;
    private InputCursor? hand;
    private Windows.Foundation.Point? lastInvoked;
    private bool gliding;
    private ToolTip? tip;
    private TextBlock? tipName, tipSize, tipShare, tipKind, tipDetail, tipOpen, tipMore;
    private Grid? tipHint;

    public TreemapControl()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Content = canvas;
        // A transparent (not empty) background makes the gutters part of the map, so the pointer crossing one does not count as leaving it.
        canvas.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        PointerExited += (_, e) => Calm(e);
        PointerCanceled += (_, _) => Calm(null);
        SizeChanged += (_, e) =>
        {
            canvas.Width = e.NewSize.Width; canvas.Height = e.NewSize.Height;
            Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
            Refresh(0);
        };
        Loaded += (_, _) => { ThemeEngine.Changed += OnTheme; Restyle(); };
        Unloaded += (_, _) => { ThemeEngine.Changed -= OnTheme; StopGlide(); };
        ActualThemeChanged += (_, _) => Restyle();
        AutomationProperties.SetName(this, "Space map");
    }

    private void OnTheme(AppTheme _) => Restyle();

    private void Changed(int direction, bool fromSnapshot = false)
    {
        // A snapshot says everything at once; the two loose properties only matter while there is none.
        if (!fromSnapshot && Snapshot is not null) return;
        Refresh(direction);
    }

    private void Refresh(int direction)
    {
        StopGlide();
        var width = ActualWidth; var height = ActualHeight;
        var items = Snapshot?.Items ?? Items;
        var remainder = Snapshot?.RemainderBytes ?? RemainderBytes;
        // Tiles too small to read are folded into "Other items" by area on screen, not only by share, so a wide map and a narrow one both stay legible.
        var laid = (items is { Count: > 0 } || remainder > 0) && width >= 2 && height >= 2
            ? SquarifiedTreemap.Layout(items ?? [], remainder, width, height, minShare: Math.Max(SquarifiedTreemap.DefaultMinShare, MinTileArea / (width * height))) : [];
        hovered = null; dimming = false; DetachTip();
        while (tiles.Count < laid.Count) { var tile = new Tile(this); tiles.Add(tile); canvas.Children.Add(tile.Root); }
        var theme = Theme();
        // The nth tile of a kind is what tells it apart from its neighbours of the same kind, so each kind counts its own tiles (the leftover tile belongs to none).
        var kindRank = new Dictionary<FileCategory, int>();
        for (var i = 0; i < tiles.Count; i++)
        {
            if (i >= laid.Count) { tiles[i].Hide(); continue; }
            var categoryIndex = 0;
            if (!laid[i].IsOther)
            {
                kindRank.TryGetValue(laid[i].Category, out categoryIndex);
                kindRank[laid[i].Category] = categoryIndex + 1;
            }
            tiles[i].Place(laid[i], i, categoryIndex, width, height, theme, ColorMode);
        }
        if (direction != 0 && laid.Count > 0) Glide(direction);
        lastInvoked = null;
    }

    private void Restyle()
    {
        var theme = Theme();
        foreach (var tile in tiles) tile.Paint(theme, ColorMode, tile == hovered, dimming && tile != hovered);
    }

    private static AppTheme Theme() => ThemeEngine.Effective;

    // ---- Going into a folder ----

    /// <summary>
    /// The new tiles are already placed; the whole canvas then settles from slightly smaller (into a folder, growing out of the tile that was clicked) or slightly larger (back up),
    /// fading up as it goes. It runs on the compositor, so a slow frame cannot make it stutter, and it never holds the tiles back from the next click.
    /// </summary>
    private void Glide(int direction)
    {
        if (!SystemUi.AnimationsEnabled || !IsLoaded || ActualWidth < 2 || ActualHeight < 2) return;
        var visual = ElementCompositionPreview.GetElementVisual(canvas);
        var compositor = visual.Compositor;
        var ease = Motion.Decelerate(compositor);
        var into = direction > 0;
        var from = into ? 0.94f : 1.04f;
        visual.CenterPoint = into && lastInvoked is { } at ? new Vector3((float)at.X, (float)at.Y, 0) : new Vector3((float)(ActualWidth / 2), (float)(ActualHeight / 2), 0);
        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.Duration = into ? DrillIn : ZoomOut;
        scale.InsertKeyFrame(0f, new Vector3(from, from, 1f));
        scale.InsertKeyFrame(1f, Vector3.One, ease);
        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = into ? DrillIn : ZoomOut;
        opacity.InsertKeyFrame(0f, into ? 0.38f : 0.45f);
        opacity.InsertKeyFrame(1f, 1f, ease);
        gliding = true;
        visual.StartAnimation("Scale", scale);
        visual.StartAnimation("Opacity", opacity);
    }

    /// <summary>Stops a glide in progress and leaves the canvas at rest, full size and fully opaque.</summary>
    private void StopGlide()
    {
        if (!gliding) return;
        gliding = false;
        var visual = ElementCompositionPreview.GetElementVisual(canvas);
        visual.StopAnimation("Scale"); visual.StopAnimation("Opacity");
        visual.Scale = Vector3.One; visual.Opacity = 1f;
    }

    private enum Tier { Tiny, Compact, Medium, Large }

    /// <summary>One block inside a big folder's tile: a quiet partition that names itself, and gives its size, only when there is room for the whole word.</summary>
    private sealed class Sub
    {
        public Border Root { get; } = new() { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        public TextBlock Label { get; } = new() { FontSize = 10.5, FontWeight = Microsoft.UI.Text.FontWeights.Medium, Opacity = 0.88, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, MaxLines = 1 };
        public TextBlock Size { get; } = new() { FontSize = 9.5, Opacity = 0.62, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, MaxLines = 1 };
        public bool IsOther { get; set; }

        public Sub()
        {
            Typography.SetNumeralAlignment(Size, FontNumeralAlignment.Tabular);
            Root.Child = new StackPanel { Margin = new Thickness(7, 5, 7, 4), VerticalAlignment = VerticalAlignment.Top, Children = { Label, Size } };
        }
    }

    private sealed class Tile
    {
        private readonly TreemapControl owner;
        // Header: the name over its size on one left edge; wide tiles also set their share, bare and quiet, on the trailing edge of the name's line.
        private readonly TextBlock name = new() { TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock size = new() { MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 1, 0, 0) };
        private readonly TextBlock share = new() { Opacity = 0.72, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
        // The tile's own colour as a crisp dot beside its name, on the tiles big enough to carry it.
        private readonly Border dot = new() { Width = 7, Height = 7, CornerRadius = new CornerRadius(3.5), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
        private readonly Grid header = new();
        // Body: the folder's own contents as small blocks, in exactly the space under the header, or, when a single thing fills the folder, its name and size along the bottom.
        private readonly Grid body = new() { Visibility = Visibility.Collapsed };
        private readonly Canvas nested = new();
        private readonly Grid footer = new() { VerticalAlignment = VerticalAlignment.Bottom, ColumnSpacing = 8, Visibility = Visibility.Collapsed };
        private readonly TextBlock footName = new() { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.Medium, Opacity = 0.85, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        private readonly TextBlock footSize = new() { FontSize = 11, Opacity = 0.65, MaxLines = 1, TextWrapping = TextWrapping.NoWrap };
        private readonly List<Sub> subs = [];
        private readonly List<TreemapItem> parts = [];
        private long partsRest;
        private bool showNested;
        private TreemapTileStyle? style;
        private (AppTheme Theme, TreemapColorMode Mode, bool Hover, bool Dimmed)? painted;

        public Border Root { get; } = new() { BorderThickness = new Thickness(1) };
        public TreemapTile? Data { get; private set; }
        public int Index { get; private set; }
        /// <summary>This tile's rank among the tiles of its own kind, which is what tells neighbours of one kind apart in the by-kind colouring.</summary>
        public int CategoryIndex { get; private set; }

        public Tile(TreemapControl owner)
        {
            this.owner = owner;
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Typography.SetNumeralAlignment(share, FontNumeralAlignment.Tabular);
            Typography.SetNumeralAlignment(size, FontNumeralAlignment.Tabular);
            Typography.SetNumeralAlignment(footSize, FontNumeralAlignment.Tabular);
            Grid.SetColumn(name, 1); Grid.SetColumn(share, 2); Grid.SetColumn(size, 1); Grid.SetRow(size, 1); Grid.SetColumnSpan(size, 2);
            header.Children.Add(dot); header.Children.Add(name); header.Children.Add(share); header.Children.Add(size);
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(footSize, 1);
            footer.Children.Add(footName); footer.Children.Add(footSize);
            body.Children.Add(nested); body.Children.Add(footer);
            nested.SizeChanged += (_, e) => LayoutNested(e.NewSize.Width, e.NewSize.Height);
            var inner = new Grid { IsHitTestVisible = false, RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = new GridLength(1, GridUnitType.Star) } } };
            Grid.SetRow(body, 1);
            inner.Children.Add(header); inner.Children.Add(body);
            // The tile itself takes every pointer event, so what is drawn inside it never gets in the way of the click or the hover.
            Root.Child = inner;
            Root.PointerEntered += (_, _) => owner.Hover(this, true);
            Root.PointerExited += (_, _) => owner.Hover(this, false);
            Root.PointerCanceled += (_, _) => owner.Hover(this, false);
            Root.Tapped += (_, e) =>
            {
                if (Data is not { } tile) return;
                e.Handled = true;
                // Where it was, so going into a folder grows out of the tile that was clicked.
                owner.lastInvoked = new Windows.Foundation.Point(tile.X + tile.Width / 2, tile.Y + tile.Height / 2);
                try { owner.TileInvoked?.Invoke(tile); } finally { owner.lastInvoked = null; }
            };
            Root.RightTapped += (_, e) => { if (Data is { } tile) { e.Handled = true; owner.Menu(this, tile, e.GetPosition(Root)); } };
        }

        public void Hide() { Root.Visibility = Visibility.Collapsed; Data = null; painted = null; }

        public void Place(TreemapTile tile, int index, int categoryIndex, double canvasWidth, double canvasHeight, AppTheme theme, TreemapColorMode mode)
        {
            Data = tile; Index = index; CategoryIndex = categoryIndex; painted = null;
            // Neighbours are Gap apart: the tile after a shared edge gives up two pixels and the tile before it one. Edges on the canvas border give up nothing.
            double x0 = Math.Round(tile.X), y0 = Math.Round(tile.Y), x1 = Math.Round(tile.X + tile.Width), y1 = Math.Round(tile.Y + tile.Height);
            const double lead = 2, trail = Gap - lead;
            var left = x0 <= 0.5 ? x0 : x0 + lead; var top = y0 <= 0.5 ? y0 : y0 + lead;
            var right = x1 >= Math.Round(canvasWidth) - 0.5 ? x1 : x1 - trail; var bottom = y1 >= Math.Round(canvasHeight) - 0.5 ? y1 : y1 - trail;
            double width = Math.Max(0, right - left), height = Math.Max(0, bottom - top);
            Root.Visibility = width < 2 || height < 2 ? Visibility.Collapsed : Visibility.Visible;
            Canvas.SetLeft(Root, left); Canvas.SetTop(Root, top);
            Root.Width = width; Root.Height = height;
            Root.CornerRadius = new CornerRadius(width >= 64 && height >= 40 ? 6 : width >= 24 && height >= 18 ? 4 : 2);
            AutomationProperties.SetName(Root, $"{tile.Name}, {tile.SizeText}");
            Arrange(tile, width, height);
            Paint(theme, mode, hover: false);
        }

        // Words only where they fit, set in the size that suits the tile: a tile too small for its name is left a plain block, and its details wait for the pointer.
        private void Arrange(TreemapTile tile, double width, double height)
        {
            var tier = width >= 150 && height >= 86 ? Tier.Large : width >= 76 && height >= 44 ? Tier.Medium : width >= 46 && height >= 24 ? Tier.Compact : Tier.Tiny;
            header.Visibility = tier == Tier.Tiny ? Visibility.Collapsed : Visibility.Visible;
            name.Text = tile.Name; size.Text = tile.SizeText;
            share.Text = tile.Share >= 0.1 ? $"{tile.Share * 100:0}%" : $"{tile.Share * 100:0.0}%";
            name.FontStyle = tile.IsOther ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
            dot.Visibility = tier >= Tier.Medium && !tile.IsOther ? Visibility.Visible : Visibility.Collapsed;
            share.Visibility = tier >= Tier.Medium && width >= 180 && height >= 76 && !tile.IsOther ? Visibility.Visible : Visibility.Collapsed;
            // Any tile tall enough for two lines shows its size, narrow ones included.
            size.Visibility = tier != Tier.Tiny && width >= 54 && height >= 40 ? Visibility.Visible : Visibility.Collapsed;
            switch (tier)
            {
                case Tier.Large:
                    header.Margin = new Thickness(12, 10, 10, 0);
                    dot.Margin = new Thickness(0, 6, 7, 0);
                    name.FontSize = 13.5; name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; name.MaxLines = 1; size.FontSize = 11.5; share.FontSize = 11.5;
                    break;
                case Tier.Medium:
                    header.Margin = new Thickness(9, 8, 8, 0);
                    dot.Margin = new Thickness(0, 5, 6, 0);
                    name.FontSize = 12; name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; name.MaxLines = height >= 72 && width < 180 ? 2 : 1; size.FontSize = 11; share.FontSize = 11;
                    break;
                default:
                    header.Margin = new Thickness(6, 4, 5, 0);
                    name.FontSize = 11; name.FontWeight = Microsoft.UI.Text.FontWeights.Medium; name.MaxLines = 1; size.FontSize = 10.5; share.FontSize = 10.5;
                    break;
            }
            ArrangeNested(tile, width, height, tier);
        }

        /// <summary>Inside a big folder's tile: its own biggest contents as small blocks under the header. Clicking them is clicking the folder.</summary>
        private void ArrangeNested(TreemapTile tile, double width, double height, Tier tier)
        {
            parts.Clear(); partsRest = 0;
            showNested = tile.IsFolder && !tile.IsOther && tier == Tier.Large && width >= 150 && height >= 112 && tile.Preview is { Count: > 0 };
            if (showNested)
                foreach (var part in tile.Preview!)
                {
                    if (part.Name == SquarifiedTreemap.OtherName) partsRest += part.Bytes;
                    else parts.Add(new TreemapItem(0, part.Name, part.Bytes, part.Category, part.IsFolder));
                }
            body.Margin = new Thickness(9, 8, 9, 9);
            body.Visibility = showNested ? Visibility.Visible : Visibility.Collapsed;
            // The blocks are laid out in the space the header leaves, measured, not guessed: when that space keeps its size there is no SizeChanged, so lay out here too.
            if (showNested && nested.ActualWidth > 0 && nested.ActualHeight > 0) LayoutNested(nested.ActualWidth, nested.ActualHeight);
            else if (!showNested) HideNested();
        }

        private void HideNested()
        {
            foreach (var sub in subs) sub.Root.Visibility = Visibility.Collapsed;
            footer.Visibility = Visibility.Collapsed;
        }

        private void LayoutNested(double width, double height)
        {
            if (!showNested || width < 90 || height < 30) { HideNested(); return; }
            var total = partsRest;
            TreemapItem? biggest = null;
            foreach (var part in parts)
            {
                total += part.Bytes;
                if (biggest is null || part.Bytes > biggest.Value.Bytes) biggest = part;
            }
            if (total <= 0 || biggest is not { } top || top.Bytes >= total * 0.9)
            {
                // One thing fills the folder: a box inside a box says nothing, so name it and give its size along the bottom instead.
                HideNested();
                if (biggest is { } dominant && total > 0)
                {
                    footName.Text = dominant.Name;
                    footSize.Text = StorageText.Size(dominant.Bytes);
                    footer.Visibility = Visibility.Visible;
                }
                return;
            }
            footer.Visibility = Visibility.Collapsed;
            var laid = SquarifiedTreemap.Layout(parts, partsRest, width, height, maxTiles: PreviewTiles, minShare: 0.03);
            while (subs.Count < laid.Count) { var sub = new Sub(); subs.Add(sub); nested.Children.Add(sub.Root); }
            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                if (i >= laid.Count) { sub.Root.Visibility = Visibility.Collapsed; continue; }
                var part = laid[i];
                // A two pixel gutter between blocks: one from each side of the edge.
                double x0 = Math.Round(part.X), y0 = Math.Round(part.Y), x1 = Math.Round(part.X + part.Width), y1 = Math.Round(part.Y + part.Height);
                var l = x0 <= 0.5 ? x0 : x0 + 1; var t = y0 <= 0.5 ? y0 : y0 + 1;
                var r = x1 >= Math.Round(width) - 0.5 ? x1 : x1 - 1; var b = y1 >= Math.Round(height) - 0.5 ? y1 : y1 - 1;
                double w = Math.Max(0, r - l), h = Math.Max(0, b - t);
                sub.Root.Visibility = w < 4 || h < 4 ? Visibility.Collapsed : Visibility.Visible;
                Canvas.SetLeft(sub.Root, l); Canvas.SetTop(sub.Root, t);
                sub.Root.Width = w; sub.Root.Height = h;
                sub.Root.CornerRadius = new CornerRadius(w >= 24 && h >= 16 ? 4 : 2);
                sub.IsOther = part.IsOther;
                sub.Label.Text = part.Name; sub.Size.Text = part.SizeText;
                // A block too small for a readable word stays a plain block; a stub like "no..." says nothing.
                sub.Label.Visibility = w >= 66 && h >= 26 ? Visibility.Visible : Visibility.Collapsed;
                sub.Size.Visibility = w >= 88 && h >= 42 ? Visibility.Visible : Visibility.Collapsed;
                sub.Label.FontStyle = part.IsOther ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
            }
            PaintNested();
        }

        private const int PreviewTiles = 7;

        public void Paint(AppTheme theme, TreemapColorMode mode, bool hover, bool dimmed = false)
        {
            if (Data is not { } tile) return;
            // Hovering repaints every tile on the map; one that already wears this look is left alone.
            if (painted is { } was && ReferenceEquals(was.Theme, theme) && was.Mode == mode && was.Hover == hover && was.Dimmed == dimmed) return;
            painted = (theme, mode, hover, dimmed);
            // By kind, a tile's rank among its own kind decides its shade; by folder, its rank among all the tiles decides its colour.
            var look = TreemapPalette.Style(tile, theme, mode, mode == TreemapColorMode.Category ? CategoryIndex : Index, hover, dimmed);
            style = look;
            Root.Background = look.FillTop == look.Fill ? BrushCache.Of(look.Fill) : BrushCache.Gradient(look.FillTop, look.Fill);
            dot.Background = BrushCache.Of(look.AccentBar);
            Root.BorderBrush = BrushCache.Of(look.Border);
            name.Foreground = BrushCache.Of(look.TitleText);
            size.Foreground = BrushCache.Of(look.SubtitleText);
            share.Foreground = BrushCache.Of(look.SubtitleText);
            footName.Foreground = BrushCache.Of(look.SubtitleText);
            footSize.Foreground = BrushCache.Of(look.SubtitleText);
            PaintNested();
        }

        private void PaintNested()
        {
            if (style is not { } look) return;
            var border = BrushCache.Of(look.NestedBorder);
            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                sub.Root.BorderBrush = border;
                // The leftover block is only an outline, so it reads as "and the rest"; the others step between two tones so neighbours stay apart.
                sub.Root.Background = sub.IsOther ? null : BrushCache.Of(i % 2 == 0 ? look.NestedFill : look.NestedFillAlt);
                sub.Label.Foreground = BrushCache.Of(look.SubtitleText);
                sub.Size.Foreground = BrushCache.Of(look.SubtitleText);
            }
        }
    }

    // ---- Pointer ----

    private void Hover(Tile tile, bool entered)
    {
        var theme = Theme();
        if (!entered)
        {
            if (tipOwner == tile) DetachTip();
            ProtectedCursor = null;
            if (hovered != tile) return;
            hovered = null;
            // The pointer is most likely on its way to a neighbour, so this tile joins the quieter rest; the whole map wakes up again when the pointer leaves it.
            tile.Paint(theme, ColorMode, hover: false, dimmed: dimming);
            return;
        }
        var previous = hovered;
        hovered = tile;
        if (!dimming)
        {
            dimming = true;
            foreach (var other in tiles) if (other != tile && other.Data is not null) other.Paint(theme, ColorMode, hover: false, dimmed: true);
        }
        else if (previous is not null && previous != tile) previous.Paint(theme, ColorMode, hover: false, dimmed: true);
        tile.Paint(theme, ColorMode, hover: true);
        if (tile.Data is not { } data) return;
        // Folders can be gone into; a file or the leftover tile can only be looked at.
        ProtectedCursor = data.IsFolder && !data.IsOther ? hand ??= InputSystemCursor.Create(InputSystemCursorShape.Hand) : null;
        ShowTip(tile, data);
    }

    /// <summary>The pointer has left the map: every tile back to its resting look.</summary>
    private void Calm(PointerRoutedEventArgs? e)
    {
        // Pointer exits bubble up from the tiles; only one that really leaves the map counts.
        if (e?.GetCurrentPoint(this).Position is { } at && at.X > 0 && at.Y > 0 && at.X < ActualWidth && at.Y < ActualHeight) return;
        if (!dimming && hovered is null) return;
        dimming = false;
        var theme = Theme();
        foreach (var tile in tiles) if (tile.Data is not null) tile.Paint(theme, ColorMode, hover: tile == hovered);
    }

    // One tooltip for the whole map: its few elements are rewritten for the tile the pointer is on and the tooltip is handed to that tile, so hovering allocates nothing.
    // Each line pairs a value with a quieter one set against the trailing edge, so nothing needs punctuation to keep them apart.
    private void ShowTip(Tile tile, TreemapTile data)
    {
        if (tip is null)
        {
            static Grid Pair(TextBlock lead, TextBlock trail)
            {
                var row = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } } };
                Grid.SetColumn(trail, 1);
                row.Children.Add(lead); row.Children.Add(trail);
                return row;
            }
            tipName = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            tipSize = new TextBlock(); tipShare = new TextBlock { Opacity = 0.65 };
            Typography.SetNumeralAlignment(tipSize, FontNumeralAlignment.Tabular); Typography.SetNumeralAlignment(tipShare, FontNumeralAlignment.Tabular);
            tipKind = new TextBlock { Opacity = 0.85, TextWrapping = TextWrapping.Wrap }; tipDetail = new TextBlock { Opacity = 0.65 };
            tipOpen = new TextBlock { FontSize = 11, Opacity = 0.6 }; tipMore = new TextBlock { FontSize = 11, Opacity = 0.6, Text = "Right-click for options" };
            tipHint = Pair(tipOpen, tipMore);
            tipHint.Margin = new Thickness(0, 4, 0, 0);
            tip = new ToolTip { Content = new StackPanel { Spacing = 2, MinWidth = 200, MaxWidth = 340, Children = { tipName, Pair(tipSize, tipShare), Pair(tipKind, tipDetail), tipHint } } };
        }
        tipName!.Text = data.Name;
        tipSize!.Text = data.SizeText;
        tipShare!.Text = $"{data.Share:P1}";
        tipKind!.Text = data.IsOther ? "Smaller files and folders" : data.IsFolder ? (data.Category == FileCategory.Other ? "Folder" : $"Folder, mostly {StorageCategories.Label(data.Category).ToLowerInvariant()}") : StorageCategories.Label(data.Category);
        tipDetail!.Text = Describe?.Invoke(data) ?? "";
        tipOpen!.Text = data.IsFolder ? "Click to open" : "Click to show in Explorer";
        tipHint!.Visibility = data.IsOther ? Visibility.Collapsed : Visibility.Visible;
        if (tipOwner is not null && tipOwner != tile) ToolTipService.SetToolTip(tipOwner.Root, null);
        tipOwner = tile;
        ToolTipService.SetToolTip(tile.Root, tip);
    }

    private void DetachTip()
    {
        if (tipOwner is null) return;
        ToolTipService.SetToolTip(tipOwner.Root, null);
        tipOwner = null;
    }

    private void Menu(Tile tile, TreemapTile data, Windows.Foundation.Point at)
    {
        if (data.IsOther) return;
        var menu = new MenuFlyout();
        void Add(string text, string glyph, TreemapCommand command)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => TileCommand?.Invoke(data, command);
            menu.Items.Add(item);
        }
        Add("Open in Explorer", "\uE8A7", TreemapCommand.Open);
        Add("Copy path", "\uE8C8", TreemapCommand.CopyPath);
        if (data.IsFolder) Add("Find duplicates here", "\uE71C", TreemapCommand.FindDuplicates);
        menu.ShowAt(tile.Root, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = at });
    }
}
