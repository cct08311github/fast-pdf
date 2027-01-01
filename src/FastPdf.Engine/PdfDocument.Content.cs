using System.Runtime.InteropServices;
using System.Text;

namespace FastPdf.Engine;

/// <summary>A piece of text in one font. Width is in font sizes: 0.5 is half as wide as the font is high.</summary>
public sealed record FontRun(string Text, FontData Font, double Width)
{
    /// <summary>Our PDF writer maps one character at a time. It cannot select a variant or shape a joining sequence.</summary>
    public static void CheckCharacter(Rune rune)
    {
        if (rune.Value is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF or >= 0x180B and <= 0x180D or 0x180F
            or 0x200B or 0x200C or 0x200D or 0x2060 or 0xFEFF)
            throw new InvalidOperationException($"目前無法正確寫入含有異體選擇符或零寬字元（U+{rune.Value:X4}）的文字。");
    }
}

/// <summary>Chooses fonts for text that the PDF's own fonts cannot show. Called on the PDFium thread.</summary>
public delegate IReadOnlyList<FontRun> FontChooser(string text, string likeFont, bool bold, bool serif);

/// <summary>A line of text that is part of the page. FontSize is in points as displayed.</summary>
public sealed class TextLine
{
    public required int Page { get; init; }
    public required PageRect Bounds { get; init; }
    public required string Text { get; init; }
    public required string FontName { get; init; }
    public required double FontSize { get; init; }
    public required PdfColor Color { get; init; }

    /// <summary>How far down the page the letters stand, for a line that is level.</summary>
    public required double Baseline { get; init; }

    /// <summary>Where each character of the text comes from. Characters that PDFium made up have part -1.</summary>
    internal (int Part, int Char)[] Map { get; init; } = [];
    internal TextPart[] Parts { get; init; } = [];

    /// <summary>The number of the change after which this was read. Later changes make it useless.</summary>
    internal int Change { get; init; }
}

/// <summary>One text object of a line. Index counts only the text objects of the page.</summary>
internal sealed record TextPart(int Index, string Text, Affine Matrix, double Size);

/// <summary>A picture that is part of the page.</summary>
public sealed record PageImage(int Page, PageRect Bounds)
{
    internal int Index { get; init; }
    internal Affine Matrix { get; init; }
    internal int Change { get; init; }
}

/// <summary>What can be changed on a page.</summary>
public sealed record PageContent(IReadOnlyList<TextLine> Lines, IReadOnlyList<PageImage> Images, IReadOnlyList<PlacedText> Placed);

public sealed partial class PdfDocument
{
    private const int MaxObjects = 200_000;
    private const string NoTool = "找不到 qpdf。請把下載的資料夾完整解壓縮後再試。";
    private const string Outdated = "這一頁剛剛改過，請再選一次。";
    private const string NotSafe = "這段內容的寫法比較特殊，直接修改會影響頁面其他部分，所以沒有修改。請改用「遮蓋再重打」。";

    public Task<PageContent> GetContentAsync(int pageIndex, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithText(pageIndex, (page, text) =>
            new PageContent(ReadLines(page, text, pageIndex), ReadImages(page, pageIndex), ReadPlaced(page, pageIndex))), ct);

    private static IEnumerable<nint> ObjectsOf(nint page)
    {
        var count = Math.Min(Native.FPDFPage_CountObjects(page), MaxObjects);
        for (var i = 0; i < count; i++) yield return Native.FPDFPage_GetObject(page, i);
    }

    private static Affine MatrixOf(nint obj) =>
        Native.FPDFPageObj_GetMatrix(obj, out var m) != 0 ? new Affine(m.A, m.B, m.C, m.D, m.E, m.F) : new Affine(1, 0, 0, 1, 0, 0);

    private sealed class ObjectCharacters : List<(uint Unicode, double X, double Y)>
    {
        public bool HasSplitPair { get; set; }
    }

