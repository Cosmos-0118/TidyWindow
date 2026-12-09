using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The "select all" tick that sits in a list's column header, lined up with the ticks in the rows. A click asks the page to tick or clear
/// everything shown; the tick then shows what the page reports back (all, some or none), never what the click alone would have made it.
/// </summary>
public sealed partial class SelectAllCheck : CheckBox
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(nameof(State), typeof(object), typeof(SelectAllCheck),
        // Null by default: a binding whose source says null ("some are ticked") sets the property to its default, so a false default would hide "some".
        new PropertyMetadata(null, (sender, _) => ((SelectAllCheck)sender).Show()));

    /// <summary>All, some or none of what is shown is ticked (null is "some").</summary>
    public bool? State { get => GetValue(StateProperty) as bool?; set => SetValue(StateProperty, value); }

    /// <summary>Raised when the person clicks the tick; the page ticks or clears everything shown.</summary>
    public event RoutedEventHandler? Requested;

    public SelectAllCheck()
    {
        IsThreeState = true;
        MinWidth = 0;
        Padding = new Thickness(0);
        VerticalAlignment = VerticalAlignment.Center;
        Click += (_, e) => { Requested?.Invoke(this, e); Show(); };
        Show();
    }

    private void Show()
    {
        IsChecked = State;
        ToolTipService.SetToolTip(this, State == true ? "Clear the selection" : "Select all shown");
    }
}
