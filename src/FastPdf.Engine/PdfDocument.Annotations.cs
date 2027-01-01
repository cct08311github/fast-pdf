using System.Globalization;
using System.Runtime.InteropServices;

namespace FastPdf.Engine;

public enum AnnotationKind { Highlight, Underline, StrikeOut, Note, Ink, Other }

public readonly record struct PdfColor(byte R, byte G, byte B);

/// <summary>
/// One annotation. Page and Index stay the same while the document is open, because deleting only hides an
/// annotation until the file is written. Color is null when another program made it and PDFium cannot tell.
/// </summary>
public sealed record PdfAnnotation(int Page, int Index, AnnotationKind Kind, PageRect Bounds, IReadOnlyList<PageRect> Rects,
    PdfColor? Color, string Contents, string Author, bool Own);

/// <summary>Everything on a page that can be clicked.</summary>
public sealed record PageItems(IReadOnlyList<PdfAnnotation> Annotations, IReadOnlyList<PageLink> Links);

public sealed partial class PdfDocument
{
    private const string OwnPrefix = "fastpdf-";
    private const string ColorKey = "FastPdfColor";
    private const int MaxAnnotationsPerPage = 5000;
    public const int MaxContents = 20_000;
    private const float NoteSize = 20;

    /// <summary>One step. It either works on a page, or goes from one version of the file to another.</summary>
    private sealed record Edit(int Page, Action<nint>? Do, Action<nint>? Undo, FileVersion? Before = null, FileVersion? After = null, bool AllPages = false);

    private readonly List<Edit> _edits = [];
    private HashSet<(int Page, int Index)> _deleted => _version.Deleted;
    private readonly HashSet<int> _editedPages = [];
    private int _editsDone;
    private int _editsSaved;

    /// <summary>How many edits the file holds that is being written now, or -1.</summary>
    private int _editsWritten = -1;

    /// <summary>True when there are changes that have not been saved.</summary>
    public bool IsModified => _editsDone != _editsSaved;
    public bool CanUndo => _editsDone > 0;
    public bool CanRedo => _editsDone < _edits.Count;

