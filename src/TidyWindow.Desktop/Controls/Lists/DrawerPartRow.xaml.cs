using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TidyWindow.Next.Core;
using Windows.ApplicationModel.DataTransfer;

namespace TidyWindow.Next.Desktop;

/// <summary>One <see cref="DrawerPart"/> on screen. Pointing at it, or tabbing to its copy button, shows where the thing lives in place of what kind of thing it is.</summary>
public sealed partial class DrawerPartRow : UserControl
{
    /// <summary>Under this width a path beside the name would wrap and push the rows below it around, so it goes in the tooltip instead.</summary>
    private const double PathWidth = 620;
    private const string Gap = "   ";

    private readonly DrawerPart part;
    private bool hover, focus;

    public DrawerPartRow(DrawerPart part, double inset, double iconWidth, double gap)
    {
        InitializeComponent();
        this.part = part;
        Layout.Padding = new Thickness(inset, 5, 18, 5);
        Layout.ColumnSpacing = gap;
        IconColumn.Width = new GridLength(iconWidth);
        DrawerLineRow.Draw(Glyph, part.Icon, part.Tone);
        NameRun.Text = part.Name;
        AutomationProperties.SetName(Root, part.AutomationName);

        if (part.Copy.Length > 0)
        {
            CopyButton.Visibility = Visibility.Visible;
            Loc.SetToolTip(CopyButton, "common.copy");
            AutomationProperties.SetName(CopyButton, L.Format("drawer.copy_name", ("name", part.Name)));
        }
        if (part.Before.Length > 0)
        {
            Change.Visibility = Visibility.Visible;
            BeforeText.Text = part.Before;
            ValueText.MinWidth = 52;
            Show(ValueText, part.State);
        }
        else Show(part.Good ? GoodText : StateText, part.State);
        SizeChanged += (_, _) => Apply();
        Apply();
    }

    private static void Show(TextBlock block, string text)
    {
        block.Text = text;
        block.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Apply()
    {
        var active = hover || focus;
        var room = ActualWidth >= PathWidth;
        var aside = active && room && part.Where.Length > 0 ? part.Where : part.Kind;
        Aside.Text = aside.Length > 0 ? Gap + aside : "";
        ToolTipService.SetToolTip(Words, !room && part.Where.Length > 0 ? part.Where : null);
        Wash.Opacity = active ? 1 : 0;
        CopyButton.Opacity = active ? 1 : 0;
    }

    private void Entered(object sender, PointerRoutedEventArgs e) { hover = true; Apply(); }

    private void Exited(object sender, PointerRoutedEventArgs e) { hover = false; FixIcon.SetKind(CopyGlyph, "Copy"); Apply(); }

    private void Focused(object sender, RoutedEventArgs e) { focus = CopyButton.FocusState == FocusState.Keyboard; Apply(); }

    private void Unfocused(object sender, RoutedEventArgs e) { focus = false; Apply(); }

    private void CopyClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(part.Copy);
            Clipboard.SetContent(package);
            // The check stays until the pointer leaves, so it is clear the press did something.
            FixIcon.SetKind(CopyGlyph, "Check");
        }
        catch (COMException) { /* Another program has the clipboard for a moment; copying again works. */ }
    }
}
