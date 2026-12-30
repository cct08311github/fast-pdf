using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FastPdf.Engine;

namespace FastPdf.Preview;

/// <summary>
/// The picture inside the preview pane: all pages below each other, as wide as the pane. It uses only plain Windows
/// drawing, so that it appears quickly. Everything except loading and rendering happens on the thread of the window.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PreviewWindow
{
    private const uint Destroyed = 0x82, Size = 0x05, Paint = 0x0F, EraseBackground = 0x14, KeyDown = 0x100, HorizontalScroll = 0x114, VerticalScroll = 0x115,
        LeftButton = 0x201, Wheel = 0x20A, SidewaysWheel = 0x20E, DialogKeys = 0x87, Changed = 0x8001;
    private const int UserData = -21, Sideways = 0, Down = 1;
    private const string ClassName = "FastPdfPreview";
    private const double LargestZoom = 5;

    /// <summary>"Loading" appears only when a file takes longer than this.</summary>
    private const int PatienceMs = 400;

    private static readonly Lazy<bool> Registered = new(Register);

    private readonly Dictionary<int, PageImage> _shown = [], _coming = [];
    private readonly CancellationTokenSource _closing = new();
    private GCHandle _self;
    private uint _background;
    private volatile PdfDocument? _document;
    private volatile string? _message;
    private volatile bool _sizesChanged;
    private readonly long _started = Environment.TickCount64;
    private Task _work = Task.CompletedTask;
    private PreviewLayout? _layout;
    private int _layoutWidth;
    private int _width, _height;
    private long _top;
    private int _left;
    private double _zoom = 1;
    private int _wheelRest;
    private Task? _released;

    public nint Handle { get; private set; }

    public PreviewWindow(nint parent, Rect area, uint background)
    {
        const uint child = 0x40000000, visible = 0x10000000, clipSiblings = 0x04000000, tabStop = 0x00010000;
        _ = Registered.Value;
        _background = background;
        _self = GCHandle.Alloc(this);
        // The window has to measure in the same pixels as the pane around it.
        var before = Win32.SetThreadDpiAwarenessContext(Win32.GetWindowDpiAwarenessContext(parent));
        try
        {
            Handle = Win32.CreateWindowExW(0, ClassName, null, child | visible | clipSiblings | tabStop, area.Left, area.Top, area.Width, area.Height, parent, 0, Exports.Module, 0);
            var error = Marshal.GetLastPInvokeError();
            if (Handle == 0)
            {
                _self.Free();
                throw new System.ComponentModel.Win32Exception(error);
            }
        }
        finally
        {
            if (before != 0) Win32.SetThreadDpiAwarenessContext(before);
        }
        Win32.SetWindowLongPtrW(Handle, UserData, GCHandle.ToIntPtr(_self));
        Measure();
    }

    /// <summary>Loads the document in the background. Takes over the reference to the stream.</summary>
    public void Open(nint stream)
    {
        var streamId = new Guid("0000000c-0000-0000-c000-000000000046");
        // The stream belongs to this thread. The reading threads need their own way to reach it.
        var result = Win32.CoMarshalInterThreadInterfaceInStream(in streamId, stream, out var package);
        Marshal.Release(stream);
        Marshal.ThrowExceptionForHR(result);
        Task.Delay(PatienceMs + 50).ContinueWith(_ => Tell(), TaskScheduler.Default);
        _work = Task.Run(async () =>
        {
            try
            {
                Marshal.ThrowExceptionForHR(Win32.CoGetInterfaceAndReleaseStream(package, in streamId, out var own));
                var source = new StreamSource(own);
                if (_closing.IsCancellationRequested)
                {
                    await source.DisposeAsync().ConfigureAwait(false);
                    return;
                }
                var document = await PdfDocument.OpenAsync(source).ConfigureAwait(false);
                _document = document;
                _sizesChanged = true;
                Tell();
                var resized = await document.LoadPageSizesAsync(_closing.Token).ConfigureAwait(false);
                if (document.IsIncomplete) throw new IOException("讀取頁面大小時連線中斷。");
                if (!resized) return;
                _sizesChanged = true;
                Tell();
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                _message = (e as PdfOpenException)?.Error switch
                {
                    OpenError.Password => "這份 PDF 有密碼保護。\n請按兩下開啟檔案，再輸入密碼。",
                    OpenError.Format => "檔案不是 PDF，或內容已損壞。",
                    OpenError.Security => "這份 PDF 使用不支援的加密方式。",
                    OpenError.TooLarge => "檔案太大，不能預覽。",
                    _ => "讀不到這份 PDF。",
                };
                Tell();
            }
        });
    }

    public void SetParent(nint parent)
    {
        if (Handle != 0) Win32.SetParent(Handle, parent);
    }

    public void Move(Rect area)
    {
        if (Handle != 0) Win32.MoveWindow(Handle, area.Left, area.Top, area.Width, area.Height, 1);
    }

    public void Focus()
    {
        if (Handle != 0) Win32.SetFocus(Handle);
    }

    public void SetBackground(uint color)
    {
        _background = color;
        Redraw();
    }

    /// <summary>Removes the window and lets go of the file, so that it can be renamed or deleted right away.</summary>
    public void Close()
    {
        var handle = Handle;
        if (handle != 0) Win32.DestroyWindow(handle);
        // The stream belongs to the other program. When a read is still under way, that program only answers it after
        // this method has returned, so waiting long would only make clicking through many files slow. The file is then
        // free a moment later.
        var released = Release();
        if (released.IsCompleted) return;
        const uint dispatchCalls = 8, longestMs = 100;
        var done = ((IAsyncResult)released).AsyncWaitHandle.SafeWaitHandle;
        Win32.CoWaitForMultipleHandles(dispatchCalls, longestMs, 1, [done.DangerousGetHandle()], out _);
        GC.KeepAlive(done);
    }

    private Task Release()
    {
        if (_released is not null) return _released;
        _closing.Cancel();
        foreach (var image in _shown.Values.Concat(_coming.Values)) image.Drop();
        _shown.Clear();
        _coming.Clear();
        return _released = Task.Run(async () =>
        {
            await _work.ConfigureAwait(false);
            if (_document is { } document) await document.CloseAsync().ConfigureAwait(false);
        });
    }

    private void Tell()
    {
        // The window can disappear at any moment. Then the message is lost, which is fine.
        if (Handle is var handle and not 0) Win32.PostMessageW(handle, Changed, 0, 0);
    }

    // Position and size

    private int Scaled(int value) => (int)(value * Win32.GetDpiForWindow(Handle) / 96.0);

    private void Measure()
    {
        Win32.GetClientRect(Handle, out var area);
        _width = area.Width;
        _height = area.Height;
        Arrange();
    }

    /// <summary>Places the pages again and keeps the same spot of the document in view.</summary>
    private void Arrange()
    {
        if (_document is not { } document || _width <= 0 || _height <= 0) return;
        var (page, part) = (0, 0.0);
        if (_layout is { } old)
        {
            page = old.PageAt(_top);
            part = (double)(_top - old.Top(page)) / old.PageHeight(page);
        }
        var middle = _layout is null ? 0.5 : (_left + _layoutWidth / 2.0) / Math.Max(1, _layout.Width);
        var first = _layout is null;
        _layout = new PreviewLayout(document.PageSizes, _width, _zoom, Scaled(10), Scaled(10));
        _layoutWidth = _width;
        _top = first ? 0 : _layout.Top(page) + (long)(part * _layout.PageHeight(page));
        _left = (int)(middle * _layout.Width - _width / 2.0);
        ShowBars();
        Redraw();
    }

    private unsafe void ShowBars()
    {
        if (_layout is not { } layout) return;
        const uint range = 1, page = 2, position = 4, always = 8;
        _top = Math.Clamp(_top, 0, Math.Max(0, layout.Height - _height));
        _left = Math.Clamp(_left, 0, Math.Max(0, layout.Width - _width));
        var unit = Unit(layout);
        // The bar on the right always stays. If it came and went, the pages would change their width and bring it back.
        var down = new ScrollInfo { Size = (uint)sizeof(ScrollInfo), Mask = range | page | position | always, Max = (int)(layout.Height / unit), Page = (uint)(_height / unit) + 1, Position = (int)(_top / unit) };
        Win32.SetScrollInfo(Handle, Down, in down, 1);
        // The first call can change the size of the window, which places the pages again.
        layout = _layout;
        var sideways = new ScrollInfo { Size = (uint)sizeof(ScrollInfo), Mask = range | page | position, Max = layout.Width - 1, Page = (uint)_width, Position = _left };
        Win32.SetScrollInfo(Handle, Sideways, in sideways, 1);
    }

    /// <summary>Scroll bars count to two billion at most. Very long documents move in larger steps.</summary>
    private static long Unit(PreviewLayout layout) => layout.Height / 1_000_000_000 + 1;

    private void ScrollTo(long top, int left)
    {
        if (_layout is null) return;
        var before = (_top, _left);
        (_top, _left) = (top, left);
        ShowBars();
        if (before != (_top, _left)) Redraw();
    }

    private void ZoomTo(double zoom)
    {
        zoom = Math.Clamp(zoom, 1, LargestZoom);
        if (zoom == _zoom) return;
        _zoom = zoom;
        Arrange();
    }

    public bool HandleKey(int key)
    {
        var line = Scaled(48);
        var control = Win32.GetKeyState(0x11) < 0;
        switch (key)
        {
            case 0x26: ScrollTo(_top - line, _left); return true;
            case 0x28: ScrollTo(_top + line, _left); return true;
            case 0x25 when _zoom > 1: ScrollTo(_top, _left - line); return true;
            case 0x27 when _zoom > 1: ScrollTo(_top, _left + line); return true;
            case 0x21: ScrollTo(_top - _height + line, _left); return true;
            case 0x22 or 0x20: ScrollTo(_top + _height - line, _left); return true;
            case 0x24: ScrollTo(0, _left); return true;
            case 0x23: ScrollTo(long.MaxValue, _left); return true;
            case 0x6B or 0xBB when control: ZoomTo(_zoom * 1.25); return true;
            case 0x6D or 0xBD when control: ZoomTo(_zoom / 1.25); return true;
            case 0x30 or 0x60 when control: ZoomTo(1); return true;
            default: return false;
        }
    }

    private unsafe void OnWheel(nuint w)
    {
        const int control = 8, notch = 120;
        var turn = (short)(w >> 16);
        if (((int)w & control) != 0)
        {
            ZoomTo(_zoom * Math.Pow(1.2, turn / (double)notch));
            return;
        }
        uint lines = 3;
        Win32.SystemParametersInfoW(0x68, 0, &lines, 0);
        var distance = lines > 100 ? _height : (int)lines * Scaled(32);
        // Touchpads send many small turns.
        _wheelRest += turn * distance;
        var move = _wheelRest / notch;
        _wheelRest -= move * notch;
        ScrollTo(_top - move, _left);
    }

    private unsafe void OnBar(int bar, int action)
    {
        if (_layout is not { } layout) return;
        var line = Scaled(48);
        long now = bar == Down ? _top : _left, view = bar == Down ? _height : _width;
        switch (action)
        {
            case 0: now -= line; break;
            case 1: now += line; break;
            case 2: now -= view - line; break;
            case 3: now += view - line; break;
            case 4 or 5:
                var info = new ScrollInfo { Size = (uint)sizeof(ScrollInfo), Mask = 0x10 };
                Win32.GetScrollInfo(Handle, bar, ref info);
                now = info.TrackPosition * (bar == Down ? Unit(layout) : 1);
                break;
            case 6: now = 0; break;
            case 7: now = bar == Down ? layout.Height : layout.Width; break;
            default: return;
        }
        if (bar == Down) ScrollTo(now, _left);
        else ScrollTo(_top, (int)now);
    }

    // Drawing

    private unsafe void Redraw()
    {
        if (Handle != 0) Win32.InvalidateRect(Handle, null, 0);
    }

    private void OnChanged()
    {
        if (_sizesChanged)
        {
            _sizesChanged = false;
            Arrange();
        }
        foreach (var (page, image) in _coming.Where(c => c.Value.IsFinished).ToArray())
        {
            _coming.Remove(page);
            if (_shown.Remove(page, out var old)) old.Drop();
            _shown[page] = image;
        }
        Redraw();
    }

    private void OnPaint()
    {
        var dc = Win32.BeginPaint(Handle, out var paint);
        try
        {
            if (dc == 0 || _width <= 0 || _height <= 0) return;
            // Drawing into a picture first avoids flicker.
            var memory = Win32.CreateCompatibleDC(dc);
            var picture = Win32.CreateCompatibleBitmap(dc, _width, _height);
            var before = Win32.SelectObject(memory, picture);
            try
            {
                if (memory == 0 || picture == 0) return;
                Draw(memory);
                const uint copy = 0x00CC0020;
                Win32.BitBlt(dc, 0, 0, _width, _height, memory, 0, 0, copy);
            }
            finally
            {
                Win32.SelectObject(memory, before);
                Win32.DeleteObject(picture);
                Win32.DeleteDC(memory);
            }
        }
        finally { Win32.EndPaint(Handle, in paint); }
    }

    private unsafe void Draw(nint dc)
    {
        const uint white = 0xFFFFFF, center = 0x1, wordBreak = 0x10;
        Fill(dc, new Rect { Right = _width, Bottom = _height }, _background);
        if (_message is not null || _layout is not { } layout || _document is not { } document)
        {
            var text = _message ?? (Environment.TickCount64 - _started > PatienceMs ? "載入中…" : null);
            if (text is null) return;
            var margin = Scaled(24);
            var area = new Rect { Left = margin, Top = _height / 3, Right = _width - margin, Bottom = _height };
            Write(dc, text, ref area, center | wordBreak, Light(_background) ? 0x00404040u : 0x00E0E0E0u);
            return;
        }

        const int halftone = 4;
        Win32.SetStretchBltMode(dc, halftone);
        var first = layout.PageAt(_top);
        var last = first;
        for (var page = first; page < layout.PageCount && layout.Top(page) < _top + _height; page++)
        {
            last = page;
            int width = layout.PageWidth(page), height = layout.PageHeight(page);
            int x = (Math.Max(layout.Width, _width) - width) / 2 - _left, y = (int)(layout.Top(page) - _top);
            // A thin line, because the pane is often as white as the page.
            Fill(dc, new Rect { Left = x - 1, Top = y - 1, Right = x + width + 1, Bottom = y + height + 1 }, 0x00C8C8C8);
            if (_shown.GetValueOrDefault(page) is { Failed: false } image)
            {
                const uint copy = 0x00CC0020;
                var header = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = image.Width, Height = -image.Height, Planes = 1, Bits = 32 };
                Win32.StretchDIBits(dc, x, y, width, height, 0, 0, image.Width, image.Height, image.Pixels, in header, 0, copy);
            }
            else
            {
                var area = new Rect { Left = x, Top = y, Right = x + width, Bottom = y + height };
                Fill(dc, area, white);
                area.Top = Math.Max(0, y) + Scaled(24);
                if (_shown.ContainsKey(page)) Write(dc, "這一頁無法顯示。", ref area, center, 0x00404040);
            }
        }
        Want(document, layout, first, last);
        DrawPageNumber(dc, layout);
    }

    private void DrawPageNumber(nint dc, PreviewLayout layout)
    {
        if (layout.PageCount < 2) return;
        var text = $"{layout.PageAt(_top + _height / 2) + 1} / {layout.PageCount}";
        int width = Scaled(16 + 8 * text.Length), height = Scaled(24), away = Scaled(10);
        var area = new Rect { Left = _width - width - away, Top = _height - height - away, Right = _width - away, Bottom = _height - away };
        Fill(dc, area, 0x00383838);
        const uint middle = 0x1 | 0x4 | 0x20;
        Write(dc, text, ref area, middle, 0x00FFFFFF);
    }

    private static bool Light(uint color) => (color & 0xFF) + (color >> 8 & 0xFF) + (color >> 16 & 0xFF) > 384;

    private static void Fill(nint dc, Rect area, uint color)
    {
        var brush = Win32.CreateSolidBrush(color);
        Win32.FillRect(dc, in area, brush);
        Win32.DeleteObject(brush);
    }

    private void Write(nint dc, string text, ref Rect area, uint format, uint color)
    {
        const int transparent = 1;
        const uint noPrefix = 0x800, defaultCharacters = 1, clear = 5;
        var font = Win32.CreateFontW(-Scaled(14), 0, 0, 0, 400, 0, 0, 0, defaultCharacters, 0, 0, clear, 0, "Microsoft JhengHei UI");
        var before = Win32.SelectObject(dc, font);
        Win32.SetBkMode(dc, transparent);
        Win32.SetTextColor(dc, color);
        Win32.DrawTextW(dc, text, text.Length, ref area, format | noPrefix);
        Win32.SelectObject(dc, before);
        Win32.DeleteObject(font);
    }

    /// <summary>Asks for the pages in view and their neighbours, and forgets the pages further away.</summary>
    private void Want(PdfDocument document, PreviewLayout layout, int first, int last)
    {
        int from = Math.Max(0, first - 1), to = Math.Min(layout.PageCount - 1, last + 1);
        foreach (var images in new[] { _shown, _coming })
            foreach (var page in images.Keys.Where(p => p < from || p > to).ToArray())
            {
                if (images.Remove(page, out var old)) old.Drop();
            }
        for (var page = from; page <= to; page++)
        {
            var size = layout.DrawSize(page);
            if (_shown.GetValueOrDefault(page)?.Has(size) == true) continue;
            if (_coming.TryGetValue(page, out var coming))
            {
                if (coming.Has(size)) continue;
                _coming.Remove(page);
                coming.Drop();
            }
            _coming[page] = new PageImage(document, page, size, page >= first && page <= last ? PdfPriority.Visible : PdfPriority.Neighbor, Tell);
        }
    }

    // Messages

    private static unsafe bool Register()
    {
        const uint wholeRedraw = 0x3, doubleClicks = 0x8;
        const nint arrow = 32512;
        fixed (char* name = ClassName)
        {
            var type = new WindowClass
            {
                Size = (uint)sizeof(WindowClass), Style = wholeRedraw | doubleClicks, Procedure = &Procedure,
                Instance = Exports.Module, Cursor = Win32.LoadCursorW(0, arrow), Name = name,
            };
            if (Win32.RegisterClassExW(&type) == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint Procedure(nint handle, uint message, nuint w, nint l)
    {
        try
        {
            var data = Win32.GetWindowLongPtrW(handle, UserData);
            if (data != 0 && GCHandle.FromIntPtr(data).Target is PreviewWindow window && window.Receive(message, w, l) is { } answer) return answer;
        }
        catch (Exception) { /* Nothing may leave this method: the process around it belongs to Windows. */ }
        return Win32.DefWindowProcW(handle, message, w, l);
    }

    private nint? Receive(uint message, nuint w, nint l)
    {
        switch (message)
        {
            case Paint: OnPaint(); return 0;
            case EraseBackground: return 1;
            case Size: Measure(); return 0;
            case Changed: OnChanged(); return 0;
            case Wheel: OnWheel(w); return 0;
            case SidewaysWheel: ScrollTo(_top, _left + (short)(w >> 16) * Scaled(48) / 120); return 0;
            case VerticalScroll: OnBar(Down, (int)(w & 0xFFFF)); return 0;
            case HorizontalScroll: OnBar(Sideways, (int)(w & 0xFFFF)); return 0;
            case LeftButton: Focus(); return 0;
            case KeyDown: return HandleKey((int)w) ? 0 : null;
            case DialogKeys: return 1;
            case Destroyed:
                Win32.SetWindowLongPtrW(Handle, UserData, 0);
                Handle = 0;
                _self.Free();
                _ = Release();
                return null;
            default: return null;
        }
    }
}

/// <summary>One page as a picture. The memory is freed when it is dropped and PDFium has stopped writing.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class PageImage
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _render;
    private int _dropped;

    public int Width { get; }
    public int Height { get; }
    public nint Pixels { get; }
    public bool IsFinished => _render.IsCompleted;
    public bool Failed => !_render.IsCompletedSuccessfully;

    public PageImage(PdfDocument document, int page, (int Width, int Height) size, PdfPriority priority, Action finished)
    {
        (Width, Height) = size;
        Pixels = (nint)NativeMemory.Alloc(checked((nuint)Width * (nuint)Height * 4));
        try
        {
            _render = document.RenderAsync(page, new RenderArea(Width, Height, 0, 0, Width, Height), Pixels, checked(Width * 4), priority, ct: _stop.Token);
        }
        catch
        {
            NativeMemory.Free((void*)Pixels);
            _stop.Dispose();
            throw;
        }
        try { _render.ContinueWith(_ => finished(), _stop.Token, TaskContinuationOptions.None, TaskScheduler.Default); }
        catch { Drop(); throw; }
    }

    public bool Has((int Width, int Height) size) => size == (Width, Height);

    public void Drop()
    {
        if (Interlocked.Exchange(ref _dropped, 1) != 0) return;
        try { _stop.Cancel(); }
        finally
        {
            _render.ContinueWith(render =>
            {
                _ = render.Exception;
                NativeMemory.Free((void*)Pixels);
                _stop.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
