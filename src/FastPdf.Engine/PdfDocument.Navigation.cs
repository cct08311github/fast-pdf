using System.Runtime.InteropServices;
using System.Text;

namespace FastPdf.Engine;

/// <summary>A place in the document. X and Y are in the page's own coordinates; see <see cref="PdfDocument.LocateAsync"/>.</summary>
public sealed record Destination(int Page, double? X, double? Y);

/// <summary>One line of the table of contents. Level 0 is the outermost.</summary>
public sealed record OutlineItem(string Title, int Level, Destination? Target);

/// <summary>A link area on a page. It leads to a place in this document or to a web address.</summary>
public sealed record PageLink(PageRect Area, Destination? Target, string? Address);

public sealed partial class PdfDocument
{
    private const int MaxOutlineItems = 20_000;
    private const int MaxOutlineLevel = 24;
    private const int MaxAddressBytes = 8192;
    private const uint ActionGoTo = 1, ActionUri = 3;

    public Task<IReadOnlyList<OutlineItem>> GetOutlineAsync(CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Search, () =>
        {
            ThrowIfClosed();
            var items = new List<OutlineItem>();
            // A damaged file can link its bookmarks in a circle.
            ReadOutline(0, 0, items, []);
            return (IReadOnlyList<OutlineItem>)items;
        }, ct);

    private void ReadOutline(nint parent, int level, List<OutlineItem> items, HashSet<nint> seen)
    {
        for (var mark = Native.FPDFBookmark_GetFirstChild(_doc, parent);
             mark != 0 && items.Count < MaxOutlineItems && seen.Add(mark);
             mark = Native.FPDFBookmark_GetNextSibling(_doc, mark))
        {
            var target = ReadDestination(Native.FPDFBookmark_GetDest(_doc, mark));
            if (target is null)
            {
                var action = Native.FPDFBookmark_GetAction(mark);
                if (action != 0 && Native.FPDFAction_GetType(action).Value == ActionGoTo)
                    target = ReadDestination(Native.FPDFAction_GetDest(_doc, action));
            }
            items.Add(new OutlineItem(ReadTitle(mark), level, target));
            if (level < MaxOutlineLevel) ReadOutline(mark, level + 1, items, seen);
        }
    }

    private static unsafe string ReadTitle(nint mark) =>
        ReadUtf16((buffer, bytes) => Native.FPDFBookmark_GetTitle(mark, buffer, bytes), maxChars: 1000);

    private unsafe delegate CULong Utf16Reader(char* buffer, CULong bytes);

    /// <summary>Reads text that PDFium returns with its length in bytes, including two closing zero bytes.</summary>
    private static unsafe string ReadUtf16(Utf16Reader read, int maxChars)
    {
        var bytes = read(null, new CULong(0)).Value;
        if (bytes <= 2 || bytes > 64 << 20) return "";
        var buffer = new char[(int)(bytes / 2) + 1];
        fixed (char* p = buffer) read(p, new CULong((nuint)buffer.Length * 2));
        var length = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, Math.Min(length < 0 ? buffer.Length : length, maxChars));
    }

    private Destination? ReadDestination(nint dest)
    {
        if (dest == 0) return null;
        var page = Native.FPDFDest_GetDestPageIndex(_doc, dest);
        if (page < 0 || page >= PageCount) return null;
        if (Native.FPDFDest_GetLocationInPage(dest, out var hasX, out var hasY, out _, out var x, out var y, out _) == 0)
            return new Destination(page, null, null);
        return new Destination(page, hasX != 0 && float.IsFinite(x) ? x : null, hasY != 0 && float.IsFinite(y) ? y : null);
    }

    /// <summary>How far down the page a destination is, in displayed points.</summary>
    public Task<double> LocateAsync(Destination target)
    {
        if (target.Y is not { } y) return Task.FromResult(0.0);
        return PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithPage(target.Page, page =>
        {
            var limit = MaxPagePoints;
            var spot = new FsRectF { Left = Math.Clamp((float)(target.X ?? 0), -limit, limit), Top = Math.Clamp((float)y, -limit, limit) };
            spot.Right = spot.Left;
            spot.Bottom = spot.Top;
            return Math.Clamp(ToDisplay(page, target.Page, spot).Y, 0, PageSizes[target.Page].Height);
        }));
    }

    private unsafe PageLink? ReadLink(nint annot, PageRect area)
    {
        var link = Native.FPDFAnnot_GetLink(annot);
        if (link == 0) return null;
        if (ReadDestination(Native.FPDFLink_GetDest(_doc, link)) is { } direct) return new PageLink(area, direct, null);
        var action = Native.FPDFLink_GetAction(link);
        if (action == 0) return null;
        // Everything else, such as starting a program or opening a file, is ignored on purpose.
        switch (Native.FPDFAction_GetType(action).Value)
        {
            case ActionGoTo:
                return ReadDestination(Native.FPDFAction_GetDest(_doc, action)) is { } target ? new PageLink(area, target, null) : null;
            case ActionUri:
                var bytes = Native.FPDFAction_GetURIPath(_doc, action, null, new CULong(0)).Value;
                if (bytes is <= 1 or > MaxAddressBytes) return null;
                var buffer = new byte[(int)bytes];
                fixed (byte* p = buffer) Native.FPDFAction_GetURIPath(_doc, action, p, new CULong(bytes));
                return new PageLink(area, null, Encoding.UTF8.GetString(buffer).TrimEnd('\0'));
            default:
                return null;
        }
    }
}
