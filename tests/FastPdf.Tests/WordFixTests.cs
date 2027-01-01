using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using FastPdf.Engine;
using FastPdf.Engine.Word;
using Xunit;

namespace FastPdf.Tests;

/// <summary>What the Word export keeps, refuses and runs in the background.</summary>
public sealed class WordFixTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private static byte[] Bytes(string s) => Encoding.Latin1.GetBytes(s);

    private static async Task WithPdf(SortedDictionary<int, byte[]> objects, Func<PdfDocument, Task> check)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(path, MadeFile.Pdf(objects), TestContext.Current.CancellationToken);
            var doc = await PdfDocument.OpenAsync(path);
            try { await check(doc); }
            finally { await doc.CloseAsync(); }
        }
        finally { File.Delete(path); }
    }

    private static SortedDictionary<int, byte[]> OnePage(string content, string box = "0 0 612 792") => new()
    {
        [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
        [2] = Bytes("<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
        [3] = Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [{box}] /Resources << /Font << /F 4 0 R >> /XObject << /Im 6 0 R >> >> /Contents 5 0 R >>"),
        [4] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
        [5] = MadeFile.Stream("", Bytes(content)),
        [6] = MadeFile.Stream("/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", [0]),
    };

    private static async Task<(WordExportResult Summary, byte[] File)> Convert(PdfDocument doc)
    {
        var stream = new MemoryStream();
        var summary = await WordExport.SaveAsync(doc, [.. Enumerable.Range(0, doc.PageCount)], stream);
        return (summary, stream.ToArray());
    }

    private static XElement Part(byte[] file, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(file));
        using var stream = zip.GetEntry(name)!.Open();
        return XDocument.Load(stream).Root!;
    }

    private static string TextOf(byte[] file) => string.Concat(Part(file, "word/document.xml").Descendants(W + "t").Select(t => t.Value));

    private static XElement PropertiesOf(byte[] file, string text)
    {
        var runs = Part(file, "word/document.xml").Descendants(W + "r");
        return Assert.Single(runs, r => r.Element(W + "t")?.Value == text).Element(W + "rPr")!;
    }

    [Fact]
    public Task Text_on_a_picture_in_the_colour_of_the_fill_below_it_is_kept() => WithPdf(OnePage("""
        0.2 0.4 0.6 rg 50 400 500 300 re f
        q 200 0 0 100 80 550 cm /Im Do Q
        0.2 0.4 0.6 rg
        BT /F 14 Tf 100 600 Td (Visible on the picture) Tj ET
        BT /F 14 Tf 100 450 Td (Hidden in the fill) Tj ET
        0 g BT /F 14 Tf 100 250 Td (Ordinary body text) Tj ET
        """), async doc =>
    {
        var text = TextOf((await Convert(doc)).File);
        Assert.Contains("Visible on the picture", text);
        Assert.Contains("Ordinary body text", text);
        Assert.DoesNotContain("Hidden in the fill", text);
    });

    [Fact]
    public Task Text_on_a_shape_in_the_colour_of_the_fill_below_it_is_kept() => WithPdf(OnePage("""
        1 g 0 0 612 792 re f
        0 g 80 560 m 80 640 500 640 500 560 c 500 540 80 540 80 560 c f
        1 g BT /F 14 Tf 140 575 Td (White words on a dark rounded shape) Tj ET
        0 g BT /F 14 Tf 100 250 Td (Ordinary body text) Tj ET
        """), async doc =>
    {
        var properties = PropertiesOf((await Convert(doc)).File, "White words on a dark rounded shape");
        Assert.Equal("FFFFFF", (string?)properties.Element(W + "color")?.Attribute(W + "val"));
        Assert.Equal("000000", (string?)properties.Element(W + "shd")?.Attribute(W + "fill"));
    });

    [Theory]
    [InlineData("", "1")]
    [InlineData("1 g 0 0 612 792 re f", "1")]
    [InlineData("1 g 0 0 612 792 re f", "0.95")]
    public Task Light_text_keeps_a_dark_background_when_separated_from_a_picture(string fill, string grey) => WithPdf(OnePage($"""
        {fill}
        q 220 0 0 100 80 550 cm /Im Do Q
        {grey} g BT /F 14 Tf 100 600 Td (Caption on image) Tj ET
        0 g BT /F 14 Tf 100 250 Td (Ordinary body text) Tj ET
        """), async doc =>
    {
        var file = (await Convert(doc)).File;
        var properties = PropertiesOf(file, "Caption on image");
        Assert.Equal("000000", (string?)properties.Element(W + "shd")?.Attribute(W + "fill"));
        if (grey == "1") Assert.Equal("FFFFFF", (string?)properties.Element(W + "color")?.Attribute(W + "val"));
        Assert.Null(PropertiesOf(file, "Ordinary body text").Element(W + "shd"));
    });

    [Fact]
    public Task Adjacent_white_letters_keep_their_own_backing_colours() => WithPdf(OnePage("""
        0 0 0.4 rg 90 570 30 60 re f
        q 100 0 0 60 120 570 cm /Im Do Q
        1 g BT /F 14 Tf 100 600 Td (ABCD) Tj ET
        1 g 90 420 300 60 re f
        1 g BT /F 14 Tf 100 450 Td (White on white) Tj ET
        """), async doc =>
    {
        var file = (await Convert(doc)).File;
        Assert.Equal("ABCD", TextOf(file));
        Assert.Equal("000066", (string?)PropertiesOf(file, "AB").Element(W + "shd")?.Attribute(W + "fill"));
        Assert.Equal("000000", (string?)PropertiesOf(file, "CD").Element(W + "shd")?.Attribute(W + "fill"));
    });

    [Fact]
    public async Task A_page_that_is_too_complex_stops_the_export_instead_of_being_left_empty()
    {
        const int first = 7, depth = 12;
        var objects = OnePage("BT /F 12 Tf 72 700 Td (This page is fine) Tj ET");
        objects[2] = Bytes("<< /Type /Pages /Count 2 /Kids [3 0 R 30 0 R] >>");
        objects[30] = Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /XObject << /N {first} 0 R >> >> /Contents 31 0 R >>");
        objects[31] = MadeFile.Stream("", Bytes("/N Do"));
        for (var i = 0; i < depth; i++)
        {
            var next = i + 1 < depth ? $"/Resources << /XObject << /N {first + i + 1} 0 R >> >>" : "";
            objects[first + i] = MadeFile.Stream($"/Type /XObject /Subtype /Form /BBox [0 0 612 792] {next}", Bytes(i + 1 < depth ? "/N Do" : "0 0 10 10 re f"));
        }
        await WithPdf(objects, async doc =>
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Convert(doc));
            Assert.Contains("第 2 頁", error.Message);
            Assert.Contains("內容太多", error.Message);
        });
    }

    [Fact]
    public Task No_pages_are_refused() => WithPdf(OnePage(""), async doc =>
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WordExport.SaveAsync(doc, [], new MemoryStream()));
        Assert.Contains("沒有", error.Message);
    });

    [Fact]
    public Task A_page_larger_than_Word_allows_stops_the_export() => WithPdf(OnePage("BT /F 12 Tf 72 700 Td (Huge) Tj ET", "0 0 1700 792"), async doc =>
    {
        var stream = new MemoryStream();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WordExport.SaveAsync(doc, [0], stream));
        Assert.Contains("第 1 頁", error.Message);
        Assert.Equal(0, stream.Length);
    });

    private sealed class Screen : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => ThreadPool.QueueUserWorkItem(_ =>
        {
            var before = Current;
            SetSynchronizationContext(this);
            try { d(state); }
            finally { SetSynchronizationContext(before); }
        });
    }

    private sealed class Watched : MemoryStream, IProgress<int>
    {
        public int Reports { get; private set; }
        public bool OnScreen { get; private set; }
        private void Look() => OnScreen |= SynchronizationContext.Current is Screen;
        public void Report(int value) { Reports++; Look(); }
        public override void Write(byte[] buffer, int offset, int count) { Look(); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Look(); base.Write(buffer); }
    }

    [Fact]
    public async Task The_work_of_the_export_does_not_return_to_the_calling_context()
    {
        var doc = await PdfDocument.OpenAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "report.pdf"));
        try
        {
            var target = new Watched();
            var before = SynchronizationContext.Current;
            Task task;
            SynchronizationContext.SetSynchronizationContext(new Screen());
            try { task = WordExport.SaveAsync(doc, [.. Enumerable.Range(0, doc.PageCount)], target, target, TestContext.Current.CancellationToken); }
            finally { SynchronizationContext.SetSynchronizationContext(before); }
            await task;
            Assert.Equal(doc.PageCount, target.Reports);
            Assert.False(target.OnScreen);
        }
        finally { await doc.CloseAsync(); }
    }
}
