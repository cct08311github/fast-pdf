namespace FastPdf.Engine.Word;

/// <summary>Turns what stands on a page into paragraphs, tables, pictures and columns.</summary>
internal static class PageBuilder
{
    /// <summary>Parts of a page that become pictures, with the text that belongs to each.</summary>
    public static List<(PageRect Area, bool WithText)> Pictures(PageLayout page)
    {
        var whole = page.Size.Width * page.Size.Height;
        var result = new List<(PageRect Area, bool WithText)>();
        // A page whose letters cannot be read is only a picture.
        if (page.Unreadable > 10 && page.Unreadable > page.Glyphs.Count / 4) return [(new PageRect(0, 0, page.Size.Width, page.Size.Height), true)];
        var images = new List<PageRect>();
        foreach (var image in page.Images)
        {
            var area = Clip(image.Bounds, page.Size);
            if (area.Width < 4 || area.Height < 4) continue;
            // A picture behind a page of text is a scan with recognised text, or a background.
            if (area.Width * area.Height > whole * 0.7 && page.Glyphs.Count > 30) continue;
            images.Add(area);
        }
        // Drawings: shapes with curves or slanted lines, and everything that touches them.
        var clusters = new List<(PageRect Area, int Count)>();
        foreach (var drawing in page.Drawings) Add(Clip(drawing, page.Size), 1);
        foreach (var image in images)
            if (clusters.Any(c => Touch(c.Area, image, 3))) Add(image, 1);
            else result.Add((image, false));
        if (clusters.Count > 0)
            foreach (var fill in page.Fills)
                if (clusters.Any(c => Touch(c.Area, fill.Area, 1)) && fill.Area.Width * fill.Area.Height < whole * 0.4) Add(fill.Area, 1);
        foreach (var (area, count) in clusters)
            if (area.Width > 24 && area.Height > 24 && area.Width * area.Height < whole * 0.75 && (count > 2 || TextIn(area) < 20))
                result.Add((new PageRect(area.X - 1, area.Y - 1, area.Width + 2, area.Height + 2), true));
        return result;

        int TextIn(PageRect area) => page.Glyphs.Count(g => g.X > area.X && g.X < area.X + area.Width && g.Baseline > area.Y && g.Baseline < area.Y + area.Height);

        void Add(PageRect area, int count)
        {
            for (var i = clusters.Count - 1; i >= 0; i--)
                if (Touch(clusters[i].Area, area, 6))
                {
                    area = Join(area, clusters[i].Area);
                    count += clusters[i].Count;
                    clusters.RemoveAt(i);
                    i = clusters.Count;
                }
            clusters.Add((area, count));
        }
    }

    public static bool Touch(PageRect a, PageRect b, double near) =>
        a.X - near < b.X + b.Width && b.X - near < a.X + a.Width && a.Y - near < b.Y + b.Height && b.Y - near < a.Y + a.Height;

    private static PageRect Join(PageRect a, PageRect b)
    {
        double x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        return new PageRect(x, y, Math.Max(a.X + a.Width, b.X + b.Width) - x, Math.Max(a.Y + a.Height, b.Y + b.Height) - y);
    }

    private static PageRect Clip(PageRect a, PageSize size)
    {
        double x = Math.Max(0, a.X), y = Math.Max(0, a.Y);
        return new PageRect(x, y, Math.Max(0, Math.Min(size.Width, a.X + a.Width) - x), Math.Max(0, Math.Min(size.Height, a.Y + a.Height) - y));
    }

