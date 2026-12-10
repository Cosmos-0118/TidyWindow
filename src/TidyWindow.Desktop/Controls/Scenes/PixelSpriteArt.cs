namespace TidyWindow.Next.Desktop;

/// <summary>Which animation a <see cref="PixelSprite"/> plays.</summary>
public enum PixelArt { Working, Failed }

/// <summary>
/// One looping pixel animation: a list of frames, each a grid of ink characters ('.' is empty). The characters name the
/// colours a <see cref="PixelSprite"/> paints them with; <see cref="Still"/> is the frame shown when OS animations are off.
/// </summary>
public sealed record PixelFrames(int Width, int Height, IReadOnlyList<string[]> Frames, int Still);

/// <summary>
/// The frames of the status sprites, worked out here so they can be tested without a window.
/// Inks: A accent, G good, V violet, W warn, I info, T text, s dust or faint smoke, S smoke, E error, e error dimmed, i info ghost.
/// </summary>
public static class PixelSpriteArt
{
    public static PixelFrames For(PixelArt art) => art == PixelArt.Failed ? Failed : Working;

    private static PixelFrames? working, failed;
    public static PixelFrames Working => working ??= BuildWorking();
    public static PixelFrames Failed => failed ??= BuildFailed();

    // ---- Working: bars drop into a little well, slide into place and stack three rows high; the full stack flashes, sparkles and clears.

    private static PixelFrames BuildWorking()
    {
        const int width = 8, height = 7;
        // Landing row, column, length, ink and the column it spawns at (it slides one step a frame toward its place while it falls).
        (int Row, int Col, int Len, char Ink, int From)[] pieces =
        [
            (6, 0, 2, 'A', 2), (6, 5, 3, 'G', 3), (6, 2, 3, 'V', 0),
            (5, 3, 3, 'W', 5), (5, 0, 3, 'I', 1), (5, 6, 2, 'A', 4),
            (4, 0, 2, 'G', 1), (4, 5, 3, 'V', 4), (4, 2, 3, 'A', 3)
        ];

        var frames = new List<string[]>();
        var stack = Blank(width, height);

        foreach (var piece in pieces)
        {
            for (var row = 0; row <= piece.Row; row++)
            {
                var grid = Copy(stack);
                var col = Toward(piece.From, piece.Col, row);
                Fill(grid, row, col, piece.Len, piece.Ink);
                if (row == piece.Row)
                {
                    // A puff of dust either side where it lands.
                    Dust(grid, row, piece.Col - 1);
                    Dust(grid, row, piece.Col + piece.Len);
                }
                frames.Add(Rows(grid));
            }
            Fill(stack, piece.Row, piece.Col, piece.Len, piece.Ink);
        }

        // The finished stack holds for a beat, then flashes twice, bursts into sparks and is gone.
        frames.Add(Rows(stack));
        frames.Add(Rows(stack));
        var flash = Recolor(stack, 'T');
        frames.Add(Rows(flash));
        frames.Add(Rows(stack));
        frames.Add(Rows(flash));
        frames.Add(Rows(Sparks(width, height, [(1, 6, 'T'), (4, 5, 'W'), (6, 4, 'T'), (2, 4, 'A'), (7, 6, 'G')])));
        frames.Add(Rows(Sparks(width, height, [(0, 4, 's'), (3, 3, 'W'), (5, 2, 's'), (7, 3, 'T')])));
        frames.Add(Rows(Sparks(width, height, [(2, 1, 's'), (6, 1, 's')])));
        frames.Add(Rows(Blank(width, height)));
        frames.Add(Rows(Blank(width, height)));

        // Still: the stack partly built with a bar on its way down.
        return new PixelFrames(width, height, frames, 30);
    }

    private static int Toward(int from, int to, int step) => from < to ? Math.Min(to, from + step) : Math.Max(to, from - step);

    private static void Dust(char[,] grid, int row, int col)
    {
        if (col >= 0 && col < grid.GetLength(1) && grid[row, col] == '.') grid[row, col] = 's';
    }

    private static char[,] Recolor(char[,] source, char ink)
    {
        var grid = Copy(source);
        for (var y = 0; y < grid.GetLength(0); y++)
            for (var x = 0; x < grid.GetLength(1); x++)
                if (grid[y, x] != '.') grid[y, x] = ink;
        return grid;
    }

    private static char[,] Sparks(int width, int height, (int X, int Y, char Ink)[] sparks)
    {
        var grid = Blank(width, height);
        foreach (var (x, y, ink) in sparks) grid[y, x] = ink;
        return grid;
    }

