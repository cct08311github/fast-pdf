using System.Runtime.InteropServices;

namespace FastPdf.Engine;

[StructLayout(LayoutKind.Sequential)]
internal struct FsSizeF { public float Width, Height; }

[StructLayout(LayoutKind.Sequential)]
internal struct FsRectF { public float Left, Top, Right, Bottom; }

[StructLayout(LayoutKind.Sequential)]
internal struct FsQuad { public float X1, Y1, X2, Y2, X3, Y3, X4, Y4; }

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FileAccessStruct
{
    public CULong FileLen;
    public delegate* unmanaged[Cdecl]<void*, CULong, byte*, CULong, int> GetBlock;
    public void* Param;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FileWriteStruct
{
    public int Version;
    public delegate* unmanaged[Cdecl]<FileWriteStruct*, void*, CULong, int> WriteBlock;
    public nint User;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PauseStruct
{
    public int Version;
    public delegate* unmanaged[Cdecl]<PauseStruct*, int> NeedToPauseNow;
    public nint User;
}

/// <summary>PDFium entry points. Only call these on the <see cref="PdfWorker"/> thread.</summary>
internal static unsafe partial class Native
{
    private const string Lib = "pdfium";

    public const int RenderAnnot = 0x01, RenderPrinting = 0x800;
    public const int AnnotHighlight = 9, AnnotFlagPrint = 4;
    public const int SaveNoIncremental = 2;
    public const int BitmapBgrx = 3;
    public const int StatusToBeContinued = 1, StatusDone = 2;

    [LibraryImport(Lib)] public static partial void FPDF_InitLibrary();
    [LibraryImport(Lib)] public static partial CULong FPDF_GetLastError();
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint FPDF_LoadCustomDocument(FileAccessStruct* access, string? password);
    [LibraryImport(Lib)] public static partial void FPDF_CloseDocument(nint doc);
    [LibraryImport(Lib)] public static partial int FPDF_GetPageCount(nint doc);
    [LibraryImport(Lib)] public static partial int FPDF_GetPageSizeByIndexF(nint doc, int index, out FsSizeF size);
    [LibraryImport(Lib)] public static partial CULong FPDF_GetDocPermissions(nint doc);
    [LibraryImport(Lib)] public static partial int FPDF_GetSecurityHandlerRevision(nint doc);
    [LibraryImport(Lib)] public static partial int FPDF_GetSignatureCount(nint doc);
    [LibraryImport(Lib)] public static partial int FPDF_GetFormType(nint doc);
    [LibraryImport(Lib)] public static partial nint FPDF_LoadPage(nint doc, int index);
    [LibraryImport(Lib)] public static partial void FPDF_ClosePage(nint page);

    [LibraryImport(Lib)] public static partial nint FPDFBitmap_CreateEx(int width, int height, int format, void* scan0, int stride);
    [LibraryImport(Lib)] public static partial int FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, uint color);
    [LibraryImport(Lib)] public static partial void FPDFBitmap_Destroy(nint bitmap);
    [LibraryImport(Lib)] public static partial void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y, int w, int h, int rotate, int flags);
    [LibraryImport(Lib)] public static partial int FPDF_RenderPageBitmap_Start(nint bitmap, nint page, int x, int y, int w, int h, int rotate, int flags, PauseStruct* pause);
    [LibraryImport(Lib)] public static partial int FPDF_RenderPage_Continue(nint page, PauseStruct* pause);
    [LibraryImport(Lib)] public static partial void FPDF_RenderPage_Close(nint page);

    [LibraryImport(Lib)] public static partial nint FPDFDOC_InitFormFillEnvironment(nint doc, void* info);
    [LibraryImport(Lib)] public static partial void FPDFDOC_ExitFormFillEnvironment(nint form);
    [LibraryImport(Lib)] public static partial void FORM_OnAfterLoadPage(nint page, nint form);
    [LibraryImport(Lib)] public static partial void FORM_OnBeforeClosePage(nint page, nint form);
    [LibraryImport(Lib)] public static partial void FPDF_FFLDraw(nint form, nint bitmap, nint page, int x, int y, int w, int h, int rotate, int flags);

    [LibraryImport(Lib)] public static partial int FPDF_DeviceToPage(nint page, int x, int y, int w, int h, int rotate, int deviceX, int deviceY, out double pageX, out double pageY);
    [LibraryImport(Lib)] public static partial int FPDF_PageToDevice(nint page, int x, int y, int w, int h, int rotate, double pageX, double pageY, out int deviceX, out int deviceY);

    [LibraryImport(Lib)] public static partial nint FPDFText_LoadPage(nint page);
    [LibraryImport(Lib)] public static partial void FPDFText_ClosePage(nint text);
    [LibraryImport(Lib)] public static partial int FPDFText_CountChars(nint text);
    [LibraryImport(Lib)] public static partial int FPDFText_GetCharIndexAtPos(nint text, double x, double y, double tolX, double tolY);
    [LibraryImport(Lib)] public static partial int FPDFText_CountRects(nint text, int start, int count);
    [LibraryImport(Lib)] public static partial int FPDFText_GetRect(nint text, int index, out double left, out double top, out double right, out double bottom);

    [LibraryImport(Lib)] public static partial nint FPDFPage_CreateAnnot(nint page, int subtype);
    [LibraryImport(Lib)] public static partial int FPDFPage_GetAnnotCount(nint page);
    [LibraryImport(Lib)] public static partial void FPDFPage_CloseAnnot(nint annot);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetColor(nint annot, int type, uint r, uint g, uint b, uint a);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_AppendAttachmentPoints(nint annot, in FsQuad quad);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetRect(nint annot, in FsRectF rect);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetFlags(nint annot, int flags);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int FPDFAnnot_SetStringValue(nint annot, string key, [MarshalAs(UnmanagedType.LPWStr)] string value);

    [LibraryImport(Lib)] public static partial CULong FPDFAnnot_GetAP(nint annot, int mode, char* buffer, CULong length);
    [LibraryImport(Lib)] public static partial nint FPDFPage_GetAnnot(nint page, int index);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetSubtype(nint annot);

    [LibraryImport(Lib)] public static partial int FPDF_SaveAsCopy(nint doc, FileWriteStruct* write, uint flags);
}
