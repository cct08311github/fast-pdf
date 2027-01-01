namespace FastPdf.Engine.Compare;

public enum DifferenceKind { Added, Removed, Changed, Moved }

/// <summary>A part of a page. Without rectangles it is the page as a whole.</summary>
public sealed record DifferencePlace(int Page, IReadOnlyList<PageRect> Rects);

/// <summary>
/// One difference. A side without text has a place, too: a thin upright line where the text would be. No place at all
/// means that the other document has nothing to show.
/// </summary>
public sealed record Difference(DifferenceKind Kind, string OldText, string NewText, IReadOnlyList<DifferencePlace> Old, IReadOnlyList<DifferencePlace> New)
{
    /// <summary>Found by looking at the pages, which have no text.</summary>
    public bool IsPicture { get; init; }

    /// <summary>Text that repeats at the top or bottom of the pages. Shown at its first place.</summary>
    public bool IsEdge { get; init; }

    /// <summary>A whole text page. Neither side has a place when identical pages cannot be told apart.</summary>
    public bool IsTextPage { get; init; }
}

/// <summary>What differs, in the order of the new document, and which pages had no text to compare.</summary>
public sealed record ComparisonResult(IReadOnlyList<Difference> Differences, IReadOnlyList<int> OldWithoutText, IReadOnlyList<int> NewWithoutText)
{
    /// <summary>Some pages were compared by their text.</summary>
    public bool HasText { get; init; }

    /// <summary>Only one of the documents has text, so all pages were compared as pictures.</summary>
    public bool AsPictures { get; init; }

    /// <summary>There were too many differences, and only the first ones are listed.</summary>
    public bool More { get; init; }
}

/// <summary>
/// Compares two versions of a document. The text is compared as one long run, so that it does not matter when it moves
/// to another line or page. Pages without text, such as scans, are compared as pictures.
/// </summary>
public static class Comparison
{
    public const int MostDifferences = 5000;
    private const int MostText = 2000;
    /// <summary>Shorter text that is gone here and new there is chance, not a move.</summary>
    private const int LeastMoved = 8;
    private const double SmallDpi = 75, PictureDpi = 150;
    /// <summary>With more pages than this, a page is only looked for near its place.</summary>
    private const int MostPairs = 900, NearPages = 8;
    /// <summary>With more pages than this between the equal ones, their pictures would take too much memory, and each page is compared with the one in its place.</summary>
    private const int MostKept = 800;
    /// <summary>Pages that differ more than this are not the same page.</summary>
    private const double OtherPage = 0.5;
    /// <summary>Pages that differ less than this surely belong together.</summary>
    private const double SamePage = 0.08;

    /// <summary>The words of a document that are compared, each with its page and its number there.</summary>
    private sealed class Side(PdfDocument document)
    {
        public PdfDocument Document => document;
        public List<PageWords> Pages { get; } = [];
        public List<(int Page, int Index)> Words { get; } = [];
        public int[] Ids { get; set; } = [];
        public int[] Boundary { get; set; } = [];
        public int[] Starts { get; } = new int[document.PageCount + 1];
        public ReadOnlySpan<int> Body(int page) => Ids.AsSpan(Starts[page]..Starts[page + 1]);
        public PageWord this[int at] => Pages[Words[at].Page].Words[Words[at].Index];
        public int[] WithoutText => [.. Enumerable.Range(0, Pages.Count).Where(p => Pages[p].Words.Count == 0)];
    }

