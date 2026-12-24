using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Lines that were drawn by hand in a meeting.</summary>
public sealed class InkTests : IDisposable
{
    private static readonly PdfColor Red = new(224, 40, 40), Blue = new(30, 100, 220);
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Copy(string name)
    {
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", name), path);
        return path;
    }

    private static InkStroke Line(PdfColor color, double x, double y, double length) => new(color, 6, [(x, y), (x + length / 2, y), (x + length, y)]);

    private static async Task<uint[]> Render(PdfDocument doc, int page)
    {
        var size = doc.PageSizes[page];
        var (w, h) = ((int)size.Width, (int)size.Height);
        var pixels = GC.AllocateArray<uint>(w * h, pinned: true);
        await doc.RenderAsync(page, new RenderArea(w, h, 0, 0, w, h), System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), w * 4, PdfPriority.Visible);
        return pixels;
    }

    private static int Reds(uint[] pixels) => pixels.Count(p => (p >> 16 & 255) > 200 && (p >> 8 & 255) < 70 && (p & 255) < 70);

    [Fact]
    public async Task Lines_are_where_they_were_drawn_and_stay_after_saving()
    {
        var doc = await PdfDocument.OpenAsync(Copy("features.pdf"));
        var before = Reds(await Render(doc, 0));
        await doc.AddInkAsync(0, [Line(Red, 100, 200, 150), Line(Red, 100, 260, 150), Line(Blue, 100, 300, 50), new InkStroke(Blue, 6, [(300, 300)])], "測試");
        var width = (int)doc.PageSizes[0].Width;
        async Task Check(PdfDocument d)
        {
            var ink = (await d.GetItemsAsync(0)).Annotations.Where(a => a.Kind == AnnotationKind.Ink).ToArray();
            Assert.Equal(2, ink.Length);
            Assert.All(ink, a => Assert.True(a is { Own: true, Author: "測試" }));
            Assert.InRange(ink[0].Bounds.X, 90, 100);
            Assert.InRange(ink[0].Bounds.Y, 190, 200);
            Assert.InRange(ink[0].Bounds.Height, 60, 76);
            var pixels = await Render(d, 0);
            foreach (var (x, y) in new[] { (120, 200), (240, 260) }) Assert.Equal(0xE02828u, pixels[y * width + x] & 0xFFFFFF);
            foreach (var (x, y) in new[] { (120, 300), (300, 300) }) Assert.Equal(0x1E64DCu, pixels[y * width + x] & 0xFFFFFF);
        }
        await Check(doc);
        await doc.SaveAsync();
        await Check(doc);
        await Check(await PdfDocument.OpenAsync(Path.Combine(_dir, "features.pdf")));

        await doc.UndoAsync();
        await doc.UndoAsync();
        Assert.Equal(before, Reds(await Render(doc, 0)));
        await doc.RedoAsync();
        Assert.True(Reds(await Render(doc, 0)) > before + 1000);
    }

    [Fact]
    public async Task A_note_on_lines_keeps_the_lines()
    {
        var doc = await PdfDocument.OpenAsync(Copy("A.pdf"));
        await doc.AddInkAsync(0, [Line(Red, 50, 60, 100)], "");
        var ink = Assert.Single((await doc.GetItemsAsync(0)).Annotations, a => a.Kind == AnnotationKind.Ink);
        var reds = Reds(await Render(doc, 0));
        await doc.SetContentsAsync(ink, "會議結論");
        Assert.Equal(reds, Reds(await Render(doc, 0)));
        await doc.DeleteAsync(ink);
        Assert.DoesNotContain((await doc.GetItemsAsync(0)).Annotations, a => a.Kind == AnnotationKind.Ink);
    }

    [Fact]
    public async Task A_dot_stays_when_its_color_changes()
    {
        var doc = await PdfDocument.OpenAsync(Copy("features.pdf"));
        await doc.AddInkAsync(0, [new InkStroke(Red, 6, [(300, 300)])], "");
        var width = (int)doc.PageSizes[0].Width;
        await doc.SetColorAsync((await doc.GetItemsAsync(0)).Annotations.Single(a => a.Kind == AnnotationKind.Ink), Blue);
        Assert.Equal(0x1E64DCu, (await Render(doc, 0))[300 * width + 300] & 0xFFFFFF);
        await doc.UndoAsync();
        Assert.Equal(0xE02828u, (await Render(doc, 0))[300 * width + 300] & 0xFFFFFF);
    }

    [Fact]
    public async Task Too_many_points_are_refused()
    {
        var doc = await PdfDocument.OpenAsync(Copy("A.pdf"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.AddInkAsync(0, [new InkStroke(Red, 2, new (double, double)[200_001])], ""));
        Assert.False(doc.IsModified);
    }
}
