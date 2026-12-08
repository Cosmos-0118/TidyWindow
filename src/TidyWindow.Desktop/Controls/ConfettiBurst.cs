using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A short burst of confetti: small coloured pieces thrown up and out from one point that fall, spin and fade. It is drawn by the compositor on a layer that
/// takes no clicks, so it never slows the page or gets in the way, and it removes itself when it is over.
/// </summary>
internal static class ConfettiBurst
{
    private const int Pieces = 30, Steps = 8;
    private const float Gravity = 900f;
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(1300);

    /// <summary>Throws the confetti from <paramref name="origin"/> (in <paramref name="layer"/>'s own coordinates), in the theme's colours.</summary>
    public static void Play(FrameworkElement layer, Windows.Foundation.Point origin, AppTheme theme)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(layer).Compositor;
        var container = compositor.CreateContainerVisual();
        container.Size = new((float)layer.ActualWidth, (float)layer.ActualHeight);
        ElementCompositionPreview.SetElementChildVisual(layer, container);

        ThemeColor[] palette = [theme.Accent, theme.Good, theme.Warn, theme.Info, theme.Violet];
        var linear = compositor.CreateLinearEasingFunction();
        var seconds = (float)Duration.TotalSeconds;
        var random = Random.Shared;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        for (var i = 0; i < Pieces; i++)
        {
            var colour = palette[i % palette.Length];
            var width = 5f + (float)random.NextDouble() * 5f;
            var height = 4f + (float)random.NextDouble() * 4f;
            var piece = compositor.CreateSpriteVisual();
            piece.Size = new(width, height);
            piece.CenterPoint = new(width / 2, height / 2, 0);
            piece.Brush = compositor.CreateColorBrush(ColorHelper.FromArgb(255, colour.R, colour.G, colour.B));
            piece.Offset = new((float)origin.X, (float)origin.Y, 0);
            piece.Opacity = 0;
            container.Children.InsertAtTop(piece);

            // Thrown mostly upward, spread to both sides, then pulled down: each piece follows its own arc.
            var angle = -Math.PI * (0.12 + 0.76 * random.NextDouble());
            var speed = 240f + (float)random.NextDouble() * 300f;
            var vx = (float)Math.Cos(angle) * speed;
            var vy = (float)Math.Sin(angle) * speed;
            var travel = compositor.CreateVector3KeyFrameAnimation();
            for (var step = 0; step <= Steps; step++)
            {
                var progress = step / (float)Steps;
                var t = progress * seconds;
                travel.InsertKeyFrame(progress, new((float)origin.X + vx * t, (float)origin.Y + vy * t + 0.5f * Gravity * t * t, 0), linear);
            }
            travel.Duration = Duration;
            var spin = compositor.CreateScalarKeyFrameAnimation();
            spin.InsertKeyFrame(1f, (random.Next(2) == 0 ? -1 : 1) * (360f + (float)random.NextDouble() * 540f), linear);
            spin.Duration = Duration;
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 1f); fade.InsertKeyFrame(0.6f, 1f, linear); fade.InsertKeyFrame(1f, 0f, linear);
            fade.Duration = Duration;
            piece.StartAnimation("Offset", travel);
            piece.StartAnimation("RotationAngleInDegrees", spin);
            piece.StartAnimation("Opacity", fade);
        }
        batch.End();
        batch.Completed += (_, _) => layer.DispatcherQueue.TryEnqueue(() =>
        {
            // A newer burst on the same layer is not this one's to remove.
            if (ReferenceEquals(ElementCompositionPreview.GetElementChildVisual(layer), container)) ElementCompositionPreview.SetElementChildVisual(layer, null);
            container.Dispose();
        });
    }
}
