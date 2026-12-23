using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FastPdf.Engine;

public readonly record struct PageSize(float Width, float Height);

/// <summary>A rectangle in points, measured from the top left of the page as it is displayed.</summary>
public readonly record struct PageRect(double X, double Y, double Width, double Height);

/// <summary>
/// Part of a page to render. All values are pixels; the page itself is PageWidth x PageHeight after turning it
/// clockwise by <paramref name="Turns"/> quarter turns.
/// </summary>
public readonly record struct RenderArea(int PageWidth, int PageHeight, int X, int Y, int Width, int Height, int Turns = 0);

public enum OpenError { File, Format, Password, Security, TooLarge, Other }

public sealed class PdfOpenException(OpenError error, Exception? inner = null)
    : Exception($"Cannot open the PDF: {error}", inner)
{
    public OpenError Error { get; } = error;
}

/// <summary>One open PDF. Every PDFium call runs on <see cref="PdfWorker"/>.</summary>
public sealed partial class PdfDocument
{
    private const int CoordinateScale = 16;
    private const int SizesReadAtOpen = 20;
    private const int FormInfoBytes = 1024;

    /// <summary>A file can claim any page size. This limit keeps every later pixel calculation inside an int.</summary>
    private const float MaxPagePoints = 200_000;

    private readonly IByteSource _source;
    private readonly string? _password;
    private GCHandle _sourceHandle;
    private unsafe FileAccessStruct* _access;
    private unsafe void* _formInfo;
    private nint _doc;
    private nint _form;
    private bool _closed;

    /// <summary>Changes when the document is saved under another name.</summary>
    public string FilePath { get; private set; }

    public IByteSource Source => _source;
    internal string? Password => _password;
    public int PageCount { get; private set; }

    /// <summary>Pages past the first few hold the first page's size until <see cref="LoadPageSizesAsync"/> ends.</summary>
    public PageSize[] PageSizes { get; private set; } = [];

    public bool IsEncrypted { get; private set; }
    public bool IsSigned { get; private set; }
    public bool HasForm { get; private set; }
    public bool CanPrint { get; private set; }
    public bool CanPrintHighQuality { get; private set; }
    public bool CanAnnotate { get; private set; }
    public bool CanCopyText { get; private set; }
    public bool CanChangePages { get; private set; }

    /// <summary>The form uses XFA, which PDFium cannot show.</summary>
    public bool IsXfaForm { get; private set; }

    private PdfDocument(IByteSource source, string path, string? password)
    {
        _source = source;
        FilePath = path;
        _password = password;
        if (source is ChunkedFileSource file) _stamp = new FileStamp(file.Length, file.LastWriteUtc);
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
        return await OpenAsync(source, path, password).ConfigureAwait(false);
    }

    /// <summary>Opens a document that is not a file. The document closes the source, also when opening fails.</summary>
    public static Task<PdfDocument> OpenAsync(IByteSource source) => OpenAsync(source, "", null);

    private static async Task<PdfDocument> OpenAsync(IByteSource source, string path, string? password)
    {
        if (OperatingSystem.IsWindows() && source.Length > uint.MaxValue)
        {
            await source.DisposeAsync().ConfigureAwait(false);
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

        var document = new PdfDocument(source, path, password);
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
        var formType = Native.FPDF_GetFormType(_doc);
        HasForm = formType != 0;
        IsXfaForm = formType is 2 or 3;
        var permissions = (uint)Native.FPDF_GetDocPermissions(_doc).Value;
        CanPrint = (permissions & (1 << 2)) != 0;
        CanPrintHighQuality = (permissions & (1 << 11)) != 0;
        CanAnnotate = (permissions & (1 << 5)) != 0;
        CanCopyText = (permissions & (1 << 4)) != 0;
        CanChangePages = (permissions & (1 << 10 | 1 << 3)) != 0;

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
        bool forPrinter = false, bool annotations = true, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(priority, () => Render(pageIndex, area, pixels, stride, priority, forPrinter, annotations, ct), ct);

    private unsafe void Render(int pageIndex, RenderArea area, nint pixels, int stride, PdfPriority priority,
        bool forPrinter, bool annotations, CancellationToken ct)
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
                var flags = (annotations ? Native.RenderAnnot : 0) | (forPrinter ? Native.RenderPrinting : 0);
                var pause = new PauseStruct { Version = 1, NeedToPauseNow = &NeedToPause, User = GCHandle.ToIntPtr(pauseHandle) };
                var status = Native.FPDF_RenderPageBitmap_Start(bitmap, page, -area.X, -area.Y, area.PageWidth, area.PageHeight, area.Turns & 3, flags, &pause);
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
                    Native.FPDF_FFLDraw(_form, bitmap, page, -area.X, -area.Y, area.PageWidth, area.PageHeight, area.Turns & 3, flags);
            }
            finally
            {
                pauseHandle.Free();
                Native.FPDFBitmap_Destroy(bitmap);
            }
            return true;
        });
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
                ? new IOException("檔案讀不到。", e)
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
        var source = (IByteSource)GCHandle.FromIntPtr((nint)param).Target!;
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
