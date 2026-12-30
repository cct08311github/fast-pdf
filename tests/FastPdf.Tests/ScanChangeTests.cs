using FastPdf.Engine;
using FastPdf.Ocr;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Needs qpdf and the networks, like ReadingTests.</summary>
public sealed class ScanChangeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf 辨識修改").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Now(Action<int> act) : IProgress<int>
    {
        public void Report(int value) => act(value);
    }

    [Fact]
    public async Task A_change_while_pages_are_read_stops_the_writing()
    {
        var tool = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(string.IsNullOrEmpty(tool), "FASTPDF_TEST_QPDF is not set.");
        PageReader.Folder = Environment.GetEnvironmentVariable("FASTPDF_TEST_OCR");
        Assert.SkipWhen(string.IsNullOrEmpty(PageReader.Folder), "FASTPDF_TEST_OCR is not set.");
        Qpdf.Shared = new Qpdf(tool!);
        var path = Path.Combine(_dir, "scan.pdf");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "scan-new.pdf"), path);
        var doc = await PdfDocument.OpenAsync(path);
        var change = new Now(_ => doc.AddReadTextAsync([(1, [new ReadLine(50, 50, 24, 12, 0, [new ReadCharacter("中", 0, 12), new ReadCharacter("途", 12, 24)], 1)])]).GetAwaiter().GetResult());
        await Assert.ThrowsAsync<InvalidOperationException>(() => DocumentReader.ReadAsync(doc, [0], change));
        // Only the change that was made in between is there.
        Assert.Equal([0, 2], await doc.FindPagesWithoutTextAsync());
        await doc.CloseAsync();
    }
}
