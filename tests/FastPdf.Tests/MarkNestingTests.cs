using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Marked parts inside each other must not make reading a page grow with the square of their number.</summary>
public sealed class MarkNestingTests
{
    [Fact]
    public void Many_marked_parts_inside_each_other_are_read_and_changed_quickly()
    {
        const int levels = 10_000;
        var data = Encoding.Latin1.GetBytes("BT " + string.Concat(Enumerable.Repeat("/S << /ActualText (a) >> BDC (b) Tj ", levels)) + "ET");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var content = new ContentStream(data);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 20_000_000);
        foreach (var text in content.Texts) content.Replace(text, [new TextElement([(byte)'c'], 0)]);
        var saved = Encoding.Latin1.GetString(content.ToParts([data.Length])[0]);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 60_000_000);
        Assert.Equal(levels, content.Texts.Count);
        Assert.DoesNotContain("(a)", saved);
    }
}
