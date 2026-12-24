using FastPdf.Engine;

namespace FastPdf.Ocr;

/// <summary>Puts lines in the order in which a person reads them: rows from the top, and columns of running text one after the other.</summary>
internal static class ReadingOrder
{
    private const int LeastColumnLines = 4;

    /// <summary>A line with its place on the page after turning the page upright.</summary>
    private readonly record struct Item(ReadLine Line, double Left, double Top, double Right, double Bottom)
    {
        public double Height => Bottom - Top;
    }

    public static IReadOnlyList<ReadLine> Sort(IReadOnlyList<ReadLine> lines, int turns)
    {
        var items = lines.Select(l =>
        {
            var (sin, cos) = Math.SinCos(l.Angle);
            var (x, y) = (l.X + (l.Width * cos - l.Height * sin) / 2, l.Y + (l.Width * sin + l.Height * cos) / 2);
            (x, y) = turns switch { 1 => (y, -x), 2 => (-x, -y), 3 => (-y, x), _ => (x, y) };
            return new Item(l, x - l.Width / 2, y - l.Height / 2, x + l.Width / 2, y + l.Height / 2);
        }).OrderBy(i => i.Top).ToList();
        var result = new List<ReadLine>();
        if (items.Count == 0) return result;
        var gutter = FindGutter(items);
        if (gutter is not { } at)
        {
            AddRows(items, result);
            return result;
        }
        // Lines across the whole width part the columns into bands.
        var band = new List<Item>();
        foreach (var item in items)
        {
            if (item.Left < at && item.Right > at)
            {
                AddBand(band, at, result);
                band.Clear();
                result.Add(item.Line);
            }
            else band.Add(item);
        }
        AddBand(band, at, result);
        return result;
    }

    private static void AddBand(List<Item> band, double gutter, List<ReadLine> result)
    {
        AddRows(band.Where(i => i.Right <= gutter).ToList(), result);
        AddRows(band.Where(i => i.Right > gutter).ToList(), result);
    }

    /// <summary>The white strip between two columns of running text. The cells of a table are mostly too short to count.</summary>
    private static double? FindGutter(List<Item> items)
    {
        var left = items.Min(i => i.Left);
        var right = items.Max(i => i.Right);
        for (var part = 0.35; part <= 0.65; part += 0.01)
        {
            var at = left + (right - left) * part;
            var before = items.Where(i => i.Right <= at).ToArray();
            var after = items.Where(i => i.Left >= at).ToArray();
            if (items.Count - before.Length - after.Length > items.Count * 0.2) continue;
            if (IsColumn(before, at - left) && IsColumn(after, right - at)) return at;
        }
        return null;

        static bool IsColumn(Item[] lines, double width) => lines.Length >= LeastColumnLines && lines.Count(l => l.Right - l.Left > width * 0.7) >= lines.Length * 0.6;
    }

    private static void AddRows(List<Item> items, List<ReadLine> result)
    {
        var row = new List<Item>();
        foreach (var item in items.OrderBy(i => (i.Top + i.Bottom) / 2))
        {
            // Compared with the first of the row, so that slightly tilted rows do not run into each other.
            if (row.Count > 0 && (item.Top + item.Bottom) / 2 - (row[0].Top + row[0].Bottom) / 2 > Math.Min(item.Height, row[0].Height) * 0.45) Finish();
            row.Add(item);
        }
        Finish();

        void Finish()
        {
            result.AddRange(row.OrderBy(i => i.Left).Select(i => i.Line));
            row.Clear();
        }
    }
}
