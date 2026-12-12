using System.Collections;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The key and value table inside an opened row: items with Label, Value, PlainVisibility, InlineVisibility and BlockVisibility (<c>StartupFact</c>, <c>CrashFact</c>).
/// There is no hairline above the first row and the first and last rows do not pad the outside of the table, so it sits flush in whatever holds it.
/// </summary>
public sealed partial class FactList : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(nameof(ItemsSource), typeof(object), typeof(FactList),
        new PropertyMetadata(null, (sender, e) => ((FactList)sender).SourceChanged(e.OldValue, e.NewValue)));
    public static readonly DependencyProperty LabelWidthProperty = DependencyProperty.Register(nameof(LabelWidth), typeof(double), typeof(FactList),
        new PropertyMetadata(136d, (sender, _) => ((FactList)sender).Restyle()));

    public object? ItemsSource { get => GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public double LabelWidth { get => (double)GetValue(LabelWidthProperty); set => SetValue(LabelWidthProperty, value); }

    private INotifyCollectionChanged? watched;

    public FactList()
    {
        InitializeComponent();
        Unloaded += (_, _) => Unwatch();
        Loaded += (_, _) => { Watch(ItemsSource); Restyle(); };
    }

    private void SourceChanged(object? oldValue, object? newValue)
    {
        Unwatch();
        Repeater.ItemsSource = newValue;
        if (IsLoaded) Watch(newValue);
    }

    // The first and last rows are styled by where they sit, so a change to the list re-styles whatever is showing.
    private void Watch(object? source)
    {
        Unwatch();
        if (source is not INotifyCollectionChanged changing) return;
        watched = changing;
        changing.CollectionChanged += ListChanged;
    }

    private void Unwatch()
    {
        if (watched is not null) watched.CollectionChanged -= ListChanged;
        watched = null;
    }

    private void ListChanged(object? sender, NotifyCollectionChangedEventArgs e) => DispatcherQueue.TryEnqueue(Restyle);

    private void FactPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args) => Place(args.Element, args.Index, sender.ItemsSourceView?.Count ?? 0);

    private void Restyle()
    {
        if (Repeater is null) return;
        var count = Repeater.ItemsSourceView?.Count ?? 0;
        for (var index = 0; index < count; index++)
            if (Repeater.TryGetElement(index) is { } element) Place(element, index, count);
    }

    private void Place(UIElement element, int index, int count)
    {
        if (element is not Border { Child: Grid grid } row) return;
        var first = index == 0;
        var last = index == count - 1;
        row.BorderThickness = first ? new Thickness(0) : new Thickness(0, 1, 0, 0);
        row.Padding = count <= 1 ? new Thickness(0) : first ? new Thickness(0, 0, 0, 9) : last ? new Thickness(0, 9, 0, 0) : new Thickness(0, 9, 0, 9);
        if (grid.ColumnDefinitions.Count > 0) grid.ColumnDefinitions[0].Width = new GridLength(LabelWidth);
    }

    /// <summary>
    /// Whether a mono value needs the recessed code well under its label: only genuinely multi-line values do. A single line, however long, stays beside its label
    /// as plain monospace text that wraps in the value column, so every single-line value shares one left edge and baseline.
    /// </summary>
    public static bool IsBlock(string value) => value.IndexOfAny(['\n', '\r']) >= 0;
}