    /// <summary>The characters that each text object shows, with where they start.</summary>
    private static Dictionary<nint, ObjectCharacters> CharactersOf(nint text)
    {
        var characters = new Dictionary<nint, ObjectCharacters>();
        var count = CountChars(text);
        for (var i = 0; i < count; i++)
        {
            if (Native.FPDFText_IsGenerated(text, i) == 1) continue;
            var obj = Native.FPDFText_GetTextObject(text, i);
            if (obj == 0) continue;
            var origin = Native.FPDFText_GetCharOrigin(text, i, out var x, out var y);
            var (unicode, paired) = UnicodeAt(text, i, count);
            ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(characters, obj, out _);
            (list ??= []).Add((unicode, x, y));
            if (!paired) continue;
            i++;
            var next = Native.FPDFText_GetTextObject(text, i);
            // Two origins (e.g. an OCR text layer) mean we cannot assume a single PDF code.
            if (next != obj || origin == 0 || Native.FPDFText_GetCharOrigin(text, i, out var x2, out var y2) == 0 || x != x2 || y != y2)
                list.HasSplitPair = true;
            if (next != 0 && next != obj)
            {
                // Mark both objects even when the second has no other characters, or was seen earlier.
                // Adding a key may invalidate list, so do this only after its last use.
                ref var tail = ref CollectionsMarshal.GetValueRefOrAddDefault(characters, next, out _);
                (tail ??= []).HasSplitPair = true;
            }
        }
        return characters;
    }

    private sealed record Piece(TextPart Part, FsRectF Box, nint Object, double From, double To, double Across, double Height);

    private List<TextLine> ReadLines(nint page, nint text, int pageIndex)
    {
        var characters = CharactersOf(text);
        var pieces = new List<Piece>();
        var index = -1;
        foreach (var obj in ObjectsOf(page))
        {
            if (Native.FPDFPageObj_GetType(obj) != Native.ObjectText) continue;
            index++;
            if (MarkOf(obj, PlacedMark) != 0 || !characters.TryGetValue(obj, out var list) || list.Count == 0) continue;
            var matrix = MatrixOf(obj);
            Native.FPDFTextObj_GetFontSize(obj, out var size);
            if (size <= 0 || Native.FPDFPageObj_GetBounds(obj, out var left, out var bottom, out var right, out var top) == 0) continue;
            var box = new FsRectF { Left = left, Bottom = bottom, Right = right, Top = top };
            var scale = Math.Sqrt(matrix.A * matrix.A + matrix.B * matrix.B);
            var height = size * Math.Sqrt(matrix.C * matrix.C + matrix.D * matrix.D);
            if (!IsUsable(box) || scale < 1e-6 || height < 0.5) continue;
            var content = new StringBuilder();
            foreach (var c in list) content.Append(Readable(c.Unicode));
            var part = new TextPart(index, content.ToString(), matrix, size);
            var font = Native.FPDFTextObj_GetFont(obj);
            // Along the writing direction, and across it.
            var (ux, uy) = (matrix.A / scale, matrix.B / scale);
            double Along(double x, double y) => x * ux + y * uy;
            double[] ends = [Along(left, bottom), Along(left, top), Along(right, bottom), Along(right, top)];
            // The room that the last character takes, which for some is much more than its ink.
            var last = list[^1];
            var width = Native.FPDFFont_GetGlyphWidth(font, last.Unicode, size, out var w) != 0 ? w * scale : 0;
            pieces.Add(new Piece(part, box, obj, Along(matrix.E, matrix.F), Math.Max(ends.Max(), Along(last.X, last.Y) + width), -matrix.E * uy + matrix.F * ux, height));
        }

        var lines = new List<TextLine>();
        var groups = pieces.GroupBy(p => Math.Round(Math.Atan2(p.Part.Matrix.B, p.Part.Matrix.A), 2));
        foreach (var direction in groups)
        {
            var open = new List<List<Piece>>();
            foreach (var piece in direction.OrderBy(p => p.From))
            {
                var line = open.LastOrDefault(l => l[^1] is var before && Math.Abs(before.Across - piece.Across) < 0.25 * Math.Min(before.Height, piece.Height)
                    && piece.From - before.To < 1.0 * Math.Max(before.Height, piece.Height) && piece.From - before.To > -0.5 * Math.Min(before.Height, piece.Height));
                if (line is null) open.Add([piece]);
                else line.Add(piece);
            }
            lines.AddRange(open.Select(l => MakeLine(page, pageIndex, l)).Where(l => l.Text.Trim().Length > 0));
        }
        return lines;
    }

    private static string Readable(uint unicode) => unicode is 0 or 0xFFFE or 0xFFFF or (>= 0xD800 and < 0xE000) or > 0x10FFFF ? "\uFFFD" : unicode < 32 ? " " : char.ConvertFromUtf32((int)unicode);

