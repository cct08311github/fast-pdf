using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace FastPdf.Engine.Word;

/// <summary>Writes a Word document (.docx): a zip file with XML inside.</summary>
internal sealed class DocxWriter(double left, double right)
{
    private const string Head = """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""";
    private const string Spaces = """xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:pic="http://schemas.openxmlformats.org/drawingml/2006/picture" """;
    /// <summary>The longest side of a page and the farthest place that Word accepts: 22 inches.</summary>
    internal const double MostPoints = 1584;
    private readonly List<byte[]> _pictures = [];
    private readonly StringBuilder _xml = new();

    public required double BodySize { get; init; }
    public required string BodyFont { get; init; }
    public required string BodyAsianFont { get; init; }
    public double[] HeadingSizes { get; init; } = [];
    public int? FirstNumber { get; init; }

    public void Write(Stream stream, List<WordPage> pages)
    {
        // Books have other text at the top of left and right pages.
        var start = Math.Max(0, FirstNumber ?? 1);
        var odd = Usual(pages.Where((_, i) => i > 0 && (i + start) % 2 != 0));
        var even = Usual(pages.Where((_, i) => i > 0 && (i + start) % 2 == 0));
        if (odd.Header.Count + odd.Footer.Count == 0) odd = even;
        if (even.Header.Count + even.Footer.Count == 0) even = odd;
        var twoSided = Kind(odd) != Kind(even);
        if (!twoSided) even = odd;
        var (header, footer) = odd;
        var firstDiffers = pages.Count > 1 && Kind((pages[0].Header, pages[0].Footer)) != Kind(start % 2 != 0 ? odd : even);
        if (pages.Count == 1) (header, footer) = (pages[0].Header, pages[0].Footer);
        Body(pages, header, footer, firstDiffers);

        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        Add(zip, "[Content_Types].xml", $"""{Head}<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Default Extension="png" ContentType="image/png"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/><Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/><Override PartName="/word/numbering.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml"/><Override PartName="/word/settings.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.settings+xml"/><Override PartName="/word/header1.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml"/><Override PartName="/word/footer1.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footer+xml"/><Override PartName="/word/header2.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml"/><Override PartName="/word/footer2.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footer+xml"/><Override PartName="/word/header3.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml"/><Override PartName="/word/footer3.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footer+xml"/></Types>""");
        Add(zip, "_rels/.rels", $"""{Head}<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>""");
        const string kind = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
        var links = new StringBuilder($"""{Head}<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rIdS" Type="{kind}styles" Target="styles.xml"/><Relationship Id="rIdN" Type="{kind}numbering" Target="numbering.xml"/><Relationship Id="rIdT" Type="{kind}settings" Target="settings.xml"/><Relationship Id="rIdH" Type="{kind}header" Target="header1.xml"/><Relationship Id="rIdF" Type="{kind}footer" Target="footer1.xml"/><Relationship Id="rIdH2" Type="{kind}header" Target="header2.xml"/><Relationship Id="rIdF2" Type="{kind}footer" Target="footer2.xml"/><Relationship Id="rIdH3" Type="{kind}header" Target="header3.xml"/><Relationship Id="rIdF3" Type="{kind}footer" Target="footer3.xml"/>""");
        for (var i = 0; i < _pictures.Count; i++) links.Append($"""<Relationship Id="rId{i + 1}" Type="{kind}image" Target="media/image{i + 1}.png"/>""");
        Add(zip, "word/_rels/document.xml.rels", links.Append("</Relationships>").ToString());
        Add(zip, "word/document.xml", $"{Head}<w:document {Spaces}><w:body>{_xml}</w:body></w:document>");
        foreach (var (number, edges) in new[] { (1, (Header: header, Footer: footer)), (2, even), (3, (pages[0].Header, pages[0].Footer)) })
        {
            Add(zip, $"word/header{number}.xml", $"{Head}<w:hdr {Spaces}>{Text(edges.Header)}</w:hdr>");
            Add(zip, $"word/footer{number}.xml", $"{Head}<w:ftr {Spaces}>{Text(edges.Footer)}</w:ftr>");
        }
        Add(zip, "word/styles.xml", Styles());
        Add(zip, "word/numbering.xml", $"""{Head}<w:numbering {Spaces}><w:abstractNum w:abstractNumId="0"><w:multiLevelType w:val="hybridMultilevel"/><w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="bullet"/><w:lvlText w:val="•"/><w:lvlJc w:val="left"/><w:pPr><w:ind w:left="480" w:hanging="480"/></w:pPr></w:lvl></w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num></w:numbering>""");
        Add(zip, "word/settings.xml", $"""{Head}<w:settings {Spaces}><w:zoom w:percent="100"/><w:defaultTabStop w:val="480"/>{(twoSided ? "<w:evenAndOddHeaders/>" : "")}<w:characterSpacingControl w:val="doNotCompress"/><w:compat><w:compatSetting w:name="compatibilityMode" w:uri="http://schemas.microsoft.com/office/word" w:val="15"/></w:compat></w:settings>""");
        for (var i = 0; i < _pictures.Count; i++)
        {
            using var entry = zip.CreateEntry($"word/media/image{i + 1}.png", CompressionLevel.NoCompression).Open();
            entry.Write(_pictures[i]);
        }

        static void Add(ZipArchive zip, string name, string text)
        {
            using var entry = zip.CreateEntry(name).Open();
            entry.Write(Encoding.UTF8.GetBytes(text));
        }

        string Text(List<Paragraph> paragraphs)
        {
            _xml.Clear();
            foreach (var paragraph in paragraphs) Write(paragraph, null);
            if (paragraphs.Count == 0) Spacer(1, false);
            return _xml.ToString();
        }
    }