    /// <param name="left">Where the text of the document starts, and <paramref name="right"/> where it ends.</param>
    public static WordPage Build(PageLayout page, List<Segment> segments, List<Picture> pictures, double left, double right)
    {
        var blocks = new List<Block>();
        var rules = page.Rules.Where(r => !pictures.Any(p => Inside(r, p.Area))).ToList();
        foreach (var group in Connected(rules))
            if (TableFinder.FromRules(group, segments, page.Fills) is { } table)
            {
                blocks.Add(table);
                rules.RemoveAll(group.Contains);
            }
        foreach (var picture in pictures)
            blocks.Add(segments.Any(s => s.Middle < picture.Area.X + picture.Area.Width + 200 && s.Baseline > picture.Area.Y + 2 && s.Top < picture.Area.Y + picture.Area.Height - 2)
                ? new Picture { Area = picture.Area, Png = picture.Png, Floating = true } : picture);

        var bands = new List<Band>();
        Split(segments, 0, page.Size.Height);
        return new WordPage { Size = page.Size, Bands = bands };

        void Split(List<Segment> text, double top, double bottom)
        {
            if (Gutter(text) is { } gutter)
            {
                Split([.. text.Where(s => s.Baseline < gutter.Top)], top, gutter.Top);
                var middle = text.Where(s => s.Baseline >= gutter.Top && s.Baseline <= gutter.Bottom).ToList();
                var parts = new List<List<Segment>> { middle.Where(s => s.Middle < gutter.X).ToList(), middle.Where(s => s.Middle >= gutter.X).ToList() };
                for (var i = 0; i < parts.Count && parts.Count < 4; i++)
                    if (Gutter(parts[i]) is { } more && more.Bottom - more.Top > (gutter.Bottom - gutter.Top) * 0.8)
                    {
                        var part = parts[i];
                        parts[i] = part.Where(s => s.Middle < more.X).ToList();
                        parts.Insert(i + 1, part.Where(s => s.Middle >= more.X).ToList());
                        i--;
                    }
                var places = parts.Select(p => (Left: p.Min(s => s.X), Right: Usual(p))).ToList();
                var end = text.Any(s => s.Baseline > gutter.Bottom) ? gutter.Bottom : bottom;
                var columns = parts.Select((p, i) => Fill(p, places[i].Left, places[i].Right, gutter.Top - 20, end)).ToList();
                bands.Add(new Band { Left = places[0].Left, Right = places[^1].Right, Top = middle.Min(s => s.Top), Columns = columns, Places = places });
                Split([.. text.Where(s => s.Baseline > gutter.Bottom)], end, bottom);
                return;
            }
            var one = Fill(text, left, right, top, bottom);
            if (one.Count > 0) bands.Add(new Band { Left = left, Right = right, Top = one[0].Area.Y, Columns = [one], Places = [(left, right)] });
        }

        // Where most lines of a column end. A few letters may stick out.
        static double Usual(List<Segment> column) => column.Select(s => s.Right).OrderDescending().ElementAt(Math.Min(column.Count / 12, column.Count - 1));

        // Everything in one column, from top to bottom.
        List<Block> Fill(List<Segment> text, double from, double to, double top, double bottom)
        {
            var all = blocks.Where(b => b.Area.Y + b.Area.Height / 2 >= top && b.Area.Y + b.Area.Height / 2 < bottom && b.Area.X + b.Area.Width / 2 > from - 30 && b.Area.X + b.Area.Width / 2 < to + 30).ToList();
            blocks.RemoveAll(all.Contains);
            text = [.. text];
            all.AddRange(TableFinder.FromText(text, rules, page.Fills));
            // Text between two other blocks is read on its own.
            var walls = all.Where(b => b is not Picture { Floating: true }).OrderBy(b => b.Area.Y).ToList();
            var lines = Letters.Lines(text);
            var at = 0;
            for (var i = 0; i <= walls.Count; i++)
            {
                var end = i < walls.Count ? walls[i].Area.Y + 1 : double.MaxValue;
                var count = lines.Skip(at).TakeWhile(l => l.Baseline <= end + (i < walls.Count && walls[i] is Table ? 0 : 3)).Count();
                all.AddRange(Paragraphs.Build(lines.GetRange(at, count), from, to));
                at += count;
            }
            all.Sort((a, b) => a.Area.Y.CompareTo(b.Area.Y));
            Space(all, from, top);
            foreach (var paragraph in all.OfType<Paragraph>())
                paragraph.RuleBelow = rules.Any(r => r.IsLevel && r.X2 - r.X1 > (to - from) * 0.6 && r.X1 < paragraph.Area.X + 20 && r.Y1 > paragraph.Area.Y + paragraph.Area.Height - 2 && r.Y1 < paragraph.Area.Y + paragraph.Area.Height + 9);
            return all;
        }
    }

