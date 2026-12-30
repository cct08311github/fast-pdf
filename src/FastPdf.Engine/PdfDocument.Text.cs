namespace FastPdf.Engine;

/// <summary>A selected run of text, with one rectangle per line.</summary>
public sealed record TextRange(int Page, int Start, int Count, IReadOnlyList<PageRect> Rects);

/// <summary>One place where the searched text was found. The match is Snippet[MatchStart..][..MatchLength].</summary>
public sealed record SearchHit(int Page, IReadOnlyList<PageRect> Rects, string Snippet, int MatchStart, int MatchLength);

/// <summary>What a search found on one page.</summary>
public sealed record PageSearch(IReadOnlyList<SearchHit> Hits, bool HasText)
{
    /// <summary>The text of the page as it was searched.</summary>
    internal string Text { get; init; } = "";

    /// <summary>Why this page was not searched completely. Empty when it was.</summary>
    public IReadOnlyList<SearchGapReason> Gaps { get; init; } = [];
}

public sealed partial class PdfDocument
{
    private const int MaxCharsPerPage = 2_000_000;
    public const int MaxHitsPerPage = 1000;
    private const long TextCacheLimit = 40_000_000;

    /// <summary>Text of pages that were searched before. Only used on the PDFium thread.</summary>
    private readonly Dictionary<int, FoldedText> _textCache = [];
    private long _textCacheSize;

    /// <summary>Pages with more text than is read.</summary>
    private readonly HashSet<int> _cutPages = [];

    /// <summary>Finds the text between two points. Points are in displayed page points. Null when there is no text.</summary>
    public Task<TextRange?> SelectTextAsync(int pageIndex, (double X, double Y) from, (double X, double Y) to, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithText(pageIndex, (page, text) =>
        {
            var a = CharAt(page, text, pageIndex, from, maxDistance: 40);
            var b = CharAt(page, text, pageIndex, to, maxDistance: double.MaxValue);
            if (a < 0 || b < 0) return null;
            var count = CountChars(text);
            var start = Math.Min(a, b);
            var end = Math.Max(a, b) + 1;
            if (end > count) return null;
            if (start > 0 && UnicodeAt(text, start - 1, count).Paired) start--;
            if (end < count && UnicodeAt(text, end - 1, count).Paired) end++;
            return MakeRange(page, text, pageIndex, start, end - start);
        }), ct);

