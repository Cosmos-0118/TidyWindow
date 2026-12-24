using System.Globalization;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// The translators of the language in use: their initials on a small aurora of drifting colour, with their names. The discs pop in
/// and the words slide after them; pointing at it lifts the discs. With Windows animations off it simply is there, colour at rest.
/// </summary>
public sealed partial class TranslatorCredit : UserControl
{
    private const int MaxAvatars = 3;
    private const float Size = 36;

    private IReadOnlyList<string> authors = [];
    private string description = "";
    // An entrance is owed: the names changed, or the credit has not been on screen since they did.
    private bool pending;

    public TranslatorCredit()
    {
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        Loaded += (_, _) => { Spin(); if (pending) Enter(); };
        PointerEntered += (_, _) => Lift(1.08f);
        PointerExited += (_, _) => Lift(1f);
    }

    /// <summary>Shows these translators, with the whole sentence as the tooltip and the accessible name. No names hides the credit.</summary>
    public void Show(IReadOnlyList<string> names, string sentence)
    {
        if (names.SequenceEqual(authors) && sentence == description) return;
        authors = [.. names];
        description = sentence;
        Visibility = authors.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(this, sentence);
        AutomationProperties.SetName(this, sentence);

        Avatars.Children.Clear();
        foreach (var name in authors.Take(MaxAvatars)) Avatars.Children.Add(Avatar(name));
        Names.Text = string.Join(", ", authors);

        pending = authors.Count > 0;
        if (!IsLoaded) return;
        Spin();
        if (pending) Enter();
    }

