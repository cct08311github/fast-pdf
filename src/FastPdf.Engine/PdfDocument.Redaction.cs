using System.Runtime.InteropServices;

namespace FastPdf.Engine;

/// <summary>A part of a page whose contents have to go.</summary>
public sealed record RedactionArea(int Page, PageRect Bounds);

/// <summary>What <see cref="PdfDocument.SaveRedactedAsync"/> made, after it was checked.</summary>
/// <param name="Pages">Pages with areas. They are pictures now. Pages count from 0.</param>
/// <param name="OtherPictures">Pages without areas that had to become pictures too, because something in them was hidden or would have looked different.</param>
public sealed record RedactionResult(int Areas, IReadOnlyList<int> Pages, IReadOnlyList<int> OtherPictures)
{
    /// <summary>Set when the new file is in place, but the file it replaced is still there under another name.</summary>
    public string? BackupNote { get; init; }
}

/// <summary>Words that were marked in one place and also stand in others.</summary>
public sealed record RepeatedText(string Text, IReadOnlyList<SearchHit> Hits);

/// <param name="Skipped">How many marked lines were not looked for.</param>
public sealed record RepeatedTexts(IReadOnlyList<RepeatedText> Found, int Skipped)
{
    /// <summary>How many marked lines say too little to be looked for.</summary>
    public int TooShort { get; init; }

    /// <summary>Pages on which the words could not be looked for completely.</summary>
    public IReadOnlyList<SearchGap> Gaps { get; init; } = [];
}

/// <summary>What a page holds that may be personal data. Not checked means that a person has to look at the page.</summary>
public sealed record PersonalDataPage(IReadOnlyList<PersonalDataHit> Hits, bool IsChecked)
{
    public IReadOnlyList<SearchGapReason> Gaps { get; init; } = [];
}

public sealed partial class PdfDocument
{
    private const double PictureDpi = 250, CompareDpi = 100;
    private const double MaxPicturePixels = 25_000_000;
    private const byte DifferentColor = 64;
    private const int DifferentPixels = 10;

    /// <summary>Looks for text that may be personal data. It never marks or removes anything.</summary>
    public Task<PersonalDataPage> FindPersonalDataAsync(int pageIndex, CancellationToken ct = default) => PdfWorker.Shared.RunAsync(PdfPriority.Search, () =>
    {
        try
        {
            return WithText(pageIndex, (page, text) =>
            {
                var content = FoldedTextOf(pageIndex, text);
                var hits = new List<PersonalDataHit>();
                var unplaced = false;
                var matches = PersonalData.Find(content.Text, out var more);
                var unseen = Unsearched(page, content.Text.Length > 0);
                foreach (var match in matches)
                {
                    if (MakeHit(page, text, pageIndex, content, match.Start, match.Length, out var partly) is { } place) hits.Add(new PersonalDataHit(match.Kind, place, match.IsCertain));
                    unplaced |= partly;
                }
                return new PersonalDataPage(hits, content.Text.Length > 0) { Gaps = [.. GapsOf(pageIndex, content.Text, more, unplaced), .. unseen] };
            });
        }
        catch (Exception e) when (e is InvalidOperationException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return new PersonalDataPage([], false) { Gaps = [SearchGapReason.Unreadable] };
        }
    }, ct);

