using System.Globalization;

namespace FastPdf.Engine.Compare;

/// <summary>
/// Finds the lines that repeat at the top and bottom of pages. When text moves to another page, they would stand in the
/// middle of other sentences, so they are compared on their own, and the numbers of pages not at all.
/// </summary>
internal static class PageEdges
{
    /// <summary>How much of the height of a page counts as its top or bottom.</summary>
    private const double EdgePart = 0.13;
    private const int MostWords = 60;
    /// <summary>How many rows at each edge can repeat. What stands further in belongs to the page, such as the rows of a table.</summary>
    private const int EdgeRows = 2;
    private const double SameRow = 3;

    /// <summary>A line at an edge. Kind is its text with # for each number; Numbers are what stood there.</summary>
    private sealed record Line(int Page, int First, int End, string Kind, double[] Numbers);

    /// <summary>A repeating line: the words of its first occurrence, with # for the number of the page.</summary>
    public sealed record Edge(int Page, bool Top, int First, IReadOnlyList<string> Words);

    /// <returns>For each document: which words of each page are edges, and every repeating line once.</returns>
    public static ((List<bool[]> Skip, List<Edge> Edges) Old, (List<bool[]> Skip, List<Edge> Edges) New) Find((List<PageWords> Pages, PageSize[] Sizes) old, (List<PageWords> Pages, PageSize[] Sizes) @new)
    {
        var lines = new[] { Lines(old.Pages, old.Sizes), Lines(@new.Pages, @new.Sizes) };
        // Which numbers of a kind of line count the pages. A line that one document repeats is one in the other, too.
        var known = new Dictionary<string, bool[]>();
        foreach (var document in lines)
            foreach (var group in document.GroupBy(l => l.Kind))
                if (Counting([.. group]) is { } counting) known[group.Key] = known.TryGetValue(group.Key, out var other) ? [.. counting.Zip(other, (a, b) => a || b)] : counting;
        return (Take(old.Pages, lines[0], known), Take(@new.Pages, lines[1], known));
    }

    private static List<Line> Lines(List<PageWords> pages, PageSize[] sizes)
    {
        var result = new List<Line>();
        for (var p = 0; p < pages.Count; p++)
        {
            var (words, lines) = (pages[p].Words, pages[p].Lines);
            var rows = new List<double>();
            foreach (var line in lines.OrderBy(l => l.Bottom)) if (rows.Count == 0 || line.Bottom - rows[^1] > SameRow) rows.Add(line.Bottom);
            if (rows.Count == 0) continue;
            var (upper, lower) = (rows[Math.Min(EdgeRows, rows.Count) - 1] + SameRow, rows[^Math.Min(EdgeRows, rows.Count)]);
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].Bottom > upper && lines[i].Bottom < lower) continue;
                var end = i + 1 < lines.Count ? lines[i + 1].First : words.Count;
                var (first, down) = (lines[i].First, lines[i].Bottom / sizes[p].Height);
                if (end - first is 0 or > MostWords || down is > EdgePart and < 1 - EdgePart) continue;
                var text = words.GetRange(first, end - first).ConvertAll(w => w.Text);
                result.Add(new Line(p, first, end, (down < 0.5 ? "^" : "_") + string.Join(' ', text.Select(t => Number(t) is not null ? "#" : t.StartsWith('#') ? "#" + t : t)), [.. text.Select(Number).OfType<double>()]));
            }
        }
        return result;
    }

    private static double? Number(string text) => char.IsAsciiDigit(text[0]) && double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>
    /// For each number of the line, whether it counts the pages. No result when the line does not repeat often enough,
    /// or a number changes in another way: then it is an ordinary line, such as a total.
    /// </summary>
    private static bool[]? Counting(List<Line> group)
    {
        const double oftenEnough = 0.4, mostSteps = 0.7;
        var lines = group.DistinctBy(l => l.Page).ToList();
        if (lines.Count < 2 || lines.Count != group.Count || lines.Count < oftenEnough * (lines[^1].Page - lines[0].Page + 1)) return null;
        var counting = new bool[lines[0].Numbers.Length];
        for (var i = 0; i < counting.Length; i++)
        {
            if (lines.All(l => l.Numbers[i] == lines[0].Numbers[i])) continue;
            var right = 0;
            for (var n = 1; n < lines.Count; n++)
            {
                var step = lines[n].Numbers[i] - lines[n - 1].Numbers[i];
                if (step == lines[n].Page - lines[n - 1].Page) right++;
            }
            if (right < mostSteps * (lines.Count - 1)) return null;
            counting[i] = true;
        }
        return counting;
    }

    private static (List<bool[]>, List<Edge>) Take(List<PageWords> pages, List<Line> lines, Dictionary<string, bool[]> known)
    {
        var skip = pages.ConvertAll(p => new bool[p.Words.Count]);
        var edges = new List<Edge>();
        var seen = new HashSet<string>();
        foreach (var line in lines)
        {
            if (!known.TryGetValue(line.Kind, out var counting)) continue;
            skip[line.Page].AsSpan(line.First, line.End - line.First).Fill(true);
            var number = 0;
            var words = pages[line.Page].Words.GetRange(line.First, line.End - line.First).ConvertAll(w => Number(w.Text) is null || !counting[number++] ? w.Text : "#");
            if (seen.Add(line.Kind[0] + string.Join(' ', words))) edges.Add(new Edge(line.Page, line.Kind[0] == '^', line.First, words));
        }
        return (skip, edges);
    }
}