    /// <param name="progress">How much is done, from 0 to 1.</param>
    public static async Task<ComparisonResult> RunAsync(PdfDocument old, PdfDocument @new, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await old.LoadPageSizesAsync(ct).ConfigureAwait(false);
        await @new.LoadPageSizesAsync(ct).ConfigureAwait(false);
        var (a, b) = (new Side(old), new Side(@new));
        var (done, all) = (0, old.PageCount + @new.PageCount);
        foreach (var side in new[] { a, b })
            for (var page = 0; page < side.Document.PageCount; page++)
            {
                side.Pages.Add(await side.Document.ReadWordsAsync(page, ct).ConfigureAwait(false));
                progress?.Report(0.5 * ++done / all);
            }

        // A scan of a printed document has no text at all, but it can be compared with how the document looks.
        var asPictures = a.Pages.All(p => p.Words.Count == 0) != b.Pages.All(p => p.Words.Count == 0);
        var (oldPages, newPages) = (a.WithoutText, b.WithoutText);
        if (asPictures) foreach (var page in a.Pages.Concat(b.Pages)) page.Clear();
        var hasText = a.Pages.Concat(b.Pages).Any(page => page.Words.Count > 0);

        var (hunks, wholePage, edges) = await Task.Run(() =>
        {
            var ids = new Dictionary<string, int>();
            var (first, second) = PageEdges.Find((a.Pages, old.PageSizes), (b.Pages, @new.PageSizes), ct);
            foreach (var (side, skip) in new[] { (a, first.Skip), (b, second.Skip) }) Prepare(side, skip, ids);
            var (changes, page) = CompareText(a, b, ct);
            return (changes, page, PairEdges(first.Edges, second.Edges));
        }, ct).ConfigureAwait(false);

        var shown = edges.Take(MostDifferences).ToList();
        var oldEdges = await EdgesAsync(a, [.. shown.Select(e => e.Old)], ct).ConfigureAwait(false);
        var newEdges = await EdgesAsync(b, [.. shown.Select(e => e.New)], ct).ConfigureAwait(false);
        List<Difference> found = [.. shown.Select((e, i) => new Difference(
            e.Old is null ? DifferenceKind.Added : e.New is null ? DifferenceKind.Removed : DifferenceKind.Changed,
            oldEdges[i].Text, newEdges[i].Text, oldEdges[i].Places, newEdges[i].Places) { IsEdge = true })];
        var (text, moreText) = await LocateAsync(a, b, hunks, MostDifferences - found.Count, ct).ConfigureAwait(false);
        found.AddRange(text);
        if (wholePage is not null) found.Add(wholePage);
        progress?.Report(0.6);

        found.AddRange(await ComparePicturesAsync(old, a.WithoutText, @new, b.WithoutText, progress, ct).ConfigureAwait(false));
        var sorted = found.OrderBy(d => !d.IsEdge).ThenBy(d => d.New.Count > 0 ? d.New[0].Page : int.MaxValue).ToList();
        old.ThrowIfIncomplete();
        @new.ThrowIfIncomplete();
        progress?.Report(1);
        return new ComparisonResult([.. sorted.Take(MostDifferences)], oldPages, newPages)
        {
            AsPictures = asPictures, HasText = hasText,
            More = moreText || edges.Count > shown.Count || sorted.Count > MostDifferences,
        };
    }

    /// <summary>The repeating lines that only one document has. One at the top and one at the bottom of the pages never belong together.</summary>
    private static List<(PageEdges.Edge? Old, PageEdges.Edge? New)> PairEdges(List<PageEdges.Edge> old, List<PageEdges.Edge> @new)
    {
        var result = new List<(PageEdges.Edge?, PageEdges.Edge?)>();
        // These occurrences have already been matched by page. Pairing them again
        // by text would erase the change in location.
        foreach (var edge in old.Where(e => e.Moved)) result.Add((edge, null));
        foreach (var edge in @new.Where(e => e.Moved)) result.Add((null, edge));
        old = old.Where(e => !e.Moved).ToList();
        @new = @new.Where(e => !e.Moved).ToList();
        // Looked up by key, because there can be very many.
        var (had, has) = (old.Select(Key).ToHashSet(), @new.Select(Key).ToHashSet());
        foreach (var top in new[] { true, false })
        {
            var gone = old.Where(o => o.Top == top && !has.Contains(Key(o))).ToList();
            var fresh = @new.Where(n => n.Top == top && !had.Contains(Key(n))).ToList();
            for (var i = 0; i < Math.Max(gone.Count, fresh.Count); i++) result.Add((gone.ElementAtOrDefault(i), fresh.ElementAtOrDefault(i)));
        }
        return result;

        // A word has no space in it, so the joined words are unambiguous.
        static (bool, int, string) Key(PageEdges.Edge e) => (e.Top, e.Counter, string.Join(' ', e.Words));
    }

