using FastPdf.Engine;

namespace FastPdf.Preview;

/// <summary>Where each page is when all pages stand below each other. All values are pixels.</summary>
internal sealed class PreviewLayout
{
    private readonly long[] _tops;
    private readonly int[] _widths, _heights;

    public long Height { get; }
    public int Width { get; }
    public int PageCount => _tops.Length;

    public PreviewLayout(IReadOnlyList<PageSize> pages, int viewWidth, double zoom, int margin, int gap)
    {
        const int tallest = 1 << 24;
        _tops = new long[pages.Count];
        _widths = new int[pages.Count];
        _heights = new int[pages.Count];
        var widest = pages.Count == 0 ? 1 : pages.Max(p => p.Width);
        var room = Math.Max(16, viewWidth - 2 * margin) * zoom;
        Width = (int)room + 2 * margin;
        long y = gap;
        for (var i = 0; i < pages.Count; i++)
        {
            _tops[i] = y;
            _widths[i] = Math.Max(1, (int)(room * pages[i].Width / widest));
            _heights[i] = (int)Math.Clamp(room * pages[i].Height / widest, 1, tallest);
            y += _heights[i] + gap;
        }
        Height = y;
    }

    public long Top(int page) => _tops[page];
    public int PageWidth(int page) => _widths[page];
    public int PageHeight(int page) => _heights[page];

    /// <summary>The page at a height, or the next one when the height is between two pages.</summary>
    public int PageAt(long y)
    {
        var found = Array.BinarySearch(_tops, y);
        var page = found >= 0 ? found : Math.Max(0, ~found - 1);
        return page < _tops.Length - 1 && y >= _tops[page] + _heights[page] ? page + 1 : page;
    }

    /// <summary>The size to draw a page at. Very large pages are drawn smaller and then stretched.</summary>
    public (int Width, int Height) DrawSize(int page)
    {
        const double limit = 8_000_000;
        double width = _widths[page], height = _heights[page];
        var shrink = Math.Min(1, Math.Sqrt(limit / (width * height)));
        return (Math.Max(1, (int)(width * shrink)), Math.Clamp((int)(height * shrink), 1, (int)limit));
    }
}
