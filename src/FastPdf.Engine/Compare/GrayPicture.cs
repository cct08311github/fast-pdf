namespace FastPdf.Engine.Compare;

/// <summary>A page as a picture, 255 for white.</summary>
internal sealed record GrayPicture(byte[] Pixels, int Width, int Height)
{
    private const int CellSize = 16;
    private const int Coarse = 4;
    /// <summary>Scanning the same sheet twice moves everything by up to this many coarse pixels.</summary>
    private const int FarthestCoarse = 20;
    private const int FarthestLocal = 6;
    private const int MostRegions = 40;
    /// <summary>How dark the pixels are that only one picture has, summed over a cell.</summary>
    private const int DifferentInk = 13 * 255 / 2;
    /// <summary>The edges of letters are never quite the same shade.</summary>
    private const int SameShade = 110;

    /// <summary>0 for the same page, 1 for pages that have nothing in common: how much of what is printed on them differs.</summary>
    public static double Distance(GrayPicture a, GrayPicture b, CancellationToken ct)
    {
        var (changed, sx, sy, startX, startY) = Changes(a, b, ct);
        var (different, printed) = (0, 0);
        for (var row = 0; row < changed.GetLength(0); row++)
            for (var column = 0; column < changed.GetLength(1); column++)
            {
                if (changed[row, column]) different++;
                var (x, y) = (startX + column * CellSize, startY + row * CellSize);
                if (changed[row, column] || a.HasInk(x, y) || b.HasInk(x + sx, y + sy)) printed++;
            }
        return printed == 0 ? 0 : (double)different / printed;
    }

    private bool HasInk(int left, int top)
    {
        var sum = 0;
        for (var y = top; y < top + CellSize; y++)
            for (var x = left; x < left + CellSize; x++) sum += Math.Max(0, 255 - At(x, y) - SameShade);
        return sum >= DifferentInk;
    }

    /// <summary>
    /// The parts that differ, as fractions of the page. The pictures may be moved against each other, as a whole and a
    /// little in each place, because no two scans of one sheet are the same. Both must be clean.
    /// </summary>
    public static List<(PageRect Old, PageRect New)> Compare(GrayPicture a, GrayPicture b, CancellationToken ct)
    {
        var (changed, sx, sy, startX, startY) = Changes(a, b, ct);
        var regions = Join(Regions(changed));
        // So many are no help: something else is printed there.
        if (regions.Count > MostRegions) regions = [(regions.Min(r => r.Left), regions.Min(r => r.Top), regions.Max(r => r.Right), regions.Max(r => r.Bottom))];
        return [.. regions.Select(r => (r.Left - 1, r.Top - 1, r.Right + 1, r.Bottom + 1)).Select(r => (Part(a, r, startX, startY), Part(b, r, startX + sx, startY + sy)))];

        static PageRect Part(GrayPicture p, (int Left, int Top, int Right, int Bottom) r, int dx, int dy)
        {
            double left = Math.Clamp(r.Left * CellSize + dx, 0, p.Width - 1), top = Math.Clamp(r.Top * CellSize + dy, 0, p.Height - 1);
            double right = Math.Clamp(r.Right * CellSize + dx, left + 1, p.Width), bottom = Math.Clamp(r.Bottom * CellSize + dy, top + 1, p.Height);
            return new PageRect(left / p.Width, top / p.Height, (right - left) / p.Width, (bottom - top) / p.Height);
        }
    }

    /// <summary>Which cells differ, how far the second picture is moved, and where the first cell is. Both must be clean.</summary>
    private static (bool[,] Changed, int X, int Y, int StartX, int StartY) Changes(GrayPicture a, GrayPicture b, CancellationToken ct)
    {
        var (sx, sy) = Shift(a.Smaller(), b.Smaller(), 0, 0, FarthestCoarse, ct);
        (sx, sy) = Shift(a, b, sx * Coarse, sy * Coarse, Coarse, ct);

        // The second picture can also reach past the left and upper edges of the first one.
        int startX = -(Math.Max(0, sx) + CellSize - 1) / CellSize * CellSize, startY = -(Math.Max(0, sy) + CellSize - 1) / CellSize * CellSize;
        int columns = (Math.Max(a.Width, b.Width - sx) - startX + CellSize - 1) / CellSize, rows = (Math.Max(a.Height, b.Height - sy) - startY + CellSize - 1) / CellSize;
        var changed = new bool[rows, columns];
        Parallel.For(0, rows, new ParallelOptions { CancellationToken = ct }, row =>
        {
            for (var column = 0; column < columns; column++) changed[row, column] = Differs(a, b, startX + column * CellSize, startY + row * CellSize, sx, sy);
        });
        return (changed, sx, sy, startX, startY);
    }

