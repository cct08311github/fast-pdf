using System.IO.Compression;
using System.Xml.Linq;
using FastPdf.Engine;
using FastPdf.Engine.Markups;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Writing highlights and notes to Word and Excel.</summary>
public sealed class MarkupTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main", S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly PdfColor Yellow = new(255, 225, 60), Green = new(140, 224, 140);

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static XElement Part(MemoryStream file, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(file.ToArray()));
        using var stream = zip.GetEntry(name)!.Open();
        return XDocument.Load(stream).Root!;
    }

    /// <summary>A document with a long highlight over two lines, an underline and two notes.</summary>
    private static async Task<IReadOnlyList<Markup>> Marked()
    {
        var document = await PdfDocument.OpenAsync(Fixture("contract-old.pdf"));
        try
        {
            var second = (await document.SelectTextAsync(0, (62, 394), (110, 416), TestContext.Current.CancellationToken))!;
            Assert.True(second.Rects.Count > 1);
            await document.AddNoteAsync(1, (300, 300), "=1+1\n請法務確認 <第二行> & _x0041_", Yellow, "審閱者");
            await document.AddMarkupAsync(second, AnnotationKind.Highlight, Green, "審閱者");
            await document.AddMarkupAsync((await document.SelectTextAsync(0, (62, 80), (300, 80), TestContext.Current.CancellationToken))!, AnnotationKind.Underline, Yellow, "");
            await document.AddNoteAsync(2, (100, 100), "", Yellow, "");
            return await MarkupList.ReadAsync(document, ct: TestContext.Current.CancellationToken);
        }
        finally { await document.CloseAsync(); }
    }

    [Fact]
    public async Task Marks_are_read_with_all_of_their_text()
    {
        var marks = await Marked();
        // From top to bottom, and an empty note is no use.
        Assert.Equal([(0, AnnotationKind.Underline), (0, AnnotationKind.Highlight), (1, AnnotationKind.Note)], marks.Select(m => (m.Page, m.Kind)));
        Assert.StartsWith("第一條　本契約由甲方與乙方", marks[0].Text);
        // More than the list beside the document shows, in one piece.
        Assert.StartsWith("第二條　乙方應於簽約後 30 日內完成系統安裝，並提供操作手冊及教育訓練至少", marks[1].Text);
        Assert.DoesNotContain("本項說明", marks[1].Text);
        Assert.DoesNotContain('\n', marks[1].Text);
        Assert.Equal(("審閱者", Green), (marks[1].Author, marks[1].Color!.Value));
        Assert.Equal("=1+1\n請法務確認 <第二行> & _x0041_", marks[2].Contents);
    }

    [Fact]
    public async Task Excel_gets_one_row_for_each_mark_and_no_formula()
    {
        var file = new MemoryStream();
        MarkupList.WriteExcel(file, await Marked());
        var sheet = Part(file, "xl/worksheets/sheet1.xml");
        var rows = sheet.Descendants(S + "row").Select(r => r.Elements(S + "c").Select(c => c.Value).ToArray()).ToArray();
        Assert.Equal(["頁碼", "種類", "原文", "筆記", "作者"], rows[0]);
        Assert.Equal(4, rows.Length);
        Assert.Equal(["2", "便利貼", "", "=1+1\n請法務確認 <第二行> & _x005F_x0041_", "審閱者"], rows[3]);
        Assert.Empty(sheet.Descendants(S + "f"));
        Assert.All(sheet.Descendants(S + "c").Where(c => !((string)c.Attribute("r")!).StartsWith('A')), c => Assert.Equal("inlineStr", (string)c.Attribute("t")!));
        Assert.Contains("FF8CE08C", Part(file, "xl/styles.xml").ToString());
    }

    [Fact]
    public async Task Word_gets_a_table()
    {
        var file = new MemoryStream();
        MarkupList.WriteWord(file, "委外合作契約書", await Marked());
        var body = Part(file, "word/document.xml");
        var rows = body.Descendants(W + "tr").Select(r => r.Elements(W + "tc").Select(c => string.Join('\n', c.Elements(W + "p").Select(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value))))).ToArray()).ToArray();
        Assert.Equal(["頁碼", "種類", "原文", "筆記", "作者"], rows[0]);
        Assert.Equal("=1+1\n請法務確認 <第二行> & _x0041_", rows[3][3]);
        Assert.Contains("委外合作契約書　重點整理", body.Value);
    }

    [Fact]
    public async Task A_document_that_forbids_copying_is_refused()
    {
        var document = await PdfDocument.OpenAsync(Fixture("locked.pdf"));
        try
        {
            if (document.CanCopyText) Assert.Skip("The file allows copying.");
            await Assert.ThrowsAsync<InvalidOperationException>(() => MarkupList.ReadAsync(document, ct: TestContext.Current.CancellationToken));
        }
        finally { await document.CloseAsync(); }
    }

    [Fact]
    public void Odd_text_still_makes_a_readable_file()
    {
        Markup[] marks = [new(0, AnnotationKind.Highlight, null, "\u0001\uD800壞\uFFFF字", new string('長', 40_000), "a\"b")];
        var (excel, word) = (new MemoryStream(), new MemoryStream());
        MarkupList.WriteExcel(excel, marks);
        MarkupList.WriteWord(word, "<&>", marks);
        Assert.InRange(Part(excel, "xl/worksheets/sheet1.xml").Descendants(S + "c").Max(c => c.Value.Length), 32_000, 32_767);
        Assert.Contains("壞", Part(word, "word/document.xml").Value);
        MarkupList.WriteExcel(excel = new MemoryStream(), []);
        Assert.Single(Part(excel, "xl/worksheets/sheet1.xml").Descendants(S + "row"));
    }
}
