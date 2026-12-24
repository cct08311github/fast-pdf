using System.Text;
using FastPdf.Engine.Compare;

namespace FastPdf.Engine;

public sealed partial class PdfDocument
{
    /// <summary>The words of a page in the order of the file. A damaged page counts as a page without text.</summary>
    internal Task<PageWords> ReadWordsAsync(int pageIndex, CancellationToken ct) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Search, () =>
        {
            try { return WithText(pageIndex, (page, text) => ReadWords(page, text, pageIndex)); }
            catch (InvalidOperationException) { return new PageWords([], []); }
        }, ct);

    private PageWords ReadWords(nint page, nint text, int pageIndex)
    {
        var count = CountChars(text);
        var content = FoldedText.Fold(count, i => Native.FPDFText_GetUnicode(text, i), exact: true);
        var words = new List<PageWord>();
        var lines = new List<WordLine>();
        var newLine = true;
        var checkedTo = 0;
        for (var at = 0; at < content.Text.Length;)
        {
            if (content.Text[at] == ' ')
            {
                at++;
                continue;
            }
            var length = WordLength(content.Text, at);
            var start = content.Map[at];
            for (; checkedTo < start; checkedTo++) newLine |= Native.FPDFText_GetUnicode(text, checkedTo) == '\n';
            if (newLine)
            {
                var y = Native.FPDFText_GetCharBox(text, start, out var l, out var r, out var b, out var t) != 0
                    ? ToDisplay(page, pageIndex, new FsRectF { Left = (float)l, Top = (float)t, Right = (float)r, Bottom = (float)b }) is var box ? box.Y + box.Height : 0 : 0;
                lines.Add(new WordLine(words.Count, y));
                newLine = false;
            }
            var end = content.Map[at + length - 1];
            if (Native.FPDFText_GetUnicode(text, end) is >= 0xD800 and <= 0xDBFF) end++;
            words.Add(new PageWord(content.Text.Substring(at, length), start, end));
            at += length;
        }
        return new PageWords(words, lines);
    }

    /// <summary>A number or a word in letters is one piece, and every other character is one of its own.</summary>
    private static int WordLength(string text, int at)
    {
        Rune.DecodeFromUtf16(text.AsSpan(at), out var first, out var length);
        if (!IsWordPart(first)) return length;
        var digit = Rune.IsDigit(first);
        while (at + length < text.Length)
        {
            Rune.DecodeFromUtf16(text.AsSpan(at + length), out var next, out var more);
            if (digit && next.Value is '.' or ',' && at + length + 1 < text.Length && char.IsAsciiDigit(text[at + length + 1]) && char.IsAsciiDigit(text[at + length - 1])) length++;
            else if (IsWordPart(next)) length += more;
            else break;
        }
        return length;

        static bool IsWordPart(Rune rune) => Rune.IsLetterOrDigit(rune) && !FoldedText.IsChinese((uint)rune.Value) || Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.NonSpacingMark;
    }

    /// <summary>The text of parts of a page and where they are. Each part goes from its first to its last character.</summary>
    internal Task<List<(string Text, IReadOnlyList<PageRect> Rects)>> LocateWordsAsync(int pageIndex, IReadOnlyList<(int Start, int End)> parts, int mostText, CancellationToken ct) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Search, () => WithText(pageIndex, (page, text) => parts.Select(p =>
        {
            var rects = ReadRects(text, p.Start, p.End - p.Start + 1).Select(r => ToDisplay(page, pageIndex, r)).ToArray();
            return (ReadChars(text, p.Start, Math.Min(p.End + 1, p.Start + mostText)), (IReadOnlyList<PageRect>)rects);
        }).ToList()), ct);

    /// <summary>A page as black ink on white paper.</summary>
    internal async Task<GrayPicture> PaintGrayAsync(int page, double dpi, CancellationToken ct)
    {
        var (pixels, width, height) = await PaintAsync(page, dpi, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var gray = new byte[width * height];
            for (var i = 0; i < gray.Length; i++) gray[i] = (byte)((pixels[i * 4] * 29 + pixels[i * 4 + 1] * 150 + pixels[i * 4 + 2] * 77) >> 8);
            return new GrayPicture(gray, width, height).Clean();
        }, ct).ConfigureAwait(false);
    }
}
