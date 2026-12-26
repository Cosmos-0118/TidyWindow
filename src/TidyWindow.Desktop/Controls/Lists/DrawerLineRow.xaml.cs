using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TidyWindow.Next.Desktop;

/// <summary>One <see cref="DrawerLine"/> on screen: its icon, a bold lead when it has one, and the rest of the sentence.</summary>
public sealed partial class DrawerLineRow : UserControl
{
    public DrawerLineRow(DrawerLine line, string words, double inset, double iconWidth, double gap)
    {
        InitializeComponent();
        Layout.Padding = new Thickness(inset, 0, 0, 0);
        Layout.ColumnSpacing = gap;
        IconColumn.Width = new GridLength(iconWidth);
        if (line.Left is { } left) DrawRing(left, line.Tone == DrawerTone.Warn); else Draw(Glyph, line.Icon, line.Tone);
        var (lead, rest) = DrawerLine.Split(words);
        // A sentence without a lead is itself the thing to read, so it gets the ink colour.
        Lead.Text = lead;
        (Plain.Text, Rest.Text) = lead.Length > 0 ? ("", rest) : (rest, "");
        if (line.Code) { Rest.FontFamily = (FontFamily)Application.Current.Resources["MonoFont"]; Rest.FontSize = 12; }
        AutomationProperties.SetName(Words, lead + rest);
    }

    private void DrawRing(double left, bool last)
    {
        IconBox.Visibility = Visibility.Collapsed;
        Ring.Visibility = Visibility.Visible;
        var arc = last ? LastArc : LeftArc;
        LeftArc.Visibility = last ? Visibility.Collapsed : Visibility.Visible;
        LastArc.Visibility = last ? Visibility.Visible : Visibility.Collapsed;
        // Dashes are measured in stroke widths along the middle of the stroke: one dash for what is left, then a gap longer than the circle.
        var around = Math.PI * (Ring.Width - arc.StrokeThickness) / arc.StrokeThickness;
        if (left <= 0) arc.Visibility = Visibility.Collapsed;
        else if (left < 1) arc.StrokeDashArray = [around * left, around * 2];
    }

    /// <summary>Puts a named icon in the colour of its tone on a path. The Fixes set is looked in first, then Storage's.</summary>
    internal static void Draw(Path glyph, string icon, DrawerTone tone)
    {
        glyph.Style = (Style)Application.Current.Resources[tone switch { DrawerTone.Good => "GoodStroke", DrawerTone.Warn => "WarnStroke", DrawerTone.Bad => "ErrorStroke", _ => "NeutralStroke" }];
        if (FixIconPaths.All.ContainsKey(icon)) FixIcon.SetKind(glyph, icon); else StorageIcon.SetKind(glyph, icon);
    }
}
