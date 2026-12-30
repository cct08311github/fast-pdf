using System.Text;
using System.Text.RegularExpressions;

namespace FastPdf.Engine.Word;

/// <summary>Finds the text that stands at the top or bottom of every page, and page numbers in it.</summary>
internal static partial class Repeating
{
    /// <summary>Takes the lines out of the pages and returns them for each page.</summary>
    public static (List<TextLine> Header, List<TextLine> Footer)[] Take(IReadOnlyList<PageLayout> pages, List<Segment>[] segments)
    {
        var result = pages.Select(_ => (Header: new List<TextLine>(), Footer: new List<TextLine>())).ToArray();
        // Ornaments made of signs would only be in the way.
        for (var i = 0; i < pages.Count; i++)
            foreach (var line in Letters.Lines(segments[i]))
                if (line.Baseline < pages[i].Size.Height * 0.13 || line.Baseline > pages[i].Size.Height * 0.87)
                    if (line.Text.EnumerateRunes().Count() > 7 && !line.Text.EnumerateRunes().Any(Rune.IsLetterOrDigit) && !InGrid(pages[i], line, segments[i])) segments[i].RemoveAll(line.Parts.Contains);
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
            // A separate title may stand above the box, or body text just below it.
            var exact = candidates.SelectMany(lines => lines.Select(l => l.Text).Distinct()).GroupBy(t => t)
                .Where(g => g.Count() >= needed).Select(g => g.Key).ToHashSet();
            var grids = candidates.Select((lines, i) => lines.SkipWhile(l => !InGrid(pages[i], l, segments[i]))
                .TakeWhile(l => InGrid(pages[i], l, segments[i])).ToList()).ToArray();
            var boxes = grids.Select((lines, i) =>
            {
                var box = NumberedBox(pages[i], lines, i, top);
                if (box != null || lines.Count != 3) return box;
                // The third row can belong to another table starting inside the margin.
                lines.RemoveAt(2);
                return NumberedBox(pages[i], lines, i, top);
            }).ToArray();
            var repeated = boxes.OfType<string>().GroupBy(key => key).Where(g => g.Count() >= needed).Select(g => g.Key).ToHashSet();
            for (var i = 0; i < candidates.Length; i++)
            {
                // Only from the edge inwards, so that text of the page itself is never taken from the middle.
                var running = boxes[i] is { } key && repeated.Contains(key);
                var found = candidates[i].TakeWhile(l => running && grids[i].Contains(l)
                    || counts[Key(l)] >= needed && (!running || exact.Contains(l.Text)
                        || l == candidates[i][0] && SamePage(l, grids[i])) && !InGrid(pages[i], l, segments[i])).ToList();
                if (!top) found.Reverse();
                var taken = found.SelectMany(l => l.Parts).ToHashSet();
                segments[i].RemoveAll(taken.Contains);
                (top ? result[i].Header : result[i].Footer).AddRange(found);
            }
        }
        return result;

        // A page number can vary, but amounts, dates and other digits on the same line must still match.
        static string Key(TextLine line)
        {
            var text = line.Text;
            var label = PageLabel.Match(text);
            if (!label.Success) label = BareNumber.Match(text);
            var counter = label.Groups[1].Success ? label.Groups[1] : label.Groups[2];
            var key = counter.Success ? text.Remove(counter.Index, counter.Length) : text;
            return $"{(counter.Success ? counter.Index : -1)}|{key}|{line.Baseline / 6:0}";
        }

