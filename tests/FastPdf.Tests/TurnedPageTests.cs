using System.Runtime.InteropServices;
using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Annotations on turned pages, and undo of what the files themselves hid or left empty.</summary>
public sealed class TurnedPageTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Text(string text) => Encoding.Latin1.GetBytes(text);

    private string Write(string page, string content, params string[] more)
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Text("<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [10 0 R] /DR << /Font << /F 5 0 R >> >> /DA (/F 12 Tf 0 g) >> >>"),
            [2] = Text("<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            [3] = Text($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Resources << /Font << /F 5 0 R >> >> /Contents 4 0 R {page} >>"),
            [4] = MadeFile.Stream("", Text(content)),
            [5] = Text("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [10] = Text("null"),
        };
        for (var i = 0; i < more.Length; i++) objects[10 + i] = Text(more[i]);
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(objects));
        return path;
    }

    /// <summary>The box around everything red on the page as it is shown.</summary>
    private static async Task<(int Width, int Height, int Top, int Left)> Red(PdfDocument doc)
    {
        const int size = 400;
        var pixels = GC.AllocateArray<uint>(size * size, pinned: true);
        await doc.RenderAsync(0, new RenderArea(size, size, 0, 0, size, size), Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), size * 4, PdfPriority.Visible);
        var red = Enumerable.Range(0, pixels.Length).Where(i => (pixels[i] >> 16 & 255) > 150 && (pixels[i] >> 8 & 255) < 130 && (pixels[i] & 255) < 130).Select(i => (X: i % size, Y: i / size)).ToArray();
        Assert.NotEmpty(red);
        return (red.Max(p => p.X) - red.Min(p => p.X) + 1, red.Max(p => p.Y) - red.Min(p => p.Y) + 1, red.Min(p => p.Y), red.Min(p => p.X));
    }

    [Theory]
    [InlineData(0, "1 0 0 1 100 200")]
    [InlineData(90, "0 1 -1 0 200 100")]
    [InlineData(180, "-1 0 0 -1 300 200")]
    [InlineData(270, "0 -1 1 0 200 300")]
    public async Task Lines_follow_the_text_on_a_turned_page(int rotation, string matrix)
    {
        var path = Write($"/Rotate {rotation}", $"BT /F 24 Tf {matrix} Tm (Hanging ypq) Tj ET");
        foreach (var kind in new[] { AnnotationKind.Underline, AnnotationKind.StrikeOut })
        {
            var doc = await PdfDocument.OpenAsync(path);
            var line = Assert.Single((await doc.GetContentAsync(0)).Lines).Bounds;
            Assert.InRange(line.X, 98, 104);
            Assert.True(line.Width > 3 * line.Height);
            var range = (await doc.SelectPageAsync(0))!;
            var made = await doc.AddMarkupAsync(range, kind, new PdfColor(0, 0, 200), "test");
            await doc.SetColorAsync(made, new PdfColor(220, 0, 0));
            var saved = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
            await doc.SaveAsAsync(saved, overwrite: false);
            await doc.CloseAsync();
            doc = await PdfDocument.OpenAsync(saved);
            var (width, height, top, left) = await Red(doc);
            Assert.True(width > 100 && height <= 3, $"{kind} is {width} wide and {height} high.");
            Assert.InRange(left, 97, 104);
            if (kind == AnnotationKind.Underline) Assert.InRange(top, line.Y + line.Height * 0.75, line.Y + line.Height * 1.3);
            else Assert.InRange(top, line.Y + line.Height * 0.3, line.Y + line.Height * 0.75);
            await doc.CloseAsync();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task A_note_is_upright_on_a_turned_page(int rotation)
    {
        async Task<uint[]> Draw(int turn)
        {
            var doc = await PdfDocument.OpenAsync(Write($"/Rotate {turn}", ""));
            await doc.AddNoteAsync(0, (100, 100), "x", new PdfColor(220, 0, 0), "test");
            var pixels = GC.AllocateArray<uint>(200 * 200, pinned: true);
            await doc.RenderAsync(0, new RenderArea(4000, 4000, 1000, 1000, 200, 200), Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), 200 * 4, PdfPriority.Visible);
            await doc.CloseAsync();
            return pixels;
        }
        var (upright, turned) = (await Draw(0), await Draw(rotation));
        Assert.True(upright.Distinct().Count() > 2);
        Assert.InRange(upright.Zip(turned).Count(p => p.First != p.Second), 0, 800);
    }

    [Fact]
    public async Task A_choice_in_an_empty_list_can_be_undone()
    {
        var doc = await PdfDocument.OpenAsync(Write("/Annots [10 0 R]", "",
            "<< /Type /Annot /Subtype /Widget /FT /Ch /Ff 131072 /T (list) /Opt [(one) (two)] /Rect [100 100 200 120] /P 3 0 R /F 4 /DA (/F 12 Tf 0 g) >>"));
        async Task<FormField> Field() => Assert.Single(await doc.GetFieldsAsync(0));
        Assert.Empty((await Field()).Selected);
        await doc.SetFieldOptionsAsync(await Field(), [1]);
        Assert.Equal([1], (await Field()).Selected);
        await doc.SetFieldOptionsAsync(await Field(), [0]);
        await doc.UndoAsync();
        Assert.Equal([1], (await Field()).Selected);
        await doc.UndoAsync();
        Assert.Empty((await Field()).Selected);
        Assert.False(doc.IsModified);
        await doc.RedoAsync();
        Assert.Equal([1], (await Field()).Selected);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_reply_that_was_deleted_first_is_not_saved_after_its_note_comes_back()
    {
        var doc = await PdfDocument.OpenAsync(Write("/Annots [10 0 R 11 0 R]", "",
            "<< /Type /Annot /Subtype /Text /Rect [100 100 120 120] /P 3 0 R /F 4 /Contents (NOTE) >>",
            "<< /Type /Annot /Subtype /Text /Rect [200 100 220 120] /P 3 0 R /F 4 /IRT 10 0 R /Contents (REPLY) >>"));
        async Task<PdfAnnotation> Get(string text) => (await doc.GetItemsAsync(0)).Annotations.Single(a => a.Contents == text);
        await doc.DeleteAsync(await Get("REPLY"));
        await doc.DeleteAsync(await Get("NOTE"));
        await doc.UndoAsync();
        var file = Path.Combine(_dir, "saved.pdf");
        await doc.SaveAsAsync(file, overwrite: false);
        var saved = System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file));
        Assert.Contains("(NOTE)", saved);
        Assert.DoesNotContain("REPLY", saved);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_hidden_reply_stays_hidden_when_its_note_comes_back()
    {
        var doc = await PdfDocument.OpenAsync(Write("/Annots [10 0 R 11 0 R]", "",
            "<< /Type /Annot /Subtype /Text /Rect [100 100 120 120] /P 3 0 R /F 4 /Contents (shown) >>",
            "<< /Type /Annot /Subtype /Text /Rect [200 100 220 120] /P 3 0 R /F 2 /IRT 10 0 R /Contents (hidden) >>"));
        var note = Assert.Single((await doc.GetItemsAsync(0)).Annotations);
        await doc.DeleteAsync(note);
        Assert.Empty((await doc.GetItemsAsync(0)).Annotations);
        await doc.UndoAsync();
        Assert.Equal("shown", Assert.Single((await doc.GetItemsAsync(0)).Annotations).Contents);
        await doc.CloseAsync();
    }
}