    /// <summary>Sets the empty space between blocks to what it is on the page.</summary>
    private static void Space(List<Block> blocks, double left, double top)
    {
        Block? last = null;
        var bottom = top;
        foreach (var block in blocks)
        {
            double start = block.Area.Y, end = block.Area.Y + block.Area.Height;
            switch (block)
            {
                case Paragraph p:
                    // The first line's height reaches above its letters, and the last one's below them.
                    var over = p.LineHeight * 0.8 - p.Size * 0.86;
                    p.Before = last is null ? 0 : Math.Max(0, start - over - bottom);
                    end = p.Area.Y + p.Size * 0.86 + p.LineHeight * (p.LineCount - 1 + 0.2);
                    break;
                case Table t:
                    t.Left = t.Area.X - left;
                    if (last is Paragraph above) above.After = Math.Max(0, start - bottom);
                    break;
                case Picture { Floating: false } picture:
                    picture.Left = Math.Max(0, picture.Area.X - left);
                    picture.Before = last is null ? 0 : Math.Max(0, start - bottom);
                    break;
                case Picture: continue;
            }
            last = block;
            bottom = end;
        }
    }

    private static bool Inside(Rule rule, PageRect area) => rule.X1 >= area.X - 1 && rule.X2 <= area.X + area.Width + 1 && rule.Y1 >= area.Y - 1 && rule.Y2 <= area.Y + area.Height + 1;

    /// <summary>Lines that touch each other.</summary>
    private static List<List<Rule>> Connected(List<Rule> rules)
    {
        const double near = 2.5;
        const int most = 6000;
        if (rules.Count > most) return [];
        var groups = new List<(PageRect Area, List<Rule> Rules)>();
        foreach (var rule in rules)
        {
            var area = new PageRect(rule.X1, rule.Y1, rule.X2 - rule.X1, rule.Y2 - rule.Y1);
            var joined = new List<Rule> { rule };
            for (var i = groups.Count - 1; i >= 0; i--)
                if (Touch(groups[i].Area, area, near) && groups[i].Rules.Any(o => Touch(new PageRect(o.X1, o.Y1, o.X2 - o.X1, o.Y2 - o.Y1), new PageRect(rule.X1, rule.Y1, rule.X2 - rule.X1, rule.Y2 - rule.Y1), near)))
                {
                    area = Join(area, groups[i].Area);
                    joined.AddRange(groups[i].Rules);
                    groups.RemoveAt(i);
                }
            groups.Add((area, joined));
        }
        return [.. groups.Select(g => g.Rules)];
    }

    /// <summary>An empty strip between two columns of running text.</summary>
    private static (double X, double Top, double Bottom)? Gutter(List<Segment> text)
    {
        const int least = 5;
        const double half = 4;
        if (text.Count < least * 2) return null;
        double left = text.Min(s => s.X), right = text.Max(s => s.Right);
        var rows = text.OrderBy(s => s.Baseline).ToList();
        (double X, double Top, double Bottom)? best = null;
        var most = 0;
        for (var x = left + (right - left) * 0.2; x < right - (right - left) * 0.2; x += 2)
        {
            var start = 0;
            for (var i = 0; i <= rows.Count; i++)
            {
                if (i < rows.Count && !(rows[i].X < x + half && rows[i].Right > x - half)) continue;
                if (i - start > most) Try(start, i);
                start = i + 1;
            }

            void Try(int from, int to)
            {
                var run = rows.GetRange(from, to - from);
                var one = run.Where(s => s.Right < x).ToList();
                var two = run.Where(s => s.X > x).ToList();
                if (one.Count < least || two.Count < least || !Full(one) || !Full(two)) return;
                // Rows that only one side has at the ends belong to the text above or below.
                var top = Math.Max(one.Min(s => s.Baseline), two.Min(s => s.Baseline)) - run[0].Size * 2;
                most = to - from;
                best = (x, run.Where(s => s.Baseline > top).Min(s => s.Baseline) - 0.1, run[^1].Baseline + 0.1);
            }
        }
        return best;

        // Running text fills most lines of its column.
        static bool Full(List<Segment> column)
        {
            double width = column.Max(s => s.Right) - column.Min(s => s.X);
            return column.Count(s => s.Width > width * 0.7) >= column.Count * 0.5 && column.Average(s => s.Glyphs.Count) > 12;
        }
    }
}
