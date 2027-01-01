using System.Runtime.InteropServices;

namespace FastPdf.Engine;

[StructLayout(LayoutKind.Sequential)]
internal struct FsSizeF { public float Width, Height; }

[StructLayout(LayoutKind.Sequential)]
internal struct FsRectF { public float Left, Top, Right, Bottom; }

[StructLayout(LayoutKind.Sequential)]
internal struct FsPointF { public float X, Y; }

[StructLayout(LayoutKind.Sequential)]
internal struct FsMatrix { public float A, B, C, D, E, F; }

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
    public const int AnnotText = 1, AnnotLink = 2, AnnotFreeText = 3, AnnotHighlight = 9, AnnotUnderline = 10, AnnotStrikeOut = 12, AnnotStamp = 13, AnnotInk = 15, AnnotPopup = 16, AnnotWidget = 20;
    public const int AnnotFlagHidden = 2, AnnotFlagPrint = 4, AnnotFlagNoView = 32;
    public const int SaveNoIncremental = 2, SaveSubsetNewFonts = 8;
    public const int ObjectText = 1, ObjectPath = 2, ObjectImage = 3, ObjectForm = 5, ObjectShading = 4;
    public const int FontTrueType = 2, BitmapBgra = 4;
    public const int BitmapBgrx = 3;
    public const int StatusToBeContinued = 1, StatusDone = 2;

    [LibraryImport(Lib)] public static partial void FPDF_InitLibrary();
    [LibraryImport(Lib)] public static partial CULong FPDF_GetLastError();
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint FPDF_LoadCustomDocument(FileAccessStruct* access, string? password);
    [LibraryImport(Lib)] public static partial void FPDF_CloseDocument(nint doc);
    [LibraryImport(Lib)] public static partial int FPDF_GetPageCount(nint doc);
    [LibraryImport(Lib)] public static partial int FPDF_GetPageSizeByIndexF(nint doc, int index, out FsSizeF size);
    [LibraryImport(Lib)] public static partial int FPDF_GetPageBoundingBox(nint page, out FsRectF box);
    [LibraryImport(Lib)] public static partial int FPDFPage_GetCropBox(nint page, out float left, out float bottom, out float right, out float top);
    [LibraryImport(Lib)] public static partial int FPDFPage_GetTrimBox(nint page, out float left, out float bottom, out float right, out float top);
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
    [LibraryImport(Lib)] public static partial int FPDFPage_Flatten(nint page, int flag);
    [LibraryImport(Lib)] public static partial void FPDFPage_CloseAnnot(nint annot);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetColor(nint annot, int type, uint r, uint g, uint b, uint a);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_AppendAttachmentPoints(nint annot, in FsQuad quad);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_AddInkStroke(nint annot, FsPointF* points, nuint count);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetBorder(nint annot, float horizontalRadius, float verticalRadius, float width);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetRect(nint annot, in FsRectF rect);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetFlags(nint annot, int flags);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int FPDFAnnot_SetStringValue(nint annot, string key, [MarshalAs(UnmanagedType.LPWStr)] string value);

    [LibraryImport(Lib)] public static partial CULong FPDFAnnot_GetAP(nint annot, int mode, char* buffer, CULong length);
    [LibraryImport(Lib)] public static partial nint FPDFPage_GetAnnot(nint page, int index);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetSubtype(nint annot);

    [LibraryImport(Lib)] public static partial int FPDFPage_RemoveAnnot(nint page, int index);
    [LibraryImport(Lib)] public static partial int FPDFPage_GetAnnotIndex(nint page, nint annot);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint FPDFAnnot_GetLinkedAnnot(nint annot, string key);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFlags(nint annot);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int FPDFAnnot_HasKey(nint annot, string key);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetRect(nint annot, out FsRectF rect);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetColor(nint annot, int type, out uint r, out uint g, out uint b, out uint a);
    [LibraryImport(Lib)] public static partial nuint FPDFAnnot_CountAttachmentPoints(nint annot);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetAttachmentPoints(nint annot, nuint index, out FsQuad quad);
    /// <summary>In quarter turns, clockwise.</summary>
    [LibraryImport(Lib)] public static partial int FPDFPage_GetRotation(nint page);

    /// <summary>In radians, clockwise, or -1.</summary>
    [LibraryImport(Lib)] public static partial float FPDFText_GetCharAngle(nint text, int index);

    [LibraryImport(Lib)] public static partial int FPDFAnnot_SetAP(nint annot, int mode, char* value);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial CULong FPDFAnnot_GetStringValue(nint annot, string key, char* buffer, CULong bytes);

    [LibraryImport(Lib)] public static partial uint FPDFText_GetUnicode(nint text, int index);
    [LibraryImport(Lib)] public static partial int FPDFText_GetText(nint text, int start, int count, char* buffer);
    [LibraryImport(Lib)] public static partial int FPDFText_GetBoundedText(nint text, double left, double top, double right, double bottom, char* buffer, int count);
    [LibraryImport(Lib)] public static partial int FPDFText_GetCharBox(nint text, int index, out double left, out double right, out double bottom, out double top);

    [LibraryImport(Lib)] public static partial nint FPDFBookmark_GetFirstChild(nint doc, nint bookmark);
    [LibraryImport(Lib)] public static partial nint FPDFBookmark_GetNextSibling(nint doc, nint bookmark);
    [LibraryImport(Lib)] public static partial CULong FPDFBookmark_GetTitle(nint bookmark, char* buffer, CULong bytes);
    [LibraryImport(Lib)] public static partial nint FPDFBookmark_GetDest(nint doc, nint bookmark);
    [LibraryImport(Lib)] public static partial nint FPDFBookmark_GetAction(nint bookmark);
    [LibraryImport(Lib)] public static partial CULong FPDFAction_GetType(nint action);
    [LibraryImport(Lib)] public static partial nint FPDFAction_GetDest(nint doc, nint action);
    [LibraryImport(Lib)] public static partial CULong FPDFAction_GetURIPath(nint doc, nint action, byte* buffer, CULong bytes);
    [LibraryImport(Lib)] public static partial int FPDFDest_GetDestPageIndex(nint doc, nint dest);
    [LibraryImport(Lib)] public static partial int FPDFDest_GetLocationInPage(nint dest, out int hasX, out int hasY, out int hasZoom, out float x, out float y, out float zoom);
    [LibraryImport(Lib)] public static partial nint FPDFAnnot_GetLink(nint annot);
    [LibraryImport(Lib)] public static partial nint FPDFLink_GetDest(nint doc, nint link);
    [LibraryImport(Lib)] public static partial nint FPDFLink_GetAction(nint link);

    [LibraryImport(Lib)] public static partial int FPDF_SaveAsCopy(nint doc, FileWriteStruct* write, uint flags);

    [LibraryImport(Lib)] public static partial int FPDFPage_CountObjects(nint page);
    [LibraryImport(Lib)] public static partial nint FPDFPage_GetObject(nint page, int index);
    [LibraryImport(Lib)] public static partial void FPDFPage_InsertObject(nint page, nint obj);
    [LibraryImport(Lib)] public static partial int FPDFPage_RemoveObject(nint page, nint obj);
    [LibraryImport(Lib)] public static partial int FPDFPage_GenerateContent(nint page);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetType(nint obj);
    [LibraryImport(Lib)] public static partial void FPDFPageObj_Destroy(nint obj);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetMatrix(nint obj, out FsMatrix matrix);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetMatrix(nint obj, in FsMatrix matrix);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetBounds(nint obj, out float left, out float bottom, out float right, out float top);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetFillColor(nint obj, out uint r, out uint g, out uint b, out uint a);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial void FPDFPageObj_SetBlendMode(nint obj, string mode);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetStrokeColor(nint obj, uint r, uint g, uint b, uint a);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetStrokeWidth(nint obj, float width);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_SetFillColor(nint obj, uint r, uint g, uint b, uint a);
    [LibraryImport(Lib)] public static partial nint FPDFPageObj_CreateNewPath(float x, float y);
    [LibraryImport(Lib)] public static partial int FPDFPath_MoveTo(nint path, float x, float y);
    [LibraryImport(Lib)] public static partial int FPDFPath_LineTo(nint path, float x, float y);
    [LibraryImport(Lib)] public static partial int FPDFPath_Close(nint path);
    [LibraryImport(Lib)] public static partial int FPDFPath_SetDrawMode(nint path, int fill, int stroke);
    [LibraryImport(Lib)] public static partial nint FPDFPageObj_NewImageObj(nint doc);
    [LibraryImport(Lib)] public static partial int FPDFImageObj_SetBitmap(nint* pages, int count, nint image, nint bitmap);

    [LibraryImport(Lib)] public static partial int FPDFPageObj_CountMarks(nint obj);
    [LibraryImport(Lib)] public static partial nint FPDFPageObj_GetMark(nint obj, CULong index);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint FPDFPageObj_AddMark(nint obj, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int FPDFPageObjMark_SetStringParam(nint doc, nint obj, nint mark, string key, string value);
    [LibraryImport(Lib)] public static partial int FPDFPageObjMark_GetName(nint mark, char* buffer, CULong bytes, out CULong needed);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int FPDFPageObjMark_GetParamStringValue(nint mark, string key, char* buffer, CULong bytes, out CULong needed);

    [LibraryImport(Lib)] public static partial nint FPDFText_LoadFont(nint doc, byte* data, uint size, int type, int cid);
    [LibraryImport(Lib)] public static partial void FPDFFont_Close(nint font);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetGlyphWidth(nint font, uint character, float size, out float width);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetWeight(nint font);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetFlags(nint font);
    [LibraryImport(Lib)] public static partial nuint FPDFFont_GetBaseFontName(nint font, byte* buffer, nuint bytes);
    [LibraryImport(Lib)] public static partial nint FPDFPageObj_CreateTextObj(nint doc, nint font, float size);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)] public static partial int FPDFText_SetText(nint obj, string text);
    [LibraryImport(Lib)] public static partial nint FPDFTextObj_GetFont(nint obj);
    [LibraryImport(Lib)] public static partial int FPDFTextObj_GetFontSize(nint obj, out float size);
    [LibraryImport(Lib)] public static partial nint FPDFText_GetTextObject(nint text, int index);
    [LibraryImport(Lib)] public static partial int FPDFText_IsGenerated(nint text, int index);
    [LibraryImport(Lib)] public static partial int FPDFText_GetCharOrigin(nint text, int index, out double x, out double y);

    [LibraryImport(Lib)] public static partial nint FPDF_CreateNewDocument();
    [LibraryImport(Lib)] public static partial int FPDF_ImportPagesByIndex(nint target, nint source, int* pages, CULong count, int at);
    [LibraryImport(Lib)] public static partial int FPDFDoc_GetAttachmentCount(nint doc);
    [LibraryImport(Lib)] public static partial nint FPDFPage_New(nint doc, int index, double width, double height);

    [LibraryImport(Lib)] public static partial void FPDF_SetFormFieldHighlightColor(nint form, int type, CULong color);
    [LibraryImport(Lib)] public static partial void FPDF_SetFormFieldHighlightAlpha(nint form, byte alpha);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFormFieldType(nint form, nint annot);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFormFieldFlags(nint form, nint annot);
    [LibraryImport(Lib)] public static partial CULong FPDFAnnot_GetFormFieldName(nint form, nint annot, char* buffer, CULong bytes);
    [LibraryImport(Lib)] public static partial CULong FPDFAnnot_GetFormFieldValue(nint form, nint annot, char* buffer, CULong bytes);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetOptionCount(nint form, nint annot);
    [LibraryImport(Lib)] public static partial CULong FPDFAnnot_GetOptionLabel(nint form, nint annot, int index, char* buffer, CULong bytes);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_IsOptionSelected(nint form, nint annot, int index);
    [LibraryImport(Lib)] public static partial nint FPDF_NewXObjectFromPage(nint target, nint source, int page);
    [LibraryImport(Lib)] public static partial void FPDF_CloseXObject(nint xobject);
    [LibraryImport(Lib)] public static partial nint FPDF_NewFormObjectFromXObject(nint xobject);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFormControlCount(nint form, nint annot);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_IsChecked(nint form, nint annot);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonDown(nint form, nint page, int modifier, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonUp(nint form, nint page, int modifier, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_SetFocusedAnnot(nint form, nint annot);
    [LibraryImport(Lib)] public static partial int FORM_OnKeyDown(nint form, nint page, int key, int modifier);
    [LibraryImport(Lib)] public static partial int FORM_SelectAllText(nint form, nint page);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)] public static partial void FORM_ReplaceSelection(nint form, nint page, string text);
    [LibraryImport(Lib)] public static partial int FORM_SetIndexSelected(nint form, nint page, int index, int selected);
    [LibraryImport(Lib)] public static partial int FORM_ForceToKillFocus(nint form);

    [LibraryImport(Lib)] public static partial int FPDFPath_CountSegments(nint path);
    [LibraryImport(Lib)] public static partial nint FPDFPath_GetPathSegment(nint path, int index);
    [LibraryImport(Lib)] public static partial int FPDFPathSegment_GetPoint(nint segment, out float x, out float y);
    [LibraryImport(Lib)] public static partial int FPDFPathSegment_GetType(nint segment);
    [LibraryImport(Lib)] public static partial int FPDFPathSegment_GetClose(nint segment);
    [LibraryImport(Lib)] public static partial int FPDFPath_GetDrawMode(nint path, out int fill, out int stroke);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetStrokeColor(nint obj, out uint r, out uint g, out uint b, out uint a);
    [LibraryImport(Lib)] public static partial int FPDFPageObj_GetStrokeWidth(nint obj, out float width);
    [LibraryImport(Lib)] public static partial int FPDFFormObj_CountObjects(nint form);
    [LibraryImport(Lib)] public static partial nint FPDFFormObj_GetObject(nint form, CULong index);
    [LibraryImport(Lib)] public static partial int FPDFText_GetLooseCharBox(nint text, int index, out FsRectF rect);
    [LibraryImport(Lib)] public static partial int FPDFText_GetMatrix(nint text, int index, out FsMatrix matrix);
    [LibraryImport(Lib)] public static partial double FPDFText_GetFontSize(nint text, int index);
    [LibraryImport(Lib)] public static partial int FPDFFont_GetItalicAngle(nint font, out int angle);
    [LibraryImport(Lib)] public static partial nint FPDFImageObj_GetRenderedBitmap(nint doc, nint page, nint image);
    [LibraryImport(Lib)] public static partial nint FPDFBitmap_GetBuffer(nint bitmap);
    [LibraryImport(Lib)] public static partial int FPDFBitmap_GetWidth(nint bitmap);
    [LibraryImport(Lib)] public static partial int FPDFBitmap_GetHeight(nint bitmap);
    [LibraryImport(Lib)] public static partial int FPDFBitmap_GetStride(nint bitmap);
    [LibraryImport(Lib)] public static partial int FPDFBitmap_GetFormat(nint bitmap);
    [LibraryImport(Lib)] public static partial int FPDFTextObj_GetTextRenderMode(nint text);
}
