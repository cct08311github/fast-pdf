using System.Text.RegularExpressions;

namespace FastPdf.Engine.Word;

/// <summary>Finds the text that stands at the top or bottom of every page, and page numbers in it.</summary>
internal static partial class Repeating
{
    [GeneratedRegex("[0-9]+")]
    private static partial Regex Number { get; }

    /// <summary>Takes the lines out of the pages and returns them for each page.</summary>
    public static (List<TextLine> Header, List<TextLine> Footer)[] Take(IReadOnlyList<PageLayout> pages, List<Segment>[] segments)
    {
        var result = pages.Select(_ => (Header: new List<TextLine>(), Footer: new List<TextLine>())).ToArray();
        // Ornaments made of signs would only be in the way.
        for (var i = 0; i < pages.Count; i++)
            foreach (var line in Letters.Lines(segments[i]))
                if (line.Baseline < pages[i].Size.Height * 0.13 || line.Baseline > pages[i].Size.Height * 0.87)
                    if (line.Text.Length > 7 && !line.Text.Any(char.IsLetterOrDigit) && !InGrid(pages[i], line, segments[i])) segments[i].RemoveAll(line.Parts.Contains);
        if (pages.Count == 1) Alone(pages[0], segments[0], result[0].Footer);
        if (pages.Count < 2) return result;
        foreach (var top in new[] { true, false })
        {
            var candidates = segments.Select((s, i) =>
            {
                var height = pages[i].Size.Height;
                var lines = Letters.Lines(s).Where(l => top ? l.Baseline < height * 0.13 : l.Baseline > height * 0.87);
                return (top ? lines : lines.Reverse()).Take(3).ToList();
            }).ToArray();
            var counts = new Dictionary<string, int>();
            for (var i = 0; i < candidates.Length; i++)
                foreach (var key in candidates[i].Select(Key).Distinct()) counts[key] = counts.GetValueOrDefault(key) + 1;
            var needed = pages.Count < 4 ? pages.Count : Math.Max(3, pages.Count * 2 / 5);
            for (var i = 0; i < candidates.Length; i++)
            {
                // Only from the edge inwards, so that text of the page itself is never taken from the middle.
                var found = candidates[i].TakeWhile(l => counts[Key(l)] >= needed && !InGrid(pages[i], l, segments[i])).ToList();
                if (!top) found.Reverse();
                var taken = found.SelectMany(l => l.Parts).ToHashSet();
                segments[i].RemoveAll(taken.Contains);
                (top ? result[i].Header : result[i].Footer).AddRange(found);
            }
        }
        return result;

        static string Key(TextLine line) => $"{Number.Replace(line.Text, "#")}|{line.Baseline / 6:0}";
    }

    // A box can be a running head. Look for a shared divider and an occupied row next to
    // it, not just another rule somewhere inside the page frame.
    private static bool InGrid(PageLayout page, TextLine line, List<Segment> segments)
    {
        const double near = 2.5;
        return HasRows(line.Parts[0].Middle) || line.Parts.Count > 1 && HasRows(line.Parts[^1].Middle);

        bool HasRows(double x)
        {
            Rule? top = null, bottom = null;
            foreach (var r in page.Rules)
            {
                if (!r.IsLevel || r.X1 >= x || r.X2 <= x) continue;
                if (r.Y1 < line.Baseline)
                {
                    if (top is null || r.Y1 > top.Value.Y1) top = r;
                }
                else if (bottom is null || r.Y1 < bottom.Value.Y1) bottom = r;
            }
            return top is { } upper && Adjacent(upper, bottom, -1) || bottom is { } lower && Adjacent(lower, top, 1);
        }

        bool Adjacent(Rule divider, Rule? outer, int direction)
        {
            // An internal column crossing the divider suffices even if a page break
            // left the top or bottom border open. Ignore the sides of the page frame.
            if (page.Rules.Any(r => !r.IsLevel && r.X1 > divider.X1 + near && r.X1 < divider.X2 - near
                && r.Y1 < Math.Min(line.Baseline, divider.Y1 - near) && r.Y2 > Math.Max(line.Baseline, divider.Y1 + near))) return true;
            if (outer is not { } border || !Aligned(border)) return false;
            var height = Math.Abs(border.Y1 - divider.Y1);
            if (height is < 3 or > 300) return false;
            var gap = double.PositiveInfinity;
            foreach (var r in page.Rules)
            {
                if (!r.IsLevel || !Aligned(r)) continue;
                var delta = direction * (r.Y1 - divider.Y1);
                if (delta > near) gap = Math.Min(delta, gap);
            }
            return gap >= height * 0.6 && gap <= height * 1.6 && segments.Any(s =>
                s.Middle > divider.X1 && s.Middle < divider.X2 && direction * (s.Baseline - divider.Y1) > 0
                && direction * (s.Baseline - divider.Y1) < gap);

            bool Aligned(Rule rule) => Math.Abs(rule.X1 - divider.X1) <= near && Math.Abs(rule.X2 - divider.X2) <= near;
        }
    }

    /// <summary>On a single page, short text far below everything else is its footer.</summary>
    private static void Alone(PageLayout page, List<Segment> segments, List<TextLine> footer)
    {
        var lines = Letters.Lines(segments);
        if (lines.Count < 3 || lines[^1] is var last && (last.Baseline < page.Size.Height * 0.88 || last.Top - lines[^2].Baseline < last.Size * 1.2)) return;
        if (InGrid(page, last, segments)) return;
        footer.Add(last);
        segments.RemoveAll(last.Parts.Contains);
    }

    /// <summary>Changes the number that counts the pages into a place holder. The difference to the count is the first number.</summary>
    public static int? MarkNumbers(IReadOnlyList<(int Page, List<Paragraph> Text)> places)
    {
        var numbers = places.Where(p => p.Text.Count > 0).Select(p => (p.Page, Values: p.Text.SelectMany(t => t.Runs).SelectMany(r => Number.Matches(r.Text)).Select(m => long.TryParse(m.Value, out var v) ? v : -1).ToArray())).ToList();
        if (numbers.Count < 2) return null;
        var least = numbers.Min(n => n.Values.Length);
        for (var i = 0; i < least; i++)
        {
            var start = numbers[0].Values[i] - numbers[0].Page;
            // Word cannot start below zero, so such numbers stay as they are.
            if (start is < 0 or > 1_000_000 || numbers.Any(n => n.Values[i] - n.Page != start)) continue;
            foreach (var (_, text) in places)
            {
                var seen = 0;
                foreach (var paragraph in text)
                    for (var r = 0; r < paragraph.Runs.Count; r++)
                        paragraph.Runs[r] = paragraph.Runs[r] with { Text = Number.Replace(paragraph.Runs[r].Text, m => seen++ == i ? Run.PageNumber : m.Value) };
            }
            return (int)start;
        }
        return null;
    }
}
