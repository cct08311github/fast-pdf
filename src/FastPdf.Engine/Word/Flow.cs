using System.Text;

namespace FastPdf.Engine.Word;

/// <summary>Finds text that runs on from one column or page to the next, so that Word can break it by itself.</summary>
internal static class Flow
{
    private const string Ends = "。．.!?！？：:；;";

    /// <summary>Joins paragraphs that were cut by the end of a column or page. <see cref="Band.Flows"/> says where breaks are not needed.</summary>
    public static void Connect(List<WordPage> pages)
    {
        List<Block>? before = null;
        Band? last = null;
        WordPage? previous = null;
        var tableAtBottom = false;
        foreach (var page in pages)
        {
            // A continuation may be consumed, so remember the position on the physical page first.
            var reachesBottom = page.Bands.LastOrDefault()?.Columns.LastOrDefault()?.LastOrDefault() is Table end
                && end.Area.Y + end.Area.Height > page.Size.Height * 0.75;
            for (var b = 0; b < page.Bands.Count; b++)
            {
                var band = page.Bands[b];
                // Word makes the columns above a new section equally long, unless their ends are fixed.
                var free = b == page.Bands.Count - 1;
                List<Block>? continued = null;
                for (var c = 0; c < band.Columns.Count; c++)
                {
                    var column = band.Columns[c];
                    if (c > 0 && free && Full(band.Columns[c - 1], page))
                    {
                        Join(band.Columns[c - 1], column);
                        band.Flows.Add(c);
                    }
                    if (c == 0 && b == 0 && last is not null && before is not null && band.Columns.Count == last.Columns.Count && Close(band, last))
                    {
                        var joined = Join(before, column) || JoinTables(before, column, tableAtBottom, page.Size.Height);
                        if (joined || band.Columns.Count > 1 && Full(before, previous!)) band.Flows.Add(0);
                        // A page consisting only of the continuation now has no blocks of its own.
                        if (joined && band.Columns.Count == 1 && column.Count == 0) continued = before;
                    }
                }
                (last, before) = free ? (band, continued ?? band.Columns[^1]) : (null, null);
            }
            if (page.Bands.Count == 0) (last, before) = (null, null);
            previous = page;
            tableAtBottom = reachesBottom;
        }
    }

    private static bool Close(Band a, Band b) => a.Places.Zip(b.Places).All(p => Math.Abs(p.First.Left - p.Second.Left) < 4 && Math.Abs(p.First.Right - p.Second.Right) < 4);

    /// <summary>Whether the column goes down as far as the page has text.</summary>
    private static bool Full(List<Block> column, WordPage page)
    {
        if (column.Count == 0) return false;
        var bottom = page.Bands.SelectMany(b => b.Columns).SelectMany(c => c).Max(b => b.Area.Y + b.Area.Height);
        var end = column.Max(b => b.Area.Y + b.Area.Height);
        const double fewLines = 40;
        return end > bottom - fewLines && end > page.Size.Height * 0.75;
    }

    private static bool Join(List<Block> before, List<Block> after)
    {
        if (before.Count == 0 || after.Count == 0 || before[^1] is not Paragraph one || after[0] is not Paragraph two) return false;
        if (!one.EndsFull || one.RuleBelow || one.Bullet && two.Left < one.Left - 2 || two.Bullet || one.Heading > 0 || two.Heading > 0 || two.FirstLine > 2 || Paragraphs.HasMarker(two.Text) || Math.Abs(one.Size - two.Size) > 0.6
            || one.Runs.Count == 0 || two.Runs.Count == 0 || two.Alignment is Alignment.Center or Alignment.Right || one.Alignment is Alignment.Center or Alignment.Right) return false;
        var text = one.Runs[^1].Text;
        if (text.Length == 0 || two.Runs[0].Text.Length == 0 || Ends.Contains(text[^1])) return false;
        var next = two.Runs[0].Text[0];
        if (text[^1] == '\u00AD') one.Runs[^1] = one.Runs[^1] with { Text = text[..^1] };
        else if (!Letters.IsAsian(text[^1]) && !Letters.IsAsian(next))
        {
            if (text[^1] == '-' && text.Length > 1 && char.IsLetter(text[^2]) && char.IsLower(next)) text = text[..^1];
            else if (text[^1] is not ('-' or ' ')) text += " ";
            one.Runs[^1] = one.Runs[^1] with { Text = text };
        }
        one.Runs.AddRange(two.Runs);
        one.Right = Math.Max(0, one.Right);
        one.EndsFull = two.EndsFull;
        one.RuleBelow = two.RuleBelow;
        one.After = two.After;
        after.RemoveAt(0);
        return true;
    }