        // Only an outer number repeating the explicit counter in the box is corroborated.
        static bool SamePage(TextLine line, List<TextLine> grid)
        {
            var label = PageLabel.Match(string.Join('\t', grid.Select(l => l.Text)));
            var digits = label.Groups[1].Success ? label.Groups[1] : label.Groups[2];
            return digits.Success && Digits(line.Text.Trim()) == Digits(digits.Value);
        }
    }

    [GeneratedRegex(@"(?:^|[\t (（])(?:(?:Page(?:[ \t]+|[ \t]*[:：][ \t]*)|(?:頁次|页次|頁碼|页码)[ \t]*[:：]?[ \t]*)([0-9０-９]+)|第[ \t]*([0-9０-９]+)(?:[ \t]*[/／][ \t]*[0-9０-９]+)?[ \t]*[頁页])(?=$|[\t ,，/／)）共])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageLabel { get; }

    [GeneratedRegex(@"^[ \t]*(?:([0-9０-９]+)(?:[ \t]*(?:[/／]|of)[ \t]*[0-9０-９]+)?|[-–—][ \t]*([0-9０-９]+)[ \t]*[-–—])[ \t]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareNumber { get; }

    private static string Digits(string value) => value.All(char.IsAsciiDigit) ? value
        : new string([.. value.Select(c => c is >= '０' and <= '９' ? (char)(c - '０' + '0') : c)]);

    // A compact grid entirely in the margin can itself be a running head. Match the
    // complete text, including every other digit, and the page number's offset.
    private static string? NumberedBox(PageLayout page, List<TextLine> lines, int index, bool top)
    {
        if (lines.Count < 2) return null;
        var text = string.Join('\t', lines.Select(l => l.Text));
        var match = PageLabel.Match(text);
        if (!match.Success) return null;
        var digits = match.Groups[1].Success ? match.Groups[1] : match.Groups[2];
        if (!int.TryParse(Digits(digits.Value), out var number) || number < 1) return null;
        var limit = page.Size.Height * (top ? 0.13 : 0.87);
        var inner = lines[^1];
        var x = inner.Parts[0].Middle;
        var border = page.Rules.Where(r => r.IsLevel && r.X1 < x && r.X2 > x
            && (top ? r.Y1 > inner.Baseline && r.Y1 < limit : r.Y1 < inner.Baseline && r.Y1 > limit))
            .OrderBy(r => Math.Abs(inner.Baseline - r.Y1)).FirstOrDefault();
        if (border.X2 <= border.X1) return null;
        var left = lines.Min(l => l.X);
        var right = lines.Max(l => l.Right);
        if (page.Rules.Any(r => !r.IsLevel && r.X1 >= border.X1 && r.X1 <= border.X2
            && r.Y1 < border.Y1 - 2.5 && r.Y2 > border.Y1 + 2.5
            && (r.Y2 - r.Y1 <= page.Size.Height * 0.74 || r.X1 > left && r.X1 < right))) return null;
        var positions = string.Join(',', lines.Select(l => Math.Round(l.Baseline / 6)));
        return positions + "|" + text.Remove(digits.Index, digits.Length).Insert(digits.Index, $"[{number - index}]");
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
            // Cell outlines may meet at the divider instead of crossing it in one stroke.
            // Match only walls touching this divider and spanning the baseline.
            var walls = new HashSet<double>();
            var adjacent = new List<double>();
            var separateSide = false;
            var continuousSide = false;
            var innerColumn = false;
            foreach (var r in page.Rules)
            {
                if (r.IsLevel || r.X1 < divider.X1 - near || r.X1 > divider.X2 + near
                    || r.Y1 > divider.Y1 + near || r.Y2 < divider.Y1 - near) continue;
                var here = r.Y1 < line.Baseline && r.Y2 > line.Baseline;
                var next = direction < 0 ? r.Y1 < divider.Y1 - near : r.Y2 > divider.Y1 + near;
                if (r.X1 <= divider.X1 + near || r.X1 >= divider.X2 - near)
                {
                    separateSide |= next && !here;
                    continuousSide |= next && here && r.Y2 - r.Y1 <= page.Size.Height * 0.74;
                    if (r.Y2 - r.Y1 > 300) continue;
                }
                else innerColumn |= next;
                if (here) walls.Add(r.X1);
                if (next) adjacent.Add(r.X1);
            }
            if (walls.Count > 0)
            {
                // Separate cell outlines can differ slightly after coordinate transforms.
                adjacent.Sort();
                foreach (var wall in walls)
                {
                    var index = adjacent.BinarySearch(wall - near);
                    if (index < 0) index = ~index;
                    if (index < adjacent.Count && adjacent[index] <= wall + near) return true;
                }
                return false;
            }
            // A spanning title can share a tall table's sides without a column of
            // its own. A side starting at the divider instead separates the rows.
            if (outer is not { } border || !Aligned(border)) return false;
            if (continuousSide && innerColumn) return true;
            if (separateSide) return false;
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

    /// <summary>Only a single, identified counter advancing with the physical pages may become a Word field.</summary>
    public static int? MarkNumbers(IReadOnlyList<(int Page, List<Paragraph> Text)> places)
    {
        var found = new List<(List<Run> Runs, int Index, int At, int Length)>();
        int? start = null;
        foreach (var (page, text) in places)
        {
            if (text.Count == 0) continue;
            var count = found.Count;
            foreach (var paragraph in text)
            {
                var label = PageLabel.Match(paragraph.Text);
                if (!label.Success) label = BareNumber.Match(paragraph.Text);
                if (!label.Success) continue;
                var digits = label.Groups[1].Success ? label.Groups[1] : label.Groups[2];
                var value = Digits(digits.Value);
                // A padded number would lose its leading zeros in a normal PAGE field.
                if (value.Length > 1 && value[0] == '0' || !int.TryParse(value, out var n)) return null;
                start ??= n - page;
                if (start is < 0 or > 1_000_000 || start != n - page) return null;
                var at = digits.Index;
                for (var i = 0; i < paragraph.Runs.Count; i++)
                {
                    var length = paragraph.Runs[i].Text.Length;
                    if (at < length)
                    {
                        if (at + digits.Length > length) return null;
                        found.Add((paragraph.Runs, i, at, digits.Length));
                        break;
                    }
                    at -= length;
                }
            }
            if (found.Count != count + 1) return null;
        }
        if (found.Count < 2) return null;
        foreach (var (runs, i, at, length) in found)
        {
            var run = runs[i];
            runs[i] = run with { Text = run.Text.Substring(at, length), IsPageNumber = true };
            if (at + length < run.Text.Length) runs.Insert(i + 1, run with { Text = run.Text[(at + length)..] });
            if (at > 0) runs.Insert(i, run with { Text = run.Text[..at] });
        }
        return start;
    }
}
