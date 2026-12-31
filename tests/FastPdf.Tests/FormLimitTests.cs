using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>No change of a form field may make the text of a page too much to read again.</summary>
public sealed class FormLimitTests : IDisposable
{
    private const int Limit = 2_000_000, Fillers = 100, Shared = 19_980, Room = 100;
    private static readonly string Long = new('L', 500);
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Value(string text) => Encoding.Latin1.GetBytes(text);

    private static string Widget(string rest, int x = 20) => $"<< /Type /Annot /Subtype /Widget /Rect [{x} 20 {x + 20} 40] /DA (/F 12 Tf 0 g) {rest} >>";

    private static string Button(string on, string state, string rest) =>
        $"<< /Type /Annot /Subtype /Widget /DA (/F 12 Tf 0 g) /AS /{state} /AP << /N << /{on} 7 0 R /Off 7 0 R >> >> {rest} >>";

    /// <summary>
    /// Writes and opens a document. The page numbered <paramref name="full"/> also gets so much other text that
    /// <paramref name="room"/> characters are left, when the fields given here take <paramref name="used"/> there.
    /// </summary>
    private async Task<PdfDocument> Open(SortedDictionary<int, byte[]> objects, string fields, string[] pages, int used, int full = 0, int room = Room)
    {
        var filled = pages.ToArray();
        var padding = Limit - room - used - Fillers * Shared - Enumerable.Range(0, Fillers).Sum(i => $"f{i}".Length) - "pad".Length;
        Assert.InRange(padding, 0, PdfDocument.MaxContents - 1);
        objects[6] = Value($"({new string('a', Shared)})");
        for (var i = 0; i < Fillers; i++) objects[1000 + i] = Value(Widget($"/FT /Tx /T (f{i}) /V 6 0 R", 60));
        objects[1100] = Value(Widget($"/FT /Tx /T (pad) /V ({new string('p', padding)})", 100));
        var more = string.Join(' ', Enumerable.Range(1000, Fillers + 1).Select(i => $"{i} 0 R"));
        filled[full] += " " + more;

        objects[1] = Value($"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{fields} {more}] /DA (/F 12 Tf 0 g) >> >>");
        objects[2] = Value($"<< /Type /Pages /Count {filled.Length} /Kids [{string.Join(' ', filled.Select((_, i) => $"{500 + i} 0 R"))}] >>");
        for (var i = 0; i < filled.Length; i++)
            objects[500 + i] = Value($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F 5 0 R >> >> /Annots [{filled[i]}] >>");
        objects[5] = Value("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        objects[7] = MadeFile.Stream("/Type /XObject /Subtype /Form /BBox [0 0 20 20]", []);
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(objects));
        return await PdfDocument.OpenAsync(path);
    }

    private static int Text(IEnumerable<FormField> fields) => fields.Sum(f => f.Name.Length + f.Value.Length + f.Options.Sum(o => o.Length));

    private static async Task<FormField> Field(PdfDocument doc, string name, int page = 0, int which = 0) =>
        (await doc.GetFieldsAsync(page)).Where(f => f.Name == name).ElementAt(which);

    private static async Task<string[]> States(PdfDocument doc, int page) =>
        (await doc.GetFieldsAsync(page)).Select(f => $"{f.Name}|{f.Value}|{f.Checked}|{string.Join(',', f.Selected)}").ToArray();

    /// <summary>The change is refused, nothing is different, and the document can still be changed, saved and read.</summary>
    private static async Task Refused(PdfDocument doc, Func<Task> change)
    {
        var before = new List<string[]>();
        for (var i = 0; i < doc.PageCount; i++) before.Add(await States(doc, i));
        await Assert.ThrowsAsync<InvalidOperationException>(change);
        Assert.False(doc.IsModified);
        Assert.False(doc.CanUndo);
        for (var i = 0; i < doc.PageCount; i++) Assert.Equal(before[i], await States(doc, i));
        await doc.SetFieldTextAsync(await Field(doc, "o"), "ok");
        await doc.SaveAsync();
        await doc.CloseAsync();
        var again = await PdfDocument.OpenAsync(doc.FilePath);
        try
        {
            Assert.Equal("ok", (await Field(again, "o")).Value);
            before[0] = before[0].Select(s => s.StartsWith("o|", StringComparison.Ordinal) ? "o|ok|False|" : s).ToArray();
            for (var i = 0; i < again.PageCount; i++) Assert.Equal(before[i], await States(again, i));
        }
        finally { await again.CloseAsync(); }
    }

    private static readonly string Other = Widget("/FT /Tx /T (o)", 140);
    private static readonly string Options = $"/Opt [[(s) (one)] [({Long}) (two)]]";
    // Name and the two labels.
    private const int ListUsed = 1 + 3 + 3;

    private Task<PdfDocument> OpenList(string rest, string value, int valueLength, int room = Room) =>
        Open(new() { [10] = Value(Widget($"/FT /Ch /T (t) {Options} {rest} {value}")), [11] = Value(Other) },
            "10 0 R 11 0 R", ["10 0 R 11 0 R"], ListUsed + valueLength + 1, room: room);

    /// <summary>A drop-down list, one that also accepts typing, a list and one with many choices.</summary>
    [Theory]
    [InlineData("/Ff 131072", "/V (s)")]
    [InlineData("/Ff 131072", "")]
    [InlineData("/Ff 393216", "")]
    [InlineData("/Ff 393216", "/V (s)")]
    [InlineData("", "/V (s)")]
    [InlineData("", "")]
    [InlineData("/Ff 2097152", "/V (s)")]
    public async Task A_choice_with_a_long_value_is_refused(string flags, string value)
    {
        var doc = await OpenList(flags, value, value.Length > 0 ? 1 : 0);
        Assert.Equal(Limit - Room, Text(await doc.GetFieldsAsync(0)));
        var field = await Field(doc, "t");
        await Refused(doc, () => doc.SetFieldOptionsAsync(field, [1]));
    }

    [Theory]
    [InlineData("/Ff 131072", "")]
    [InlineData("/Ff 131072", "/V (s)")]
    [InlineData("/Ff 393216", "")]
    [InlineData("", "/V (s)")]
    public async Task A_choice_that_reaches_the_limit_exactly_is_accepted(string flags, string value)
    {
        var length = value.Length > 0 ? 1 : 0;
        var doc = await OpenList(flags, value, length, room: Long.Length - length);
        await doc.SetFieldOptionsAsync(await Field(doc, "t"), [1]);
        Assert.Equal(Limit, Text(await doc.GetFieldsAsync(0)));
        await doc.SaveAsync();
        // A shorter value on a full page is fine.
        await doc.SetFieldOptionsAsync(await Field(doc, "t"), [0]);
        Assert.Equal("s", (await Field(doc, "t")).Value);
        await doc.UndoAsync();
        Assert.Equal(Long, (await Field(doc, "t")).Value);
        await doc.SaveAsync();
        await doc.CloseAsync();
        var again = await PdfDocument.OpenAsync(doc.FilePath);
        try { Assert.Equal(Long, (await Field(again, "t")).Value); }
        finally { await again.CloseAsync(); }
    }

    [Fact]
    public async Task Typed_text_in_a_drop_down_list_can_reach_the_limit_but_not_pass_it()
    {
        var doc = await OpenList("/Ff 393216", "/V (free)", 4);
        var field = await Field(doc, "t");
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.SetFieldTextAsync(field, new string('x', Room + 5)));
        Assert.False(doc.IsModified);
        Assert.Equal("free", (await Field(doc, "t")).Value);
        await doc.SetFieldTextAsync(field, new string('x', Room + 4));
        Assert.Equal(Limit, Text(await doc.GetFieldsAsync(0)));
        await doc.SaveAsync();
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("/V (free)")]
    public async Task A_first_choice_in_a_drop_down_list_that_accepts_typing_can_be_undone(string value)
    {
        var doc = await OpenList("/Ff 393216", value, value.Length > 0 ? 4 : 0, room: 1000);
        var old = (await Field(doc, "t")).Value;
        await doc.SetFieldOptionsAsync(await Field(doc, "t"), [1]);
        await doc.UndoAsync();
        Assert.Equal(old, (await Field(doc, "t")).Value);
        await doc.RedoAsync();
        Assert.Equal(Long, (await Field(doc, "t")).Value);
        await doc.SaveAsync();
        await doc.CloseAsync();
    }