    private static int Id(Dictionary<string, int> ids, string text)
    {
        if (!ids.TryGetValue(text, out var id)) ids.Add(text, id = ids.Count);
        return id;
    }

    private static void Prepare(Side side, List<bool[]> skip, Dictionary<string, int> ids)
    {
        var (numbers, boundary) = (new List<int>(), new List<int>());
        for (var p = 0; p < side.Pages.Count; p++)
        {
            var words = side.Pages[p].Words;
            var starts = side.Pages[p].Lines.Select(l => l.First).ToHashSet();
            for (var i = 0; i < words.Count; i++)
            {
                if (skip[p][i]) continue;
                var ends = side.Words.Count > 0 ? side[side.Words.Count - 1].Text : "";
                boundary.Add((ends is "。" or "." or ";" or "!" or "?" or ":" ? 2 : ends is "," or "、" or ")" ? 1 : 0) + (starts.Contains(i) ? 1 : 0));
                side.Words.Add((p, i));
                numbers.Add(Id(ids, words[i].Text));
            }
            side.Starts[p + 1] = numbers.Count;
        }
        boundary.Add(3);
        (side.Ids, side.Boundary) = ([.. numbers], [.. boundary]);
    }

    /// <summary>Keep a single extra page together when its neighbours match. Reflow still uses the continuous text.</summary>
    private static (List<Hunk> Hunks, Difference? Page) CompareText(Side a, Side b, CancellationToken ct)
    {
        var added = b.Pages.Count > a.Pages.Count;
        var (shorter, longer) = added ? (a, b) : (b, a);
        var count = shorter.Pages.Count;
        if (longer.Pages.Count == count + 1 && a.Pages.All(p => p.Words.Count > 0) && b.Pages.All(p => p.Words.Count > 0))
        {
            var (first, last) = Candidates((i, j) => shorter.Body(i).SequenceEqual(longer.Body(j)));
            if (first < last)
            {
                // Retained labels can identify a gap (1, 3 vs 1, 2, 3). An unbroken prefix
                // (1, 2 vs 1, 2, 3) also fits renumbering after an insertion anywhere.
                var (from, to) = Candidates((i, j) => shorter.Pages[i].Words.Select(w => w.Text)
                    .SequenceEqual(longer.Pages[j].Words.Select(w => w.Text)));
                if (from == to && from >= first && to <= last && from < count) first = last = from;
            }
            if (first == last && !longer.Body(first).IsEmpty)
            {
                var (at, from, to) = (shorter.Starts[first], longer.Starts[first], longer.Starts[first + 1]);
                return ([added ? new Hunk(at, at, from, to) : new Hunk(from, to, at, at)], null);
            }
            if (first <= last)
            {
                // Even a page containing only a repeated heading counts. Do not
                // mark either document when several positions are possible.
                DifferencePlace[] places = first == last ? [new(first, [])] : [];
                return ([], new Difference(added ? DifferenceKind.Added : DifferenceKind.Removed,
                    "", "", added ? [] : places, added ? places : []) { IsTextPage = true });
            }
        }
        return (Differ.Compare(a.Ids, b.Ids, (isNew, at) => (isNew ? b : a).Boundary[at], ct), null);

        // A candidate must leave a matching prefix and a matching suffix. The
        // scans may overlap, in which case more than one page fits.
        (int First, int Last) Candidates(Func<int, int, bool> same)
        {
            int first = count, last = 0;
            while (last < count && same(last, last)) { ct.ThrowIfCancellationRequested(); last++; }
            while (first > 0 && same(first - 1, first)) { ct.ThrowIfCancellationRequested(); first--; }
            return (first, last);
        }
    }

