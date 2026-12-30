using System.Collections;
using System.Reflection;
using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Undo gives a field its old value back, also when that value cannot be typed again.</summary>
public sealed class FormUndoTests : IDisposable
{
    private const int Multiline = 4096, DoNotScroll = 1 << 23, Editable = 393216;
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Latin(string text) => Encoding.Latin1.GetBytes(text);

    private static string Literal(string text) =>
        $"({text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t")})";

    private static string Widget(string rest, int x = 20, int y = 20) =>
        $"<< /Type /Annot /Subtype /Widget /Rect [{x} {y} {x + 100} {y + 40}] /DA (/F 12 Tf 0 g) {rest} >>";

    /// <summary>A field "o", and the field or fields "t" given by <paramref name="objects"/>.</summary>
    private async Task<PdfDocument> Open(SortedDictionary<int, byte[]> objects, string fields, params string[] pages)
    {
        pages[0] = "9 0 R " + pages[0];
        objects[1] = Latin($"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [9 0 R {fields}] /DA (/F 12 Tf 0 g) >> >>");
        objects[2] = Latin($"<< /Type /Pages /Count {pages.Length} /Kids [{string.Join(' ', pages.Select((_, i) => $"{500 + i} 0 R"))}] >>");
        for (var i = 0; i < pages.Length; i++)
            objects[500 + i] = Latin($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F 5 0 R >> >> /Annots [{pages[i]}] >>");
        objects[5] = Latin("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        objects[9] = Latin(Widget("/FT /Tx /T (o)", 20, 100));
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(objects));
        return await PdfDocument.OpenAsync(path);
    }

    private Task<PdfDocument> OpenOne(string field) => Open(new() { [10] = Latin(Widget(field)) }, "10 0 R", "10 0 R");

    private static async Task<FormField> Field(PdfDocument doc, string name, int page = 0) =>
        (await doc.GetFieldsAsync(page)).First(f => f.Name == name);

    private static int Versions(PdfDocument doc) =>
        ((ICollection)typeof(PdfDocument).GetField("_versions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(doc)!).Count;

    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static async Task FillUndoRedo(PdfDocument doc, string original, bool anyLineEndings, params int[] pages)
    {
        if (pages.Length == 0) pages = [0];
        async Task Is(string expected)
        {
            foreach (var page in pages)
            {
                var value = (await Field(doc, "t", page)).Value;
                if (anyLineEndings) Assert.Equal(Lines(expected), Lines(value));
                else Assert.Equal(expected, value);
            }
        }
        await Is(original);
        await doc.SetFieldTextAsync(await Field(doc, "o"), "x");
        await doc.SetFieldTextAsync(await Field(doc, "t"), "n");
        await Is("n");
        await doc.UndoAsync();
        await Is(original);
        Assert.Equal("x", (await Field(doc, "o")).Value);
        Assert.True(doc.CanUndo);
        await doc.UndoAsync();
        await Is(original);
        Assert.Equal("", (await Field(doc, "o")).Value);
        Assert.False(doc.CanUndo);
        Assert.False(doc.IsModified);
        await doc.RedoAsync();
        await doc.RedoAsync();
        await Is("n");
        Assert.Equal("x", (await Field(doc, "o")).Value);
        Assert.False(doc.CanRedo);
    }

    [Theory]
    [InlineData("a\rb")]
    [InlineData("a\nb")]
    [InlineData("a\r\nb")]
    public async Task A_multiline_value_comes_back_in_place(string value)
    {
        var doc = await OpenOne($"/FT /Tx /T (t) /Ff {Multiline} /V {Literal(value)}");
        try
        {
            await FillUndoRedo(doc, value, anyLineEndings: true);
            Assert.Equal(1, Versions(doc));
        }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("/FT /Tx", "one\ntwo")]
    [InlineData("/FT /Tx", "one\rtwo")]
    [InlineData("/FT /Tx /MaxLen 3", "abcdef")]
    [InlineData("/FT /Tx", "a\tb")]
    [InlineData("/FT /Tx /Ff 4096", "a\tb\rc")]
    [InlineData("/FT /Tx /Ff 8388608", "abcdefghijklmnopqrstuvwxyz abcdefghijklmnopqrstuvwxyz")]
    [InlineData("/FT /Ch /Ff 393216 /Opt [(s) (u)]", "a\nb")]
    [InlineData("/FT /Ch /Ff 393216 /Opt [(s) (u)]", "a\tb")]
    public async Task A_value_that_cannot_be_typed_again_comes_back_exactly(string field, string value)
    {
        Assert.True(DoNotScroll == 8388608 && Editable == 393216);
        var doc = await OpenOne($"{field} /T (t) /V {Literal(value)}");
        try { await FillUndoRedo(doc, value, anyLineEndings: false); }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task A_length_limit_of_the_parent_field_counts()
    {
        var doc = await Open(new()
        {
            [10] = Latin("<< /FT /Tx /T (t) /MaxLen 3 /V (abcdef) /Kids [11 0 R] >>"),
            [11] = Latin(Widget("/Parent 10 0 R")),
        }, "10 0 R", "11 0 R");
        try { await FillUndoRedo(doc, "abcdef", anyLineEndings: false); }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task A_field_on_two_pages_comes_back_on_both()
    {
        var doc = await Open(new()
        {
            [10] = Latin($"<< /FT /Tx /T (t) /V {Literal("one\ntwo")} /Kids [11 0 R 12 0 R] >>"),
            [11] = Latin(Widget("/Parent 10 0 R")),
            [12] = Latin(Widget("/Parent 10 0 R")),
        }, "10 0 R", "11 0 R", "12 0 R");
        try { await FillUndoRedo(doc, "one\ntwo", false, 0, 1); }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("/V (plain text)")]
    public async Task An_ordinary_value_is_changed_in_the_open_file(string value)
    {
        var doc = await OpenOne($"/FT /Tx /T (t) {value}");
        try
        {
            await FillUndoRedo(doc, value.Length > 0 ? "plain text" : "", anyLineEndings: false);
            Assert.Equal(1, Versions(doc));
        }
        finally { await doc.CloseAsync(); }
    }

    private static async Task ChooseUndoRedo(PdfDocument doc, int[] chosen)
    {
        var original = await Field(doc, "t");
        await doc.SetFieldOptionsAsync(original, chosen);
        async Task IsChosen() => Assert.Equal(chosen, (await Field(doc, "t")).Selected);
        async Task IsOriginal()
        {
            var now = await Field(doc, "t");
            Assert.Equal(original.Value, now.Value);
            Assert.Equal(original.Selected, now.Selected);
        }
        await IsChosen();
        await doc.UndoAsync();
        await IsOriginal();
        await doc.RedoAsync();
        await IsChosen();
        await doc.UndoAsync();
        await IsOriginal();
        Assert.False(doc.CanUndo);
    }

    [Theory]
    [InlineData("/FT /Ch", new[] { 1 })]
    [InlineData("/FT /Ch /Ff 2097152", new[] { 0, 1 })]
    public async Task A_list_value_that_is_not_an_option_comes_back(string field, int[] chosen)
    {
        var doc = await OpenOne($"{field} /T (t) /Opt [(a) (b)] /V (zz)");
        try
        {
            Assert.Equal(("zz", 0), ((await Field(doc, "t")).Value, (await Field(doc, "t")).Selected.Count));
            await ChooseUndoRedo(doc, chosen);
        }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("/Opt [(a) (b)]")]
    [InlineData("/Opt [(a) (b)] /V (a)")]
    [InlineData("/Opt [[(x) (a)] [(y) (b)]] /V (x)")]
    public async Task A_list_value_that_can_be_chosen_again_is_changed_in_the_open_file(string field)
    {
        var doc = await OpenOne($"/FT /Ch /T (t) {field}");
        try
        {
            await ChooseUndoRedo(doc, [1]);
            Assert.Equal(1, Versions(doc));
        }
        finally { await doc.CloseAsync(); }
    }
}
