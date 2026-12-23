using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Result of an automatic scroll through the document.</summary>
internal sealed record ScrollResult(int Frames, double Seconds, double LongestGapMs, int GapsOver100Ms, double BlankPercent);

/// <summary>Shows one document as a continuous column of pages.</summary>
internal sealed class PdfView : Control
{
    public const double MinZoom = 0.25, MaxZoom = 4;
    private const double PointToDip = 96.0 / 72;
    private const double Gap = 10;
    public const long WholePagePixels = 16_000_000;
    private const long CacheBytes = 300L << 20;

    private static readonly IBrush Background = Look.Desk;
    private static readonly IBrush SelectionBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x55, 0x2B, 0x6C, 0xB0));

    private sealed record Drawn(WriteableBitmap Bitmap, RenderArea Area, bool Stale);
    private sealed record Pending(RenderArea Area, CancellationTokenSource Stop);

    private readonly PdfDocument _document;
    private readonly Dictionary<int, Drawn> _drawn = [];
    private readonly Dictionary<int, Pending> _pending = [];
    private readonly HashSet<int> _failed = [];
    private double[] _tops = [];
    private double _contentWidth, _contentHeight;
    private double _zoom = 1;
    private bool _fitWidth = true;
    private Vector _offset;
    private bool _attached;
    private EarlyPage? _early;
    private bool _firstPageShown;
    private bool _lastFrameBlank;

    private (int Page, Point Point)? _dragFrom;
    private (int Page, Point Point)? _dragTo;
    private bool _selecting;
    private TextRange? _selection;

    /// <summary>Scroll position, zoom or page sizes changed.</summary>
    public event Action? ViewChanged;

    /// <summary>The first page is on the screen.</summary>
    public event Action? FirstPageShown;

    /// <summary>The user finished selecting text with the mouse.</summary>
    public event Action<TextRange>? TextSelected;

    public PdfView(PdfDocument document, EarlyPage? early = null)
    {
        _document = document;
        _early = early;
        Focusable = true;
        ClipToBounds = true;
        Layout();
    }

    public double Zoom => _zoom;
    public bool FitsWidth => _fitWidth;
    public Vector Offset => _offset;
    public Size Content => new(_contentWidth, _contentHeight);
    public int CurrentPage => PageAt(_offset.Y + Bounds.Height / 3);

    private double Scaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    // Layout and scrolling

    public static double FitWidthZoom(PdfDocument document, double viewWidth) =>
        Math.Clamp((viewWidth - 2 * Gap) / (document.PageSizes.Max(s => s.Width) * PointToDip), MinZoom, MaxZoom);

    public static RenderArea WholePageArea(PdfDocument document, int page, double zoom, double scaling)
    {
        var size = document.PageSizes[page];
        var width = Math.Max(1, (int)Math.Round(size.Width * PointToDip * zoom * scaling));
        var height = Math.Max(1, (int)Math.Round(size.Height * PointToDip * zoom * scaling));
        return new RenderArea(width, height, 0, 0, width, height);
    }

    private void Layout()
    {
        var sizes = _document.PageSizes;
        var widest = sizes.Max(s => s.Width) * PointToDip;
        if (_fitWidth && Bounds.Width > 2 * Gap)
            _zoom = FitWidthZoom(_document, Bounds.Width);
        _tops = new double[sizes.Length];
        var y = Gap;
        for (var i = 0; i < sizes.Length; i++)
        {
            _tops[i] = y;
            y += sizes[i].Height * PointToDip * _zoom + Gap;
        }
        _contentHeight = y;
        _contentWidth = widest * _zoom + 2 * Gap;
    }

    private int PageAt(double y)
    {
        var i = Array.BinarySearch(_tops, y);
        return Math.Clamp(i >= 0 ? i : ~i - 1, 0, _tops.Length - 1);
    }

    /// <summary>Where a page is on the control, aligned to whole screen pixels so that text stays sharp.</summary>
    private Rect PageRectOnScreen(int page)
    {
        var size = _document.PageSizes[page];
        var width = size.Width * PointToDip * _zoom;
        var x = Math.Max(Bounds.Width, _contentWidth) / 2 - width / 2 - _offset.X;
        var s = Scaling;
        return new Rect(Math.Round(x * s) / s, Math.Round((_tops[page] - _offset.Y) * s) / s,
            width, size.Height * PointToDip * _zoom);
    }

    public void ScrollTo(Vector offset)
    {
        var next = new Vector(
            Math.Clamp(offset.X, 0, Math.Max(0, _contentWidth - Bounds.Width)),
            Math.Clamp(offset.Y, 0, Math.Max(0, _contentHeight - Bounds.Height)));
        if (next == _offset) return;
        _offset = next;
        Refresh();
    }

    public void ScrollBy(double x, double y) => ScrollTo(_offset + new Vector(x, y));

    public void GoToPage(int page) => ScrollTo(new Vector(_offset.X, _tops[Math.Clamp(page, 0, _tops.Length - 1)] - Gap));

    /// <summary>Changes the zoom and keeps the point under <paramref name="anchor"/> where it is.</summary>
    public void SetZoom(double zoom, Point? anchor = null)
    {
        _fitWidth = false;
        Relayout(() => _zoom = Math.Clamp(zoom, MinZoom, MaxZoom), anchor);
    }

    public void SetFitWidth()
    {
        _fitWidth = true;
        Relayout(() => { }, null);
    }

    public void PageSizesChanged() => Relayout(() => { }, null);

    private void Relayout(Action change, Point? anchor)
    {
        var at = anchor ?? new Point(Bounds.Width / 2, 0);
        var page = PageAt(at.Y + _offset.Y);
        var before = PageRectOnScreen(page);
        var fx = before.Width > 0 ? (at.X - before.X) / before.Width : 0;
        var fy = before.Height > 0 ? (at.Y - before.Y) / before.Height : 0;
        change();
        Layout();
        _offset = default;
        var after = PageRectOnScreen(page);
        _offset = new Vector(
            Math.Clamp(after.X + fx * after.Width - at.X, 0, Math.Max(0, _contentWidth - Bounds.Width)),
            Math.Clamp(after.Y + fy * after.Height - at.Y, 0, Math.Max(0, _contentHeight - Bounds.Height)));
        Refresh();
    }

    private void Refresh()
    {
        RequestPages();
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Relayout(() => { }, null);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        RequestPages();
    }

    /// <summary>A tab in the background keeps no bitmaps.</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        foreach (var p in _pending.Values) p.Stop.Cancel();
        _pending.Clear();
        foreach (var d in _drawn.Values) d.Bitmap.Dispose();
        _drawn.Clear();
    }

    // Rendering

    private (int First, int Last) VisiblePages() => (PageAt(_offset.Y), PageAt(_offset.Y + Bounds.Height));

    /// <summary>The whole page, or only the part near the window when the page would need too much memory.</summary>
    private RenderArea AreaFor(int page)
    {
        var rect = PageRectOnScreen(page);
        var s = Scaling;
        var whole = WholePageArea(_document, page, _zoom, s);
        var (width, height) = (whole.Width, whole.Height);
        if ((long)width * height <= WholePagePixels) return whole;

        var marginX = Bounds.Width / 2;
        var marginY = Bounds.Height / 2;
        var left = Math.Clamp((int)((-rect.X - marginX) * s), 0, width - 1);
        var top = Math.Clamp((int)((-rect.Y - marginY) * s), 0, height - 1);
        var right = Math.Clamp((int)((Bounds.Width - rect.X + marginX) * s), left + 1, width);
        var bottom = Math.Clamp((int)((Bounds.Height - rect.Y + marginY) * s), top + 1, height);
        return new RenderArea(width, height, left, top, right - left, bottom - top);
    }

    /// <summary>True when <paramref name="have"/> has every pixel of the page that is now in the window.</summary>
    private bool Covers(RenderArea have, int page)
    {
        var want = AreaFor(page);
        if (have.PageWidth != want.PageWidth || have.PageHeight != want.PageHeight) return false;
        if (have.Width == want.PageWidth && have.Height == want.PageHeight) return true;
        var rect = PageRectOnScreen(page);
        var s = Scaling;
        var left = Math.Max(0, -rect.X * s);
        var top = Math.Max(0, -rect.Y * s);
        var right = Math.Min(want.PageWidth, (Bounds.Width - rect.X) * s);
        var bottom = Math.Min(want.PageHeight, (Bounds.Height - rect.Y) * s);
        return have.X <= left + 1 && have.Y <= top + 1 && have.X + have.Width >= right - 1 && have.Y + have.Height >= bottom - 1;
    }

    private void RequestPages()
    {
        if (!_attached || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        UseEarlyPage();
        var (first, last) = VisiblePages();
        foreach (var (page, pending) in _pending.ToArray())
            if (page < first - 1 || page > last + 1 || !Covers(pending.Area, page))
            {
                pending.Stop.Cancel();
                _pending.Remove(page);
            }
        for (var page = first; page <= last; page++) Request(page, PdfPriority.Visible);
        if (last + 1 < _tops.Length) Request(last + 1, PdfPriority.Neighbor);
        if (first > 0) Request(first - 1, PdfPriority.Neighbor);
        Evict(first, last);
    }

    /// <summary>Shows the page that was drawn during start-up, when it has the right size.</summary>
    private void UseEarlyPage()
    {
        if (_early is not { } early) return;
        _early = null;
        if (early.Area != AreaFor(0) || _drawn.ContainsKey(0)) return;
        var bitmap = NewBitmap(early.Area);
        using (var buffer = bitmap.Lock())
            for (var y = 0; y < early.Area.Height; y++)
                Marshal.Copy(early.Pixels, y * early.Area.Width * 4, buffer.Address + y * buffer.RowBytes, early.Area.Width * 4);
        _drawn[0] = new Drawn(bitmap, early.Area, false);
    }

    private static WriteableBitmap NewBitmap(RenderArea area) =>
        new(new PixelSize(area.Width, area.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);

    private void Request(int page, PdfPriority priority)
    {
        if (_failed.Contains(page) || _pending.ContainsKey(page)) return;
        if (_drawn.TryGetValue(page, out var have) && !have.Stale && Covers(have.Area, page)) return;
        _ = RenderPage(page, AreaFor(page), priority);
    }

    private async Task RenderPage(int page, RenderArea area, PdfPriority priority)
    {
        var pending = new Pending(area, new CancellationTokenSource());
        _pending[page] = pending;
        var bitmap = NewBitmap(area);
        var keep = false;
        try
        {
            using (var buffer = bitmap.Lock())
                await _document.RenderAsync(page, area, buffer.Address, buffer.RowBytes, priority, ct: pending.Stop.Token);
            keep = _attached && _pending.GetValueOrDefault(page) == pending;
        }
        catch (OperationCanceledException)
        {
            // The page left the window or the zoom changed.
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            _failed.Add(page);
            Timing.Log($"page {page + 1} failed: {e.Message}");
        }

        if (_pending.GetValueOrDefault(page) == pending) _pending.Remove(page);
        if (!keep)
        {
            bitmap.Dispose();
            return;
        }
        if (_drawn.Remove(page, out var old)) old.Bitmap.Dispose();
        _drawn[page] = new Drawn(bitmap, area, false);
        RequestPages();
        InvalidateVisual();
    }

    private void Evict(int first, int last)
    {
        var total = _drawn.Values.Sum(d => (long)d.Area.Width * d.Area.Height * 4);
        foreach (var page in _drawn.Keys.Where(p => p < first || p > last)
                     .OrderByDescending(p => p < first ? first - p : p - last).ToArray())
        {
            if (total <= CacheBytes) return;
            var d = _drawn[page];
            total -= (long)d.Area.Width * d.Area.Height * 4;
            d.Bitmap.Dispose();
            _drawn.Remove(page);
        }
    }

    /// <summary>Draws a page again after its content changed. The old picture stays until the new one is ready.</summary>
    public void PageChanged(int page)
    {
        if (_pending.Remove(page, out var pending)) pending.Stop.Cancel();
        if (_drawn.TryGetValue(page, out var d)) _drawn[page] = d with { Stale = true };
        Refresh();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Background, new Rect(Bounds.Size));
        var (first, last) = VisiblePages();
        var s = Scaling;
        var blank = false;
        for (var page = first; page <= last; page++)
        {
            var rect = PageRectOnScreen(page);
            context.FillRectangle(Look.PageEdge, rect.Inflate(1));
            context.FillRectangle(Brushes.White, rect);
            if (!_drawn.TryGetValue(page, out var d))
            {
                blank |= !_failed.Contains(page);
                continue;
            }
            blank |= !Covers(d.Area, page);
            // A bitmap from another zoom level is stretched until the right one is ready.
            var sx = rect.Width / d.Area.PageWidth;
            var sy = rect.Height / d.Area.PageHeight;
            var exact = Math.Abs(sx * s - 1) < 0.002 && Math.Abs(sy * s - 1) < 0.002;
            if (exact) sx = sy = 1 / s;
            var target = new Rect(rect.X + d.Area.X * sx, rect.Y + d.Area.Y * sy, d.Area.Width * sx, d.Area.Height * sy);
            using (context.PushRenderOptions(new RenderOptions
                   { BitmapInterpolationMode = exact ? BitmapInterpolationMode.None : BitmapInterpolationMode.LowQuality }))
                context.DrawImage(d.Bitmap, new Rect(0, 0, d.Area.Width, d.Area.Height), target);
        }

        if (_selection is { } selection && selection.Page >= first && selection.Page <= last)
        {
            var origin = PageRectOnScreen(selection.Page).Position;
            var k = PointToDip * _zoom;
            foreach (var r in selection.Rects)
                context.FillRectangle(SelectionBrush, new Rect(origin.X + r.X * k, origin.Y + r.Y * k, r.Width * k, r.Height * k));
        }

        _lastFrameBlank = blank;
        if (!blank && !_firstPageShown)
        {
            _firstPageShown = true;
            // The next animation frame begins once this one has been handed to the screen.
            Dispatcher.UIThread.Post(() =>
                TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => FirstPageShown?.Invoke()));
        }
    }

    // Mouse

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            SetZoom(_zoom * Math.Pow(1.15, e.Delta.Y), e.GetPosition(this));
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            ScrollBy(-e.Delta.Y * 120, 0);
        else
            ScrollBy(-e.Delta.X * 120, -e.Delta.Y * 120);
        e.Handled = true;
    }

    private (int Page, Point Point) ToPage(Point p)
    {
        var page = PageAt(p.Y + _offset.Y);
        var rect = PageRectOnScreen(page);
        var k = PointToDip * _zoom;
        return (page, new Point((p.X - rect.X) / k, (p.Y - rect.Y) / k));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragFrom = ToPage(e.GetPosition(this));
        _dragTo = null;
        _selection = null;
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragFrom is null) return;
        var to = ToPage(e.GetPosition(this));
        if (to.Page != _dragFrom.Value.Page) return;
        _dragTo = to;
        _ = UpdateSelection();
    }

    protected override async void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragFrom is not { } from) return;
        var to = _dragTo;
        _dragFrom = _dragTo = null;
        e.Pointer.Capture(null);
        if (to is null) return;
        var range = await Select(from.Page, from.Point, to.Value.Point);
        _selection = range;
        InvalidateVisual();
        if (range is not null) TextSelected?.Invoke(range);
    }

    /// <summary>Asks for one selection at a time, so that fast mouse moves do not pile up.</summary>
    private async Task UpdateSelection()
    {
        if (_selecting) return;
        _selecting = true;
        try
        {
            while (_dragFrom is { } from && _dragTo is { } to)
            {
                var range = await Select(from.Page, from.Point, to.Point);
                if (_dragFrom is null) return;
                if (range is not null) _selection = range;
                InvalidateVisual();
                if (_dragTo == to) return;
            }
        }
        finally
        {
            _selecting = false;
        }
    }

    private async Task<TextRange?> Select(int page, Point from, Point to)
    {
        try
        {
            return await _document.SelectTextAsync(page, (from.X, from.Y), (to.X, to.Y));
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public void ClearSelection()
    {
        _selection = null;
        InvalidateVisual();
    }

    // Measuring

    /// <summary>Scrolls down at a steady speed and measures every frame.</summary>
    public async Task<ScrollResult> MeasureScrollAsync(TimeSpan duration, double dipPerSecond)
    {
        var top = TopLevel.GetTopLevel(this) ?? throw new InvalidOperationException("The view is not on the screen.");
        ScrollTo(default);
        var done = new TaskCompletionSource<ScrollResult>();
        var clock = Stopwatch.StartNew();
        double last = 0, longest = 0;
        int frames = 0, blank = 0, slow = 0;

        void Frame(TimeSpan _)
        {
            var now = clock.Elapsed.TotalMilliseconds;
            var gap = now - last;
            last = now;
            frames++;
            if (_lastFrameBlank) blank++;
            longest = Math.Max(longest, gap);
            if (gap > 100) slow++;
            var atEnd = _offset.Y >= _contentHeight - Bounds.Height - 1;
            if (clock.Elapsed >= duration || !_attached || atEnd)
            {
                done.TrySetResult(new ScrollResult(frames, clock.Elapsed.TotalSeconds, longest, slow, 100.0 * blank / frames));
                return;
            }
            ScrollBy(0, dipPerSecond * Math.Min(gap, 250) / 1000);
            top.RequestAnimationFrame(Frame);
        }

        top.RequestAnimationFrame(Frame);
        return await done.Task;
    }
}
