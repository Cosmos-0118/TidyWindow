using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>The sidebar's quick theme picker: follow Windows, then every theme in its group with a swatch of its colours.</summary>
public sealed partial class ThemeMenu : UserControl
{
    public ThemeMenu() => InitializeComponent();

    private void PickClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is ThemeChooser chooser && ((FrameworkElement)sender).DataContext is ThemeOption option) chooser.Choose(option);
    }
}
