using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The Space Map: every folder and file as a tile whose area is its size, laid out by <see cref="SquarifiedTreemap"/>. Tiles are tinted by what is in them, take the colours
/// of the theme in use (and change with it), and show their name and size only when the text fits. Hovering lifts a tile and opens its details; clicking asks the page to go into it;
/// right-clicking offers Open in Explorer, Copy path and Find duplicates here. The tiles are plain elements on a canvas, reused when the size or the contents change, so resizing
/// the window moves them without rebuilding anything. The tiles are for looking; the ranked list beside them does everything the tiles do and can be reached from the keyboard.
/// </summary>
public sealed class TreemapControl : UserControl
{
    private const double MinNameWidth = 64, MinNameHeight = 28, MinSizeHeight = 46;

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(nameof(Items), typeof(IReadOnlyList<TreemapItem>), typeof(TreemapControl), new PropertyMetadata(null, (s, _) => ((TreemapControl)s).Refresh()));
    public static readonly DependencyProperty RemainderBytesProperty = DependencyProperty.Register(nameof(RemainderBytes), typeof(long), typeof(TreemapControl), new PropertyMetadata(0L, (s, _) => ((TreemapControl)s).Refresh()));

    /// <summary>What to draw. Setting a new list lays it out again.</summary>
    public IReadOnlyList<TreemapItem>? Items { get => (IReadOnlyList<TreemapItem>?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    /// <summary>Bytes inside the space that belong to nothing listed (the smaller files of a folder); they are drawn as part of "Other items".</summary>
    public long RemainderBytes { get => (long)GetValue(RemainderBytesProperty); set => SetValue(RemainderBytesProperty, value); }
    /// <summary>One line of extra detail for a tile's tooltip, such as how many files a folder holds. Asked for when the pointer reaches the tile.</summary>
    public Func<TreemapTile, string>? Describe { get; set; }

    public event Action<TreemapTile>? TileInvoked;
    public event Action<TreemapTile, TreemapCommand>? TileCommand;

    private readonly Canvas canvas = new();
    private readonly List<Tile> tiles = [];
    private Tile? hovered;

    public TreemapControl()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Content = canvas;
        SizeChanged += (_, e) =>
        {
            canvas.Width = e.NewSize.Width; canvas.Height = e.NewSize.Height;
            Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
            Refresh();
        };
        Loaded += (_, _) => { ThemeEngine.Changed += OnTheme; Restyle(); };
        Unloaded += (_, _) => ThemeEngine.Changed -= OnTheme;
        ActualThemeChanged += (_, _) => Restyle();
        AutomationProperties.SetName(this, "Space map");
    }

    private void OnTheme(AppTheme _) => Restyle();

    private void Refresh()
    {
        var width = ActualWidth; var height = ActualHeight;
        var laid = Items is { Count: > 0 } && width >= 2 && height >= 2 ? SquarifiedTreemap.Layout(Items, RemainderBytes, width, height) : [];
        hovered = null;
        while (tiles.Count < laid.Count) { var tile = new Tile(this); tiles.Add(tile); canvas.Children.Add(tile.Root); }
        for (var i = 0; i < tiles.Count; i++)
        {
            if (i >= laid.Count) { tiles[i].Root.Visibility = Visibility.Collapsed; continue; }
            tiles[i].Place(laid[i], Theme());
        }
    }

    private void Restyle()
    {
        var theme = Theme();
        foreach (var tile in tiles) tile.Paint(theme, tile == hovered);
    }

    private static AppTheme Theme() => ThemeEngine.Effective;

    /// <summary>The colour a kind of file is tinted with: warm for what is worth a second look (archives, disk images), cool for the rest, grey for what is not a kind of file.</summary>
    internal static ThemeColor Tint(FileCategory category, AppTheme theme) => StorageTone.Of(category) switch
    {
        CleanupTone.Violet => theme.Violet, CleanupTone.Warn => theme.Warn, CleanupTone.Primary => theme.Accent, CleanupTone.Good => theme.Good, CleanupTone.Info => theme.Info, _ => theme.TextMuted
    };

    private sealed class Tile
    {
        private readonly TreemapControl owner;
        private readonly TextBlock name = new() { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock size = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
        public Border Root { get; } = new() { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Padding = new Thickness(8, 6, 8, 6) };
        public TreemapTile? Data { get; private set; }

        public Tile(TreemapControl owner)
        {
            this.owner = owner;
            Root.Child = new StackPanel { Spacing = 1, Children = { name, size } };
            Root.PointerEntered += (_, _) => owner.Hover(this, true);
            Root.PointerExited += (_, _) => owner.Hover(this, false);
            Root.PointerCanceled += (_, _) => owner.Hover(this, false);
            Root.Tapped += (_, e) => { if (Data is { } tile) { e.Handled = true; owner.TileInvoked?.Invoke(tile); } };
            Root.RightTapped += (_, e) => { if (Data is { } tile) { e.Handled = true; owner.Menu(this, tile, e.GetPosition(Root)); } };
        }

        public void Place(TreemapTile tile, AppTheme theme)
        {
            Data = tile;
            // Each tile leaves a one-pixel gutter on its right and bottom, so neighbours never touch and the lines stay sharp.
            double left = Math.Round(tile.X), top = Math.Round(tile.Y);
            double width = Math.Max(0, Math.Round(tile.X + tile.Width) - left - 1), height = Math.Max(0, Math.Round(tile.Y + tile.Height) - top - 1);
            Root.Visibility = width < 2 || height < 2 ? Visibility.Collapsed : Visibility.Visible;
            Canvas.SetLeft(Root, left); Canvas.SetTop(Root, top);
            Root.Width = width; Root.Height = height;
            // Words only where they fit: a tile too small for its name is left plain rather than cut to a stub.
            var showName = width >= MinNameWidth && height >= MinNameHeight;
            name.Visibility = showName ? Visibility.Visible : Visibility.Collapsed;
            size.Visibility = showName && height >= MinSizeHeight ? Visibility.Visible : Visibility.Collapsed;
            name.MaxLines = height >= 64 ? 2 : 1;
            name.Text = tile.Name; size.Text = tile.SizeText;
            AutomationProperties.SetName(Root, $"{tile.Name}, {tile.SizeText}");
            Paint(theme, hover: false);
        }

        public void Paint(AppTheme theme, bool hover)
        {
            if (Data is not { } tile) return;
            var alpha = theme.IsLight ? (hover ? 0.34 : 0.18) : (hover ? 0.42 : 0.24);
            var tint = tile.IsOther ? theme.TextMuted : Tint(tile.Category, theme);
            Root.Background = BrushCache.Of(tint.WithAlpha((byte)(tile.IsOther ? alpha * 0.45 * 255 : alpha * 255)));
            Root.BorderBrush = BrushCache.Of(tint.WithAlpha((byte)((hover ? 0.95 : 0.5) * 255)));
            name.Foreground = BrushCache.Of(theme.TextPrimary);
            name.FontStyle = tile.IsOther ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
            size.Foreground = BrushCache.Of(theme.TextMuted);
        }
    }

    private void Hover(Tile tile, bool entered)
    {
        if (!entered) { if (hovered == tile) hovered = null; tile.Paint(Theme(), false); ProtectedCursor = null; return; }
        hovered = tile;
        tile.Paint(Theme(), true);
        if (tile.Data is not { } data) return;
        // Folders can be gone into; a file or the leftover tile can only be looked at.
        ProtectedCursor = data.IsFolder && !data.IsOther ? InputSystemCursor.Create(InputSystemCursorShape.Hand) : null;
        var detail = Describe?.Invoke(data);
        var content = new StackPanel { Spacing = 2, MaxWidth = 320 };
        content.Children.Add(new TextBlock { Text = data.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = $"{data.SizeText} · {data.Share:P1} of this view" });
        if (!data.IsOther) content.Children.Add(new TextBlock { Text = data.IsFolder ? "Folder" : StorageCategories.Label(data.Category) });
        if (!string.IsNullOrEmpty(detail)) content.Children.Add(new TextBlock { Text = detail, Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
        ToolTipService.SetToolTip(tile.Root, new ToolTip { Content = content });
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
        Add("Open in Explorer", "", TreemapCommand.Open);
        Add("Copy path", "", TreemapCommand.CopyPath);
        if (data.IsFolder) Add("Find duplicates here", "", TreemapCommand.FindDuplicates);
        menu.ShowAt(tile.Root, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = at });
    }
}
