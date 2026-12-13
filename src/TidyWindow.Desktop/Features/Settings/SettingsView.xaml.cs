using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace TidyWindow.Next.Desktop;

public sealed partial class SettingsView : UserControl
{
    /// <summary>Asks the window to open the update pop-up (an update is available or downloading).</summary>
    public event EventHandler? OpenUpdatesRequested;

    public SettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadLogo();
    }

    /// <summary>The app's logo in the About card. Missing art must never stop the page from opening.</summary>
    private void LoadLogo()
    {
        if (AppLogo.Source is not null) return;
        try
        {
            var logo = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Brand", "logo-64.png");
            if (File.Exists(logo)) AppLogo.Source = new BitmapImage(new Uri(logo)) { DecodePixelWidth = 48, DecodePixelType = DecodePixelType.Logical };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or UriFormatException or COMException) { }
    }

    private void UpdateActionClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        if (model.SettingsUpdateOpensDialog) OpenUpdatesRequested?.Invoke(this, EventArgs.Empty);
        else _ = model.CheckAsync();
    }

    private void RetryReleasesClick(object sender, RoutedEventArgs e) => _ = Model?.CheckAsync();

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

    // Set while the code itself moves the switch (back to Off after a "no"), so that move is not taken for the person's.
    private bool suppressElevateToggle;

    private async void ElevateAtLaunchToggled(object sender, RoutedEventArgs e)
    {
        if (suppressElevateToggle || sender is not ToggleSwitch toggle || Model is not { } model) return;
        var wanted = toggle.IsOn;
        if (wanted == model.ElevateAtLaunch) return;
        if (!wanted)
        {
            // Turning protection back on needs no warning.
            model.DisableElevateAtLaunch();
            return;
        }
        var dialog = new ElevationWarningDialog();
        dialog.Prepare(XamlRoot);
        await dialog.ShowGatedAsync();
        if (!dialog.Confirmed)
        {
            SetToggle(toggle, false);
            return;
        }
        await model.EnableElevateAtLaunchAsync();
        // Saving can fail, which leaves it off.
        if (!model.ElevateAtLaunch) SetToggle(toggle, false);
    }

    private void SetToggle(ToggleSwitch toggle, bool on)
    {
        suppressElevateToggle = true;
        try { toggle.IsOn = on; }
        finally { suppressElevateToggle = false; }
    }

    private void ElevateNowClick(object sender, RoutedEventArgs e) => _ = Model?.ElevateNowAsync();

    private void DropElevationClick(object sender, RoutedEventArgs e) => Model?.DropElevationNow();
    private void ReleaseToggled(object sender, RoutedEventArgs e)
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
