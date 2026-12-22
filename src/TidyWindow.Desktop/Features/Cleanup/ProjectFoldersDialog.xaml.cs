using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>One line of the "What it can find" list: an ecosystem and the build folders it is matched by.</summary>
public sealed record SupportedCache(string Name, string Folders);

/// <summary>
/// The person's own code folders for Cleanup: how detection stays safe, the folders added (each can be taken off again, which only stops scanning), and what can be found.
/// Same look as the cleanup details popup. The page scans again on its own when the list changed by the time this closes.
/// </summary>
public sealed partial class ProjectFoldersDialog : ContentDialog
{
    private const double MaxDialogWidth = 540;

    /// <summary>Kept in step with <see cref="ProjectArtifactRules"/>: only these are ever matched.</summary>
    public static IReadOnlyList<SupportedCache> Supported =>
    [
        new("Rust", "target"),
        new(".NET", "bin, obj"),
        new("Node.js", "node_modules; .next, .nuxt, .svelte-kit, .astro, .turbo, .parcel-cache, .vite, .angular\\cache, .nx\\cache"),
        new("C / C++ (CMake)", L.Get("cleanup.out_of_source_build_folders_build_out")),
        new("Gradle and Maven", ".gradle, build; target"),
        new("Dart and Flutter", ".dart_tool, build"),
        new("Python", ".pytest_cache, .mypy_cache, .ruff_cache, __pycache__, .tox, .nox (never .venv)"),
        new("Zig", ".zig-cache, zig-out"),
        new("Unity, Unreal, Godot", "Library, Temp, Obj; Intermediate, DerivedDataCache; .godot"),
        new(L.Get("cleanup.tagged_caches"), L.Get("cleanup.any_folder_its_own_tool_marked_with_a"))
    ];

    private readonly CleanupViewModel model;
    private readonly HashSet<string> before;
    private XamlRoot? watchedRoot;

    /// <summary>The list is not the one the dialog opened with.</summary>
    public bool FoldersChanged => !before.SetEquals(model.ProjectFolders);

    public ProjectFoldersDialog(CleanupViewModel model)
    {
        InitializeComponent();
        this.model = model;
        before = new HashSet<string>(model.ProjectFolders, StringComparer.OrdinalIgnoreCase);
        DataContext = model;
        SupportedList.ItemsSource = Supported;
        model.ProjectFolders.CollectionChanged += FoldersCollectionChanged;
        UpdateState();
        // Listening starts when it is actually shown: the window's dialog gate can turn it away, and then Closed never comes.
        Opened += DialogOpened;
        Closed += DialogClosed;
    }

    /// <summary>Binds the dialog to the window root, sizes it to the available space, and applies the active theme before showing.</summary>
    public void Prepare(XamlRoot? root)
    {
        if (root is not null)
        {
            XamlRoot = root;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
    }

    private void DialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        ThemeEngine.Changed += ThemeChanged;
        if (XamlRoot is { } root)
        {
            watchedRoot = root;
            root.Changed += RootChanged;
            ApplySize(root.Size);
        }
        DialogChrome.ApplyTheme(this, ThemeEngine.Current, flip: false);
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        ThemeEngine.Changed -= ThemeChanged;
        model.ProjectFolders.CollectionChanged -= FoldersCollectionChanged;
        if (watchedRoot is not null) { watchedRoot.Changed -= RootChanged; watchedRoot = null; }
        Opened -= DialogOpened;
        Closed -= DialogClosed;
        // The page's model outlives this dialog; letting go of it drops the bindings' handlers on it too.
        DataContext = null;
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplySize(sender.Size);
    private void ThemeChanged(AppTheme theme) => DialogChrome.ApplyTheme(this, theme, flip: true);

    private void ApplySize(Windows.Foundation.Size available)
    {
        var size = FixText.DialogSizeFor(available.Width, available.Height);
        var width = Math.Min(size.MaxWidth, MaxDialogWidth);
        DialogRoot.Width = width;
        BodyPanel.MaxHeight = size.BodyHeight;
        DialogChrome.Fit(this, width, size.MaxHeight);
    }

    private void FoldersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateState();

    /// <summary>Shows the list or the empty state, the count, and the hint that closing scans again.</summary>
    private void UpdateState()
    {
        var any = model.HasProjectFolders;
        EmptyState.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        FolderPanel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        RemoveNote.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = any ? L.Format("cleanup.folders_3", ("count", model.ProjectFolders.Count)) : L.Get("cleanup.folders");
        ScanHint.Visibility = FoldersChanged ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A sentence saying why a folder was not added, shown beside the list; null clears it.</summary>
    private void ShowNotice(string? text)
    {
        NoticeText.Text = text ?? "";
        NoticeBorder.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void AddClick(object sender, RoutedEventArgs e)
    {
        AddButton.IsEnabled = false;
        try { ShowNotice(await model.AddProjectFolderAsync()); }
        finally { AddButton.IsEnabled = model.CanManageProjectFolders; }
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not string path) return;
        model.RemoveProjectFolder(path);
        ShowNotice(null);
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Hide();

    private void SupportedToggleClick(object sender, RoutedEventArgs e)
    {
        var open = SupportedPanel.Visibility != Visibility.Visible;
        SupportedPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        FixIcon.SetKind(SupportedChevron, open ? "ChevronUp" : "ChevronDown");
    }

    private void EscapeInvoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Hide();
    }
}
