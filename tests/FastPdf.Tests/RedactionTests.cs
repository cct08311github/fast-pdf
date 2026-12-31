using System.Runtime.InteropServices;
using System.Text;
using FastPdf.App;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Taking confidential parts out of a file for good.</summary>
public sealed class RedactionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;
    private readonly Qpdf _qpdf;

    public RedactionTests()
    {
        var path = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(path is null, "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = _qpdf = new Qpdf(path!);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string At(string name) => Path.Combine(_dir, name);

    /// <summary>
    /// Three pages. The first says "Name SECRET1 end" and holds a secret everywhere a file can hide one. The second has a
    /// layer that is switched off. The third is plain.
    /// </summary>
    private string MakeFile(string name = "secret.pdf")
    {
        const string font = "/Font << /F 20 0 R >>";
        static string Stream(string dictionary, string data) => $"<< {dictionary} /Length {data.Length} >>\nstream\n{data}\nendstream";
        var objects = new Dictionary<int, string>
        {
            [1] = "<< /Type /Catalog /Pages 2 0 R /Outlines 10 0 R /Metadata 12 0 R /Names << /EmbeddedFiles << /Names [(SECRETfile) 13 0 R] >> /JavaScript << /Names [(a) << /S /JavaScript /JS (SECRETscript) >>] >> >> " +
                  "/OCProperties << /OCGs [15 0 R] /D << /OFF [15 0 R] /Order [15 0 R] >> >> /AcroForm << /Fields [18 0 R] /DR << /Font << /F 20 0 R >> >> /DA (/F 12 Tf 0 g) >> /OpenAction << /S /JavaScript /JS (SECRETopen) >> >>",
            [2] = "<< /Type /Pages /Count 3 /Kids [3 0 R 4 0 R 5 0 R] >>",
            [3] = $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << {font} >> /Contents 6 0 R /Annots [9 0 R 18 0 R] /PieceInfo << /App << /Private (SECRETpiece) >> >> /Metadata 12 0 R /Thumb 16 0 R /AA << /O << /S /JavaScript /JS (SECRETaction) >> >> >>",
            [4] = $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << {font} /Properties << /L 15 0 R >> >> /Contents 7 0 R >>",
            [5] = $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Rotate 90 /Resources << {font} >> /Contents 8 0 R /Annots [17 0 R] /PieceInfo << /App << /Private (SECRETpiece3) >> >> /Metadata 12 0 R /Thumb 16 0 R /AA << /O << /S /JavaScript /JS (SECRETaction3) >> >> >>",
            [6] = Stream("", "BT /F 18 Tf 20 150 Td (Name SECRET1 end) Tj ET BT /F 18 Tf 3 Tr 20 60 Td (SECREThidden) Tj ET BT /F 18 Tf 20 100 Td (Again) Tj ET"),
            [7] = Stream("", "BT /F 18 Tf 20 150 Td (Second page) Tj ET /OC /L BDC BT /F 18 Tf 20 100 Td (SECRETlayer) Tj ET EMC"),
            [8] = Stream("", "BT /F 18 Tf 20 150 Td (Third page, Again) Tj ET 1 0 0 rg 20 20 50 30 re f"),
            [9] = "<< /Type /Annot /Subtype /Text /Rect [250 150 270 170] /Contents (SECRETnote) /T (SECRETauthor) >>",
            [10] = "<< /Type /Outlines /First 11 0 R /Last 11 0 R /Count 1 >>",
            [11] = "<< /Title (SECRETbookmark) /Parent 10 0 R /Dest [3 0 R /Fit] >>",
            [12] = Stream("/Type /Metadata /Subtype /XML", "<x>SECRETmetadata</x>"),
            [13] = "<< /Type /Filespec /F (SECRETfile) /EF << /F 14 0 R >> >>",
            [14] = Stream("/Type /EmbeddedFile", "SECRETattachment"),
            [15] = "<< /Type /OCG /Name (SECRETlayername) >>",
            [16] = Stream("/Width 6 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", "SECRET"),
            [17] = "<< /Type /Annot /Subtype /Link /Rect [20 145 100 170] /A << /S /URI /URI (http://SECRETlink) >> >>",
            [18] = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (SECRETfield) /V (SECRETvalue) /DA (/F 12 Tf 0 g) /Rect [150 20 280 40] /P 3 0 R /F 4 >>",
            [19] = "<< /Title (SECRETtitle) /Author (SECRETperson) >>",
            [20] = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        };
        var file = new StringBuilder("%PDF-1.7\n");
        var places = new List<int>();
        foreach (var (number, body) in objects.OrderBy(o => o.Key))
        {
            places.Add(file.Length);
            file.Append($"{number} 0 obj\n{body}\nendobj\n");
        }
        var table = file.Length;
        file.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var place in places) file.Append($"{place:D10} 00000 n \n");
        file.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R /Info 19 0 R >>\nstartxref\n{table}\n%%EOF\n");
        File.WriteAllText(At(name), file.ToString(), Encoding.Latin1);
        return At(name);
    }

    /// <summary>The whole file unpacked, with text in both ways a PDF can store it.</summary>
    private async Task<string> Unpacked(string path)
    {
        var plain = At($"{Guid.NewGuid():N}.qdf");
        await _qpdf.RunAsync(["--qdf", "--object-streams=disable", "--decode-level=all", path, plain], null);
        var bytes = await File.ReadAllBytesAsync(plain);
        return Encoding.Latin1.GetString(bytes) + Encoding.BigEndianUnicode.GetString(bytes) + Encoding.BigEndianUnicode.GetString(bytes.AsSpan(1));
    }

    private static async Task<RedactionArea[]> AreasOf(PdfDocument doc, int page, string text) =>
        [.. (await doc.SearchPageAsync(page, text)).Hits.SelectMany(h => h.Rects).Select(r => new RedactionArea(page, new PageRect(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2)))];

    [Fact]
    public async Task Nothing_of_a_marked_page_and_nothing_hidden_stays_in_the_file()
    {
        var doc = await PdfDocument.OpenAsync(MakeFile());
        Assert.Contains("SECRET", await Unpacked(At("secret.pdf")));
        var areas = await AreasOf(doc, 0, "SECRET1");
        Assert.Single(areas);
        var result = await doc.SaveRedactedAsync(At("clean.pdf"), areas, allPictures: false);
        Assert.Equal([0], result.Pages);
        // The layer that is switched off would show in the new file, so that page is a picture as well.
        Assert.Equal([1], result.OtherPictures);
        Assert.DoesNotContain("SECRET", await Unpacked(At("clean.pdf")));

        var clean = await PdfDocument.OpenAsync(At("clean.pdf"));
        Assert.Equal(3, clean.PageCount);
        await clean.LoadPageSizesAsync();
        Assert.Equal(doc.PageSizes, clean.PageSizes);
        Assert.Null(await clean.SelectPageAsync(0));
        Assert.Null(await clean.SelectPageAsync(1));
        // A page without anything to hide keeps its text.
        Assert.Single((await clean.SearchPageAsync(2, "Third page")).Hits);
        await clean.CloseAsync();
        await doc.CloseAsync();
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp*"));
        Assert.Contains("SECRET", File.ReadAllText(At("secret.pdf"), Encoding.Latin1));
    }

    [Fact]
    public async Task All_pages_can_become_pictures()
    {
        var doc = await PdfDocument.OpenAsync(MakeFile());
        var steps = new List<int>();
        var result = await doc.SaveRedactedAsync(At("clean.pdf"), [], allPictures: true, progress: new Steps(steps.Add));
        Assert.Empty(result.Pages);
        Assert.Equal([1, 2, 3], steps);
        var clean = await PdfDocument.OpenAsync(At("clean.pdf"));
        for (var page = 0; page < 3; page++) Assert.Null(await clean.SelectPageAsync(page));
        await clean.CloseAsync();
        await doc.CloseAsync();
        Assert.DoesNotContain("SECRET", await Unpacked(At("clean.pdf")));
    }

    /// <summary>The number of red pixels in a part of a page.</summary>
    private static async Task<int> RedIn(PdfDocument doc, int page, PageRect part)
    {
        await doc.LoadPageSizesAsync();
        var (width, height) = ((int)doc.PageSizes[page].Width, (int)doc.PageSizes[page].Height);
        var pixels = GC.AllocateArray<byte>(width * height * 4, pinned: true);
        await doc.RenderAsync(page, new RenderArea(width, height, 0, 0, width, height), Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), width * 4, PdfPriority.Visible);
        var red = 0;
        for (var y = (int)part.Y; y < part.Y + part.Height; y++)
            for (var x = (int)part.X; x < part.X + part.Width; x++)
            {
                var at = (y * width + x) * 4;
                if (pixels[at + 2] > pixels[at + 1] + 60) red++;
            }
        return red;
    }

    private sealed class Steps(Action<int> tell) : IProgress<int>
    {
        public void Report(int value) => tell(value);
    }

    [Fact]
    public async Task Changes_that_are_not_saved_yet_are_part_of_it_and_deleted_notes_are_not()
    {
        var path = At("features.pdf");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "features.pdf"), path);
        var doc = await PdfDocument.OpenAsync(path);
        await doc.AddNoteAsync(0, (300, 250), "PRIVATEdeleted", new PdfColor(255, 220, 0), "tester");
        foreach (var note in (await doc.GetItemsAsync(0)).Annotations.Where(a => a.Contents == "PRIVATEdeleted")) await doc.DeleteAsync(note);
        await doc.AddNoteAsync(1, (300, 250), "PRIVATEnote", new PdfColor(255, 220, 0), "PRIVATEauthor");
        var word = (await doc.GetContentAsync(1)).Lines[0].Text;
        var bounds = (await doc.GetContentAsync(1)).Lines[0].Bounds;
        var middle = bounds.Y + bounds.Height / 2;
        var range = (await doc.SelectTextAsync(1, (bounds.X + 1, middle), (bounds.X + bounds.Width - 1, middle)))!;
        await doc.AddMarkupAsync(range, AnnotationKind.Highlight, new PdfColor(255, 0, 0), "PRIVATEauthor");
        Assert.True(doc.IsModified);

        var target = Assert.Single(await AreasOf(doc, 0, "本辦法適用於外匯"));
        var result = await doc.SaveRedactedAsync(At("clean.pdf"), [target], false, jpeg: (_, _, _) => null);
        // A highlighted page is not a reason to turn it into a picture.
        Assert.Equal([0], result.Pages);
        Assert.DoesNotContain(1, result.OtherPictures);
        Assert.DoesNotContain("PRIVATE", await Unpacked(At("clean.pdf")));
        var clean = await PdfDocument.OpenAsync(At("clean.pdf"));
        Assert.Equal(doc.PageCount, clean.PageCount);
        for (var page = 0; page < clean.PageCount; page++)
        {
            Assert.Empty((await clean.SearchPageAsync(page, "本辦法適用於外匯")).Hits);
            Assert.Empty((await clean.GetItemsAsync(page)).Annotations);
        }
        Assert.NotEmpty((await clean.SearchPageAsync(1, word)).Hits);
        // The highlight itself, which was never saved, is there.
        Assert.True(await RedIn(clean, 1, range.Rects[0]) > 50, "The highlight is missing.");
        await clean.CloseAsync();
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Marked_words_that_also_stand_elsewhere_are_reported()
    {
        var doc = await PdfDocument.OpenAsync(MakeFile());
        var areas = await AreasOf(doc, 0, "Again");
        var repeated = Assert.Single((await doc.FindUnmarkedAsync(areas)).Found);
        Assert.Equal("Again", repeated.Text);
        Assert.Equal(2, Assert.Single(repeated.Hits).Page);
        Assert.Empty((await doc.FindUnmarkedAsync([.. areas, .. await AreasOf(doc, 2, "Again")])).Found);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task The_original_is_never_replaced_and_a_stopped_run_leaves_nothing()
    {
        var doc = await PdfDocument.OpenAsync(MakeFile());
        var areas = await AreasOf(doc, 0, "SECRET1");
        await Assert.ThrowsAsync<PageToolException>(() => doc.SaveRedactedAsync(At("SECRET.pdf"), areas, false));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => doc.SaveRedactedAsync(At("clean.pdf"), areas, true, progress: new Steps(_ => stop.Cancel()), ct: stop.Token));
        await doc.CloseAsync();
        Assert.Equal(["secret.pdf"], Directory.EnumerateFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Turned_pages_are_blackened_in_the_right_place()
    {
        var doc = await PdfDocument.OpenAsync(MakeFile());
        await doc.LoadPageSizesAsync();
        var areas = await AreasOf(doc, 2, "Third page");
        // The check inside compares the place as it is displayed.
        var result = await doc.SaveRedactedAsync(At("clean.pdf"), areas, false);
        Assert.Equal([2], result.Pages);
        var clean = await PdfDocument.OpenAsync(At("clean.pdf"));
        await clean.LoadPageSizesAsync();
        Assert.Equal(200, clean.PageSizes[2].Width, 0.01f);
        await clean.CloseAsync();
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData("a123456789", true)]
    [InlineData("a123456788", false)]
    [InlineData("a800000014", true)]
    [InlineData("ab12345677", true)]
    [InlineData("a12345678", false)]
    public void Identity_numbers_have_a_check_digit(string id, bool valid) => Assert.Equal(valid, PersonalData.HasIdCheckDigit(id));

    [Theory]
    [InlineData("身分證字號：A123456789。", "a123456789", PersonalDataKind.IdNumber)]
    [InlineData("手機 0912-345-678", "0912-345-678", PersonalDataKind.Mobile)]
    [InlineData("行動電話+886 912345678", "+886 912345678", PersonalDataKind.Mobile)]
    [InlineData("電話：(02)2345-6789 分機 123", "(02)2345-6789分機123", PersonalDataKind.Phone)]
    [InlineData("請寄 Some.One@example.com.tw，謝謝", "some.one@example.com.tw", PersonalDataKind.Email)]
    [InlineData("卡號 4111 1111 1111 1111", "4111 1111 1111 1111", PersonalDataKind.Card)]
    [InlineData("帳號：012-345-678901", "012-345-678901", PersonalDataKind.Account)]
    [InlineData("撥入 00123456789012 內", "00123456789012", PersonalDataKind.Account)]
    [InlineData("統一編號：12345678", "12345678", PersonalDataKind.TaxId)]
    [InlineData("護照號碼 312345678", "312345678", PersonalDataKind.Passport)]
    [InlineData("住臺北市中正區範例路一段12號3樓之1，", "臺北市中正區範例路一段12號3樓之1", PersonalDataKind.Address)]
    [InlineData("出生日期：民國80年1月2日", "民國80年1月2日", PersonalDataKind.Birthday)]
    [InlineData("姓名：王小明 性別：男", "王小明", PersonalDataKind.Name)]
    [InlineData("姓名 王小明 性別 男", "王小明", PersonalDataKind.Name)]
    [InlineData("信箱 a123456789@example.com 備用", "a123456789@example.com", PersonalDataKind.Email)]
    [InlineData("申請人 王小明 性別 男", "王小明", PersonalDataKind.Name)]
    [InlineData("戶名　陳大文", "陳大文", PersonalDataKind.Name)]
    [InlineData("4111-1111-1111-1111 12/28", "4111-1111-1111-1111", PersonalDataKind.Card)]
    [InlineData("4111 1111 1111 1111 12/28 500", "4111 1111 1111 1111", PersonalDataKind.Card)]
    [InlineData("123456789012 5,000", "123456789012", PersonalDataKind.Account)]
    public void Personal_data_is_found(string text, string expected, PersonalDataKind kind)
    {
        var folded = FoldedText.FoldQuery(text);
        var match = Assert.Single(PersonalData.Find(folded));
        Assert.Equal((expected, kind), (folded.Substring(match.Start, match.Length), match.Kind));
    }

    [Theory]
    [InlineData("金額 1,234,567,890 元，日期 2026-12-24，第 12345678 號")]
    [InlineData("利率 1.2345678901 與比率 0.1234567890123")]
    [InlineData("本公司地址與電話請見官網")]
    [InlineData("申請人應檢附證明文件，聯絡人資料另附")]
    [InlineData("請填寫姓名及聯絡方式，戶名須與證件相符")]
    public void Ordinary_numbers_are_not_personal_data(string text) => Assert.Empty(PersonalData.Find(FoldedText.FoldQuery(text)));

    [Fact]
    public async Task Areas_without_a_size_are_refused()
    {
        var doc = await PdfDocument.OpenAsync(MakeFile());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(50, 50, -20, 10))], allPictures: false));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(50, 50, 20, double.NaN))], allPictures: false));
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData(1, 200)]
    [InlineData(200, 1)]
    [InlineData(0.2, 0.2)]
    [InlineData(3, 3)]
    public async Task Very_narrow_areas_are_black_too(double width, double height)
    {
        var doc = await PdfDocument.OpenAsync(MakeFile());
        var result = await doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(60.3, 60.3, width, height))], allPictures: false);
        Assert.Equal([0], result.Pages);
        await doc.CloseAsync();
    }

    [Fact]
    public void A_file_that_is_a_link_is_listed_only_when_it_may_be_followed()
    {
        Directory.CreateDirectory(At("in"));
        File.WriteAllText(At("outside.pdf"), "");
        File.WriteAllText(At("in/a.pdf"), "");
        File.WriteAllText(At("in/c.pdf"), "");
        File.CreateSymbolicLink(At("in/b.pdf"), At("outside.pdf"));
        File.CreateSymbolicLink(At("in/b2-broken.pdf"), At("nowhere.pdf"));
        string[] all = ["a.pdf", "b.pdf", "b2-broken.pdf", "c.pdf"], links = ["b.pdf", "b2-broken.pdf"];
        var problems = new List<FileSearch>();
        var asked = new List<string>();
        IEnumerable<string?> List(bool? answer) => FolderSearch.ListFiles(At("in"), true, problems, default,
            answer is { } may ? path => { asked.Add(Path.GetFileName(path)); return may; } : null).Select(Path.GetFileName);

        Assert.Equal(all, List(null));
        Assert.Equal(all, List(true));
        Assert.Equal(links, asked);
        Assert.Empty(problems);

        asked.Clear();
        Assert.Equal(["a.pdf", "c.pdf"], List(false));
        Assert.Equal(links, asked);
        Assert.Equal(links, problems.Select(p => Path.GetFileName(p.Path)));
        Assert.All(problems, p => Assert.IsType<IOException>(p.Problem));
    }

    [Fact]
    public async Task A_second_folder_search_reads_the_new_contents_behind_a_link()
    {
        var target = MakeFile("test.pdf");
        var stamp = File.GetLastWriteTimeUtc(target);
        var link = At("link.pdf");
        File.CreateSymbolicLink(link, target);
        var search = new FolderSearch();
        async Task<FileSearch> Find(string text)
        {
            var found = new List<FileSearch>();
            await foreach (var file in search.SearchAsync(text, [link], TestContext.Current.CancellationToken)) found.Add(file);
            return Assert.Single(found);
        }
        Assert.Empty((await Find("Final")).Hits);
        var bytes = await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken);
        var before = Encoding.Latin1.GetString(bytes);
        var after = before.Replace("Again", "Final", StringComparison.Ordinal);
        Assert.NotEqual(before, after);
        await File.WriteAllBytesAsync(target, Encoding.Latin1.GetBytes(after), TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(target, stamp);
        var changed = await Find("Final");
        Assert.Null(changed.Problem);
        Assert.NotEmpty(changed.Hits);
    }

    [Fact]
    public async Task A_folder_is_searched_with_its_subfolders()
    {
        Directory.CreateDirectory(At("in/side"));
        MakeFile("in/one.pdf");
        MakeFile("in/side/two.PDF");
        File.WriteAllText(At("in/side/broken.pdf"), "no pdf");
        File.WriteAllText(At("in/other.txt"), "Again");
        var problems = new List<FileSearch>();
        Assert.Single(FolderSearch.ListFiles(At("in"), false, problems, default));
        var files = FolderSearch.ListFiles(At("in"), true, problems, default);
        Assert.Empty(problems);
        Assert.Equal(3, files.Count);

        var search = new FolderSearch();
        async Task<List<FileSearch>> Find(string text)
        {
            var results = new List<FileSearch>();
            await foreach (var result in search.SearchAsync(text, files)) results.Add(result);
            return results;
        }
        for (var round = 0; round < 2; round++)
        {
            var results = await Find("again");
            Assert.Equal(files, results.Select(r => r.Path));
            Assert.Equal([2, 0, 2], results.OrderBy(r => r.Path == files[0] ? 0 : r.Problem is null ? 2 : 1).Select(r => r.Hits.Count));
            Assert.IsType<PdfOpenException>(Assert.Single(results, r => r.Problem is not null).Problem);
        }
        Assert.All(await Find("nowhere"), r => Assert.Empty(r.Hits));
        Assert.Empty(await Find("  "));

        // A file that changed is read again.
        File.Delete(At("in/one.pdf"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "features.pdf"), At("in/one.pdf"));
        Assert.NotEmpty((await Find("外匯風險"))[0].Hits);

        FileSearch? gone = null;
        FolderSearch.ListFiles(At("missing"), true, problems, default);
        gone = Assert.Single(problems);
        Assert.IsType<DirectoryNotFoundException>(gone.Problem);

        // Stopping halfway does not keep files open or lose the next search.
        await foreach (var _ in search.SearchAsync("again", files)) break;
        Assert.Equal(3, (await Find("page")).Count);
    }
}
