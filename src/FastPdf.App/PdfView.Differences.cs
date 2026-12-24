using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using FastPdf.Engine;
using FastPdf.Engine.Compare;

namespace FastPdf.App;

internal sealed partial class PdfView
{
    /// <summary>One look for each kind of difference: weak, strong for the chosen one, and its line.</summary>
    private static readonly Dictionary<DifferenceKind, (IBrush Weak, IBrush Strong, IPen Line)> DifferenceLooks = Enum.GetValues<DifferenceKind>().ToDictionary(k => k, k =>
    {
        var c = Look.ColorOf(k);
        return ((IBrush)new ImmutableSolidColorBrush(Color.FromArgb(0x48, c.R, c.G, c.B)), (IBrush)new ImmutableSolidColorBrush(Color.FromArgb(0x70, c.R, c.G, c.B)), (IPen)new ImmutablePen(new ImmutableSolidColorBrush(c), 2));
    });

    private ILookup<int, (Difference Difference, IReadOnlyList<PageRect> Rects)>? _differences;
    private Difference? _currentDifference;
    private DifferenceKind _absent;

    /// <summary>Shows what differs from the other document.</summary>
    /// <param name="isNew">Whether this is the new version.</param>
    public void SetDifferences(IReadOnlyList<Difference>? differences, bool isNew)
    {
        _differences = differences?.SelectMany(d => (isNew ? d.New : d.Old).Select(p => (p.Page, d, p.Rects))).ToLookup(x => x.Page, x => (x.d, x.Rects));
        _currentDifference = null;
        _absent = isNew ? DifferenceKind.Removed : DifferenceKind.Added;
        InvalidateVisual();
    }

    public void ChooseDifference(Difference? difference)
    {
        _currentDifference = difference;
        InvalidateVisual();
    }

    /// <summary>Scrolls so that a place is a third down the window.</summary>
    public void ShowPlace(DifferencePlace place)
    {
        if (place.Page < 0 || place.Page >= _tops.Length) return;
        if (place.Rects.Count == 0)
        {
            GoToPage(place.Page);
            return;
        }
        var spot = ToScreen(place.Page, place.Rects[0]);
        ScrollBy(spot.X < 0 || spot.Right > Bounds.Width ? spot.Center.X - Bounds.Width / 2 : 0, spot.Y - Bounds.Height / 3);
    }

    private void DrawDifferences(DrawingContext context, int first, int last)
    {
        if (_differences is null) return;
        for (var page = first; page <= last; page++)
            foreach (var (difference, rects) in _differences[page])
            {
                var (weak, strong, line) = DifferenceLooks[difference.Kind];
                var current = difference == _currentDifference;
                // A page as a whole. The other document only shows where it would be.
                if (rects.Count == 0 && difference.Kind != _absent) context.DrawRectangle(null, line, PageRectOnScreen(page).Deflate(2));
                foreach (var r in rects)
                {
                    if (r.Width == 0)
                    {
                        // Text of the other document would stand here. Only worth a sign while it is being looked at.
                        if (!current) continue;
                        var up = Math.Max(r.Height, 11);
                        var spot = ToScreen(page, new PageRect(r.X, r.Y + r.Height - up, 0.01, up));
                        context.DrawLine(line, spot.TopLeft, spot.BottomRight);
                        context.DrawLine(line, spot.TopLeft + new Vector(-4, -4), spot.TopLeft);
                        context.DrawLine(line, spot.TopLeft + new Vector(4, -4), spot.TopLeft);
                        continue;
                    }
                    var area = ToScreen(page, r).Inflate(2);
                    context.FillRectangle(current ? strong : weak, area);
                    if (current || difference.IsPicture) context.DrawRectangle(null, line, area.Inflate(difference.IsPicture ? 3 : 1));
                }
            }
    }
}
