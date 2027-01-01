using System.Runtime.InteropServices;
using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Search, contents, links, annotations and saving.</summary>
public sealed class FeatureTests : IDisposable
{
    private static readonly PdfColor Yellow = new(255, 230, 60), Green = new(120, 220, 120);
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Copy(string name)
    {
        var path = Path.Combine(_dir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", name), path);
        return path;
    }

    private Task<PdfDocument> Open(string name, string? password = null) => PdfDocument.OpenAsync(Copy(name), password);

    private static async Task<int> Pixels(PdfDocument doc, int page, Func<int, int, int, bool> match, bool annotations = true, int turns = 0)
    {
        var size = doc.PageSizes[page];
        var (w, h) = turns % 2 == 0 ? ((int)size.Width, (int)size.Height) : ((int)size.Height, (int)size.Width);
        var pixels = GC.AllocateArray<uint>(w * h, pinned: true);
        await doc.RenderAsync(page, new RenderArea(w, h, 0, 0, w, h, turns), Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), w * 4, PdfPriority.Visible, annotations: annotations);
        return pixels.Count(p => match((int)(p >> 16 & 255), (int)(p >> 8 & 255), (int)(p & 255)));
    }

    private static bool IsYellow(int r, int g, int b) => r > 200 && g > 180 && b < 100;
    private static bool IsGreen(int r, int g, int b) => g > 200 && r < 160 && b < 160;

    private static async Task<TextRange> FirstLine(PdfDocument doc, int page = 0)
    {
        if (page > 0) return (await doc.SelectPageAsync(page))!;
        var hit = Assert.Single((await doc.SearchPageAsync(page, "本辦法適用於外匯")).Hits);
        var r = hit.Rects[0];
        var range = await doc.SelectTextAsync(page, (r.X + 2, r.Y + r.Height / 2), (r.X + r.Width - 2, r.Y + r.Height / 2));
        return range!;
    }

