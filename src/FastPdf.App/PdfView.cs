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

/// <summary>Where a document was left. Position is the page number plus how far down that page the window starts. Zoom 0 fits the width.</summary>
internal readonly record struct ViewState(double Position, double Zoom, int Turns)
{
    public int Page => (int)Position;
}

/// <summary>Shows one document as a continuous column of pages.</summary>
internal sealed partial class PdfView : Control
{
    public const double MinZoom = 0.25, MaxZoom = 4;
    private const double PointToDip = 96.0 / 72;
    private const double Gap = 10;
    public const long WholePagePixels = 16_000_000;
    private const long CacheBytes = 300L << 20;

    private const double ClickSlack = 4;

    private static readonly IBrush Background = Look.Desk;
    private static readonly IBrush HitBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x50, 0xFF, 0x9A, 0x1F));
    private static readonly IBrush CurrentHitBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x90, 0xFF, 0x7A, 0x00));
    private static readonly IPen ChosenPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0x2B, 0x6C, 0xB0)), 2);
    private static readonly Cursor Hand = new(StandardCursorType.Hand), Cross = new(StandardCursorType.Cross);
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
    private int _turns;
    private double? _startPosition;
    private Vector _offset;
    private bool _attached;
    private EarlyPage? _early;
    private bool _firstPageShown;
    private bool _lastFrameBlank;
    private bool _drawnSinceShown;

    private readonly Dictionary<int, PageItems> _items = [];
    private readonly HashSet<int> _loadingItems = [];
    private int _itemsVersion;
    private IReadOnlyDictionary<int, List<SearchHit>> _hits = new Dictionary<int, List<SearchHit>>();
    private SearchHit? _currentHit;
    private PdfAnnotation? _chosen;
    private bool _placingNote;

    private Point _pressedAt;
    private (PdfAnnotation Item, int Version)? _pressedAnnotation;
    private bool _dragging;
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

    /// <summary>An annotation click. Reload it if the page changed between press and release.</summary>
    public event Action<PdfAnnotation, bool>? AnnotationClicked;
    public event Action<PageLink>? LinkClicked;
    public event Action<int, Point>? NotePlaced;

    /// <summary>The user clicked or pressed anywhere, before anything else happens.</summary>
    public event Action? Pressed;

    public PdfView(PdfDocument document, EarlyPage? early = null, ViewState state = default)
    {
        _document = document;
        _early = early;
        _turns = state.Turns & 3;
        _fitWidth = state.Zoom <= 0;
        if (!_fitWidth) _zoom = Math.Clamp(state.Zoom, MinZoom, MaxZoom);
        if (state.Position > 0 && state.Position < document.PageCount) _startPosition = state.Position;
        Focusable = true;
        ClipToBounds = true;
        Layout();
    }

    public double Zoom => _zoom;
    public Vector Offset => _offset;
    public Size Content => new(_contentWidth, _contentHeight);
    /// <summary>Whether the visible pages have been drawn since the view was last put in the window.</summary>
    public bool IsDrawn => _drawnSinceShown && !_lastFrameBlank;
    public int CurrentPage => PageAt(_offset.Y + Bounds.Height / 3);
    public TextRange? Selection => _selection;

    public ViewState State
    {
        get
        {
            var page = PageAt(_offset.Y);
            var height = SizeOf(page).Height * PointToDip * _zoom;
            var position = _startPosition ?? page + Math.Clamp((_offset.Y - _tops[page]) / height, 0, 0.999);
            return new ViewState(position, _fitWidth ? 0 : _zoom, _turns);
        }
    }

    /// <summary>How far the document is scrolled, as a page number and how much of that page is above the window.</summary>
    public double Position => State.Position;

    public void ScrollToPosition(double position)
    {
        if (_startPosition is not null)
        {
            _startPosition = Math.Clamp(position, 0, _tops.Length - 0.001);
            return;
        }
        var page = Math.Clamp((int)Math.Floor(position), 0, _tops.Length - 1);
        ScrollTo(new Vector(_offset.X, _tops[page] + (position - page) * SizeOf(page).Height * PointToDip * _zoom));
    }

    /// <summary>While on, the next click tells where a note goes.</summary>
    public bool PlacingNote
    {
        get => _placingNote;
        set { _placingNote = value; Cursor = value ? Cross : null; }
    }

    private double Scaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    // Layout and scrolling

    /// <summary>The size of a page as it is shown, after turning.</summary>
    private static PageSize Turned(PageSize size, int turns) => turns % 2 == 0 ? size : new PageSize(size.Height, size.Width);

    private PageSize SizeOf(int page) => Turned(_document.PageSizes[page], _turns);

    public static double FitWidthZoom(PdfDocument document, double viewWidth, int turns = 0) =>
        Math.Clamp((viewWidth - 2 * Gap) / (document.PageSizes.Max(s => Turned(s, turns).Width) * PointToDip), MinZoom, MaxZoom);

    public static RenderArea WholePageArea(PdfDocument document, int page, double zoom, double scaling, int turns = 0)
    {
        var size = Turned(document.PageSizes[page], turns);
        var width = Math.Max(1, (int)Math.Round(size.Width * PointToDip * zoom * scaling));
        var height = Math.Max(1, (int)Math.Round(size.Height * PointToDip * zoom * scaling));
        return new RenderArea(width, height, 0, 0, width, height, turns);
    }

    private void Layout()
    {
        var sizes = _document.PageSizes;
        var widest = sizes.Max(s => Turned(s, _turns).Width) * PointToDip;
        if (_fitWidth && Bounds.Width > 2 * Gap)
            _zoom = FitWidthZoom(_document, Bounds.Width, _turns);
        _tops = new double[sizes.Length];
        var y = Gap;
        for (var i = 0; i < sizes.Length; i++)
        {
            _tops[i] = y;
            y += SizeOf(i).Height * PointToDip * _zoom + Gap;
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
        var size = SizeOf(page);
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

    /// <summary>Shows one whole page in the window.</summary>
    public void SetFitPage()
    {
        var size = SizeOf(CurrentPage);
        var page = CurrentPage;
        SetZoom(Math.Min((Bounds.Width - 2 * Gap) / size.Width, (Bounds.Height - 2 * Gap) / size.Height) / PointToDip);
        GoToPage(page);
    }

    /// <summary>Turns every page a quarter clockwise. Only the view changes, not the file.</summary>
    public void Turn()
    {
        var page = CurrentPage;
        _turns = (_turns + 1) & 3;
        Layout();
        _offset = default;
        GoToPage(page);
        Refresh();
    }

    /// <summary>Scrolls so that a spot of a page is comfortably in view. Does nothing when it already is.</summary>
    public void BringIntoView(int page, PageRect area)
    {
        var spot = ToScreen(page, area);
        var room = new Rect(Bounds.Size).Deflate(new Thickness(20, 40));
        if (room.Contains(spot)) return;
        var x = spot.X < room.X || spot.Right > room.Right ? spot.Center.X - Bounds.Width / 2 : 0;
        ScrollBy(x, spot.Center.Y - Bounds.Height / 3);
    }

    /// <summary>Goes to a place that is <paramref name="down"/> points below the top of a page.</summary>
    public void GoTo(int page, double down)
    {
        var y = _turns == 0 ? down * PointToDip * _zoom : 0;
        ScrollTo(new Vector(_offset.X, _tops[Math.Clamp(page, 0, _tops.Length - 1)] + y - Gap));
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
        if (_startPosition is { } start && Bounds is { Width: > 0, Height: > 0 })
        {
            _startPosition = null;
            Layout();
            var page = (int)start;
            var into = (start - page) * SizeOf(page).Height * PointToDip * _zoom;
            _offset = new Vector(0, Math.Clamp(_tops[page] + (into > 1 ? into : -Gap), 0, Math.Max(0, _contentHeight - Bounds.Height)));
            Refresh();
            return;
        }
        Relayout(() => { }, null);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _drawnSinceShown = false;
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
        var whole = WholePageArea(_document, page, _zoom, s, _turns);
        var (width, height) = (whole.Width, whole.Height);
        // Of pages that are lower than the window, many are drawn at once.
        var most = Math.Max(WholePagePixels / 16, WholePagePixels * Math.Min(1, height / Math.Max(1, Bounds.Height * s)));
        if ((long)width * height <= most) return whole;

        var marginX = Bounds.Width / 2;
        var marginY = Bounds.Height / 2;
        var left = Math.Clamp((int)((-rect.X - marginX) * s), 0, width - 1);
        var top = Math.Clamp((int)((-rect.Y - marginY) * s), 0, height - 1);
        var right = Math.Clamp((int)((Bounds.Width - rect.X + marginX) * s), left + 1, width);
        var bottom = Math.Clamp((int)((Bounds.Height - rect.Y + marginY) * s), top + 1, height);
        return new RenderArea(width, height, left, top, right - left, bottom - top, _turns);
    }

    /// <summary>True when <paramref name="have"/> has every pixel of the page that is now in the window.</summary>
    private bool Covers(RenderArea have, int page)
    {
        var want = AreaFor(page);
        if (have.PageWidth != want.PageWidth || have.PageHeight != want.PageHeight || have.Turns != want.Turns) return false;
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
        // Do not allocate and render off-screen bitmaps while presenting the first visible frame.
        if (_firstPageShown) RequestNeighbors(first, last);
        for (var page = first; page <= last; page++) _ = LoadItems(page);
        LoadVisibleContents();
        Evict(first, last);
    }

    private void RequestNeighbors(int first, int last)
    {
        if (last + 1 < _tops.Length) Request(last + 1, PdfPriority.Neighbor);
        if (first > 0) Request(first - 1, PdfPriority.Neighbor);
    }

    /// <summary>Shows the page that was drawn during start-up, when it has the right size.</summary>
    private void UseEarlyPage()
    {
        if (_early is not { } early) return;
        _early = null;
        if (early.Area != AreaFor(early.Page) || _drawn.ContainsKey(early.Page)) return;
        var bitmap = NewBitmap(early.Area);
        using (var buffer = bitmap.Lock())
        {
            var stride = early.Area.Width * 4;
            if (stride == buffer.RowBytes)
                Marshal.Copy(early.Pixels, 0, buffer.Address, early.Pixels.Length);
            else
                for (var y = 0; y < early.Area.Height; y++)
                    Marshal.Copy(early.Pixels, y * stride, buffer.Address + y * buffer.RowBytes, stride);
        }
        _drawn[early.Page] = new Drawn(bitmap, early.Area, false);
        Timing.Stage("early page used");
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
            if (_failed.Add(page) && !pending.Stop.IsCancellationRequested) ProblemLog.Report(ProblemStage.Render, e);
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
        _hover = null;
        _items.Remove(page);
        _fields.Remove(page);
        _contents.Remove(page);
        _failed.Remove(page);
        _itemsVersion++;
        Refresh();
    }

    /// <summary>Loads what can be clicked on a page, once its picture is there.</summary>
    private async Task LoadItems(int page)
    {
        if (_items.ContainsKey(page) || !_drawn.TryGetValue(page, out var d) || d.Stale || !_loadingItems.Add(page)) return;
        try
        {
            int version;
            do
            {
                version = _itemsVersion;
                _items[page] = await _document.GetItemsAsync(page);
                if (_document.CanFillForm) _fields[page] = await _document.GetFieldsAsync(page);
            } while (version != _itemsVersion);
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException)
        {
            _items[page] = new PageItems([], []);
        }
        finally
        {
            _loadingItems.Remove(page);
        }
    }

    public void SetHits(IReadOnlyDictionary<int, List<SearchHit>> hits, SearchHit? current)
    {
        _hits = hits;
        _currentHit = current;
        InvalidateVisual();
    }

    /// <summary>Draws a frame around an annotation. Null removes it.</summary>
    public void Choose(PdfAnnotation? annotation)
    {
        _chosen = annotation;
        InvalidateVisual();
    }

    public void SetSelection(TextRange? range)
    {
        _selection = range;
        InvalidateVisual();
    }

    /// <summary>Where a part of a page is on this control.</summary>
    public Rect ToScreen(int page, PageRect r)
    {
        var origin = PageRectOnScreen(page).Position;
        var size = _document.PageSizes[page];
        var k = PointToDip * _zoom;
        var (x, y, w, h) = _turns switch
        {
            1 => (size.Height - r.Y - r.Height, r.X, r.Height, r.Width),
            2 => (size.Width - r.X - r.Width, size.Height - r.Y - r.Height, r.Width, r.Height),
            3 => (r.Y, size.Width - r.X - r.Width, r.Height, r.Width),
            _ => (r.X, r.Y, r.Width, r.Height),
        };
        return new Rect(origin.X + x * k, origin.Y + y * k, w * k, h * k);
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

        for (var page = first; page <= last; page++)
        {
            if (!_hits.TryGetValue(page, out var hits)) continue;
            foreach (var hit in hits)
                foreach (var r in hit.Rects)
                    context.FillRectangle(hit == _currentHit ? CurrentHitBrush : HitBrush, ToScreen(page, r).Inflate(1));
        }
        if (_selection is { } selection && selection.Page >= first && selection.Page <= last)
            foreach (var r in selection.Rects)
                context.FillRectangle(SelectionBrush, ToScreen(selection.Page, r));
        if (_chosen is { } chosen && chosen.Page >= first && chosen.Page <= last)
            context.DrawRectangle(null, ChosenPen, ToScreen(chosen.Page, chosen.Bounds).Inflate(3), 3, 3);

        DrawEditing(context, first, last);
        DrawDifferences(context, first, last);

        _lastFrameBlank = blank;
        _drawnSinceShown = true;
        if (!blank && !_firstPageShown)
        {
            _firstPageShown = true;
            // The next animation frame begins once this one has been handed to the screen.
            Dispatcher.UIThread.Post(() =>
                TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ =>
                {
                    FirstPageShown?.Invoke();
                    if (!_attached || Bounds.Width <= 0 || Bounds.Height <= 0) return;
                    var visible = VisiblePages();
                    RequestNeighbors(visible.First, visible.Last);
                }));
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
        return (page, ToPage(p, page));
    }

    /// <summary>Where a point is in the coordinates of a certain page, also when it is outside that page.</summary>
    private Point ToPage(Point p, int page)
    {
        var rect = PageRectOnScreen(page);
        var k = PointToDip * _zoom;
        var size = _document.PageSizes[page];
        var (x, y) = ((p.X - rect.X) / k, (p.Y - rect.Y) / k);
        return _turns switch
        {
            1 => new Point(y, size.Height - x),
            2 => new Point(size.Width - x, size.Height - y),
            3 => new Point(size.Width - y, x),
            _ => new Point(x, y),
        };
    }

    private static bool Contains(PageRect r, Point p, double slack = 1) =>
        p.X >= r.X - slack && p.Y >= r.Y - slack && p.X <= r.X + r.Width + slack && p.Y <= r.Y + r.Height + slack;

    private PdfAnnotation? AnnotationAt(int page, Point p) =>
        _items.GetValueOrDefault(page)?.Annotations.LastOrDefault(a => a.Rects.Any(r => Contains(r, p)));

    private PageLink? LinkAt(int page, Point p) =>
        _items.GetValueOrDefault(page)?.Links.LastOrDefault(l => Contains(l.Area, p));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // Pressed closes an open card, and with it the frame that this drag may take hold of.
        var at = e.GetPosition(this);
        var grip = GripAt(at);
        var left = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
        var from = ToPage(at);
        // Submitting the previous card can clear the clickable items before the mouse is released.
        _pressedAnnotation = left && _editTool == EditTool.None && !_placingNote && AnnotationAt(from.Page, from.Point) is { } hit
            ? (hit, _itemsVersion) : null;
        Pressed?.Invoke();
        Focus();
        if (!left) return;
        _pressedAt = at;
        _dragging = false;
        _dragFrom = from;
        _dragTo = null;
        _selection = null;
        _grip = grip;
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        if (_editTool != EditTool.None)
        {
            EditMoved(at);
            return;
        }
        if (_dragFrom is null)
        {
            if (_placingNote) return;
            var (page, point) = ToPage(at);
            Cursor = FieldAt(page, point) is { } field ? (field.Kind == FieldKind.Text ? Typing : Hand)
                : LinkAt(page, point) is not null || AnnotationAt(page, point) is not null ? Hand : null;
            return;
        }
        if (!_dragging && Point.Distance(at, _pressedAt) < ClickSlack) return;
        _dragging = true;
        if (_placingNote) return;
        var to = ToPage(at);
        if (to.Page != _dragFrom.Value.Page)
        {
            // A selection stays on the page where it began: go to that page's end or beginning.
            var size = _document.PageSizes[_dragFrom.Value.Page];
            to = (_dragFrom.Value.Page, to.Page > _dragFrom.Value.Page ? new Point(size.Width, size.Height) : default);
        }
        _dragTo = to;
        _ = UpdateSelection();
    }

    protected override async void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragFrom is not { } from || e.InitialPressMouseButton != MouseButton.Left) return;
        var (to, hit) = (_dragTo, _pressedAnnotation);
        _pressedAnnotation = null;
        _dragFrom = _dragTo = null;
        // Letting the mouse go also tells OnPointerCaptureLost, which takes an unfinished drag back.
        var (grip, band) = (_grip, _band);
        _grip = null;
        _band = null;
        e.Pointer.Capture(null);
        if (_editTool != EditTool.None)
        {
            EditReleased(from, grip, band);
            return;
        }
        if (_placingNote)
        {
            NotePlaced?.Invoke(from.Page, from.Point);
            return;
        }
        if (to is null)
        {
            if (hit is { } pressed && pressed.Version != _itemsVersion) AnnotationClicked?.Invoke(pressed.Item, true);
            else if (AnnotationAt(from.Page, from.Point) is { } annotation) AnnotationClicked?.Invoke(annotation, false);
            else if (FieldAt(from.Page, from.Point) is { } field) FieldClicked?.Invoke(field);
            else if (LinkAt(from.Page, from.Point) is { } link) LinkClicked?.Invoke(link);
            return;
        }
        var range = await Select(from.Page, from.Point, to.Value.Point);
        _selection = range;
        InvalidateVisual();
        if (range is not null) TextSelected?.Invoke(range);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _pressedAnnotation = null;
        _dragFrom = _dragTo = null;
        _band = null;
        if (_grip is not { } grip) return;
        // Something else took the mouse in the middle of a drag: everything stays where it was.
        _frame = (grip.Page, grip.From);
        _grip = null;
        InvalidateVisual();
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
