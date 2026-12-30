using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastPdf.Engine;

namespace FastPdf.App;

internal enum PrintScale { ShrinkIfNeeded, FitPaper, ActualSize }

/// <summary>What to print. Pages count from 0. The watermark only goes on the paper, with Picture when it was just chosen.</summary>
internal sealed record PrintJob(IReadOnlyList<int> Pages, PrintScale Scale, bool Annotations, WatermarkSettings? Watermark = null, WatermarkImage? Picture = null);

/// <summary>A printer chosen by the user.</summary>
internal sealed record PrintTarget(nint Dc, nint DevMode);

/// <summary>Prints pages as pictures, one horizontal strip at a time, so that memory use stays low.</summary>
[SupportedOSPlatform("windows")]
internal static partial class Printing
{
    private const int MaxDpi = 300, LowQualityDpi = 150, StripRows = 1024;
    private const int HorzRes = 8, VertRes = 10, LogPixelsX = 88, LogPixelsY = 90;
    private const int PhysicalWidth = 110, PhysicalHeight = 111, PhysicalOffsetX = 112, PhysicalOffsetY = 113;

    /// <summary>Shows the Windows print window, for the printer, copies and double-sided printing. Null when the user cancels.</summary>
    public static unsafe PrintTarget? AskUser(nint owner)
    {
        const uint returnDc = 0x100, noSelection = 0x4, noPageNumbers = 0x8, driverCopies = 0x40000;
        var dialog = new PrintDlgStruct
        {
            Size = (uint)sizeof(PrintDlgStruct), Owner = owner, Flags = returnDc | noSelection | noPageNumbers | driverCopies, Copies = 1,
        };
        if (PrintDlgW(&dialog) == 0)
        {
            var error = CommDlgExtendedError();
            return error == 0 ? null : throw new IOException($"印表機視窗無法開啟（代碼 {error}）。");
        }
        if (dialog.DevNames != 0) GlobalFree(dialog.DevNames);
        return new PrintTarget(dialog.Dc, dialog.DevMode);
    }

    /// <summary>Opens a printer by name, without a window. Used by the self-test.</summary>
    public static PrintTarget OpenByName(string printer)
    {
        var dc = CreateDCW(null, printer, null, 0);
        return dc != 0 ? new PrintTarget(dc, 0) : throw new IOException($"Printer not found: {printer}");
    }

    /// <summary>Prints and then closes the printer. <paramref name="outputFile"/> only applies to file printers.</summary>
    public static async Task PrintAsync(PdfDocument document, PrintJob job, PrintTarget target, string? outputFile,
        IProgress<int> progress, CancellationToken ct)
    {
        try
        {
            if (!document.CanPrint) throw new InvalidOperationException("這份 PDF 不允許列印。");
            await document.LoadPageSizesAsync(ct).ConfigureAwait(false);
            if (document.IsIncomplete) throw new IncompleteException(null);
            ct.ThrowIfCancellationRequested();
            // The title shows in the printer's queue, which other people can see, so it carries no file name.
            if (StartDocument(target.Dc, "FastPdf", outputFile) <= 0) throw Failed("開始列印");
            try
            {
                for (var i = 0; i < job.Pages.Count; i++)
                {
                    var page = job.Pages[i];
                    ct.ThrowIfCancellationRequested();
                    var size = document.PageSizes[page];
                    SetOrientation(target, size.Width > size.Height);
                    if (StartPage(target.Dc) <= 0) throw Failed("送出頁面");
                    await PrintPage(document, target.Dc, page, size, job, ct).ConfigureAwait(false);
                    if (document.IsIncomplete) throw new IncompleteException(null);
                    if (EndPage(target.Dc) <= 0) throw Failed("完成頁面");
                    progress.Report(i + 1);
                }
                if (EndDoc(target.Dc) <= 0) throw Failed("完成列印");
            }
            catch
            {
                AbortDoc(target.Dc);
                throw;
            }
        }
        finally
        {
            Close(target);
        }
    }