    private int At(int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height ? Pixels[y * Width + x] : 255;

    /// <summary>Makes the paper white and the ink black, so that a darker scan is not a different one.</summary>
    public GrayPicture Clean()
    {
        var counts = new int[256];
        foreach (var p in Pixels) counts[p]++;
        // The paper is the most frequent light shade, and the ink what the darkest pixels have.
        var paper = 255;
        for (int i = 128, most = -1; i < 256; i++) if (counts[i] > most) (most, paper) = (counts[i], i);
        var ink = 0;
        for (long sum = 0; ink < 127; ink++) if ((sum += counts[ink]) > Pixels.Length / 500) break;
        double low = ink, high = Math.Max(low + 40, paper - 25);
        var map = new byte[256];
        for (var i = 0; i < 256; i++) map[i] = (byte)Math.Clamp((i - low) * 255 / (high - low), 0, 255);
        return this with { Pixels = Array.ConvertAll(Pixels, p => map[p]) };
    }

    private GrayPicture Smaller()
    {
        int width = Math.Max(1, Width / Coarse), height = Math.Max(1, Height / Coarse);
        var pixels = new byte[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var sum = 0;
                for (var v = 0; v < Coarse; v++)
                    for (var u = 0; u < Coarse; u++) sum += At(x * Coarse + u, y * Coarse + v);
                pixels[y * width + x] = (byte)(sum / (Coarse * Coarse));
            }
        return new GrayPicture(pixels, width, height);
    }

    /// <summary>How far the second picture is moved against the first one.</summary>
    private static (int X, int Y) Shift(GrayPicture a, GrayPicture b, int startX, int startY, int farthest, CancellationToken ct)
    {
        var side = 2 * farthest + 1;
        var scores = new long[side * side];
        Parallel.For(0, scores.Length, new ParallelOptions { CancellationToken = ct }, i =>
        {
            int dx = startX + i % side - farthest, dy = startY + i / side - farthest;
            long sum = 0;
            for (var y = 0; y < a.Height; y += 2)
                for (var x = y / 2 % 2; x < a.Width; x += 2) sum += Math.Abs(a.Pixels[y * a.Width + x] - b.At(x + dx, y + dy));
            scores[i] = sum;
        });
        // Of equal places, the one that moves least.
        var best = Enumerable.Range(0, scores.Length).MinBy(i => (scores[i], Math.Abs(i % side - farthest) + Math.Abs(i / side - farthest)));
        return (startX + best % side - farthest, startY + best / side - farthest);
    }

    private static bool Differs(GrayPicture a, GrayPicture b, int left, int top, int sx, int sy)
    {
        var least = int.MaxValue;
        // From the middle outwards, because most cells fit at once.
        for (var far = 0; far <= FarthestLocal; far++)
            for (var dy = -far; dy <= far; dy++)
                for (var dx = -far; dx <= far; dx += Math.Abs(dy) == far ? 1 : Math.Max(1, 2 * far))
                {
                    var sum = 0;
                    for (var y = top; y < top + CellSize && sum < least; y++)
                        for (var x = left; x < left + CellSize; x++)
                        {
                            var difference = Math.Abs(a.At(x, y) - b.At(x + sx + dx, y + sy + dy)) - SameShade;
                            if (difference > 0) sum += difference;
                        }
                    least = Math.Min(least, sum);
                    if (least < DifferentInk) return false;
                }
        return true;
    }

    /// <summary>Joins changed cells that are close to each other.</summary>
    private static List<(int Left, int Top, int Right, int Bottom)> Regions(bool[,] changed)
    {
        var (rows, columns) = (changed.GetLength(0), changed.GetLength(1));
        const int reach = 2;
        var result = new List<(int Left, int Top, int Right, int Bottom)>();
        var open = new Stack<(int Row, int Column)>();
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
            {
                if (!changed[row, column]) continue;
                var (left, top, right, bottom) = (column, row, column + 1, row + 1);
                changed[row, column] = false;
                open.Push((row, column));
                while (open.TryPop(out var at))
                {
                    (left, top, right, bottom) = (Math.Min(left, at.Column), Math.Min(top, at.Row), Math.Max(right, at.Column + 1), Math.Max(bottom, at.Row + 1));
                    for (var r = Math.Max(0, at.Row - 1); r <= Math.Min(rows - 1, at.Row + 1); r++)
                        for (var c = Math.Max(0, at.Column - reach); c <= Math.Min(columns - 1, at.Column + reach); c++)
                            if (changed[r, c])
                            {
                                changed[r, c] = false;
                                open.Push((r, c));
                            }
                }
                result.Add((left, top, right, bottom));
            }
        return result;
    }

    /// <summary>Joins regions next to each other, such as the parts of a ring.</summary>
    private static List<(int Left, int Top, int Right, int Bottom)> Join(List<(int Left, int Top, int Right, int Bottom)> regions)
    {
        const int reach = 2, tooMany = 400;
        if (regions.Count > tooMany) return regions;
        for (var i = 0; i < regions.Count; i++)
            for (var j = i + 1; j < regions.Count; j++)
            {
                var (a, b) = (regions[i], regions[j]);
                if (a.Left - reach > b.Right || b.Left - reach > a.Right || a.Top - reach > b.Bottom || b.Top - reach > a.Bottom) continue;
                regions[i] = (Math.Min(a.Left, b.Left), Math.Min(a.Top, b.Top), Math.Max(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom));
                regions.RemoveAt(j);
                j = i;
            }
        return regions;
    }
}