    private Task<PdfDocument> OpenCheckBox(int room = Room) =>
        Open(new()
        {
            [10] = Value(Button("0", "Off", $"/FT /Btn /T (t) /V /Off /Opt [({Long})] /Rect [20 20 40 40]")),
            [11] = Value(Other),
        }, "10 0 R 11 0 R", ["10 0 R 11 0 R"], 1 + 3 + 1, room: room);

    [Fact]
    public async Task A_check_box_with_a_long_value_is_refused()
    {
        var doc = await OpenCheckBox();
        Assert.Equal(Limit - Room, Text(await doc.GetFieldsAsync(0)));
        var field = await Field(doc, "t");
        await Refused(doc, () => doc.ToggleFieldAsync(field));
    }

    [Fact]
    public async Task A_check_box_that_reaches_the_limit_exactly_is_accepted()
    {
        var doc = await OpenCheckBox(Long.Length - 3);
        await doc.ToggleFieldAsync(await Field(doc, "t"));
        Assert.Equal(Limit, Text(await doc.GetFieldsAsync(0)));
        await doc.SaveAsync();
        await doc.CloseAsync();
    }

    private Task<PdfDocument> OpenRadio(bool chosen, int room = Room)
    {
        var state = chosen ? "0" : "Off";
        return Open(new()
        {
            [10] = Value($"<< /FT /Btn /Ff 49152 /T (t) /V /{state} /Opt [(s) ({Long})] /Kids [12 0 R 13 0 R] >>"),
            [11] = Value(Other),
            [12] = Value(Button("0", state, "/Parent 10 0 R /Rect [20 20 40 40]")),
            [13] = Value(Button("1", "Off", "/Parent 10 0 R /Rect [20 60 40 80]")),
        }, "10 0 R 11 0 R", ["12 0 R 13 0 R 11 0 R"], 2 * (1 + (chosen ? 1 : 3)) + 1, room: room);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_round_button_with_a_long_value_is_refused(bool chosen)
    {
        var doc = await OpenRadio(chosen);
        Assert.Equal(Limit - Room, Text(await doc.GetFieldsAsync(0)));
        var field = await Field(doc, "t", which: 1);
        await Refused(doc, () => doc.ToggleFieldAsync(field));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_round_button_that_reaches_the_limit_exactly_is_accepted(bool chosen)
    {
        var doc = await OpenRadio(chosen, 2 * (Long.Length - (chosen ? 1 : 3)));
        await doc.ToggleFieldAsync(await Field(doc, "t", which: 1));
        Assert.Equal(Limit, Text(await doc.GetFieldsAsync(0)));
        await doc.SaveAsync();
        await doc.CloseAsync();
    }

    /// <summary>The field shows on two pages, and only the second one is nearly full.</summary>
    private Task<PdfDocument> OpenShared(string field, string first, string second, int used, int room = Room) =>
        Open(new() { [10] = Value(field), [11] = Value(Other), [12] = Value(first), [13] = Value(second) },
            "10 0 R 11 0 R", ["12 0 R 11 0 R", "13 0 R"], used, full: 1, room: room);

    private static string Kid(int x = 20) => Widget("/Parent 10 0 R", x);

    [Theory]
    [InlineData("/Ff 131072", "")]
    [InlineData("/Ff 131072", "/V (s)")]
    [InlineData("/Ff 393216", "")]
    [InlineData("", "/V (s)")]
    public async Task A_choice_that_another_page_shows_is_checked_there(string flags, string value)
    {
        var doc = await OpenShared($"<< /FT /Ch /T (t) {Options} {flags} {value} /Kids [12 0 R 13 0 R] >>", Kid(), Kid(),
            ListUsed + (value.Length > 0 ? 1 : 0));
        var field = await Field(doc, "t");
        await Refused(doc, () => doc.SetFieldOptionsAsync(field, [1]));
    }

    [Fact]
    public async Task A_check_box_that_another_page_shows_is_checked_there()
    {
        var doc = await OpenShared($"<< /FT /Btn /T (t) /V /Off /Opt [({Long}) ({Long})] /Kids [12 0 R 13 0 R] >>",
            Button("0", "Off", "/Parent 10 0 R /Rect [20 20 40 40]"), Button("1", "Off", "/Parent 10 0 R /Rect [20 20 40 40]"), 1 + 3);
        var field = await Field(doc, "t");
        await Refused(doc, () => doc.ToggleFieldAsync(field));
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("0")]
    public async Task A_round_button_that_another_page_shows_is_checked_there(string state)
    {
        var doc = await Open(new()
        {
            [10] = Value($"<< /FT /Btn /Ff 49152 /T (t) /V /{state} /Opt [(s) ({Long}) (s)] /Kids [12 0 R 14 0 R 13 0 R] >>"),
            [11] = Value(Other),
            [12] = Value(Button("0", state, "/Parent 10 0 R /Rect [20 20 40 40]")),
            [14] = Value(Button("1", "Off", "/Parent 10 0 R /Rect [20 60 40 80]")),
            [13] = Value(Button("2", "Off", "/Parent 10 0 R /Rect [20 20 40 40]")),
        }, "10 0 R 11 0 R", ["12 0 R 14 0 R 11 0 R", "13 0 R"], 1 + (state == "0" ? 1 : 3), full: 1);
        var field = await Field(doc, "t", which: 1);
        await Refused(doc, () => doc.ToggleFieldAsync(field));
    }

    [Fact]
    public async Task Text_that_another_page_shows_is_checked_there()
    {
        var doc = await OpenShared("<< /FT /Tx /T (t) /V (s) /Kids [12 0 R 13 0 R] >>", Kid(), Kid(), 1 + 1);
        var field = await Field(doc, "t");
        await Refused(doc, () => doc.SetFieldTextAsync(field, new string('x', Room + 2)));
    }

    [Fact]
    public async Task A_page_that_is_already_too_full_does_not_stop_a_change_that_adds_nothing()
    {
        var doc = await OpenShared("<< /FT /Tx /T (t) /V (long) /Kids [12 0 R 13 0 R] >>", Kid(), Kid(), 1 + 4, room: -50);
        await Assert.ThrowsAsync<InvalidOperationException>(() => doc.GetFieldsAsync(1));
        await doc.SetFieldTextAsync(await Field(doc, "t"), "s");
        Assert.Equal("s", (await Field(doc, "t")).Value);
        await doc.SaveAsync();
        await doc.CloseAsync();
    }
}
