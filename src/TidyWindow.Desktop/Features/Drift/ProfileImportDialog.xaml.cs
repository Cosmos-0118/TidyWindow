using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>Shows what a profile would do on this PC, grouped by section, before anything is changed, and lets the person choose which sections to apply.</summary>
public sealed partial class ProfileImportDialog : ContentDialog
{
    public ProfileImportDialog(ProfileImportModel model)
    {
        InitializeComponent();
        DataContext = model;
    }
}
