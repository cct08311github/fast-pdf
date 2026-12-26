using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>
/// Small pictures of pages, in one column or in rows. Only the visible ones are drawn. With <see cref="CanEdit"/>
/// on, pages can be chosen, dragged to another place and taken out; the document itself does not change.
/// </summary>
internal sealed class PageGrid : Control
{
    private const double Space = 10, LabelHeight = 20, DragSlack = 6;
    private const int MaxPictures = 120;
    private static readonly IBrush Chosen = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xDC, 0x4A));
    private static readonly IPen ChosenPen = new Pen(Look.Marker, 3);
    private static readonly IPen DropPen = new Pen(new SolidColorBrush(Color.FromRgb(0x2B, 0x6C, 0xB0)), 3);

    private readonly PdfDocument _document;
    private readonly double _cellWidth, _pictureHeight;
    private readonly Dictionary<int, WriteableBitmap> _pictures = [];
    private readonly Dictionary<int, CancellationTokenSource> _pending = [];
    private readonly HashSet<int> _failed = [];
    private readonly HashSet<int> _chosen = [];
    private List<int> _order;
    private int _anchor;
    private int? _dropAt;
    private Point? _pressed;
    private bool _dragging;
    private Rect _visible;
    private int _columns = 1;

    public bool CanEdit { get; init; }

    /// <summary>The user picked a page. The value is the page's number in the document, from 0.</summary>
    public event Action<int>? PagePicked;

    /// <summary>The order or the choice of pages changed.</summary>
    public event Action? Changed;

    public PageGrid(PdfDocument document, double cellWidth)
    {
        _document = document;
        _cellWidth = cellWidth;
        _pictureHeight = cellWidth * 1.3;
        _order = [.. Enumerable.Range(0, document.PageCount)];
        Focusable = true;
        EffectiveViewportChanged += (_, e) => { _visible = e.EffectiveViewport; Update(); };
    }

    /// <summary>Pages of the document in their new order, from 0.</summary>
    public IReadOnlyList<int> Order => _order;

    /// <summary>The chosen places in <see cref="Order"/>, from the first to the last.</summary>
    public IReadOnlyList<int> ChosenPlaces => [.. _chosen.Order()];

    private double CellHeight => _pictureHeight + LabelHeight + Space;

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : _cellWidth + 2 * Space;
        _columns = Math.Max(1, (int)((width - Space) / (_cellWidth + Space)));
        return new Size(Math.Min(width, _columns * (_cellWidth + Space) + Space), Rows * CellHeight + Space);
    }

    private int Rows => (_order.Count + _columns - 1) / _columns;

    private Rect Cell(int place) => new(
        Space + place % _columns * (_cellWidth + Space) + Math.Max(0, (Bounds.Width - Space - _columns * (_cellWidth + Space)) / 2),
        Space + place / _columns * CellHeight, _cellWidth, _pictureHeight + LabelHeight);

    private Rect Picture(int place, int page)
    {
        var cell = Cell(place);
        var size = _document.PageSizes[page];
        var scale = Math.Min((_cellWidth - 8) / size.Width, (_pictureHeight - 8) / size.Height);
        var (w, h) = (Math.Max(4, size.Width * scale), Math.Max(4, size.Height * scale));
        return new Rect(cell.X + (_cellWidth - w) / 2, cell.Y + (_pictureHeight - h) / 2, w, h);
    }

    private (int First, int Last) VisiblePlaces()
    {
        var first = Math.Max(0, (int)(_visible.Y / CellHeight)) * _columns;
        var last = Math.Min(_order.Count - 1, ((int)(_visible.Bottom / CellHeight) + 1) * _columns - 1);
        return (first, last);
    }

    private void Update()
    {
        InvalidateVisual();
        if (_visible.Height <= 0) return;
        var (first, last) = VisiblePlaces();
        var wanted = new HashSet<int>();
        for (var place = first; place <= last; place++) wanted.Add(_order[place]);
        foreach (var (page, stop) in _pending.Where(p => !wanted.Contains(p.Key)).ToArray())
        {
            stop.Cancel();
            _pending.Remove(page);
        }
        foreach (var page in wanted)
            if (!_pictures.ContainsKey(page) && !_pending.ContainsKey(page) && !_failed.Contains(page)) _ = Draw(page);
        if (_pictures.Count <= MaxPictures) return;
        foreach (var page in _pictures.Keys.Where(p => !wanted.Contains(p)).ToArray())
        {
            _pictures[page].Dispose();
            _pictures.Remove(page);
        }
    }

    private async Task Draw(int page)
    {
        var stop = _pending[page] = new CancellationTokenSource();
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var place = Picture(0, page);
        var (width, height) = (Math.Max(1, (int)(place.Width * scaling)), Math.Max(1, (int)(place.Height * scaling)));
        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        var keep = false;
        try
        {
            using (var buffer = bitmap.Lock())
                await _document.RenderAsync(page, new RenderArea(width, height, 0, 0, width, height), buffer.Address, buffer.RowBytes, PdfPriority.Search, ct: stop.Token);
            keep = _pending.GetValueOrDefault(page) == stop;
        }
        catch (OperationCanceledException)
        {
            // The page left the window.
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            if (_failed.Add(page) && !stop.IsCancellationRequested) ProblemLog.Report(ProblemStage.Thumbnail, e);
        }
        if (_pending.GetValueOrDefault(page) == stop) _pending.Remove(page);
        if (!keep)
        {
            bitmap.Dispose();
            return;
        }
        if (_pictures.Remove(page, out var old)) old.Dispose();
        _pictures[page] = bitmap;
        InvalidateVisual();
    }

    /// <summary>Draws a page again after its content changed.</summary>
    public void PageChanged(int page)
    {
        if (_pending.Remove(page, out var stop)) stop.Cancel();
        if (_pictures.Remove(page, out var old)) old.Dispose();
        Update();
    }

    public void AllPagesChanged()
    {
        foreach (var stop in _pending.Values) stop.Cancel();
        _pending.Clear();
        foreach (var picture in _pictures.Values) picture.Dispose();
        _pictures.Clear();
        Update();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (var stop in _pending.Values) stop.Cancel();
        _pending.Clear();
        foreach (var picture in _pictures.Values) picture.Dispose();
        _pictures.Clear();
        _visible = default;
    }

    public override void Render(DrawingContext context)
    {
        // The pointer only reaches parts that are painted.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var (first, last) = VisiblePlaces();
        for (var place = first; place <= last; place++)
        {
            var page = _order[place];
            var picture = Picture(place, page);
            if (_chosen.Contains(place))
            {
                context.FillRectangle(Chosen, Cell(place), 4);
                context.DrawRectangle(null, ChosenPen, picture.Inflate(2.5));
            }
            context.FillRectangle(Look.PageEdge, picture.Inflate(1));
            context.FillRectangle(Brushes.White, picture);
            if (_pictures.TryGetValue(page, out var bitmap)) context.DrawImage(bitmap, picture);
            var label = new FormattedText($"{page + 1}", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Look.Font), 12, Look.Ink);
            context.DrawText(label, new Point(picture.Center.X - label.Width / 2, Cell(place).Y + _pictureHeight));
        }
        if (_dropAt is { } at && _order.Count > 0)
        {
            var cell = Cell(Math.Min(at, _order.Count - 1));
            var x = at < _order.Count ? cell.X - Space / 2 : cell.Right + Space / 2;
            context.DrawLine(DropPen, new Point(x, cell.Y), new Point(x, cell.Bottom));
        }
    }

    /// <summary>Marks one page as the current one and scrolls to it.</summary>
    public void ShowCurrent(int page)
    {
        if (_chosen.Count == 1 && _chosen.Contains(page)) return;
        _chosen.Clear();
        _chosen.Add(page);
        InvalidateVisual();
        if (Bounds.Width > 0) this.BringIntoView(Cell(page));
    }

    private int PlaceAt(Point p)
    {
        for (var (place, last) = VisiblePlaces(); place <= last; place++)
            if (Cell(place).Contains(p)) return place;
        return -1;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var place = PlaceAt(e.GetPosition(this));
        if (place < 0)
        {
            if (CanEdit) Choose([]);
            return;
        }
        e.Handled = true;
        if (!CanEdit)
        {
            PagePicked?.Invoke(_order[place]);
            return;
        }
        var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            Choose(Enumerable.Range(Math.Min(_anchor, place), Math.Abs(_anchor - place) + 1));
        else
        {
            if (control) Choose(_chosen.Contains(place) ? _chosen.Where(c => c != place) : _chosen.Append(place));
            else if (!_chosen.Contains(place)) Choose([place]);
            _anchor = place;
        }
        _pressed = e.GetPosition(this);
        _dragging = false;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_pressed is not { } from) return;
        var at = e.GetPosition(this);
        if (!_dragging && Point.Distance(from, at) < DragSlack) return;
        _dragging = true;
        var row = Math.Clamp((int)((at.Y - Space) / CellHeight), 0, Rows - 1);
        var column = Math.Clamp((int)Math.Round((at.X - Cell(0).X) / (_cellWidth + Space)), 0, _columns);
        _dropAt = Math.Clamp(row * _columns + column, 0, _order.Count);
        this.BringIntoView(new Rect(at.X, at.Y - 30, 1, 60));
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pressed is null) return;
        var (dragged, target) = (_dragging, _dropAt);
        _pressed = null;
        _dragging = false;
        _dropAt = null;
        e.Pointer.Capture(null);
        if (dragged && target is { } at) MoveChosen(at);
        else if (!dragged && e.KeyModifiers == KeyModifiers.None && PlaceAt(e.GetPosition(this)) is >= 0 and var place) Choose([place]);
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _pressed = null;
        _dropAt = null;
        InvalidateVisual();
    }

    public void Choose(IEnumerable<int> places)
    {
        var next = places.ToArray();
        _chosen.Clear();
        _chosen.UnionWith(next);
        InvalidateVisual();
        Changed?.Invoke();
    }

    /// <summary>Moves the chosen pages, together, to before the page that is now at <paramref name="target"/>.</summary>
    public void MoveChosen(int target)
    {
        if (_chosen.Count == 0) return;
        var moving = ChosenPlaces.Select(p => _order[p]).ToArray();
        var before = target - _chosen.Count(p => p < target);
        var rest = _order.Where((_, place) => !_chosen.Contains(place)).ToList();
        before = Math.Clamp(before, 0, rest.Count);
        rest.InsertRange(before, moving);
        _order = rest;
        Reordered(Enumerable.Range(before, moving.Length));
    }

    public void RemoveChosen()
    {
        _order = [.. _order.Where((_, place) => !_chosen.Contains(place))];
        Reordered([]);
    }

    public void Reset()
    {
        _order = [.. Enumerable.Range(0, _document.PageCount)];
        Reordered([]);
    }

    private void Reordered(IEnumerable<int> chosen)
    {
        InvalidateMeasure();
        Choose(chosen);
        _anchor = _chosen.Count > 0 ? _chosen.Min() : 0;
        Update();
    }
}
