using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Fills the slot of a row that has no "more" button with three faint dots, where <see cref="MoreDots"/> would be.
/// Hovering them brightens the dots and gives them a quick shake of the head, and the tooltip is a different
/// line each time. The dots are decoration: they do nothing when clicked, and stay still when OS animations are off.
/// </summary>
public sealed class NoDots : UserControl
{
    private static readonly string[] Lines =
    [
        "Three dots mean \"there's more\". This app said everything it had to say.",
        "No store page, no website, no updater. This app does not want to be found.",
        "Dot dot dot... and then nothing. An awkward silence, in UI form.",
        "Click for more options: there are none. Enjoy the mystery.",
        "An ellipsis promises more to come. This row is not that kind of row.",
        "No overflow menu here. Nothing overflowed. A very tidy app.",
        "If this had a menu, it would say \"Nothing\" in a very nice font.",
        "These dots only show up when there's somewhere to update or find the app. Here: nowhere. Suspicious.",
        "\"To be continued...\" would be here, but this row has no sequel.",
        "The dots are not hidden. They were never here. Please stop looking behind the Uninstall button."
    ];

    private const double Resting = 0.16, Awake = 0.65;
    private static int last = -1;
    private readonly StackPanel dots;
    private readonly TranslateTransform shift = new();
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private Storyboard? shake;

    public NoDots()
    {
        IsTabStop = false;
        Width = 32;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = Resting, RenderTransform = shift };
        for (var i = 0; i < 3; i++) dots.Children.Add(new TextBlock { Text = "•", FontSize = 14 });

        // A transparent backdrop so the whole slot, not only the dots, answers to the pointer.
        Content = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { dots } };

        PointerEntered += Entered;
        PointerExited += (_, _) => dots.Opacity = Resting;
        Unloaded += (_, _) => Settle();
    }

    private void Entered(object sender, PointerRoutedEventArgs e)
    {
        ToolTipService.SetToolTip(this, NextLine());
        dots.Opacity = Awake;
        Shake();
    }

    private static string NextLine()
    {
        int next;
        do next = Random.Shared.Next(Lines.Length); while (next == last && Lines.Length > 1);
        last = next;
        return Lines[next];
    }

    /// <summary>A quick "no" with the head. A shake already running is left to finish.</summary>
    private void Shake()
    {
        if (!animate || shake is not null) return;

        var no = new DoubleAnimationUsingKeyFrames();
        foreach (var (ms, value) in new (int, double)[] { (0, 0), (70, -4), (150, 4), (220, -3), (290, 3), (360, -1), (420, 0) })
            no.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(ms), Value = value });
        Storyboard.SetTarget(no, shift);
        Storyboard.SetTargetProperty(no, "X");

        var board = new Storyboard { Children = { no } };
        board.Completed += (_, _) => { if (ReferenceEquals(shake, board)) shake = null; };
        shake = board;
        board.Begin();
    }

    private void Settle()
    {
        shake?.Stop();
        shake = null;
        shift.X = 0;
    }
}
