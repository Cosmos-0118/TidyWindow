using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>The Logs page: a filter bar over a list of <see cref="LogRowCard"/>s. It is built the first time the page is opened.</summary>
public sealed partial class LogsView : UserControl
{
    private LogsViewModel? attached;
    private bool syncing;

    /// <summary>The person asked to delete every saved entry. The window asks first, because it owns the dialog gate.</summary>
    public event EventHandler? ClearRequested;
    /// <summary>The person asked to open the folder the log files are in.</summary>
    public event EventHandler? OpenFolderRequested;

    public LogsView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as LogsViewModel);
    }

    private LogsViewModel? Model => DataContext as LogsViewModel;

    // The filter controls show the model's filter, which something else (a failed app's badge) may have set before this page existed.
    private void Attach(LogsViewModel? model)
    {
        if (ReferenceEquals(attached, model)) return;
        if (attached is not null) attached.PropertyChanged -= ModelChanged;
        attached = model;
        if (model is null) return;
        model.PropertyChanged += ModelChanged;
        SyncFilterControls(model.Filter);
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LogsViewModel.Filter) && attached is not null) SyncFilterControls(attached.Filter);
    }

    private void SyncFilterControls(ActivityFilter filter)
    {
        syncing = true;
        try
        {
            if (LogSearch.Text != filter.Text) LogSearch.Text = filter.Text;
            LogLevelFilter.SelectedIndex = filter.MinLevel >= ActivityLevel.Error ? 2 : filter.MinLevel >= ActivityLevel.Warning ? 1 : 0;
            LogAreaFilter.SelectedIndex = filter.Area switch { ActivityArea.Managers => 1, ActivityArea.Search => 2, ActivityArea.Install => 3, ActivityArea.App => 4, _ => 0 };
        }
        finally { syncing = false; }
    }

    private void ApplyLogFilter()
    {
        if (syncing || Model is not { } model) return;
        ActivityArea? area = LogAreaFilter.SelectedIndex switch { 1 => ActivityArea.Managers, 2 => ActivityArea.Search, 3 => ActivityArea.Install, 4 => ActivityArea.App, _ => null };
        var level = LogLevelFilter.SelectedIndex switch { 1 => ActivityLevel.Warning, 2 => ActivityLevel.Error, _ => ActivityLevel.Info };
        var filter = new ActivityFilter(level, area, LogSearch.Text);
        // The controls catch up with a filter set from elsewhere after the fact (typed text is reported late): nothing to apply then.
        if (filter == model.Filter) return;
        model.SetFilter(filter);
    }

    private void LogFilterChanged(object sender, SelectionChangedEventArgs e) => ApplyLogFilter();
    private void LogFilterTextChanged(object sender, TextChangedEventArgs e) => ApplyLogFilter();

    /// <summary>Lays the filter bar and the header buttons out for the window's width: narrow windows stack the filters and drop the button labels.</summary>
    public void SetWindowWidth(double width)
    {
        var wrap = width < 640;
        Grid.SetColumnSpan(LogSearch, wrap ? 2 : 1);
        Grid.SetRow(LogSelects, wrap ? 1 : 0);
        Grid.SetColumn(LogSelects, wrap ? 0 : 1);
        Grid.SetColumnSpan(LogSelects, wrap ? 2 : 1);
        LogSelectColumn.Width = new GridLength(wrap ? 0 : 320);
        CopyLogsLabel.Visibility = OpenLogsLabel.Visibility = ClearLogsLabel.Visibility = width < 760 ? Visibility.Collapsed : Visibility.Visible;
    }

    // A card is handed its entry as it is realized and given it back as it is recycled; nothing else tells it which entry it shows.
    private void EntryRealized(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer?.ContentTemplateRoot is not LogRowCard card) return;
        if (args.InRecycleQueue) card.Unbind();
        else if (args.Item is LogRow row) card.Bind(row);
    }

    internal static bool TryCopy(string text)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return false; }
    }

    private void CopyLogsClick(object sender, RoutedEventArgs e) => MainWindow.Open?.Run(async () =>
    {
        if (Model is not { } model || model.Rows.Count == 0) return;
        var ok = TryCopy(ActivityLog.Format(model.Visible));
        CopyLogsLabel.Text = ok ? L.Get("common.copied") : L.Get("logs.clipboard_busy");
        await Task.Delay(1500);
        CopyLogsLabel.Text = L.Get("common.copy");
    }, "copying the log");

    private void OpenLogsFolderClick(object sender, RoutedEventArgs e) => OpenFolderRequested?.Invoke(this, EventArgs.Empty);
    private void ClearLogsClick(object sender, RoutedEventArgs e) => ClearRequested?.Invoke(this, EventArgs.Empty);
}
