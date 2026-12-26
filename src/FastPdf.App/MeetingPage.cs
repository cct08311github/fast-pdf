using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using FastPdf.Engine;

namespace FastPdf.App;

internal enum MeetingTool { Laser, Pen, Lens }

/// <summary>One page on a dark screen, with a laser pointer, a magnifying glass and a pen.</summary>
internal sealed class MeetingPage : Control
{
    private const double LensRadius = 170, LensZoom = 2.5, LensSpare = 1.3;
    private static readonly IBrush Dark = new ImmutableSolidColorBrush(Color.FromRgb(0x16, 0x1A, 0x1F));
    private static readonly IBrush Laser = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0x20, 0x20)), Glow = new ImmutableSolidColorBrush(Color.FromArgb(0x50, 0xFF, 0x30, 0x30));
    private static readonly IPen LensEdge = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0xDC, 0x4A)), 3);
    private static readonly Cursor None = new(StandardCursorType.None), Cross = new(StandardCursorType.Cross);

    private sealed record Drawn(WriteableBitmap Bitmap, RenderArea Area);

    private sealed class Stroke(PdfColor color, double width)
    {
        public PdfColor Color { get; } = color;
        public double Width { get; } = width;
        public List<Point> Points { get; } = [];
        public Geometry? Shape { get; set; }
        public IPen Pen { get; } = new ImmutablePen(new ImmutableSolidColorBrush(Avalonia.Media.Color.FromRgb(color.R, color.G, color.B)), width, null, PenLineCap.Round, PenLineJoin.Round);
    }

    private readonly PdfDocument _document;
    private readonly int _turns;
    private readonly Dictionary<int, Drawn> _drawn = [];
    private readonly Dictionary<int, (RenderArea Area, CancellationTokenSource Cancel)> _pending = [];
    private readonly HashSet<int> _failed = [];
    private readonly SortedDictionary<int, List<Stroke>> _strokes = [];
    private Drawn? _sharp;
    private int _sharpPage;
    private bool _sharpening;
    private CancellationTokenSource? _sharpStop;
    private Stroke? _now;
    private Point? _pointer;
    private double _down;
    private long _wheeled;
    private bool _attached;

    /// <summary>Another page, tool or way to show it.</summary>
    public event Action? Changed;

    public MeetingPage(PdfDocument document, int page, int turns)
    {
        _document = document;
        _turns = turns & 3;
        Page = page;
        ClipToBounds = true;
        Cursor = None;
    }

    public int Page { get; private set; }
    public MeetingTool Tool { get; private set; }
    public bool FitsWidth { get; private set; }
    public bool IsDark { get; private set; }
    public PdfColor PenColor { get; set; } = new(224, 40, 40);
    public bool IsDrawn => _drawn.ContainsKey(Page);
    public bool HasSharpLens => _sharp is not null && _sharpPage == Page;
    public bool HasStrokesHere => _strokes.GetValueOrDefault(Page) is { Count: > 0 };

    /// <summary>What was drawn on each page.</summary>
    public IReadOnlyList<(int Page, IReadOnlyList<InkStroke> Strokes)> Strokes =>
        [.. _strokes.Where(p => p.Value.Count > 0).Select(p => (p.Key, (IReadOnlyList<InkStroke>)[.. p.Value.Select(s => new InkStroke(s.Color, s.Width, [.. s.Points.Select(q => (q.X, q.Y))]))]))];

    // Commands

    public void Use(MeetingTool tool)
    {
        EndStroke();
        Tool = tool;
        Cursor = tool == MeetingTool.Pen ? Cross : None;
        if (tool != MeetingTool.Lens) _sharpStop?.Cancel();
        Sharpen();
        Update();
    }

    public void ToggleWidth()
    {
        FitsWidth = !FitsWidth;
        _down = 0;
        Refresh();
    }

    public void ToggleDark()
    {
        IsDark = !IsDark;
        Update();
    }

    public void GoTo(int page, bool atEnd = false)
    {
        page = Math.Clamp(page, 0, _document.PageCount - 1);
        if (page == Page) return;
        EndStroke();
        Page = page;
        _down = atEnd ? double.MaxValue : 0;
        Refresh();
    }

    /// <summary>The next part of a page that is wider than high enough to see at once, or the next page.</summary>
    public void Step(int way)
    {
        IsDark = false;
        var most = MostDown;
        if (way > 0 && _down < most - 1) ScrollBy(Bounds.Height * 0.85);
        else if (way < 0 && _down > 1) ScrollBy(-Bounds.Height * 0.85);
        else if (Page + way is var next && next >= 0 && next < _document.PageCount) GoTo(next, way < 0);
        Update();
    }

    /// <summary>Moves a little when there is room, else goes to the next page.</summary>
    public void Nudge(int way)
    {
        if (way > 0 ? _down < MostDown - 1 : _down > 1) ScrollBy(way * 90);
        else Step(way);
    }

    public void TakeBack()
    {
        EndStroke();
        if (_strokes.GetValueOrDefault(Page) is { Count: > 0 } here) here.RemoveAt(here.Count - 1);
        Update();
    }

    public void Wipe()
    {
        EndStroke();
        _strokes.Remove(Page);
        Update();
    }

    private void ScrollBy(double way)
    {
        EndStroke();
        _down = Math.Clamp(_down + way, 0, MostDown);
        _sharpStop?.Cancel();
        Sharpen();
        InvalidateVisual();
    }

    private void Update()
    {
        InvalidateVisual();
        Changed?.Invoke();
    }

    /// <summary>The screen or the size is different now.</summary>
    public void Refresh()
    {
        _down = Math.Clamp(_down, 0, MostDown);
        _sharp?.Bitmap.Dispose();
        _sharp = null;
        _sharpStop?.Cancel();
        Request();
        Sharpen();
        Update();
    }

    // Places

    private double Scaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    private PageSize Shown(int page)
    {
        var size = _document.PageSizes[page];
        return _turns % 2 == 0 ? size : new PageSize(size.Height, size.Width);
    }

    /// <summary>Units of the screen for a point of the page.</summary>
    private double ScaleOf(int page)
    {
        var size = Shown(page);
        var width = Bounds.Width / size.Width;
        return Math.Max(0.01, FitsWidth ? width : Math.Min(width, Bounds.Height / size.Height));
    }

    private double MostDown => Math.Max(0, Shown(Page).Height * ScaleOf(Page) - Bounds.Height);

    private Rect Place
    {
        get
        {
            var (size, k) = (Shown(Page), ScaleOf(Page));
            var (width, height) = (size.Width * k, size.Height * k);
            return new Rect((Bounds.Width - width) / 2, height > Bounds.Height + 0.5 ? -_down : (Bounds.Height - height) / 2, width, height);
        }
    }

    /// <summary>From the page as it is stored to the screen.</summary>
    private Matrix ToScreen
    {
        get
        {
            var (size, k, at) = (_document.PageSizes[Page], ScaleOf(Page), Place);
            return _turns switch
            {
                1 => new Matrix(0, k, -k, 0, at.X + size.Height * k, at.Y),
                2 => new Matrix(-k, 0, 0, -k, at.X + size.Width * k, at.Y + size.Height * k),
                3 => new Matrix(0, -k, k, 0, at.X, at.Y + size.Width * k),
                _ => new Matrix(k, 0, 0, k, at.X, at.Y),
            };
        }
    }

    // Drawing pages

    private RenderArea AreaOf(int page)
    {
        var size = Shown(page);
        var k = ScaleOf(page) * Scaling;
        var pixels = size.Width * k * size.Height * k;
        if (pixels > PdfView.WholePagePixels) k *= Math.Sqrt(PdfView.WholePagePixels / pixels);
        var (width, height) = (Math.Max(1, (int)Math.Round(size.Width * k)), Math.Max(1, (int)Math.Round(size.Height * k)));
        return new RenderArea(width, height, 0, 0, width, height, _turns);
    }

    /// <summary>Draws this page, and the ones that probably come next.</summary>
    private void Request()
    {
        if (!_attached || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        foreach (var (page, drawn) in _drawn.ToArray())
            if (Math.Abs(page - Page) > 1)
            {
                drawn.Bitmap.Dispose();
                _drawn.Remove(page);
            }
        foreach (var (page, stop) in _pending.ToArray())
            if (Math.Abs(page - Page) > 1 || stop.Area != AreaOf(page))
            {
                stop.Cancel.Cancel();
                _pending.Remove(page);
            }
        foreach (var page in new[] { Page, Page + 1, Page - 1 })
            if (page >= 0 && page < _document.PageCount && !_pending.ContainsKey(page) && !_failed.Contains(page) && (!_drawn.TryGetValue(page, out var have) || have.Area != AreaOf(page)))
                _ = DrawAsync(page);
    }

    private async Task DrawAsync(int page)
    {
        var area = AreaOf(page);
        using var stop = new CancellationTokenSource();
        _pending[page] = (area, stop);
        WriteableBitmap? bitmap;
        Exception? error;
        try
        {
            (bitmap, error) = await PaintAsync(page, area, page == Page ? PdfPriority.Visible : PdfPriority.Neighbor, stop.Token);
            if (_pending.GetValueOrDefault(page).Cancel != stop || !_attached || stop.IsCancellationRequested || error is OperationCanceledException)
            {
                bitmap?.Dispose();
                return;
            }
        }
        finally
        {
            // Neither cancel a disposed source nor remove a newer request for the same page.
            if (_pending.GetValueOrDefault(page).Cancel == stop) _pending.Remove(page);
        }
        if (bitmap is null)
        {
            if (_failed.Add(page) && error is not null) ProblemLog.Report(ProblemStage.Render, error);
        }
        else
        {
            if (_drawn.TryGetValue(page, out var old)) old.Bitmap.Dispose();
            _drawn[page] = new Drawn(bitmap, area);
        }
        if (page == Page) InvalidateVisual();
        Request();
    }

    private async Task<(WriteableBitmap? Bitmap, Exception? Error)> PaintAsync(int page, RenderArea area, PdfPriority priority, CancellationToken ct)
    {
        WriteableBitmap? bitmap = null;
        try
        {
            bitmap = new WriteableBitmap(new PixelSize(area.Width, area.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (var buffer = bitmap.Lock()) await _document.RenderAsync(page, area, buffer.Address, buffer.RowBytes, priority, ct: ct);
            return (bitmap, null);
        }
        catch (Exception e)
        {
            bitmap?.Dispose();
            if (e is OperationCanceledException or InvalidOperationException or IOException or ArgumentException) return (null, e);
            throw;
        }
    }

    /// <summary>Draws what is under the magnifying glass in full detail. Until it is there, the glass enlarges the picture of the page.</summary>
    private async void Sharpen()
    {
        if (_sharpening || !_attached || Tool != MeetingTool.Lens) return;
        _sharpening = true;
        try
        {
            while (_attached && Tool == MeetingTool.Lens && _pointer is { } at)
            {
                if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
                var (page, place, scale, size) = (Page, Place, Scaling * LensZoom, Shown(Page));
                var k = ScaleOf(page) * scale;
                var (width, height) = ((int)Math.Round(size.Width * k), (int)Math.Round(size.Height * k));
                if (width <= 0 || height <= 0) return;
                var half = LensRadius * LensSpare * Scaling;
                var (x, y) = ((at.X - place.X) * scale, (at.Y - place.Y) * scale);
                var (left, top) = ((int)Math.Clamp(x - half, 0, Math.Max(0, width - 1)), (int)Math.Clamp(y - half, 0, Math.Max(0, height - 1)));
                var (right, bottom) = ((int)Math.Clamp(x + half, left + 1, Math.Max(left + 1, width)), (int)Math.Clamp(y + half, top + 1, Math.Max(top + 1, height)));
                var area = new RenderArea(width, height, left, top, right - left, bottom - top, _turns);
                using var stop = _sharpStop = new CancellationTokenSource();
                // A cancelled or stale magnifier frame just falls back to the already painted page.
                var (bitmap, _) = await PaintAsync(page, area, PdfPriority.Visible, stop.Token);
                _sharpStop = null;
                // The page, its place, the size or the tool is not the same any more.
                if (stop.IsCancellationRequested || !_attached || page != Page || Tool != MeetingTool.Lens)
                {
                    bitmap?.Dispose();
                    continue;
                }
                if (bitmap is null) return;
                _sharp?.Bitmap.Dispose();
                (_sharp, _sharpPage) = (new Drawn(bitmap, area), page);
                InvalidateVisual();
                if (_pointer == at) return;
            }
        }
        finally { _sharpStop = null; _sharpening = false; }
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Dark, new Rect(Bounds.Size));
        if (IsDark) return;
        DrawPage(context, Place, ToScreen);
        if (_pointer is not { } at) return;
        if (Tool == MeetingTool.Laser)
        {
            context.DrawEllipse(Glow, null, at, 15, 15);
            context.DrawEllipse(Laser, null, at, 6, 6);
        }
        else if (Tool == MeetingTool.Lens)
        {
            var glass = new EllipseGeometry(new Rect(at.X - LensRadius, at.Y - LensRadius, 2 * LensRadius, 2 * LensRadius));
            var larger = Matrix.CreateTranslation(-at.X, -at.Y) * Matrix.CreateScale(LensZoom, LensZoom) * Matrix.CreateTranslation(at.X, at.Y);
            using (context.PushGeometryClip(glass))
            {
                context.FillRectangle(Dark, glass.Rect);
                DrawPage(context, Place.TransformToAABB(larger), ToScreen * larger, true);
            }
            context.DrawGeometry(null, LensEdge, glass);
        }
    }

    private void DrawPage(DrawingContext context, Rect place, Matrix toScreen, bool large = false)
    {
        context.FillRectangle(Brushes.White, place);
        if (_drawn.TryGetValue(Page, out var drawn)) context.DrawImage(drawn.Bitmap, place);
        else if (_failed.Contains(Page))
            context.DrawText(new FormattedText("這一頁無法顯示", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Look.Font), 20, Look.QuietInk), place.TopLeft + new Point(24, 24));
        if (large && _sharp is { Area: var a } sharp && _sharpPage == Page)
        {
            var (kx, ky) = (place.Width / a.PageWidth, place.Height / a.PageHeight);
            context.DrawImage(sharp.Bitmap, new Rect(place.X + a.X * kx, place.Y + a.Y * ky, a.Width * kx, a.Height * ky));
        }
        if (_strokes.GetValueOrDefault(Page) is not { } strokes) return;
        using (context.PushClip(place))
        using (context.PushTransform(toScreen))
            foreach (var stroke in strokes)
            {
                if (stroke.Points.Count == 1) context.DrawEllipse(stroke.Pen.Brush, null, stroke.Points[0], stroke.Width / 2, stroke.Width / 2);
                else context.DrawGeometry(null, stroke.Pen, stroke.Shape ??= new PolylineGeometry(stroke.Points, false));
            }
    }

    /// <summary>For the self-test, which has no mouse.</summary>
    internal void PointAt(Point at)
    {
        _pointer = at;
        Sharpen();
        InvalidateVisual();
    }

    internal void Draw(IReadOnlyList<Point> points)
    {
        StartStroke(points[0]);
        foreach (var point in points) Extend(point);
        EndStroke();
        Update();
    }

    // Mouse and pen

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointer = e.GetPosition(this);
        if (_now is not null) foreach (var point in e.GetIntermediatePoints(this)) Extend(point.Position);
        if (Tool == MeetingTool.Lens) Sharpen();
        if (Tool != MeetingTool.Pen || _now is not null) InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _pointer = e.GetPosition(this);
        if (IsDark || Tool == MeetingTool.Laser) Step(IsDark ? 0 : 1);
        else if (Tool == MeetingTool.Pen && Place.Contains(_pointer.Value))
        {
            e.Pointer.Capture(this);
            StartStroke(_pointer.Value);
            Update();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EndStroke();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndStroke();
    }

    private void StartStroke(Point at)
    {
        // As thick on the screen on every page, however large the page is.
        _now = new Stroke(PenColor, Math.Round(3.5 / ScaleOf(Page), 2));
        if (!_strokes.TryGetValue(Page, out var here)) _strokes[Page] = here = [];
        here.Add(_now);
        Extend(at);
    }

    private void Extend(Point at)
    {
        var place = Place;
        var point = new Point(Math.Clamp(at.X, place.X, place.Right), Math.Clamp(at.Y, place.Y, place.Bottom)).Transform(ToScreen.Invert());
        if (_now!.Points.Count > 0 && Point.Distance(_now.Points[^1], point) * ScaleOf(Page) < 1) return;
        _now.Points.Add(point);
        _now.Shape = null;
    }

    private void EndStroke() => _now = null;

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        if (e.Delta.Y == 0) return;
        if (MostDown > 1 && (e.Delta.Y < 0 ? _down < MostDown - 1 : _down > 1))
        {
            ScrollBy(-e.Delta.Y * 90);
            _wheeled = Environment.TickCount64;
            return;
        }
        // A touch pad sends many small steps for one movement.
        if (Environment.TickCount64 - _wheeled < 250) return;
        _wheeled = Environment.TickCount64;
        Step(e.Delta.Y < 0 ? 1 : -1);
    }

    // Life

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Refresh();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Request();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        foreach (var (_, stop) in _pending.Values) stop.Cancel();
        _sharpStop?.Cancel();
        _pending.Clear();
        foreach (var drawn in _drawn.Values) drawn.Bitmap.Dispose();
        _drawn.Clear();
        _sharp?.Bitmap.Dispose();
        _sharp = null;
    }
}
