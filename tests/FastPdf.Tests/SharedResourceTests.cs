using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>What a marked page holds can also hang on another page, without showing there.</summary>
public sealed class SharedResourceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;
    private readonly Qpdf _qpdf;

    public SharedResourceTests()
    {
        var path = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(path is null, "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = _qpdf = new Qpdf(path!);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string At(string name) => Path.Combine(_dir, name);

    private static byte[] Stream(string dictionary, byte[] data) => MadeFile.Stream(dictionary, data);
    private static byte[] Stream(string dictionary, string data) => MadeFile.Stream(dictionary, Encoding.Latin1.GetBytes(data));
    private static byte[] Value(string text) => Encoding.Latin1.GetBytes(text);

    private string Write(string name, SortedDictionary<int, byte[]> objects)
    {
        File.WriteAllBytes(At(name), MadeFile.Pdf(objects));
        return At(name);
    }

    private async Task<string> Unpacked(string path)
    {
        var plain = At($"{Guid.NewGuid():N}.qdf");
        await _qpdf.RunAsync(["--qdf", "--object-streams=disable", "--decode-level=generalized", path, plain], null);
        return Encoding.Latin1.GetString(await File.ReadAllBytesAsync(plain));
    }

    private const string Image = "/Type /XObject /Subtype /Image /Width 12 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8";
    private const string Fonts = "/Font << /F 20 0 R >>";

    /// <summary>Two pages. The first shows a secret picture, form, pattern and mask; the second shows only its own text and picture.</summary>
    private SortedDictionary<int, byte[]> Objects(string kind, string second = "BT /F 18 Tf 20 150 Td (Second page) Tj ET q 100 0 0 50 20 20 cm /Good Do Q")
    {
        const string entries = "/Im1 9 0 R /Fx 12 0 R /Good 13 0 R";
        var all = $"<< {Fonts} /XObject {(kind == "sharedkind" ? "11 0 R" : $"<< {entries} >>")} /Pattern << /P1 14 0 R >> /ExtGState << /G1 15 0 R >> /Shading << /S1 17 0 R >> /Private (SECRETprivate) >>";
        var page = kind switch { "inherited" => "", "shared" => "/Resources 10 0 R", _ => $"/Resources {all}" };
        return new SortedDictionary<int, byte[]>
        {
            [1] = Value("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Value($"<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] {(kind == "inherited" ? "/Resources " + all : "")} >>"),
            [3] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] {page} /Contents 6 0 R >>"),
            [4] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] {page} /Contents 7 0 R /Company << /Kept (SECRETcompany) >> >>"),
            [6] = Stream("", "BT /F 18 Tf 20 150 Td (Page one) Tj ET q 100 0 0 50 20 20 cm /Im1 Do Q /Fx Do q /G1 gs /Pattern cs /P1 scn 150 20 50 50 re f Q"),
            [7] = Stream("", second),
            [9] = Stream(Image, "SECRETIMAGE!"),
            [10] = Value(all),
            [11] = Value($"<< {entries} >>"),
            [12] = Stream($"/Type /XObject /Subtype /Form /BBox [0 0 300 200] /Resources << {Fonts} >>", "BT /F 18 Tf 20 100 Td (SECRETform) Tj ET"),
            [13] = Stream(Image + " /Alternates [<< /Image 9 0 R >>]", "PUBLICPICTUR"),
            [14] = Stream($"/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 100 50] /XStep 100 /YStep 50 /Resources << {Fonts} >>", "BT /F 8 Tf 2 20 Td (SECRETpattern) Tj ET"),
            [15] = Value("<< /Type /ExtGState /SMask << /S /Luminosity /G 16 0 R >> >>"),
            [16] = Stream($"/Type /XObject /Subtype /Form /BBox [0 0 300 200] /Group << /S /Transparency /CS /DeviceGray >> /Resources << {Fonts} >>", "1 g 0 0 300 200 re f 0 g BT /F 18 Tf 150 40 Td (SECRETmask) Tj ET"),
            [17] = Value("<< /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 1 1] /Function << /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >> /Note (SECRETshading) >>"),
            [20] = Value("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
        };
    }

    [Theory]
    [InlineData("inherited")]
    [InlineData("shared")]
    [InlineData("direct")]
    [InlineData("sharedkind")]
    public async Task What_only_the_marked_page_shows_does_not_come_along_with_another_page(string kind)
    {
        var doc = await PdfDocument.OpenAsync(Write("a.pdf", Objects(kind)));
        Assert.Contains("SECRETIMAGE!", await Unpacked(At("a.pdf")));
        var result = await doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(0, 0, 300, 200))], allPictures: false);
        Assert.Empty(result.OtherPictures);
        var text = await Unpacked(At("clean.pdf"));
        Assert.DoesNotContain("SECRET", text);
        Assert.Contains("PUBLICPICTUR", text);
        var clean = await PdfDocument.OpenAsync(At("clean.pdf"));
        Assert.Single((await clean.SearchPageAsync(1, "Second page")).Hits);
        await clean.CloseAsync();
        await doc.CloseAsync();
        Assert.Equal(2, Directory.GetFiles(_dir, "*.pdf").Length);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp*"));
    }

    [Theory]
    // A text without an end.
    [InlineData("BT /F 18 Tf 20 150 Td (Second page) Tj ET (no end")]
    // An inline image without an end.
    [InlineData("BT /F 18 Tf 20 150 Td (Second page) Tj ET q 10 0 0 10 0 0 cm BI /W 1 /H 1 /BPC 8 /CS /G ID x")]
    public async Task A_page_that_cannot_be_read_well_enough_becomes_a_picture(string second)
    {
        var doc = await PdfDocument.OpenAsync(Write("a.pdf", Objects("shared", second)));
        var result = await doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(0, 0, 300, 200))], allPictures: false);
        // PDFium may have written the instructions anew and well. What counts is that nothing stays.
        Assert.DoesNotContain("SECRET", await Unpacked(At("clean.pdf")));
        Assert.True(result.OtherPictures is [] or [1]);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Forms_that_use_the_resources_of_the_page_keep_them()
    {
        var objects = Objects("shared", "/Plain Do");
        objects[10] = Value($"<< {Fonts} /XObject << /Im1 9 0 R /Good 13 0 R /Plain 18 0 R >> >>");
        objects[18] = Stream("/Type /XObject /Subtype /Form /BBox [0 0 300 200]", "BT /F 18 Tf 20 150 Td (Second page) Tj ET q 100 0 0 50 20 20 cm /Good Do Q");
        var doc = await PdfDocument.OpenAsync(Write("a.pdf", objects));
        await doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(0, 0, 300, 200))], allPictures: false);
        var text = await Unpacked(At("clean.pdf"));
        Assert.DoesNotContain("SECRET", text);
        Assert.Contains("PUBLICPICTUR", text);
        await doc.CloseAsync();
    }

    /// <summary>16 x 16 pixels in one color.</summary>
    private static byte[] Jpeg() => Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAA0JCgsKCA0LCgsODg0PEyAVExISEyccHhcgLikxMC4pLSwzOko+MzZGNywtQFdBRkxOUlNSMj5aYVpQYEpRUk//2wBDAQ4ODhMREyYVFSZPNS01T09PT0" +
        "9PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT09PT0//wAARCAAQABADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUF" +
        "BAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmq" +
        "KjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAEC" +
        "AxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqK" +
        "mqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDIooortPmj/9k=");

    /// <summary>Puts a segment behind the start of the picture.</summary>
    private static byte[] With(byte[] jpeg, byte marker, string contents) =>
        [.. jpeg.AsSpan(0, 2), 0xFF, marker, (byte)((contents.Length + 2) >> 8), (byte)(contents.Length + 2), .. Encoding.Latin1.GetBytes(contents), .. jpeg.AsSpan(2)];

    [Fact]
    public void Unwrapping_a_photo_checks_the_final_size_and_requires_an_image()
    {
        Assert.Equal(new byte[4], PhotoData.Ascii85("z~>"u8.ToArray(), 4));
        Assert.Null(PhotoData.Ascii85("zz~>"u8.ToArray(), 7));
        Assert.Null(PhotoData.Ascii85("!!!!!"u8.ToArray(), 3));
        Assert.Null(PhotoData.Ascii85("z!!"u8.ToArray(), 4));
        Assert.Equal(new byte[] { 0xAF, 0xB0 }, PhotoData.Unwrap("a F\tb>"u8.ToArray(), ["/ASCIIHexDecode"], true));
        Assert.Null(PhotoData.CleanJpeg2000([]));
        Assert.Null(PhotoData.CleanJpeg2000([0, 0, 0, 12, 106, 80, 32, 32, 13, 10, 135, 10]));
    }

    private static byte[] Ascii85(byte[] data)
    {
        var text = new StringBuilder();
        for (var i = 0; i < data.Length; i += 4)
        {
            var count = Math.Min(4, data.Length - i);
            uint value = 0;
            for (var k = 0; k < 4; k++) value = value << 8 | (k < count ? data[i + k] : 0u);
            var digits = new char[5];
            for (var k = 4; k >= 0; k--, value /= 85) digits[k] = (char)('!' + value % 85);
            text.Append(value == 0 && count == 4 && digits.All(d => d == '!') ? "z" : new string(digits, 0, count + 1)).Append(i % 60 == 0 ? "\n" : "");
        }
        return Encoding.ASCII.GetBytes(text + "~>");
    }

    private static byte[] Zip(byte[] data)
    {
        var output = new MemoryStream();
        using (var zip = new System.IO.Compression.ZLibStream(output, System.IO.Compression.CompressionLevel.Fastest)) zip.Write(data);
        return output.ToArray();
    }

    [Theory]
    [InlineData("/DCTDecode")]
    [InlineData("[ /DCTDecode ]")]
    [InlineData("[ /ASCII85Decode /DCTDecode ]")]
    [InlineData("[ /ASCIIHexDecode /DCTDecode ]")]
    [InlineData("[ /FlateDecode /DCTDecode ]")]
    [InlineData("[ /ASCII85Decode /FlateDecode /DCTDecode ]")]
    public async Task What_a_camera_wrote_into_a_photo_is_taken_out_and_the_photo_stays(string filter)
    {
        var plain = Jpeg();
        var photo = With(With(With(plain, 0xE1, "Exif\0\0SECRETplace"), 0xED, "Photoshop 3.0\0SECRETauthor"), 0xFE, "SECRETcomment");
        photo = [.. photo, .. "SECRETsecondpicture"u8];
        Assert.Equal(PhotoData.CleanJpeg(plain), PhotoData.CleanJpeg(photo));
        var packed = photo;
        if (filter.Contains("Flate")) packed = Zip(packed);
        if (filter.Contains("85")) packed = Ascii85(packed);
        if (filter.Contains("Hex")) packed = Encoding.ASCII.GetBytes(Convert.ToHexString(packed) + ">");
        var objects = Objects("shared");
        objects[13] = Stream($"/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter {filter}", packed);
        var doc = await PdfDocument.OpenAsync(Write("a.pdf", objects));
        var result = await doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(0, 0, 300, 200))], allPictures: false);
        Assert.Empty(result.OtherPictures);
        var text = await Unpacked(At("clean.pdf"));
        Assert.DoesNotContain("SECRET", text);
        Assert.Contains(Encoding.Latin1.GetString(PhotoData.CleanJpeg(plain)!), text);
        await doc.CloseAsync();
    }

    [Fact]
    public void Photos_with_wrong_sizes_inside_are_not_trusted()
    {
        var plain = Jpeg();
        Assert.Null(PhotoData.CleanJpeg([]));
        Assert.Null(PhotoData.CleanJpeg([0xFF, 0xD8, 0xFF, 0xE1, 0xFF, 0xFF, 1]));
        Assert.Null(PhotoData.CleanJpeg([0xFF, 0xD8, 0xFF, 0xE1, 0, 0, 1, 1]));
        // Any beginning of a photo gives an answer.
        for (var length = 0; length < plain.Length; length++) PhotoData.CleanJpeg(plain[..length]);
        // The small copy in the first segment goes, the rest stays.
        var small = With([0xFF, 0xD8, .. plain.AsSpan(2 + 18)], 0xE0, "JFIF\0\u0001\u0001\0\0\u0001\0\u0001\u0001\u0001SEC");
        Assert.Equal(PhotoData.CleanJpeg(plain)!.Length, PhotoData.CleanJpeg(small)!.Length);

        byte[] Box(string kind, string contents) => [0, 0, 0, (byte)(8 + contents.Length), .. Encoding.Latin1.GetBytes(kind + contents)];
        const string end = "\u00FF\u00D9", note = "\u00FFd\0\u0008\0\u0001SECR";
        const string sizes = "\0\0\0\u000Dihdrsizes";
        byte[] Whole(string headers, string picture) => [.. Box("jP  ", "\r\n\u0087\n"), .. Box("jp2h", headers), .. Box("jp2c", picture)];
        byte[] file = [.. Box("jP  ", "\r\n\u0087\n"), .. Box("uuid", "SECRET"), .. Box("xml ", "<SECRET/>"), .. Box("jp2h", sizes), .. Box("jp2c", Picture(note, Tile("") + Tile("") + end + "SECRET"))];
        Assert.Equal(Whole(sizes, Picture("", Tile("") + Tile("") + end)), PhotoData.CleanJpeg2000(file)!);
        // The end can be missing, and the last part can leave its length open.
        var open = Whole(sizes, Picture("", Tile("") + Tile("", open: true) + end));
        Assert.Equal(open, PhotoData.CleanJpeg2000(open)!);
        Assert.Null(PhotoData.CleanJpeg2000(Whole(sizes, Picture("", Tile("") + Tile("", open: true) + end + "SECRET"))));
        var endless = Whole(sizes, Picture("", Tile("")));
        Assert.Equal(endless, PhotoData.CleanJpeg2000(endless)!);
        // Comments between the parts of the picture, labels, and anything unknown: the page becomes a picture instead.
        Assert.Null(PhotoData.CleanJpeg2000(Whole(sizes, Picture("", Tile("") + Tile(note) + end))));
        Assert.Null(PhotoData.CleanJpeg2000(Whole(sizes, Picture("", Tile("") + "SECRET"))));
        // Wrong lengths that would step over the comment.
        Assert.Null(PhotoData.CleanJpeg2000(Whole(sizes, Picture("", "\u00FF\u0090\0\u0008\0\0\0\0\0\0\u00FF\u0093" + note + "\u00FF\u0093data" + end))));
        Assert.Null(PhotoData.CleanJpeg2000(Whole(sizes, Picture("", Tile("\u00FFX\0\u0001\0") + end))));
        Assert.Null(PhotoData.CleanJpeg2000(Whole(sizes + "\0\0\0\u000Elbl SECRET", Picture("", Tile("") + end))));
        static string Picture(string comment, string tiles) => $"\u00FFO\u00FFQ\0\u0004ab{comment}{tiles}";
        static string Tile(string header, bool open = false) => $"\u00FF\u0090\0\u000A\0\0\0\0\0{(open ? '\0' : (char)(18 + header.Length))}\0\u0001{header}\u00FF\u0093data";
        for (var length = 0; length < file.Length; length++) PhotoData.CleanJpeg2000(file[..length]);
    }

    [Fact]
    public async Task A_page_without_resources_of_its_own_is_not_called_clean_when_it_takes_some_from_above()
    {
        Assert.False(await HiddenData.IsCleanAsync(_qpdf, Write("a.pdf", Objects("inherited")), At("check"), TestContext.Current.CancellationToken));
        var plain = TwoPages("", "");
        plain[1] = Value("<< /Type /Catalog /Pages 2 0 R >>");
        plain[4] = Value("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Contents 7 0 R >>");
        plain[7] = Stream("", "0 0 10 10 re f");
        Assert.True(await HiddenData.IsCleanAsync(_qpdf, Write("b.pdf", plain), At("check"), TestContext.Current.CancellationToken));
        plain[7] = Stream("", "/OC /Hidden BDC 0 0 10 10 re f EMC");
        Assert.False(await HiddenData.IsCleanAsync(_qpdf, Write("c.pdf", plain), At("check"), TestContext.Current.CancellationToken));
        plain[7] = Stream("", "0 0 10 10 re f (no end");
        Assert.False(await HiddenData.IsCleanAsync(_qpdf, Write("d.pdf", plain), At("check"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Many_pages_with_one_very_long_stream_are_looked_at_once()
    {
        const int pages = 60;
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Value("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Value($"<< /Type /Pages /Count {pages} /Kids [{string.Join(' ', Enumerable.Range(10, pages).Select(i => $"{i} 0 R"))}] >>"),
        };
        using var packed = new MemoryStream();
        using (var zip = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            for (var i = 0; i < 50; i++) zip.Write(Enumerable.Repeat((byte)' ', 1 << 20).ToArray());
        objects[3] = Stream("/Filter /FlateDecode", packed.ToArray());
        for (var i = 10; i < 10 + pages; i++) objects[i] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << >> /Contents 3 0 R >>");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await HiddenData.IsCleanAsync(_qpdf, Write("a.pdf", objects), At("check"), TestContext.Current.CancellationToken));
        // One look takes well under a second. One for every page and half of them again would not fit.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task A_long_thin_part_far_away_gives_a_picture_of_bounded_size()
    {
        var doc = await PdfDocument.OpenAsync(Write("a.pdf", TwoPages("", "")));
        foreach (var area in new[] { new PageRect(0, 0, 9.685e10, 2.1), new PageRect(-1e12, 5, 3, 1e11), new PageRect(0, 0, 0, 0) })
        {
            var picture = await doc.ReadPictureAsync(0, area, 4, ct: TestContext.Current.CancellationToken);
            Assert.InRange(picture.Pixels.LongLength, 4, 200_000_000);
            Assert.Equal((long)picture.Width * picture.Height * 4, picture.Pixels.LongLength);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.ReadPictureAsync(0, new PageRect(0, 0, double.PositiveInfinity, 1), 4, ct: TestContext.Current.CancellationToken));
        await doc.CloseAsync();
    }

    private static SortedDictionary<int, byte[]> TwoPages(string resources, string content, string more = "") => new()
    {
        [1] = Value("<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [15 0 R] /D << /OFF [15 0 R] /Order [15 0 R] >> >> >>"),
        [2] = Value("<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >>"),
        [3] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << {Fonts} >> /Contents 6 0 R >>"),
        [4] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << {Fonts} {resources} >> /Contents 7 0 R {more} >>"),
        [6] = Stream("", "BT /F 18 Tf 20 150 Td (Page one) Tj ET"),
        [7] = Stream("", "BT /F 18 Tf 20 150 Td (Second page) Tj ET " + content),
        [15] = Value("<< /Type /OCG /Name (SECRETlayer) >>"),
        [20] = Value("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
    };

    private async Task<RedactionResult> CleanFirstPage(SortedDictionary<int, byte[]> objects, string target = "clean.pdf")
    {
        var doc = await PdfDocument.OpenAsync(Write("a.pdf", objects));
        try { return await doc.SaveRedactedAsync(At(target), [new RedactionArea(0, new PageRect(0, 0, 300, 200))], allPictures: false); }
        finally { await doc.CloseAsync(); }
    }

    /// <summary>The new file has no layers, so what a layer hid would show. Pale or very small text is hard to see in a picture.</summary>
    [Theory]
    [InlineData("content")]
    [InlineData("untyped")]
    [InlineData("form")]
    [InlineData("mark")]
    public async Task A_page_with_layers_becomes_a_picture(string kind)
    {
        const string pale = "0.8 g BT /F 18 Tf 20 100 Td (SECRETpale) Tj ET";
        var objects = kind switch
        {
            "content" => TwoPages("/Properties << /L 15 0 R >>", $"/OC /L BDC {pale} EMC"),
            "untyped" => TwoPages("/Properties << /L << /Name (SECRETlayer) >> >>", $"1 /OC /L BDC {pale} EMC"),
            "form" => TwoPages("/XObject << /Fx 12 0 R >>", "/Fx Do"),
            _ => TwoPages("", "", "/Annots [18 0 R]"),
        };
        objects[12] = Stream($"/Type /XObject /Subtype /Form /BBox [0 0 300 200] /OC 15 0 R /Resources << {Fonts} >>", pale);
        objects[18] = Value("<< /Type /Annot /Subtype /Stamp /Rect [0 0 300 200] /OC 15 0 R /F 4 /AP << /N 19 0 R >> >>");
        objects[19] = Stream($"/Type /XObject /Subtype /Form /BBox [0 0 300 200] /Resources << {Fonts} >>", pale);
        var result = await CleanFirstPage(objects);
        Assert.Equal([1], result.OtherPictures);
        Assert.DoesNotContain("SECRET", await Unpacked(At("clean.pdf")));
    }

    /// <summary>The data starts like packed data that needs a dictionary, which ends in another exception than other damage.</summary>
    [Fact]
    public async Task A_page_with_a_damaged_photo_becomes_a_picture()
    {
        var objects = TwoPages("/XObject << /Im 9 0 R >>", "q 50 0 0 50 20 20 cm /Im Do Q");
        objects[9] = Stream("/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter [/FlateDecode /DCTDecode]", [0x78, 0x20, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        Assert.Equal([1], (await CleanFirstPage(objects)).OtherPictures);
    }

    [Fact]
    public async Task A_page_with_too_many_instructions_becomes_a_picture()
    {
        var line = "10 10 m 20 20 l S\n"u8.ToArray();
        var packed = new MemoryStream();
        using (var zip = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Fastest, true))
            for (var written = 0; written < 40 << 20; written += line.Length) zip.Write(line);
        var objects = TwoPages("", "");
        objects[7] = Stream("/Filter /FlateDecode", packed.ToArray());
        Assert.Equal([1], (await CleanFirstPage(objects)).OtherPictures);
    }

    /// <summary>Others may read the folder of the new file, so only the checked file may ever be in it.</summary>
    [Fact]
    public async Task Nothing_unchecked_is_written_beside_the_new_file()
    {
        var target = Directory.CreateDirectory(At("shared")).FullName;
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        using var watcher = new FileSystemWatcher(target) { EnableRaisingEvents = true };
        watcher.Created += (_, e) => seen[e.Name!] = true;
        var result = await CleanFirstPage(TwoPages("/Properties << /L 15 0 R >>", "/OC /L BDC BT /F 18 Tf 20 100 Td (SECRET) Tj ET EMC"), Path.Combine("shared", "clean.pdf"));
        Assert.Equal([1], result.OtherPictures);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        // One file that is then renamed, although the pages were put together twice.
        Assert.Single(seen.Keys, name => name.EndsWith(".tmp", StringComparison.Ordinal));
        Assert.Equal(["clean.pdf"], Directory.GetFiles(target).Select(Path.GetFileName));
    }

    [Fact]
    public void Many_settings_are_read_quickly_or_refused()
    {
        var data = Encoding.Latin1.GetBytes(string.Concat(Enumerable.Range(0, 40000).Select(i => $"/G{i} gs ")));
        var time = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(40000, new ContentStream(data, namesOnly: true).Uses.Count);
        Assert.Throws<InvalidDataException>(() => new ContentStream(data));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(5), time.Elapsed.ToString());
    }

    [Theory]
    [InlineData(14000, 14000)]
    [InlineData(20000, 5000)]
    public async Task A_picture_of_a_very_large_page_stays_small_enough(int width, int height)
    {
        var objects = TwoPages("", "");
        objects[3] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Contents 6 0 R >>");
        var doc = await PdfDocument.OpenAsync(Write("a.pdf", objects));
        var picture = await doc.ReadPictureAsync(0, new PageRect(0, 0, doc.PageSizes[0].Width, doc.PageSizes[0].Height), 200 / 72.0, ct: TestContext.Current.CancellationToken);
        Assert.InRange((long)picture.Width * picture.Height, 1_000_000, 25_100_000);
        await doc.CloseAsync();
    }
}
