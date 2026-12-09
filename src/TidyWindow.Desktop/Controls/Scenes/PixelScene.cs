namespace TidyWindow.Next.Desktop;

/// <summary>What the Lab's pixel stage shows: one scene for each test of a check, and a sweep while it gets ready.</summary>
public enum PixelSceneKind { Ready, Wake, Work, Copy, Random }

/// <summary>
/// Frame maths for <see cref="PixelStage"/>, kept free of XAML so it can be tested. Every cell holds a brightness from 0 to 1 that fades
/// a little each frame, so whatever moves leaves a short trail. Row 0 is the top.
/// </summary>
public static class PixelScene
{
    /// <summary>The opacity of an unlit cell: just visible, so the grid reads as a screen.</summary>
    public const double Floor = 0.07;

    /// <summary>Every opacity a pixel can have, unlit first. The stage keeps one brush for each, so a frame only picks among them.</summary>
    public static IReadOnlyList<double> Shades { get; } = [Floor, 0.24, 0.45, 0.7, 1.0];

    public static void Step(double[] cells, int columns, int rows, PixelSceneKind scene, int frame, Random random)
    {
        if (columns <= 0 || rows <= 0) return;
        if (cells.Length != columns * rows) throw new ArgumentException("The cells do not match the grid.", nameof(cells));

        var fade = scene switch { PixelSceneKind.Wake => 0.74, PixelSceneKind.Copy => 0.45, PixelSceneKind.Random => 0.62, _ => 0.6 };
        for (var i = 0; i < cells.Length; i++) cells[i] *= fade;

        void Light(int c, int r, double value)
        {
            if (c < 0 || c >= columns || r < 0 || r >= rows) return;
            var i = r * columns + c;
            if (value > cells[i]) cells[i] = value;
        }

        // A bar standing on the bottom row, brightest at its top.
        void Bar(int c, int height)
        {
            for (var k = 0; k < height; k++) Light(c, rows - 1 - k, k == height - 1 ? 1 : 0.5 + 0.35 * k / Math.Max(1, height - 1));
        }

        switch (scene)
        {
            // A beam that sweeps across and breathes in height, centred on the middle row.
            case PixelSceneKind.Ready:
            {
                var head = frame % columns;
                var half = (int)Math.Round(rows / 2.0 * (0.35 + 0.65 * Math.Abs(Math.Sin(frame * 0.12))));
                var middle = rows / 2;
                for (var r = middle - half; r < middle + half; r++) Light(head, r, 1);
                break;
            }
            // Short bursts out of idle: spikes that jump up and die away, over a low idle line.
            case PixelSceneKind.Wake:
            {
                for (var c = 0; c < columns; c++) Light(c, rows - 1, 0.24);
                var spikes = random.NextDouble() < 0.5 ? 2 : 1;
                for (var s = 0; s < spikes; s++)
                {
                    var c = random.Next(columns);
                    var height = random.Next(Math.Max(1, rows / 2), rows + 1);
                    Bar(c, height);
                    Bar(c - 1, height / 2);
                    Bar(c + 1, height / 2);
                }
                break;
            }
            // Every core at work: two rolling waves added together, like a busy level meter.
            case PixelSceneKind.Work:
            {
                for (var c = 0; c < columns; c++)
                {
                    var a = Math.Sin(frame * 0.32 + c * 0.55) * 0.5 + 0.5;
                    var b = Math.Sin(frame * 0.19 - c * 0.31 + 1.3) * 0.5 + 0.5;
                    Bar(c, (int)Math.Round(rows * Math.Clamp(0.12 + 0.48 * a + 0.4 * b, 0, 1)));
                }
                break;
            }
            // Blocks of data streaming right in lanes two rows high, each lane at its own pace.
            case PixelSceneKind.Copy:
            {
                for (var r = 0; r < rows; r++)
                {
                    if (r % 3 == 2) continue;
                    var lane = r / 3;
                    var speed = 1 + lane % 2;
                    for (var c = 0; c < columns; c++)
                    {
                        var at = ((c - frame * speed + lane * 5) % 9 + 9) % 9;
                        if (at < 4) Light(c, r, at == 3 ? 1 : 0.7);
                    }
                }
                break;
            }
            // Reads from random places: single cells that flash and fade.
            case PixelSceneKind.Random:
            {
                var count = Math.Max(1, cells.Length / 16);
                for (var k = 0; k < count; k++) Light(random.Next(columns), random.Next(rows), 1);
                break;
            }
        }
    }

    /// <summary>A cell's brightness snapped to a few steps, so it reads as pixels rather than a smooth glow.</summary>
    public static double Opacity(double level) => Shades[Shade(level)];

    /// <summary>Which of <see cref="Shades"/> a cell's brightness snaps to.</summary>
    public static int Shade(double level)
    {
        if (level < 0.12) return 0;
        for (var i = 1; i < Shades.Count; i++) if (level <= Shades[i] + 0.1) return i;
        return Shades.Count - 1;
    }
}
