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

    /// <summary>Group similar lines by Kind, but keep the exact spelling of their numbers.</summary>
    private sealed record Line(int Page, int First, string Kind, string[] Words);

    /// <summary>A repeating line: the words of its first occurrence, with # for the number of the page.</summary>
    public sealed record Edge(int Page, bool Top, int First, IReadOnlyList<string> Words);

    /// <returns>For each document: which words of each page are edges, and every repeating line once.</returns>
    public static ((List<bool[]> Skip, List<Edge> Edges) Old, (List<bool[]> Skip, List<Edge> Edges) New) Find((List<PageWords> Pages, PageSize[] Sizes) old, (List<PageWords> Pages, PageSize[] Sizes) @new)
    {
        var (a, b) = (Lines(old.Pages, old.Sizes), Lines(@new.Pages, @new.Sizes));
        var (before, after) = (a.ToLookup(l => l.Kind), b.ToLookup(l => l.Kind));
        var known = new Dictionary<string, int>();
        foreach (var kind in before.Select(g => g.Key).Union(after.Select(g => g.Key)))
            if (Counter([.. before[kind]], [.. after[kind]], old.Pages.Count, @new.Pages.Count) is { } counter) known.Add(kind, counter);
        return (Take(old.Pages, a, known), Take(@new.Pages, b, known));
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
                var text = words.GetRange(first, end - first).Select(w => w.Text).ToArray();
                var kind = string.Join(' ', text.Select(t => Numeric(t) ? "#" : t.StartsWith('#') ? "#" + t : t));
                result.Add(new Line(p, first, (down < 0.5 ? "^" : "_") + kind, text));
            }
        }
        return result;
    }

    // The tokenizer keeps decimal and thousands separators, but also identifiers like 2A.
    private static bool Numeric(string word) => word.Length > 0 && char.IsAsciiDigit(word[0])
        && word.All(c => char.IsAsciiDigit(c) || c is '.' or ',');

    /// <summary>
    /// Index of the page number, or -1 for a fixed line. Keep a line in the text (null) if any other value varies
    /// in either document. Comparing such lines just once would lose both the place and the order of the values.
    /// </summary>
    private static int? Counter(List<Line> a, List<Line> b, int oldPages, int newPages)
    {
        if (!Repeats(a) && !Repeats(b)) return null;
        // Never fold two occurrences on a single page into one, even if the other document repeats normally.
        if (a.DistinctBy(l => l.Page).Count() != a.Count || b.DistinctBy(l => l.Page).Count() != b.Count) return null;
        // A missing occurrence on a shared page is a change. Reflow can add or remove pages
        // at the end even when the cover is unnumbered or the running heads alternate.
        var shared = Math.Min(oldPages, newPages);
        if (a.Count > 0 && b.Count > 0 && !Positions(a).SequenceEqual(Positions(b))) return null;
        IEnumerable<int> Positions(List<Line> lines) => lines.TakeWhile(l => l.Page < shared).Select(l => l.Page);
        var words = (a.FirstOrDefault() ?? b[0]).Words;
        var counter = -1;
        for (var i = 0; i < words.Length; i++)
        {
            if (!Numeric(words[i]) || Fixed(a, i) && Fixed(b, i)) continue;
            if (counter >= 0 || !IsPageNumber(words, i, a, b)) return null;
            counter = i;
        }
        return counter;

        static bool Fixed(List<Line> lines, int i) => lines.Count < 2 || lines.All(l => l.Words[i] == lines[0].Words[i]);
        static bool Repeats(List<Line> lines) => lines.Count >= 2 && lines.Count >= 0.4 * (lines[^1].Page - lines[0].Page + 1);
    }

    private static bool IsPageNumber(string[] words, int i, List<Line> a, List<Line> b)
    {
        var labeled = i > 0 && (words[i - 1].Equals("Page", StringComparison.OrdinalIgnoreCase) ||
            words[i - 1] == "第" && i + 1 < words.Length && words[i + 1] is "頁" or "页");
        if (!labeled)
        {
            // With no label, insist on a page format and the same numbering in both versions.
            var fraction = i == 0 && words.Length == 3 && (words[1] == "/" || words[1].Equals("of", StringComparison.OrdinalIgnoreCase))
                && a.Concat(b).All(l => int.TryParse(l.Words[2], NumberStyles.None, CultureInfo.InvariantCulture, out var total) && total >= Number(l));
            var plain = words.Length == 1 || fraction || i == 1 && words is ["-", _, "-"];
            if (!plain) return false;
            var first = a.FirstOrDefault() ?? b[0];
            var offset = Number(first) - first.Page;
            return (offset == 1 || Number(first) == 1)
                && a.Concat(b).All(l => Number(l) > 0 && Number(l) - l.Page == offset);
        }
        // After a deletion the remaining pages can retain their original numbers, in their original order.
        var (longer, shorter) = a.Count >= b.Count ? (a, b) : (b, a);
        return Counts(longer) && (Counts(shorter) || Subsequence());

        int Number(Line line) => int.TryParse(line.Words[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        bool Counts(List<Line> lines) => lines.Count >= 2 && Number(lines[0]) > 0
            && lines.All(l => Number(l) - l.Page == Number(lines[0]) - lines[0].Page);
        bool Subsequence()
        {
            var matched = 0;
            foreach (var line in longer)
            {
                if (matched == shorter.Count) break;
                if (Number(line) == Number(shorter[matched])) matched++;
            }
            return matched == shorter.Count;
        }
    }

    private static (List<bool[]>, List<Edge>) Take(List<PageWords> pages, List<Line> lines, Dictionary<string, int> known)
    {
        var skip = pages.ConvertAll(p => new bool[p.Words.Count]);
        var edges = new List<Edge>();
        var seen = new HashSet<string>();
        foreach (var line in lines)
        {
            if (!known.TryGetValue(line.Kind, out var counter)) continue;
            skip[line.Page].AsSpan(line.First, line.Words.Length).Fill(true);
            if (!seen.Add(line.Kind)) continue;
            if (counter >= 0) line.Words[counter] = "#";
            edges.Add(new Edge(line.Page, line.Kind[0] == '^', line.First, line.Words));
        }
        return (skip, edges);
    }
}
