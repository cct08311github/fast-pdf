using System.Globalization;
using System.IO.Compression;
using System.Text;
using FastPdf.Engine.Word;

namespace FastPdf.Engine.Markups;

/// <summary>A highlight, an underline or a note, with all of the text that it marks.</summary>
public sealed record Markup(int Page, AnnotationKind Kind, PdfColor? Color, string Text, string Contents, string Author);

/// <summary>Collects what was marked in a document, and writes it as a Word or Excel file.</summary>
public static class MarkupList
{
    private const int MostText = 100_000;
    /// <summary>Excel refuses a file with more in one cell.</summary>
    private const int MostInCell = 32_000;
    private static readonly PdfColor Ink = new(0x22, 0x26, 0x2B), Quiet = new(0x5F, 0x66, 0x6D), Line = new(0xBF, 0xC4, 0xC9), HeadFill = new(0xEE, 0xF0, 0xF2);

    public static string NameOf(AnnotationKind kind) => kind switch
    {
        AnnotationKind.Highlight => "螢光筆",
        AnnotationKind.Underline => "底線",
        AnnotationKind.StrikeOut => "刪除線",
        AnnotationKind.Note => "便利貼",
        AnnotationKind.Ink => "手繪線條",
        _ => "其他標註",
    };

    /// <summary>In the order of the pages, and on each page from top to bottom. Notes without any text are left out.</summary>
    public static async Task<IReadOnlyList<Markup>> ReadAsync(PdfDocument document, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (!document.CanCopyText) throw new InvalidOperationException("這份 PDF 不允許複製文字。");
        var result = new List<Markup>();
        for (var page = 0; page < document.PageCount; page++)
        {
            try
            {
                result.AddRange((await document.ListAnnotationsAsync(page, MostText, ct).ConfigureAwait(false))
                    .Where(a => a.Annotation.Kind is not (AnnotationKind.Other or AnnotationKind.Ink or AnnotationKind.Note) || !string.IsNullOrWhiteSpace(a.Annotation.Contents))
                    .OrderBy(a => a.Annotation.Bounds.Y).ThenBy(a => a.Annotation.Bounds.X)
                    .Select(a => new Markup(page, a.Annotation.Kind, a.Annotation.Color, a.Excerpt, a.Annotation.Contents.Replace("\r\n", "\n").Replace('\r', '\n').Trim(), a.Annotation.Author.Trim())));
            }
            catch (InvalidOperationException e)
            {
                throw new InvalidOperationException($"第 {page + 1} 頁的標註無法完整讀取，未匯出。", e);
            }
            progress?.Report(page + 1);
        }
        document.ThrowIfIncomplete();
        return result;
    }

    /// <param name="title">The name of the document, for the first line.</param>
    public static void WriteWord(Stream stream, string title, IReadOnlyList<Markup> markups)
    {
        const double left = 50, right = 545, size = 10.5;
        var named = markups.Any(m => m.Author.Length > 0);
        double[] widths = named ? [38, 52, 205, 140, 60] : [38, 52, 245, 160];
        string[] heads = ["頁碼", "種類", "原文", "筆記", "作者"];
        var rows = new List<(double, List<Cell>)> { (22, Row([.. heads.Take(widths.Length)], HeadFill, true)) };
        foreach (var m in markups) rows.Add((20, Row([.. new[] { Number(m.Page), NameOf(m.Kind), m.Text, m.Contents, m.Author }.Take(widths.Length)], m.Kind == AnnotationKind.Highlight ? m.Color : null, false)));

        var area = new PageRect(left, 60, right - left, 20);
        var blocks = new List<Block>
        {
            new Paragraph { Area = area, Runs = [Text($"{title}　重點整理", 16, Ink, true)], LineHeight = 24, After = 4 },
            new Paragraph { Area = area, Runs = [Text($"共 {markups.Count} 筆", size, Quiet, false)], LineHeight = 16, After = 8 },
            new Table { Area = area, Widths = widths, Rows = rows, Padding = 5, LineColor = Line, HeadRows = 1 },
        };
        var page = new WordPage { Size = new PageSize(595, 842), Bands = [new Band { Left = left, Right = right, Top = 60, Columns = [blocks], Places = [(left, right)] }] };
        new DocxWriter(left, right) { BodySize = size, BodyFont = "微軟正黑體", BodyAsianFont = "微軟正黑體" }.Write(stream, [page]);

        // The color of a highlight is shown at its kind only, because a whole row of it is hard to read.
        static List<Cell> Row(string[] texts, PdfColor? fill, bool head) => [.. texts.Select((text, i) => new Cell
        {
            Column = i, Top = true, Bottom = true, LeftEdge = true, RightEdge = true, Fill = head || i == 1 ? fill : null,
            Text = [.. text.Split('\n').Select(line => new Paragraph { Area = default, Runs = line.Length == 0 ? [] : [Text(line, size, Ink, head)], LineHeight = 16, Before = 1, After = 1 })],
        })];

        static Run Text(string text, double size, PdfColor color, bool bold)
        {
            var look = new TextLook("微軟正黑體", size, bold, false, color);
            return new Run(text, look, look, look, false);
        }
    }

