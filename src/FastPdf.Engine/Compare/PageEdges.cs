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
    /// <summary>A side of a page with more lines than this has no edge there, or a made file could stall the comparison.</summary>
    private const int MostLines = 40;
    private const double SameRow = 3;

    /// <summary>Group similar lines by Kind, but keep the exact spelling of their numbers.</summary>
    private sealed record Line(int Page, int First, string Kind, string[] Words);

    /// <summary>A repeating line: the words of its first occurrence, with # for the number of the page.</summary>
    public sealed record Edge(int Page, bool Top, int First, IReadOnlyList<string> Words, bool Moved = false, int Counter = -1);

    /// <returns>For each document: which words of each page are edges, and every repeating line once.</returns>
    public static ((List<bool[]> Skip, List<Edge> Edges) Old, (List<bool[]> Skip, List<Edge> Edges) New) Find((List<PageWords> Pages, PageSize[] Sizes) old, (List<PageWords> Pages, PageSize[] Sizes) @new, CancellationToken ct)
    {
        var (a, b) = (Lines(old.Pages, old.Sizes, ct), Lines(@new.Pages, @new.Sizes, ct));
        var (before, after) = (a.ToLookup(l => l.Kind), b.ToLookup(l => l.Kind));
        var oldAt = a.ToLookup(l => (l.Page, l.Kind[0]), l => l.Kind);
        var newAt = b.ToLookup(l => (l.Page, l.Kind[0]), l => l.Kind);
        // The body of each page, made when first needed.
        var (oldBody, newBody) = (new string?[]?[old.Pages.Count], new string?[]?[@new.Pages.Count]);
        long[]? oldOffsets = null, newOffsets = null;
        var known = new Dictionary<string, int>();
        var moved = new Dictionary<string, HashSet<int>>();
        foreach (var kind in before.Select(g => g.Key).Union(after.Select(g => g.Key)))
        {
            ct.ThrowIfCancellationRequested();
            List<Line> left = [.. before[kind]], right = [.. after[kind]];
            if (Counter(left, right) is not { } counter) continue;
            if (!Aligned(left, right, counter))
            {
                // An identical repeated value on different pages can anchor the text diff
                // on the value instead of on the body. Report the actual removals and additions.
                if (counter >= 0 || !Contiguous(left) || !Contiguous(right) || !left[0].Words.SequenceEqual(right[0].Words)) continue;
                var changed = left.Select(l => l.Page).ToHashSet();
                changed.SymmetricExceptWith(right.Select(l => l.Page));
                if (!left.Any(l => changed.Contains(l.Page)) || !right.Any(l => changed.Contains(l.Page))) continue;
                moved.Add(kind, changed);
            }
            known.Add(kind, counter);
        }
        return (Take(old.Pages, a, known, moved), Take(@new.Pages, b, known, moved));

        static bool Contiguous(List<Line> lines) => lines.Count == lines[^1].Page - lines[0].Page + 1;

        bool Aligned(List<Line> left, List<Line> right, int counter)
        {
            // A complete replacement is compared once as an edge. Otherwise compare
            // the actual pages, not just the prefix shared by two differently sized files.
            if (left.Count == 0 || right.Count == 0 || left.Count == old.Pages.Count && right.Count == @new.Pages.Count) return true;
            if (old.Pages.Count == @new.Pages.Count && left.Select(l => l.Page).SequenceEqual(right.Select(l => l.Page))) return true;
            if (Alternates(left) && Alternates(right) && left[0].Page == right[0].Page
                && Math.Abs((old.Pages.Count - left[^1].Page) - (@new.Pages.Count - right[^1].Page)) <= 1)
            {
                // Odd and even heads must have the same partner, with no missing occurrence.
                var side = left[0].Kind[0];
                var p = left[0].Page;
                var partner = oldAt[(p + 1, side)].Except(oldAt[(p, side)]).Intersect(newAt[(p + 1, side)].Except(newAt[(p, side)]));
                return partner.Any(k => left.SkipLast(1).All(l => oldAt[(l.Page + 1, side)].Contains(k))
                    && right.SkipLast(1).All(l => newAt[(l.Page + 1, side)].Contains(k)));
            }
            // Allow a numbered run to grow before a cover. Both unnumbered margins
            // and every internal gap must be preserved. Losing a label is a real change.
            var title = counter < 0 && !left[0].Words.Any(t => t.Any(char.IsDigit));
            if ((title || counter >= 0 && PageOnly(left[0].Words, counter))
                && left[0].Page == right[0].Page && old.Pages.Count - left[^1].Page == @new.Pages.Count - right[^1].Page
                && Gaps(left).SequenceEqual(Gaps(right))) return true;
            if (!Contiguous(left) || !Contiguous(right)) return false;

            // New front matter can shift an entire run even when the body was edited.
            // Do not use this shortcut for repeated data, shortened runs or internal gaps.
            if (left.Count == right.Count && left[0].Page != right[0].Page
                && right[0].Page - left[0].Page == @new.Pages.Count - old.Pages.Count
                && (title || counter >= 0 && PageOnly(left[0].Words, counter))
                && PagesAddedBefore(left, right[0].Page - left[0].Page)) return true;

            // Chapter boundaries can move. The words carrying this title must still be
            // the same, in order, even if they crossed a page break. In doubt keep the row.
            // Identical paragraphs may occur in different places. Anchor the run in the
            // document's body, from at least one end, without rescanning every prefix.
            oldOffsets ??= Offsets(old, oldBody);
            newOffsets ??= Offsets(@new, newBody);
            // The cheap conditions come first: the same number of words, and the anchor.
            var (from, to) = (left[0].Page, right[0].Page);
            if (oldOffsets[left[^1].Page + 1] - oldOffsets[from] != newOffsets[right[^1].Page + 1] - newOffsets[to]) return false;
            if (oldOffsets[from] != newOffsets[to]
                && oldOffsets[^1] - oldOffsets[left[^1].Page + 1] != newOffsets[^1] - newOffsets[right[^1].Page + 1]) return false;

            var any = false;
            var (now, at) = (Body(@new, newBody, to), 0);
            for (var p = from; p <= left[^1].Page; p++)
                foreach (var word in Body(old, oldBody, p))
                {
                    if (at == now.Length) (now, at) = (Body(@new, newBody, ++to), 0);
                    if (word != now[at++]) return false;
                    any |= word != null;
                }
            return any;

            // The counts alone also fit pages added after a run that itself moved. Require the body
            // of one of its pages to have moved by the same distance.
            bool PagesAddedBefore(List<Line> run, int shift)
            {
                foreach (var line in run)
                {
                    var body = Body(old, oldBody, line.Page);
                    if (body.Any(w => w != null) && body.SequenceEqual(Body(@new, newBody, line.Page + shift))) return true;
                }
                return false;
            }

            static IEnumerable<(int, int)> Gaps(List<Line> lines)
            {
                for (var i = 1; i < lines.Count; i++)
                    if (lines[i].Page != lines[i - 1].Page + 1) yield return (lines[i - 1].Page, lines[i].Page);
            }

            static bool Alternates(List<Line> lines) => lines.Count >= 2 && lines.Select((l, i) => l.Page - i * 2).All(p => p == lines[0].Page);
            static bool PageOnly(string[] words, int i)
            {
                for (var j = 0; j < words.Length; j++)
                {
                    if (j == i || !words[j].Any(char.IsDigit)) continue;
                    if (j > 0 && words[j - 1] == "共" && j + 1 < words.Length && words[j + 1] is "頁" or "页") continue;
                    if (j != i + 2 || !(words[j - 1] == "/" || words[j - 1].Equals("of", StringComparison.OrdinalIgnoreCase))) return false;
                }
                return true;
            }
        }

        long[] Offsets((List<PageWords> Pages, PageSize[] Sizes) document, string?[]?[] cache)
        {
            var offsets = new long[cache.Length + 1];
            for (var i = 0; i < cache.Length; i++) offsets[i + 1] = offsets[i] + Body(document, cache, i).Length;
            return offsets;
        }

        string?[] Body((List<PageWords> Pages, PageSize[] Sizes) document, string?[]?[] cache, int p)
        {
            if (cache[p] is { } known) return known;
            ct.ThrowIfCancellationRequested();
            var (page, size) = (document.Pages[p], document.Sizes[p]);
            var body = new List<string?>();
            for (var i = 0; i < page.Lines.Count; i++)
            {
                var line = page.Lines[i];
                if (line.Bottom / size.Height is < EdgePart or > 1 - EdgePart) continue;
                var end = i + 1 < page.Lines.Count ? page.Lines[i + 1].First : page.Words.Count;
                for (var j = line.First; j < end; j++) body.Add(page.Words[j].Text);
            }
            // An image or blank page must not silently disappear when we concatenate the words.
            if (body.Count == 0) body.Add(null);
            return cache[p] = [.. body];
        }
    }

    private static List<Line> Lines(List<PageWords> pages, PageSize[] sizes, CancellationToken ct)
    {
        var result = new List<Line>();
        for (var p = 0; p < pages.Count; p++)
        {
            ct.ThrowIfCancellationRequested();
            var (words, lines) = (pages[p].Words, pages[p].Lines);
            var rows = new List<double>();
            foreach (var line in lines.OrderBy(l => l.Bottom)) if (rows.Count == 0 || line.Bottom - rows[^1] > SameRow) rows.Add(line.Bottom);
            if (rows.Count == 0) continue;
            var (upper, lower) = (rows[Math.Min(EdgeRows, rows.Count) - 1] + SameRow, rows[^Math.Min(EdgeRows, rows.Count)]);
            var found = new List<Line>();
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].Bottom > upper && lines[i].Bottom < lower) continue;
                var end = i + 1 < lines.Count ? lines[i + 1].First : words.Count;
                var (first, down) = (lines[i].First, lines[i].Bottom / sizes[p].Height);
                if (end - first is 0 or > MostWords || down is > EdgePart and < 1 - EdgePart) continue;
                var text = words.GetRange(first, end - first).Select(w => w.Text).ToArray();
                // The identifier in a chapter title is part of its identity, not a page number.
                var section = text.Length >= 2 && (text[0].Equals("Section", StringComparison.OrdinalIgnoreCase)
                    || text[0].Equals("Chapter", StringComparison.OrdinalIgnoreCase));
                var kind = string.Join(' ', text.Select((t, n) => Numeric(t) && !(section && n == 1) ? "#" : t.StartsWith('#') ? "#" + t : t));
                found.Add(new Line(p, first, (down < 0.5 ? "^" : "_") + kind, text));
            }
            var top = found.Count(l => l.Kind[0] == '^');
            result.AddRange(found.Where(l => (l.Kind[0] == '^' ? top : found.Count - top) <= MostLines));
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
    private static int? Counter(List<Line> a, List<Line> b)
    {
        if (!Repeats(a) && !Repeats(b)) return null;
        // Never fold two occurrences on a single page into one, even if the other document repeats normally.
        if (a.DistinctBy(l => l.Page).Count() != a.Count || b.DistinctBy(l => l.Page).Count() != b.Count) return null;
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
        if (labeled && i + 2 < words.Length && (words[i + 1] == "/" || words[i + 1].Equals("of", StringComparison.OrdinalIgnoreCase))
            && !HasTotal(words, i, a, b)) return false;
        if (labeled && i > 0 && words[i - 1] == "第")
        {
            var total = Array.IndexOf(words, "共") + 1;
            if (total > 0 && total + 1 < words.Length && words[total + 1] is "頁" or "页"
                && a.Concat(b).Any(l => PageEdges.Number(l, total) < Number(l))) return false;
        }
        if (!labeled)
        {
            // With no label, insist on a page format and the same numbering in both versions.
            var fraction = i == 0 && words.Length == 3 && HasTotal(words, i, a, b);
            var plain = words.Length == 1 || fraction || i == 1 && words.Length == 3 && words[0] is "-" or "–" or "—" && words[2] == words[0];
            if (!plain) return false;
            if (Counts(a) && Counts(b) && Number(a[0]) == 1 && Number(b[0]) == 1) return true;
            var first = a.FirstOrDefault() ?? b[0];
            var offset = Number(first) - first.Page;
            var sameExcerpt = a.Count > 0 && b.Count > 0 && a[0].Page == b[0].Page;
            return (offset == 1 || Number(first) == 1 || sameExcerpt)
                && a.Concat(b).All(l => Number(l) > 0 && Number(l) - l.Page == offset);
        }
        // After a deletion the remaining pages can retain their original numbers, in their original order.
        var (longer, shorter) = a.Count >= b.Count ? (a, b) : (b, a);
        // A section may restart at 1. Unexplained gaps must match exactly.
        return Counts(longer) && (Counts(shorter) || Subsequence())
            || a.Count == b.Count && a.All(l => Number(l) > 0) && a.Select(Number).SequenceEqual(b.Select(Number))
            || Sections(a) is var count && count > 1 && count == Sections(b)
            || shorter.Count >= 2 && longer.Count >= shorter.Count + 2 && Number(longer[shorter.Count]) == 1
                && Sections(longer) > 1 && shorter.Select(Number).SequenceEqual(longer.Take(shorter.Count).Select(Number));

        static bool Page(string word) => word.Equals("Page", StringComparison.OrdinalIgnoreCase);
        int Number(Line line) => PageEdges.Number(line, i);
        int Sections(List<Line> lines)
        {
            var previous = 0;
            var count = 0;
            foreach (var line in lines)
            {
                var n = Number(line);
                if (n == 1) count++;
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

    private static (List<bool[]>, List<Edge>) Take(List<PageWords> pages, List<Line> lines,
        Dictionary<string, int> known, Dictionary<string, HashSet<int>> moved)
    {
        var skip = pages.ConvertAll(p => new bool[p.Words.Count]);
        var edges = new List<Edge>();
        var seen = new HashSet<string>();
        foreach (var line in lines)
        {
            if (!known.TryGetValue(line.Kind, out var counter)) continue;
            skip[line.Page].AsSpan(line.First, line.Words.Length).Fill(true);
            if (moved.TryGetValue(line.Kind, out var locations))
            {
                if (locations.Contains(line.Page)) edges.Add(new Edge(line.Page, line.Kind[0] == '^', line.First, line.Words, Moved: true));
                continue;
            }
            if (!seen.Add(line.Kind)) continue;
            if (counter >= 0) line.Words[counter] = "#";
            edges.Add(new Edge(line.Page, line.Kind[0] == '^', line.First, line.Words, Counter: counter));
        }
        return (skip, edges);
    }
}