    public Task<PageItems> GetItemsAsync(int pageIndex, PdfPriority priority = PdfPriority.Neighbor, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(priority, () => WithPage(pageIndex, page => ReadItems(page, pageIndex)), ct);

    private PageItems ReadItems(nint page, int pageIndex)
    {
        var annotations = new List<PdfAnnotation>();
        var links = new List<PageLink>();
        var characters = MaxCharsPerPage;
        var rectangles = MaxObjects;
        var count = Math.Min(Native.FPDFPage_GetAnnotCount(page), MaxAnnotationsPerPage);
        for (var i = 0; i < count; i++)
        {
            var annot = Native.FPDFPage_GetAnnot(page, i);
            if (annot == 0) continue;
            try
            {
                var subtype = Native.FPDFAnnot_GetSubtype(annot);
                if (subtype is Native.AnnotPopup or Native.AnnotWidget or <= 0) continue;
                if ((Native.FPDFAnnot_GetFlags(annot) & (Native.AnnotFlagHidden | Native.AnnotFlagNoView)) != 0) continue;
                if (Native.FPDFAnnot_GetRect(annot, out var rect) == 0 || !IsUsable(rect)) continue;
                var bounds = ToDisplay(page, pageIndex, rect);
                if (subtype == Native.AnnotLink)
                {
                    if (ReadLink(annot, bounds) is { } link) links.Add(link);
                    continue;
                }
                var kind = KindOf(subtype);
                var rects = ReadQuads(page, pageIndex, annot, kind, bounds);
                var contents = ReadString(annot, "Contents");
                var author = ReadString(annot, "T");
                characters -= contents.Length + author.Length;
                rectangles -= rects.Count;
                if (characters < 0 || rectangles < 0) throw new InvalidOperationException("這一頁的標註內容太多，無法完整讀取。");
                annotations.Add(new PdfAnnotation(pageIndex, i, kind, bounds, rects, ReadColor(annot), contents, author,
                    ReadString(annot, "NM").StartsWith(OwnPrefix, StringComparison.Ordinal)));
            }
            finally
            {
                Native.FPDFPage_CloseAnnot(annot);
            }
        }
        return new PageItems(annotations, links);
    }

    /// <summary>The annotations of a page, each with the beginning of the text it marks.</summary>
    public Task<IReadOnlyList<(PdfAnnotation Annotation, string Excerpt)>> ListAnnotationsAsync(int pageIndex, CancellationToken ct = default) => ListAnnotationsAsync(pageIndex, 80, ct);

    internal Task<IReadOnlyList<(PdfAnnotation Annotation, string Excerpt)>> ListAnnotationsAsync(int pageIndex, int limit, CancellationToken ct) =>
        PdfWorker.Shared.RunAsync<IReadOnlyList<(PdfAnnotation, string)>>(PdfPriority.Search, () => WithPage(pageIndex, page =>
        {
            var annotations = ReadItems(page, pageIndex).Annotations;
            if (annotations.Count == 0) return [];
            var text = Native.FPDFText_LoadPage(page);
            try { return annotations.Select(a => (a, text == 0 ? "" : ReadExcerpt(page, pageIndex, text, a, limit))).ToArray(); }
            finally { if (text != 0) Native.FPDFText_ClosePage(text); }
        }), ct);

    private string ReadExcerpt(nint page, int pageIndex, nint text, PdfAnnotation annotation, int limit)
    {
        if (annotation.Kind is AnnotationKind.Note or AnnotationKind.Ink or AnnotationKind.Other) return "";
        var found = "";
        foreach (var r in annotation.Rects)
        {
            var line = TextIn(page, text, pageIndex, r).Replace("\0", "").Replace("\u0002", "").Replace('\n', ' ').Trim();
            // Lines of Chinese follow each other without a space.
            found += found.Length > 0 && line.Length > 0 && !FoldedText.IsChinese(found[^1]) && !FoldedText.IsChinese(line[0]) ? " " + line : line;
            if (found.Length >= limit) return found[..limit];
        }
        return found;
    }

    private static bool IsUsable(FsRectF r) =>
        Math.Abs(r.Left) < MaxPagePoints && Math.Abs(r.Right) < MaxPagePoints && Math.Abs(r.Top) < MaxPagePoints && Math.Abs(r.Bottom) < MaxPagePoints;

    private static AnnotationKind KindOf(int subtype) => subtype switch
    {
        Native.AnnotHighlight => AnnotationKind.Highlight,
        Native.AnnotUnderline => AnnotationKind.Underline,
        Native.AnnotStrikeOut => AnnotationKind.StrikeOut,
        Native.AnnotText => AnnotationKind.Note,
        Native.AnnotInk => AnnotationKind.Ink,
        _ => AnnotationKind.Other,
    };

    private IReadOnlyList<PageRect> ReadQuads(nint page, int pageIndex, nint annot, AnnotationKind kind, PageRect bounds)
    {
        if (kind is AnnotationKind.Note or AnnotationKind.Ink or AnnotationKind.Other) return [bounds];
        var rects = new List<PageRect>();
        var count = Math.Min((long)Native.FPDFAnnot_CountAttachmentPoints(annot), MostParts);
        for (var i = 0; i < count; i++)
        {
            if (Native.FPDFAnnot_GetAttachmentPoints(annot, (nuint)i, out var q) == 0) continue;
            var rect = new FsRectF
            {
                Left = Math.Min(Math.Min(q.X1, q.X2), Math.Min(q.X3, q.X4)), Right = Math.Max(Math.Max(q.X1, q.X2), Math.Max(q.X3, q.X4)),
                Bottom = Math.Min(Math.Min(q.Y1, q.Y2), Math.Min(q.Y3, q.Y4)), Top = Math.Max(Math.Max(q.Y1, q.Y2), Math.Max(q.Y3, q.Y4)),
            };
            if (IsUsable(rect)) rects.Add(ToDisplay(page, pageIndex, rect));
        }
        return rects.Count > 0 ? rects : [bounds];
    }

    private static unsafe string ReadString(nint annot, string key) =>
        ReadUtf16((buffer, bytes) => Native.FPDFAnnot_GetStringValue(annot, key, buffer, bytes), MaxContents);

    /// <summary>PDFium does not give the color of an annotation that has an appearance, so ours keep a copy of it.</summary>
    private static PdfColor? ReadColor(nint annot)
    {
        if (uint.TryParse(ReadString(annot, ColorKey), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var own))
            return new PdfColor((byte)(own >> 16), (byte)(own >> 8), (byte)own);
        return Native.FPDFAnnot_GetColor(annot, 0, out var r, out var g, out var b, out _) != 0 ? new PdfColor((byte)r, (byte)g, (byte)b) : null;
    }

    /// <summary>Marks text in a way that other PDF readers can show and print.</summary>
    public Task<PdfAnnotation> AddMarkupAsync(TextRange range, AnnotationKind kind, PdfColor color, string author)
    {
        var subtype = kind switch
        {
            AnnotationKind.Highlight => Native.AnnotHighlight,
            AnnotationKind.Underline => Native.AnnotUnderline,
            AnnotationKind.StrikeOut => Native.AnnotStrikeOut,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return EditAsync(range.Page, page =>
        {
            var text = Native.FPDFText_LoadPage(page);
            if (text == 0) throw new InvalidOperationException($"第 {range.Page + 1} 頁的文字已損壞。");
            List<FsRectF> rects;
            int turn;
            try
            {
                rects = ReadRects(text, range.Start, range.Count);
                // On a turned page, or beside a table, the text itself is turned.
                turn = (4 - (int)Math.Round(Math.Max(0, Native.FPDFText_GetCharAngle(text, range.Start)) / (Math.PI / 2)) % 4) % 4;
            }
            finally { Native.FPDFText_ClosePage(text); }
            if (rects.Count == 0) throw new InvalidOperationException("這裡沒有可以標記的文字。");
            var bounds = new FsRectF
            {
                Left = rects.Min(r => r.Left), Right = rects.Max(r => r.Right),
                Top = rects.Max(r => r.Top), Bottom = rects.Min(r => r.Bottom),
            };
            return Create(page, range.Page, subtype, [.. rects.Select(r => QuadOf(r, turn))], bounds, color, "", author);
        });
    }

    /// <summary>Puts a sticky note on the page. The point is where its top left corner goes, in displayed points.</summary>
    public Task<PdfAnnotation> AddNoteAsync(int pageIndex, (double X, double Y) at, string contents, PdfColor color, string author)
    {
        return EditAsync(pageIndex, page =>
        {
            var size = PageSizes[pageIndex];
            var x = Math.Clamp(at.X, 0, Math.Max(0, size.Width - NoteSize));
            var y = Math.Clamp(at.Y, 0, Math.Max(0, size.Height - NoteSize));
            var a = ToPage(page, pageIndex, (x, y));
            var b = ToPage(page, pageIndex, (x + NoteSize, y + NoteSize));
            var bounds = new FsRectF
            {
                Left = (float)Math.Min(a.X, b.X), Right = (float)Math.Max(a.X, b.X),
                Bottom = (float)Math.Min(a.Y, b.Y), Top = (float)Math.Max(a.Y, b.Y),
            };
            return Create(page, pageIndex, Native.AnnotText, [], bounds, color, contents, author);
        });
    }

    /// <summary>
    /// The corners in the order top left, top right, bottom left and bottom right, as the reader of the text sees them.
    /// </summary>
    /// <param name="turn">The direction of the text in quarter turns: to the right, up, to the left, or down.</param>
    private static FsQuad QuadOf(FsRectF r, int turn) => turn switch
    {
        1 => new FsQuad { X1 = r.Left, Y1 = r.Bottom, X2 = r.Left, Y2 = r.Top, X3 = r.Right, Y3 = r.Bottom, X4 = r.Right, Y4 = r.Top },
        2 => new FsQuad { X1 = r.Right, Y1 = r.Bottom, X2 = r.Left, Y2 = r.Bottom, X3 = r.Right, Y3 = r.Top, X4 = r.Left, Y4 = r.Top },
        3 => new FsQuad { X1 = r.Right, Y1 = r.Top, X2 = r.Right, Y2 = r.Bottom, X3 = r.Left, Y3 = r.Top, X4 = r.Left, Y4 = r.Bottom },
        _ => new FsQuad { X1 = r.Left, Y1 = r.Top, X2 = r.Right, Y2 = r.Top, X3 = r.Left, Y3 = r.Bottom, X4 = r.Right, Y4 = r.Bottom },
    };

    private PdfAnnotation Create(nint page, int pageIndex, int subtype, List<FsQuad> quads, FsRectF bounds, PdfColor color, string contents, string author, Func<nint, bool>? finish = null)
    {
        CheckContents(contents);
        var annot = Native.FPDFPage_CreateAnnot(page, subtype);
        if (annot == 0) throw new InvalidOperationException("無法加上標註。");
        int index;
        try
        {
            index = Native.FPDFPage_GetAnnotIndex(page, annot);
            var ok = index >= 0;
            foreach (var quad in quads) ok &= Native.FPDFAnnot_AppendAttachmentPoints(annot, quad) != 0;
            ok &= Native.FPDFAnnot_SetRect(annot, bounds) != 0;
            ok &= Native.FPDFAnnot_SetFlags(annot, Native.AnnotFlagPrint) != 0;
            ok &= Native.FPDFAnnot_SetStringValue(annot, "NM", OwnPrefix + Guid.NewGuid()) != 0;
            ok &= Native.FPDFAnnot_SetStringValue(annot, "T", author) != 0;
            if (subtype == Native.AnnotText) ok &= Native.FPDFAnnot_SetStringValue(annot, "Name", "Note") != 0;
            ok &= WriteContents(annot, contents);
            ok &= WriteColor(page, annot, color);
            ok &= finish?.Invoke(annot) != false;
            if (!ok)
            {
                if (index >= 0) Native.FPDFPage_RemoveAnnot(page, index);
                throw new InvalidOperationException("無法加上標註。");
            }
        }
        finally
        {
            Native.FPDFPage_CloseAnnot(annot);
        }
        PdfAnnotation made;
        try
        {
            DrawOnce(page);
            made = ReadItems(page, pageIndex).Annotations.FirstOrDefault(a => a.Index == index)
                ?? throw new InvalidOperationException("這一頁的內容不正常，無法加上標註。");
        }
        catch
        {
            if (Native.FPDFPage_RemoveAnnot(page, index) == 0) RememberFailedChange(pageIndex, form: false);
            throw;
        }
        Record(new Edit(pageIndex, p => SetDeleted(p, pageIndex, [index], false), p => SetDeleted(p, pageIndex, [index], true)));
        return made;
    }

    public Task DeleteAsync(PdfAnnotation target) => EditAsync(target.Page, page =>
    {
        // A reply that was deleted before stays deleted when this is undone.
        var group = WithLinked(page, target.Index).Where(i => i == target.Index || !_deleted.Contains((target.Page, i))).ToArray();
        // Closed pop-up windows can be hidden from the start, and have to stay so.
        var hidden = new HashSet<int>();
        foreach (var index in group)
            WithAnnot(page, index, annot => { if ((Native.FPDFAnnot_GetFlags(annot) & Native.AnnotFlagHidden) != 0) hidden.Add(index); });
        SetDeleted(page, target.Page, group, true);
        Record(new Edit(target.Page, p => SetDeleted(p, target.Page, group, true), p => SetDeleted(p, target.Page, group, false, hidden)));
        return true;
    });

    /// <summary>The annotation, its pop-up window and the replies to it.</summary>
    private static int[] WithLinked(nint page, int index)
    {
        var group = new List<int> { index };
        var count = Math.Min(Native.FPDFPage_GetAnnotCount(page), MaxAnnotationsPerPage);
        var links = new List<(int From, int To)>();
        for (var i = 0; i < count; i++)
            WithAnnot(page, i, annot =>
            {
                foreach (var key in new[] { "Parent", "IRT" })
                {
                    var linked = Native.FPDFAnnot_GetLinkedAnnot(annot, key);
                    if (linked == 0) continue;
                    links.Add((i, Native.FPDFPage_GetAnnotIndex(page, linked)));
                    Native.FPDFPage_CloseAnnot(linked);
                }
            });
        // A reply can come before what it answers, and can have replies of its own.
        for (var at = 0; at < group.Count; at++)
            foreach (var (from, _) in links.Where(l => l.To == group[at] && !group.Contains(l.From)).ToArray()) group.Add(from);
        return [.. group.Distinct()];
    }

    public Task SetColorAsync(PdfAnnotation target, PdfColor color) => UpdateAnnotationAsync(target, null, color);

    public Task SetContentsAsync(PdfAnnotation target, string contents) => UpdateAnnotationAsync(target, contents, null);

    /// <summary>One editor submission is one undo step. A null value leaves that field alone.</summary>
    public Task UpdateAnnotationAsync(PdfAnnotation target, string? contents, PdfColor? color)
    {
        if (!target.Own || color is not null && target.Color is null)
            throw new InvalidOperationException("這則標註是其他軟體加上的，不能修改。");
        if (contents is not null) CheckContents(contents);
        if (contents is null && color is null) return Task.CompletedTask;

        bool Write(nint page, nint annot, bool restore)
        {
            var ok = true;
            if (color is { } chosen) ok = WriteColor(page, annot, restore ? target.Color!.Value : chosen);
            // Attempt both fields on rollback, even if the first could not be restored.
            if (contents is not null) ok &= WriteContents(annot, restore ? target.Contents : contents);
            return ok;
        }
        return ChangeAsync(target, (p, a) => Write(p, a, false), (p, a) => Write(p, a, true));
    }

    private Task ChangeAsync(PdfAnnotation target, Func<nint, nint, bool> change, Func<nint, nint, bool> restore) => EditAsync(target.Page, page =>
    {
        void Apply(nint p, Func<nint, nint, bool> action)
        {
            WithAnnot(p, target.Index, annot =>
            {
                if (!action(p, annot)) throw new InvalidOperationException("無法修改標註。");
            });
            DrawOnce(p);
        }
        try
        {
            Apply(page, change);
            // Verify that the whole page remains readable before recording the change.
            _ = ReadItems(page, target.Page);
        }
        catch
        {
            try { Apply(page, restore); }
            catch { RememberFailedChange(target.Page, form: false); }
            throw;
        }
        Record(new Edit(target.Page, p => Apply(p, change), p => Apply(p, restore)));
        return true;
    });

    private static void CheckContents(string contents)
    {
        if (contents.Length > MaxContents || contents.Contains('\0'))
            throw new InvalidOperationException($"標註最多 {MaxContents} 個字元，且不能含有空字元。");
    }

    private static bool WriteContents(nint annot, string contents)
    {
        return Native.FPDFAnnot_SetStringValue(annot, "Contents", contents) != 0 &&
               Native.FPDFAnnot_SetStringValue(annot, "M", DateTime.UtcNow.ToString("'D:'yyyyMMddHHmmss'Z'", CultureInfo.InvariantCulture)) != 0;
    }

    private static unsafe bool WriteColor(nint page, nint annot, PdfColor color)
    {
        var subtype = Native.FPDFAnnot_GetSubtype(annot);
        var ink = subtype == Native.AnnotInk ? ReadUtf16((buffer, bytes) => Native.FPDFAnnot_GetAP(annot, 0, buffer, bytes), MaxInkPoints * 40) : "";
        // The color can only be set while there is no appearance.
        Native.FPDFAnnot_SetAP(annot, 0, null);
        var ok = Native.FPDFAnnot_SetColor(annot, 0, color.R, color.G, color.B, 255) != 0;
        ok &= Native.FPDFAnnot_SetStringValue(annot, ColorKey, $"{color.R:X2}{color.G:X2}{color.B:X2}") != 0;
        string? own = null;
        if (subtype == Native.AnnotText) own = Native.FPDFAnnot_GetRect(annot, out var r) != 0 ? NoteDrawing(r, color, Native.FPDFPage_GetRotation(page)) : null;
        else if (subtype is Native.AnnotUnderline or Native.AnnotStrikeOut) own = TurnedLines(annot, subtype == Native.AnnotUnderline, color);
        else if (ink.Length > 0) own = Recolored(ink, color);
        // PDFium draws the others itself.
        if (own is null) return ok && subtype != Native.AnnotText;
        fixed (char* drawing = own) ok &= Native.FPDFAnnot_SetAP(annot, 0, drawing) != 0;
        return ok;
    }

    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private const int MostParts = 2000;

    /// <summary>Lines under or through text that does not run to the right. Null when all of it does, which PDFium can draw.</summary>
    private static string? TurnedLines(nint annot, bool under, PdfColor color)
    {
        const double up = 1;
        var lines = new System.Text.StringBuilder($"q {N(color.R / 255.0)} {N(color.G / 255.0)} {N(color.B / 255.0)} RG 1 w\n");
        var turned = false;
        var count = (long)Native.FPDFAnnot_CountAttachmentPoints(annot);
        if (count > MostParts) return null;
        for (var i = 0; i < count; i++)
        {
            if (Native.FPDFAnnot_GetAttachmentPoints(annot, (nuint)i, out var q) == 0) continue;
            turned |= q.X2 <= q.X1;
            // From the bottom of the letters to their top.
            var (x, y) = (q.X1 - q.X3, q.Y1 - q.Y3);
            var height = Math.Max(0.01, Math.Abs(x) + Math.Abs(y));
            var part = under ? Math.Min(0.5, up / height) : 0.5;
            lines.Append($"{N(q.X3 + x * part)} {N(q.Y3 + y * part)} m {N(q.X4 + x * part)} {N(q.Y4 + y * part)} l S\n");
        }
        return turned ? lines.Append('Q').ToString() : null;
    }

    /// <summary>A small sheet with three lines of writing, upright for the reader.</summary>
    private static string NoteDrawing(FsRectF r, PdfColor color, int turn)
    {
        double w = r.Right - r.Left, h = r.Top - r.Bottom;
        string At(double x, double y)
        {
            (x, y) = turn switch { 1 => (1 - y, x), 2 => (1 - x, 1 - y), 3 => (y, 1 - x), _ => (x, y) };
            return $"{N(r.Left + w * x)} {N(r.Bottom + h * y)}";
        }
        var lines = string.Concat(new[] { 0.70, 0.50, 0.30 }.Select((y, i) => $"{At(0.25, y)} m {At(i == 2 ? 0.55 : 0.75, y)} l S\n"));
        return $"q {N(color.R / 255.0)} {N(color.G / 255.0)} {N(color.B / 255.0)} rg 0.2 0.25 0.3 RG 1 w\n" +
               $"{N(r.Left + w * 0.08)} {N(r.Bottom + h * 0.08)} {N(w * 0.84)} {N(h * 0.84)} re B\n{lines}Q";
    }

    private void SetDeleted(nint page, int pageIndex, int[] indexes, bool deleted, IReadOnlySet<int>? hidden = null)
    {
        foreach (var index in indexes)
        {
            WithAnnot(page, index, annot =>
            {
                var flags = Native.FPDFAnnot_GetFlags(annot);
                Native.FPDFAnnot_SetFlags(annot, deleted || hidden?.Contains(index) == true ? flags | Native.AnnotFlagHidden : flags & ~Native.AnnotFlagHidden);
            });
            if (deleted) _deleted.Add((pageIndex, index));
            else _deleted.Remove((pageIndex, index));
        }
    }

    private static void WithAnnot(nint page, int index, Action<nint> work)
    {
        var annot = Native.FPDFPage_GetAnnot(page, index);
        if (annot == 0) return;
        try { work(annot); }
        finally { Native.FPDFPage_CloseAnnot(annot); }
    }

    private Task<T> EditAsync<T>(int pageIndex, Func<nint, T> work)
    {
        if (!CanAnnotate) throw new InvalidOperationException("這份 PDF 不允許加註解。");
        return PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithPage(pageIndex, work));
    }

    private void RememberFailedChange(int page, bool form)
    {
        _editsSaved = _editsWritten = -1;
        _changes++;
        if (form) _filledPages.Add(page);
        else _editedPages.Add(page);
        ForgetText(page, form);
    }

    private void Record(Edit edit)
    {
        // The saved state can no longer be reached once the edits that led to it are dropped.
        if (_editsSaved > _editsDone) _editsSaved = -1;
        if (_editsWritten > _editsDone) _editsWritten = -1;
        _edits.RemoveRange(_editsDone, _edits.Count - _editsDone);
        _edits.Add(edit);
        _editsDone++;
        _changes++;
        if (!edit.AllPages) _editedPages.Add(edit.Page);
        TrimVersions();
    }

    /// <summary>Returns what changed, or null when there is nothing to undo.</summary>
    public Task<PageChange?> UndoAsync() => StepAsync(() => CanUndo ? _edits[_editsDone - 1] : null, e => e.Undo, e => e.Before, -1);

    /// <summary>Returns what changed, or null when there is nothing to redo.</summary>
    public Task<PageChange?> RedoAsync() => StepAsync(() => CanRedo ? _edits[_editsDone] : null, e => e.Do, e => e.After, 1);

    private Task<PageChange?> StepAsync(Func<Edit?> next, Func<Edit, Action<nint>?> work, Func<Edit, FileVersion?> version, int step) =>
        PdfWorker.Shared.RunAsync<PageChange?>(PdfPriority.Visible, () =>
        {
            ThrowIfClosed();
            if (next() is not { } edit) return null;
            if (version(edit) is { } other) _version = other;
            else
            {
                try { WithPage(edit.Page, page => { work(edit)!(page); return true; }); }
                catch
                {
                    RememberFailedChange(edit.Page, edit.AllPages);
                    throw;
                }
            }
            _editsDone += step;
            if (!edit.AllPages) _editedPages.Add(edit.Page);
            _changes++;
            ForgetText(edit.Page, edit.AllPages);
            return new PageChange(edit.Page, edit.AllPages);
        });

    /// <summary>PDFium only writes an annotation's appearance when it first draws it; other readers need that appearance.</summary>
    private static unsafe void DrawOnce(nint page)
    {
        const int size = 16;
        var pixels = stackalloc uint[size * size];
        var bitmap = Native.FPDFBitmap_CreateEx(size, size, Native.BitmapBgrx, pixels, size * 4);
        Native.FPDF_RenderPageBitmap(bitmap, page, 0, 0, size, size, 0, Native.RenderAnnot);
        Native.FPDFBitmap_Destroy(bitmap);
    }

    /// <summary>Describes the annotations of a page, to compare a saved file with what it should hold.</summary>
    private unsafe List<string> Describe(int pageIndex) => WithPage(pageIndex, page =>
        ReadItems(page, pageIndex).Annotations.Select(a =>
        {
            var drawn = false;
            WithAnnot(page, a.Index, annot => drawn = Native.FPDFAnnot_GetAP(annot, 0, null, new CULong(0)).Value > 2);
            var b = a.Bounds;
            return string.Create(CultureInfo.InvariantCulture,
                $"{a.Kind}|{a.Own}|{a.Color}|{drawn}|{a.Rects.Count}|{b.X:0}|{b.Y:0}|{b.Width:0}|{b.Height:0}|{a.Author}|{a.Contents}");
        }).ToList());
}
