using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TidyWindow.Next.Core;
using Windows.System;

namespace TidyWindow.Next.Desktop;

/// <summary>The Installed page's questions about updates: whether an unsigned app's source is trusted, where an app comes from, and what a new version changed.</summary>
public sealed partial class MainWindow
{
    private static TextBlock Paragraph(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left };

    /// <summary>
    /// Asks once about the apps among <paramref name="rows"/> that are not signed, before anything of theirs is downloaded: only the person can say whether they trust where those come from.
    /// </summary>
    /// <returns>The rows to update, or null when the person backed out.</returns>
    private async Task<IReadOnlyList<InstalledRow>?> ApproveReleasesAsync(IReadOnlyList<InstalledRow> rows)
    {
        var unsigned = rows.Where(x => x.Package.NeedsReleaseApproval).ToArray();
        if (unsigned.Length == 0) return rows;
        var alone = rows.Count == 1;
        var sources = new StackPanel { Spacing = 8 };
        foreach (var row in unsigned)
            sources.Children.Add(new StackPanel { Spacing = 2, Children =
            {
                new TextBlock { Text = L.Format("installed.app_and_version", ("name", row.Name), ("version", row.Package.ExternalVersion)), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = row.Package.Release!.SourceName + "\n" + row.Package.Release.AssetName, Style = (Style)Application.Current.Resources["Muted"], TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            } });
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
            Title = alone ? L.Format("installed.trust_where_comes_from", ("name", unsigned[0].Name)) : L.Plural("installed.apps_are_not_signed", unsigned.Length),
            Content = new StackPanel { Spacing = 14, MaxWidth = 460, Children = { Paragraph(L.Get("installed.not_signed_explained")), new ScrollViewer { MaxHeight = 240, Content = sources } } },
            PrimaryButtonText = L.Get("installed.trust_and_update"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Close
        };
        // With other apps in the batch, leaving these out is a third answer.
        if (rows.Count > unsigned.Length) dialog.SecondaryButtonText = L.Get("installed.update_the_others");
        switch (await ShowDialogAsync(dialog))
        {
            case ContentDialogResult.Primary: installations.Approve(unsigned); return rows;
            case ContentDialogResult.Secondary: return [.. rows.Except(unsigned)];
            default: return null;
        }
    }

    private void UpdateRows(Func<IReadOnlyList<InstalledRow>> choose) => Run(async () =>
    {
        var rows = choose();
        if (rows.Count > 0 && await ApproveReleasesAsync(rows) is { } approved) installations.QueueUpdates(approved);
    }, "queueing the updates");

    /// <summary>Asks which GitHub repository an app comes from. The answer is looked up before it is kept, so a typing mistake or a repository without releases is seen at once.</summary>
    private async Task AskForSourceAsync(InstalledRow row)
    {
        var current = installations.Choices.Find(row.Package)?.Repository;
        var known = current ?? (VendorUpdateCheck.Repository(row.Package.UpdateUrl) is { } linked ? $"{linked.Owner}/{linked.Repo}" : null);
        var address = new TextBox { PlaceholderText = "https://github.com/owner/repository", Text = known is null ? "" : "https://github.com/" + known, MaxLength = 300 };
        AutomationProperties.SetName(address, L.Get("installed.github_address"));
        var answer = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["Muted"], MinHeight = 40 };
        AutomationProperties.SetLiveSetting(answer, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Format("installed.where_does_come_from", ("name", row.Name)),
            Content = new StackPanel { Spacing = 12, Width = 440, Children = { Paragraph(L.Get("installed.update_source_explained")), address, answer } },
            PrimaryButtonText = L.Get("installed.save_source"), CloseButtonText = L.Get("common.cancel"), DefaultButton = ContentDialogButton.Primary
        };
        if (current is not null) dialog.SecondaryButtonText = L.Get("installed.remove_source");
        using var closing = new CancellationTokenSource();
        dialog.Closed += (_, _) => closing.Cancel();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            // Stays open unless the repository was found.
            args.Cancel = true;
            dialog.IsPrimaryButtonEnabled = address.IsEnabled = false;
            answer.Text = L.Get("installed.looking_at_github");
            try
            {
                var (saved, message) = await installations.SetSourceAsync(row, address.Text, closing.Token);
                answer.Text = message;
                args.Cancel = !saved;
            }
            catch (OperationCanceledException) { }
            finally { dialog.IsPrimaryButtonEnabled = address.IsEnabled = true; deferral.Complete(); }
        };
        switch (await ShowDialogAsync(dialog))
        {
            case ContentDialogResult.Secondary: installations.RemoveSource(row); break;
            case ContentDialogResult.Primary: break;
            default: return;
        }
        await installations.RefreshAsync();
    }

    /// <summary>Shows what the offered version changed. The dialog opens at once and fills in when the notes arrive.</summary>
    private async Task ShowReleaseNotesAsync(InstalledRow row)
    {
        var package = row.Package;
        var notes = new MarkdownView { Visibility = Visibility.Collapsed };
        notes.LinkFailed += (address, _) => log.Write(ActivityLevel.Info, ActivityArea.Install, "The link could not be opened", address);
        var status = new TextBlock { Text = L.Get("installed.loading_release_notes"), TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["Muted"] };
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.Format("installed.whats_new_in", ("name", UpdateChoices.PlainName(row.Name)), ("version", UpdateChoices.Offered(package) ?? package.Version)),
            Content = new ScrollViewer { MaxHeight = 420, Width = 460, Padding = new Thickness(0, 0, 14, 0), Content = new StackPanel { Spacing = 10, Children = { status, notes } } },
            CloseButtonText = L.Get("common.close"), DefaultButton = ContentDialogButton.Close
        };
        Uri? page = null;
        using var closing = new CancellationTokenSource();
        dialog.Closed += (_, _) => closing.Cancel();
        async Task FillAsync()
        {
            try
            {
                var found = await installations.FindReleaseNotesAsync(package, closing.Token);
                if (closing.IsCancellationRequested) return;
                if (found?.PageUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out page)) dialog.PrimaryButtonText = L.Get("installed.open_release_page");
                if (found?.Markdown is { } markdown) { notes.Markdown = markdown; notes.Visibility = Visibility.Visible; status.Visibility = Visibility.Collapsed; }
                else status.Text = page is null ? L.Get("installed.no_release_notes") : L.Get("installed.release_notes_are_on_the_page");
            }
            catch (OperationCanceledException) { if (!closing.IsCancellationRequested) status.Text = L.Get("installed.release_notes_could_not_be_read"); }
            catch (HttpRequestException) { status.Text = L.Get("installed.release_notes_could_not_be_read"); }
        }
        var filling = FillAsync();
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && page is { Scheme: "http" or "https" }) await Launcher.LaunchUriAsync(page);
        await filling;
    }
}