    // ---- Failed: an error badge that sits still, then tears sideways with a colour ghost, flickers, spits static and lets off smoke like a blown fuse.

    private static readonly string[] Badge =
    [
        "..EEE..",
        ".EEEEE.",
        "EE.E.EE",
        "EEE.EEE",
        "EE.E.EE",
        ".EEEEE.",
        "..EEE.."
    ];

    private static PixelFrames BuildFailed()
    {
        const int width = 9, height = 7;
        var frames = new List<string[]>();
        string[] Frame(Action<char[,]> draw)
        {
            var grid = Blank(width, height);
            draw(grid);
            return Rows(grid);
        }

        var idle = Frame(g => Stamp(g, Badge, 'E', _ => 0));
        for (var i = 0; i < 22; i++) frames.Add(idle);

        // Tear: slices of the badge jump sideways over a ghost of it in another colour.
        frames.Add(Frame(g => { Stamp(g, Badge, 'i', _ => -1); Stamp(g, Badge, 'E', y => y <= 2 ? 1 : 0); }));
        frames.Add(Frame(g => { Stamp(g, Badge, 'i', _ => 1); Stamp(g, Badge, 'E', y => y is >= 2 and <= 4 ? -1 : 0); }));
        frames.Add(Frame(g => { Stamp(g, Badge, 'i', _ => -1); Stamp(g, Badge, 'E', y => y >= 4 ? 1 : 0); }));
        // Flicker, with static around it.
        frames.Add(Frame(g => Stamp(g, Badge, 'e', _ => 0)));
        frames.Add(Frame(g => { Stamp(g, Badge, 'E', _ => 0); Speck(g, (8, 3, 'T'), (0, 0, 's'), (7, 6, 's')); }));
        frames.Add(Frame(g => { Stamp(g, Badge, 'e', _ => 0); Speck(g, (8, 5, 's'), (6, 0, 'T')); }));
        frames.Add(idle);

        // Two puffs of smoke curl up and away from the top corner.
        (int X, int Y, char Ink)[] puff = [(6, 1, 'S'), (7, 1, 'S'), (7, 0, 's'), (8, 0, 's')];
        for (var t = 0; t < 14; t++)
        {
            var step = t;
            frames.Add(Frame(g =>
            {
                Stamp(g, Badge, 'E', _ => 0);
                Puff(g, puff, step / 2);
                Puff(g, puff, (step - 5) / 2, step >= 5);
            }));
        }
        for (var i = 0; i < 4; i++) frames.Add(idle);

        return new PixelFrames(width, height, frames, 0);
    }

    private static void Puff(char[,] grid, (int X, int Y, char Ink)[] path, int at, bool started = true)
    {
        if (!started || at < 0 || at >= path.Length) return;
        var (x, y, ink) = path[at];
        if (grid[y, x] == '.') grid[y, x] = ink;
    }

    private static void Speck(char[,] grid, params (int X, int Y, char Ink)[] specks)
    {
        foreach (var (x, y, ink) in specks)
            if (grid[y, x] == '.') grid[y, x] = ink;
    }

    /// <summary>Draws <paramref name="art"/> in <paramref name="ink"/>, each row moved sideways by <paramref name="shift"/>; pixels pushed off the grid are dropped.</summary>
    private static void Stamp(char[,] grid, string[] art, char ink, Func<int, int> shift)
    {
        for (var y = 0; y < art.Length; y++)
        {
            var dx = shift(y);
            for (var x = 0; x < art[y].Length; x++)
            {
                var to = x + dx;
                if (art[y][x] == '.' || to < 0 || to >= grid.GetLength(1)) continue;
                grid[y, to] = ink;
            }
        }
    }

    // ---- Grid helpers

    private static char[,] Blank(int width, int height)
    {
        var grid = new char[height, width];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                grid[y, x] = '.';
        return grid;
    }

    private static char[,] Copy(char[,] source) => (char[,])source.Clone();

    private static void Fill(char[,] grid, int row, int col, int length, char ink)
    {
        for (var x = col; x < col + length; x++) grid[row, x] = ink;
    }

    private static string[] Rows(char[,] grid)
    {
        var rows = new string[grid.GetLength(0)];
        for (var y = 0; y < rows.Length; y++)
        {
            var line = new char[grid.GetLength(1)];
            for (var x = 0; x < line.Length; x++) line[x] = grid[y, x];
            rows[y] = new string(line);
        }
        return rows;
    }
}
