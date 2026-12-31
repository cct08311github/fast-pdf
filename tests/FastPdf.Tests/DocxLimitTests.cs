using System.IO.Compression;
using System.Xml.Linq;
using FastPdf.Engine;
using FastPdf.Engine.Word;
using Xunit;

namespace FastPdf.Tests;

/// <summary>The written document follows the order and the limits of Word.</summary>
public sealed class DocxLimitTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";

    private static XElement Part(byte[] file, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(file));
        using var stream = zip.GetEntry(name)!.Open();
        return XDocument.Load(stream).Root!;
    }

    private static Paragraph Text(string text, double size = 12, double y = 100, double left = 0, double firstLine = 0) => new()
    {
        Area = new PageRect(72, y, 100, 14), Left = left, FirstLine = firstLine, LineHeight = 14, Tabs = left > 0 ? [(left, false)] : [],
        Runs = [new Run(text, new TextLook("Helvetica", size, false, false, default), null, null, false)],
    };

    private static WordPage Page(double height, List<Block> blocks, string header = "", Paragraph? footer = null) => new()
    {
        Size = new PageSize(612, (float)height),
        Bands = [new Band { Left = 72, Right = 540, Top = 72, Columns = [blocks], Places = [(72, 540)] }],
        Header = header.Length > 0 ? [Text(header, y: 20)] : [],
        Footer = footer is null ? [] : [footer],
    };

    private static byte[] Write(List<WordPage> pages, double size = 12)
    {
        var stream = new MemoryStream();
        new DocxWriter(72, 540) { BodySize = size, HeadingSizes = [size], BodyFont = "Calibri", BodyAsianFont = "新細明體" }.Write(stream, pages);
        return stream.ToArray();
    }

    [Fact]
    public void Settings_follow_the_order_of_the_schema()
    {
        var file = Write([.. Enumerable.Range(0, 5).Select(i => Page(792, [Text("body")], i % 2 == 0 ? "Left side" : "Right side"))]);
        string[] order = ["zoom", "defaultTabStop", "evenAndOddHeaders", "characterSpacingControl", "compat"];
        Assert.Equal(order, Part(file, "word/settings.xml").Elements().Select(e => e.Name.LocalName));
    }

    [Fact]
    public void Sizes_and_places_stay_within_what_Word_accepts()
    {
        var picture = new Picture { Area = new PageRect(1e7, 1e7, 1e7, 1e7), Png = [], Floating = true };
        var file = Write([Page(792, [Text("big", 9000, left: 1e7, firstLine: -1e7), picture])], 9000);
        var parts = new[] { Part(file, "word/document.xml"), Part(file, "word/styles.xml") };
        Assert.All(parts.SelectMany(p => p.Descendants(W + "sz")), e => Assert.InRange((long)e.Attribute(W + "val")!, 2, 3276));
        var twips = parts[0].Descendants().Where(e => e.Name == W + "ind" || e.Name == W + "tab").SelectMany(e => e.Attributes())
            .Where(a => a.Name.LocalName is "left" or "right" or "hanging" or "firstLine" or "pos" && long.TryParse(a.Value, out _)).ToList();
        Assert.NotEmpty(twips);
        Assert.All(twips, a => Assert.InRange(long.Parse(a.Value), -31680, 31680));
        const long most = 31680 * 635;
        Assert.All(parts[0].Descendants(Wp + "posOffset"), e => Assert.InRange((long)e, -most, most));
        Assert.All(parts[0].Descendants(Wp + "extent"), e => Assert.InRange((long)e.Attribute("cx")!, 0, most));
    }

    [Fact]
    public void The_footer_is_placed_by_the_size_of_the_page_it_comes_from()
    {
        var pages = Enumerable.Range(0, 3).Select(_ => Page(792, [Text("body")], footer: Text("Footer", y: 750))).ToList();
        pages.Add(Page(1000, [Text("body")]));
        var margin = Part(Write(pages), "word/document.xml").Descendants(W + "pgMar").First();
        // 792 - 750 - 14 - 2 points.
        Assert.Equal(520, (int)margin.Attribute(W + "footer")!);
    }
}
