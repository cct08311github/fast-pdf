using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>What a click or a drag on the page does while the user edits.</summary>
internal enum EditTool { None, Content, Text, Cover, Redact, Stamp }

/// <summary>Text that is still being typed, as it will look on the page. Hides is what it replaces.</summary>
internal sealed record Draft(PlacedText Item, IReadOnlyList<PlacedRun> Runs, PageRect? Hides);

/// <summary>Editing: what can be changed on a page, frames that can be dragged, and form fields.</summary>
internal sealed partial class PdfView
{
    private const double HandleSize = 9, HandleReach = 9, MinSide = 6;

    private static readonly IPen FaintPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0x70, 0x2B, 0x6C, 0xB0)), 1);
    private static readonly IBrush FaintFill = new ImmutableSolidColorBrush(Color.FromArgb(0x22, 0x2B, 0x6C, 0xB0));
    private static readonly IBrush MarkFill = new ImmutableSolidColorBrush(Color.FromArgb(0x78, 0x30, 0x10, 0x10));
    private static readonly IPen MarkPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28)), 1.5);
    private static readonly Cursor Typing = new(StandardCursorType.Ibeam), Moving = new(StandardCursorType.SizeAll),
        Falling = new(StandardCursorType.TopLeftCorner), Rising = new(StandardCursorType.TopRightCorner);

    /// <summary>Something that can be dragged, with the corner that was taken: (0,0) is none, (-1,-1) the top left one.</summary>
    private sealed record Grip(int Page, PageRect From, int X, int Y, bool KeepShape);

    private readonly Dictionary<int, PageContent> _contents = [];
    private readonly Dictionary<int, IReadOnlyList<FormField>> _fields = [];
    private readonly HashSet<int> _loadingContents = [];
    private EditTool _editTool;
    private (int Page, PageRect Area)? _hover, _frame, _band, _spot;
    private bool _frameKeepsShape;
    private Grip? _grip;
    private Draft? _draft;

    /// <summary>The user clicked a place on a page with an edit tool.</summary>
    public event Action<int, Point>? EditClicked;

    /// <summary>The user drew a rectangle with an edit tool.</summary>
    public event Action<int, PageRect>? AreaDrawn;

    /// <summary>The user dragged a picture or added text to another place or size.</summary>
    public event Action<int, PageRect, PageRect>? ItemDragged;

    public event Action<FormField>? FieldClicked;

    /// <summary>What will be taken out. Drawn while the user marks.</summary>
    public IReadOnlyList<RedactionArea> Marks { get; set; } = [];

    public EditTool EditTool
    {
        get => _editTool;
        set
        {
            _editTool = value;
            _hover = _band = _frame = null;
            _grip = null;
            Cursor = null;
            if (value == EditTool.None) _contents.Clear();
            else LoadVisibleContents();
            InvalidateVisual();
        }
    }

    /// <summary>How large the stamp is that a click puts on the page, in points.</summary>
    public Size StampSize { get; set; }

    /// <summary>Text that is being typed. Null takes it away.</summary>
    public Draft? Draft
    {
        get => _draft;
        set { _draft = value; InvalidateVisual(); }
    }

    /// <summary>Shows a frame that can be dragged around something. Null removes it.</summary>
    public void ShowFrame(int page, PageRect? area, bool keepsShape = false)
    {
        _frame = area is { } a ? (page, a) : null;
        _frameKeepsShape = keepsShape;
        if (area is null) _spot = null;
        InvalidateVisual();
    }

    /// <summary>Marks a line while its card is open.</summary>
    public void ShowSpot(int page, PageRect area)
    {
        _spot = (page, area);
        InvalidateVisual();
    }

    public double PointsToScreen => PointToDip * _zoom;
    public bool IsTurned => _turns != 0;

    /// <summary>Draws all pages again after the whole file changed.</summary>
    public void AllPagesChanged()
    {
        foreach (var pending in _pending.Values) pending.Stop.Cancel();
        _pending.Clear();
        foreach (var (page, d) in _drawn.ToArray()) _drawn[page] = d with { Stale = true };
        _hover = null;
        _items.Clear();
        _fields.Clear();
        _contents.Clear();
        _failed.Clear();
        _itemsVersion++;
        Refresh();
    }

    private void LoadVisibleContents()
    {
        if (_editTool == EditTool.None || !_attached) return;
        var (first, last) = VisiblePages();
        for (var page = first; page <= last; page++) _ = LoadContents(page);
    }

    private async Task LoadContents(int page)
    {
        if (_contents.ContainsKey(page) || !_loadingContents.Add(page)) return;
        try
        {
            int version;
            PageContent content;
            do
            {
                version = _itemsVersion;
                content = await _document.GetContentAsync(page);
            } while (version != _itemsVersion);
            if (_editTool == EditTool.None) return;
            _contents[page] = content;
            InvalidateVisual();
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException)
        {
            _contents[page] = new PageContent([], [], []);
        }
        finally
        {
            _loadingContents.Remove(page);
        }
    }

    private FormField? FieldAt(int page, Point p) => _fields.GetValueOrDefault(page)?.LastOrDefault(f => !f.ReadOnly && Contains(f.Bounds, p, 0));

    // What is under the pointer

    /// <summary>A picture of the whole page, as scanners make it. It cannot be dragged, because that is hardly ever meant.</summary>
    public static bool FillsPage(PageImage image, PageSize page) => image.Bounds.Width * image.Bounds.Height > 0.8 * page.Width * page.Height;

    public static PlacedText? PlacedAt(PageContent content, Point p) => content.Placed.LastOrDefault(t => Contains(t.Bounds, p));

    public static TextLine? LineAt(PageContent content, Point p) =>
        content.Lines.Where(l => Contains(l.Bounds, p)).MinBy(l => l.Bounds.Width * l.Bounds.Height);

    public static PageImage? ImageAt(PageContent content, Point p) =>
        content.Images.Where(i => Contains(i.Bounds, p)).MinBy(i => i.Bounds.Width * i.Bounds.Height);

    private PageRect? AreaAt(int page, Point p) => _contents.GetValueOrDefault(page) is not { } content ? null
        : PlacedAt(content, p)?.Bounds ?? LineAt(content, p)?.Bounds ?? ImageAt(content, p)?.Bounds;

    /// <summary>What a drag that starts here would move or stretch.</summary>
    private Grip? GripAt(Point at)
    {
        if (_editTool != EditTool.Content) return null;
        if (_frame is { } frame)
        {
            var rect = ToScreen(frame.Page, frame.Area);
            if (_turns == 0)
                foreach (var (x, y, corner) in Corners(rect))
                    if (Math.Abs(corner.X - at.X) <= HandleReach && Math.Abs(corner.Y - at.Y) <= HandleReach) return new Grip(frame.Page, frame.Area, x, y, _frameKeepsShape);
            if (rect.Contains(at)) return new Grip(frame.Page, frame.Area, 0, 0, _frameKeepsShape);
        }
        var (page, p) = ToPage(at);
        if (_contents.GetValueOrDefault(page) is not { } content) return null;
        if (PlacedAt(content, p) is { } placed) return new Grip(page, placed.Bounds, 0, 0, false);
        if (LineAt(content, p) is not null) return null;
        return ImageAt(content, p) is { } image && !FillsPage(image, _document.PageSizes[page]) ? new Grip(page, image.Bounds, 0, 0, true) : null;
    }

    private static (int X, int Y, Point At)[] Corners(Rect r) => [(-1, -1, r.TopLeft), (1, -1, r.TopRight), (-1, 1, r.BottomLeft), (1, 1, r.BottomRight)];

    private void EditMoved(Point at)
    {
        if (_dragFrom is { } from)
        {
            if (!_dragging && Point.Distance(at, _pressedAt) < ClickSlack) return;
            _dragging = true;
            var to = ToPage(at, from.Page);
            var size = _document.PageSizes[from.Page];
            if (_grip is { } grip) _frame = (grip.Page, Dragged(grip, to.X - from.Point.X, to.Y - from.Point.Y, size));
            else if (_editTool is EditTool.Text or EditTool.Cover or EditTool.Redact)
            {
                var (x, y) = (Math.Clamp(to.X, 0, size.Width), Math.Clamp(to.Y, 0, size.Height));
                _band = (from.Page, new PageRect(Math.Min(x, from.Point.X), Math.Min(y, from.Point.Y), Math.Abs(x - from.Point.X), Math.Abs(y - from.Point.Y)));
            }
            InvalidateVisual();
            return;
        }
        var (page, point) = ToPage(at);
        var under = _editTool == EditTool.Redact ? _contents.GetValueOrDefault(page) is { } content ? LineAt(content, point)?.Bounds : null : AreaAt(page, point);
        if (_editTool == EditTool.Stamp) under = new PageRect(point.X - StampSize.Width / 2, point.Y - StampSize.Height / 2, StampSize.Width, StampSize.Height);
        (int, PageRect)? hover = _editTool != EditTool.Text && under is { } area ? (page, area) : null;
        if (hover != _hover)
        {
            _hover = hover;
            InvalidateVisual();
        }
        Cursor = _editTool switch
        {
            EditTool.Text => Typing,
            EditTool.Cover or EditTool.Redact or EditTool.Stamp => Cross,
            _ => GripAt(at) switch
            {
                { X: 0 } => Moving,
                { } g => g.X == g.Y ? Falling : Rising,
                null => hover is null ? null : Typing,
            },
        };
    }

    private static PageRect Dragged(Grip grip, double dx, double dy, PageSize page)
    {
        var r = grip.From;
        if (grip.X == 0)
        {
            // At least a corner stays on the page, so that it can be found again.
            const double keep = 12;
            return r with { X = Within(r.X + dx, keep - r.Width, page.Width - keep), Y = Within(r.Y + dy, keep - r.Height, page.Height - keep) };
        }
        var width = Math.Max(MinSide, r.Width + dx * grip.X);
        var height = Math.Max(MinSide, r.Height + dy * grip.Y);
        if (grip.KeepShape && r is { Width: > 0, Height: > 0 })
        {
            var scale = Math.Max(Math.Max(width / r.Width, height / r.Height), MinSide / Math.Min(r.Width, r.Height));
            (width, height) = (r.Width * scale, r.Height * scale);
        }
        return new PageRect(grip.X < 0 ? r.X + r.Width - width : r.X, grip.Y < 0 ? r.Y + r.Height - height : r.Y, width, height);

        // A page can be smaller than what has to stay on it.
        static double Within(double value, double least, double most) => Math.Clamp(value, Math.Min(least, most), Math.Max(least, most));
    }

    private void EditReleased((int Page, Point Point) from, Grip? grip, (int Page, PageRect Area)? band)
    {
        InvalidateVisual();
        if (!_dragging || _editTool == EditTool.Stamp) EditClicked?.Invoke(from.Page, from.Point);
        else if (grip is not null && _frame is { } to) ItemDragged?.Invoke(grip.Page, grip.From, to.Area);
        else if (band is { Area: { Width: > 2, Height: > 2 } area }) AreaDrawn?.Invoke(from.Page, area);
    }

    // Drawing

    private void DrawEditing(DrawingContext context, int first, int last)
    {
        if (_editTool != EditTool.None)
        {
            for (var page = first; page <= last; page++)
            {
                if (_editTool is EditTool.Text or EditTool.Redact or EditTool.Stamp || !_contents.TryGetValue(page, out var content)) continue;
                foreach (var area in content.Lines.Select(l => l.Bounds).Concat(content.Images.Select(i => i.Bounds)).Concat(content.Placed.Select(p => p.Bounds)))
                    context.DrawRectangle(null, FaintPen, ToScreen(page, area).Inflate(1.5), 2, 2);
            }
            if (_editTool == EditTool.Redact)
                foreach (var mark in Marks)
                    if (mark.Page >= first && mark.Page <= last) context.DrawRectangle(MarkFill, MarkPen, ToScreen(mark.Page, mark.Bounds));
            if (_hover is { } hover && hover.Page >= first && hover.Page <= last && _grip is null && _band is null)
                context.DrawRectangle(FaintFill, ChosenPen, ToScreen(hover.Page, hover.Area).Inflate(1.5), 2, 2);
            if (_band is { } band) context.DrawRectangle(FaintFill, ChosenPen, ToScreen(band.Page, band.Area));
        }
        if (_spot is { } spot && spot.Page >= first && spot.Page <= last) context.DrawRectangle(null, ChosenPen, ToScreen(spot.Page, spot.Area).Inflate(2), 2, 2);
        if (_draft is { } draft && draft.Item.Page >= first && draft.Item.Page <= last) DrawDraft(context, draft);
        if (_frame is { } frame && frame.Page >= first && frame.Page <= last)
        {
            var rect = ToScreen(frame.Page, frame.Area);
            context.DrawRectangle(_grip is null ? null : FaintFill, ChosenPen, rect);
            if (_turns == 0)
                foreach (var (_, _, at) in Corners(rect))
                    context.DrawRectangle(Brushes.White, ChosenPen, new Rect(at.X - HandleSize / 2, at.Y - HandleSize / 2, HandleSize, HandleSize));
        }
    }

    private void DrawDraft(DrawingContext context, Draft draft)
    {
        var item = draft.Item;
        if (draft.Hides is { } old) context.FillRectangle(Look.Brush(item.Cover ?? new PdfColor(255, 255, 255)), ToScreen(item.Page, old).Inflate(1));
        var box = ToScreen(item.Page, item.Bounds);
        if (item.Cover is { } cover) context.FillRectangle(Look.Brush(cover), box);
        // On a turned page only the frame shows; the text appears once it is done.
        if (_turns == 0)
        {
            var k = PointToDip * _zoom;
            var brush = Look.Brush(item.Color);
            foreach (var run in draft.Runs)
            {
                var typeface = new Typeface(new FontFamily(Fonts.FamilyOf(run.Font)), FontStyle.Normal, item.Bold ? FontWeight.Bold : FontWeight.Normal);
                var text = new FormattedText(run.Font.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, item.Size * k, brush);
                context.DrawText(text, new Point(box.X + run.X * k, box.Y + run.Y * k - text.Baseline));
            }
        }
        context.DrawRectangle(null, ChosenPen, box.Inflate(2), 2, 2);
    }
}
