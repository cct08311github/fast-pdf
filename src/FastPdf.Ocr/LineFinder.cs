using Microsoft.ML.OnnxRuntime;

namespace FastPdf.Ocr;

/// <summary>Finds where the lines of text are in a picture.</summary>
internal sealed class LineFinder(InferenceSession session)
{
    private const int LeastSide = 736, MostSide = 2000, MostLines = 3000;
    private const float Ink = 0.3f, Sure = 0.5f;
    private const double Grow = 1.6;

    public IReadOnlyList<Box> Find(ColorPicture picture, out bool more)
    {
        var least = Math.Min(picture.Width, picture.Height);
        var most = Math.Max(picture.Width, picture.Height);
        var scale = Math.Min(least < LeastSide ? (double)LeastSide / least : 1, (double)MostSide / most);
        var width = Fit(picture.Width * scale);
        var height = Fit(picture.Height * scale);
        var data = new float[3 * width * height];
        var stepX = (double)picture.Width / width;
        var stepY = (double)picture.Height / height;
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var (b, g, r) = picture.Sample((x + 0.5) * stepX, (y + 0.5) * stepY, 0, 0, 1);
                var at = y * width + x;
                data[at] = b;
                data[width * height + at] = g;
                data[2 * width * height + at] = r;
            }
        });
        using var input = OrtValue.CreateTensorValueFromMemory(data, [1, 3, height, width]);
        using var options = new RunOptions();
        using var output = session.Run(options, session.InputNames, [input], session.OutputNames);
        return Boxes(output[0].GetTensorDataAsSpan<float>(), width, height, out more)
            .Select(b => new Box(b.X * stepX, b.Y * stepY, b.Width * stepX, b.Height * stepY, b.Angle)).ToArray();
    }

    /// <summary>The network needs sides that are multiples of 32.</summary>
    private static int Fit(double side) => Math.Max(32, (int)Math.Round(side / 32) * 32);

    /// <summary>One box for every connected area of the map, somewhat larger, because the map shows only the core of a line.</summary>
    internal static List<Box> Boxes(ReadOnlySpan<float> map, int width, int height, out bool more, int most = MostLines)
    {
        more = false;
        var ink = new bool[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (map[y * width + x] > Ink)
                    ink[y * width + x] = ink[Math.Min(y + 1, height - 1) * width + x] = ink[y * width + Math.Min(x + 1, width - 1)] = ink[Math.Min(y + 1, height - 1) * width + Math.Min(x + 1, width - 1)] = true;
        var boxes = new List<Box>();
        var stack = new Stack<int>();
        var edge = new List<(int X, int Y)>();
        for (var start = 0; start < ink.Length; start++)
        {
            if (!ink[start]) continue;
            edge.Clear();
            ink[start] = false;
            stack.Push(start);
            // Of every row only the ends matter for the outline.
            var rows = new SortedDictionary<int, (int Left, int Right)>();
            while (stack.TryPop(out var at))
            {
                var (y, x) = Math.DivRem(at, width);
                rows[y] = rows.TryGetValue(y, out var row) ? (Math.Min(row.Left, x), Math.Max(row.Right, x)) : (x, x);
                for (var j = Math.Max(0, y - 1); j <= Math.Min(height - 1, y + 1); j++)
                    for (var i = Math.Max(0, x - 1); i <= Math.Min(width - 1, x + 1); i++)
                    {
                        if (!ink[j * width + i]) continue;
                        ink[j * width + i] = false;
                        stack.Push(j * width + i);
                    }
            }
            foreach (var (y, row) in rows)
            {
                edge.Add((row.Left, y));
                edge.Add((row.Right + 1, y));
                edge.Add((row.Left, y + 1));
                edge.Add((row.Right + 1, y + 1));
            }
            var box = SmallestBox(edge);
            if (Math.Min(box.Width, box.Height) < 4 || Mean(map, width, height, box) < Sure) continue;
            // A dot or a faint region after the last accepted line does not count as another line.
            if (boxes.Count == most)
            {
                more = true;
                break;
            }
            var grown = box.Width * box.Height * Grow / (box.Width + box.Height);
            boxes.Add(box with { Width = box.Width + grown, Height = box.Height + grown });
        }
        return boxes;
    }

    /// <summary>The tilted box with the smallest area around the points, with its line nearly level.</summary>
    internal static Box SmallestBox(List<(int X, int Y)> points)
    {
        var hull = Hull(points);
        var best = default(Box);
        var least = double.MaxValue;
        for (var i = 0; i < hull.Count; i++)
        {
            var (a, b) = (hull[i], hull[(i + 1) % hull.Count]);
            var length = Math.Sqrt((double)(b.X - a.X) * (b.X - a.X) + (double)(b.Y - a.Y) * (b.Y - a.Y));
            if (length == 0) continue;
            var (cos, sin) = ((b.X - a.X) / length, (b.Y - a.Y) / length);
            double left = double.MaxValue, right = double.MinValue, top = double.MaxValue, bottom = double.MinValue;
            foreach (var p in hull)
            {
                var along = p.X * cos + p.Y * sin;
                var across = p.Y * cos - p.X * sin;
                (left, right) = (Math.Min(left, along), Math.Max(right, along));
                (top, bottom) = (Math.Min(top, across), Math.Max(bottom, across));
            }
            var area = (right - left) * (bottom - top);
            if (area >= least - 1e-6) continue;
            least = area;
            var (u, v) = ((left + right) / 2, (top + bottom) / 2);
            best = new Box(u * cos - v * sin, u * sin + v * cos, right - left, bottom - top, Math.Atan2(sin, cos));
        }
        while (best.Angle > Math.PI / 4) best = best.Turn(3) with { Angle = best.Angle - Math.PI / 2 };
        while (best.Angle <= -Math.PI / 4) best = best.Turn(1);
        return best;
    }

    private static List<(int X, int Y)> Hull(List<(int X, int Y)> points)
    {
        var sorted = points.Distinct().Order().ToArray();
        var hull = new List<(int X, int Y)>();
        for (var pass = 0; pass < 2; pass++)
        {
            var start = hull.Count;
            foreach (var p in sorted)
            {
                while (hull.Count >= start + 2 && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            hull.RemoveAt(hull.Count - 1);
            Array.Reverse(sorted);
        }
        return hull;

        static long Cross((int X, int Y) o, (int X, int Y) a, (int X, int Y) b) => (long)(a.X - o.X) * (b.Y - o.Y) - (long)(a.Y - o.Y) * (b.X - o.X);
    }

    private static double Mean(ReadOnlySpan<float> map, int width, int height, Box box)
    {
        var (sin, cos) = Math.SinCos(box.Angle);
        var reachX = (Math.Abs(cos) * box.Width + Math.Abs(sin) * box.Height) / 2;
        var reachY = (Math.Abs(sin) * box.Width + Math.Abs(cos) * box.Height) / 2;
        double sum = 0;
        var count = 0;
        for (var y = Math.Max(0, (int)(box.Y - reachY)); y < Math.Min(height, box.Y + reachY); y++)
            for (var x = Math.Max(0, (int)(box.X - reachX)); x < Math.Min(width, box.X + reachX); x++)
            {
                var (dx, dy) = (x + 0.5 - box.X, y + 0.5 - box.Y);
                if (Math.Abs(dx * cos + dy * sin) > box.Width / 2 || Math.Abs(dy * cos - dx * sin) > box.Height / 2) continue;
                sum += map[y * width + x];
                count++;
            }
        return count == 0 ? 0 : sum / count;
    }
}
