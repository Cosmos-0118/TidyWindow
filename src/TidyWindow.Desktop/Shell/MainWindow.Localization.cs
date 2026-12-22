using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

public sealed partial class MainWindow
{
    private string overviewTab = "Managers";

    // Bindings and Loc keys follow a new language by themselves. These are the words this window put in place with code.
    private void LanguageChanged(object? sender, EventArgs e)
    {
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

    private static void FillScoutChoices(Microsoft.UI.Xaml.Controls.ComboBox box, IEnumerable<string> labels)
    {
        var chosen = Math.Max(0, box.SelectedIndex);
        box.ItemsSource = labels.ToArray();
        box.SelectedIndex = chosen;
    }
}
