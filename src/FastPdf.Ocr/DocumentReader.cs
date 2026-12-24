using FastPdf.Engine;

namespace FastPdf.Ocr;

/// <summary>What reading a document gave. Pages count from 0.</summary>
public sealed record ReadResult(int PagesRead, int Characters, IReadOnlyList<int> NothingFound, IReadOnlyList<int> Unsure);

/// <summary>Reads the pages of a document and puts the text into it.</summary>
public static class DocumentReader
{
    /// <summary>Below this a page probably has mistakes that a person should look for.</summary>
    private const double SureEnough = 0.85;

    public static async Task<ReadResult> ReadAsync(PdfDocument document, IReadOnlyList<int> pages, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        using var reader = await Task.Run(() => new PageReader(), ct).ConfigureAwait(false);
        var read = new List<(int Page, IReadOnlyList<ReadLine> Lines)>();
        var nothing = new List<int>();
        var unsure = new List<int>();
        for (var i = 0; i < pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (pixels, width, height, scale) = await document.PaintForReadingAsync(pages[i], ct).ConfigureAwait(false);
            var lines = await Task.Run(() => reader.Read(new ColorPicture(pixels, width, height), ct), ct).ConfigureAwait(false);
            if (lines.Count == 0) nothing.Add(pages[i]);
            else
            {
                read.Add((pages[i], lines.Select(l => l.Scale(1 / scale)).ToArray()));
                if (lines.Sum(l => l.Sure * l.Characters.Count) / lines.Sum(l => l.Characters.Count) < SureEnough) unsure.Add(pages[i]);
            }
            progress?.Report(i + 1);
        }
        if (read.Count > 0) await document.AddReadTextAsync(read, ct).ConfigureAwait(false);
        return new ReadResult(read.Count, read.Sum(p => p.Lines.Sum(l => l.Characters.Count(c => c.Text != " "))), nothing, unsure);
    }
}