    /// <summary>
    /// A small aurora: a deep disc with three soft patches of colour set off-centre, so that turning each layer makes its colour wander,
    /// then a fine glass rim, the initial, and a sparkle at the shoulder.
    /// </summary>
    private static Grid Avatar(string name)
    {
        var highContrast = SystemUi.HighContrast;
        var resources = Application.Current.Resources;
        var avatar = new Grid { Width = Size, Height = Size, CenterPoint = new Vector3(Size / 2, Size / 2, 0) };
        avatar.Children.Add(new Ellipse { Fill = highContrast ? (Brush)resources["AccentBrush"] : new SolidColorBrush(Rgb(0x2A2466)) });
        if (!highContrast)
        {
            avatar.Children.Add(Patch(Rgb(0x22D3EE), new(0.18, 0.22), 7));
            avatar.Children.Add(Patch(Rgb(0xF0468C), new(0.86, 0.66), -11));
            avatar.Children.Add(Patch(Rgb(0x8B5CF6), new(0.34, 0.92), 5));
            avatar.Children.Add(new Ellipse { Stroke = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)), StrokeThickness = 1 });
        }

        avatar.Children.Add(new TextBlock
        {
            Text = name.Length > 0 ? StringInfo.GetNextTextElement(name).ToUpper(CultureInfo.CurrentCulture) : "",
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = highContrast ? (Brush)resources["PrimaryTextBrush"] : new SolidColorBrush(Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!highContrast)
            avatar.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                // A four-pointed star with pinched sides.
                Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), "M6,0 Q6.8,5.2 12,6 Q6.8,6.8 6,12 Q5.2,6.8 0,6 Q5.2,5.2 6,0 Z"),
                Fill = new SolidColorBrush(Rgb(0xFFE9A8)),
                Width = 12,
                Height = 12,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -3, -3, 0),
                CenterPoint = new Vector3(6, 6, 0),
                Tag = new SparkleTag()
            });
        return avatar;
    }

    private static Ellipse Patch(Color colour, Windows.Foundation.Point centre, int secondsPerTurn)
    {
        var fill = new RadialGradientBrush { Center = centre, GradientOrigin = centre, RadiusX = 0.62, RadiusY = 0.62 };
        fill.GradientStops.Add(new GradientStop { Color = colour, Offset = 0 });
        fill.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, colour.R, colour.G, colour.B), Offset = 1 });
        return new Ellipse { Fill = fill, CenterPoint = new Vector3(Size / 2, Size / 2, 0), Tag = secondsPerTurn };
    }

    private sealed class SparkleTag;

    /// <summary>
    /// Drifts each patch of colour round its disc and twinkles the sparkle, for as long as they are on screen. A layer's Tag is its seconds
    /// per turn (negative turns the other way); the sparkle's is its name. All of it runs on the compositor.
    /// </summary>
    private void Spin()
    {
        if (!SystemUi.AnimationsEnabled || SystemUi.HighContrast) return;
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        foreach (Grid avatar in Avatars.Children)
        {
            foreach (var layer in avatar.Children.OfType<FrameworkElement>())
            {
                if (layer.Tag is int seconds)
                {
                    var turn = compositor.CreateScalarKeyFrameAnimation();
                    turn.Target = "Rotation";
                    turn.InsertKeyFrame(0f, 0f);
                    turn.InsertKeyFrame(1f, Math.Sign(seconds) * 360f, compositor.CreateLinearEasingFunction());
                    turn.Duration = TimeSpan.FromSeconds(Math.Abs(seconds));
                    turn.IterationBehavior = AnimationIterationBehavior.Forever;
                    layer.StartAnimation(turn);
                }
                else if (layer.Tag is SparkleTag)
                {
                    var twinkle = compositor.CreateVector3KeyFrameAnimation();
                    twinkle.Target = "Scale";
                    twinkle.InsertKeyFrame(0f, Vector3.Zero);
                    twinkle.InsertKeyFrame(0.12f, new Vector3(1.15f, 1.15f, 1));
                    twinkle.InsertKeyFrame(0.22f, new Vector3(0.8f, 0.8f, 1));
                    twinkle.InsertKeyFrame(0.32f, Vector3.One);
                    twinkle.InsertKeyFrame(0.55f, Vector3.Zero);
                    twinkle.InsertKeyFrame(1f, Vector3.Zero);
                    twinkle.Duration = TimeSpan.FromSeconds(3.2);
                    twinkle.IterationBehavior = AnimationIterationBehavior.Forever;
                    layer.StartAnimation(twinkle);
                }
            }
        }
    }

    private void Enter()
    {
        pending = false;
        if (!SystemUi.AnimationsEnabled) return;
        var compositor = CompositionTarget.GetCompositorForCurrentThread();

        for (var i = 0; i < Avatars.Children.Count; i++)
        {
            var pop = compositor.CreateVector3KeyFrameAnimation();
            pop.Target = "Scale";
            pop.InsertKeyFrame(0f, new Vector3(0.4f, 0.4f, 1));
            pop.InsertKeyFrame(0.65f, new Vector3(1.12f, 1.12f, 1));
            pop.InsertKeyFrame(1f, Vector3.One);
            Play(Avatars.Children[i], pop, 420, 150 + i * 90);
        }

        UIElement[] lines = [Caption, Names];
        for (var i = 0; i < lines.Length; i++)
        {
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f);
            Play(lines[i], fade, 300, 300 + i * 80);

            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.Target = "Translation";
            slide.InsertKeyFrame(0f, new Vector3(-8, 0, 0));
            slide.InsertKeyFrame(1f, Vector3.Zero, compositor.CreateCubicBezierEasingFunction(new(0.1f, 0.9f), new(0.2f, 1f)));
            Play(lines[i], slide, 420, 300 + i * 80);
        }
    }

    private void Lift(float scale)
    {
        if (!SystemUi.AnimationsEnabled) return;
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        foreach (var avatar in Avatars.Children)
        {
            var lift = compositor.CreateVector3KeyFrameAnimation();
            lift.Target = "Scale";
            lift.InsertKeyFrame(1f, new Vector3(scale, scale, 1));
            Play(avatar, lift, 180, 0);
        }
    }

    private static void Play(UIElement element, KeyFrameAnimation animation, int milliseconds, int delay)
    {
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        if (delay > 0)
        {
            animation.DelayTime = TimeSpan.FromMilliseconds(delay);
            animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        element.StartAnimation(animation);
    }

    private static Color Rgb(int value) => Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
}
