using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

public sealed partial class SettingsView : UserControl
{
    /// <summary>Asks the window to open the update pop-up (an update is available or downloading).</summary>
    public event EventHandler? OpenUpdatesRequested;

    public SettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadLogo();
        LanguageSection.DataContext = language = new LanguageViewModel();
        // The language event is static, so it is followed only while the page is on screen.
        LanguageSection.Loaded += (_, _) => { LocalizationEngine.Changed -= LanguageChanged; LocalizationEngine.Changed += LanguageChanged; LanguageChanged(null, EventArgs.Empty); };
        LanguageSection.Unloaded += (_, _) => LocalizationEngine.Changed -= LanguageChanged;
    }

    private readonly LanguageViewModel language;
    // Set while the list is rebuilt, so that the selection moving is not taken for the person's choice.
    private bool refreshingLanguage;

    private void LanguageChanged(object? sender, EventArgs e)
    {
        refreshingLanguage = true;
        try
        {
            language.Refresh();
            // Set here rather than bound: the selection has to be given after the list, and a binding refresh promises no order.
            LanguagePicker.ItemsSource = language.Choices;
            LanguagePicker.SelectedItem = language.Selected;
            Translators.Show(language.Authors, language.Attribution);
        }
        finally { refreshingLanguage = false; }
    }

    private void FollowLanguageToggled(object sender, RoutedEventArgs e)
    {
        if (!refreshingLanguage && sender is ToggleSwitch toggle) language.SetFollowSystem(toggle.IsOn);
    }

    private void LanguagePicked(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingLanguage && sender is ComboBox { SelectedItem: LanguageChoice choice }) language.Pick(choice);
    }

    private void OpenLocalesClick(object sender, RoutedEventArgs e) => language.OpenFolder();
    private void ReloadLocalesClick(object sender, RoutedEventArgs e) => language.Reload();

    private async void ImportLocaleClick(object sender, RoutedEventArgs e)
    {
        if (MainWindow.Open is not { } window) return;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".json");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, window.Handle);
            if (await picker.PickSingleFileAsync() is { } file) language.Import(file.Path);
        }
        catch (COMException ex) { window.ReportPickerFailure(ex); }
    }

    private async void ExportLocaleClick(object sender, RoutedEventArgs e)
    {
        if (MainWindow.Open is not { } window) return;
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = "xx", SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary };
            picker.FileTypeChoices.Add("JSON", [".json"]);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, window.Handle);
            if (await picker.PickSaveFileAsync() is { } file) language.Export(file.Path);
        }
        catch (COMException ex) { window.ReportPickerFailure(ex); }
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
            if (!await Launcher.LaunchUriAsync(uri)) throw new IOException(L.Get("settings.the_browser_could_not_open_this_link"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or UriFormatException or ArgumentException)
        {
            Model?.Report(L.Get("settings.the_link_could_not_be_opened"), ex.Message, "The link could not be opened");
        }
    }
}
