using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FastPdf.Engine;

public readonly record struct PageSize(float Width, float Height);

/// <summary>A rectangle in points, measured from the top left of the page as it is displayed.</summary>
public readonly record struct PageRect(double X, double Y, double Width, double Height);

/// <summary>A selected run of text, with one rectangle per line.</summary>
public sealed record TextRange(int Page, int Start, int Count, IReadOnlyList<PageRect> Rects);

/// <summary>Part of a page to render. All values are pixels; the page itself is PageWidth x PageHeight.</summary>
public readonly record struct RenderArea(int PageWidth, int PageHeight, int X, int Y, int Width, int Height);

public enum OpenError { File, Format, Password, Security, TooLarge, Other }

public sealed class PdfOpenException(OpenError error, Exception? inner = null)
    : Exception($"Cannot open the PDF: {error}", inner)
{
    public OpenError Error { get; } = error;
}

/// <summary>One open PDF. Every PDFium call runs on <see cref="PdfWorker"/>.</summary>
public sealed class PdfDocument
{
    private const int CoordinateScale = 16;
    private const int SizesReadAtOpen = 20;
    private const int FormInfoBytes = 1024;

    /// <summary>A file can claim any page size. This limit keeps every later pixel calculation inside an int.</summary>
    private const float MaxPagePoints = 200_000;

    private readonly ChunkedFileSource _source;
    private readonly HashSet<int> _editedPages = [];
    private readonly string? _password;
    private GCHandle _sourceHandle;
    private unsafe FileAccessStruct* _access;
    private unsafe void* _formInfo;
    private nint _doc;
    private nint _form;
    private bool _closed;

    public string FilePath => _source.FilePath;
    public ChunkedFileSource Source => _source;
    public int PageCount { get; private set; }

    /// <summary>Pages past the first few hold the first page's size until <see cref="LoadPageSizesAsync"/> ends.</summary>
    public PageSize[] PageSizes { get; private set; } = [];

    public bool IsEncrypted { get; private set; }
    public bool IsSigned { get; private set; }
    public bool HasForm { get; private set; }
    public bool CanPrint { get; private set; }
    public bool CanPrintHighQuality { get; private set; }
    public bool CanAnnotate { get; private set; }

    /// <summary>True when there are highlights that have not been saved.</summary>
    public bool IsModified { get; private set; }

    private PdfDocument(ChunkedFileSource source, string? password)
    {
        _source = source;
        _password = password;
    }