    /// <summary>The text and place of each repeating line. Nothing for a missing one.</summary>
    private static async Task<(string Text, IReadOnlyList<DifferencePlace> Places)[]> EdgesAsync(Side side, List<PageEdges.Edge?> edges, CancellationToken ct)
    {
        var result = new (string Text, IReadOnlyList<DifferencePlace> Places)[edges.Count];
        Array.Fill(result, ("", []));
        // Everything on a page is looked up at once, as in FindAsync.
        foreach (var page in Enumerable.Range(0, edges.Count).Where(i => edges[i] is not null).GroupBy(i => edges[i]!.Page))
        {
            var (list, words) = (page.ToList(), side.Pages[page.Key].Words);
            var there = await side.Document.LocateWordsAsync(page.Key, [.. list.Select(i => (words[edges[i]!.First].Start, words[edges[i]!.First + edges[i]!.Words.Count - 1].End))], MostText, ct).ConfigureAwait(false);
            for (var i = 0; i < list.Count; i++) result[list[i]] = (Tidy(there[i].Text), [new DifferencePlace(page.Key, there[i].Rects)]);
        }
        return result;
    }

    private static async Task<(List<Difference> Changes, bool More)> LocateAsync(Side a, Side b, List<Hunk> hunks, int most, CancellationToken ct)
    {
        var (parts, moved) = Moves(a, b, hunks, ct);
        hunks = parts;
        var leave = moved.Values.ToHashSet();

        var chosen = Enumerable.Range(0, hunks.Count).Where(i => !leave.Contains(i)).Take(most).ToList();
        var before = await FindAsync(a, [.. chosen.Select(i => moved.TryGetValue(i, out var from) ? (hunks[from].A0, hunks[from].A1) : (hunks[i].A0, hunks[i].A1))], ct).ConfigureAwait(false);
        var after = await FindAsync(b, [.. chosen.Select(i => (hunks[i].B0, hunks[i].B1))], ct).ConfigureAwait(false);
        return ([.. chosen.Select((i, n) => new Difference(
            moved.ContainsKey(i) ? DifferenceKind.Moved : hunks[i].A0 == hunks[i].A1 ? DifferenceKind.Added : hunks[i].B0 == hunks[i].B1 ? DifferenceKind.Removed : DifferenceKind.Changed,
            before[n].Text, after[n].Text, before[n].Places, after[n].Places))], hunks.Count - leave.Count > most);
    }

