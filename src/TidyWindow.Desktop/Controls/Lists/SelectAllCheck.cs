using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// The "select all" tick that sits in a list's column header, lined up with the ticks in the rows. A click asks the page to tick or clear
/// everything shown; the tick then shows what the page reports back (all, some or none), never what the click alone would have made it.
/// </summary>
public sealed partial class SelectAllCheck : CheckBox
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(nameof(State), typeof(object), typeof(SelectAllCheck),
        // Null by default: a binding whose source says null ("some are ticked") sets the property to its default, so a false default would hide "some".
        new PropertyMetadata(null, (sender, _) => ((SelectAllCheck)sender).Show()));

    /// <summary>All, some or none of what is shown is ticked (null is "some"). Typed as object so WinUI's XAML metadata matches StateProperty's type and bindings update reliably.</summary>
    public object? State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }

    /// <summary>Raised when the person clicks the tick; the page ticks or clears everything shown.</summary>
    public event RoutedEventHandler? Requested;

    public SelectAllCheck()
    {
        DefaultStyleKey = typeof(CheckBox);
        IsThreeState = true;
        MinWidth = 0;
        Padding = new Thickness(0);
        VerticalAlignment = VerticalAlignment.Center;
        Click += (_, e) => { Requested?.Invoke(this, e); Show(); };
        Loaded += (_, _) => Show();
        Show();
    }

    // Never let ToggleButton cycle IsChecked behind State's back; State is the single source of truth.
    protected override void OnToggle() { }

    private void Show()
    {
        var value = State switch { bool b => (bool?)b, _ => null };
        IsChecked = value;
        ToolTipService.SetToolTip(this, value == true ? L.Get("control.clear_the_selection") : L.Get("control.select_all_shown"));
    }
}
