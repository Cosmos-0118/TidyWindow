using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The three dots of a row's "more" button. Hovering the button sends one quick wave through them, left to right,
/// and each dot settles with a small rebound. The dots only move on a hover, never on their own, and stay still
/// when OS animations are off. Rows without the button get <see cref="NoDots"/> in the same slot.
/// </summary>
public sealed class MoreDots : UserControl
{
    private readonly TranslateTransform[] moves = [new(), new(), new()];
    private readonly bool animate = SystemUi.AnimationsEnabled;
    private Storyboard? wave;

    public MoreDots()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var move in moves)
            row.Children.Add(new TextBlock { Text = "•", FontSize = 14, RenderTransform = move });
        Content = row;
        Unloaded += (_, _) => Settle();
    }

    /// <summary>One wave through the dots. A wave already running is left to finish.</summary>
    public void Wave()
    {
        if (!animate || wave is not null) return;

        var board = new Storyboard();
        for (var i = 0; i < moves.Length; i++)
        {
            var hop = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(i * 70) };
            hop.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(120), Value = -5, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            hop.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(360), Value = 0, EasingFunction = new BounceEase { Bounces = 1, Bounciness = 2, EasingMode = EasingMode.EaseOut } });
            Storyboard.SetTarget(hop, moves[i]);
            Storyboard.SetTargetProperty(hop, "Y");
            board.Children.Add(hop);
        }
        board.Completed += (_, _) => { if (ReferenceEquals(wave, board)) wave = null; };
        wave = board;
        board.Begin();
    }

    private void Settle()
    {
        wave?.Stop();
        wave = null;
        foreach (var move in moves) move.Y = 0;
    }
}