    private TextLine MakeLine(nint page, int pageIndex, List<Piece> pieces)
    {
        var text = new StringBuilder();
        var map = new List<(int, int)>();
        for (var i = 0; i < pieces.Count; i++)
        {
            if (i > 0 && pieces[i].From - pieces[i - 1].To > 0.2 * pieces[i].Height && text.Length > 0 && text[^1] != ' ' && !pieces[i].Part.Text.StartsWith(' '))
            {
                text.Append(' ');
                map.Add((-1, 0));
            }
            var at = 0;
            foreach (var rune in pieces[i].Part.Text.EnumerateRunes())
            {
                text.Append(rune.ToString());
                for (var n = 0; n < rune.Utf16SequenceLength; n++) map.Add((i, at));
                at++;
            }
        }
        var main = pieces.MaxBy(p => p.Part.Text.Length)!;
        Native.FPDFPageObj_GetFillColor(main.Object, out var r, out var g, out var b, out _);
        return new TextLine
        {
            Page = pageIndex, Text = text.ToString(), Map = [.. map], Parts = [.. pieces.Select(p => p.Part)], Change = _changes,
            Bounds = ToDisplay(page, pageIndex, Union(pieces.Select(p => p.Box))), FontName = FontNameOf(Native.FPDFTextObj_GetFont(main.Object)),
            FontSize = main.Height, Baseline = ToDisplay(page, pageIndex, Spot(main.Part.Matrix)).Y, Color = new PdfColor((byte)r, (byte)g, (byte)b),
        };
    }

    private static FsRectF Spot(Affine m) => new() { Left = (float)m.E, Right = (float)m.E, Bottom = (float)m.F, Top = (float)m.F };

    private static FsRectF Union(IEnumerable<FsRectF> boxes) => boxes.Aggregate((a, b) => new FsRectF
    {
        Left = Math.Min(a.Left, b.Left), Bottom = Math.Min(a.Bottom, b.Bottom), Right = Math.Max(a.Right, b.Right), Top = Math.Max(a.Top, b.Top),
    });

    private static unsafe string FontNameOf(nint font)
    {
        const int limit = 256;
        var buffer = stackalloc byte[limit];
        var length = Native.FPDFFont_GetBaseFontName(font, buffer, limit);
        var name = length is > 1 and <= limit ? Encoding.UTF8.GetString(buffer, (int)length - 1) : "";
        return name.Length > 7 && name[6] == '+' ? name[7..] : name;
    }

    private List<PageImage> ReadImages(nint page, int pageIndex)
    {
        var images = new List<PageImage>();
        var index = -1;
        foreach (var obj in ObjectsOf(page))
        {
            var type = Native.FPDFPageObj_GetType(obj);
            if (type is not (Native.ObjectImage or Native.ObjectForm)) continue;
            index++;
            if (type != Native.ObjectImage || Native.FPDFPageObj_GetBounds(obj, out var left, out var bottom, out var right, out var top) == 0) continue;
            var box = new FsRectF { Left = left, Bottom = bottom, Right = right, Top = top };
            if (IsUsable(box) && right - left > 1 && top - bottom > 1)
                images.Add(new PageImage(pageIndex, ToDisplay(page, pageIndex, box)) { Index = index, Matrix = MatrixOf(obj), Change = _changes });
        }
        return images;
    }

    // Changing

    /// <summary>
    /// Changes the words of a line. What stays the same keeps its own characters; new characters come from the same font
    /// when the page already has them, and from <paramref name="fonts"/> otherwise.
    /// </summary>
    public Task ChangeLineAsync(TextLine line, string text, FontChooser fonts, CancellationToken ct = default)
    {
        text = text.ReplaceLineEndings(" ");
        if (text == line.Text) return Task.CompletedTask;
        // A base character and its selector can land in different runs, or only one can need a new font.
        foreach (var rune in text.EnumerateRunes()) FontRun.CheckCharacter(rune);
        var change = new LineChange(this, line, text, fonts);
        return ChangePageAsync(line.Page, line.Change, change.Apply, () => change.Area, ct, prepare: async (page, extra) =>
        {
            // The first round only finds out which characters are missing. They go to the end of a copy of the file, so
            // that PDFium adds their fonts, and the second round takes them from there to their place in the line.
            await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => Check(line.Page, line.Change, page, 0, change.Apply), ct).ConfigureAwait(false);
            if (change.Missing.Count == 0) return false;
            var copy = new FileVersion(new TemporaryFileSource(page.File));
            try
            {
                await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
                {
                    copy.Open(_password);
                    AddAtEnd(copy, line.Page, change.Missing);
                    WriteTo(copy.Doc, extra);
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                await PdfWorker.Shared.RunAsync(PdfPriority.Visible, copy.Free).ConfigureAwait(false);
                await copy.Source.DisposeAsync().ConfigureAwait(false);
            }
            return true;
        }, added: () => change.Missing.Count);
    }

