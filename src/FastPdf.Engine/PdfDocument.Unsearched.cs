using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace FastPdf.Engine;

// What shows on a page, and so comes along into a clean copy, but is not part of the text that is searched.
public sealed partial class PdfDocument
{
    // In points. A picture at least this large can hold a line of small print. Icons and small logos stay under it.
    private const double PictureSide = 12, PictureArea = 4000;
    // All pictures of a page together, for a scan that was cut into strips or tiles. About a tenth of an A4 page.
    private const double AllPicturesArea = 50_000;
    private const int AnnotSquiggly = 11;
    private const int MaxAppearanceBytes = 1 << 20;
    // All drawings of a page together. Far more than real stamps and signatures need, and many annotations that
    // share a large drawing must not keep the only PDFium thread busy.
    private const int MaxPageAppearanceBytes = 4 * MaxAppearanceBytes;

    /// <summary>What on a page a search of its text does not see.</summary>
    public Task<IReadOnlyList<SearchGapReason>> FindUnsearchedAsync(int pageIndex, CancellationToken ct = default) => PdfWorker.Shared.RunAsync<IReadOnlyList<SearchGapReason>>(PdfPriority.Search, () =>
    {
        // A page that cannot be read is reported by the search itself.
        try { return WithText(pageIndex, (page, text) => Unsearched(page, Native.FPDFText_CountChars(text) > 0)); }
        catch (InvalidOperationException) { return [SearchGapReason.Unreadable]; }
    }, ct);

    private IReadOnlyList<SearchGapReason> Unsearched(nint page, bool hasText)
    {
        var gaps = new List<SearchGapReason>();
        if (HasUnsearchedAnnotations(page)) gaps.Add(SearchGapReason.FieldsOrNotes);
        // A page without any text is already listed as one to look at.
        if (hasText && HasPicturesToRead(page)) gaps.Add(SearchGapReason.Pictures);
        return gaps;
    }

    private bool HasUnsearchedAnnotations(nint page)
    {
        var count = Native.FPDFPage_GetAnnotCount(page);
        if (count is < 0 or > MaxAnnotationsPerPage) return true;
        var room = (long)MaxPageAppearanceBytes;
        for (var i = 0; i < count; i++)
        {
            // What cannot be opened counts as unsearched.
            var shows = true;
            WithAnnot(page, i, annot => shows = MayShowWords(annot, ref room));
            if (shows) return true;
        }
        return false;
    }

    private unsafe bool MayShowWords(nint annot, ref long room)
    {
        var kind = Native.FPDFAnnot_GetSubtype(annot);
        // Notes and links do not come along. Highlights, lines and ink are marks on the page, not words.
        if (kind is Native.AnnotText or Native.AnnotPopup or Native.AnnotLink or Native.AnnotHighlight or Native.AnnotUnderline or AnnotSquiggly or Native.AnnotStrikeOut or Native.AnnotInk) return false;
        if ((Native.FPDFAnnot_GetFlags(annot) & Native.AnnotFlagHidden) != 0) return false;
        if (kind == Native.AnnotFreeText && ReadString(annot, "Contents").Length > 0) return true;
        if (kind == Native.AnnotWidget)
        {
            var form = _form;
            if (form == 0) return Native.FPDFAnnot_HasKey(annot, "V") != 0 || AppearanceShowsWords(annot, ref room);
            var type = Native.FPDFAnnot_GetFormFieldType(form, annot);
            if (type is CheckBoxField or RadioField) return false;
            if (ReadUtf16((buffer, bytes) => Native.FPDFAnnot_GetFormFieldValue(form, annot, buffer, bytes), MaxContents).Length > 0) return true;
            // A list shows its options also when none is chosen.
            if (type == ListField && Native.FPDFAnnot_GetOptionCount(form, annot) > 0) return true;
        }
        // Buttons, signatures, stamps and the rest show what their drawing says.
        return AppearanceShowsWords(annot, ref room);
    }

    private static unsafe bool AppearanceShowsWords(nint annot, ref long room)
    {
        var bytes = Native.FPDFAnnot_GetAP(annot, 0, null, new CULong(0)).Value;
        if (bytes <= 2) return false;
        if (bytes > MaxAppearanceBytes || (room -= (long)bytes) < 0) return true;
        // All of it: a string in a drawing may hold a zero byte. The last character only closes the text.
        var buffer = new char[(int)(bytes / 2)];
        fixed (char* p = buffer) Native.FPDFAnnot_GetAP(annot, 0, p, new CULong((nuint)buffer.Length * 2));
        var drawing = new string(buffer, 0, buffer.Length - 1);
        // Bytes that are no plain text are glyph codes, which cannot be told apart from words.
        if (drawing.AsSpan().ContainsAnyExceptInRange('\u0001', '\u00ff')) return true;
        // Text, another drawing that may hold text, or a picture. Empty strings show nothing.
        return ShowsWords().IsMatch(EmptyText().Replace(drawing, ""));
    }

    [GeneratedRegex(@"(?<![A-Za-z/])(Tj|TJ|Do|BI)(?![A-Za-z])|[)>\]]\s*['""]")]
    private static partial Regex ShowsWords();

    // A bracket after an odd number of backslashes is part of a string, not the start of an empty one.
    [GeneratedRegex(@"(\((?<=(?<!\\)(?:\\\\)*\()\)|(?<!<)<>)\s*(Tj|'|"")")]
    private static partial Regex EmptyText();

    private static bool HasPicturesToRead(nint page)
    {
        var room = MaxObjects;
        double all = 0;
        if (Native.FPDFPage_CountObjects(page) is < 0 or > MaxObjects) return true;
        foreach (var obj in ObjectsOf(page))
            if (Visit(obj, new Affine(1, 0, 0, 1, 0, 0), 0)) return true;
        return all >= AllPicturesArea;

        // True when there is no need to look further.
        bool Visit(nint obj, Affine outer, int depth)
        {
            // What is too deep or too much to look at may hold a picture.
            if (--room < 0 || obj == 0) return true;
            var type = Native.FPDFPageObj_GetType(obj);
            if (type == Native.ObjectForm)
            {
                var count = Native.FPDFFormObj_CountObjects(obj);
                if (depth >= MaxFormDepth || count < 0 || count > room) return true;
                var inner = MatrixOf(obj).Then(outer);
                for (var i = 0; i < count; i++)
                    if (Visit(Native.FPDFFormObj_GetObject(obj, new CULong((uint)i)), inner, depth + 1)) return true;
            }
            else if (type == Native.ObjectImage)
            {
                if (BoundsOf(obj, outer) is not { } area) return true;
                var size = area.Width * area.Height;
                all += size;
                return Math.Min(area.Width, area.Height) >= PictureSide && size >= PictureArea;
            }
            return false;
        }
    }
}