    private static (List<Paragraph> Header, List<Paragraph> Footer) Usual(IEnumerable<WordPage> pages) =>
        pages.Where(p => p.Edges.Length > 0).GroupBy(p => Kind((p.Header, p.Footer))).OrderByDescending(g => g.Count()).Select(g => (g.First().Header, g.First().Footer)).FirstOrDefault(([], []));

    private static string Kind((List<Paragraph> Header, List<Paragraph> Footer) edges) =>
        $"{string.Join('\n', edges.Header.Select(p => p.Template))}\f{string.Join('\n', edges.Footer.Select(p => p.Template))}";

    private void Body(List<WordPage> pages, List<Paragraph> header, List<Paragraph> footer, bool firstDiffers)
    {
        var bodies = pages.SelectMany(p => p.Bands.SelectMany(b => b.Columns.SelectMany(c => c)).Select(b => (p.Size.Height, b.Area))).ToList();
        var top = bodies.Count == 0 ? 72 : Math.Clamp(bodies.Min(b => b.Area.Y), 4, 200);
        var under = bodies.Count == 0 ? 72 : Math.Clamp(bodies.Min(b => b.Height - b.Area.Y - b.Area.Height) - 40, 4, 72);
        var headerTop = header.Count == 0 ? Math.Min(20, top) : Math.Max(5, header[0].Area.Y - 2);
        var footerBottom = footer.Count == 0 ? 14 : Math.Max(5, (pages.FirstOrDefault(p => ReferenceEquals(p.Footer, footer)) ?? pages[^1]).Size.Height - footer[^1].Area.Y - footer[^1].Area.Height - 2);

        // Each band with other columns, and each page of another size, is a section of the document.
        var bands = pages.SelectMany((p, i) => p.Bands.Count == 0
            ? [(Page: i, First: true, Band: new Band { Left = left, Right = right, Top = top, Columns = [[]], Places = [(left, right)] })]
            : p.Bands.Select((b, n) => (Page: i, First: n == 0, Band: b))).ToList();
        var started = false;
        for (var i = 0; i < bands.Count; i++)
        {
            var (page, first, band) = bands[i];
            var newSection = i > 0 && !Same(bands[i - 1], bands[i]);
            var bottom = first ? top : bands[i - 1].Band.Columns.SelectMany(c => c).Select(b => b.Area.Y + b.Area.Height).DefaultIfEmpty(top).Max();
            for (var c = 0; c < band.Columns.Count; c++)
            {
                var column = band.Columns[c];
                var flows = band.Flows.Contains(c) && !newSection | c > 0;
                var breakPage = c == 0 && first && i > 0 && !newSection && !flows;
                var gap = Math.Max(0, (column.Count > 0 ? column[0].Area.Y : bottom) - (first || c > 0 ? c > 0 ? band.Top : top : bottom));
                if (flows) gap = 0;
                // Text far down on the page moves up a little, so that it surely fits.
                if (gap > 60 && band.Columns.SelectMany(x => x).Select(b => b.Area.Y + b.Area.Height).DefaultIfEmpty(0).Max() > pages[page].Size.Height - 45) gap -= 15;
                if (c > 0 && !flows) _xml.Append("""<w:p><w:pPr><w:spacing w:before="0" w:after="0" w:line="20" w:lineRule="exact"/></w:pPr><w:r><w:br w:type="column"/></w:r></w:p>""");
                const double fewPoints = 24;
                if (column.FirstOrDefault() is Paragraph head && !flows && gap < fewPoints)
                {
                    head.Before = Math.Max(0, gap - Math.Max(0, head.LineHeight * 0.8 - head.Size * 0.86));
                    head.PageBreakBefore = breakPage;
                }
                else if (breakPage || gap > 2 || column.Count == 0 && !flows) Spacer(Math.Max(1, gap), breakPage);
                for (var b = 0; b < column.Count; b++)
                {
                    var last = b == column.Count - 1 && c == band.Columns.Count - 1 && i + 1 < bands.Count && !Same(bands[i], bands[i + 1]);
                    var section = last ? Section(i) : null;
                    if (column[b] is Paragraph p) Write(p, section);
                    else
                    {
                        if (column[b] is Table t) Write(t);
                        else Write((Picture)column[b]);
                        // Two tables would become one without something between them.
                        if (section is not null || column[b] is Table && (b + 1 == column.Count || column[b + 1] is not Paragraph)) Spacer(1, false, section);
                    }
                }
                if (column.Count == 0 && i + 1 < bands.Count && !Same(bands[i], bands[i + 1]) && c == band.Columns.Count - 1) Spacer(1, false, Section(i));
            }
        }
        if (bands.Count > 0) _xml.Append(Section(bands.Count - 1));

        bool Same((int Page, bool First, Band Band) a, (int Page, bool First, Band Band) b) =>
            (a.Band.Columns.Count == 1 && b.Band.Columns.Count == 1 || b.First && b.Band.Flows.Contains(0) && a.Band.Columns.Count == b.Band.Columns.Count) && Close(pages[a.Page].Size, pages[b.Page].Size);

        string Section(int index)
        {
            var (page, _, band) = bands[index];
            var begin = index;
            while (begin > 0 && Same(bands[begin - 1], bands[begin])) begin--;
            var size = pages[page].Size;
            var columns = band.Columns.Count;
            var kind = begin > 0 && !bands[begin].First ? "continuous" : "nextPage";
            var text = new StringBuilder("<w:sectPr>");
            if (!started) text.Append("""<w:headerReference w:type="default" r:id="rIdH"/><w:headerReference w:type="even" r:id="rIdH2"/><w:headerReference w:type="first" r:id="rIdH3"/><w:footerReference w:type="default" r:id="rIdF"/><w:footerReference w:type="even" r:id="rIdF2"/><w:footerReference w:type="first" r:id="rIdF3"/>""");
            text.Append($"""<w:type w:val="{kind}"/><w:pgSz w:w="{T(size.Width)}" w:h="{T(size.Height)}"{(size.Width > size.Height ? " w:orient=\"landscape\"" : "")}/>""");
            var end = columns > 1 ? band.Right : right;
            text.Append($"""<w:pgMar w:top="{T(top)}" w:right="{T(Math.Max(10, size.Width - end - 1))}" w:bottom="{T(under)}" w:left="{T(Math.Max(0, columns > 1 ? band.Left : left))}" w:header="{T(headerTop)}" w:footer="{T(footerBottom)}" w:gutter="0"/>""");
            if (!started && FirstNumber is { } number and not 1) text.Append($"""<w:pgNumType w:start="{Math.Max(0, number)}"/>""");
            if (columns > 1)
            {
                text.Append($"""<w:cols w:num="{columns}" w:equalWidth="0">""");
                for (var c = 0; c < columns; c++)
                    text.Append($"""<w:col w:w="{T(band.Places[c].Right - band.Places[c].Left + (c == columns - 1 ? 1 : 0))}"{(c < columns - 1 ? $" w:space=\"{T(band.Places[c + 1].Left - band.Places[c].Right)}\"" : "")}/>""");
                text.Append("</w:cols>");
            }
            if (!started && firstDiffers) text.Append("<w:titlePg/>");
            started = true;
            return text.Append("</w:sectPr>").ToString();
        }
    }

