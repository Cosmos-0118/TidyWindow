using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>Asks for a name and which sections to write before a profile is saved. The file itself is picked afterwards.</summary>
public sealed partial class ProfileExportDialog : ContentDialog
{
    public ProfileExportDialog(ProfileExportModel model)
    {
        InitializeComponent();
        DataContext = model;
    }
}