    private static void AddAtEnd(FileVersion version, int pageIndex, IReadOnlyList<FontRun> runs)
    {
        var page = Native.FPDF_LoadPage(version.Doc, pageIndex);
        if (page == 0) throw new ContentChangeException(NotSafe);
        try
        {
            foreach (var run in runs) Native.FPDFPage_InsertObject(page, NewText(version, run, new Affine(1, 0, 0, 1, 0, 0), 12, (0, 0, 0, 255)));
            Generate(version, page);
        }
        finally { Native.FPDF_ClosePage(page); }
    }

    public Task RemoveImageAsync(PageImage image, CancellationToken ct = default) =>
        ChangePageAsync(image.Page, image.Change, (_, content) => content.Remove(content.Drawings[image.Index]), () => image.Bounds, ct);

    /// <summary>Puts a picture in another place, in another size. It then lies on top of the rest of the page.</summary>
    public Task MoveImageAsync(PageImage image, PageRect to, CancellationToken ct = default)
    {
        if (to.Width < 1 || to.Height < 1) throw new ArgumentOutOfRangeException(nameof(to));
        var from = image.Bounds;
        HashSet<string> plain = [];
        return ChangePageAsync(image.Page, image.Change, (page, content) =>
        {
            var display = DisplayMatrix(page, image.Page);
            var shape = new Affine(to.Width / from.Width, 0, 0, to.Height / from.Height,
                to.X - from.X * to.Width / from.Width, to.Y - from.Y * to.Height / from.Height);
            content.MoveToEnd(content.Drawings[image.Index], image.Matrix.Then(Invert(display)).Then(shape).Then(display), plain);
        }, () => from, ct, to, prepare: async (page, _) =>
        {
            if (new ContentStream(page.Data).Drawings.Any(d => d.State.Settings.Count > 0))
                plain = await page.ReadPlainSettingsAsync(Qpdf.Shared!, _password, ct).ConfigureAwait(false);
            return false;
        });
    }

    /// <summary>From displayed points, with the top left as the start, to the page's own coordinates.</summary>
    private Affine DisplayMatrix(nint page, int pageIndex)
    {
        var (w, h) = CoordinateSpace(pageIndex);
        (double X, double Y) At(int x, int y)
        {
            Native.FPDF_DeviceToPage(page, 0, 0, w, h, 0, x, y, out var px, out var py);
            return (px, py);
        }
        var (o, r, d) = (At(0, 0), At(w, 0), At(0, h));
        double width = (double)w / CoordinateScale, height = (double)h / CoordinateScale;
        return new Affine((r.X - o.X) / width, (r.Y - o.Y) / width, (d.X - o.X) / height, (d.Y - o.Y) / height, o.X, o.Y);
    }

    private static Affine Invert(Affine m)
    {
        var det = m.A * m.D - m.B * m.C;
        if (Math.Abs(det) < 1e-12) throw new ContentChangeException(NotSafe);
        return new Affine(m.D / det, -m.B / det, -m.C / det, m.A / det, (m.C * m.F - m.D * m.E) / det, (m.B * m.E - m.A * m.F) / det);
    }

    /// <summary>Rewrites the instructions of one page, and makes sure that nothing outside the given area looks different.</summary>
    /// <param name="prepare">Can write a changed copy of the file to a path, to go on from there. Returns whether it did.</param>
    /// <param name="added">How many text operators that copy has more.</param>
    private async Task ChangePageAsync(int pageIndex, int madeAt, Action<nint, ContentStream> change, Func<PageRect> area, CancellationToken ct,
        PageRect? alsoArea = null, Func<PageInstructions, string, Task<bool>>? prepare = null, Func<int>? added = null)
    {
        if (!CanEditContent) throw new InvalidOperationException("這份 PDF 不允許修改內容。");
        var qpdf = Qpdf.Shared ?? throw new InvalidOperationException(NoTool);
        try
        {
            await RewriteAsync(pageIndex, false, async (input, output) =>
            {
                var extra = $"{output}.extra";
                try
                {
                    var page = await PageInstructions.ReadAsync(qpdf, input, _password, pageIndex, ct).ConfigureAwait(false);
                    if (prepare is not null && await prepare(page, extra).ConfigureAwait(false))
                        page = await PageInstructions.ReadAsync(qpdf, extra, _password, pageIndex, ct).ConfigureAwait(false);
                    var edit = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => Check(pageIndex, madeAt, page, added?.Invoke() ?? 0, change), ct).ConfigureAwait(false);
                    await page.WriteAsync(qpdf, output, _password, edit, ct).ConfigureAwait(false);
                }
                finally { TryDelete(extra); }
            }, before => Compare(before, pageIndex, area(), alsoArea), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidDataException or PageToolException { Error: PageToolError.Failed or PageToolError.TooMuch } or System.Text.Json.JsonException or KeyNotFoundException)
        {
            throw new ContentChangeException(NotSafe);
        }
    }