    private static bool Close(PageSize a, PageSize b) => Math.Abs(a.Width - b.Width) < 2 && Math.Abs(a.Height - b.Height) < 2;

    private void Spacer(double height, bool pageBreak, string? section = null) =>
        _xml.Append($"""<w:p><w:pPr>{(pageBreak ? "<w:pageBreakBefore/>" : "")}<w:spacing w:before="0" w:after="0" w:line="{T(Math.Max(1, height))}" w:lineRule="exact"/><w:rPr><w:sz w:val="2"/></w:rPr>{section}</w:pPr></w:p>""");

    private void Write(Paragraph p, string? section)
    {
        _xml.Append("<w:p><w:pPr>");
        if (p.Heading > 0) _xml.Append($"""<w:pStyle w:val="Heading{p.Heading}"/>""");
        if (p.PageBreakBefore) _xml.Append("<w:pageBreakBefore/>");
        _xml.Append("""<w:widowControl w:val="0"/>""");
        if (p.Bullet) _xml.Append("""<w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr>""");
        if (p.RuleBelow) _xml.Append("""<w:pBdr><w:bottom w:val="single" w:sz="4" w:space="1" w:color="auto"/></w:pBdr>""");
        if (p.Tabs.Count > 0) _xml.Append("<w:tabs>").AppendJoin("", p.Tabs.Select(t => $"""<w:tab w:val="{(t.Ends ? "right" : "left")}" w:pos="{T(t.At)}"/>""")).Append("</w:tabs>");
        _xml.Append($"""<w:spacing w:before="{T(p.Before)}" w:after="{T(p.After)}" w:line="{T(p.LineHeight)}" w:lineRule="exact"/>""");
        if (p.Bullet || Math.Abs(p.Left) > 0.5 || Math.Abs(p.Right) > 0.5 || p.FirstLine != 0)
            _xml.Append($"""<w:ind w:left="{T(p.Left)}" w:right="{T(p.Right)}" {(p.FirstLine < 0 ? $"w:hanging=\"{T(-p.FirstLine)}\"" : $"w:firstLine=\"{T(p.FirstLine)}\"")}/>""");
        _xml.Append($"""<w:jc w:val="{p.Alignment switch { Alignment.Center => "center", Alignment.Right => "right", Alignment.Justified => "both", _ => "left" }}"/>{section}</w:pPr>""");
        foreach (var run in p.Runs) Write(run);
        _xml.Append("</w:p>");
    }

