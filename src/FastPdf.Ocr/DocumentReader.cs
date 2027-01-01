using FastPdf.Engine;

namespace FastPdf.Ocr;

/// <summary>What reading a document gave. Pages count from 0.</summary>
public sealed record ReadResult(int PagesRead, int Characters, IReadOnlyList<int> NothingFound, IReadOnlyList<int> Unsure)
{
    /// <summary>Pages with lines that were too unsure to add, and how many lines those are together.</summary>
    public IReadOnlyList<int> LeftOut { get; init; } = [];
    public int LinesLeftOut { get; init; }

    /// <summary>Pages that have more lines than are looked for.</summary>
    public IReadOnlyList<int> Unfinished { get; init; } = [];
}

/// <summary>Reads the pages of a document and puts the text into it.</summary>
public static class DocumentReader
{
    /// <summary>Below this a page probably has mistakes that a person should look for.</summary>
    private const double SureEnough = 0.85;

    public static Task<ReadResult> ReadAsync(PdfDocument document, IReadOnlyList<int> pages, IProgress<int>? progress = null, CancellationToken ct = default) =>
        ReadAsync(document, pages, progress, null, ct);

    /// <summary>Only the interactive reader can approve skipping pages. Batch jobs refuse the original selection.</summary>
    public static async Task<ReadResult> ReadAsync(PdfDocument document, IReadOnlyList<int> pages, IProgress<int>? progress,
        Func<IReadOnlyList<int>, int, Task<bool>>? confirmSkip, CancellationToken ct)
    {
        // Take the revision before the question and keep it until the final write.
        var revision = await document.GetRevisionAsync(ct);
        if (confirmSkip is null) await document.CheckReadTextPagesAsync(pages, ct).ConfigureAwait(false);
        else pages = await SelectPagesAsync(document, pages, revision, confirmSkip, ct);
        using var reader = await Task.Run(() => new PageReader(), ct).ConfigureAwait(false);
        var texts = new List<(int Page, PageText Text)>();
        for (var i = 0; i < pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (pixels, width, height, scale) = await document.PaintForReadingAsync(pages[i], ct).ConfigureAwait(false);
            var text = await Task.Run(() => reader.ReadPage(new ColorPicture(pixels, width, height), ct), ct).ConfigureAwait(false);
            texts.Add((pages[i], text with { Lines = [.. text.Lines.Select(l => l.Scale(1 / scale))] }));
            progress?.Report(i + 1);
        }
        var read = texts.Where(t => t.Text.Lines.Count > 0).Select(t => (t.Page, t.Text.Lines)).ToArray();
        if (read.Length > 0) await document.AddReadTextAsync(read, ct, revision).ConfigureAwait(false);
        return Summarize(texts);
    }

    internal static async Task<IReadOnlyList<int>> SelectPagesAsync(PdfDocument document, IReadOnlyList<int> pages, int revision,
        Func<IReadOnlyList<int>, int, Task<bool>> confirmSkip, CancellationToken ct)
    {
        // Stay on the caller's context for the dialog. Keep the order the user chose.
        var refused = await document.FindUnsupportedReadTextPagesAsync(pages, ct);
        if (refused.Count == 0) return pages;
        var skip = refused.ToHashSet();
        var remaining = pages.Where(p => !skip.Contains(p)).ToArray();
        ct.ThrowIfCancellationRequested();
        if (!await confirmSkip(refused, remaining.Length) || remaining.Length == 0) throw new OperationCanceledException(ct);
        ct.ThrowIfCancellationRequested();
        if (await document.GetRevisionAsync(ct) != revision) throw new InvalidOperationException("處理時文件又有其他修改，請再試一次。");
        return remaining;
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
