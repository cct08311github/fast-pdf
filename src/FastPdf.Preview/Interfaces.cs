using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace FastPdf.Preview;

// The Windows interfaces of a preview handler. Pointers stay plain numbers, because most of them are only passed on.

[GeneratedComInterface, Guid("00000001-0000-0000-c000-000000000046")]
internal unsafe partial interface IClassFactory
{
    [PreserveSig] int CreateInstance(nint outer, Guid* id, nint* result);
    [PreserveSig] int LockServer(int locked);
}

[GeneratedComInterface, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f")]
internal partial interface IInitializeWithStream
{
    [PreserveSig] int Initialize(nint stream, uint mode);
}

[GeneratedComInterface, Guid("fc4801a3-2ba9-11cf-a229-00aa003d7352")]
internal unsafe partial interface IObjectWithSite
{
    [PreserveSig] int SetSite(nint site);
    [PreserveSig] int GetSite(Guid* id, nint* site);
}

[GeneratedComInterface, Guid("00000114-0000-0000-c000-000000000046")]
internal unsafe partial interface IOleWindow
{
    [PreserveSig] int GetWindow(nint* window);
    [PreserveSig] int ContextSensitiveHelp(int enter);
}

[GeneratedComInterface, Guid("8895b1c6-b41f-4c1c-a562-0d564250836f")]
internal unsafe partial interface IPreviewHandler
{
    [PreserveSig] int SetWindow(nint parent, Rect* area);
    [PreserveSig] int SetRect(Rect* area);
    [PreserveSig] int DoPreview();
    [PreserveSig] int Unload();
    [PreserveSig] int SetFocus();
    [PreserveSig] int QueryFocus(nint* window);
    [PreserveSig] int TranslateAccelerator(Message* message);
}

[GeneratedComInterface, Guid("196bf9a5-b346-4ef0-aa1e-5dcdb76768b1")]
internal unsafe partial interface IPreviewHandlerVisuals
{
    [PreserveSig] int SetBackgroundColor(uint color);
    [PreserveSig] int SetFont(void* font);
    [PreserveSig] int SetTextColor(uint color);
}