    /// <summary>All text of a page. Null when there is none.</summary>
    public Task<TextRange?> SelectPageAsync(int pageIndex) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithText(pageIndex, (page, text) =>
            MakeRange(page, text, pageIndex, 0, CountChars(text))));

    private TextRange? MakeRange(nint page, nint text, int pageIndex, int start, int count)
    {
        var rects = ReadRects(text, start, count).Select(r => ToDisplay(page, pageIndex, r)).ToArray();
        return rects.Length == 0 ? null : new TextRange(pageIndex, start, count, rects);
    }

    public Task<string> GetTextAsync(TextRange range)
    {
        if (!CanCopyText) throw new InvalidOperationException("這份 PDF 不允許複製文字。");
        return PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => ReadText(range));
    }

    private string ReadText(TextRange range) => WithText(range.Page, (_, text) =>
        ReadChars(text, range.Start, range.Start + Math.Clamp(range.Count, 0, MaxCharsPerPage)));

    private static unsafe string ReadChars(nint text, int start, int end)
    {
        if (end <= start) return "";
        // PDFium writes at most `count` characters and a closing zero.
        var count = end - start;
        var buffer = new char[count + 1];
        fixed (char* p = buffer)
        {
            var written = Native.FPDFText_GetText(text, start, count, p);
            var copy = buffer.AsSpan(0, Math.Clamp(written - 1, 0, count));
            if (copy.ContainsAnyInRange('\uD800', '\uDFFF')) CheckPairs(text, start, end, copy);
            return copy.ToString().Replace("\u0002\r\n", "").Replace("\u0002", "").Replace("\uFFFE", "");
        }
    }

    // GetText omits some indices. Match just the surrogate units, not buffer offsets.
    private static void CheckPairs(nint text, int start, int end, Span<char> copy)
    {
        for (var i = 0; i < copy.Length; i++)
        {
            if (!char.IsSurrogate(copy[i])) continue;
            uint scalar = 0;
            while (start < end)
            {
                var (code, paired) = UnicodeAt(text, start, end);
                start += paired ? 2 : 1;
                if (code is < 0xD800 or >= 0xE000 and <= 0xFFFF) continue;
                scalar = code;
                break;
            }
            if (i + 1 < copy.Length && char.IsSurrogatePair(copy[i], copy[i + 1]) &&
                char.ConvertToUtf32(copy[i], copy[i + 1]) == scalar) i++;
            else copy[i] = '\uFFFD';
        }
    }

    /// <summary>Searches one page. Damaged pages count as pages without text.</summary>
    public Task<PageSearch> SearchPageAsync(int pageIndex, string query, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Search, () =>
        {
            var folded = FoldedText.FoldQuery(query);
            if (_textCache.TryGetValue(pageIndex, out var known) &&
                (folded.Length == 0 || !known.Text.Contains(folded, StringComparison.Ordinal)))
                return new PageSearch([], known.Text.Length > 0) { Text = known.Text, Gaps = GapsOf(pageIndex, known.Text, false, false) };
            try
            {
                return WithText(pageIndex, (page, text) => Search(page, text, pageIndex, folded));
            }
            catch (InvalidOperationException)
            {
                return new PageSearch([], false) { Gaps = [SearchGapReason.Unreadable] };
            }
        }, ct);

    private PageSearch Search(nint page, nint text, int pageIndex, string query)
    {
        var content = FoldedTextOf(pageIndex, text);
        var hits = new List<SearchHit>();
        var (tooMany, unplaced) = (false, false);
        for (var at = 0; query.Length > 0;)
        {
            at = content.Text.IndexOf(query, at, StringComparison.Ordinal);
            if (at < 0) break;
            if (hits.Count >= MaxHitsPerPage)
            {
                tooMany = true;
                break;
            }
            if (MakeHit(page, text, pageIndex, content, at, query.Length, out var partly) is { } hit) hits.Add(hit);
            unplaced |= partly;
            at += query.Length;
        }
        return new PageSearch(hits, content.Text.Length > 0) { Text = content.Text, Gaps = GapsOf(pageIndex, content.Text, tooMany, unplaced) };
    }

    private IReadOnlyList<SearchGapReason> GapsOf(int pageIndex, string content, bool tooMany, bool unplaced)
    {
        var gaps = new List<SearchGapReason>();
        if (content.Length == 0) gaps.Add(SearchGapReason.NoText);
        if (tooMany) gaps.Add(SearchGapReason.TooMany);
        if (unplaced) gaps.Add(SearchGapReason.Unplaced);
        if (_cutPages.Contains(pageIndex)) gaps.Add(SearchGapReason.TooLong);
        return gaps;
    }

    /// <summary>A place in the text prepared for searching. Null when nothing of it is on the page.</summary>
    /// <param name="partly">Not all of it has a place, so the rectangles may miss some of it.</param>
    private SearchHit? MakeHit(nint page, nint text, int pageIndex, FoldedText content, int at, int length, out bool partly)
    {
        var start = content.Map[at];
        var end = LastOf(content.Map[at + length - 1]);
        var rects = ReadRects(text, start, end - start + 1).Select(r => ToDisplay(page, pageIndex, r)).ToArray();
        partly = rects.Length == 0;
        if (partly) return null;
        partly = Enumerable.Range(start, end - start + 1).Any(i => HasNoPlace(text, i));
        var from = SplitsPair(content.Text, Math.Max(0, at - 12)) ? at - 11 : Math.Max(0, at - 12);
        var to = Math.Min(content.Text.Length, at + length + 40);
        if (SplitsPair(content.Text, to)) to--;
        // Show the text as it is in the document, not as it was prepared for searching.
        var before = from < at ? ReadChars(text, content.Map[from], start) : "";
        var match = ReadChars(text, start, end + 1);
        var after = ReadChars(text, end + 1, LastOf(content.Map[to - 1]) + 1);
        return new SearchHit(pageIndex, rects, before + match + after, before.Length, match.Length);

        // Rare characters take two places, and the map has the first one.
        int LastOf(int place) => UnicodeAt(text, place, CountChars(text)).Paired ? place + 1 : place;
    }

    // A letter or digit without a box is in no rectangle. Spaces and added line ends have none by nature.
    private static bool HasNoPlace(nint text, int index)
    {
        var unit = Native.FPDFText_GetUnicode(text, index);
        if (unit > char.MaxValue || !char.IsLetterOrDigit((char)unit) || Native.FPDFText_IsGenerated(text, index) == 1) return false;
        return Native.FPDFText_GetCharBox(text, index, out var left, out var right, out var bottom, out var top) == 0 || !(right > left && top > bottom);
    }

    private static bool SplitsPair(string text, int at) => at > 0 && at < text.Length && char.IsSurrogatePair(text[at - 1], text[at]);

    private FoldedText FoldedTextOf(int pageIndex, nint text)
    {
        if (_textCache.TryGetValue(pageIndex, out var known)) return known;
        var count = CountChars(text);
        if (Native.FPDFText_CountChars(text) > MaxCharsPerPage) _cutPages.Add(pageIndex);
        else _cutPages.Remove(pageIndex);
        var folded = FoldedText.Fold(count, i => TextUnit(text, i, count));
        if (_textCacheSize + folded.Text.Length > TextCacheLimit)
        {
            _textCache.Clear();
            _textCacheSize = 0;
        }
        _textCache[pageIndex] = folded;
        _textCacheSize += folded.Text.Length;
        return folded;
    }

    // Folding needs both original indices to keep the match and its rectangles aligned.
    private static uint TextUnit(nint text, int index, int count)
    {
        var unit = Native.FPDFText_GetUnicode(text, index);
        if (unit is < 0xD800 or > 0xDFFF) return unit;
        var first = unit < 0xDC00 ? index : index - 1;
        return first >= 0 && UnicodeAt(text, first, count).Paired ? unit : 0xFFFD;
    }

    // A ToUnicode mapping may expose one character as two PDFium indices.
    // Never cross a generated space or line break, or join unrelated objects.
    private static (uint Unicode, bool Paired) UnicodeAt(nint text, int index, int count)
    {
        var high = Native.FPDFText_GetUnicode(text, index);
        if (high is < 0xD800 or > 0xDBFF || index + 1 >= count) return (high, false);
        var low = Native.FPDFText_GetUnicode(text, index + 1);
        if (low is < 0xDC00 or > 0xDFFF) return (high, false);
        var obj = Native.FPDFText_GetTextObject(text, index);
        if (obj == 0 || Native.FPDFText_IsGenerated(text, index) != 0 ||
            Native.FPDFText_IsGenerated(text, index + 1) != 0) return (high, false);
        var second = Native.FPDFText_GetTextObject(text, index + 1);
        if (obj != second && !ReadLayerPair(text, index, obj, second)) return (high, false);
        return ((uint)char.ConvertToUtf32((char)high, (char)low), true);
    }

    // Older FastPdf OCR layers positioned each UTF-16 unit separately. Only join
    // adjacent boxes along the same baseline in that invisible, fixed-width font.
    private static bool ReadLayerPair(nint text, int index, nint first, nint second)
    {
        const int invisible = 3;
        if (second == 0 || Native.FPDFTextObj_GetTextRenderMode(first) != invisible ||
            Native.FPDFTextObj_GetTextRenderMode(second) != invisible) return false;
        var font = Native.FPDFTextObj_GetFont(first);
        if (font == 0 || Native.FPDFTextObj_GetFont(second) != font || FontNameOf(font) != "FastPdfRead") return false;
        var size = Native.FPDFText_GetFontSize(text, index);
        if (size <= 0 || Native.FPDFText_GetFontSize(text, index + 1) != size ||
            Native.FPDFText_GetMatrix(text, index, out var a) == 0 ||
            Native.FPDFText_GetMatrix(text, index + 1, out var b) == 0 ||
            a.C != b.C || a.D != b.D || Native.FPDFText_GetCharOrigin(text, index, out var x, out var y) == 0 ||
            Native.FPDFText_GetCharOrigin(text, index + 1, out var u, out var v) == 0) return false;
        // The matrices are rounded to three decimals when the layer is written.
        var tolerance = 0.002 + size * 0.001;
        return Math.Abs(u - x - size * a.A) <= tolerance && Math.Abs(v - y - size * a.B) <= tolerance;
    }

    private static int CountChars(nint text) => Math.Clamp(Native.FPDFText_CountChars(text), 0, MaxCharsPerPage);

    private T WithText<T>(int pageIndex, Func<nint, nint, T> work) => WithPage(pageIndex, page =>
    {
        var text = Native.FPDFText_LoadPage(page);
        if (text == 0) throw new DamagedPageException($"The text of page {pageIndex + 1} is damaged.");
        try { return work(page, text); }
        finally { Native.FPDFText_ClosePage(text); }
    });

    /// <summary>The character at a point, or else the nearest one on the nearest line.</summary>
    private int CharAt(nint page, nint text, int pageIndex, (double X, double Y) point, double maxDistance)
    {
        var (x, y) = ToPage(page, pageIndex, point);
        var hit = Native.FPDFText_GetCharIndexAtPos(text, x, y, 4, 4);
        if (hit >= 0) return hit;

        var best = -1;
        var bestScore = double.MaxValue;
        for (var i = 0; i < CountChars(text); i++)
        {
            if (Native.FPDFText_GetCharBox(text, i, out var l, out var r, out var b, out var t) == 0 || r <= l || t <= b) continue;
            var dx = Math.Max(0, Math.Max(l - x, x - r));
            var dy = Math.Max(0, Math.Max(b - y, y - t));
            if (dx > maxDistance || dy > maxDistance) continue;
            var score = dy * 100 + dx;
            if (score < bestScore) (best, bestScore) = (i, score);
        }
        return best;
    }

    private static List<FsRectF> ReadRects(nint text, int start, int count)
    {
        var rects = new List<FsRectF>();
        var n = Native.FPDFText_CountRects(text, start, count);
        for (var i = 0; i < n; i++)
            if (Native.FPDFText_GetRect(text, i, out var l, out var t, out var r, out var b) != 0 && r > l && t > b)
                rects.Add(new FsRectF { Left = (float)l, Top = (float)t, Right = (float)r, Bottom = (float)b });
        return rects;
    }

    private (double X, double Y) ToPage(nint page, int pageIndex, (double X, double Y) point)
    {
        var (w, h) = CoordinateSpace(pageIndex);
        Native.FPDF_DeviceToPage(page, 0, 0, w, h, 0, (int)(point.X * CoordinateScale), (int)(point.Y * CoordinateScale), out var x, out var y);
        return (x, y);
    }
}
