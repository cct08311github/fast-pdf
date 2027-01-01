using System.Runtime.InteropServices;

namespace FastPdf.Engine;

/// <summary>A picture of 32-bit BGRA pixels, with the colors not multiplied by the alpha.</summary>
public sealed record WatermarkImage(byte[] Pixels, int Width, int Height);

/// <summary>
/// One mark on a page. X and Y are where the baseline starts, or the lower left corner of a picture, in points from the
/// page's top left. Angle turns it, in degrees against the clock. Size is the font size, or the width of a picture.
/// </summary>
public sealed record WatermarkMark(IReadOnlyList<FontRun> Text, WatermarkImage? Image, double X, double Y, double Angle, double Size, PdfColor Color, double Opacity);

public sealed partial class PdfDocument
{
    /// <summary>Adds marks to pages. Pages count from 0. The text and the pictures already there are not touched.</summary>
    /// <param name="layout">Where the marks go on a page of a certain size. Not called on the PDFium thread.</param>
    /// <param name="under">Behind the content. A scanned page then hides it.</param>
    public async Task AddWatermarkAsync(Func<PageSize, IReadOnlyList<WatermarkMark>> layout, IReadOnlyList<int> pages, bool under, CancellationToken ct = default)
    {
        if (pages.Count == 0) throw new ArgumentException("No pages.", nameof(pages));
        var qpdf = Qpdf.Shared ?? throw new InvalidOperationException(NoTool);
        await LoadPageSizesAsync(ct).ConfigureAwait(false);
        var selected = pages.Distinct().ToArray();
        var groups = selected.GroupBy(p => PageSizes[p])
            .Select(g => (Size: g.Key, Pages: g.Select(p => p + 1).Order().ToArray(), Marks: layout(g.Key))).ToArray();
        if (groups.Any(g => g.Marks.Any(m => !double.IsFinite(m.Opacity) || m.Opacity is < 0 or > 1)))
            throw new ArgumentOutOfRangeException(nameof(layout), "Invalid watermark opacity.");
        await RewriteAsync(pages[0], true, async (input, output) =>
        {
            await CheckOverlayAsync(input, selected, ct).ConfigureAwait(false);
            var marks = $"{output}.marks";
            try
            {
                await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WriteMarks(marks, groups.Select(g => (g.Size, g.Marks)).ToArray()), ct).ConfigureAwait(false);
                var lines = groups.SelectMany((g, i) => new[]
                {
                    under ? "--underlay" : "--overlay", marks, $"--to={string.Join(',', PageRanges.Join(g.Pages))}", "--from=", $"--repeat={i + 1}", "--",
                });
                await qpdf.RunAsync([input, .. lines, output], _password, ct).ConfigureAwait(false);
            }
            finally
            {
                TryDelete(marks);
            }
        }, null, ct).ConfigureAwait(false);
    }

    // qpdf positions the overlay inside the trim box. It can also move the existing artwork
    // when converting a page with a displaced origin to a form. Check only the selected pages.
    private async Task CheckOverlayAsync(string input, IEnumerable<int> selected, CancellationToken ct, List<int>? refused = null)
    {
        await CheckUnitsAsync(input, ct).ConfigureAwait(false);
        foreach (var batch in selected.Chunk(16))
            await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
            {
                foreach (var index in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    if (WithPage(index, CanOverlay)) continue;
                    if (refused is null) throw new ContentChangeException($"第 {index + 1} 頁的裁切範圍可能造成內容移位，未加上這項內容。");
                    refused.Add(index);
                }
                ThrowIfIncomplete();
            }, ct).ConfigureAwait(false);
    }

    private static bool CanOverlay(nint page)
    {
        if (Native.FPDF_GetPageBoundingBox(page, out var box) == 0 || box.Left != 0 || box.Bottom != 0) return false;
        if (Native.FPDFPage_GetCropBox(page, out var x, out var y, out var r, out var t) != 0 &&
            (x != 0 || y != 0 || r != box.Right || t != box.Top)) return false;
        return Native.FPDFPage_GetTrimBox(page, out x, out y, out r, out t) == 0 ||
            x == 0 && y == 0 && r == box.Right && t == box.Top;
    }

    /// <summary>
    /// A page of a very large drawing can count in units of several points. PDFium does not know them and qpdf does, so
    /// things would end up in the wrong place.
    /// </summary>
    /// <param name="file">Written by PDFium, which never packs the entries of a page.</param>
    private static async Task CheckUnitsAsync(string file, CancellationToken ct)
    {
        const int overlap = 40;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true);
        var buffer = new byte[1 << 20];
        for (var kept = 0; await stream.ReadAsync(buffer.AsMemory(kept), ct).ConfigureAwait(false) is > 0 and var count;)
        {
            var data = System.Text.Encoding.Latin1.GetString(buffer, 0, kept + count);
            foreach (System.Text.RegularExpressions.Match match in OwnUnit().Matches(data))
                if (match.Groups[2].Success || !double.TryParse(match.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture, out var unit) || unit != 1)
                    throw new ContentChangeException("這份文件有頁面使用特殊的長度單位（常見於大型圖面），還不能加上這項內容。");
            count += kept;
            kept = Math.Min(overlap, count);
            buffer.AsSpan(count - kept, kept).CopyTo(buffer);
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"/UserUnit\s*([0-9.+-]+)(?=[^0-9.])(\s+[0-9]+\s+R)?")]
    private static partial System.Text.RegularExpressions.Regex OwnUnit();

    /// <summary>A small file with one page for every page size.</summary>
    private static unsafe void WriteMarks(string path, (PageSize Size, IReadOnlyList<WatermarkMark> Marks)[] pages)
    {
        var version = new FileVersion(new MemorySource());
        version.Create();
        var pictures = new Dictionary<(WatermarkImage, double), nint>();
        try
        {
            for (var i = 0; i < pages.Length; i++)
            {
                var (size, marks) = pages[i];
                var page = Native.FPDFPage_New(version.Doc, i, size.Width, size.Height);
                if (page == 0) throw new InvalidOperationException("無法建立浮水印頁面。");
                try
                {
                    foreach (var mark in marks)
                    {
                        var (sin, cos) = Math.SinCos(mark.Angle * Math.PI / 180);
                        var place = new Affine(cos, sin, -sin, cos, mark.X, size.Height - mark.Y);
                        var alpha = (uint)Math.Round(mark.Opacity * 255);
                        var at = 0.0;
                        foreach (var run in mark.Text)
                        {
                            var (x, y) = place.Map(at, 0);
                            Native.FPDFPage_InsertObject(page, NewText(version, run, place with { E = x, F = y }, mark.Size, (mark.Color.R, mark.Color.G, mark.Color.B, alpha)));
                            at += run.Width * mark.Size;
                        }
                        if (mark.Image is not { } image) continue;
                        if (!pictures.TryGetValue((image, mark.Opacity), out var picture)) pictures[(image, mark.Opacity)] = picture = NewPicture(version.Doc, image, mark.Opacity);
                        var shown = Native.FPDF_NewFormObjectFromXObject(picture);
                        var scale = mark.Size / image.Width;
                        SetPictureMatrix(shown, new Affine(scale, 0, 0, scale, 0, 0).Then(place));
                        Native.FPDFPage_InsertObject(page, shown);
                    }
                    Generate(version, page);
                }
                finally
                {
                    Native.FPDF_ClosePage(page);
                }
            }
            WriteTo(version.Doc, path);
        }
        finally
        {
            foreach (var picture in pictures.Values) Native.FPDF_CloseXObject(picture);
            version.Free();
        }
    }

    /// <summary>A picture that can be shown many times while its data is in the file once. One pixel is one point.</summary>
    private static nint NewPicture(nint doc, WatermarkImage image, double opacity)
    {
        var small = new FileVersion(new MemorySource());
        small.Create();
        try
        {
            var page = Native.FPDFPage_New(small.Doc, 0, image.Width, image.Height);
            if (page == 0) throw new InvalidOperationException("無法建立圖片頁面。");
            try
            {
                Native.FPDFPage_InsertObject(page, NewImage(small.Doc, image, opacity));
                Generate(small, page);
            }
            finally { Native.FPDF_ClosePage(page); }
            var picture = Native.FPDF_NewXObjectFromPage(doc, small.Doc, 0);
            return picture != 0 ? picture : throw new InvalidOperationException("無法使用這張圖片。");
        }
        finally { small.Free(); }
    }

    private static unsafe nint NewImage(nint doc, WatermarkImage image, double opacity)
    {
        if (image.Width <= 0 || image.Height <= 0 || image.Pixels.Length < (long)image.Width * image.Height * 4) throw new ArgumentException("Bad picture.", nameof(image));
        var pixels = image.Pixels.ToArray();
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = (byte)Math.Round(pixels[i] * opacity);
        var obj = Native.FPDFPageObj_NewImageObj(doc);
        if (obj == 0) throw new InvalidOperationException("無法使用這張圖片。");
        fixed (byte* p = pixels)
        {
            var bitmap = Native.FPDFBitmap_CreateEx(image.Width, image.Height, Native.BitmapBgra, p, image.Width * 4);
            var ok = bitmap != 0 && Native.FPDFImageObj_SetBitmap(null, 0, obj, bitmap) != 0;
            if (bitmap != 0) Native.FPDFBitmap_Destroy(bitmap);
            if (!ok)
            {
                Native.FPDFPageObj_Destroy(obj);
                throw new InvalidOperationException("無法使用這張圖片。");
            }
        }
        SetPictureMatrix(obj, new Affine(image.Width, 0, 0, image.Height, 0, 0));
        return obj;
    }

    private static void SetPictureMatrix(nint obj, Affine matrix)
    {
        if (obj != 0 && Native.FPDFPageObj_SetMatrix(obj, ToNative(matrix)) != 0) return;
        if (obj != 0) Native.FPDFPageObj_Destroy(obj);
        throw new InvalidOperationException("無法放置這張圖片。");
    }
}
