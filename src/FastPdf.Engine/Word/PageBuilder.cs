namespace FastPdf.Engine.Word;

/// <summary>Turns what stands on a page into paragraphs, tables, pictures and columns.</summary>
internal static class PageBuilder
{
    /// <summary>Parts of a page that become pictures, with the text that belongs to each.</summary>
    public static List<(PageRect Area, bool WithText)> Pictures(PageLayout page)
    {
        var whole = page.Size.Width * page.Size.Height;
        var result = new List<(PageRect Area, bool WithText)>();
        // A page whose letters cannot be read, or stand below each other, is only a picture.
        if (IsUpright(page.Glyphs) || page.Unreadable > 10 && page.Unreadable > page.Glyphs.Count / 4) return [(new PageRect(0, 0, page.Size.Width, page.Size.Height), true)];
        var images = new List<PageRect>();
        foreach (var image in page.Images)
        {
            var area = Clip(image.Bounds, page.Size);
            if (area.Width < 4 || area.Height < 4) continue;
            // A picture behind a page of text is a scan with recognised text, or a background.
            if (area.Width * area.Height > whole * 0.7)
            {
                if (TextIn(area) <= 30) result.Add((area, true));
                continue;
            }
            images.Add(area);
        }
        // Drawings: shapes with curves or slanted lines, and everything that touches them.
        var clusters = new List<(PageRect Area, int Count, bool Tilted)>();
        foreach (var drawing in page.Drawings) Add(Clip(drawing, page.Size), 1);
        foreach (var letter in page.Tilted) Add(Clip(letter, page.Size), 1, tilted: true);
        foreach (var chart in Charts(page)) Add(chart, 3);
        foreach (var image in images)
        {
            // Keep the image on its own until a drawing that really contains it has qualified.
            if (!result.Any(r => Contains(r.Area, image))) result.Add((image, false));
            if (clusters.Any(c => Touch(c.Area, image, 3))) Add(image, 1);
        }
        if (clusters.Count > 0)
            foreach (var fill in page.Fills)
                if (clusters.Any(c => Touch(c.Area, fill.Area, 1)) && fill.Area.Width * fill.Area.Height < whole * 0.4) Add(fill.Area, 1);
        // Straight lines that touch a drawing belong to it, and so do the letters that stand at its edges.
        foreach (var rule in clusters.Count > 0 ? page.Rules : [])
            if (new PageRect(rule.X1, rule.Y1, rule.X2 - rule.X1, rule.Y2 - rule.Y1) is var line && line.Width < page.Size.Width * 0.6 && clusters.Any(c => Touch(c.Area, line, 1))) Add(line, 0);
        foreach (var (bounds, count, tilted) in clusters)
        {
            var area = Widen(bounds);
            if (tilted || area.Width > 24 && area.Height > 24 && area.Width * area.Height < whole * 0.75 && (count > 2 || TextIn(area) < 20))
            {
                // The drawing shows the pictures in it.
                if (result.Any(r => r.WithText && Contains(r.Area, area))) continue;
                result.RemoveAll(r => Contains(area, r.Area));
                result.Add((Clip(new PageRect(area.X - 1, area.Y - 1, area.Width + 2, area.Height + 2), page.Size), true));
            }
        }
        return result;

        static bool Contains(PageRect outer, PageRect inner) => inner.X >= outer.X && inner.Y >= outer.Y &&
            inner.X + inner.Width <= outer.X + outer.Width && inner.Y + inner.Height <= outer.Y + outer.Height;

        int TextIn(PageRect area) => page.Glyphs.Count(g => g.X > area.X && g.X < area.X + area.Width && g.Baseline > area.Y && g.Baseline < area.Y + area.Height);

        PageRect Widen(PageRect area)
        {
            const double near = 4, most = 60;
            double left = area.X, right = area.X + area.Width;
            foreach (var glyph in page.Glyphs.Where(g => g.Baseline > area.Y && g.Baseline < area.Y + area.Height).OrderByDescending(g => g.X))
                if (glyph.X < left && glyph.Right > left - near && glyph.X > area.X - most) left = glyph.X;
            foreach (var glyph in page.Glyphs.Where(g => g.Baseline > area.Y && g.Baseline < area.Y + area.Height).OrderBy(g => g.X))
                if (glyph.Right > right && glyph.X < right + near && glyph.Right < area.X + area.Width + most) right = glyph.Right;
            return area with { X = left, Width = right - left };
        }

        void Add(PageRect area, int count, bool tilted = false)
        {
            for (var i = clusters.Count - 1; i >= 0; i--)
                if (Touch(clusters[i].Area, area, 12))
                {
                    area = Join(area, clusters[i].Area);
                    count += clusters[i].Count;
                    tilted |= clusters[i].Tilted;
                    clusters.RemoveAt(i);
                    i = clusters.Count;
                }
            clusters.Add((area, count, tilted));
        }
    }

