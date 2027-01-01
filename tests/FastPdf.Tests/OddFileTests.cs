using System.Text;
using FastPdf.Engine;
using FastPdf.Engine.Compare;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Files that are allowed but unusual, or made to cause trouble.</summary>
public sealed class OddFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Value(string text) => Encoding.Latin1.GetBytes(text);
    private static byte[] Stream(string dictionary, string data) => MadeFile.Stream(dictionary, Encoding.Latin1.GetBytes(data));

    private Task<PdfDocument> Open(string annotations, SortedDictionary<int, byte[]> more, string content = "", string font = "", string catalog = "", string name = "Helvetica")
    {
        more[1] = Value($"<< /Type /Catalog /Pages 2 0 R {catalog} >>");
        more[2] = Value("<< /Type /Pages /Count 1 /Kids [3 0 R] >>");
        more[3] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F 5 0 R >> >> /Contents 4 0 R /Annots [{annotations}] >>");
        more[4] = Stream("", content);
        more[5] = Value($"<< /Type /Font /Subtype /Type1 /BaseFont /{name} /Encoding /WinAnsiEncoding {font} >>");
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(more));
        return PdfDocument.OpenAsync(path);
    }

    private Task<PdfDocument> OpenWithCharacter(string character, string suffix = "")
    {
        var hex = Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(character));
        var text = Convert.ToHexString(Encoding.Latin1.GetBytes($"xyA{suffix}"));
        var map = $"/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /A def /CMapType 2 def\n1 begincodespacerange <00> <FF> endcodespacerange\n1 beginbfchar <41> <{hex}> endbfchar\nendcmap end end";
        return Open("", new() { [6] = Stream("", map) }, $"BT /F 18 Tf 20 150 Td <{text}> Tj ET", "/ToUnicode 6 0 R");
    }

    [Fact]
    public async Task A_rare_character_is_found_and_shown_whole()
    {
        const string rare = "\U0002000B";
        var doc = await OpenWithCharacter(rare);
        try
        {
            var hit = Assert.Single((await doc.SearchPageAsync(0, $"y{rare}")).Hits);
            Assert.Equal($"y{rare}", hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public void Each_compatibility_ideograph_folds_to_one_unicode_scalar()
    {
        var entries = FoldingTable.Entries.Split('\0');
        Assert.Equal(2241, entries.Length);
        var keys = new HashSet<char>();
        foreach (var entry in entries)
        {
            Assert.True(entry.Length >= 2);
            var key = entry[0];
            Assert.False(char.IsSurrogate(key));
            Assert.True(keys.Add(key), $"Duplicate folding key U+{(int)key:X4}.");
            var replacement = entry[1..].EnumerateRunes().ToArray();
            Assert.DoesNotContain(Rune.ReplacementChar, replacement);
            // A supplementary ideograph has two UTF-16 code units, but is still one character.
            if (key is >= '\uF900' and <= '\uFAFF') Assert.Single(replacement);
        }
    }

    [Theory]
    [InlineData("\uFA6C", "\U000242EE")]
    [InlineData("\uFACF", "\U0002284A")]
    [InlineData("\uFAD0", "\U00022844")]
    [InlineData("\uFAD1", "\U000233D5")]
    [InlineData("\uFAD5", "\U00025249")]
    [InlineData("\uFAD6", "\U00025CD0")]
    [InlineData("\uFAD7", "\U00027ED3")]
    public async Task Compatibility_ideographs_match_in_search_and_comparison(string compatibility, string unified)
    {
        var first = await OpenWithCharacter(compatibility, "z");
        PdfDocument? second = null;
        try
        {
            second = await OpenWithCharacter(unified, "z");
            await Assert.MultipleAsync(
                () => CheckHit(first, unified, compatibility),
                () => CheckHit(second, compatibility, unified),
                () => CheckHit(first, unified + "z", compatibility + "z"),
                () => CheckHit(second, compatibility + "z", unified + "z"),
                async () =>
                {
                    var result = await Comparison.RunAsync(first, second, ct: TestContext.Current.CancellationToken);
                    Assert.True(result.HasText);
                    Assert.False(result.AsPictures);
                    Assert.Empty(result.Differences);
                });
        }
        finally
        {
            await first.CloseAsync();
            if (second is not null) await second.CloseAsync();
        }

        static async Task CheckHit(PdfDocument doc, string query, string original)
        {
            var page = await doc.SearchPageAsync(0, query);
            var hit = Assert.Single(page.Hits);
            Assert.Equal(original, hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
            Assert.Contains(hit.Rects, r => r.Width > 0 && r.Height > 0);
        }
    }

    [Fact]
    public void Compatibility_ideograph_preserves_the_position_of_the_following_character()
    {
        const string original = "X\uFAD6y";
        Assert.Equal("x\U00025CD0y", FoldedText.FoldQuery(original));
        var comparison = FoldedText.Fold(original.Length, i => original[i], exact: true);
        Assert.Equal("X\U00025CD0y", comparison.Text);
        Assert.Equal([0, 1, 1, 2], comparison.Map);
    }

    [Fact]
    public async Task A_compatibility_ideograph_does_not_shift_a_change_after_it()
    {
        var first = await OpenWithCharacter("\uFAD6", "z");
        PdfDocument? second = null;
        try
        {
            second = await OpenWithCharacter("\U00025CD0", "w");
            await CheckChange(first, "z", second, "w");
            await CheckChange(second, "w", first, "z");
        }
        finally
        {
            await first.CloseAsync();
            if (second is not null) await second.CloseAsync();
        }

        static async Task CheckChange(PdfDocument old, string before, PdfDocument current, string after)
        {
            var result = await Comparison.RunAsync(old, current, ct: TestContext.Current.CancellationToken);
            var diff = Assert.Single(result.Differences);
            Assert.Equal((DifferenceKind.Changed, before, after), (diff.Kind, diff.OldText, diff.NewText));
            await CheckPosition(old, before, Assert.Single(diff.Old));
            await CheckPosition(current, after, Assert.Single(diff.New));
        }

        static async Task CheckPosition(PdfDocument doc, string letter, DifferencePlace place)
        {
            var hit = Assert.Single((await doc.SearchPageAsync(0, letter)).Hits);
            Assert.Equal(letter, hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
            Assert.Equal(0, place.Page);
            Assert.Equal(Assert.Single(hit.Rects), Assert.Single(place.Rects));
        }
    }

    [Theory]
    [InlineData("\uFA6C", "\U000242EE", "e")]
    [InlineData("\uFACF", "\U0002284A", "a")]
    [InlineData("\uFAD0", "\U00022844", "4")]
    [InlineData("\uFAD1", "\U000233D5", "5")]
    [InlineData("\uFAD5", "\U00025249", "9")]
    [InlineData("\uFAD6", "\U00025CD0", "0")]
    [InlineData("\uFAD7", "\U00027ED3", "3")]
    public async Task Compatibility_ideographs_add_no_extra_text_to_the_folder_search_cache(string compatibility, string unified, string extra)
    {
        await CheckCache(compatibility, unified);
        await CheckCache(unified, compatibility);

        async Task CheckCache(string original, string match)
        {
            var doc = await OpenWithCharacter(original);
            var path = doc.FilePath;
            await doc.CloseAsync();
            var search = new FolderSearch();
            foreach (var query in new[] { extra, match, extra })
            {
                var file = Assert.Single(await search.SearchAsync(query, [path]).ToListAsync());
                Assert.Null(file.Problem);
                if (query == extra) Assert.Empty(file.Hits);
                else Assert.Single(file.Hits);
            }
        }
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

    [Fact]
    public async Task A_field_can_only_accept_text_that_can_be_fully_restored()
    {
        var doc = await Open("10 0 R", new() { [10] = Value("<< /Type /Annot /Subtype /Widget /FT /Tx /T (long) /Ff 4096 /Rect [20 20 240 90] /DA (/F 12 Tf 0 g) >>") },
            catalog: "/AcroForm << /Fields [10 0 R] /DA (/F 12 Tf 0 g) >>");
        var field = Assert.Single(await doc.GetFieldsAsync(0));
        foreach (var length in new[] { PdfDocument.MaxContents, PdfDocument.MaxContents + 1 })
            await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SetFieldTextAsync(field, new string('X', length)));
        Assert.False(doc.IsModified);
        Assert.Equal("", Assert.Single(await doc.GetFieldsAsync(0)).Value);
        var value = new string('a', PdfDocument.MaxContents - 2) + "Z";
        await doc.SetFieldTextAsync(field, value);
        Assert.Equal(value, Assert.Single(await doc.GetFieldsAsync(0)).Value);
        await doc.UndoAsync();
        Assert.Equal("", Assert.Single(await doc.GetFieldsAsync(0)).Value);
        await doc.RedoAsync();
        await doc.SaveAsync();
        await doc.CloseAsync();
        var read = await PdfDocument.OpenAsync(doc.FilePath);
        try { Assert.Equal(value, Assert.Single(await read.GetFieldsAsync(0)).Value); }
        finally { await read.CloseAsync(); }
    }

    [Fact]
    public async Task A_crossing_of_the_page_text_limit_keeps_other_edits_saveable()
    {
        var objects = new SortedDictionary<int, byte[]> { [6] = Value($"({new string('a', 19_980)})") };
        var widgets = new List<string>();
        var notes = new List<string>();
        for (var i = 0; i < 100; i++)
        {
            widgets.Add($"{10 + i} 0 R");
            objects[10 + i] = Value($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (f{i}) /V 6 0 R /Rect [20 20 90 40] /DA (/F 12 Tf 0 g) >>");
            notes.Add($"{110 + i} 0 R");
            objects[110 + i] = Value("<< /Type /Annot /Subtype /Text /Rect [40 40 60 60] /Contents 6 0 R >>");
        }
        objects[210] = Value("<< /Type /Annot /Subtype /Widget /FT /Tx /T (last) /V (old) /Rect [10 60 90 80] /DA (/F 12 Tf 0 g) >>");
        widgets.Add("210 0 R");
        var fields = string.Join(' ', widgets);
        var doc = await Open(fields + " " + string.Join(' ', notes), objects, catalog: $"/AcroForm << /Fields [{fields}] /DA (/F 12 Tf 0 g) >>");
        var path = doc.FilePath;
        try
        {
            var note = await doc.AddNoteAsync(0, (120, 80), "earlier", new PdfColor(10, 20, 30), "test");
            var field = (await doc.GetFieldsAsync(0)).Single(f => f.Name == "last");
            var longer = new string('b', 3000);
            await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SetFieldTextAsync(field, longer));
            await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SetContentsAsync(note, longer));
            await Assert.ThrowsAsync<InvalidOperationException>(() => doc.UpdateAnnotationAsync(note, longer, new PdfColor(100, 160, 220)));
            var unchanged = (await doc.GetItemsAsync(0)).Annotations.Single(a => a.Own);
            Assert.Equal((note.Contents, note.Color), (unchanged.Contents, unchanged.Color));
            await doc.SaveAsync();
        }
        finally { await doc.CloseAsync(); }
        var again = await PdfDocument.OpenAsync(path);
        try
        {
            Assert.Equal("old", (await again.GetFieldsAsync(0)).Single(f => f.Name == "last").Value);
            var saved = (await again.GetItemsAsync(0)).Annotations.Single(a => a.Own);
            Assert.Equal(("earlier", (PdfColor?)new PdfColor(10, 20, 30)), (saved.Contents, saved.Color));
        }
        finally { await again.CloseAsync(); }
    }

    [Fact]
    public async Task An_annotation_over_the_limit_cannot_replace_existing_text()
    {
        var doc = await Open("", new());
        var original = await doc.AddNoteAsync(0, (20, 20), "earlier", new PdfColor(200, 120, 20), "test");
        await doc.SaveAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SetContentsAsync(original, new string('x', PdfDocument.MaxContents - 1) + "𠀀"));
        Assert.False(doc.IsModified);
        Assert.Equal("earlier", Assert.Single((await doc.GetItemsAsync(0)).Annotations).Contents);
        await doc.UndoAsync();
        await doc.SaveAsync();
        Assert.Empty((await doc.GetItemsAsync(0)).Annotations);
        await doc.RedoAsync();
        await doc.SaveAsync();
        await doc.CloseAsync();
        var again = await PdfDocument.OpenAsync(doc.FilePath);
        try { Assert.Equal("earlier", Assert.Single((await again.GetItemsAsync(0)).Annotations).Contents); }
        finally { await again.CloseAsync(); }
    }

    [Fact]
    public async Task An_early_jump_or_note_uses_the_size_of_the_page_it_is_on()
    {
        const int count = 25;
        var kids = string.Join(' ', Enumerable.Range(3, count).Select(i => $"{i} 0 R"));
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Value("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Value($"<< /Type /Pages /Count {count} /Kids [{kids}] >>"),
        };
        for (var i = 0; i < count; i++)
            objects[3 + i] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {(i > 20 ? "900 500" : "300 200")}] >>");
        var path = Path.Combine(_dir, "sizes.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(objects));
        var doc = await PdfDocument.OpenAsync(path);
        try
        {
            var destination = new Destination(24, 0, 100);
            var before = await doc.LocateAsync(destination);
            Assert.Equal(400, before, 1);
            var note = await doc.AddNoteAsync(23, (700, 300), "here", new PdfColor(200, 120, 20), "test");
            Assert.Equal(700, note.Bounds.X, 1);
            Assert.True(await doc.LoadPageSizesAsync());
            Assert.Equal(before, await doc.LocateAsync(destination));
        }
        finally { await doc.CloseAsync(); }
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

    private static async Task<Engine.Word.WordExportResult> ToWord(PdfDocument doc)
    {
        using var target = new MemoryStream();
        var result = await Engine.Word.WordExport.SaveAsync(doc, [0], target);
        await doc.CloseAsync();
        return result;
    }

    [Fact]
    public async Task A_page_of_only_chinese_in_a_typewriter_font_becomes_a_document()
    {
        var map = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /A def /CMapType 2 def\n1 begincodespacerange <00> <FF> endcodespacerange\n1 beginbfchar <41> <4E00> endbfchar\nendcmap end end";
        var lines = string.Concat(Enumerable.Range(0, 6).Select(i => $"BT /F 12 Tf 20 {180 - i * 20} Td ({new string('A', 20)}) Tj ET "));
        var doc = await Open("", new() { [6] = Stream("", map) }, lines, "/ToUnicode 6 0 R", "", "Courier");
        Assert.Equal(1, (await ToWord(doc)).Pages);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task Columns_that_do_not_stand_beside_each_other_become_a_document(int lower)
    {
        var lines = new StringBuilder();
        for (var i = 0; i < 7; i++)
        {
            lines.Append($"BT /F 6 Tf 10 {190 - i * 9} Td (left column with words that fill all of it {i}) Tj ET ");
            lines.Append($"BT /F 6 Tf 160 {190 - (i + lower) * 9} Td (right column with words that fill it all {i}) Tj ET ");
        }
        Assert.Equal(1, (await ToWord(await Open("", [], lines.ToString()))).Pages);
    }
}
