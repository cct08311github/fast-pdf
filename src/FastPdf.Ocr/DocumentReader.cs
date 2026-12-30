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
        // Taken before the first page is painted: the text belongs to the pages as they are now.
        var revision = await document.GetRevisionAsync(ct).ConfigureAwait(false);
            var lines = await Task.Run(() => reader.Read(new ColorPicture(pixels, width, height), ct), ct).ConfigureAwait(false);
            if (lines.Count == 0) nothing.Add(pages[i]);
            else
            {
                read.Add((pages[i], lines.Select(l => l.Scale(1 / scale)).ToArray()));
                if (lines.Sum(l => l.Sure * l.Characters.Count) / lines.Sum(l => l.Characters.Count) < SureEnough) unsure.Add(pages[i]);
            }
            progress?.Report(i + 1);
        }
        var read = texts.Where(t => t.Text.Lines.Count > 0).Select(t => (t.Page, t.Text.Lines)).ToArray();
        if (read.Length > 0) await document.AddReadTextAsync(read, ct, revision).ConfigureAwait(false);
        return Summarize(texts);
    }

    internal static ReadResult Summarize(IReadOnlyList<(int Page, PageText Text)> pages)
    {
        var read = pages.Where(p => p.Text.Lines.Count > 0).ToArray();
        // A page whose lines were all left out has text, so it does not count as one with nothing on it.
        var nothing = pages.Where(p => p.Text is { Lines.Count: 0, LeftOut: 0, Unfinished: false }).Select(p => p.Page).ToArray();
        var leftOut = pages.Where(p => p.Text.LeftOut > 0).ToArray();
        var unsure = read.Where(p => p.Text.Lines.Sum(l => l.Sure * l.Characters.Count) / p.Text.Lines.Sum(l => l.Characters.Count) < SureEnough).Select(p => p.Page).ToArray();
        return new ReadResult(read.Length, read.Sum(p => p.Text.Lines.Sum(l => l.Characters.Count(c => c.Text != " "))), nothing, unsure)
        {
            LeftOut = [.. leftOut.Select(p => p.Page)],
            LinesLeftOut = leftOut.Sum(p => p.Text.LeftOut),
            Unfinished = [.. pages.Where(p => p.Text.Unfinished).Select(p => p.Page)],
        };
    }
}
