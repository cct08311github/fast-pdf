namespace FastPdf.Engine.Word;

/// <summary>Finds tables: from their lines, or from text that stands in columns.</summary>
internal static class TableFinder
{
    private const double Near = 2.5;

    /// <summary>Word cannot have more.</summary>
    private const int MostColumns = 63;

    /// <summary>Places along one direction, in order. Values closer than <see cref="Near"/> are one place.</summary>
    private static List<double> Places(IEnumerable<double> values)
    {
        var places = new List<double>();
        foreach (var value in values.Order())
            if (places.Count == 0 || value - places[^1] > Near) places.Add(value);
        return places;
    }

    /// <summary>A table made of lines. Null when the lines do not make one.</summary>
    public static Table? FromRules(List<Rule> rules, List<Segment> segments, IReadOnlyList<(PageRect Area, PdfColor Color)> fills)
    {
        var level = rules.Where(r => r.IsLevel).ToList();
        // The corners of some tables are drawn as small squares, which are no lines.
        var upright = rules.Where(r => !r.IsLevel && r.Y2 - r.Y1 > Math.Max(2, r.Width * 1.5)).ToList();
        if (level.Count < 2 || upright.Count < 1) return null;
        var ys = Places(level.Select(r => r.Y1));
        var xs = Places(upright.Select(r => r.X1).Append(level.Min(r => r.X1)).Append(level.Max(r => r.X2)));
        var (lined, walls) = (ys.ToHashSet(), xs.ToHashSet());
        AddColumns(xs, ys, segments);
        AddRows(xs, ys, segments);
        int rows = ys.Count - 1, columns = xs.Count - 1;
        const int most = 400;
        // A single box around a few lines, such as a notice.
        const double highestBox = 300;
        if (rows < 1 || columns < 1 || rows * columns < 2 && ys[^1] - ys[0] > highestBox || rows > most || columns > MostColumns) return null;

        // Whether there is a line on the left of a cell, or above it.
        var beside = new bool[rows, columns + 1];
        var above = new bool[rows + 1, columns];
        foreach (var line in upright)
            for (var c = 0; c <= columns; c++)
                if (Math.Abs(line.X1 - xs[c]) <= Near)
                    for (var r = 0; r < rows; r++)
                        if (line.Y1 <= (ys[r] + ys[r + 1]) / 2 && line.Y2 >= (ys[r] + ys[r + 1]) / 2) beside[r, c] = true;
        foreach (var line in level)
            for (var r = 0; r <= rows; r++)
                if (Math.Abs(line.Y1 - ys[r]) <= Near)
                    for (var c = 0; c < columns; c++)
                        if (line.X1 <= (xs[c] + xs[c + 1]) / 2 && line.X2 >= (xs[c] + xs[c + 1]) / 2) above[r, c] = true;

        var inside = segments.Where(s => s.Middle > xs[0] && s.Middle < xs[^1] && InRows(s, ys[0], ys[^1])).ToList();
        if (inside.Count == 0) return null;
        // A field stays on the line with its label. A label to either side can overlap
        // just part of the field's height without belonging to a row.
        if (rows * columns == 1 && segments.Any(s => (s.Middle <= xs[0] || s.Middle >= xs[^1]) &&
            s.Baseline > ys[0] && s.Top < ys[^1])) return null;
        // Places without a line, which only the text shows, also divide cells. Text that crosses one keeps its cells together.
        var (wallShown, lineShown) = ((bool[,])beside.Clone(), (bool[,])above.Clone());
        for (var r = 0; r < rows; r++)
            for (var c = 1; c < columns; c++)
                if (!walls.Contains(xs[c]) && !inside.Any(s => s.X < xs[c] - 1 && s.Right > xs[c] + 1 && InRows(s, ys[r], ys[r + 1]))) beside[r, c] = true;
        for (var r = 1; r < rows; r++)
            for (var c = 0; c < columns; c++)
                if (!lined.Contains(ys[r])) above[r, c] = true;
        var used = new bool[rows, columns];
        var table = new List<(double, List<Cell>)>();
        for (var r = 0; r < rows; r++) table.Add((ys[r + 1] - ys[r], []));
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < columns; c++)
            {
                if (used[r, c]) continue;
                int right = c + 1, bottom = r + 1;
                while (right < columns && !beside[r, right] && !used[r, right]) right++;
                while (bottom < rows && Enumerable.Range(c, right - c).All(i => !above[bottom, i] && !used[bottom, i])
                    && Enumerable.Range(c + 1, right - c - 1).All(i => !beside[bottom, i])) bottom++;
                double x1 = xs[c], x2 = xs[right], y1 = ys[r], y2 = ys[bottom];
                var text = inside.Where(s => s.Middle > x1 && s.Middle <= x2 && InRows(s, y1, y2)).ToList();
                var paragraphs = Paragraphs.Build(Letters.Lines(text), x1, x2, inCell: true);
                var (centered, before) = (false, 0d);
                if (text.Count > 0)
                {
                    double over = text.Min(s => s.Top) - y1, under = y2 - text.Max(s => s.Bottom);
                    centered = Math.Abs(over - under) < Math.Max(3, (y2 - y1) * 0.12);
                    before = Math.Max(0, over);
                }
                if (paragraphs.Count > 0) paragraphs[0].Before = centered ? 0 : before;
                Fit(paragraphs, y2 - y1 - 1);
                var fill = Color(x1, x2, (y1 + y2) / 2);
                for (var row = r; row < bottom; row++)
                {
                    for (var i = c; i < right; i++) used[row, i] = true;
                    table[row].Item2.Add(new Cell
                    {
                        Column = c, Span = right - c, Fill = fill, Centered = centered, StartsMerge = row == r && bottom > r + 1, ContinuesAbove = row > r,
                        Text = row == r ? paragraphs : [], Top = row == r && lineShown[r, c], Bottom = row == bottom - 1 && lineShown[bottom, c], LeftEdge = wallShown[r, c], RightEdge = wallShown[r, right],
                    });
                }
            }
        foreach (var (_, cells) in table) cells.Sort((a, b) => a.Column.CompareTo(b.Column));
        segments.RemoveAll(inside.Contains);
        return new Table
        {
            Area = new PageRect(xs[0], ys[0], xs[^1] - xs[0], ys[^1] - ys[0]), Left = xs[0], Rows = table, LineColor = Usual(rules),
            Widths = [.. Enumerable.Range(0, columns).Select(i => xs[i + 1] - xs[i])],
        };

