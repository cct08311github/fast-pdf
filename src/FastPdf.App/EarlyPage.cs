using System.Runtime.InteropServices;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>
/// The first file, opened while the window is still being created. Its first page is drawn at the size
/// it had last time, which is right unless the screen changed; then the page is simply drawn again.
/// </summary>
internal sealed class EarlyPage(PdfDocument document, RenderArea area, byte[] pixels)
{
    public PdfDocument Document { get; } = document;
    public RenderArea Area { get; } = area;
    public byte[] Pixels { get; } = pixels;

    public static (Task<PdfDocument> Document, Task<EarlyPage?> Page) Start(string path, ViewSettings? settings)
    {
        var document = PdfDocument.OpenAsync(path);
        return (document, DrawAsync(document, settings));
    }

    private static async Task<EarlyPage?> DrawAsync(Task<PdfDocument> opening, ViewSettings? settings)
    {
        if (settings is null) return null;
        try
        {
            var document = await opening.ConfigureAwait(false);
            var area = PdfView.WholePageArea(document, 0, PdfView.FitWidthZoom(document, settings.ViewWidth), settings.Scaling);
            if ((long)area.Width * area.Height > PdfView.WholePagePixels) return null;
            var pixels = GC.AllocateUninitializedArray<byte>(area.Width * area.Height * 4, pinned: true);
            await document.RenderAsync(0, area, Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), area.Width * 4,
                PdfPriority.Visible).ConfigureAwait(false);
            return new EarlyPage(document, area, pixels);
        }
        catch (Exception e) when (e is PdfOpenException or InvalidOperationException or IOException or OperationCanceledException)
        {
            // The window opens the file through the same task and reports the problem there.
            return null;
        }
    }
}