    [Theory]
    [InlineData("風險管理", 1)]
    [InlineData("外匯風險", 1)]
    [InlineData("ABC123", 0)]
    [InlineData("abc 123", 1)]
    [InlineData("ａｂｃ", 2)]
    [InlineData("INTEREST rate", 2)]
    [InlineData("沒有這個", 0)]
    [InlineData("  ", 0)]
    public async Task Search_ignores_width_case_and_line_breaks(string query, int expected)
    {
        var doc = await Open("features.pdf");
        for (var round = 0; round < 2; round++)
        {
            var found = await doc.SearchPageAsync(0, query);
            Assert.True(found.HasText);
            Assert.Equal(expected, found.Hits.Count);
            foreach (var hit in found.Hits)
            {
                Assert.All(hit.Rects, r => Assert.True(r.Width > 1 && r.Y is > 50 and < 220));
                Assert.NotEmpty(hit.Rects);
                var shown = hit.Snippet.Substring(hit.MatchStart, hit.MatchLength);
                Assert.Equal(FoldedText.FoldQuery(query), FoldedText.FoldQuery(shown));
            }
        }
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_match_across_two_lines_has_one_rectangle_per_line()
    {
        var doc = await Open("features.pdf");
        var hit = Assert.Single((await doc.SearchPageAsync(0, "外匯風險管理")).Hits);
        Assert.Equal(2, hit.Rects.Count);
        Assert.True(hit.Rects[1].Y > hit.Rects[0].Y);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_page_without_text_says_so()
    {
        var doc = await Open("features.pdf");
        Assert.False((await doc.SearchPageAsync(2, "a")).HasText);
        Assert.Null(await doc.SelectPageAsync(2));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Text_can_be_copied_when_the_file_allows_it()
    {
        var doc = await Open("features.pdf");
        Assert.Equal("本辦法適用於外匯", await doc.GetTextAsync(await FirstLine(doc)));
        Assert.Contains("Interest Rate Swap", await doc.GetTextAsync((await doc.SelectPageAsync(0))!));
        await doc.CloseAsync();
        var locked = await Open("locked.pdf");
        Assert.False(locked.CanCopyText || locked.CanChangePages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => locked.GetTextAsync(new TextRange(0, 0, 1, [])));
        await locked.CloseAsync();
    }

    [Fact]
    public async Task Selecting_from_the_margin_takes_the_nearest_text()
    {
        var doc = await Open("features.pdf");
        var range = await doc.SelectTextAsync(0, (60, 136), (590, 136));
        Assert.StartsWith("Interest Rate Swap", await doc.GetTextAsync(range!));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Contents_and_links_lead_to_the_right_place()
    {
        var doc = await Open("features.pdf");
        var outline = await doc.GetOutlineAsync();
        Assert.Equal([("第一章 總則", 0, 0), ("第一節", 1, 1), ("第二章", 0, 2)], outline.Select(o => (o.Title, o.Level, o.Target!.Page)));

        var links = (await doc.GetItemsAsync(0)).Links;
        Assert.Equal(2, links.Count);
        Assert.Equal(2, links[0].Target!.Page);
        Assert.Equal(542, await doc.LocateAsync(links[0].Target!), 1.0);
        Assert.Equal("https://example.com/a?b=1", links[1].Address);
        Assert.InRange(links[1].Area.Y, 185, 190);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Contents_that_run_in_a_circle_end()
    {
        var doc = await Open("circle.pdf");
        Assert.InRange((await doc.GetOutlineAsync()).Count, 1, 10);
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Annotations_can_be_added_changed_undone_and_saved(int page)
    {
        var doc = await Open("features.pdf");
        var before = (await doc.GetItemsAsync(page)).Annotations.Count;
        var yellowBefore = await Pixels(doc, page, IsYellow);
        var range = await FirstLine(doc, page);
        foreach (var kind in new[] { AnnotationKind.Highlight, AnnotationKind.Underline, AnnotationKind.StrikeOut })
        {
            var mark = await doc.AddMarkupAsync(range, kind, Yellow, "測試");
            Assert.Equal((kind, true, (PdfColor?)Yellow, "測試"), (mark.Kind, mark.Own, mark.Color, mark.Author));
            Assert.Equal(range.Rects[0].X, mark.Rects[0].X, 1.0);
            Assert.Equal(range.Rects[0].Y, mark.Rects[0].Y, 1.0);
        }
        var note = await doc.AddNoteAsync(page, (300, 300), "便利貼\n第二行", Yellow, "測試");
        Assert.Equal((300, 300, "便利貼\n第二行"), ((int)Math.Round(note.Bounds.X), (int)Math.Round(note.Bounds.Y), note.Contents));
        Assert.Contains((page == 0 ? "本辦法適用於外匯" : "Turned page"), (await doc.ListAnnotationsAsync(page))[^2].Excerpt);
        Assert.True(await Pixels(doc, page, IsYellow) > yellowBefore + 100);
        Assert.Equal(0, await Pixels(doc, page, IsYellow, annotations: false));

        await doc.SetColorAsync(note, Green);
        await doc.SetContentsAsync(note, "改過");
        Assert.True(await Pixels(doc, page, IsGreen) > 100);
        await doc.DeleteAsync(note);
        Assert.Equal(before + 3, (await doc.GetItemsAsync(page)).Annotations.Count);

        Assert.Equal(new PageChange(page, false), await doc.UndoAsync());
        await doc.UndoAsync();
        var restored = (await doc.GetItemsAsync(page)).Annotations.Single(a => a.Kind == AnnotationKind.Note && a.Own);
        Assert.Equal(("便利貼\n第二行", (PdfColor?)Green), (restored.Contents, restored.Color));
        await doc.RedoAsync();
        Assert.True(doc.CanRedo);

        await doc.SaveAsync();
        Assert.False(doc.IsModified);
        Assert.Single(Directory.GetFiles(_dir));
        var again = await PdfDocument.OpenAsync(doc.FilePath);
        var saved = (await again.GetItemsAsync(page)).Annotations;
        Assert.Equal(before + 4, saved.Count);
        Assert.Equal(("改過", (PdfColor?)Green), (saved[^1].Contents, saved[^1].Color));
        await again.SetColorAsync(saved[^1], Yellow);
        await again.CloseAsync();

        for (var i = 0; doc.CanUndo; i++) { await doc.UndoAsync(); Assert.InRange(i, 0, 10); }
        Assert.True(doc.IsModified);
        Assert.Equal(before, (await doc.GetItemsAsync(page)).Annotations.Count);
        await doc.SaveAsync();
        Assert.Equal(yellowBefore, await Pixels(doc, page, IsYellow));
        await doc.CloseAsync();
        var last = await PdfDocument.OpenAsync(doc.FilePath);
        Assert.Equal(before, (await last.GetItemsAsync(page)).Annotations.Count);
        await last.CloseAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_note_edited_in_one_card_is_undone_and_redone_in_one_step(int page)
    {
        var doc = await Open("features.pdf");
        async Task CheckNote(PdfDocument document, string text, PdfColor color)
        {
            var note = (await document.GetItemsAsync(page)).Annotations.Single(a => a.Kind == AnnotationKind.Note && a.Own);
            Assert.Equal((text, (PdfColor?)color), (note.Contents, note.Color));
        }

        try
        {
            var note = await doc.AddNoteAsync(page, (300, 300), "原文", Yellow, "測試");
            await doc.SaveAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => doc.UpdateAnnotationAsync(note, "bad\0text", Green));
            await CheckNote(doc, "原文", Yellow);
            Assert.False(doc.IsModified);

            await doc.UpdateAnnotationAsync(note, "修改", Green);
            await CheckNote(doc, "修改", Green);
            Assert.True(doc.IsModified);
            Assert.Equal(new PageChange(page, false), await doc.UndoAsync());
            await CheckNote(doc, "原文", Yellow);
            Assert.False(doc.IsModified);
            Assert.Equal(new PageChange(page, false), await doc.RedoAsync());
            await CheckNote(doc, "修改", Green);
            Assert.False(doc.CanRedo);
            await doc.SaveAsync();
        }
        finally { await doc.CloseAsync(); }

        var again = await PdfDocument.OpenAsync(doc.FilePath);
        try { await CheckNote(again, "修改", Green); }
        finally { await again.CloseAsync(); }
    }

    private static bool HasPlainText(byte[] bytes, string text)
    {
        var wide = Encoding.BigEndianUnicode.GetBytes(text);
        return bytes.AsSpan().IndexOf(wide) >= 0 || bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0
            || Encoding.Latin1.GetString(bytes).Contains(Convert.ToHexString(wide), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Deleted_annotations_are_really_gone_from_the_file()
    {
        var doc = await Open("features.pdf");
        var original = File.ReadAllBytes(doc.FilePath);
        Assert.True(HasPlainText(original, "外部註解"));
        Assert.True(HasPlainText(original, "回覆"));
        var other = (await doc.GetItemsAsync(1)).Annotations.First(a => a.Kind == AnnotationKind.Highlight);
        Assert.Equal((false, "外部註解", "別人"), (other.Own, other.Contents, other.Author));
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SetContentsAsync(other, "x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.UpdateAnnotationAsync(other, "x", Green));
        await doc.DeleteAsync(other);
        var note = await doc.AddNoteAsync(0, (10, 10), "SECRETNOTE", Yellow, "a");
        await doc.DeleteAsync(note);
        Assert.Empty((await doc.GetItemsAsync(1)).Annotations);
        await doc.SaveAsync();
        await doc.CloseAsync();
        var bytes = File.ReadAllBytes(doc.FilePath);
        Assert.Equal(-1, bytes.AsSpan().IndexOf("SECRETNOTE"u8));
        Assert.Equal(-1, bytes.AsSpan().IndexOf("/Popup"u8));
        Assert.False(HasPlainText(bytes, "外部註解"));
        Assert.False(HasPlainText(bytes, "回覆"));
        var again = await PdfDocument.OpenAsync(doc.FilePath);
        try { Assert.Empty((await again.GetItemsAsync(1)).Annotations); }
        finally { await again.CloseAsync(); }
    }

    [Fact]
    public async Task Saving_stops_when_someone_else_changed_the_file()
    {
        var doc = await Open("features.pdf");
        await doc.AddNoteAsync(0, (10, 10), "a", Yellow, "a");
        File.AppendAllText(doc.FilePath, "\n");
        var theirs = File.ReadAllBytes(doc.FilePath);
        await Assert.ThrowsAsync<FileChangedException>(() => doc.SaveAsync());
        Assert.Equal(theirs, File.ReadAllBytes(doc.FilePath));
        Assert.True(doc.IsModified);
        var other = Path.Combine(_dir, "other.pdf");
        await doc.SaveAsAsync(other, overwrite: false);
        Assert.False(doc.IsModified);
        Assert.Equal(other, doc.FilePath);
        await doc.AddNoteAsync(0, (50, 50), "b", Yellow, "a");
        await doc.SaveAsync();
        await Assert.ThrowsAsync<IOException>(() => doc.SaveAsAsync(other, overwrite: false));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Signed_file_is_only_saved_as_another_file()
    {
        var doc = await Open("S_signed.pdf");
        var original = File.ReadAllBytes(doc.FilePath);
        await doc.AddNoteAsync(0, (10, 10), "a", Yellow, "a");
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SaveAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SaveAsAsync(doc.FilePath, overwrite: true));
        var signed = doc.FilePath;
        var copy = Path.Combine(_dir, "another.pdf");
        await doc.SaveAsAsync(copy, overwrite: false);
        Assert.Equal(original, File.ReadAllBytes(signed));
        await doc.CloseAsync();
        var again = await PdfDocument.OpenAsync(copy);
        try { Assert.Contains((await again.GetItemsAsync(0)).Annotations, a => a.Own && a.Contents == "a"); }
        finally { await again.CloseAsync(); }
    }

    [Fact]
    public async Task Encrypted_file_stays_encrypted_and_keeps_its_annotations()
    {
        var control = await Open("features.pdf");
        await control.AddNoteAsync(0, (50, 50), "保留 KEEPNOTE", Yellow, "a");
        await control.SaveAsync();
        await control.CloseAsync();
        Assert.True(HasPlainText(File.ReadAllBytes(control.FilePath), "KEEPNOTE"));
        var doc = await Open("E_enc_user.pdf", "usr");
        if (!doc.CanAnnotate)
        {
            await doc.CloseAsync();
            File.Delete(doc.FilePath);
            doc = await Open("E_enc_user.pdf", "own");
        }
        var gone = await doc.AddNoteAsync(0, (10, 10), "刪掉", Yellow, "a");
        await doc.AddNoteAsync(0, (50, 50), "保留 KEEPNOTE", Yellow, "a");
        await doc.DeleteAsync(gone);
        await doc.SaveAsync();
        await doc.CloseAsync();
        Assert.False(HasPlainText(File.ReadAllBytes(doc.FilePath), "KEEPNOTE"));
        await Assert.ThrowsAsync<PdfOpenException>(() => PdfDocument.OpenAsync(doc.FilePath));
        var again = await PdfDocument.OpenAsync(doc.FilePath, "usr");
        Assert.Equal("保留 KEEPNOTE", (await again.GetItemsAsync(0)).Annotations.Single(a => a.Own).Contents);
        await again.CloseAsync();
    }

    [Fact]
    public async Task A_copy_does_not_change_with_the_original()
    {
        var doc = await Open("features.pdf");
        await doc.AddNoteAsync(0, (10, 10), "a", Yellow, "a");
        var copy = await doc.CopyAsync();
        await doc.UndoAsync();
        Assert.True(await Pixels(copy, 0, IsYellow) > 100);
        Assert.Equal(0, await Pixels(doc, 0, IsYellow));
        await copy.CloseAsync();
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_page_can_be_drawn_turned()
    {
        var doc = await Open("features.pdf");
        for (var turns = 0; turns < 4; turns++) Assert.InRange(await Pixels(doc, 2, (r, _, _) => r < 50, turns: turns), 38_000, 42_000);
        await doc.CloseAsync();
    }
}