        // Some programs colour a cell in several pieces.
        PdfColor? Color(double from, double to, double y)
        {
            var found = new[] { 0.1, 0.5, 0.9 }.Select(part => from + (to - from) * part).Select(x =>
                fills.Where(f => f.Area.X <= x && f.Area.X + f.Area.Width >= x && f.Area.Y <= y && f.Area.Y + f.Area.Height >= y).Select(f => (PdfColor?)f.Color).LastOrDefault()).Distinct().ToList();
            return found.Count == 1 ? found[0] : null;
        }
    }

    // Use the same point for the outer border and each cell. Only text assigned to a row
    // may be removed from the page's remaining paragraphs.
    private static bool InRows(Segment s, double top, double bottom)
    {
        var y = s.Baseline - s.Size * 0.35;
        return y > top && y <= bottom;
    }

    private static PdfColor Usual(List<Rule> rules) => rules.Count == 0 ? default : rules.GroupBy(r => r.Color).MaxBy(g => g.Count())!.Key;

    /// <summary>Finds columns between the lines of a table, when only the text shows them.</summary>
    private static void AddColumns(List<double> xs, List<double> ys, List<Segment> segments)
    {
        for (var c = xs.Count - 2; c >= 0; c--)
        {
            var lines = Letters.Lines(segments.Where(s => s.Middle > xs[c] && s.Middle < xs[c + 1] && InRows(s, ys[0], ys[^1])));
            if (lines.Count < 3) continue;
            if (lines.Count(l => l.Parts.Count > 1) < lines.Count * 0.5) continue;
            // Headings can reach over several columns, so the usual lines decide.
            var full = lines.Where(l => l.Parts.Count > 1).GroupBy(l => l.Parts.Count).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().ToList();
            if (full.Count < 3) continue;
            xs.InsertRange(c + 1, full.Aggregate(Gaps(full[0]), Narrow).OrderBy(g => g.From).Select(g => (g.From + g.To) / 2));
        }
    }

    /// <summary>Finds rows between the lines of a table, when lists of numbers stand beside each other.</summary>
    private static void AddRows(List<double> xs, List<double> ys, List<Segment> segments)
    {
        for (var r = ys.Count - 2; r >= 0; r--)
        {
            var inside = segments.Where(s => s.Middle > xs[0] && s.Middle < xs[^1] && InRows(s, ys[r], ys[r + 1])).ToList();
            var lines = Letters.Lines(inside);
            if (lines.Count < 2 || lines.Any(l => l.Parts.Count < 3)) continue;
            var filled = xs.Zip(xs.Skip(1)).Count(x => inside.Any(s => s.Middle > x.First && s.Middle <= x.Second));
            if (lines.Average(l => l.Parts.Count) < filled * 0.8 || inside.Count(s => s.Text.Count(char.IsDigit) * 2 >= s.Text.Length) < inside.Count * 0.5) continue;
            // Letters of very different sizes can overlap. Word does not open a file with a row of less than no height.
            var between = lines.Zip(lines.Skip(1), (a, b) => (a.Bottom + b.Top) / 2).ToArray();
            double[] all = [ys[r], .. between, ys[r + 1]];
            if (all.Zip(all.Skip(1)).All(p => p.Second > p.First)) ys.InsertRange(r + 1, between);
        }
    }

    /// <summary>Makes the text at most as high as its cell, so that the row does not grow.</summary>
    private static void Fit(List<Paragraph> text, double height)
    {
        var over = text.Sum(p => p.Before + p.LineHeight * p.LineCount) - height;
        if (text.Count == 0 || over <= 0) return;
        var less = Math.Min(over, text[0].Before);
        text[0].Before -= less;
        if (over - less <= 0.1) return;
        var lines = text.Sum(p => p.LineHeight * p.LineCount);
        var part = Math.Max(0.5, (lines - (over - less)) / lines);
        foreach (var paragraph in text) paragraph.LineHeight = Math.Max(paragraph.Size * 1.02, paragraph.LineHeight * part);
    }

    /// <summary>Tables without lines: neighbouring lines of text with the same columns, such as a list of amounts.</summary>
    public static List<Table> FromText(List<Segment> segments, IReadOnlyList<Rule> rules, IReadOnlyList<(PageRect Area, PdfColor Color)> fills)
    {
        var lines = Letters.Lines(segments);
        var tables = new List<Table>();
        for (var start = 0; start < lines.Count; start++)
        {
            if (!Wide(lines[start])) continue;
            var end = start + 1;
            var many = 1;
            var gutters = Gaps(lines[start]);
            for (var next = start + 1; next < lines.Count; next++)
            {
                if (lines[next].Baseline - lines[next - 1].Baseline > Math.Max(lines[next].Size, lines[next - 1].Size) * 3.2) break;
                var narrower = Narrow(gutters, lines[next]);
                if (narrower.Count == 0 || !Wide(lines[next]) && next - end >= 2) break;
                gutters = narrower;
                if (!Wide(lines[next])) continue;
                end = next + 1;
                many++;
            }
            if (many < 3) continue;
            // A heading or total line between the rows can be part of the table, but the lines after the last full row are not.
            var rows = lines.GetRange(start, end - start);
            gutters = rows.Aggregate(Gaps(rows[0]), Narrow);
            if (gutters.Count is 0 or >= MostColumns || !Tabular(rows)) continue;
            tables.Add(Make(rows, gutters, rules, fills));
            var taken = rows.SelectMany(r => r.Parts).ToHashSet();
            segments.RemoveAll(taken.Contains);
            start = end - 1;
        }
        return tables;

        static bool Wide(TextLine line) => line.Parts.Count > 1 && !IsMarker(line);
        // A number and a tab at the start of a paragraph.
        static bool IsMarker(TextLine line) => line.Parts.Count == 2 && Paragraphs.IsMarker(line.Parts[0].Text);
    }

    private static List<(double From, double To)> Gaps(TextLine line) =>
        [.. line.Parts.Zip(line.Parts.Skip(1), (a, b) => (a.Right, b.X))];

    /// <summary>The gaps that stay empty with one more line.</summary>
    private static List<(double From, double To)> Narrow(List<(double From, double To)> gaps, TextLine line)
    {
        const double least = 5;
        var result = new List<(double, double)>();
        foreach (var (from, to) in gaps)
        {
            var pieces = new List<(double From, double To)> { (from, to) };
            foreach (var part in line.Parts)
                pieces = [.. pieces.SelectMany(p => new[] { (p.From, Math.Min(p.To, part.X)), (Math.Max(p.From, part.Right), p.To) }).Where(p => p.Item2 - p.Item1 >= least)];
            result.AddRange(pieces.Distinct());
        }
        // Gaps at the side of all text are no gaps between columns.
        return result;
    }

    /// <summary>Two columns of running text also have a gap, but their lines are long and full.</summary>
    private static bool Tabular(List<TextLine> rows)
    {
        var cells = rows.SelectMany(r => r.Parts).ToList();
        var digits = cells.Count(c => c.Text.Count(char.IsDigit) * 2 >= c.Text.Length);
        var wide = rows.Max(r => r.Right) - rows.Min(r => r.X);
        var most = rows.Max(r => r.Parts.Count);
        return most > 2 || digits >= cells.Count / 4 || cells.Average(c => c.Width) < wide * 0.3;
    }

    private static Table Make(List<TextLine> rows, List<(double From, double To)> gutters, IReadOnlyList<Rule> rules, IReadOnlyList<(PageRect Area, PdfColor Color)> fills)
    {
        double left = rows.Min(r => r.X), right = rows.Max(r => r.Right);
        gutters = [.. gutters.OrderBy(g => g.From)];
        var padding = Math.Min(4, gutters.Min(g => g.To - g.From) / 2.5);
        var level = rules.Where(r => r.IsLevel && r.X2 - r.X1 > 10 && r.X2 > left && r.X1 < right).ToList();
        foreach (var rule in level.Where(r => r.Y1 > rows[0].Top - rows[0].Size && r.Y1 < rows[^1].Bottom + rows[^1].Size * 2)) (left, right) = (Math.Min(left, rule.X1 + padding), Math.Max(right, rule.X2 - padding));
        double[] xs = [left - padding, .. gutters.Select(g => (g.From + g.To) / 2), right + padding];
        // Each row reaches halfway to the next one.
        var ys = new double[rows.Count + 1];
        ys[0] = rows[0].Top - 2;
        for (var i = 1; i < rows.Count; i++) ys[i] = (rows[i - 1].Bottom + rows[i].Top) / 2;
        ys[^1] = rows[^1].Bottom + 2;
        for (var i = 1; i < ys.Length; i++) ys[i] = Math.Max(ys[i], ys[i - 1] + 1);
        var result = new List<(double, List<Cell>)>();
        for (var r = 0; r < rows.Count; r++)
        {
            var cells = new List<Cell>();
            for (var c = 0; c < xs.Length - 1; c++)
            {
                var text = rows[r].Parts.Where(p => p.Middle > xs[c] && p.Middle <= xs[c + 1]).ToList();
                double x1 = xs[c], x2 = xs[c + 1], middle = (x1 + x2) / 2;
                // How the text stands is decided by the whole column.
                var column = rows.SelectMany(l => l.Parts).Where(p => p.Middle > x1 && p.Middle <= x2).ToList();
                var alignment = Edge(column, r);
                var paragraphs = Paragraphs.Build(Letters.Lines(text), x1 + padding, x2 - padding, inCell: true, alignment);
                Fit(paragraphs, ys[r + 1] - ys[r]);
                bool Ruled(double from, double to) => level.Any(l => l.Y1 >= from && l.Y1 <= to && l.X1 < middle && l.X2 > middle);
                var top = r == 0 ? rows[0].Top - rows[0].Size : rows[r - 1].Baseline + 0.5;
                var bottom = r == rows.Count - 1 ? rows[r].Bottom + rows[r].Size * 2 : rows[r + 1].Top + 1;
                cells.Add(new Cell
                {
                    Column = c, Centered = true, Text = paragraphs, Top = Ruled(top, rows[r].Top + 1), Bottom = Ruled(rows[r].Baseline + 0.5, bottom),
                    Fill = fills.Where(f => f.Area.X <= middle && f.Area.X + f.Area.Width >= middle && f.Area.Y <= rows[r].Baseline - rows[r].Size * 0.3 && f.Area.Y + f.Area.Height >= rows[r].Baseline - rows[r].Size * 0.3)
                        .Select(f => (PdfColor?)f.Color).LastOrDefault(),
                });
            }
            result.Add((ys[r + 1] - ys[r], cells));
        }
        return new Table
        {
            Area = new PageRect(xs[0], ys[0], xs[^1] - xs[0], ys[^1] - ys[0]), Left = xs[0], Rows = result, Padding = padding, LineColor = Usual(level),
            Widths = [.. xs.Zip(xs.Skip(1), (a, b) => b - a)],
        };

        static Alignment Edge(List<Segment> column, int row)
        {
            if (column.Count < 2) return Alignment.Left;
            double Spread(Func<Segment, double> place) => column.Select(place).Order().ToArray() is var v ? v[v.Length * 4 / 5] - v[v.Length / 5] : 0;
            double l = Spread(s => s.X), r = Spread(s => s.Right), m = Spread(s => s.Middle);
            return l <= Math.Min(r, m) + 1 ? Alignment.Left : r <= m + 1 ? Alignment.Right : Alignment.Center;
        }
    }
}
