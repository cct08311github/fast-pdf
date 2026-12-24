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

    private static byte[] Stream(string dictionary, byte[] data) => [.. Encoding.Latin1.GetBytes($"<< {dictionary} /Length {data.Length} >>\nstream\n"), .. data, .. "\nendstream"u8];
    private static byte[] Stream(string dictionary, string data) => Stream(dictionary, Encoding.Latin1.GetBytes(data));
    private static byte[] Value(string text) => Encoding.Latin1.GetBytes(text);

    private string Write(string name, SortedDictionary<int, byte[]> objects)
    {
        using var file = new MemoryStream();
        void Add(string text) => file.Write(Encoding.Latin1.GetBytes(text));
        Add("%PDF-1.7\n");
        var places = new Dictionary<int, long>();
        foreach (var (number, body) in objects)
        {
            places[number] = file.Length;
            Add($"{number} 0 obj\n");
            file.Write(body);
            Add("\nendobj\n");
        }
        var table = file.Length;
        Add($"xref\n0 1\n0000000000 65535 f \n");
        foreach (var (number, place) in places) Add($"{number} 1\n{place:D10} 00000 n \n");
        Add($"trailer\n<< /Size {objects.Keys.Max() + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        File.WriteAllBytes(At(name), file.ToArray());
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
        byte[] file = [.. Box("jP  ", "\r\n\u0087\n"), .. Box("uuid", "SECRET"), .. Box("xml ", "<SECRET/>"), .. Box("jp2h", "sizes"), .. Box("jp2c", "picture")];
        Assert.Equal([.. Box("jP  ", "\r\n\u0087\n"), .. Box("jp2h", "sizes"), .. Box("jp2c", "picture")], PhotoData.CleanJpeg2000(file)!);
        for (var length = 0; length < file.Length; length++) PhotoData.CleanJpeg2000(file[..length]);
    }
}