    private void Write(Run run)
    {
        var format = Format(run);
        if (run.IsPageNumber)
        {
            // A shared template must not cache the number of the particular page it came from.
            _xml.Append($"""<w:r>{format}<w:fldChar w:fldCharType="begin"/></w:r><w:r>{format}<w:instrText xml:space="preserve"> PAGE </w:instrText></w:r><w:r>{format}<w:fldChar w:fldCharType="separate"/></w:r><w:r>{format}<w:t>1</w:t></w:r><w:r>{format}<w:fldChar w:fldCharType="end"/></w:r>""");
            return;
        }
        if (run.Text.Length == 0) return;
        _xml.Append("<w:r>").Append(format);
        var pieces = run.Text.Split('\t');
        for (var i = 0; i < pieces.Length; i++)
        {
            if (i > 0) _xml.Append("<w:tab/>");
            if (pieces[i].Length > 0) _xml.Append("""<w:t xml:space="preserve">""").Append(Escape(pieces[i])).Append("</w:t>");
        }
        _xml.Append("</w:r>");
    }

    private string Format(Run run)
    {
        var text = new StringBuilder("<w:rPr>");
        var latin = run.Latin is null ? null : FontNames.Find(run.Latin, false);
        var asian = run.Asian is null ? null : FontNames.Find(run.Asian, true);
        latin ??= asian;
        asian ??= FontNames.IsAsian(latin ?? "") ? latin : null;
        if (latin is not null) text.Append($"""<w:rFonts w:ascii="{Escape(latin)}" w:hAnsi="{Escape(latin)}"{(asian is null ? "" : $" w:eastAsia=\"{Escape(asian)}\"")}/>""");
        text.Append(run.Look.Bold ? "<w:b/>" : """<w:b w:val="0"/>""");
        if (run.Look.Italic) text.Append("<w:i/>");
        var c = run.Look.Color;
        text.Append($"""<w:color w:val="{c.R:X2}{c.G:X2}{c.B:X2}"/><w:sz w:val="{HalfPoints(run.Look.Size)}"/>""");
        if (run.Underline) text.Append("""<w:u w:val="single"/>""");
        if (run.Look.Back is { } back) text.Append($"""<w:shd w:val="clear" w:color="auto" w:fill="{back.R:X2}{back.G:X2}{back.B:X2}"/>""");
        if (run.Shift != 0) text.Append($"""<w:vertAlign w:val="{(run.Shift > 0 ? "superscript" : "subscript")}"/>""");
        return text.Append("</w:rPr>").ToString();
    }

