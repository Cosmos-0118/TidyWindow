using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Adds something to startup: pick an installed app, a program or file, a script, a link or folder, or type a command, say when it should run, and see exactly what will
/// be written before it is. The page makes the change; this window only describes it, and stays open with the reason when Windows refuses.
/// </summary>
public sealed partial class AddStartupDialog : ContentDialog
{
    private readonly AddStartupViewModel model;
    private XamlRoot? watchedRoot;

    /// <summary>The row of the item that was added, or null if the person closed the window without adding.</summary>
    public StartupRow? Added => model.Added;

    public AddStartupDialog(AddStartupViewModel model)
    {
        this.model = model;
        InitializeComponent();
        DataContext = model;
        // Listening starts when it is actually shown: the window's dialog gate can turn it away, and then Closed never comes.
        Opened += DialogOpened;
        Closed += DialogClosed;
    }

    private async void DialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ThemeEngine.Changed += ThemeChanged;
        if (XamlRoot is { } root)
        {
            watchedRoot = root;
            root.Changed += RootChanged;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
        await model.BeginAsync();
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        ThemeEngine.Changed -= ThemeChanged;
        if (watchedRoot is not null) { watchedRoot.Changed -= RootChanged; watchedRoot = null; }
        Opened -= DialogOpened;
        Closed -= DialogClosed;
        model.Dispose();
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySize(sender.Size);
    private void ThemeChanged(AppTheme theme) => DialogChrome.ApplyTheme(this, theme, flip: true);

    private void ApplySize(Windows.Foundation.Size available)
    {
        var width = Math.Clamp(available.Width - 96, 520, 760);
        var height = Math.Clamp(available.Height - 40, 420, 900);
        DialogRoot.Width = width;
        // The header, the footer and the dialog's own padding take about 150 px; the form scrolls in what is left.
        BodyScroll.MaxHeight = Math.Max(240, height - 150);
        DialogChrome.Fit(this, width, height);
    }

    private void EscapeInvoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (model.CanEdit) Hide();
    }

    private void CancelClick(object sender, RoutedEventArgs e) { if (model.CanEdit) Hide(); }

    private async void AddClick(object sender, RoutedEventArgs e)
    {
        if (await model.AddAsync()) Hide();
    }

    private void SourceChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<AddSource>(tag, out var source)) model.Source = source;
    }

    private void AppQueryChanged(object sender, TextChangedEventArgs e) => model.AppQuery = ((TextBox)sender).Text;
    private void TargetChanged(object sender, TextChangedEventArgs e) => model.Target = ((TextBox)sender).Text;
    private void ArgumentsChanged(object sender, TextChangedEventArgs e) => model.Arguments = ((TextBox)sender).Text;
    private void NameChanged(object sender, TextChangedEventArgs e) => model.Name = ((TextBox)sender).Text;
    private void WorkChanged(object sender, TextChangedEventArgs e) => model.WorkingDirectory = ((TextBox)sender).Text;
    private void CustomDelayChanged(object sender, TextChangedEventArgs e) => model.SetCustomDelay(((TextBox)sender).Text);

    private async void BrowseClick(object sender, RoutedEventArgs e) => await model.BrowseAsync();
    private async void BrowseWorkClick(object sender, RoutedEventArgs e) => await model.BrowseWorkAsync();
}
