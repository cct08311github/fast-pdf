using System.Runtime.InteropServices;
using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Changing text and moving pictures where the page holds more than the instructions at hand say.</summary>
public sealed class TextChangeTests : IDisposable
{
    private readonly string _dir;

    public TextChangeTests()
    {
        var path = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(path is null, "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = new Qpdf(path!);
        _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);
    private string Source => Path.Combine(_dir, "page.pdf");

    /// <summary>One page of 500 by 200. In font F, code 1 is "fi" in one.</summary>
    private async Task<PdfDocument> Open(string content)
    {
        const string map = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /A def /CMapType 2 def 1 begincodespacerange <00> <FF> endcodespacerange " +
                           "1 beginbfchar <01> <00660069> endbfchar 1 beginbfrange <20> <7E> <0020> endbfrange endcmap end end";
        const string resources = "<< /Font << /F 5 0 R >> /XObject << /Im 8 0 R /Mask 9 0 R >> /ColorSpace << /CS0 [/CalRGB << /WhitePoint [0.9505 1 1.089] >>] >> " +
                                 "/Pattern << /P0 10 0 R >> /ExtGState << /Half << /ca 0.5 >> /Soft 11 0 R /Clear << /SMask /None >> >> " +
                                 "/Properties << /Alt << /ActualText (Hello) >> /Plain << /MCID 0 >> >> >>";
        await File.WriteAllBytesAsync(Source, MadeFile.Pdf(new SortedDictionary<int, byte[]>
        {
            [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Bytes($"<< /Type /Pages /Count 1 /Kids [3 0 R] /Resources {resources} >>"),
            [3] = Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 500 200] /Contents 4 0 R >>"),
            [4] = MadeFile.Stream("", Bytes(content)),
            [5] = Bytes("<< /Type /Font /Subtype /TrueType /BaseFont /Arial /Encoding /WinAnsiEncoding /ToUnicode 6 0 R /FontDescriptor 7 0 R " +
                        $"/FirstChar 1 /LastChar 126 /Widths [{string.Join(' ', Enumerable.Repeat(600, 126))}] >>"),
            [6] = MadeFile.Stream("", Bytes(map)),
            [7] = Bytes("<< /Type /FontDescriptor /FontName /Arial /Flags 32 /FontBBox [0 -200 1000 900] /ItalicAngle 0 /Ascent 900 /Descent -200 /CapHeight 700 /StemV 80 >>"),
            [8] = MadeFile.Stream("/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8", [200, 0, 0]),
            [9] = MadeFile.Stream("/Type /XObject /Subtype /Image /Width 1 /Height 1 /ImageMask true /BitsPerComponent 1", [0]),
            [10] = MadeFile.Stream("/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << >>", Bytes("0 0 1 rg 0 0 5 10 re f")),
            [11] = Bytes("<< /Type /ExtGState /SMask << /S /Luminosity /G 12 0 R >> >>"),
            [12] = MadeFile.Stream("/Type /XObject /Subtype /Form /BBox [0 0 500 200] /Group << /S /Transparency /CS /DeviceGray >> /Resources << >>", Bytes("0.5 g 0 0 500 200 re f")),
        }));
        return await PdfDocument.OpenAsync(Source);
    }

    private static async Task<TextLine> Line(PdfDocument doc, string part) => Assert.Single((await doc.GetContentAsync(0)).Lines, l => l.Text.Contains(part));

    /// <summary>Like the chooser of the program: marks for a variant and characters without width are left out.</summary>
    private static IReadOnlyList<FontRun> Choose(string text, string like, bool bold, bool serif)
    {
        var shown = string.Concat(text.EnumerateRunes().Where(r => r.Value is not (>= 0xFE00 and <= 0xFE0F or 0x200B or 0x200D)).Select(r => r.ToString()));
        return shown.Length == 0 ? [] : [new FontRun(shown, EditingTests.Font, shown.Sum(c => c < 128 ? 0.55 : 1.0))];
    }

    private async Task Refused(PdfDocument doc, Func<Task> change)
    {
        var original = await File.ReadAllBytesAsync(Source);
        await Assert.ThrowsAsync<ContentChangeException>(change);
        Assert.False(doc.IsModified);
        Assert.Equal(original, await File.ReadAllBytesAsync(Source));
    }

    /// <summary>The saved file with nothing compressed.</summary>
    private async Task<string> Saved(PdfDocument doc)
    {
        var (copy, plain) = (Path.Combine(_dir, "copy.pdf"), Path.Combine(_dir, "plain.pdf"));
        await doc.SaveAsAsync(copy, overwrite: true);
        await Qpdf.Shared!.RunAsync(["--stream-data=uncompress", copy, plain], null, TestContext.Current.CancellationToken);
        return Encoding.Latin1.GetString(await File.ReadAllBytesAsync(plain));
    }

    // Missing characters

    [Theory]
    [InlineData("\uFE00")]
    [InlineData("\u200B")]
    public async Task Each_group_of_missing_characters_keeps_its_own_font_runs(string mark)
    {
        var doc = await Open("BT /F 20 Tf 40 150 Td (ABCD) Tj ET");
        try
        {
            await doc.ChangeLineAsync(await Line(doc, "ABCD"), $"A中{mark}B文CD", Choose);
            Assert.Equal("A中B文CD", (await Line(doc, "A")).Text);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task A_group_that_needs_no_run_takes_none_from_the_next()
    {
        var doc = await Open("BT /F 20 Tf 40 150 Td (ABCD) Tj ET");
        try
        {
            await doc.ChangeLineAsync(await Line(doc, "ABCD"), "A\u200BB文CD", Choose);
            Assert.Equal("AB文CD", (await Line(doc, "A")).Text);
        }
        finally { await doc.CloseAsync(); }
    }

    // Uncertain codes

    [Fact]
    public async Task Room_inside_a_text_with_uncertain_codes_is_not_dropped()
    {
        var doc = await Open("BT /F 20 Tf 40 150 Td [(o\\001ce) -500 ( 100)] TJ ET");
        try
        {
            var line = await Line(doc, "ce");
            await Refused(doc, () => doc.ChangeLineAsync(line, line.Text.Replace("100", "150"), Choose));
        }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("[(o\\001ce ) 0 (100)] TJ")]
    [InlineData("[-500 (o\\001ce 100) -500] TJ")]
    public async Task A_text_with_uncertain_codes_and_no_room_inside_can_change(string show)
    {
        var doc = await Open($"BT /F 20 Tf 40 150 Td {show} ET");
        try
        {
            var line = await Line(doc, "ce");
            await doc.ChangeLineAsync(line, line.Text.Replace("100", "150"), Choose);
            Assert.Contains("150", (await Line(doc, "ce")).Text);
        }
        finally { await doc.CloseAsync(); }
    }
}