    private void Write(Table table)
    {
        _xml.Append($"""<w:tbl><w:tblPr><w:tblW w:w="{T(table.Widths.Sum())}" w:type="dxa"/><w:tblInd w:w="{T(table.Left)}" w:type="dxa"/><w:tblLayout w:type="fixed"/><w:tblCellMar><w:left w:w="{T(table.Padding)}" w:type="dxa"/><w:right w:w="{T(table.Padding)}" w:type="dxa"/></w:tblCellMar></w:tblPr><w:tblGrid>""");
        foreach (var width in table.Widths) _xml.Append($"""<w:gridCol w:w="{T(width)}"/>""");
        _xml.Append("</w:tblGrid>");
        var head = table.HeadRows;
        foreach (var (height, cells) in table.Rows)
        {
            _xml.Append($"""<w:tr><w:trPr><w:cantSplit/><w:trHeight w:val="{T(height)}" w:hRule="atLeast"/>{(head-- > 0 ? "<w:tblHeader/>" : "")}</w:trPr>""");
            foreach (var cell in cells)
            {
                _xml.Append($"""<w:tc><w:tcPr><w:tcW w:w="{T(table.Widths.Skip(cell.Column).Take(cell.Span).Sum())}" w:type="dxa"/>""");
                if (cell.Span > 1) _xml.Append($"""<w:gridSpan w:val="{cell.Span}"/>""");
                if (cell.StartsMerge) _xml.Append("""<w:vMerge w:val="restart"/>""");
                else if (cell.ContinuesAbove) _xml.Append("<w:vMerge/>");
                _xml.Append("<w:tcBorders>").Append(Border("top", cell.Top)).Append(Border("left", cell.LeftEdge)).Append(Border("bottom", cell.Bottom)).Append(Border("right", cell.RightEdge)).Append("</w:tcBorders>");
                if (cell.Fill is { } f) _xml.Append($"""<w:shd w:val="clear" w:color="auto" w:fill="{f.R:X2}{f.G:X2}{f.B:X2}"/>""");
                if (cell.Centered) _xml.Append("""<w:vAlign w:val="center"/>""");
                _xml.Append("</w:tcPr>");
                foreach (var paragraph in cell.Text) Write(paragraph, null);
                if (cell.Text.Count == 0) Spacer(2, false);
                _xml.Append("</w:tc>");
            }
            _xml.Append("</w:tr>");
        }
        _xml.Append("</w:tbl>");

        string Border(string side, bool shown) => shown ? $"""<w:{side} w:val="single" w:sz="4" w:space="0" w:color="{table.LineColor.R:X2}{table.LineColor.G:X2}{table.LineColor.B:X2}"/>""" : $"""<w:{side} w:val="nil"/>""";
    }

