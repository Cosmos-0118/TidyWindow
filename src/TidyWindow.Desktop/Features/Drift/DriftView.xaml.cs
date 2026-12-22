using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

public sealed partial class DriftView : UserControl
{
    private static readonly Vector3 Rise = new(0, 10, 0);
    private DriftViewModel? watched;
    private bool spinning;

    public DriftView()
    {
        InitializeComponent();
        Reveal(DriftedCard);
        Reveal(EmptyCard);
        Reveal(CheckingCard);
        DataContextChanged += (_, _) => Watch(DataContext as DriftViewModel);
        Unloaded += (_, _) => Spin(false);
    }

    private DriftViewModel? Model => DataContext as DriftViewModel;

    private static void Reveal(UIElement element) =>
        element.RegisterPropertyChangedCallback(VisibilityProperty, (changed, _) =>
        {
            var target = (UIElement)changed;
            if (target.Visibility == Visibility.Visible) HealthMotion.Enter(target, Rise, default, 220);
        });

    private void Watch(DriftViewModel? model)
    {
        if (ReferenceEquals(model, watched)) return;
        if (watched is not null) watched.PropertyChanged -= ModelChanged;
        watched = model;
        if (model is not null) model.PropertyChanged += ModelChanged;
        Spin(model is { IsChecking: true });
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DriftViewModel.IsChecking)) Spin(watched is { IsChecking: true });
    }

    private void Spin(bool on)
    {
        if (on == spinning) return;
        spinning = on;
        if (on) HealthMotion.Spin(CheckGlyph); else HealthMotion.StopSpin(CheckGlyph);
    }

    private static void Run(Func<Task> work, string doing) => MainWindow.Open?.Run(work, doing);

    private void CheckClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(model.CheckAsync, "checking for drift"); }
    private void ExportClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(model.ExportAsync, "exporting a profile"); }
    private void ImportClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(model.ImportAsync, "importing a profile"); }
    private void ReapplyAllClick(object sender, RoutedEventArgs e) { if (Model is { } model) Run(model.ReapplyAllAsync, "putting your changes back"); }
    // The popup sits outside the page's tree, so it is handed the page's data context each time it opens.
    private void NoteFlyoutOpening(object? sender, object e) => NotePanel.DataContext = DataContext;
    private void AcknowledgeClick(object sender, RoutedEventArgs e) => Model?.AcknowledgeUpdate();

    private void ReapplyClick(object sender, RoutedEventArgs e)
    { if (Model is { } model && sender is FrameworkElement { DataContext: DriftRow row }) Run(() => model.ReapplyAsync(row), "putting that back"); }

    private void DismissClick(object sender, RoutedEventArgs e)
    { if (Model is { } model && sender is FrameworkElement { DataContext: DriftRow row }) Run(() => model.DismissAsync(row), "accepting Windows' version"); }
}