    /// <summary>
    /// Charts whose bars are rectangles. Bars stand on one line and have different lengths, while the coloured cells of a table are equally high.
    /// </summary>
    private static List<PageRect> Charts(PageLayout page)
    {
        const int least = 3, light = 235;
        const double thinnest = 3, labels = 16;
        var bars = page.Fills.Where(f => f.Color is not { R: > light, G: > light, B: > light } && f.Area is { Width: > thinnest, Height: > thinnest } && f.Area.Width < page.Size.Width * 0.7 && f.Area.Height < page.Size.Height * 0.7
            && !page.Glyphs.Any(g => (g.X + g.Right) / 2 > f.Area.X && (g.X + g.Right) / 2 < f.Area.X + f.Area.Width && g.Baseline > f.Area.Y && g.Baseline - g.Size * 0.3 < f.Area.Y + f.Area.Height)).Select(f => f.Area).ToList();
        var result = new List<PageRect>();
        if (bars.Count < least) return result;
        var standing = bars.GroupBy(b => Math.Round(b.Y + b.Height)).Select(g => (Bars: g.ToList(), Lengths: g.Select(b => b.Height), Widths: g.Select(b => b.Width), Places: g.Select(b => b.X)));
        var lying = bars.GroupBy(b => Math.Round(b.X)).Select(g => (Bars: g.ToList(), Lengths: g.Select(b => b.Width), Widths: g.Select(b => b.Height), Places: g.Select(b => b.Y)));
        static int Different(IEnumerable<double> values) => values.Select(v => Math.Round(v)).Distinct().Count();
        foreach (var group in standing.Concat(lying))
        {
            if (Different(group.Places) < least || Different(group.Lengths) < least || group.Widths.Max() - group.Widths.Min() > 1) continue;
            var area = group.Bars.Aggregate(Join);
            // The lines behind the bars and the axes.
            foreach (var rule in page.Rules.OrderBy(r => Math.Abs(r.Y1 - area.Y)))
                if (new PageRect(rule.X1, rule.Y1, rule.X2 - rule.X1, rule.Y2 - rule.Y1) is var line && Touch(area, line, 30) && line.Width < page.Size.Width * 0.85) area = Join(area, line);
            foreach (var bar in bars.Where(b => Touch(area, b, 1))) area = Join(area, bar);
            var under = page.Glyphs.Where(g => g.X > area.X - 20 && g.Right < area.X + area.Width + 20 && g.Baseline > area.Y + area.Height && g.Baseline < area.Y + area.Height + labels).ToList();
            if (under.Count > 0) area = area with { Height = under.Max(g => g.Baseline + g.Size * 0.25) - area.Y };
            result.Add(area);
        }
        return result;
    }

