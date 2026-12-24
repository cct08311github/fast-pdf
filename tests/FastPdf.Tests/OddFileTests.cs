using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Files that are allowed but unusual, or made to cause trouble.</summary>
public sealed class OddFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Value(string text) => Encoding.Latin1.GetBytes(text);
    private static byte[] Stream(string dictionary, string data) => MadeFile.Stream(dictionary, Encoding.Latin1.GetBytes(data));

    private Task<PdfDocument> Open(string annotations, SortedDictionary<int, byte[]> more, string content = "", string font = "", string catalog = "")
    {
        more[1] = Value($"<< /Type /Catalog /Pages 2 0 R {catalog} >>");
        more[2] = Value("<< /Type /Pages /Count 1 /Kids [3 0 R] >>");
        more[3] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F 5 0 R >> >> /Contents 4 0 R /Annots [{annotations}] >>");
        more[4] = Stream("", content);
        more[5] = Value($"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding {font} >>");
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(more));
        return PdfDocument.OpenAsync(path);
    }

    [Fact]
    public async Task A_rare_character_is_found_and_shown_whole()
    {
        const string rare = "\U0002000B";
        var map = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /A def /CMapType 2 def\n1 begincodespacerange <00> <FF> endcodespacerange\n1 beginbfchar <41> <D840DC0B> endbfchar\nendcmap end end";
        var doc = await Open("", new() { [6] = Stream("", map) }, "BT /F 18 Tf 20 150 Td (xyA) Tj ET", "/ToUnicode 6 0 R");
        var hit = Assert.Single((await doc.SearchPageAsync(0, $"y{rare}")).Hits);
        Assert.Equal($"y{rare}", hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Replies_go_with_what_they_answer_wherever_they_are()
    {
        string Note(string more) => $"<< /Type /Annot /Subtype /Text /Rect [20 20 40 40] /Contents (x) {more} >>";
        // The answer to the answer comes first, and what they are about comes last.
        var doc = await Open("10 0 R 11 0 R 12 0 R 13 0 R", new()
        {
            [10] = Value(Note("/IRT 11 0 R")), [11] = Value(Note("/IRT 13 0 R")), [12] = Value(Note("")), [13] = Value(Note("")),
        });
        await doc.DeleteAsync((await doc.GetItemsAsync(0)).Annotations.Single(a => a.Index == 3));
        Assert.Equal([2], (await doc.GetItemsAsync(0)).Annotations.Select(a => a.Index));
        await doc.UndoAsync();
        Assert.Equal(4, (await doc.GetItemsAsync(0)).Annotations.Count);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Fields_that_share_a_long_list_do_not_fill_the_memory()
    {
        const int fields = 300;
        var objects = new SortedDictionary<int, byte[]> { [6] = Value($"[{string.Concat(Enumerable.Range(0, 2000).Select(i => $"(option {i}) "))}]") };
        for (var i = 0; i < fields; i++) objects[10 + i] = Value($"<< /Type /Annot /Subtype /Widget /FT /Ch /T (f{i}) /Rect [20 20 40 40] /Opt 6 0 R /DA (/F 12 Tf 0 g) >>");
        var all = string.Join(' ', Enumerable.Range(10, fields).Select(i => $"{i} 0 R"));
        var doc = await Open(all, objects, catalog: $"/AcroForm << /Fields [{all}] /DA (/F 12 Tf 0 g) >>");
        var found = await doc.GetFieldsAsync(0);
        Assert.Equal(fields, found.Count);
        Assert.Equal(2000, found[0].Options.Count);
        Assert.InRange(found.Sum(f => f.Options.Count), 2000, 50_000);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_very_long_field_cannot_lose_its_end()
    {
        var doc = await Open("10 0 R", new() { [10] = Value($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (long) /V ({new string('a', 25_000)}) /Rect [20 20 240 40] /DA (/F 12 Tf 0 g) >>") },
            catalog: "/AcroForm << /Fields [10 0 R] /DA (/F 12 Tf 0 g) >>");
        var field = Assert.Single(await doc.GetFieldsAsync(0));
        Assert.True(field.ReadOnly);
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SetFieldTextAsync(field, "short"));
        await doc.CloseAsync();
    }

    /// <summary>Some servers show a link to a folder above as an ordinary folder.</summary>
    [Fact]
    public void Folders_without_end_are_not_followed_for_ever()
    {
        var deep = _dir;
        for (var i = 0; i < 45; i++) deep = Path.Combine(deep, "a");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(_dir, "a", "one.pdf"), "");
        File.WriteAllText(Path.Combine(deep, "two.pdf"), "");
        var problems = new List<FileSearch>();
        Assert.Single(FolderSearch.ListFiles(_dir, true, problems, CancellationToken.None), f => f.EndsWith("one.pdf", StringComparison.Ordinal));
        Assert.Single(problems);
    }

    [Fact]
    public async Task Changing_text_with_a_new_font_keeps_the_protection()
    {
        var tool = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(string.IsNullOrEmpty(tool), "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = new Qpdf(tool!);
        var path = Path.Combine(_dir, "protected.pdf");
        await Qpdf.Shared.RunAsync(["--encrypt", "", "owner", "256", "--print=none", "--", Path.Combine(AppContext.BaseDirectory, "fixtures", "A.pdf"), path], null);
        var doc = await PdfDocument.OpenAsync(path);
        Assert.True(doc.IsEncrypted);
        var line = (await doc.GetContentAsync(0)).Lines[0];
        await doc.ChangeLineAsync(line, line.Text + "龘", (text, _, _, _) => [new FontRun(text, EditingTests.Font, text.Length)]);
        await doc.SaveAsAsync(Path.Combine(_dir, "changed.pdf"), overwrite: false);
        await doc.CloseAsync();
        var again = await PdfDocument.OpenAsync(Path.Combine(_dir, "changed.pdf"));
        Assert.True(again.IsEncrypted);
        Assert.False(again.CanPrint);
        Assert.Contains("龘", (await again.SearchPageAsync(0, "龘")).Text);
        await again.CloseAsync();
    }
}
