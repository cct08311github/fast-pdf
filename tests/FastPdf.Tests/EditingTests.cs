using System.Runtime.InteropServices;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Changing what is on a page, forms and watermarks. Most of these need qpdf: set FASTPDF_TEST_QPDF to its full path.</summary>
public sealed class EditingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf 編輯").FullName;
    private static readonly PdfColor Red = new(200, 0, 0), White = new(255, 255, 255);
    internal static readonly FontData Font = LoadFont();

    public void Dispose() => Directory.Delete(_dir, true);

    private static FontData LoadFont()
    {
        string[] places = [@"C:\Windows\Fonts\msjh.ttc", @"C:\Windows\Fonts\msyh.ttc", @"C:\Windows\Fonts\simsun.ttc", "/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc", @"C:\Windows\Fonts\arial.ttf"];
        var path = places.First(File.Exists);
        return FontData.FromFile("test", File.ReadAllBytes(path), 0) ?? throw new InvalidOperationException(path);
    }

    private static double Width(string text) => text.Sum(c => c < 128 ? 0.55 : 1.0);
    private static readonly List<string> Asked = [];

    private static IReadOnlyList<FontRun> Choose(string text, string like, bool bold, bool serif)
    {
        lock (Asked) Asked.Add(text);
        return [new FontRun(text, Font, Width(text))];
    }

    private async Task<PdfDocument> Open(string name)
    {
        var tool = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(string.IsNullOrEmpty(tool), "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = new Qpdf(tool!);
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", name), path, true);
        return await PdfDocument.OpenAsync(path);
    }

    private async Task<PdfDocument> SaveAndReopen(PdfDocument doc)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
        await doc.SaveAsAsync(path, overwrite: false);
        await doc.CloseAsync();
        if (Environment.GetEnvironmentVariable("FASTPDF_TEST_KEEP") is { Length: > 0 } keep)
            File.Copy(path, Path.Combine(keep, $"{TestContext.Current.TestMethod!.MethodName}-{Guid.NewGuid().ToString("N")[..4]}.pdf"));
        return await PdfDocument.OpenAsync(path);
    }

    private static async Task<string> TextOf(PdfDocument doc, int page = 0) => (await doc.GetTextAsync((await doc.SelectPageAsync(page))!)).Replace("\r\n", "\n");

    private static async Task<uint[]> Draw(PdfDocument doc, int page = 0)
    {
        var (w, h) = ((int)doc.PageSizes[page].Width, (int)doc.PageSizes[page].Height);
        var pixels = GC.AllocateArray<uint>(w * h, pinned: true);
        await doc.RenderAsync(page, new RenderArea(w, h, 0, 0, w, h), Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), w * 4, PdfPriority.Visible);
        return pixels;
    }

    private static int CountRed(uint[] pixels) => pixels.Count(p => (p >> 16 & 255) > 150 && (p >> 8 & 255) < 90 && (p & 255) < 90);

    private static async Task<TextLine> Line(PdfDocument doc, string part, int page = 0) =>
        Assert.Single((await doc.GetContentAsync(page)).Lines, l => l.Text.Contains(part));

    [Theory]
    [InlineData("writer.pdf")]
    [InlineData("browser.pdf")]
    public async Task Lines_are_read_whole(string file)
    {
        var doc = await Open(file);
        var line = await Line(doc, "本公司");
        Assert.Equal("本公司第一季營收為 1,234,500 元，較去年同期成長百分之五。合約日期為 2025 年 3 月 12 日。", line.Text.Trim());
        Assert.Equal("The total amount is 98,700 dollars, office files.", (await Line(doc, "total")).Text.Trim());
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData("writer.pdf", "本公司", "2025", "2043", "")]
    [InlineData("writer.pdf", "本公司", "2025", "2068", "6")]
    [InlineData("browser.pdf", "本公司", "2025", "2068", "6")]
    [InlineData("writer.pdf", "本公司", "百分之五", "百分之二十八", "二十八")]
    [InlineData("browser.pdf", "本公司", "百分之五", "百分之五，優於預期", "優於預")]
    [InlineData("writer.pdf", "本公司", "本公司第一季", "", "")]
    [InlineData("browser.pdf", "total", "98,700", "7,898", "")]
    [InlineData("writer.pdf", "total", "office files", "budget", "")]
    [InlineData("browser.pdf", "年度報告", "年度報告 2025 年", "", "")]
    [InlineData("shapes.pdf", "說明", "說明文字", "說明", "")]
    public async Task Words_in_a_line_can_change(string file, string find, string old, string now, string missing)
    {
        var doc = await Open(file);
        var before = await TextOf(doc);
        var line = await Line(doc, find);
        var wanted = line.Text.Replace(old, now);
        lock (Asked) Asked.Clear();
        await doc.ChangeLineAsync(line, wanted, Choose);
        if (missing.Length > 0) lock (Asked) Assert.Contains(missing, string.Concat(Asked));
        if (wanted.Trim().Length > 0) Assert.Equal(wanted.Trim(), (await Line(doc, wanted.Trim()[..Math.Min(6, wanted.Trim().Length)])).Text.Trim());

        var saved = await SaveAndReopen(doc);
        var after = await TextOf(saved);
        Assert.Equal(before.Replace(line.Text.Trim(), wanted.Trim()).Replace(" ", "").Replace("\n", ""), after.Replace(" ", "").Replace("\n", ""));
        await saved.CloseAsync();
    }

    [Fact]
    public async Task A_change_can_be_undone_and_repeated()
    {
        var doc = await Open("writer.pdf");
        var before = await Draw(doc);
        await doc.ChangeLineAsync(await Line(doc, "本公司"), "完全不同的一行", Choose);
        await doc.ChangeLineAsync(await Line(doc, "完全不同"), "完全不同的兩行", Choose);
        await doc.ChangeLineAsync(await Line(doc, "total"), "", Choose);
        Assert.True(doc.IsModified);
        for (var i = 0; i < 3; i++) Assert.Equal(new PageChange(0, false), await doc.UndoAsync());
        Assert.False(doc.IsModified);
        Assert.Equal(before, await Draw(doc));
        for (var i = 0; i < 3; i++) await doc.RedoAsync();
        var text = await TextOf(doc);
        Assert.Contains("完全不同的兩行", text);
        Assert.DoesNotContain("total", text);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task The_oldest_steps_are_dropped_but_the_newest_stay()
    {
        var doc = await Open("writer.pdf");
        for (var i = 0; i < 24; i++) await doc.ChangeLineAsync(await Line(doc, i == 0 ? "total" : $"amount {i - 1}"), $"The amount {i} end", Choose);
        var steps = 0;
        while (await doc.UndoAsync() is not null) steps++;
        Assert.Equal(20, steps);
        Assert.True(doc.IsModified);
        Assert.Contains("amount 3 end", await TextOf(doc));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task An_old_line_is_refused_after_another_change()
    {
        var doc = await Open("writer.pdf");
        var line = await Line(doc, "本公司");
        await doc.ChangeLineAsync(await Line(doc, "total"), "", Choose);
        await Assert.ThrowsAsync<ContentChangeException>(() => doc.ChangeLineAsync(line, "x", Choose));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Pictures_can_move_and_go_and_the_rest_stays()
    {
        var doc = await Open("shapes.pdf");
        var image = Assert.Single((await doc.GetContentAsync(0)).Images, i => i.Bounds.Width is > 60 and < 130 && i.Bounds.Height is > 40 and < 90);
        var before = CountRed(await Draw(doc));
        var target = new PageRect(300, 500, image.Bounds.Width * 1.5, image.Bounds.Height * 1.5);
        await doc.MoveImageAsync(image, target);
        var moved = Assert.Single((await doc.GetContentAsync(0)).Images, i => Math.Abs(i.Bounds.X - 300) < 1);
        Assert.Equal(target.Width, moved.Bounds.Width, 1.0);
        Assert.Equal(500, moved.Bounds.Y, 1.0);
        Assert.True(CountRed(await Draw(doc)) > before);
        await doc.RemoveImageAsync(moved);
        var saved = await SaveAndReopen(doc);
        Assert.DoesNotContain((await saved.GetContentAsync(0)).Images, i => i.Bounds.Width is > 60 and < 250 && i.Bounds.X > 250);
        Assert.True(CountRed(await Draw(saved)) < before);
        await saved.CloseAsync();
    }

    private static PlacedText Box(int page, string text, PdfColor? cover = null) => new(page, "", new PageRect(100, 300, 200, 40), text, 16, Red, cover, false);
    private static PlacedRun[] Runs(string text) => [new PlacedRun(new FontRun(text, Font, Width(text)), 2, 20)];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Placed_text_is_upright_and_can_be_changed_after_saving(int page)
    {
        var doc = await Open("features.pdf");
        await doc.PlaceTextAsync(Box(page, "加上的字 New", White), Runs("加上的字 New"));
        await doc.PlaceTextAsync(Box(page, "第二段") with { Bounds = new PageRect(100, 400, 200, 40) }, Runs("第二段"));
        var saved = await SaveAndReopen(doc);
        var items = (await saved.GetContentAsync(page)).Placed;
        Assert.Equal(["加上的字 New", "第二段"], items.Select(i => i.Text));
        Assert.Equal(White, items[0].Cover);
        var hit = Assert.Single((await saved.SearchPageAsync(page, "加上的字")).Hits);
        Assert.Equal(102, hit.Rects[0].X, 3.0);
        Assert.InRange(hit.Rects[0].Y, 300, 322);
        Assert.True(hit.Rects[0].Width > 2 * hit.Rects[0].Height);

        await saved.ChangePlacedAsync(items[0], items[0] with { Text = "改過" }, Runs("改過"));
        Assert.Equal(["改過", "第二段"], (await saved.GetContentAsync(page)).Placed.Select(i => i.Text).Order());
        await saved.ChangePlacedAsync((await saved.GetContentAsync(page)).Placed.Single(i => i.Text == "第二段"), null, []);
        await saved.UndoAsync();
        await saved.UndoAsync();
        Assert.Equal(["加上的字 New", "第二段"], (await saved.GetContentAsync(page)).Placed.Select(i => i.Text));
        await saved.RedoAsync();
        await saved.RedoAsync();
        var last = await SaveAndReopen(saved);
        Assert.Equal(["改過"], (await last.GetContentAsync(page)).Placed.Select(i => i.Text));
        Assert.DoesNotContain("加上的字", await TextOf(last, page));
        await last.CloseAsync();
    }

    [Fact]
    public async Task Placed_text_leaves_complicated_pages_alone_also_after_other_changes()
    {
        var doc = await Open("shapes.pdf");
        var item = await doc.PlaceTextAsync(Box(0, "一") with { Bounds = new PageRect(300, 600, 100, 30) }, Runs("一"));
        await doc.ChangeLineAsync(await Line(doc, "說明"), "圖下面的說明", Choose);
        // The page keeps its gradient, or this would be refused.
        await doc.ChangePlacedAsync((await doc.GetContentAsync(0)).Placed.Single(), item with { Text = "二" }, Runs("二"));
        await doc.ChangePlacedAsync((await doc.GetContentAsync(0)).Placed.Single(), null, []);
        Assert.Empty((await doc.GetContentAsync(0)).Placed);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_file_that_lacks_a_page_refuses_new_text_but_can_be_marked_and_saved()
    {
        // The missing page can have the number that a part of the new font gets, which then stands where a page should be.
        for (var number = 4; number <= 12; number++)
        {
            var path = Path.Combine(_dir, "missing page.pdf");
            File.WriteAllText(path, $"""
                %PDF-1.7
                1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj
                2 0 obj << /Type /Pages /Count 3 /Kids [3 0 R {number} 0 R] >> endobj
                3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] >> endobj
                trailer << /Root 1 0 R /Size 4 >>
                %%EOF
                """);
            var doc = await PdfDocument.OpenAsync(path);
            Assert.Equal(3, doc.PageCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() => doc.PlaceTextAsync(Box(0, "加上的字"), Runs("加上的字")));
            Assert.False(doc.IsModified);
            await doc.AddNoteAsync(0, (50, 50), "note", Red, "test");
            doc = await SaveAndReopen(doc);
            Assert.Single((await doc.GetItemsAsync(0)).Annotations);
            Assert.Empty((await doc.GetContentAsync(0)).Placed);
            await doc.CloseAsync();
        }
    }

    [Fact]
    public async Task Fonts_are_cut_down_and_stay_usable_between_saves()
    {
        var doc = await Open("features.pdf");
        await doc.PlaceTextAsync(Box(0, "甲乙"), Runs("甲乙"));
        var path = Path.Combine(_dir, "one.pdf");
        await doc.SaveAsAsync(path, overwrite: false);
        Assert.True(new FileInfo(path).Length < 200_000);
        await doc.PlaceTextAsync(Box(0, "丙丁戊") with { Bounds = new PageRect(100, 400, 200, 40) }, Runs("丙丁戊"));
        var saved = await SaveAndReopen(doc);
        var pixels = await Draw(saved);
        var row = (int)saved.PageSizes[0].Width;
        // Both texts are really drawn.
        Assert.True(CountRed(pixels[(300 * row)..(340 * row)]) > 30);
        Assert.True(CountRed(pixels[(400 * row)..(440 * row)]) > 30);
        await saved.CloseAsync();
    }

    [Fact]
    public async Task Content_stays_after_annotations_and_the_other_way_round()
    {
        var doc = await Open("writer.pdf");
        await doc.AddNoteAsync(0, (400, 400), "筆記", Red, "x");
        await doc.ChangeLineAsync(await Line(doc, "total"), "The total", Choose);
        await doc.AddNoteAsync(0, (450, 400), "筆記二", Red, "x");
        await doc.DeleteAsync((await doc.GetItemsAsync(0)).Annotations[0]);
        var saved = await SaveAndReopen(doc);
        Assert.Equal("筆記二", Assert.Single((await saved.GetItemsAsync(0)).Annotations).Contents);
        Assert.DoesNotContain("98,700 dollars", await TextOf(saved));
        await saved.CloseAsync();
    }

    [Fact]
    public async Task A_protected_file_cannot_be_changed()
    {
        var doc = await Open("locked.pdf");
        Assert.False(doc.CanEditContent);
        Assert.False(doc.CanFillForm);
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.PlaceTextAsync(Box(0, "x"), Runs("x")));
        await doc.CloseAsync();
    }

    // Forms

    private static async Task<FormField> Field(PdfDocument doc, string name, int nth = 0, int page = 0) =>
        (await doc.GetFieldsAsync(page)).Where(f => f.Name == name).ElementAt(nth);

    [Fact]
    public async Task A_form_can_be_filled_and_undone()
    {
        var doc = await Open("form.pdf");
        Assert.True(doc.CanFillForm);
        await doc.SetFieldTextAsync(await Field(doc, "name"), "王小明 Ming");
        await doc.SetFieldTextAsync(await Field(doc, "notes"), "第一行\n第二行");
        await doc.ToggleFieldAsync(await Field(doc, "agree"));
        await doc.ToggleFieldAsync(await Field(doc, "kind", 1));
        await doc.ToggleFieldAsync(await Field(doc, "kind", 0));
        await doc.SetFieldOptionsAsync(await Field(doc, "city"), [2]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await doc.SetFieldTextAsync(await Field(doc, "fixed"), "x"));

        async Task Check(PdfDocument d)
        {
            Assert.Equal("王小明 Ming", (await Field(d, "name")).Value);
            Assert.Equal("王小明 Ming", (await Field(d, "name", page: 1)).Value);
            Assert.Equal("第一行\n第二行", (await Field(d, "notes")).Value.ReplaceLineEndings("\n"));
            Assert.True((await Field(d, "agree")).Checked);
            Assert.True((await Field(d, "kind", 0)).Checked);
            Assert.False((await Field(d, "kind", 1)).Checked);
            Assert.Equal([2], (await Field(d, "city")).Selected);
        }
        await Check(doc);
        await doc.UndoAsync();
        await doc.UndoAsync();
        Assert.Equal([0], (await Field(doc, "city")).Selected);
        Assert.True((await Field(doc, "kind", 1)).Checked);
        for (var i = 0; i < 4; i++) await doc.UndoAsync();
        Assert.All(await doc.GetFieldsAsync(0), f => Assert.False(f.Checked));
        Assert.Equal("", (await Field(doc, "name")).Value);
        Assert.False(doc.IsModified);
        while (doc.CanRedo) await doc.RedoAsync();
        var saved = await SaveAndReopen(doc);
        await Check(saved);
        await saved.CloseAsync();
    }

    /// <summary>How many dark points a field has, without its border.</summary>
    private static async Task<int> Ink(PdfDocument doc, int page)
    {
        var box = (await Field(doc, "name", page: page)).Bounds;
        var pixels = await Draw(doc, page);
        var (width, height) = ((int)doc.PageSizes[page].Width, (int)doc.PageSizes[page].Height);
        var count = 0;
        for (var y = (int)box.Y + 3; y < (int)(box.Y + box.Height) - 3; y++)
            for (var x = (int)box.X + 3; x < (int)(box.X + box.Width) - 3; x++)
                if (y < height && (pixels[y * width + x] & 255) < 110) count++;
        return count;
    }

    [Fact]
    public async Task A_field_on_two_pages_shows_its_text_on_both()
    {
        var doc = await Open("form.pdf");
        Assert.Equal((0, 0), (await Ink(doc, 0), await Ink(doc, 1)));
        await doc.SetFieldTextAsync(await Field(doc, "name"), "王小明 Ming");
        Assert.True(await Ink(doc, 0) > 20, "typed, this page");
        Assert.True(await Ink(doc, 1) > 20, "typed, other page");
        await doc.UndoAsync();
        Assert.Equal((0, 0), (await Ink(doc, 0), await Ink(doc, 1)));
        await doc.RedoAsync();
        Assert.True(await Ink(doc, 0) > 20, "redone, this page");
        Assert.True(await Ink(doc, 1) > 20, "redone, other page");
        var saved = await SaveAndReopen(doc);
        Assert.True(await Ink(saved, 0) > 20, "saved, this page");
        Assert.True(await Ink(saved, 1) > 20, "saved, other page");
        await saved.CloseAsync();
    }

    // Watermarks

    private static IReadOnlyList<WatermarkMark> Mark(PageSize size) =>
        [new WatermarkMark([new FontRun("機密", Font, 2)], null, size.Width / 2 - 60, size.Height / 2, 0, 60, Red, 1)];

    [Theory]
    [InlineData("features.pdf")]
    [InlineData("E_enc.pdf")]
    [InlineData("big.pdf")]
    public async Task A_watermark_is_added_to_the_chosen_pages(string file)
    {
        var doc = await Open(file);
        var before = CountRed(await Draw(doc));
        await doc.AddWatermarkAsync(Mark, [0, 1], under: false);
        Assert.Equal(new PageChange(0, true), await doc.UndoAsync());
        Assert.Equal(before, CountRed(await Draw(doc)));
        await doc.RedoAsync();
        var saved = await SaveAndReopen(doc);
        for (var page = 0; page < 2; page++)
        {
            Assert.True(CountRed(await Draw(saved, page)) > before + 200);
            var hit = Assert.Single((await saved.SearchPageAsync(page, "機密")).Hits);
            var size = saved.PageSizes[page];
            Assert.Equal(size.Width / 2 - 60, hit.Rects[0].X, 6.0);
            Assert.Equal(size.Height / 2 - 20, hit.Rects[0].Y + hit.Rects[0].Height / 2, 12.0);
            Assert.True(hit.Rects[0].Width > hit.Rects[0].Height);
        }
        if (saved.PageCount > 2) Assert.Empty((await saved.SearchPageAsync(2, "機密")).Hits);
        await saved.CloseAsync();
    }

    [Fact]
    public async Task A_picture_watermark_shares_its_data_and_is_see_through()
    {
        var doc = await Open("big.pdf");
        var pixels = new byte[200 * 100 * 4];
        new Random(1).NextBytes(pixels);
        for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = ((byte)(pixels[i] / 8), (byte)(pixels[i + 1] / 8), 255, 255);
        var image = new WatermarkImage(pixels, 200, 100);
        await doc.AddWatermarkAsync(
            size => [new WatermarkMark([], image, 100, 700, 30, 200, Red, 0.5), .. Enumerable.Range(0, 60).Select(i => new WatermarkMark([], image, 20, 10 + 9 * i, 0, 16, Red, 0.5))],
            [.. Enumerable.Range(0, doc.PageCount)], under: false);
        var saved = await SaveAndReopen(doc);
        Assert.True(new FileInfo(saved.FilePath).Length < 6_600_000);
        var shown = await Draw(saved, 7);
        Assert.True(shown.Count(p => (p >> 16 & 255) > 240 && (p >> 8 & 255) is > 110 and < 160 && (p & 255) is > 110 and < 160) > 3000);
        await saved.CloseAsync();
    }
}