    private void Write(Picture picture)
    {
        _pictures.Add(picture.Png);
        var id = _pictures.Count;
        long w = E(picture.Area.Width), h = E(picture.Area.Height);
        var graphic = $"""<wp:docPr id="{id}" name="圖片 {id}"/><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture"><pic:pic><pic:nvPicPr><pic:cNvPr id="{id}" name="image{id}.png"/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed="rId{id}"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill><pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="{w}" cy="{h}"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic>""";
        if (picture.Floating)
            _xml.Append($"""<w:p><w:pPr><w:spacing w:before="0" w:after="0" w:line="20" w:lineRule="exact"/></w:pPr><w:r><w:drawing><wp:anchor distT="0" distB="0" distL="60000" distR="60000" simplePos="0" relativeHeight="{id}" behindDoc="0" locked="0" layoutInCell="1" allowOverlap="1"><wp:simplePos x="0" y="0"/><wp:positionH relativeFrom="page"><wp:posOffset>{E(picture.Area.X)}</wp:posOffset></wp:positionH><wp:positionV relativeFrom="page"><wp:posOffset>{E(picture.Area.Y)}</wp:posOffset></wp:positionV><wp:extent cx="{w}" cy="{h}"/>{(picture.Alone ? "<wp:wrapNone/>" : "<wp:wrapSquare wrapText=\"bothSides\"/>")}{graphic}</wp:anchor></w:drawing></w:r></w:p>""");
        else
            _xml.Append($"""<w:p><w:pPr><w:spacing w:before="{T(picture.Before)}" w:after="0" w:line="240" w:lineRule="auto"/><w:ind w:left="{T(picture.Left)}"/></w:pPr><w:r><w:rPr><w:sz w:val="2"/></w:rPr><w:drawing><wp:inline distT="0" distB="0" distL="0" distR="0"><wp:extent cx="{w}" cy="{h}"/>{graphic}</wp:inline></w:drawing></w:r></w:p>""");

        static long E(double points) => (long)(Math.Clamp(points, -MostPoints, MostPoints) * 12700);
    }

    private string Styles()
    {
        var text = new StringBuilder($"""{Head}<w:styles {Spaces}><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="{Escape(BodyFont)}" w:hAnsi="{Escape(BodyFont)}" w:eastAsia="{Escape(BodyAsianFont)}"/><w:sz w:val="{HalfPoints(BodySize)}"/><w:lang w:val="en-US" w:eastAsia="zh-TW"/></w:rPr></w:rPrDefault><w:pPrDefault/></w:docDefaults><w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/><w:qFormat/></w:style>""");
        for (var i = 1; i <= HeadingSizes.Length; i++)
            text.Append($"""<w:style w:type="paragraph" w:styleId="Heading{i}"><w:name w:val="heading {i}"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:outlineLvl w:val="{i - 1}"/></w:pPr><w:rPr><w:b/><w:sz w:val="{HalfPoints(HeadingSizes[i - 1])}"/></w:rPr></w:style>""");
        return text.Append("</w:styles>").ToString();
    }

    /// <summary>Word counts in twentieths of a point.</summary>
    private static string T(double points) => ((int)Math.Round(Math.Clamp(points, -MostPoints, MostPoints) * 20)).ToString(CultureInfo.InvariantCulture);

    /// <summary>Letter sizes are in half points, and Word ends at 1638 points.</summary>
    private static string HalfPoints(double size) => Math.Clamp(Math.Round(size * 2), 2, 3276).ToString(CultureInfo.InvariantCulture);

    internal static string Escape(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) result.Append(c).Append(text[++i]);
            else if (c < ' ' || char.IsSurrogate(c) || c >= '\uFFFE') result.Append(' ');
            else if (c == '\u00AD') result.Append('-');
            else result.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", _ => c.ToString() });
        }
        return result.ToString();
    }
}