    public static async Task<PdfDocument> OpenAsync(string path, string? password = null, bool prefetch = true)
    {
        ChunkedFileSource source;
        try
        {
            // Opening a file on a slow server can block, so it never runs on the caller's thread.
            source = await Task.Run(() => new ChunkedFileSource(path, prefetch)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new PdfOpenException(OpenError.File, e);
        }
        if (OperatingSystem.IsWindows() && source.Length > uint.MaxValue)
        {
            source.Dispose();
            throw new PdfOpenException(OpenError.TooLarge);
        }

        // Fetch the start and the end of the file here, so that a slow server does not hold up the PDFium thread.
        await Task.Run(() =>
        {
            Span<byte> one = stackalloc byte[1];
            if (source.Length == 0) return;
            source.Read(0, one);
            source.Read(source.Length - 1, one);
        }).ConfigureAwait(false);

        var document = new PdfDocument(source, password);
        try
        {
            await PdfWorker.Shared.RunAsync(PdfPriority.Visible, document.Load).ConfigureAwait(false);
            return document;
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private unsafe void Load()
    {
        _sourceHandle = GCHandle.Alloc(_source);
        _access = (FileAccessStruct*)NativeMemory.AllocZeroed((nuint)sizeof(FileAccessStruct));
        _access->FileLen = new CULong((nuint)_source.Length);
        _access->GetBlock = &ReadBlock;
        _access->Param = (void*)GCHandle.ToIntPtr(_sourceHandle);

        _doc = Native.FPDF_LoadCustomDocument(_access, _password);
        if (_doc == 0)
        {
            var code = Native.FPDF_GetLastError().Value;
            Free();
            throw new PdfOpenException(_source.LastError is not null ? OpenError.File : code switch
            {
                2 => OpenError.File,
                3 => OpenError.Format,
                4 => OpenError.Password,
                5 => OpenError.Security,
                _ => OpenError.Other,
            }, _source.LastError);
        }

        PageCount = Native.FPDF_GetPageCount(_doc);
        if (PageCount <= 0)
        {
            Free();
            throw new PdfOpenException(OpenError.Format);
        }

        PageSizes = new PageSize[PageCount];
        ReadPageSizes(0, Math.Min(PageCount, SizesReadAtOpen));
        for (var i = SizesReadAtOpen; i < PageCount; i++) PageSizes[i] = PageSizes[0];

        IsEncrypted = Native.FPDF_GetSecurityHandlerRevision(_doc) >= 0;
        IsSigned = Native.FPDF_GetSignatureCount(_doc) > 0;
        HasForm = Native.FPDF_GetFormType(_doc) != 0;
        var permissions = (uint)Native.FPDF_GetDocPermissions(_doc).Value;
        CanPrint = (permissions & (1 << 2)) != 0;
        CanPrintHighQuality = (permissions & (1 << 11)) != 0;
        CanAnnotate = (permissions & (1 << 5)) != 0;

        if (HasForm)
        {
            // Version 1 with no callbacks: form fields are drawn, and nothing is ever sent to them.
            _formInfo = NativeMemory.AllocZeroed(FormInfoBytes);
            *(int*)_formInfo = 1;
            _form = Native.FPDFDOC_InitFormFillEnvironment(_doc, _formInfo);
        }
    }

    /// <summary>Reads the remaining page sizes in small steps. Returns true when any differ from the first page.</summary>
    public async Task<bool> LoadPageSizesAsync(CancellationToken ct = default)
    {
        const int step = 100;
        var changed = false;
        for (var start = SizesReadAtOpen; start < PageCount; start += step)
        {
            var from = start;
            changed |= await PdfWorker.Shared.RunAsync(PdfPriority.Background, () =>
            {
                ThrowIfClosed();
                return ReadPageSizes(from, Math.Min(PageCount, from + step));
            }, ct).ConfigureAwait(false);
        }
        return changed;
    }

    private bool ReadPageSizes(int from, int to)
    {
        var changed = false;
        for (var i = from; i < to; i++)
        {
            var ok = Native.FPDF_GetPageSizeByIndexF(_doc, i, out var size) != 0;
            PageSizes[i] = ok && float.IsFinite(size.Width) && float.IsFinite(size.Height) && size is { Width: > 0, Height: > 0 }
                ? new PageSize(Math.Clamp(size.Width, 1, MaxPagePoints), Math.Clamp(size.Height, 1, MaxPagePoints))
                : new PageSize(595, 842);
            changed |= PageSizes[i] != PageSizes[0];
        }
        return changed;
    }

    /// <summary>
    /// Renders part of a page as 32-bit BGRX into <paramref name="pixels"/>. The memory must stay valid until
    /// the returned task ends. That also holds after cancellation: the task never ends while PDFium is writing.
    /// </summary>
    public Task RenderAsync(int pageIndex, RenderArea area, nint pixels, int stride, PdfPriority priority,
        bool forPrinter = false, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(priority, () => Render(pageIndex, area, pixels, stride, priority, forPrinter, ct), ct);

    private unsafe void Render(int pageIndex, RenderArea area, nint pixels, int stride, PdfPriority priority, bool forPrinter, CancellationToken ct)
    {
        WithPage(pageIndex, page =>
        {
            if (area.Width <= 0 || area.Height <= 0 || stride < (long)area.Width * 4)
                throw new ArgumentOutOfRangeException(nameof(area));
            var bitmap = Native.FPDFBitmap_CreateEx(area.Width, area.Height, Native.BitmapBgrx, (void*)pixels, stride);
            if (bitmap == 0) throw new InvalidOperationException("PDFium could not create the bitmap.");
            var pauseHandle = GCHandle.Alloc(new PauseState(priority, ct));
            try
            {
                Native.FPDFBitmap_FillRect(bitmap, 0, 0, area.Width, area.Height, 0xFFFFFFFF);
                var flags = Native.RenderAnnot | (forPrinter ? Native.RenderPrinting : 0);
                var pause = new PauseStruct { Version = 1, NeedToPauseNow = &NeedToPause, User = GCHandle.ToIntPtr(pauseHandle) };
                var status = Native.FPDF_RenderPageBitmap_Start(bitmap, page, -area.X, -area.Y, area.PageWidth, area.PageHeight, 0, flags, &pause);
                try
                {
                    while (status == Native.StatusToBeContinued)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (PdfWorker.Shared.HasMoreUrgent(priority)) throw new YieldException();
                        status = Native.FPDF_RenderPage_Continue(page, &pause);
                    }
                }
                finally
                {
                    Native.FPDF_RenderPage_Close(page);
                }
                if (status != Native.StatusDone) throw new InvalidOperationException($"PDFium could not render page {pageIndex + 1}.");
                if (_form != 0)
                    Native.FPDF_FFLDraw(_form, bitmap, page, -area.X, -area.Y, area.PageWidth, area.PageHeight, 0, flags);
            }
            finally
            {
                pauseHandle.Free();
                Native.FPDFBitmap_Destroy(bitmap);
            }
            return true;
        });
    }

    /// <summary>Finds the text between two points. Points are in displayed page points. Null when there is no text.</summary>
    public Task<TextRange?> SelectTextAsync(int pageIndex, (double X, double Y) from, (double X, double Y) to, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithPage(pageIndex, page =>
        {
            var text = Native.FPDFText_LoadPage(page);
            if (text == 0) return null;
            try
            {
                var a = CharAt(page, text, pageIndex, from);
                var b = CharAt(page, text, pageIndex, to);
                if (a < 0 || b < 0) return null;
                var start = Math.Min(a, b);
                var count = Math.Abs(a - b) + 1;
                var rects = ReadRects(text, start, count).Select(r => ToDisplay(page, pageIndex, r)).ToArray();
                return rects.Length == 0 ? null : new TextRange(pageIndex, start, count, rects);
            }
            finally
            {
                Native.FPDFText_ClosePage(text);
            }
        }), ct);

    /// <summary>Adds a highlight that other PDF readers can show and print.</summary>
    public Task AddHighlightAsync(TextRange range, (byte R, byte G, byte B) color, string author)
    {
        if (!CanAnnotate) throw new InvalidOperationException("This PDF does not allow comments.");
        return PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => WithPage(range.Page, page =>
        {
            var text = Native.FPDFText_LoadPage(page);
            List<FsRectF> rects;
            try { rects = ReadRects(text, range.Start, range.Count); }
            finally { Native.FPDFText_ClosePage(text); }
            if (rects.Count == 0) return false;

            var annot = Native.FPDFPage_CreateAnnot(page, Native.AnnotHighlight);
            if (annot == 0) throw new InvalidOperationException("PDFium could not create the highlight.");
            try
            {
                var ok = Native.FPDFAnnot_SetColor(annot, 0, color.R, color.G, color.B, 255) != 0;
                foreach (var r in rects)
                    ok &= Native.FPDFAnnot_AppendAttachmentPoints(annot, new FsQuad
                    {
                        X1 = r.Left, Y1 = r.Top, X2 = r.Right, Y2 = r.Top,
                        X3 = r.Left, Y3 = r.Bottom, X4 = r.Right, Y4 = r.Bottom,
                    }) != 0;
                ok &= Native.FPDFAnnot_SetRect(annot, new FsRectF
                {
                    Left = rects.Min(r => r.Left), Right = rects.Max(r => r.Right),
                    Top = rects.Max(r => r.Top), Bottom = rects.Min(r => r.Bottom),
                }) != 0;
                ok &= Native.FPDFAnnot_SetFlags(annot, Native.AnnotFlagPrint) != 0;
                ok &= Native.FPDFAnnot_SetStringValue(annot, "NM", Guid.NewGuid().ToString()) != 0;
                ok &= Native.FPDFAnnot_SetStringValue(annot, "T", author) != 0;
                ok &= Native.FPDFAnnot_SetStringValue(annot, "M", DateTime.UtcNow.ToString("'D:'yyyyMMddHHmmss'Z'")) != 0;
                if (!ok) throw new InvalidOperationException("PDFium could not set up the highlight.");
            }
            finally
            {
                Native.FPDFPage_CloseAnnot(annot);
            }

            DrawOnce(page);
            _editedPages.Add(range.Page);
            IsModified = true;
            return true;
        }));
    }

    /// <summary>PDFium only writes the highlight's appearance when it first draws it; other readers need that appearance.</summary>
    private static unsafe void DrawOnce(nint page)
    {
        const int size = 16;
        var pixels = stackalloc uint[size * size];
        var bitmap = Native.FPDFBitmap_CreateEx(size, size, Native.BitmapBgrx, pixels, size * 4);
        Native.FPDF_RenderPageBitmap(bitmap, page, 0, 0, size, size, 0, Native.RenderAnnot);
        Native.FPDFBitmap_Destroy(bitmap);
    }

    /// <summary>Number of highlights on a page that carry their own appearance.</summary>
    public Task<int> CountDrawnHighlightsAsync(int pageIndex) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Background, () => CountDrawnHighlights(pageIndex));

    private unsafe int CountDrawnHighlights(int pageIndex) => WithPage(pageIndex, page =>
    {
        var found = 0;
        for (var i = 0; i < Native.FPDFPage_GetAnnotCount(page); i++)
        {
            var annot = Native.FPDFPage_GetAnnot(page, i);
            if (annot == 0) continue;
            // The length counts the two closing zero bytes, so an empty appearance is 2.
            if (Native.FPDFAnnot_GetSubtype(annot) == Native.AnnotHighlight &&
                Native.FPDFAnnot_GetAP(annot, 0, null, new CULong(0)).Value > 2) found++;
            Native.FPDFPage_CloseAnnot(annot);
        }
        return found;
    });

    /// <summary>
    /// Writes a complete new file, opens it again to check it, and only then gives it its final name.
    /// Never replaces an existing file.
    /// </summary>
    public async Task SaveCopyAsync(string path)
    {
        if (File.Exists(path)) throw new IOException("The file already exists.");
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            var expected = await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
            {
                ThrowIfClosed();
                WriteTo(temp);
                return _editedPages.ToDictionary(p => p, CountDrawnHighlights);
            }).ConfigureAwait(false);

            var check = await OpenAsync(temp, _password, prefetch: false).ConfigureAwait(false);
            try
            {
                if (check.PageCount != PageCount || check.IsEncrypted != IsEncrypted)
                    throw new IOException("The saved file does not match the original.");
                foreach (var (page, count) in expected)
                    if (await check.CountDrawnHighlightsAsync(page).ConfigureAwait(false) != count)
                        throw new IOException($"The highlights on page {page + 1} were not saved correctly.");
            }
            finally
            {
                await check.CloseAsync().ConfigureAwait(false);
            }
            File.Move(temp, path, overwrite: false);
            IsModified = false;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private unsafe void WriteTo(string path)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        var writer = new WriterState(stream);
        var handle = GCHandle.Alloc(writer);
        try
        {
            var write = new FileWriteStruct { Version = 1, WriteBlock = &WriteBlock, User = GCHandle.ToIntPtr(handle) };
            var ok = Native.FPDF_SaveAsCopy(_doc, &write, Native.SaveNoIncremental) != 0;
            if (!ok || writer.Error is not null) throw new IOException("The PDF could not be written.", writer.Error);
            stream.Flush(flushToDisk: true);
        }
        finally
        {
            handle.Free();
        }
    }

