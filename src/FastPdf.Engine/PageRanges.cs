using System.Globalization;

namespace FastPdf.Engine;

/// <summary>Pages First to Last, counted from 1.</summary>
public readonly record struct PageRange(int First, int Last)
{
    public int Count => Last - First + 1;
    public override string ToString() => First == Last ? $"{First}" : $"{First}-{Last}";
}

public static class PageRanges
{
    /// <summary>
    /// Reads "1-3, 5, 8-". Full-width characters and Chinese commas also work. Returns null when the text is not
    /// a list of pages, or names a page that the document does not have.
    /// </summary>
    public static IReadOnlyList<PageRange>? Parse(string text, int pageCount)
    {
        // Search folding can drop invisible characters or turn a superscript into
        // another digit. In a page list only the digits and separators below count.
        var plain = text.ToCharArray();
        for (var i = 0; i < plain.Length; i++)
        {
            var c = plain[i];
            if (char.IsAsciiDigit(c) || char.IsWhiteSpace(c)) continue;
            if (c is >= '０' and <= '９') plain[i] = (char)('0' + c - '０');
            else if (",;、，；､﹐﹑﹔︐︑︔\u037E".Contains(c)) plain[i] = ',';
            else if ("-~–—－～﹣﹘︱︲".Contains(c)) plain[i] = '-';
            else return null;
        }
        var ranges = new List<PageRange>();
        foreach (var part in new string(plain).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split('-', StringSplitOptions.TrimEntries);
            if (ends.Length > 2 || !TryPage(ends[0], 1, out var first) || !TryPage(ends[^1], pageCount, out var last)) return null;
            if (ends.Length == 1) last = first;
            if (part == "-" || first < 1 || last < first || last > pageCount) return null;
            ranges.Add(new PageRange(first, last));
        }
        return ranges.Count > 0 ? ranges : null;
    }

    private static bool TryPage(string text, int whenEmpty, out int page)
    {
        page = whenEmpty;
        return text.Length == 0 || int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out page);
    }

    /// <summary>Joins neighbouring pages, so that a long list stays short. The order is kept. Pages count from 1.</summary>
    public static IReadOnlyList<PageRange> Join(IEnumerable<int> pages)
    {
        var ranges = new List<PageRange>();
        foreach (var page in pages)
        {
            if (ranges.Count > 0 && ranges[^1].Last + 1 == page) ranges[^1] = ranges[^1] with { Last = page };
            else ranges.Add(new PageRange(page, page));
        }
        return ranges;
    }
}
