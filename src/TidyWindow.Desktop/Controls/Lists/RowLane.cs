using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Lets something at the right of an <see cref="ExpandableRow"/>, or of any element marked <c>IsRow</c>, keep a fixed width, so it lines up from row to row, and give that width back to the name when the window is narrow.
/// </summary>
public static class RowLane
{
    /// <summary>A row narrower than this has no room for columns beside the name.</summary>
    private const double WideRow = 720;

    /// <summary>The width while the row is wide. In a narrow row the element is as wide as what is in it.</summary>
    public static readonly DependencyProperty WideWidthProperty = DependencyProperty.RegisterAttached("WideWidth", typeof(double), typeof(RowLane), new PropertyMetadata(double.NaN, WideWidthChanged));
    public static double GetWideWidth(DependencyObject element) => (double)element.GetValue(WideWidthProperty);
    public static void SetWideWidth(DependencyObject element, double value) => element.SetValue(WideWidthProperty, value);

    /// <summary>Marks the root of a row that is not an <see cref="ExpandableRow"/>.</summary>
    public static readonly DependencyProperty IsRowProperty = DependencyProperty.RegisterAttached("IsRow", typeof(bool), typeof(RowLane), new PropertyMetadata(false));
    public static bool GetIsRow(DependencyObject element) => (bool)element.GetValue(IsRowProperty);
    public static void SetIsRow(DependencyObject element, bool value) => element.SetValue(IsRowProperty, value);

    private static void WideWidthChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        element.Width = (double)e.NewValue;
        if (e.OldValue is double old && double.IsNaN(old)) Follow(element, wide => element.Width = wide ? GetWideWidth(element) : double.NaN);
    }

    /// <summary>Calls back each time the row around this element becomes narrow or wide. It is taken to be wide until then.</summary>
    public static void Follow(FrameworkElement element, Action<bool> apply)
    {
        FrameworkElement? row = null;
        var wide = true;
        void Check()
        {
            if (row is null || row.ActualWidth <= 0) return;
            var next = row.ActualWidth >= WideRow;
            if (next == wide) return;
            wide = next;
            apply(wide);
        }
        void Resized(object sender, SizeChangedEventArgs e) => Check();
        void Release()
        {
            if (row is not null) row.SizeChanged -= Resized;
            row = null;
        }
        element.Loaded += (_, _) =>
        {
            Release();
            row = RowOf(element);
            if (row is not null) row.SizeChanged += Resized;
            Check();
        };
        // A recycled row can be loaded again before the old unload arrives.
        element.Unloaded += (_, _) => { if (!element.IsLoaded) Release(); };
    }

    private static FrameworkElement? RowOf(DependencyObject element)
    {
        for (var at = VisualTreeHelper.GetParent(element); at is not null; at = VisualTreeHelper.GetParent(at))
            if (at is FrameworkElement row && (row is ExpandableRow || GetIsRow(row))) return row;
        return null;
    }
}
