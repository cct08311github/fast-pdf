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

    // Replacement text of marked parts

    [Fact]
    public async Task Text_with_replacement_text_from_the_resources_is_not_changed()
    {
        var doc = await Open("/Span /Alt BDC BT /F 20 Tf 40 150 Td (Hello) Tj ET EMC");
        try
        {
            var line = await Line(doc, "Hel");
            await Refused(doc, () => doc.ChangeLineAsync(line, "Help", Choose));
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task Named_properties_without_replacement_text_stay()
    {
        var doc = await Open("/P /Plain BDC BT /F 20 Tf 40 150 Td (Hello) Tj ET EMC");
        try
        {
            await doc.ChangeLineAsync(await Line(doc, "Hello"), "Help", Choose);
            Assert.Equal("Help", (await Line(doc, "Hel")).Text);
            Assert.Contains("/P /Plain BDC", await Saved(doc));
        }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("/P << /MCID 3 /Lang (en-US) /ActualText (Hello) >> BDC", "EMC")]
    [InlineData("/P << /ActualText (Hello) /MCID 3 /Lang (en-US) >> BDC /Span << /ActualText <48656C6C6F> >> BDC", "EMC EMC")]
    public async Task Only_the_replacement_text_is_taken_out_of_a_marked_part(string open, string close)
    {
        var doc = await Open($"{open} BT /F 20 Tf 40 150 Td (Hello) Tj ET {close}");
        try
        {
            await doc.ChangeLineAsync(await Line(doc, "Hello"), "Help", Choose);
            Assert.Equal("Help", (await Line(doc, "Hel")).Text);
            var saved = await Saved(doc);
            // Only the one in the resources of the page is left.
            Assert.Equal(2, saved.Split("ActualText").Length);
            Assert.Contains("/P <<", saved);
            Assert.Contains("/MCID 3", saved);
            Assert.Contains("/Lang (en-US)", saved);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task Replacement_text_that_cannot_be_taken_out_keeps_the_text_as_it_is()
    {
        var doc = await Open("/P << /ActualText /Odd >> BDC BT /F 20 Tf 40 150 Td (Hello) Tj ET EMC");
        try
        {
            var line = await Line(doc, "Hel");
            await Refused(doc, () => doc.ChangeLineAsync(line, "Help", Choose));
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task Replacement_text_of_text_that_only_moves_stays()
    {
        var doc = await Open("BT /F 20 Tf 40 150 Td (Hello ) Tj /Span << /ActualText (World) >> BDC (World) Tj EMC ET");
        try
        {
            await doc.ChangeLineAsync(await Line(doc, "Hello"), "Hello! World", Choose);
            Assert.Contains("/ActualText (World)", await Saved(doc));
        }
        finally { await doc.CloseAsync(); }
    }

    // Moving pictures

    private const string Picture = "q 50 0 0 50 40 100 cm /Im Do Q";
    private const string Stencil = "50 0 0 50 40 100 cm /Mask Do";
    private static readonly PageRect Target = new(300, 50, 100, 100);

    private static async Task Move(PdfDocument doc) => await doc.MoveImageAsync(Assert.Single((await doc.GetContentAsync(0)).Images), Target);

    /// <summary>The color in the middle of the new place.</summary>
    private static async Task<(int R, int G, int B)> Middle(PdfDocument doc)
    {
        var pixels = GC.AllocateArray<uint>(500 * 200, pinned: true);
        await doc.RenderAsync(0, new RenderArea(500, 200, 0, 0, 500, 200), Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), 500 * 4, PdfPriority.Visible);
        var p = pixels[100 * 500 + 350];
        return ((int)(p >> 16 & 255), (int)(p >> 8 & 255), (int)(p & 255));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\t")]
    [InlineData(" ")]
    public async Task A_moved_stencil_keeps_its_color_space(string space)
    {
        var doc = await Open($"q /CS0{space}cs 1 0 0 sc 0 1 0 sc {Stencil} Q");
        try
        {
            await Move(doc);
            var (r, g, b) = await Middle(doc);
            Assert.True(g > 200 && r < 120 && b < 120, $"{r} {g} {b}");
        }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("/Pattern cs /P0 scn")]
    [InlineData("q q /Pattern cs /P0 scn")]
    public async Task A_picture_painted_with_a_pattern_is_not_moved(string state)
    {
        var close = state.StartsWith('q') ? " Q Q" : "";
        var doc = await Open($"{state} q {Stencil} Q{close}");
        try { await Refused(doc, () => Move(doc)); }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("/Soft gs")]
    [InlineData("q /Half gs q /Soft gs")]
    public async Task A_picture_under_a_soft_mask_is_not_moved(string state)
    {
        var close = state.StartsWith('q') ? " Q Q" : "";
        var doc = await Open($"{state} {Picture}{close}");
        try { await Refused(doc, () => Move(doc)); }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("q /Half gs q 0 0 1 rg", "Q Q")]
    [InlineData("/Clear gs", "")]
    [InlineData("q /Soft gs /Pattern cs /P0 scn Q /Half gs", "")]
    public async Task A_picture_with_settings_that_can_be_repeated_is_moved(string before, string after)
    {
        var doc = await Open($"{before} {Picture} {after}");
        try
        {
            await Move(doc);
            var moved = Assert.Single((await doc.GetContentAsync(0)).Images);
            Assert.Equal(300, moved.Bounds.X, 1.0);
            var (r, _, b) = await Middle(doc);
            Assert.True(r > 180 && b < 160, $"{r} {b}");
        }
        finally { await doc.CloseAsync(); }
    }
}
