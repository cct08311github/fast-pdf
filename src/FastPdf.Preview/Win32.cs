using System.Runtime.InteropServices;

namespace FastPdf.Preview;

[StructLayout(LayoutKind.Sequential)]
internal struct Rect
{
    public int Left, Top, Right, Bottom;
    public readonly int Width => Right - Left;
    public readonly int Height => Bottom - Top;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Message
{
    public nint Window;
    public uint Id;
    public nuint W;
    public nint L;
    public uint Time;
    public int X, Y;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WindowClass
{
    public uint Size, Style;
    public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> Procedure;
    public int ClassExtra, WindowExtra;
    public nint Instance, Icon, Cursor, Background;
    public char* Menu, Name;
    public nint SmallIcon;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaintStruct
{
    public nint Dc;
    public int Erase;
    public Rect Area;
    public int Restore, IncUpdate;
    public fixed byte Reserved[32];
}

[StructLayout(LayoutKind.Sequential)]
internal struct ScrollInfo
{
    public uint Size, Mask;
    public int Min, Max;
    public uint Page;
    public int Position, TrackPosition;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BitmapHeader
{
    public uint Size;
    public int Width, Height;
    public ushort Planes, Bits;
    public uint Compression, ImageSize;
    public int XPerMeter, YPerMeter;
    public uint Used, Important;
}

internal static unsafe partial class Win32
{
    public const int Ok = 0, False = 1, NotImplemented = unchecked((int)0x80004001), NoInterface = unchecked((int)0x80004002),
        Fail = unchecked((int)0x80004005), Unexpected = unchecked((int)0x8000FFFF), NoAggregation = unchecked((int)0x80040110),
        ClassNotAvailable = unchecked((int)0x80040111), BadPointer = unchecked((int)0x80004003), AlreadyInitialized = unchecked((int)0x800704DF);

    /// <summary>One entry of a COM object's method table.</summary>
    public static nint Method(nint instance, int slot) => (*(nint**)instance)[slot];

    [LibraryImport("kernel32")] public static partial int GetModuleHandleExW(uint flags, void* address, out nint module);
    [LibraryImport("kernel32", SetLastError = true)] public static partial uint GetModuleFileNameW(nint module, char* buffer, uint size);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] public static partial nint LoadLibraryExW(string path, nint file, uint flags);

    [LibraryImport("ole32")] public static partial int CoIncrementMTAUsage(out nint cookie);
    [LibraryImport("ole32")] public static partial int CoMarshalInterThreadInterfaceInStream(in Guid id, nint instance, out nint stream);
    [LibraryImport("ole32")] public static partial int CoGetInterfaceAndReleaseStream(nint stream, in Guid id, out nint instance);

    [LibraryImport("ole32")] public static partial int CoWaitForMultipleHandles(uint flags, uint milliseconds, uint count, ReadOnlySpan<nint> handles, out uint index);

    [LibraryImport("user32", SetLastError = true)] public static partial ushort RegisterClassExW(WindowClass* type);
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateWindowExW(uint extended, string type, string? title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] public static partial int DestroyWindow(nint window);
    [LibraryImport("user32")] public static partial nint DefWindowProcW(nint window, uint message, nuint w, nint l);
    [LibraryImport("user32")] public static partial nint SetWindowLongPtrW(nint window, int index, nint value);
    [LibraryImport("user32")] public static partial nint GetWindowLongPtrW(nint window, int index);
    [LibraryImport("user32")] public static partial int PostMessageW(nint window, uint message, nuint w, nint l);
    [LibraryImport("user32")] public static partial nint SetParent(nint window, nint parent);
    [LibraryImport("user32")] public static partial int MoveWindow(nint window, int x, int y, int width, int height, int repaint);
    [LibraryImport("user32")] public static partial int GetClientRect(nint window, out Rect area);
    [LibraryImport("user32")] public static partial int InvalidateRect(nint window, Rect* area, int erase);
    [LibraryImport("user32")] public static partial nint SetFocus(nint window);
    [LibraryImport("user32")] public static partial nint GetFocus();
    [LibraryImport("user32")] public static partial short GetKeyState(int key);
    [LibraryImport("user32")] public static partial nint LoadCursorW(nint instance, nint name);
    [LibraryImport("user32")] public static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32")] public static partial nint GetWindowDpiAwarenessContext(nint window);
    [LibraryImport("user32")] public static partial nint SetThreadDpiAwarenessContext(nint context);
    [LibraryImport("user32")] public static partial int SetScrollInfo(nint window, int bar, in ScrollInfo info, int redraw);
    [LibraryImport("user32")] public static partial int GetScrollInfo(nint window, int bar, ref ScrollInfo info);
    [LibraryImport("user32")] public static partial int SystemParametersInfoW(uint action, uint parameter, void* value, uint change);
    [LibraryImport("user32")] public static partial nint BeginPaint(nint window, out PaintStruct paint);
    [LibraryImport("user32")] public static partial int EndPaint(nint window, in PaintStruct paint);
    [LibraryImport("user32")] public static partial int FillRect(nint dc, in Rect area, nint brush);
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] public static partial int DrawTextW(nint dc, string text, int length, ref Rect area, uint format);

    [LibraryImport("gdi32")] public static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32")] public static partial nint CreateCompatibleBitmap(nint dc, int width, int height);
    [LibraryImport("gdi32")] public static partial nint SelectObject(nint dc, nint item);
    [LibraryImport("gdi32")] public static partial int DeleteObject(nint item);
    [LibraryImport("gdi32")] public static partial int DeleteDC(nint dc);
    [LibraryImport("gdi32")] public static partial int BitBlt(nint target, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);
    [LibraryImport("gdi32")] public static partial int SetStretchBltMode(nint dc, int mode);
    [LibraryImport("gdi32")] public static partial int StretchDIBits(nint dc, int x, int y, int width, int height, int sourceX, int sourceY, int sourceWidth, int sourceHeight, nint pixels, in BitmapHeader header, uint usage, uint operation);
    [LibraryImport("gdi32")] public static partial nint CreateSolidBrush(uint color);
    [LibraryImport("gdi32")] public static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport("gdi32")] public static partial int SetBkMode(nint dc, int mode);
    [LibraryImport("gdi32", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeOut, uint charSet, uint precision, uint clip, uint quality, uint pitch, string face);
}