    public static void WriteExcel(Stream stream, IReadOnlyList<Markup> markups)
    {
        const string head = """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""";
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string links = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006";

        // One look per color of highlight.
        var colors = markups.Where(m => m.Kind == AnnotationKind.Highlight).Select(m => m.Color).OfType<PdfColor>().Distinct().Take(1000).ToList();
        var fills = string.Concat(colors.Prepend(HeadFill).Select(c => $"""<fill><patternFill patternType="solid"><fgColor rgb="FF{c.R:X2}{c.G:X2}{c.B:X2}"/><bgColor indexed="64"/></patternFill></fill>"""));
        const string wrap = """<alignment vertical="top" wrapText="1"/></xf>""";
        var styles = new StringBuilder("""<xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>""")
            .Append($"""<xf numFmtId="0" fontId="1" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1">{wrap}""")
            .Append($"""<xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyBorder="1" applyAlignment="1">{wrap}""");
        for (var i = 0; i < colors.Count; i++) styles.Append($"""<xf numFmtId="0" fontId="0" fillId="{i + 3}" borderId="1" xfId="0" applyFill="1" applyBorder="1" applyAlignment="1">{wrap}""");

        var rows = new StringBuilder();
        Row(["頁碼", "種類", "原文", "筆記", "作者"], 1, 1, 1);
        for (var i = 0; i < markups.Count; i++)
        {
            var m = markups[i];
            var kind = m.Kind == AnnotationKind.Highlight && m.Color is { } color && colors.IndexOf(color) is >= 0 and var at ? at + 3 : 2;
            Row([Number(m.Page), NameOf(m.Kind), m.Text, m.Contents, m.Author], i + 2, 2, kind);
        }

        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        Add("[Content_Types].xml", $"""<Types xmlns="{package}/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
        Add("_rels/.rels", $"""<Relationships xmlns="{package}/relationships"><Relationship Id="rId1" Type="{links}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
        Add("xl/workbook.xml", $"""<workbook xmlns="{main}" xmlns:r="{links}"><sheets><sheet name="重點整理" sheetId="1" r:id="rId1"/></sheets><definedNames><definedName name="_xlnm._FilterDatabase" localSheetId="0" hidden="1">重點整理!$A$1:$E${markups.Count + 1}</definedName><definedName name="_xlnm.Print_Titles" localSheetId="0">重點整理!$1:$1</definedName></definedNames></workbook>""");
        Add("xl/_rels/workbook.xml.rels", $"""<Relationships xmlns="{package}/relationships"><Relationship Id="rId1" Type="{links}/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="{links}/styles" Target="styles.xml"/></Relationships>""");
        const string side = """style="thin"><color rgb="FFBFC4C9"/>""";
        Add("xl/styles.xml", $"""<styleSheet xmlns="{main}"><fonts count="2"><font><sz val="11"/><name val="微軟正黑體"/><family val="2"/><charset val="136"/></font><font><b/><sz val="11"/><name val="微軟正黑體"/><family val="2"/><charset val="136"/></font></fonts><fills count="{colors.Count + 3}"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill>{fills}</fills><borders count="2"><border><left/><right/><top/><bottom/><diagonal/></border><border><left {side}</left><right {side}</right><top {side}</top><bottom {side}</bottom><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="{colors.Count + 3}">{styles}</cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""");
        Add("xl/worksheets/sheet1.xml", $"""<worksheet xmlns="{main}"><sheetPr><pageSetUpPr fitToPage="1"/></sheetPr><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/><selection pane="bottomLeft" activeCell="A2" sqref="A2"/></sheetView></sheetViews><sheetFormatPr defaultRowHeight="16"/><cols><col min="1" max="1" width="8" customWidth="1"/><col min="2" max="2" width="12" customWidth="1"/><col min="3" max="3" width="60" customWidth="1"/><col min="4" max="4" width="40" customWidth="1"/><col min="5" max="5" width="14" customWidth="1"/></cols><sheetData>{rows}</sheetData><autoFilter ref="A1:E{markups.Count + 1}"/><pageMargins left="0.5" right="0.5" top="0.6" bottom="0.6" header="0.3" footer="0.3"/><pageSetup paperSize="9" orientation="landscape" fitToHeight="0"/></worksheet>""");

        void Add(string name, string text)
        {
            using var entry = zip.CreateEntry(name).Open();
            entry.Write(Encoding.UTF8.GetBytes(head + text));
        }

        void Row(string[] texts, int number, int style, int kindStyle)
        {
            rows.Append($"""<row r="{number}">""");
            for (var i = 0; i < texts.Length; i++)
            {
                var look = i == 1 ? kindStyle : style;
                // Text in the file itself is always text. Something that begins with = cannot become a formula.
                if (i == 0 && number > 1) rows.Append($"""<c r="A{number}" s="{look}"><v>{texts[i]}</v></c>""");
                else rows.Append($"""<c r="{(char)('A' + i)}{number}" s="{look}" t="inlineStr"><is><t xml:space="preserve">{EscapeCell(texts[i])}</t></is></c>""");
            }
            rows.Append("</row>");
        }
    }

    private static string EscapeCell(string text)
    {
        if (text.Length > MostInCell) text = string.Concat(text.AsSpan(0, MostInCell), "…（以下省略）");
        // Excel reads _x000D_ as a character, so an underscore before such letters is written as one, too.
        return string.Join('\n', text.Split('\n').Select(DocxWriter.Escape)).Replace("_x", "_x005F_x");
    }

    private static string Number(int page) => (page + 1).ToString(CultureInfo.InvariantCulture);
}
