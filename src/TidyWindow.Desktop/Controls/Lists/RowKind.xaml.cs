using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>What kind of thing a row is: a word or two, with a line icon if it has one, in a column of its own at the right. In a narrow row only the icon is left, and the words are its tooltip; without an icon nothing is.</summary>
public sealed partial class RowKind : UserControl
{
    private const double LaneWidth = 160;
    private bool wide = true;

    public RowKind()
    {
        InitializeComponent();
        Width = LaneWidth;
        RowLane.Follow(this, now => { wide = now; Apply(); });
    }

    /// <summary>A name in <see cref="FixIconPaths"/>, or empty for words alone.</summary>
    public string Icon { get => (string)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(string), typeof(RowKind),
        new PropertyMetadata("", (sender, e) => { FixIcon.SetKind(((RowKind)sender).Mark, e.NewValue as string ?? ""); ((RowKind)sender).Apply(); }));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(RowKind),
        new PropertyMetadata("", (sender, _) => ((RowKind)sender).Apply()));

    private void Apply()
    {
        var text = Text ?? "";
        var hasIcon = !string.IsNullOrEmpty(Icon);
        Root.Visibility = wide || hasIcon ? Visibility.Visible : Visibility.Collapsed;
        MarkBox.Visibility = hasIcon ? Visibility.Visible : Visibility.Collapsed;
        Width = wide ? LaneWidth : double.NaN;
        Label.Text = text;
        Label.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        Root.ColumnSpacing = wide && hasIcon ? 8 : 0;
        ToolTipService.SetToolTip(Root, wide || text.Length == 0 ? null : text);
        AutomationProperties.SetName(this, text);
    }
}
