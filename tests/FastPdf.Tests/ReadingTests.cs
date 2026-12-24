using FastPdf.Engine;
using FastPdf.Engine.Word;
using FastPdf.Ocr;
using Xunit;

namespace FastPdf.Tests;

/// <summary>
/// Text for scanned pages, and pictures on pages. These need qpdf: set FASTPDF_TEST_QPDF to its full path. Reading also
/// needs FASTPDF_TEST_OCR with the folder of the networks.
/// </summary>
public sealed class ReadingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf 辨識").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<PdfDocument> Open(string name, string? password = null)
    {
        var tool = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(string.IsNullOrEmpty(tool), "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = new Qpdf(tool!);
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", name), path, true);
        return await PdfDocument.OpenAsync(path, password);
    }

    private static PageReader Reader()
    {
        PageReader.Folder = Environment.GetEnvironmentVariable("FASTPDF_TEST_OCR");
        Assert.SkipWhen(string.IsNullOrEmpty(PageReader.Folder), "FASTPDF_TEST_OCR is not set.");
        return new PageReader();
    }

    private async Task<PdfDocument> SaveAndReopen(PdfDocument doc, string? password = null)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
        await doc.SaveAsAsync(path, overwrite: false);
        await doc.CloseAsync();
        return await PdfDocument.OpenAsync(path, password);
    }

    private static ReadLine Line(string text, double x, double y, double size, double angle = 0) =>
        new(x, y, text.Length * size, size, angle, [.. text.Select((c, i) => new ReadCharacter(c.ToString(), i * size, (i + 1) * size))], 1);

    private static async Task<ColorPicture> Paint(PdfDocument doc, int page)
    {
        var (pixels, width, height, _) = await doc.PaintForReadingAsync(page);
        return new ColorPicture(pixels, width, height);
    }

    private static string TextOf(IReadOnlyList<ReadLine> lines) => string.Join('\n', lines.Select(l => l.Text));

    // The invisible text

    [Theory]
    [InlineData("scan-new.pdf", 0)]
    [InlineData("features.pdf", 1)] // A page that is stored turned.
    public async Task Text_is_found_where_it_was_read_but_does_not_show(string file, int page)
    {
        var doc = await Open(file);
        var before = await Paint(doc, page);
        await doc.AddReadTextAsync([(page, [Line("採購臺灣設備𠮷 A1", 100, 200, 20), Line("(\\)<>測試", 100, 260, 10)])]);
        Assert.Equal(before.Pixels, (await Paint(doc, page)).Pixels);
        Assert.True(doc.IsModified);
        doc = await SaveAndReopen(doc);
        var rects = Assert.Single((await doc.SearchPageAsync(page, "設備")).Hits).Rects;
        Assert.InRange(rects.Min(r => r.X), 178, 182);
        Assert.InRange(rects.Max(r => r.X + r.Width), 218, 222);
        Assert.All(rects, r => Assert.InRange(r.Y, 192, 208));
        Assert.All(rects, r => Assert.InRange(r.Y + r.Height, 212, 226));
        Assert.Single((await doc.SearchPageAsync(page, "𠮷")).Hits);
        Assert.Single((await doc.SearchPageAsync(page, "(\\)<>")).Hits);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Adding_text_can_be_undone()
    {
        var doc = await Open("scan-new.pdf");
        Assert.Equal([0, 1, 2], await doc.FindPagesWithoutTextAsync());
        await doc.AddReadTextAsync([(2, [Line("第三頁", 50, 50, 12)]), (0, [Line("第一頁", 50, 50, 12)])]);
        Assert.Equal([1], await doc.FindPagesWithoutTextAsync());
        Assert.Single((await doc.SearchPageAsync(0, "第一頁")).Hits);
        Assert.Single((await doc.SearchPageAsync(2, "第三頁")).Hits);
        await doc.UndoAsync();
        Assert.Equal([0, 1, 2], await doc.FindPagesWithoutTextAsync());
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Lines_of_nearly_the_same_height_get_the_same_size()
    {
        var sizes = TextLayer.Sizes([Line("這是一行內文字", 0, 0, 10), Line("這也是一行內文字", 0, 20, 11), Line("大標題的文字", 0, 40, 20), Line("短字", 0, 60, 13), Line("章", 0, 80, 60)]);
        Assert.Equal(sizes[0], sizes[1]);
        Assert.Equal(16, sizes[2], 3);
        Assert.Equal(sizes[0], sizes[3]);
        Assert.Equal(48, sizes[4], 3);
        Assert.Empty(TextLayer.Sizes([]));
        await Task.CompletedTask;
    }

    // Finding lines

    [Fact]
    public void The_smallest_box_follows_a_tilted_line()
    {
        var (sin, cos) = Math.SinCos(0.1);
        var points = new List<(int X, int Y)>();
        for (var along = 0; along <= 400; along += 2)
            for (var across = 0; across <= 30; across += 2) points.Add(((int)Math.Round(100 + along * cos - across * sin), (int)Math.Round(200 + along * sin + across * cos)));
        var box = LineFinder.SmallestBox(points);
        Assert.Equal(0.1, box.Angle, 2);
        Assert.InRange(box.Width, 397, 403);
        Assert.InRange(box.Height, 28, 33);
    }

    [Fact]
    public void Columns_are_read_one_after_the_other_and_tables_row_by_row()
    {
        static string Order(params (string Text, double X, double Y, double Width)[] lines) => string.Concat(ReadingOrder.Sort(
            [.. lines.Reverse().Select(l => new ReadLine(l.X, l.Y, l.Width, 10, 0, [new ReadCharacter(l.Text, 0, l.Width)], 1))], 0).Select(l => l.Text));
        var columns = Enumerable.Range(0, 5).SelectMany(i => new[] { ($"L{i}", 50.0, 100 + i * 15.0, 200.0), ($"R{i}", 270.0, 100 + i * 15.0, 200.0) });
        Assert.Equal("TL0L1L2L3L4R0R1R2R3R4", Order([("T", 50, 50, 420), .. columns]));
        var table = Enumerable.Range(0, 5).SelectMany(i => new[] { ($"L{i}", 50.0, 100 + i * 15.0, 60.0), ($"R{i}", 270.0, 102 + i * 15.0, 40.0), ($"E{i}", 430.0, 98 + i * 15.0, 40.0) });
        Assert.Equal("L0R0E0L1R1E1L2R2E2L3R3E3L4R4E4", Order([.. table]));
    }

    [Fact]
    public void Short_lines_follow_the_direction_of_long_ones()
    {
        static ReadBox Of(double width, double angle) => new(new Box(300, 300, width, 20, angle), []);
        var result = PageReader.Straighten([Of(900, 0.012), Of(800, 0.011), Of(60, 0), Of(60, 0.3)]);
        Assert.Equal(0.012, result[2].Box.Angle);
        Assert.Equal(0.3, result[3].Box.Angle);
        Assert.Empty(PageReader.Straighten([]));
    }

    // Reading

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_page_is_read_in_every_direction(int turns)
    {
        using var reader = Reader();
        var doc = await Open("scan-new.pdf");
        var picture = await Paint(doc, 0);
        await doc.CloseAsync();
        for (var i = 0; i < turns; i++) picture = Turn(picture);
        // The letter O and the digit 0 look the same in this font.
        var text = TextOf(reader.Read(picture)).Replace('O', '0');
        Assert.StartsWith("附件一", text);
        Assert.Contains("02 機鍵盤 數量 4 序號 P037", text.Replace('\n', ' '));
        Assert.True(text.IndexOf("P037", StringComparison.Ordinal) < text.IndexOf("P085", StringComparison.Ordinal));
    }

    private static ColorPicture Turn(ColorPicture p)
    {
        var turned = new byte[p.Pixels.Length];
        for (var y = 0; y < p.Height; y++)
            for (var x = 0; x < p.Width; x++) p.Pixels.AsSpan((y * p.Width + x) * 4, 4).CopyTo(turned.AsSpan((x * p.Height + p.Height - 1 - y) * 4));
        return new ColorPicture(turned, p.Height, p.Width);
    }

    [Fact]
    public async Task Pages_without_anything_to_read_leave_the_document_alone()
    {
        Reader().Dispose();
        var doc = await Open("scan-new.pdf");
        using var reader = Reader();
        var blank = new byte[600 * 800 * 4];
        Array.Fill(blank, (byte)255);
        Assert.Empty(reader.Read(new ColorPicture(blank, 600, 800)));
        Assert.Empty(reader.Read(new ColorPicture([.. blank.Take(4)], 1, 1)));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DocumentReader.ReadAsync(doc, [0], null, stop.Token));
        Assert.False(doc.IsModified);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_scan_that_was_read_becomes_a_Word_document_with_text()
    {
        Reader().Dispose();
        var doc = await Open("scan-new.pdf");
        var result = await DocumentReader.ReadAsync(doc, [0, 2]);
        Assert.Equal(2, result.PagesRead);
        Assert.Empty(result.Unsure);
        using var word = new MemoryStream();
        var made = await WordExport.SaveAsync(doc, [0, 1, 2], word);
        Assert.Equal([1], made.PicturePages);
        using var zip = new System.IO.Compression.ZipArchive(word);
        using var text = new StreamReader(zip.GetEntry("word/document.xml")!.Open());
        Assert.Contains("設備清冊", await text.ReadToEndAsync());
        await doc.CloseAsync();
    }

    // Pictures on pages

    private static WatermarkImage Square(byte red) => new([.. Enumerable.Range(0, 40 * 20).SelectMany(_ => new byte[] { 0, 0, red, 255 })], 40, 20);

    [Fact]
    public async Task Pictures_lie_where_they_were_put_and_can_be_moved_and_undone()
    {
        var doc = await Open("features.pdf");
        await doc.LoadPageSizesAsync();
        var before = (await doc.GetContentAsync(0)).Images.Count;
        var area = new PageRect(200, 300, 80, 40);
        // The second page is stored turned.
        await doc.PlacePicturesAsync([new PlacedPicture(0, area, Square(200)), new PlacedPicture(1, area, Square(210))]);
        for (var page = 0; page < 2; page++)
        {
            var placed = (await doc.GetContentAsync(page)).Images[^1];
            Assert.Equal(200, placed.Bounds.X, 1);
            Assert.Equal(300, placed.Bounds.Y, 1);
            Assert.Equal(80, placed.Bounds.Width, 1);
            Assert.Equal(40, placed.Bounds.Height, 1);
            var picture = await Paint(doc, page);
            var scale = picture.Width / (double)doc.PageSizes[page].Width;
            var at = ((int)(320 * scale) * picture.Width + (int)(240 * scale)) * 4;
            Assert.True(picture.Pixels[at + 2] > 190 && picture.Pixels[at] < 20);
        }
        await doc.MoveImageAsync((await doc.GetContentAsync(0)).Images[^1], new PageRect(100, 500, 80, 40));
        doc = await SaveAndReopen(doc);
        var moved = (await doc.GetContentAsync(0)).Images;
        Assert.Equal(before + 1, moved.Count);
        Assert.Contains(moved, i => Math.Abs(i.Bounds.X - 100) < 0.1 && Math.Abs(i.Bounds.Y - 500) < 0.1);
        await doc.PlacePicturesAsync([new PlacedPicture(0, area, Square(200))]);
        await doc.UndoAsync();
        Assert.Equal(before + 1, (await doc.GetContentAsync(0)).Images.Count);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Encrypted_documents_stay_encrypted_and_locked_ones_refuse()
    {
        var doc = await Open("E_enc.pdf");
        await doc.LoadPageSizesAsync();
        if (doc.CanEditContent)
        {
            await doc.PlacePicturesAsync([new PlacedPicture(0, new PageRect(10, 10, 40, 20), Square(200))]);
            await doc.AddReadTextAsync([(0, [Line("加密的頁面", 100, 100, 12)])]);
            doc = await SaveAndReopen(doc);
            Assert.True(doc.IsEncrypted);
            Assert.Single((await doc.SearchPageAsync(0, "加密的頁面")).Hits);
        }
        await doc.CloseAsync();
        var locked = await Open("locked.pdf");
        Assert.False(locked.CanEditContent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => locked.PlacePicturesAsync([new PlacedPicture(0, new PageRect(10, 10, 40, 20), Square(200))]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => locked.AddReadTextAsync([(0, [Line("文字", 100, 100, 12)])]));
        await locked.CloseAsync();
    }
}
