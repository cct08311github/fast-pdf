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
        && word.IndexOf('.') == word.LastIndexOf('.') && word.All(c => char.IsAsciiDigit(c) || c is '.' or ',');

    /// <summary>
    /// Index of the page number, or -1 for a fixed line. Keep a line in the text (null) if any other value varies
    /// in either document. Comparing such lines just once would lose both the place and the order of the values.
    /// </summary>
    private static int? Counter(List<Line> a, List<Line> b, int oldPages, int newPages)
    {
        if (!Repeats(a) && !Repeats(b)) return null;
        // Never fold two occurrences on a single page into one, even if the other document repeats normally.
        if (a.DistinctBy(l => l.Page).Count() != a.Count || b.DistinctBy(l => l.Page).Count() != b.Count) return null;
        var fixedNumber = false;
        var words = (a.FirstOrDefault() ?? b[0]).Words;
        var counter = -1;
        for (var i = 0; i < words.Length; i++)
        {
            if (!Numeric(words[i])) continue;
            if (Fixed(a, i) && Fixed(b, i))
            {
                // Keep the total as text, but moving the last numbered page is not a missing amount.
                if (counter < 0 || i != counter + 2 || !HasTotal(words, counter, a, b)) fixedNumber = true;
                continue;
            }
            if (counter >= 0 || !IsPageNumber(words, i, a, b)) return null;
            counter = i;
        }
        // A chapter may grow at the expense of the next one. A hole in a run, a missing
        // first or last occurrence, or any other fixed numeric value still needs comparison.
        var shared = Math.Min(oldPages, newPages);
        if (a.Count > 0 && b.Count > 0 && !Positions(a).SequenceEqual(Positions(b))
            && (fixedNumber || !Contiguous(a) || !Contiguous(b)
                || (a[0].Page == 0) != (b[0].Page == 0)
                || (a[^1].Page == oldPages - 1) != (b[^1].Page == newPages - 1))) return null;
        return counter;

        static bool Contiguous(List<Line> lines) => lines.Count == lines[^1].Page - lines[0].Page + 1;
        IEnumerable<int> Positions(List<Line> lines) => lines.TakeWhile(l => l.Page < shared).Select(l => l.Page);

        static bool Fixed(List<Line> lines, int i) => lines.Count < 2 || lines.All(l => l.Words[i] == lines[0].Words[i]);
        static bool Repeats(List<Line> lines) => lines.Count >= 2 && lines.Count >= 0.4 * (lines[^1].Page - lines[0].Page + 1);
    }

    private static int Number(Line line, int i) =>
        int.TryParse(line.Words[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static bool HasTotal(string[] words, int i, List<Line> a, List<Line> b) =>
        i + 2 < words.Length && (words[i + 1] == "/" || words[i + 1].Equals("of", StringComparison.OrdinalIgnoreCase))
        && a.Concat(b).All(l => Number(l, i) > 0 && Number(l, i + 2) >= Number(l, i));

    private static bool IsPageNumber(string[] words, int i, List<Line> a, List<Line> b)
    {
        var labeled = i > 0 && (Page(words[i - 1]) || words[i - 1] == "第" && i + 1 < words.Length
            && (words[i + 1] is "頁" or "页" || i + 3 < words.Length && words[i + 3] is "頁" or "页" && HasTotal(words, i, a, b)))
            || i == 2 && words.Length == 3 && Page(words[0]) && words[1] == "|"
            || i == 0 && words.Length == 3 && words[1] == "|" && Page(words[2]);
        if (!labeled)
        {
            // With no label, insist on a page format and the same numbering in both versions.
            var fraction = i == 0 && words.Length == 3 && HasTotal(words, i, a, b);
            var plain = words.Length == 1 || fraction || i == 1 && words.Length == 3 && words[0] is "-" or "–" or "—" && words[2] == words[0];
            if (!plain) return false;
            var first = a.FirstOrDefault() ?? b[0];
            var offset = Number(first) - first.Page;
            var sameExcerpt = a.Count > 0 && a.Select(l => l.Page).SequenceEqual(b.Select(l => l.Page));
            return (offset == 1 || Number(first) == 1 || sameExcerpt)
                && a.Concat(b).All(l => Number(l) > 0 && Number(l) - l.Page == offset);
        }
        // After a deletion the remaining pages can retain their original numbers, in their original order.
        var (longer, shorter) = a.Count >= b.Count ? (a, b) : (b, a);
        // A section may restart at 1. Unexplained gaps must match exactly.
        return Counts(longer) && (Counts(shorter) || Subsequence())
            || a.Count == b.Count && a.All(l => Number(l) > 0) && a.Select(Number).SequenceEqual(b.Select(Number))
            || Sections(a) is var count && count > 1 && count == Sections(b);

        static bool Page(string word) => word.Equals("Page", StringComparison.OrdinalIgnoreCase);
        int Number(Line line) => PageEdges.Number(line, i);
        int Sections(List<Line> lines)
        {
            var previous = 0;
            var count = 0;
            foreach (var line in lines)
            {
                var n = Number(line);
                if (n == 1 && previous != 1) count++;
                else if (n <= 0 || n - 1 != previous) return 0;
                previous = n;
            }
            return count;
        }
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