    /// <summary>
    /// Finds text that is gone in one place and new in another one, also when it is only a part of what is gone or new
    /// there. Returns the differences with such parts cut out, and for each new place the number of the old one.
    /// </summary>
    private static (List<Hunk> Hunks, Dictionary<int, int> Moved) Moves(Side a, Side b, List<Hunk> hunks, CancellationToken ct)
    {
        const int mostTries = 200_000;
        var tries = 0;
        var gone = new LinkedList<Hunk>(hunks.Where(h => h.B0 == h.B1 && h.A1 - h.A0 >= LeastMoved));
        var fresh = new Queue<Hunk>(hunks.Where(h => h.A0 == h.A1 && h.B1 - h.B0 >= LeastMoved));
        var rest = hunks.Where(h => !(h.B0 == h.B1 && h.A1 - h.A0 >= LeastMoved) && !(h.A0 == h.A1 && h.B1 - h.B0 >= LeastMoved)).ToList();
        var pairs = new List<(Hunk Old, Hunk New)>();
        while (fresh.TryDequeue(out var add))
        {
            ct.ThrowIfCancellationRequested();
            var words = b.Ids.AsSpan(add.B0..add.B1);
            var found = false;
            var node = gone.First;
            for (; node is not null && tries++ < mostTries; node = node.Next)
            {
                var cut = node.Value;
                var old = a.Ids.AsSpan(cut.A0..cut.A1);
                if (old.IndexOf(words) is >= 0 and var at)
                {
                    pairs.Add((cut with { A0 = cut.A0 + at, A1 = cut.A0 + at + words.Length }, add));
                    if (at > 0) Keep(cut with { A1 = cut.A0 + at }, node);
                    if (at + words.Length < old.Length) Keep(cut with { A0 = cut.A0 + at + words.Length }, node);
                }
                else if (words.IndexOf(old) is >= 0 and var within)
                {
                    pairs.Add((cut, add with { B0 = add.B0 + within, B1 = add.B0 + within + old.Length }));
                    if (within > 0) Add(add with { B1 = add.B0 + within });
                    if (within + old.Length < words.Length) Add(add with { B0 = add.B0 + within + old.Length });
                }
                else continue;
                gone.Remove(node);
                found = true;
                break;
            }
            if (!found) rest.Add(add);
        }
        rest.AddRange(gone);
        var all = rest.Concat(pairs.Select(p => p.Old)).Concat(pairs.Select(p => p.New)).OrderBy(h => h.B0).ThenBy(h => h.A0).ToList();
        var numbers = all.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i);
        return (all, pairs.ToDictionary(p => numbers[p.New], p => numbers[p.Old]));

        void Keep(Hunk part, LinkedListNode<Hunk> before)
        {
            if (part.A1 - part.A0 >= LeastMoved) gone.AddBefore(before, part);
            else rest.Add(part);
        }

