using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

public sealed class FormRegressionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string MakeFile(string choice, string other = "")
    {
        var path = Path.Combine(_dir, "form.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(new()
        {
            [1] = "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R 5 0 R] /DA (/F 12 Tf 0 g) >> >>"u8.ToArray(),
            [2] = "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"u8.ToArray(),
            [3] = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F 6 0 R >> >> /Annots [4 0 R 5 0 R] >>"u8.ToArray(),
            [4] = Encoding.Latin1.GetBytes($"<< /Type /Annot /Subtype /Widget /Rect [20 20 220 90] /FT /Ch /T (choice) /DA (/F 12 Tf 0 g) {choice} >>"),
            [5] = Encoding.Latin1.GetBytes($"<< /Type /Annot /Subtype /Widget /Rect [20 110 220 150] /FT /Tx /T (other) /DA (/F 12 Tf 0 g) {other} >>"),
            [6] = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"u8.ToArray()
        }));
        return path;
    }

    private static async Task<FormField> Choice(PdfDocument doc) =>
        (await doc.GetFieldsAsync(0)).Single(f => f.Name == "choice");

    private static async Task Check(PdfDocument doc, string value, params int[] selected)
    {
        var field = await Choice(doc);
        Assert.Equal(value, field.Value);
        Assert.Equal(selected, field.Selected);
    }

    [Theory]
    [InlineData("/Opt [(red) (blue)] /V (blue)", "custom")]
    [InlineData("/Opt [(red) (blue)] /V (blue)", "")]
    [InlineData("/Opt [[(red) (Red)] [(blue) (Blue)]] /V (blue) /I [1]", "custom")]
    [InlineData("/Opt [[(red) (Red)] [(blue) (Blue)]] /V (blue) /I [1]", "自訂文字")]
    public async Task Typing_replaces_a_selected_option_and_survives_undo_redo_and_save(string options, string text)
    {
        var doc = await PdfDocument.OpenAsync(MakeFile($"/Ff 393216 {options}"));
        var path = Path.Combine(_dir, "saved.pdf");
        try
        {
            var field = await Choice(doc);
            Assert.True(field.CanType);
            await Check(doc, "blue", 1);
            await doc.SetFieldTextAsync(field, text);
            await Check(doc, text);
            await doc.UndoAsync();
            await Check(doc, "blue", 1);
            Assert.False(doc.IsModified);
            await doc.RedoAsync();
            await Check(doc, text);
            await doc.SaveAsAsync(path, overwrite: false);
        }
        finally { await doc.CloseAsync(); }
        var saved = await PdfDocument.OpenAsync(path);
        try { await Check(saved, text); }
        finally { await saved.CloseAsync(); }
    }

    [Theory]
    [InlineData("/V [(a) (b)] /I [0 1]")]
    [InlineData("/V [(a) (b)]")]
    public async Task Undo_restores_all_original_selections_of_a_single_choice_list(string original)
    {
        var doc = await PdfDocument.OpenAsync(MakeFile($"/Opt [(a) (b) (c)] {original}"));
        try
        {
            var other = (await doc.GetFieldsAsync(0)).Single(f => f.Name == "other");
            await doc.SetFieldTextAsync(other, "keep");
            var field = await Choice(doc);
            Assert.Equal(FieldKind.List, field.Kind);
            Assert.False(field.ManySelected);
            Assert.Equal([0, 1], field.Selected);
            await doc.SetFieldOptionsAsync(field, [2]);
            await Check(doc, "c", 2);
            await doc.UndoAsync();
            await Check(doc, field.Value, 0, 1);
            Assert.Equal("keep", (await doc.GetFieldsAsync(0)).Single(f => f.Name == "other").Value);
            await doc.RedoAsync();
            await Check(doc, "c", 2);
            await doc.UndoAsync();
            await Check(doc, field.Value, 0, 1);
            await doc.UndoAsync();
            Assert.False(doc.CanUndo);
            Assert.False(doc.IsModified);
        }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("/MaxLen 3", false)]
    public async Task Trying_the_original_file_keeps_it_open_and_stops_after_the_first_edit(string limit, bool canRestore)
    {
        var path = MakeFile("/Opt [(a) (b)] /V (a)", $"/V (abcdef) {limit}");
        // Use the same bounded cache as a large file. A fully cached small file would close its handle.
        var file = new ChunkedFileSource(path, prefetch: false, isLocal: true);
        var doc = await PdfDocument.OpenAsync(file, path, null);
        try
        {
            var source = doc.Source;
            async Task<FormField> Text() => (await doc.GetFieldsAsync(0)).Single(f => f.Name == "other");
            var field = await Text();
            Task<bool?> TryOriginal() => PdfWorker.Shared.RunAsync(PdfPriority.Visible, () => doc.TryOriginalText(field));
            Assert.Equal(canRestore, await TryOriginal());
            Assert.Equal("abcdef", (await Text()).Value);
            Assert.False(doc.CanUndo);
            Assert.False(doc.IsModified);
            await doc.SetFieldTextAsync(field, "x");
            Assert.Null(await TryOriginal());
            Assert.Equal("x", (await Text()).Value);
            await doc.UndoAsync();
            Assert.Same(source, doc.Source);
            Assert.Equal("abcdef", (await Text()).Value);
            Assert.False(doc.IsModified);
            Assert.Null(await TryOriginal());
            await Check(doc, "a", 0);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task A_read_only_drop_down_keeps_its_selection()
    {
        var doc = await PdfDocument.OpenAsync(MakeFile("/Ff 393217 /Opt [(a) (b)] /V (a)"));
        try
        {
            var field = await Choice(doc);
            await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SetFieldTextAsync(field, "custom"));
            await Check(doc, "a", 0);
            Assert.False(doc.CanUndo);
            Assert.False(doc.IsModified);
        }
        finally { await doc.CloseAsync(); }
    }
}