    public static void Close(PrintTarget target)
    {
        DeleteDC(target.Dc);
        if (target.DevMode != 0) GlobalFree(target.DevMode);
    }

    private static IOException Failed(string step) => new($"印表機回報錯誤：{step}失敗。");

    private static async Task PrintPage(PdfDocument document, nint dc, int page, PageSize size, PrintJob job, CancellationToken ct)
    {
        int dpiX = GetDeviceCaps(dc, LogPixelsX), dpiY = GetDeviceCaps(dc, LogPixelsY);
        int areaWidth = GetDeviceCaps(dc, HorzRes), areaHeight = GetDeviceCaps(dc, VertRes);

        var wantWidth = size.Width / 72.0 * dpiX;
        var wantHeight = size.Height / 72.0 * dpiY;
        var fit = Math.Min(areaWidth / wantWidth, areaHeight / wantHeight);
        if (job.Scale == PrintScale.ActualSize) fit = 1;
        if (job.Scale == PrintScale.ShrinkIfNeeded) fit = Math.Min(1, fit);
        // A page that is only too big because of the unprintable margins stays at real size.
        if (job.Scale == PrintScale.ShrinkIfNeeded && wantWidth <= GetDeviceCaps(dc, PhysicalWidth) + 1 && wantHeight <= GetDeviceCaps(dc, PhysicalHeight) + 1) fit = 1;
        int width = (int)Math.Round(wantWidth * fit), height = (int)Math.Round(wantHeight * fit);
        int left = (GetDeviceCaps(dc, PhysicalWidth) - width) / 2 - GetDeviceCaps(dc, PhysicalOffsetX);
        int top = (GetDeviceCaps(dc, PhysicalHeight) - height) / 2 - GetDeviceCaps(dc, PhysicalOffsetY);

        var dpi = document.CanPrintHighQuality ? MaxDpi : LowQualityDpi;
        var pixelWidth = Math.Max(1, (int)Math.Round(width * Math.Min(1.0, (double)dpi / dpiX)));
        var pixelHeight = Math.Max(1, (int)Math.Round(height * Math.Min(1.0, (double)dpi / dpiY)));
        // A page can be many metres wide.
        const int largestStrip = 1 << 28;
        if (pixelWidth > largestStrip / 4) throw new InvalidOperationException("這一頁太寬，無法用實際大小列印。請改選「放大或縮小到符合紙張」。");
        var stride = pixelWidth * 4;
        var strip = Math.Clamp(largestStrip / stride, 1, Math.Min(StripRows, pixelHeight));
        var pixels = GC.AllocateUninitializedArray<byte>(stride * strip, pinned: true);
        for (var y = 0; y < pixelHeight; y += strip)
        {
            var rows = Math.Min(strip, pixelHeight - y);
            await document.RenderAsync(page, new RenderArea(pixelWidth, pixelHeight, 0, y, pixelWidth, rows),
                Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), stride, PdfPriority.Print, forPrinter: true, job.Annotations, ct).ConfigureAwait(false);
            // Edges come from the same formula for neighbouring strips, so there is never a gap between them.
            var y1 = (int)((long)y * height / pixelHeight);
            var y2 = (int)((long)(y + rows) * height / pixelHeight);
            DrawStrip(dc, pixels, pixelWidth, rows, left, top + y1, width, y2 - y1);
        }
    }

    /// <summary>Sends a bottom-up 24-bit picture, the form that old printer drivers accept.</summary>
    private static unsafe void DrawStrip(nint dc, byte[] source, int width, int rows, int x, int y, int targetWidth, int targetHeight)
    {
        var stride = (width * 3 + 3) & ~3;
        var packed = GC.AllocateUninitializedArray<byte>(stride * rows);
        for (var row = 0; row < rows; row++)
        {
            var from = row * width * 4;
            var to = (rows - 1 - row) * stride;
            for (var i = 0; i < width; i++, from += 4, to += 3)
            {
                packed[to] = source[from];
                packed[to + 1] = source[from + 1];
                packed[to + 2] = source[from + 2];
            }
        }
        var header = new BitmapInfoHeader
        {
            Size = (uint)sizeof(BitmapInfoHeader), Width = width, Height = rows, Planes = 1, BitCount = 24,
        };
        const int halftone = 4;
        const uint copy = 0x00CC0020;
        SetStretchBltMode(dc, halftone);
        fixed (byte* p = packed)
            if (StretchDIBits(dc, x, y, targetWidth, targetHeight, 0, 0, width, rows, p, &header, 0, copy) <= 0)
                throw Failed("送出影像");
    }

    /// <summary>Turns the paper to match each page. Offsets are those of the Windows DEVMODEW structure.</summary>
    private static unsafe void SetOrientation(PrintTarget target, bool landscape)
    {
        if (target.DevMode == 0) return;
        const int fieldsOffset = 72, orientationOffset = 76;
        var mode = (byte*)GlobalLock(target.DevMode);
        if (mode == null) return;
        *(uint*)(mode + fieldsOffset) |= 1;
        *(short*)(mode + orientationOffset) = (short)(landscape ? 2 : 1);
        ResetDCW(target.Dc, mode);
        GlobalUnlock(target.DevMode);
    }

    private static unsafe int StartDocument(nint dc, string title, string? output)
    {
        fixed (char* name = title, file = output)
        {
            var info = new DocInfo { Size = sizeof(DocInfo), Name = name, Output = file };
            return StartDocW(dc, &info);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrintDlgStruct
    {
        public uint Size;
        public nint Owner, DevMode, DevNames, Dc;
        public uint Flags;
        public ushort FromPage, ToPage, MinPage, MaxPage, Copies;
        public nint Instance, CustomData, PrintHook, SetupHook, PrintTemplateName, SetupTemplateName, PrintTemplate, SetupTemplate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DocInfo { public int Size; public char* Name, Output, DataType; public uint Type; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPelsPerMeter, YPelsPerMeter; public uint ClrUsed, ClrImportant;
    }

    [LibraryImport("comdlg32")] private static unsafe partial int PrintDlgW(PrintDlgStruct* dialog);
    [LibraryImport("comdlg32")] private static partial uint CommDlgExtendedError();
    [LibraryImport("kernel32")] private static partial nint GlobalFree(nint memory);
    [LibraryImport("kernel32")] private static unsafe partial void* GlobalLock(nint memory);
    [LibraryImport("kernel32")] private static partial int GlobalUnlock(nint memory);
    [LibraryImport("gdi32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateDCW(string? driver, string device, string? port, nint mode);
    [LibraryImport("gdi32")] private static unsafe partial nint ResetDCW(nint dc, void* mode);
    [LibraryImport("gdi32")] private static partial int DeleteDC(nint dc);
    [LibraryImport("gdi32")] private static partial int GetDeviceCaps(nint dc, int index);
    [LibraryImport("gdi32")] private static unsafe partial int StartDocW(nint dc, DocInfo* info);
    [LibraryImport("gdi32")] private static partial int StartPage(nint dc);
    [LibraryImport("gdi32")] private static partial int EndPage(nint dc);
    [LibraryImport("gdi32")] private static partial int EndDoc(nint dc);
    [LibraryImport("gdi32")] private static partial int AbortDoc(nint dc);
    [LibraryImport("gdi32")] private static partial int SetStretchBltMode(nint dc, int mode);
    [LibraryImport("gdi32")] private static unsafe partial int StretchDIBits(nint dc, int x, int y, int w, int h, int sx, int sy, int sw, int sh, void* bits, BitmapInfoHeader* info, uint usage, uint rop);
}
