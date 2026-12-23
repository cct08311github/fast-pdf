using System.Runtime.InteropServices;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>
/// The first file, opened while the window is still being created. The page to show is drawn at the size
/// it had last time, which is right unless the screen changed; then the page is simply drawn again.
/// </summary>
internal sealed class EarlyPage(PdfDocument document, int page, RenderArea area, byte[] pixels)
{
    public PdfDocument Document { get; } = document;
    public int Page { get; } = page;
    public RenderArea Area { get; } = area;
    public byte[] Pixels { get; } = pixels;

    public static (Task<PdfDocument> Document, Task<EarlyPage?> Page) Start(string path, ViewSettings? settings, ViewState state)
    {
        var document = PdfDocument.OpenAsync(path);
        return (document, DrawAsync(document, settings, state));
    }

    private static async Task<EarlyPage?> DrawAsync(Task<PdfDocument> opening, ViewSettings? settings, ViewState state)
    {
        if (settings is null) return null;
        try
        {
            var document = await opening.ConfigureAwait(false);
            var page = state.Page < document.PageCount ? state.Page : 0;
            var zoom = state.Zoom > 0 ? Math.Clamp(state.Zoom, PdfView.MinZoom, PdfView.MaxZoom) : PdfView.FitWidthZoom(document, settings.ViewWidth, state.Turns);
            var area = PdfView.WholePageArea(document, page, zoom, settings.Scaling, state.Turns);
            if ((long)area.Width * area.Height > PdfView.WholePagePixels) return null;
            var pixels = GC.AllocateUninitializedArray<byte>(area.Width * area.Height * 4, pinned: true);
            await document.RenderAsync(page, area, Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), area.Width * 4,
                PdfPriority.Visible).ConfigureAwait(false);
            return new EarlyPage(document, page, area, pixels);
        }
        catch (Exception e) when (e is PdfOpenException or InvalidOperationException or IOException or OperationCanceledException)
        {
            // The window opens the file through the same task and reports the problem there.
            return null;
        }
    }
}