    /// <summary>Finds the words of the marked areas in places that are not marked. Very many or very long ones are left out and counted.</summary>
    public async Task<RepeatedTexts> FindUnmarkedAsync(IReadOnlyList<RedactionArea> areas, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        const int longest = 200, mostTexts = 300;
        var texts = new Dictionary<string, string>();
        var skipped = new HashSet<string>();
        var tooShort = new HashSet<string>();
        var gaps = new HashSet<SearchGap>();
        foreach (var group in areas.GroupBy(a => a.Page))
        {
            var (under, missed) = await PdfWorker.Shared.RunAsync(PdfPriority.Search, () => TextsUnder(group.Key, group), ct).ConfigureAwait(false);
            gaps.UnionWith(missed.Select(reason => new SearchGap(group.Key, reason)));
            foreach (var text in under)
            {
                var folded = FoldedText.FoldQuery(text);
                if (folded.Length == 0 || texts.ContainsKey(folded)) continue;
                if (!IsTelling(folded))
                {
                    tooShort.Add(folded);
                    continue;
                }
                if (folded.Length <= longest && texts.Count < mostTexts) texts.Add(folded, text.Trim());
                else skipped.Add(folded);
            }
        }
        if (texts.Count == 0) return new RepeatedTexts([], skipped.Count) { TooShort = tooShort.Count, Gaps = [.. gaps.OrderBy(g => g.Page)] };
        var found = texts.ToDictionary(t => t.Key, _ => new List<SearchHit>());
        var marked = areas.ToLookup(a => a.Page, a => a.Bounds);
        for (var page = 0; page < PageCount; page++)
        {
            gaps.UnionWith((await FindUnsearchedAsync(page, ct).ConfigureAwait(false)).Select(reason => new SearchGap(page, reason)));
            foreach (var (folded, text) in texts)
            {
                var search = await SearchPageAsync(page, text, ct).ConfigureAwait(false);
                gaps.UnionWith(search.Gaps.Select(reason => new SearchGap(page, reason)));
                foreach (var hit in search.Hits)
                    if (!hit.Rects.All(r => marked[page].Any(a => CoversMiddle(a, r)))) found[folded].Add(hit);
            }
            progress?.Report(page + 1);
        }
        return new RepeatedTexts([.. found.Where(f => f.Value.Count > 0).Select(f => new RepeatedText(texts[f.Key], f.Value))], skipped.Count) { TooShort = tooShort.Count, Gaps = [.. gaps.OrderBy(g => g.Page)] };

        // One short number or one character is in too many places to say anything.
        static bool IsTelling(string text) => text.Length >= 4 || text.Length >= 2 && text.All(c => c >= 0x2E80);
        static bool CoversMiddle(PageRect a, PageRect r) =>
            a.Y <= r.Y + r.Height / 2 && a.Y + a.Height >= r.Y + r.Height / 2 && a.X <= r.X + r.Width * 0.1 && a.X + a.Width >= r.X + r.Width * 0.9;
    }

