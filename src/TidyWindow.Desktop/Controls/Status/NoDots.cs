using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace TidyWindow.Next.Desktop;
using TidyWindow.Next.Core;

/// <summary>
/// Fills the slot of a row that has no "more" button with three faint dots, where <see cref="MoreDots"/> would be.
/// Hovering them brightens the dots and gives them a quick shake of the head, and the tooltip is a different
/// line each time. The dots are decoration: they do nothing when clicked, and stay still when OS animations are off.
/// </summary>
public sealed class NoDots : UserControl
{
    private static string[] Lines =>
    [
        L.Get("control.three_dots_mean_theres_more_this_app_said"),
        L.Get("control.no_store_page_no_website_no_updater_this"),
        L.Get("control.dot_dot_dot_and_then_nothing_an_awkward"),
        L.Get("control.click_for_more_options_there_are_none"),
        L.Get("control.an_ellipsis_promises_more_to_come_this"),
        L.Get("control.no_overflow_menu_here_nothing_overflowed"),
        L.Get("control.if_this_had_a_menu_it_would_say_nothing"),
        L.Get("control.these_dots_only_show_up_when_theres"),
        L.Get("control.to_be_continued_would_be_here_but_this"),
        L.Get("control.the_dots_are_not_hidden_they_were_never")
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