    public async Task CloseAsync()
    {
        await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
        {
            if (!_closed) Free();
        }).ConfigureAwait(false);
        await _source.DisposeAsync().ConfigureAwait(false);
    }

    private unsafe void Free()
    {
        _closed = true;
        if (_form != 0) Native.FPDFDOC_ExitFormFillEnvironment(_form);
        if (_doc != 0) Native.FPDF_CloseDocument(_doc);
        _form = _doc = 0;
        NativeMemory.Free(_formInfo);
        NativeMemory.Free(_access);
        _formInfo = null;
        _access = null;
        if (_sourceHandle.IsAllocated) _sourceHandle.Free();
    }

    private void ThrowIfClosed()
    {
        if (_closed) throw new OperationCanceledException("The document is closed.");
    }

    private T WithPage<T>(int index, Func<nint, T> work)
    {
        ThrowIfClosed();
        var page = Native.FPDF_LoadPage(_doc, index);
        if (page == 0)
            throw _source.LastError is { } e
                ? new IOException("The file could not be read.", e)
                : new InvalidOperationException($"Page {index + 1} is damaged.");
        if (_form != 0) Native.FORM_OnAfterLoadPage(page, _form);
        try
        {
            return work(page);
        }
        finally
        {
            if (_form != 0) Native.FORM_OnBeforeClosePage(page, _form);
            Native.FPDF_ClosePage(page);
        }
    }

    private (int W, int H) CoordinateSpace(int page) =>
        ((int)(PageSizes[page].Width * CoordinateScale), (int)(PageSizes[page].Height * CoordinateScale));

    private int CharAt(nint page, nint text, int pageIndex, (double X, double Y) point)
    {
        var (w, h) = CoordinateSpace(pageIndex);
        Native.FPDF_DeviceToPage(page, 0, 0, w, h, 0, (int)(point.X * CoordinateScale), (int)(point.Y * CoordinateScale), out var x, out var y);
        return Native.FPDFText_GetCharIndexAtPos(text, x, y, 12, 12);
    }

    private static List<FsRectF> ReadRects(nint text, int start, int count)
    {
        var rects = new List<FsRectF>();
        var n = Native.FPDFText_CountRects(text, start, count);
        for (var i = 0; i < n; i++)
            if (Native.FPDFText_GetRect(text, i, out var l, out var t, out var r, out var b) != 0 && r > l && t > b)
                rects.Add(new FsRectF { Left = (float)l, Top = (float)t, Right = (float)r, Bottom = (float)b });
        return rects;
    }

    private PageRect ToDisplay(nint page, int pageIndex, FsRectF r)
    {
        var (w, h) = CoordinateSpace(pageIndex);
        Native.FPDF_PageToDevice(page, 0, 0, w, h, 0, r.Left, r.Top, out var x1, out var y1);
        Native.FPDF_PageToDevice(page, 0, 0, w, h, 0, r.Right, r.Bottom, out var x2, out var y2);
        const double s = CoordinateScale;
        return new PageRect(Math.Min(x1, x2) / s, Math.Min(y1, y2) / s, Math.Abs(x2 - x1) / s, Math.Abs(y2 - y1) / s);
    }

    private sealed record PauseState(PdfPriority Priority, CancellationToken Token);

    private sealed class WriterState(Stream stream)
    {
        public Stream Stream { get; } = stream;
        public Exception? Error { get; set; }
    }

    // An exception must never cross into PDFium, so each callback turns errors into its failure value.

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int ReadBlock(void* param, CULong position, byte* buffer, CULong size)
    {
        var source = (ChunkedFileSource)GCHandle.FromIntPtr((nint)param).Target!;
        if (size.Value > int.MaxValue) return 0;
        try { return source.Read((long)position.Value, new Span<byte>(buffer, (int)size.Value)) ? 1 : 0; }
        catch (Exception) { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int WriteBlock(FileWriteStruct* self, void* data, CULong size)
    {
        var state = (WriterState)GCHandle.FromIntPtr(self->User).Target!;
        try
        {
            state.Stream.Write(new ReadOnlySpan<byte>(data, checked((int)size.Value)));
            return 1;
        }
        catch (Exception e)
        {
            state.Error = e;
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int NeedToPause(PauseStruct* self)
    {
        var state = (PauseState)GCHandle.FromIntPtr(self->User).Target!;
        return state.Token.IsCancellationRequested || PdfWorker.Shared.HasMoreUrgent(state.Priority) ? 1 : 0;
    }
}