    /// <summary>A table that goes on at the top of the next page. Its heading is not repeated in the text, because Word can show it again.</summary>
    private static bool JoinTables(List<Block> before, List<Block> after, bool atBottom, double height)
    {
        if (before.Count == 0 || after.Count == 0 || before[^1] is not Table one || after[0] is not Table two || one.Widths.Length != two.Widths.Length) return false;
        if (Math.Abs(one.Left - two.Left) > 4 || one.Widths.Zip(two.Widths).Any(w => Math.Abs(w.First - w.Second) > 4)) return false;
        // Equal widths alone do not connect separate short tables. A repeated row is evidence of
        // continuation, but it is not necessarily a heading.
        if (one.Rows.Count == 0 || two.Rows.Count == 0) return false;
        var first = one.Rows[0].Cells;
        var next = two.Rows[0].Cells;
        var matches = SameText(first, next) && first.Any(Filled);
        if (!matches && (!atBottom || two.Area.Y > height * 0.25
            || two.Rows.Count > 1 && Labels(first, allowNumbers: true) && Labels(next, allowNumbers: true)
                && HasPlainText(two.Rows[1].Cells)
                && first.Select(Filled).SequenceEqual(next.Select(Filled))
                && !first.Zip(next).Any(p => HasLetter(p.First) && IsValue(p.Second)))) return false;
        // Matching bold text can be data too. Only a visibly grouped title provides evidence
        // that the labels below it also belong to the heading.
        var limit = one.HeadRows > 0 ? one.HeadRows : 5;
        var headings = 0;
        while (headings < Math.Min(limit, Math.Min(one.Rows.Count, two.Rows.Count) - 1)
            && SameHeading(one.Rows[headings].Cells, two.Rows[headings].Cells)) headings++;
        // A bold group can precede the first regular data row. The continuation may
        // consist solely of a repeated title and a bold total.
        if (one.HeadRows == 0 && headings > 0 && one.Rows.Skip(headings).Any(r => HasPlainText(r.Cells)))
        {
            var established = 1;
            while (established < headings && Group(one, established) && Group(two, established)) established++;
            one.HeadRows = headings = established;
        }
        // A later page can end with just the heading and a bold total. Keep partial matches as data.
        if (headings != one.HeadRows) headings = 0;
        one.Rows.AddRange(two.Rows.Skip(headings));
        after.RemoveAt(0);
        return true;

        static bool HasPlainText(List<Cell> row) => row.SelectMany(c => c.Text).SelectMany(p => p.Runs)
            .Any(r => !r.Look.Bold && !string.IsNullOrWhiteSpace(r.Text));

        static bool SameHeading(List<Cell> first, List<Cell> next) => SameText(first, next) && Labels(first) && Labels(next);

        static bool SameText(List<Cell> first, List<Cell> next) => first.Count > 0 && first.Count == next.Count && first.Zip(next).All(pair =>
            pair.First.Column == pair.Second.Column && pair.First.Span == pair.Second.Span
            && Text(pair.First) == Text(pair.Second));

        static string Text(Cell cell) => string.Join(' ', cell.Text.Select(p => p.Text.Trim())).Trim();

        static bool Filled(Cell cell) => cell.Text.Any(p => !string.IsNullOrWhiteSpace(p.Text));
        static bool HasLetter(Cell cell) => cell.Text.Any(p => p.Text.EnumerateRunes().Any(Rune.IsLetter));
        static bool IsValue(Cell cell) => !HasLetter(cell) && cell.Text.Any(p => p.Text.EnumerateRunes().Any(Rune.IsNumber));

        static bool Group(Table table, int i) => table.Rows[i - 1].Cells.Count < table.Rows[i].Cells.Count
            && table.Rows[i - 1].Cells.Any(c => c.Span > 1);

        // A blank corner or a % column is common. Require a letter somewhere, no numeric
        // codes (including superscripts) and no cells that continue into the next row.
        static bool Labels(List<Cell> cells, bool allowNumbers = false) => !cells.Any(c => c.StartsMerge || c.ContinuesAbove)
            && cells.SelectMany(c => c.Text).Any(p => p.Text.EnumerateRunes().Any(Rune.IsLetter))
            && cells.SelectMany(c => c.Text).SelectMany(p => p.Runs).All(r => string.IsNullOrWhiteSpace(r.Text)
                || r.Look.Bold && (allowNumbers || !r.Text.EnumerateRunes().Any(Rune.IsNumber)));
    }
}
