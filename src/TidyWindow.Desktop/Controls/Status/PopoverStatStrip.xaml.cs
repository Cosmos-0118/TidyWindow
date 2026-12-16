using System.Collections;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A section of label / value rows for a popup. <see cref="ItemsSource"/> holds <see cref="StatItem"/>s; <see cref="Title"/> is an optional small heading above them. The
/// section hides itself when there are no items. It listens for changes only while it is on screen, so a popup that is closed holds no subscription. It never sets its own
/// data context.
/// </summary>
public sealed partial class PopoverStatStrip : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(PopoverStatStrip), new PropertyMetadata(null, SourceChanged));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(PopoverStatStrip), new PropertyMetadata(null, (d, _) => ((PopoverStatStrip)d).Rebuild()));

    private INotifyCollectionChanged? watched;

    public IEnumerable? ItemsSource { get => (IEnumerable?)GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public string? Title { get => (string?)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public PopoverStatStrip()
    {
        InitializeComponent();
        Loaded += (_, _) => { Watch(ItemsSource); Rebuild(); };
        Unloaded += (_, _) => Watch(null);
    }

    private static void SourceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var strip = (PopoverStatStrip)sender;
        if (strip.IsLoaded) strip.Watch(e.NewValue as IEnumerable);
        strip.Rebuild();
    }

    private void Watch(IEnumerable? source)
    {
        if (watched is not null) watched.CollectionChanged -= ItemsChanged;
        watched = source as INotifyCollectionChanged;
        if (watched is not null) watched.CollectionChanged += ItemsChanged;
    }

    private void ItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void Rebuild()
    {
        if (StripGrid is null) return;
        var items = ItemsSource?.OfType<StatItem>().ToList() ?? [];
        StripGrid.Children.Clear();
        StripGrid.RowDefinitions.Clear();
        Root.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TitleBlock.Text = Title?.Trim() ?? "";
        TitleBlock.Visibility = string.IsNullOrWhiteSpace(Title) ? Visibility.Collapsed : Visibility.Visible;
        if (items.Count == 0) return;

        var resources = Application.Current.Resources;
        var label = (Style)resources["PopoverRowLabel"];
        var value = (Style)resources["PopoverRowValue"];
        var warn = (Style)resources["PopoverRowValueWarn"];
        for (var i = 0; i < items.Count; i++)
        {
            StripGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new TextBlock { Text = items[i].Label, Style = label };
            var val = new TextBlock { Text = items[i].Value, Style = items[i].Warn ? warn : value };
            Typography.SetNumeralAlignment(val, FontNumeralAlignment.Tabular);
            Grid.SetRow(name, i);
            Grid.SetRow(val, i);
            Grid.SetColumn(val, 1);
            StripGrid.Children.Add(name);
            StripGrid.Children.Add(val);
        }
    }
}
