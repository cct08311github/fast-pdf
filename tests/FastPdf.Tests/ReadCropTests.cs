using System.Text;
using FastPdf.Engine;
using FastPdf.Ocr;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Pages that cannot take text are named before the long work of reading starts.</summary>
public sealed class ReadCropTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Count : IProgress<int>
    {
        public int Reports;
        public void Report(int value) => Reports++;
    }

    [Fact]
    public async Task A_cropped_page_is_refused_before_any_page_is_read()
    {
        PageReader.Folder = Environment.GetEnvironmentVariable("FASTPDF_TEST_OCR");
        static byte[] Latin(string text) => Encoding.Latin1.GetBytes(text);
        var path = Path.Combine(_dir, "crop.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(new()
        {
            [1] = Latin("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Latin("<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >>"),
            [3] = Latin("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] >>"),
            [4] = Latin("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /CropBox [10 10 290 190] >>"),
        }));
        var doc = await PdfDocument.OpenAsync(path);
        try
        {
            var progress = new Count();
            var refused = await Assert.ThrowsAsync<ContentChangeException>(() => DocumentReader.ReadAsync(doc, [0, 1], progress));
            Assert.Contains("第 2 頁", refused.Message);
            Assert.Equal(0, progress.Reports);
            Assert.False(doc.IsModified);
            Assert.False(doc.CanUndo);
        }
        finally { await doc.CloseAsync(); }
    }
}