    /// <summary>Makes a change, but only when the instructions clearly belong to the objects that PDFium sees.</summary>
    private PageEdit Check(int pageIndex, int madeAt, PageInstructions instructions, int added, Action<nint, ContentStream> change) => WithPage(pageIndex, page =>
    {
        if (_changes != madeAt) throw new ContentChangeException(Outdated);
        var content = new ContentStream(instructions.Data);
        var types = ObjectsOf(page).Select(Native.FPDFPageObj_GetType).ToArray();
        if (types.Count(t => t == Native.ObjectText) + added != content.Texts.Count ||
            types.Count(t => t is Native.ObjectImage or Native.ObjectForm) != content.Drawings.Count) throw new ContentChangeException(NotSafe);
        if (added > 0)
        {
            // What was added has to be all of the last stream, which is not needed in the end.
            var last = instructions.Ends.Count > 1 ? instructions.Ends[^2] : 0;
            if (content.Texts.Count(t => t.Start >= last) != added || content.Drawings.Any(d => d.Start >= last)) throw new ContentChangeException(NotSafe);
            content.Cut(last);
        }
        change(page, content);
        return new PageEdit(content.ToParts(instructions.Ends), content.Marks);
    });

    /// <summary>Makes sure that the page looks the same as in another version, except in the given places.</summary>
    private void Compare(FileVersion before, int pageIndex, PageRect area, PageRect? alsoArea)
    {
        var after = Picture(pageIndex);
        var now = _version;
        _version = before;
        (byte[], int, int) old;
        try { old = Picture(pageIndex); }
        finally { _version = now; }
        if (DiffersOutside(pageIndex, old, after, area, alsoArea)) throw new ContentChangeException(NotSafe);
    }

    private const int PictureSize = 1200;

    private unsafe (byte[] Pixels, int Width, int Height) Picture(int pageIndex)
    {
        var size = PageSizes[pageIndex];
        var scale = PictureSize / Math.Max(size.Width, size.Height);
        var (width, height) = (Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)));
        var pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        WithPage(pageIndex, page =>
        {
            fixed (byte* p = pixels)
            {
                var bitmap = Native.FPDFBitmap_CreateEx(width, height, Native.BitmapBgrx, p, width * 4);
                Native.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF);
                Native.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, 0);
                Native.FPDFBitmap_Destroy(bitmap);
            }
            return true;
        });
        return (pixels, width, height);
    }

    private bool DiffersOutside(int pageIndex, (byte[] Pixels, int Width, int Height) a, (byte[] Pixels, int Width, int Height) b, PageRect area, PageRect? also)
    {
        const int noticeable = 60, tolerated = 4;
        var scale = a.Width / (double)PageSizes[pageIndex].Width;
        bool Inside(PageRect r, int x, int y) =>
            x >= (r.X - 2) * scale - 1 && y >= (r.Y - 2) * scale - 1 && x <= (r.X + r.Width + 2) * scale + 1 && y <= (r.Y + r.Height + 2) * scale + 1;
        var different = 0;
        for (var i = 0; i < a.Pixels.Length; i += 4)
        {
            if (Math.Abs(a.Pixels[i] - b.Pixels[i]) < noticeable && Math.Abs(a.Pixels[i + 1] - b.Pixels[i + 1]) < noticeable && Math.Abs(a.Pixels[i + 2] - b.Pixels[i + 2]) < noticeable) continue;
            var (x, y) = (i / 4 % a.Width, i / 4 / a.Width);
            if (!Inside(area, x, y) && !(also is { } second && Inside(second, x, y)) && ++different > tolerated) return true;
        }
        return false;
    }
}
