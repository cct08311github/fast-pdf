using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace FastPdf.Preview;

/// <summary>The object that File Explorer and Outlook talk to. All calls arrive on one thread that handles messages.</summary>
[GeneratedComClass]
[SupportedOSPlatform("windows")]
internal unsafe partial class PreviewHandler : IInitializeWithStream, IObjectWithSite, IOleWindow, IPreviewHandler, IPreviewHandlerVisuals
{
    private static readonly Guid FrameId = new("fec87aaf-35f9-447a-adb7-20234491401a");
    private const int FrameTranslateSlot = 4;

    private nint _stream, _site, _frame, _parent;
    private Rect _area;
    private uint _background = 0x00F0F0F0;
    private PreviewWindow? _window;

    public int Initialize(nint stream, uint mode)
    {
        if (stream == 0) return Win32.BadPointer;
        if (_stream != 0 || _window is not null) return Win32.AlreadyInitialized;
        Marshal.AddRef(stream);
        _stream = stream;
        return Win32.Ok;
    }

    public int SetWindow(nint parent, Rect* area) => Try(() =>
    {
        if (parent != 0) _parent = parent;
        if (area is not null) _area = *area;
        _window?.SetParent(_parent);
        _window?.Move(_area);
    });

    public int SetRect(Rect* area)
    {
        if (area is null) return Win32.BadPointer;
        return Try(() =>
        {
            _area = *area;
            _window?.Move(_area);
        });
    }

    public int DoPreview()
    {
        if (_window is not null) return Win32.Ok;
        if (_stream == 0 || _parent == 0) return Win32.Unexpected;
        return Try(() =>
        {
            var window = new PreviewWindow(_parent, _area, _background);
            _window = window;
            var stream = _stream;
            _stream = 0;
            try { window.Open(stream); }
            catch
            {
                _window = null;
                window.Close();
                throw;
            }
        });
    }

    public int Unload() => Try(() =>
    {
        ReleaseAndClear(ref _stream);
        var window = _window;
        _window = null;
        window?.Close();
    });

    public int SetFocus() => Try(() => _window?.Focus());

    public int QueryFocus(nint* window)
    {
        if (window is null) return Win32.BadPointer;
        *window = Win32.GetFocus();
        return *window == 0 ? Win32.False : Win32.Ok;
    }

    public int TranslateAccelerator(Message* message)
    {
        if (message is null) return Win32.BadPointer;
        const uint keyDown = 0x100;
        try
        {
            if (message->Id == keyDown && _window?.HandleKey((int)message->W) == true) return Win32.Ok;
        }
        catch (Exception) { return Win32.Fail; }
        return _frame == 0 ? Win32.False : ((delegate* unmanaged[Stdcall]<nint, Message*, int>)Win32.Method(_frame, FrameTranslateSlot))(_frame, message);
    }

    public int SetSite(nint site)
    {
        ReleaseAndClear(ref _frame);
        ReleaseAndClear(ref _site);
        if (site == 0) return Win32.Ok;
        Marshal.AddRef(site);
        _site = site;
        if (Marshal.QueryInterface(site, in FrameId, out var frame) == Win32.Ok) _frame = frame;
        return Win32.Ok;
    }

    public int GetSite(Guid* id, nint* site)
    {
        if (id is null || site is null) return Win32.BadPointer;
        *site = 0;
        return _site == 0 ? Win32.Fail : Marshal.QueryInterface(_site, in *id, out *site);
    }

    public int GetWindow(nint* window)
    {
        if (window is null) return Win32.BadPointer;
        *window = _window?.Handle ?? 0;
        return *window == 0 ? Win32.Fail : Win32.Ok;
    }

    public int ContextSensitiveHelp(int enter) => Win32.NotImplemented;

    public int SetBackgroundColor(uint color) => Try(() =>
    {
        _background = color;
        _window?.SetBackground(color);
    });

    public int SetFont(void* font) => Win32.Ok;
    public int SetTextColor(uint color) => Win32.Ok;

    private static void ReleaseAndClear(ref nint instance)
    {
        if (instance != 0) Marshal.Release(instance);
        instance = 0;
    }

    /// <summary>An exception must never reach the Windows process around this library.</summary>
    private static int Try(Action work)
    {
        try
        {
            work();
            return Win32.Ok;
        }
        catch (Exception e) { return e.HResult < 0 ? e.HResult : Win32.Fail; }
    }
}