        void Add(Hunk part)
        {
            if (part.B1 - part.B0 >= LeastMoved) fresh.Enqueue(part);
            else rest.Add(part);
        }
    }

    /// <summary>The text and places of ranges of words. An empty range gets a thin line where the text would be.</summary>
    private static async Task<List<(string Text, List<DifferencePlace> Places)>> FindAsync(Side side, List<(int From, int To)> ranges, CancellationToken ct)
    {
        // Everything on a page is looked up at once, because loading its text takes the most time.
        var parts = new List<(int Range, int Page, int Start, int End, bool Text, bool After)>();
        for (var r = 0; r < ranges.Count; r++)
        {
            var (from, to) = ranges[r];
            if (from == to)
            {
                // Beside the word before, or in front of the next one at the start of the document.
                if (side.Words.Count == 0) continue;
                var at = Math.Max(0, from - 1);
                parts.Add((r, side.Words[at].Page, side[at].Start, side[at].End, false, from > 0));
                continue;
            }
            for (var i = from; i < to;)
            {
                var end = i + 1;
                while (end < to && side.Words[end].Page == side.Words[i].Page && side.Words[end].Index == side.Words[end - 1].Index + 1) end++;
                parts.Add((r, side.Words[i].Page, side[i].Start, side[end - 1].End, true, false));
                i = end;
            }
        }
        var located = new (string Text, IReadOnlyList<PageRect> Rects)[parts.Count];
        foreach (var page in Enumerable.Range(0, parts.Count).GroupBy(i => parts[i].Page))
        {
            var list = page.ToList();
            var there = await side.Document.LocateWordsAsync(page.Key, [.. list.Select(i => (parts[i].Start, parts[i].End))], MostText, ct).ConfigureAwait(false);
            for (var i = 0; i < list.Count; i++) located[list[i]] = there[i];
        }

        var result = ranges.ConvertAll(_ => (Text: "", Places: new List<DifferencePlace>()));
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var (text, rects) = located[i];
            if (!part.Text)
            {
                text = "";
                if (rects.Count > 0) rects = [part.After ? rects[^1] with { X = rects[^1].X + rects[^1].Width, Width = 0 } : rects[0] with { Width = 0 }];
            }
            var (all, places) = result[part.Range];
            if (all.Length < MostText) all = all.Length == 0 ? Tidy(text) : $"{all} {Tidy(text)}";
            if (places.Count > 0 && places[^1].Page == part.Page) places[^1] = new DifferencePlace(part.Page, [.. places[^1].Rects, .. rects]);
            else places.Add(new DifferencePlace(part.Page, rects));
            result[part.Range] = (all, places);
        }
        return result;
    }

    /// <summary>One line, without the breaks that the page made.</summary>
    private static string Tidy(string text) => string.Join("", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select((line, i) =>
        i == 0 || line.Length == 0 || FoldedText.IsChinese(line[0]) ? line : " " + line));

    private static async Task<List<Difference>> ComparePicturesAsync(PdfDocument old, int[] oldPages, PdfDocument @new, int[] newPages, IProgress<double>? progress, CancellationToken ct)
    {
        if (oldPages.Length + newPages.Length == 0) return [];
        var done = 0.0;
        void Step(double much) => progress?.Report(0.6 + 0.4 * (done += much) / (2.0 * (oldPages.Length + newPages.Length)));
        async Task<GrayPicture> Small(PdfDocument document, int page)
        {
            var picture = await PaintAsync(document, page, SmallDpi, ct).ConfigureAwait(false);
            Step(1);
            return picture;
        }

        // Most documents keep nearly all pages, so the pages at both ends are found at once.
        int first = 0, last = 0, least = Math.Min(oldPages.Length, newPages.Length);
        GrayPicture? a = null, b = null;
        var (olds, news) = (new GrayPicture?[oldPages.Length], new GrayPicture?[newPages.Length]);
        for (; first < least; first++)
        {
            (a, b) = (await Small(old, oldPages[first]).ConfigureAwait(false), await Small(@new, newPages[first]).ConfigureAwait(false));
            if (await Task.Run(() => GrayPicture.Distance(a, b, ct), ct).ConfigureAwait(false) < SamePage) continue;
            (olds[first], news[first]) = (a, b);
            break;
        }
        for (; first + last < least; last++)
        {
            a = olds[^(last + 1)] ?? await Small(old, oldPages[^(last + 1)]).ConfigureAwait(false);
            b = news[^(last + 1)] ?? await Small(@new, newPages[^(last + 1)]).ConfigureAwait(false);
            if (await Task.Run(() => GrayPicture.Distance(a, b, ct), ct).ConfigureAwait(false) < SamePage) continue;
            (olds[^(last + 1)], news[^(last + 1)]) = (a, b);
            break;
        }
        var byPlace = oldPages.Length + newPages.Length - 2 * (first + last) > MostKept;
        for (var i = first; !byPlace && i < oldPages.Length - last; i++) olds[i] ??= await Small(old, oldPages[i]).ConfigureAwait(false);
        for (var i = first; !byPlace && i < newPages.Length - last; i++) news[i] ??= await Small(@new, newPages[i]).ConfigureAwait(false);
        var pairs = Enumerable.Range(0, first).Select(i => (Old: i, New: i)).ToList();
        var between = byPlace ? InPlace(oldPages.Length - first - last, newPages.Length - first - last) : await Task.Run(() => Pair(olds[first..^last]!, news[first..^last]!, ct), ct).ConfigureAwait(false);
        pairs.AddRange(between.Select(p => (p.Old < 0 ? -1 : p.Old + first, p.New < 0 ? -1 : p.New + first)));
        pairs.AddRange(Enumerable.Range(0, last).Select(i => (oldPages.Length - last + i, newPages.Length - last + i)));
        Array.Clear(olds);
        Array.Clear(news);

        var result = new List<Difference>();
        var (lastOld, lastNew) = (oldPages.Length > 0 ? oldPages[0] : 0, newPages.Length > 0 ? newPages[0] : 0);
        foreach (var (x, y) in pairs)
        {
            // More are not shown.
            if (result.Count > MostDifferences) break;
            if (x >= 0) lastOld = oldPages[x];
            if (y >= 0) lastNew = newPages[y];
            if (y < 0) result.Add(new Difference(DifferenceKind.Removed, "", "", [new(lastOld, [])], newPages.Length > 0 ? [new(lastNew, [])] : []) { IsPicture = true });
            else if (x < 0) result.Add(new Difference(DifferenceKind.Added, "", "", oldPages.Length > 0 ? [new(lastOld, [])] : [], [new(lastNew, [])]) { IsPicture = true });
            else
            {
                var before = await PaintAsync(old, lastOld, PictureDpi, ct).ConfigureAwait(false);
                var after = await PaintAsync(@new, lastNew, PictureDpi, ct).ConfigureAwait(false);
                var regions = await Task.Run(() => GrayPicture.Compare(before, after, ct), ct).ConfigureAwait(false);
                var (was, now) = (old.PageSizes[lastOld], @new.PageSizes[lastNew]);
                result.AddRange(regions.Select(r => new Difference(DifferenceKind.Changed, "", "", [new(lastOld, [Scale(r.Old, was)])], [new(lastNew, [Scale(r.New, now)])]) { IsPicture = true }));
                Step(2);
            }
        }
        return result;

        static PageRect Scale(PageRect r, PageSize size) => new(r.X * size.Width, r.Y * size.Height, r.Width * size.Width, r.Height * size.Height);
    }

    /// <summary>No comparison result is better than treating a page that could not be drawn as blank.</summary>
    private static async Task<GrayPicture> PaintAsync(PdfDocument document, int page, double dpi, CancellationToken ct)
    {
        try { return await document.PaintGrayAsync(page, dpi, ct).ConfigureAwait(false); }
        catch (InvalidOperationException e) { throw new InvalidOperationException($"第 {page + 1} 頁無法顯示，未完成畫面比對。", e); }
    }

    private static List<(int Old, int New)> InPlace(int olds, int news) =>
        [.. Enumerable.Range(0, Math.Max(olds, news)).Select(i => (i < olds ? i : -1, i < news ? i : -1))];

    /// <summary>Which page became which one. -1 stands for a page that only one document has.</summary>
    private static List<(int Old, int New)> Pair(GrayPicture[] a, GrayPicture[] b, CancellationToken ct)
    {
        var distance = new float[a.Length, b.Length];
        for (var i = 0; i < a.Length; i++)
            for (var j = 0; j < b.Length; j++)
                distance[i, j] = a.Length * b.Length > MostPairs && Math.Abs(i * (b.Length - 1.0) / Math.Max(1, a.Length - 1) - j) > NearPages ? 1 : (float)GrayPicture.Distance(a[i], b[j], ct);
        var cost = new double[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
            for (var j = 0; j <= b.Length; j++)
            {
                if (i == 0 || j == 0)
                {
                    cost[i, j] = (i + j) * OtherPage / 2;
                    continue;
                }
                cost[i, j] = Math.Min(cost[i - 1, j - 1] + distance[i - 1, j - 1], Math.Min(cost[i - 1, j], cost[i, j - 1]) + OtherPage / 2);
            }
        var pairs = new List<(int, int)>();
        for (int i = a.Length, j = b.Length; i > 0 || j > 0;)
        {
            if (i > 0 && j > 0 && cost[i, j] == cost[i - 1, j - 1] + distance[i - 1, j - 1]) pairs.Add((--i, --j));
            else if (j > 0 && (i == 0 || cost[i, j] == cost[i, j - 1] + OtherPage / 2)) pairs.Add((-1, --j));
            else pairs.Add((--i, -1));
        }
        pairs.Reverse();
        return pairs;
    }
}
