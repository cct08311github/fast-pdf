namespace FastPdf.Engine.Word;

/// <summary>What a Word document is made of. All lengths are in points.</summary>
internal abstract class Block
{
    public required PageRect Area { get; init; }
}

internal enum Alignment { Left, Center, Right, Justified }

/// <summary>Letters that look the same. Chinese and Latin letters may come from two fonts.</summary>
internal sealed record Run(string Text, TextLook Look, TextLook? Latin, TextLook? Asian, bool Underline, int Shift = 0)
{
    public bool IsPageNumber { get; init; }
}

internal sealed class Paragraph : Block
{
    public List<Run> Runs { get; init; } = [];
    public Alignment Alignment { get; init; }
    /// <summary>From the left and right edge of the place that the paragraph stands in.</summary>
    public double Left { get; set; }
    public double Right { get; set; }
    /// <summary>How far the first line starts to the right of the others. Negative for lists.</summary>
    public double FirstLine { get; init; }
    public double LineHeight { get; set; }
    public double Before { get; set; }
    public double After { get; set; }
    public bool Bullet { get; init; }
    /// <summary>Where the text after each wide gap starts, or ends when it stands at the right edge.</summary>
    public List<(double At, bool Ends)> Tabs { get; init; } = [];
    public int Heading { get; set; }
    public bool RuleBelow { get; set; }
    public bool PageBreakBefore { get; set; }
    public bool ColumnBreakBefore { get; set; }
    public int LineCount { get; init; }
    /// <summary>The last line reaches the right edge, so the text may continue in the next column or page.</summary>
    public bool EndsFull { get; set; }
    public double Size => Runs.Count == 0 ? 0 : Runs.MaxBy(r => r.Text.Length)!.Look.Size;
    public string Text => string.Concat(Runs.Select(r => r.Text));
    public string Template => string.Concat(Runs.Select(r => r.IsPageNumber ? "#p" : r.Text.Replace("#", "##", StringComparison.Ordinal)));
}

internal sealed class Cell
{
    public required int Column { get; init; }
    public int Span { get; init; } = 1;
    public bool ContinuesAbove { get; init; }
    public bool StartsMerge { get; init; }
    public PdfColor? Fill { get; init; }
    public bool Top { get; init; }
    public bool Bottom { get; init; }
    public bool LeftEdge { get; init; }
    public bool RightEdge { get; init; }
    public bool Centered { get; init; }
    public List<Paragraph> Text { get; init; } = [];
}

internal sealed class Table : Block
{
    public double Left { get; set; }
    public required double[] Widths { get; init; }
    public required List<(double Height, List<Cell> Cells)> Rows { get; init; }
    public double Padding { get; init; }
    public PdfColor LineColor { get; init; }
    /// <summary>How many rows at the top are shown again on each page.</summary>
    public int HeadRows { get; set; }
}

internal sealed class Picture : Block
{
    public required byte[] Png { get; init; }
    public double Left { get; set; }
    public double Before { get; set; }
    /// <summary>Text stands next to it, so it keeps its place on the page.</summary>
    public bool Floating { get; init; }
    /// <summary>The text beside it has its own indents, so it need not be pushed away.</summary>
    public bool Alone { get; init; }
}

/// <summary>Blocks below each other, in one or more columns.</summary>
internal sealed class Band
{
    public required double Left { get; init; }
    public required double Right { get; init; }
    public required double Top { get; init; }
    public required List<List<Block>> Columns { get; init; }
    public List<(double Left, double Right)> Places { get; init; } = [];
    /// <summary>The columns whose text runs on from the column or page before, so they need no break.</summary>
    public HashSet<int> Flows { get; } = [];
}

internal sealed class WordPage
{
    public required PageSize Size { get; init; }
    public required List<Band> Bands { get; init; }
    public List<Paragraph> Header { get; init; } = [];
    public List<Paragraph> Footer { get; init; } = [];
    public string Edges => string.Concat(Header.Concat(Footer).Select(p => p.Text));
}
