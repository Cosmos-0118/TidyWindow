using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace TidyWindow.Next.Desktop;

public sealed partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private SettingsViewModel? Model => DataContext as SettingsViewModel;

    private void ReleasesToggleClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        model.ToggleReleases();
        // Opened before anything has checked GitHub (the sidebar's Updates pill does that): load the list now, and only when it is empty and nothing is running.
        if (model.ReleasesOpen) _ = model.EnsureReleasesAsync();
    }

    private void FastWingetToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch toggle) Model?.SetFastWingetDownloads(toggle.IsOn);
    }

    private void ReleaseToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ReleaseNoteRow row }) row.Toggle();
    }

    private void OpenReleaseClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ReleaseNoteRow row } && row.Url.Length > 0) _ = OpenAsync(row.Url);
    }

    private void ReleasesClick(object sender, RoutedEventArgs e) => _ = OpenAsync(SettingsLinks.ReleasesUrl);
    private void CoffeeClick(object sender, RoutedEventArgs e) => _ = OpenAsync(SettingsLinks.BuyMeACoffeeUrl);

    private void LinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key }) return;
        var url = key switch
        {
            "repository" => SettingsLinks.RepositoryUrl,
            "issues" => SettingsLinks.IssuesUrl,
            "releases" => SettingsLinks.ReleasesUrl,
            "license" => SettingsLinks.LicenseUrl,
            _ => null
        };
        if (url is not null) _ = OpenAsync(url);
    }

    private async Task OpenAsync(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw new UriFormatException(url);
            if (!await Launcher.LaunchUriAsync(uri)) throw new IOException("The browser could not open this link.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or UriFormatException or ArgumentException)
        {
            Model?.Report("The link could not be opened", ex.Message);
        }
    }
}
