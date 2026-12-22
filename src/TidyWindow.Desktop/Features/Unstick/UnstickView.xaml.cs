using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

public sealed partial class UnstickView : UserControl
{
    public UnstickView() => InitializeComponent();

    private UnstickViewModel? Model => DataContext as UnstickViewModel;

    private async void RunClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: UnstickRow row } || Model is not { } model) return;
        // Shutting WSL down ends every Linux distribution and container running in it, with whatever they had not saved.
        if (row.Action.Id == "restart-wsl")
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
                Title = L.Get("unstick.restart_wsl"), Content = new TextBlock { Text = row.Action.DisplayNotice() + L.Get("unstick.save_your_work_in_any_linux_terminal"), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = L.Get("unstick.restart_wsl_2"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowGatedAsync() != ContentDialogResult.Primary) return;
        }
        await model.RunAsync(row);
    }

    private void QueryChanged(object sender, TextChangedEventArgs e) { if (Model is { } model) model.Query = ((TextBox)sender).Text; }

    private void TabChecked(object sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is RadioButton { Tag: string tag } radio && Enum.TryParse<TidyWindow.Next.Core.UnstickGroup>(tag, out var next))
        {
            model.Tab = next;
            Motion.RevealTab(TabBody, radio);
            // Picking a tab means "show me that one", so a search, which looks at every tab, is put away.
            if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        }
    }

    private void RowToggled(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is UnstickRow row) row.ToggleDetails(); }
}
