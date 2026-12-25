using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed partial class MainWindow
{
    private string overviewTab = "Managers";

    // Bindings and Loc keys follow a new language by themselves. These are the words this window put in place with code.
    private void LanguageChanged(object? sender, EventArgs e)
    {
        ApplyDirection();
        ShowOverviewInfo(overviewTab);
        scoutResetting = true;
        try
        {
            FillScoutChoices(ScoutType, ScoutChoices.Types.Select(x => x.Label));
            FillScoutChoices(ScoutModified, ScoutChoices.Modified.Select(x => x.Label));
            FillScoutChoices(ScoutSize, ScoutChoices.Sizes.Select(x => x.Label));
            FillScoutChoices(ScoutSort, ScoutChoices.Sorts.Select(x => x.Label));
        }
        finally { scoutResetting = false; }
    }

    /// <summary>
    /// Mirrors the whole window content for a right-to-left language. WinUI mirrors the subtree, including composition clips and offsets
    /// (the sidebar reveal, the orb menu, the treemap), so their maths stays in left-to-right terms. The system caption buttons do not move,
    /// so the title bar's wide padding, which keeps clear of them, goes to the logical start to stay on the physical right.
    /// </summary>
    private void ApplyDirection()
    {
        var direction = DialogChrome.Direction;
        Root.FlowDirection = direction;
        TitleBar.Padding = direction == Microsoft.UI.Xaml.FlowDirection.RightToLeft
            ? new Microsoft.UI.Xaml.Thickness(CaptionButtonsWidth, 0, TitleBarStartPadding, 0)
            : new Microsoft.UI.Xaml.Thickness(TitleBarStartPadding, 0, CaptionButtonsWidth, 0);
        if (openDialog is { } dialog) DialogChrome.ApplyDirection(dialog);
    }

    private const double TitleBarStartPadding = 10, CaptionButtonsWidth = 140;

    private static void FillScoutChoices(Microsoft.UI.Xaml.Controls.ComboBox box, IEnumerable<string> labels)
    {
        var chosen = Math.Max(0, box.SelectedIndex);
        box.ItemsSource = labels.ToArray();
        box.SelectedIndex = chosen;
    }
}