    private (IReadOnlyList<string> Texts, IReadOnlyList<SearchGapReason> Gaps) TextsUnder(int pageIndex, IEnumerable<RedactionArea> areas)
    {
        try
        {
            return WithText(pageIndex, (page, text) =>
            {
                var under = areas.SelectMany(a => TextIn(page, text, pageIndex, a.Bounds).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
                var total = Native.FPDFText_CountChars(text);
                var gaps = new List<SearchGapReason>(Unsearched(page, total > 0));
                if (total <= 0) gaps.Add(SearchGapReason.NoText);
                if (total > MaxCharsPerPage) gaps.Add(SearchGapReason.TooLong);
                return ((IReadOnlyList<string>)under, (IReadOnlyList<SearchGapReason>)gaps);
            });
        }
        catch (InvalidOperationException) { return ([], [SearchGapReason.Unreadable]); }
    }

    private unsafe string TextIn(nint page, nint text, int pageIndex, PageRect area)
    {
        var (x1, y1) = ToPage(page, pageIndex, (area.X, area.Y));
        var (x2, y2) = ToPage(page, pageIndex, (area.X + area.Width, area.Y + area.Height));
        var (left, right, bottom, top) = (Math.Min(x1, x2), Math.Max(x1, x2), Math.Min(y1, y2), Math.Max(y1, y2));
        var count = Native.FPDFText_GetBoundedText(text, left, top, right, bottom, null, 0);
        if (count <= 0) return "";
        var buffer = new char[count + 1];
        fixed (char* p = buffer) count = Native.FPDFText_GetBoundedText(text, left, top, right, bottom, p, buffer.Length);
        return new string(buffer, 0, Math.Clamp(count, 0, buffer.Length)).TrimEnd('\0').Replace('\r', '\n');
    }

    /// <summary>
    /// Writes a new file without what is in the areas. Every page with an area becomes a picture, with the area painted
    /// black before the picture is made, so nothing can be under it. The other pages are copied into an empty file:
    /// what is not on a page, such as attachments, bookmarks, properties, notes and scripts, stays behind.
    /// The new file is opened again and checked before it gets its name.
    /// </summary>
    /// <param name="allPictures">Makes pictures of all pages, so that hidden text on any page is gone too.</param>
    /// <param name="jpeg">Makes a JPEG of 32-bit pixels, for pages with photos.</param>
    public async Task<RedactionResult> SaveRedactedAsync(string path, IReadOnlyList<RedactionArea> areas, bool allPictures,
        Func<byte[], int, int, byte[]?>? jpeg = null, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (areas.Count == 0 && !allPictures) throw new ArgumentException("No areas.", nameof(areas));
        if (areas.Any(a => a.Page < 0 || a.Page >= PageCount || !(a.Bounds is { Width: > 0, Height: > 0 }) ||
                !double.IsFinite(a.Bounds.X + a.Bounds.Width) || !double.IsFinite(a.Bounds.Y + a.Bounds.Height))) throw new ArgumentOutOfRangeException(nameof(areas));
        if (!CanEditContent) throw new InvalidOperationException("這份 PDF 的權限設定不允許修改內容。");
        path = Path.GetFullPath(path);
        if (FilePath.Length > 0 && PageTools.SamePath(path, FilePath)) throw new PageToolException(PageToolError.ReplacesSource, "The new file cannot replace its source.");
        var qpdf = Qpdf.Shared ?? throw new InvalidOperationException(NoTool);
        await LoadPageSizesAsync(ct).ConfigureAwait(false);

        var marked = areas.ToLookup(a => a.Page, a => a.Bounds);
        var pictures = Enumerable.Range(0, PageCount).Where(p => allPictures || marked.Contains(p)).ToHashSet();
        var others = new SortedSet<int>();
        var original = TemporaryPath();
        // Others may read the folder of the new file, so nothing goes there before it is checked.
        var draft = TemporaryPath();
        var ready = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        PdfDocument? source = null;
        try
        {
            // What is on the screen now, also when it is not saved yet.
            await WriteCheckedAsync(original, _ => { }).ConfigureAwait(false);
            source = await OpenAsync(original, _password, prefetch: false).ConfigureAwait(false);
            await source.LoadPageSizesAsync(ct).ConfigureAwait(false);
            await PdfWorker.Shared.RunAsync(PdfPriority.Print, source.RemoveNotes, ct).ConfigureAwait(false);
            while (true)
            {
                var different = await BuildAsync(qpdf, source, original, draft, pictures, marked, jpeg, progress, ct).ConfigureAwait(false);
                if (different.Count == 0) different = await CheckRedactedAsync(qpdf, source, draft, pictures, marked, ct).ConfigureAwait(false);
                if (different.Count == 0) break;
                // A second round can only add pages, so this ends.
                foreach (var page in different)
                {
                    pictures.Add(page);
                    others.Add(page);
                }
                File.Delete(draft);
            }
            source.ThrowIfIncomplete();
            ct.ThrowIfCancellationRequested();
            await Task.Run(() => File.Copy(draft, ready), ct).ConfigureAwait(false);
            var note = await KeptNoteAsync(PutInPlaceAsync(ready, path, overwrite: true)).ConfigureAwait(false);
            return new RedactionResult(areas.Count, [.. marked.Select(g => g.Key).Order()], [.. others]) { BackupNote = note };
        }
        finally
        {
            try { if (source is not null) await source.CloseAsync().ConfigureAwait(false); }
            finally
            {
                TryDelete(original);
                TryDelete(draft);
                TryDelete(ready);
            }
        }
    }

    /// <summary>Returns the pages for which nobody can tell what they hide. There is no new file then.</summary>
    private async Task<IReadOnlyList<int>> BuildAsync(Qpdf qpdf, PdfDocument source, string original, string output, HashSet<int> pictures,
        ILookup<int, PageRect> marked, Func<byte[], int, int, byte[]?>? jpeg, IProgress<int>? progress, CancellationToken ct)
    {
        var name = TemporaryPath();
        var (kept, cleaned, painted) = ($"{name}.kept", $"{name}.cleaned", $"{name}.painted");
        try
        {
            using (var file = new PictureFile(painted))
            {
                foreach (var page in pictures.Order())
                {
                    var (pixels, width, height) = await source.PaintAsync(page, PictureDpi, ct).ConfigureAwait(false);
                    foreach (var area in marked[page]) Blacken(pixels, width, height, source.PageSizes[page], area);
                    await Task.Run(() => file.Add(source.PageSizes[page], pixels, width, height, jpeg), ct).ConfigureAwait(false);
                    progress?.Report(file.Count);
                }
                file.Finish();
            }
            var rest = Enumerable.Range(0, PageCount).Where(p => !pictures.Contains(p)).ToArray();
            if (rest.Length > 0)
            {
                // Its own copy, because the notes and fields of these pages become part of the page.
                var work = await OpenAsync(original, _password, prefetch: false).ConfigureAwait(false);
                IReadOnlyList<int> layered;
                try { layered = await PdfWorker.Shared.RunAsync(PdfPriority.Print, () => work.WritePlain(rest, kept), ct).ConfigureAwait(false); }
                finally { await work.CloseAsync().ConfigureAwait(false); }
                if (layered.Count > 0) return layered;
                var found = await HiddenData.RemoveAsync(qpdf, kept, cleaned, ct).ConfigureAwait(false);
                if (found.UnclearPages.Count > 0) return [.. found.UnclearPages.Select(p => rest[p])];
                if (!found.Changed) File.Move(kept, cleaned);
            }
            // The pages in their old order, in a file that starts empty.
            var lines = new List<string> { "--empty", "--object-streams=generate", "--pages" };
            var (nextPicture, nextKept) = (1, 1);
            for (var page = 0; page < PageCount;)
            {
                var picture = pictures.Contains(page);
                var count = 1;
                while (page + count < PageCount && pictures.Contains(page + count) == picture) count++;
                ref var first = ref picture ? ref nextPicture : ref nextKept;
                lines.Add(picture ? painted : cleaned);
                lines.Add($"{first}-{first + count - 1}");
                first += count;
                page += count;
            }
            lines.Add("--");
            lines.Add(output);
            await qpdf.RunAsync(lines, null, ct).ConfigureAwait(false);
            return [];
        }
        finally
        {
            foreach (var file in new[] { kept, cleaned, painted }) TryDelete(file);
        }
    }

    /// <summary>The words of a note do not come along, so its little picture would only raise questions.</summary>
    private void RemoveNotes()
    {
        for (var index = 0; index < PageCount; index++)
            WithPage(index, page =>
            {
                for (var i = Native.FPDFPage_GetAnnotCount(page) - 1; i >= 0; i--)
                {
                    var kind = 0;
                    WithAnnot(page, i, annot => kind = Native.FPDFAnnot_GetSubtype(annot));
                    if (kind is Native.AnnotText or Native.AnnotPopup or Native.AnnotLink) Native.FPDFPage_RemoveAnnot(page, i);
                }
                return true;
            });
    }

    /// <summary>
    /// Draws highlights, and lines that have no picture of their own, the way PDFium shows them. Only what has a picture
    /// becomes part of the page, and a highlight would then cover the text.
    /// </summary>
    private unsafe void DrawMarks(nint page)
    {
        const float line = 1;
        var drawn = false;
        for (var i = Native.FPDFPage_GetAnnotCount(page) - 1; i >= 0; i--)
        {
            var done = false;
            WithAnnot(page, i, annot =>
            {
                var kind = Native.FPDFAnnot_GetSubtype(annot);
                if (kind is not (Native.AnnotHighlight or Native.AnnotUnderline or Native.AnnotStrikeOut) ||
                    kind != Native.AnnotHighlight && Native.FPDFAnnot_GetAP(annot, 0, null, new CULong(0)).Value > 2) return;
                if ((Native.FPDFAnnot_GetFlags(annot) & (Native.AnnotFlagHidden | Native.AnnotFlagNoView)) != 0 || Native.FPDFAnnot_GetColor(annot, 0, out var r, out var g, out var b, out var a) == 0) return;
                var count = Math.Min((long)Native.FPDFAnnot_CountAttachmentPoints(annot), 2000);
                // All parts of a highlight are one shape. Where they overlap, the color must not become darker.
                nint shape = 0;
                for (var k = 0; k < count; k++)
                {
                    if (Native.FPDFAnnot_GetAttachmentPoints(annot, (nuint)k, out var q) == 0) continue;
                    var (left, right) = (Math.Min(Math.Min(q.X1, q.X2), Math.Min(q.X3, q.X4)), Math.Max(Math.Max(q.X1, q.X2), Math.Max(q.X3, q.X4)));
                    var (bottom, top) = (Math.Min(Math.Min(q.Y1, q.Y2), Math.Min(q.Y3, q.Y4)), Math.Max(Math.Max(q.Y1, q.Y2), Math.Max(q.Y3, q.Y4)));
                    var y = kind switch { Native.AnnotHighlight => top, Native.AnnotUnderline => bottom + line, _ => (top + bottom) / 2 };
                    if (shape == 0) shape = Native.FPDFPageObj_CreateNewPath(left, y);
                    else Native.FPDFPath_MoveTo(shape, left, y);
                    Native.FPDFPath_LineTo(shape, right, y);
                    if (kind != Native.AnnotHighlight) continue;
                    Native.FPDFPath_LineTo(shape, right, bottom);
                    Native.FPDFPath_LineTo(shape, left, bottom);
                    Native.FPDFPath_Close(shape);
                }
                if (shape == 0) return;
                if (kind == Native.AnnotHighlight)
                {
                    const int winding = 2;
                    Native.FPDFPageObj_SetFillColor(shape, r, g, b, a);
                    Native.FPDFPath_SetDrawMode(shape, winding, 0);
                    Native.FPDFPageObj_SetBlendMode(shape, "Multiply");
                }
                else
                {
                    Native.FPDFPageObj_SetStrokeColor(shape, r, g, b, a);
                    Native.FPDFPageObj_SetStrokeWidth(shape, line);
                    Native.FPDFPath_SetDrawMode(shape, 0, 1);
                }
                Native.FPDFPage_InsertObject(page, shape);
                done = true;
            });
            if (done) Native.FPDFPage_RemoveAnnot(page, i);
            drawn |= done;
        }
        if (drawn) Generate(_version, page);
    }

    /// <summary>
    /// Writes the pages into an empty document. Notes, fields and links stop being objects of their own. Returns the pages
    /// with marks on layers, or whose notes and fields cannot become part of the page, and writes nothing then: a mark on a
    /// hidden layer would show in the new file, and what is left over must not come along.
    /// </summary>
    private unsafe IReadOnlyList<int> WritePlain(int[] pages, string path)
    {
        const int asShown = 0;
        RemoveNotes();
        var layered = pages.Where(index => WithPage(index, page =>
        {
            var found = false;
            for (var i = Native.FPDFPage_GetAnnotCount(page) - 1; i >= 0 && !found; i--) WithAnnot(page, i, annot => found = Native.FPDFAnnot_HasKey(annot, "OC") != 0);
            return found;
        })).ToArray();
        if (layered.Length > 0) return layered;
        var stubborn = pages.Where(index => !WithPage(index, page =>
        {
            DrawMarks(page);
            return TryFlatten(() => Native.FPDFPage_Flatten(page, asShown), () => Native.FPDFPage_GetAnnotCount(page), i => Native.FPDFPage_RemoveAnnot(page, i) != 0);
        })).ToArray();
        if (stubborn.Length > 0) return stubborn;
        var target = new FileVersion(new MemorySource());
        target.Create();
        try
        {
            fixed (int* list = pages)
                if (Native.FPDF_ImportPagesByIndex(target.Doc, _doc, list, new CULong((nuint)pages.Length), 0) == 0 || Native.FPDF_GetPageCount(target.Doc) != pages.Length)
                    throw new InvalidOperationException("有些頁面已經損壞，無法複製到新檔。");
            ThrowIfIncomplete();
            WriteTo(target.Doc, path, smallerFonts: false);
            return [];
        }
        finally
        {
            target.Free();
        }
    }

    /// <summary>The page as it shows on the screen, with notes and filled fields.</summary>
    private async Task<(byte[] Pixels, int Width, int Height)> PaintAsync(int page, double dpi, CancellationToken ct)
    {
        var size = PageSizes[page];
        var scale = Math.Min(dpi / 72, Math.Sqrt(MaxPicturePixels / ((double)size.Width * size.Height)));
        var (width, height) = (Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
        var pixels = GC.AllocateUninitializedArray<byte>(width * height * 4, pinned: true);
        await RenderAsync(page, new RenderArea(width, height, 0, 0, width, height), Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), width * 4, PdfPriority.Print, ct: ct).ConfigureAwait(false);
        GC.KeepAlive(pixels);
        return (pixels, width, height);
    }

    /// <summary>The pixels of an area. Outwards to whole pixels, or inwards to those that lie completely in it.</summary>
    private static (int Left, int Top, int Right, int Bottom) PixelsOf(PageRect area, PageSize page, int width, int height, bool outwards)
    {
        var (x, y, inside) = (width / (double)page.Width, height / (double)page.Height, outwards ? 0 : 1);
        double left = area.X * x, top = area.Y * y, right = (area.X + area.Width) * x, bottom = (area.Y + area.Height) * y;
        return ((int)Math.Clamp(outwards ? Math.Floor(left) : Math.Ceiling(left) + inside, 0, width), (int)Math.Clamp(outwards ? Math.Floor(top) : Math.Ceiling(top) + inside, 0, height),
            (int)Math.Clamp(outwards ? Math.Ceiling(right) : Math.Floor(right) - inside, 0, width), (int)Math.Clamp(outwards ? Math.Ceiling(bottom) : Math.Floor(bottom) - inside, 0, height));
    }

    private static void Blacken(byte[] pixels, int width, int height, PageSize page, PageRect area)
    {
        var (left, top, right, bottom) = PixelsOf(area, page, width, height, true);
        for (var y = top; y < bottom && right > left; y++) pixels.AsSpan((y * width + left) * 4, (right - left) * 4).Clear();
    }

    /// <summary>
    /// Opens the new file and looks at every page. Returns the copied pages that look different, for example because a
    /// hidden layer became visible. Anything else that is wrong ends the work.
    /// </summary>
    private async Task<List<int>> CheckRedactedAsync(Qpdf qpdf, PdfDocument source, string path, HashSet<int> pictures, ILookup<int, PageRect> marked, CancellationToken ct)
    {
        if (!await HiddenData.IsCleanAsync(qpdf, path, $"{TemporaryPath()}.check", ct).ConfigureAwait(false)) throw new IOException("檢查時發現新檔裡還有不該留下的資料，已放棄。");
        PdfDocument check;
        try { check = await OpenAsync(path, null, prefetch: false).ConfigureAwait(false); }
        catch (PdfOpenException e) { throw new IOException("檢查時發現新檔打不開，已放棄。", e); }
        try
        {
            await check.LoadPageSizesAsync(ct).ConfigureAwait(false);
            var clean = await PdfWorker.Shared.RunAsync(PdfPriority.Print, () =>
                Native.FPDFDoc_GetAttachmentCount(check._doc) == 0 && Native.FPDFBookmark_GetFirstChild(check._doc, 0) == 0 && !check.HasForm, ct).ConfigureAwait(false);
            if (!clean || check.PageCount != PageCount || check.IsEncrypted) throw new IOException("檢查時發現新檔裡還有不該留下的資料，已放棄。");
            var different = new List<int>();
            for (var page = 0; page < PageCount; page++)
            {
                await PdfWorker.Shared.RunAsync(PdfPriority.Print, () => check.CheckPlain(page, pictures.Contains(page)), ct).ConfigureAwait(false);
                var (now, width, height) = await check.PaintAsync(page, CompareDpi, ct).ConfigureAwait(false);
                var narrow = new List<PageRect>();
                foreach (var area in marked[page])
                    if (IsBlack(now, width, height, check.PageSizes[page], area) is not { } black) narrow.Add(area);
                    else if (!black) throw NotBlack(page);
                if (narrow.Count > 0)
                {
                    // No whole pixel lies in these, so look at the picture in its own size.
                    var (large, largeWidth, largeHeight) = await check.PaintAsync(page, PictureDpi, ct).ConfigureAwait(false);
                    if (!narrow.All(a => IsDarkInTheMiddle(large, largeWidth, largeHeight, check.PageSizes[page], a))) throw NotBlack(page);
                }
                if (pictures.Contains(page)) continue;
                var (before, oldWidth, oldHeight) = await source.PaintAsync(page, CompareDpi, ct).ConfigureAwait(false);
                if ((width, height) != (oldWidth, oldHeight) || LooksDifferent(before, now, width, height)) different.Add(page);
            }
            return different;
        }
        finally
        {
            await check.CloseAsync().ConfigureAwait(false);
        }

        static IOException NotBlack(int page) => new($"檢查時發現第 {page + 1} 頁的標示範圍沒有完全塗黑，已放棄。");
    }

    /// <summary>Makes notes and fields part of a page. False when something is left, so the page has to be a picture.</summary>
    internal static bool TryFlatten(Func<int> flatten, Func<int> count, Func<int, bool> remove)
    {
        const int failed = 0;
        if (flatten() == failed) return false;
        for (var i = count() - 1; i >= 0; i--)
            if (!remove(i)) return false;
        return true;
    }

    private void CheckPlain(int pageIndex, bool picture) => WithPage(pageIndex, page =>
    {
        var ok = Native.FPDFPage_GetAnnotCount(page) == 0;
        if (picture)
        {
            ok &= Native.FPDFPage_CountObjects(page) == 1 && Native.FPDFPageObj_GetType(Native.FPDFPage_GetObject(page, 0)) == Native.ObjectImage;
            var text = Native.FPDFText_LoadPage(page);
            if (text != 0)
            {
                ok &= CountChars(text) == 0;
                Native.FPDFText_ClosePage(text);
            }
        }
        return ok ? true : throw new IOException($"檢查時發現第 {pageIndex + 1} 頁還有不該留下的資料，已放棄。");
    });

    /// <summary>Null when the area is so narrow that no whole pixel lies in it.</summary>
    private static bool? IsBlack(byte[] pixels, int width, int height, PageSize page, PageRect area)
    {
        const byte nearlyBlack = 48;
        var (left, top, right, bottom) = PixelsOf(area, page, width, height, false);
        if (right <= left || bottom <= top) return null;
        for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
                for (var c = 0; c < 3; c++)
                    if (pixels[(y * width + x) * 4 + c] > nearlyBlack) return false;
        return true;
    }

    private static bool IsDarkInTheMiddle(byte[] pixels, int width, int height, PageSize page, PageRect area)
    {
        const byte dark = 128;
        var (left, right, top, bottom) = (Math.Max(0, area.X), Math.Min(page.Width, area.X + area.Width), Math.Max(0, area.Y), Math.Min(page.Height, area.Y + area.Height));
        // Nothing of an area beside the page can be in the file.
        if (right <= left || bottom <= top) return true;
        var (x, y) = (Math.Clamp((int)((left + right) / 2 * width / page.Width), 0, width - 1), Math.Clamp((int)((top + bottom) / 2 * height / page.Height), 0, height - 1));
        var at = (y * width + x) * 4;
        return pixels[at] < dark && pixels[at + 1] < dark && pixels[at + 2] < dark;
    }

    /// <summary>
    /// Whether something is only in one of the pictures. A letter that moved by part of a pixel, because a number in the
    /// file was rounded, is not a difference: its colors are still between those of the pixels around it.
    /// </summary>
    private static bool LooksDifferent(byte[] a, byte[] b, int width, int height)
    {
        var count = 0;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var at = (y * width + x) * 4;
                for (var c = at; c < at + 3; c++)
                {
                    if (Math.Abs(a[c] - b[c]) <= DifferentColor || Fits(a[c], b, x, y, c - at) && Fits(b[c], a, x, y, c - at)) continue;
                    if (++count > DifferentPixels) return true;
                    break;
                }
            }
        return false;

        bool Fits(byte value, byte[] other, int x, int y, int color)
        {
            var (low, high) = (255, 0);
            for (var v = Math.Max(0, y - 1); v <= Math.Min(height - 1, y + 1); v++)
                for (var u = Math.Max(0, x - 1); u <= Math.Min(width - 1, x + 1); u++)
                {
                    var near = other[(v * width + u) * 4 + color];
                    (low, high) = (Math.Min(low, near), Math.Max(high, near));
                }
            return value >= low - DifferentColor && value <= high + DifferentColor;
        }
    }
}