    /// <summary>Whether the text runs from top to bottom.</summary>
    private static bool IsUpright(IReadOnlyList<Glyph> glyphs)
    {
        const int least = 20;
        var letters = glyphs.Where(g => g.Text != " ").ToList();
        var down = letters.Zip(letters.Skip(1), (a, b) => Letters.IsAsian(a.Text) && Math.Abs(b.X - a.X) < a.Size * 0.6 && b.Baseline - a.Baseline > a.Size * 0.7 && b.Baseline - a.Baseline < a.Size * 2).Count(x => x);
        return down > least && down > letters.Count / 2;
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
        blocks.AddRange(pictures);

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
                var columns = parts.Select((p, i) => Fill(p, places[i].Left, places[i].Right, gutter.Top - 20, end,
                    i == 0 ? double.MinValue : (places[i - 1].Right + places[i].Left) / 2, i == parts.Count - 1 ? double.MaxValue : (places[i].Right + places[i + 1].Left) / 2)).ToList();
                bands.Add(new Band { Left = places[0].Left, Right = places[^1].Right, Top = middle.Min(s => s.Top), Columns = columns, Places = places });
                Split([.. text.Where(s => s.Baseline > gutter.Bottom)], end, bottom);
                return;
            }
            var one = Fill(text, left, right, top, bottom);
            if (one.Count > 0) bands.Add(new Band { Left = left, Right = right, Top = one[0].Area.Y, Columns = [one], Places = [(left, right)] });
        }

        // Where most lines of a column end. A few letters may stick out.
        static double Usual(List<Segment> column) => column.Select(s => s.Right).OrderDescending().ElementAt(Math.Min(column.Count / 12, column.Count - 1));

        // A picture with text next to it keeps its place on the page.
        Picture Beside(Picture picture, List<Segment> text, double middle)
        {
            var beside = text.Where(s => s.Baseline > picture.Area.Y + 2 && s.Top < picture.Area.Y + picture.Area.Height - 2).ToList();
            if (beside.Count == 0 && picture.Area.Height <= page.Size.Height * 0.7) return picture;
            return new Picture
            {
                Area = picture.Area, Png = picture.Png, Floating = true,
                Alone = beside.All(s => s.X > picture.Area.X + picture.Area.Width - 2 || Math.Abs(s.Middle - middle) < 4),
            };
        }

        // Everything in one column, from top to bottom.
        List<Block> Fill(List<Segment> text, double from, double to, double top, double bottom, double first = double.MinValue, double last = double.MaxValue)
        {
            var all = blocks.Where(b => b.Area.Y + b.Area.Height / 2 >= top && b.Area.Y + b.Area.Height / 2 < bottom && b.Area.X + b.Area.Width / 2 is var middle && middle > first && middle <= last).ToList();
            blocks.RemoveAll(all.Contains);
            for (var i = 0; i < all.Count; i++)
                if (all[i] is Picture picture) all[i] = Beside(picture, text, (from + to) / 2);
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
        // Something can lie far beside the page, so the steps are counted: next to a very large number, 2 is nothing.
        var step = Math.Max(2, (right - left) / 5000);
        var steps = (int)Math.Min(3000, (right - left) * 0.6 / step);
        for (var i = 0; i <= steps; i++) Look(left + (right - left) * 0.2 + i * step);
        return best;

        void Look(double x)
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
                // Unless they are many: then the other side has a picture there.
                var early = run.Where(s => s.Baseline <= top).ToList();
                if (early.Count >= least - 1 && early.Average(s => s.Width) > Math.Min(Width(one), Width(two)) * 0.6) top = double.MinValue;
                // One column can end above the start of the other.
                if (one[^1].Baseline <= top || two[^1].Baseline <= top) return;
                most = to - from;
                best = (x, run.Where(s => s.Baseline > top).Min(s => s.Baseline) - 0.1, run[^1].Baseline + 0.1);
            }
        }

        static double Width(List<Segment> column) => column.Max(s => s.Right) - column.Min(s => s.X);

        // Running text fills most lines of its column.
        static bool Full(List<Segment> column)
        {
            var width = Width(column);
            return column.Count(s => s.Width > width * 0.7) >= column.Count * 0.5 && column.Average(s => s.Width / s.Size) > 11;
        }
    }
}
