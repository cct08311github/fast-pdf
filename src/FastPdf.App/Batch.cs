using FastPdf.Engine;
using FastPdf.Engine.Markups;
using FastPdf.Ocr;

namespace FastPdf.App;

internal enum BatchWork { Word, Watermark, ReadScans, ReadScansToWord, Markups }

internal enum BatchState { Waiting, Working, Done, Skipped, Failed }

/// <summary>How far one file is. Output is the new file.</summary>
internal sealed record BatchStatus(BatchState State, string Text, string? Output = null);

/// <summary>Does the same work with many files. The originals stay as they are, and nothing that exists is replaced.</summary>
internal static class Batch
{
    public static string NameOf(BatchWork work) => work switch
    {
        BatchWork.Word => "轉成 Word",
        BatchWork.Watermark => "加浮水印",
        BatchWork.ReadScans => "辨識掃描文字，存成可以搜尋的 PDF",
        BatchWork.ReadScansToWord => "辨識掃描文字，再轉成 Word",
        _ => "匯出螢光筆與筆記（Excel）",
    };

    private static string EndingOf(BatchWork work) => work switch
    {
        BatchWork.Word or BatchWork.ReadScansToWord => ".docx",
        BatchWork.Watermark => "-浮水印.pdf",
        BatchWork.ReadScans => "-可搜尋.pdf",
        _ => "-筆記.xlsx",
    };

    /// <summary>Works on one file after another. A problem with one does not stop the rest.</summary>
    public static async Task RunAsync(IReadOnlyList<string> files, BatchWork work, WatermarkSettings watermark, string folder,
        Action<int, BatchStatus> tell, CancellationToken ct, Func<string[], Task> checkInputs, WatermarkImage? picture = null)
    {
        // Read once, so that a missing picture is noticed before the first file.
        var marks = work == BatchWork.Watermark ? await Task.Run(() => Watermarks.Prepare(watermark, picture), ct) : null;
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var at = i;
            void Working(string text) => tell(at, new BatchStatus(BatchState.Working, text));
            Working("開啟中…");
            string? draft = null;
            try
            {
                await checkInputs([files[i]]);
                var document = await PdfDocument.OpenAsync(files[i], prefetch: false);
                string text;
                try
                {
                    draft = Path.Combine(folder, $"FastPdf-{Guid.NewGuid():N}.tmp");
                    text = await WorkAsync(document, work, marks, watermark.Under, draft, Working, ct);
                    ct.ThrowIfCancellationRequested();
                    if (document.IsIncomplete) throw new IncompleteException(null);
                }
                // A document that was saved keeps the new file open, so it is closed before the file gets its name.
                finally { await document.CloseAsync(); }
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(draft)) tell(i, new BatchStatus(BatchState.Skipped, text));
                else tell(i, new BatchStatus(BatchState.Done, text, Keep(draft, folder, Path.GetFileNameWithoutExtension(files[i]), EndingOf(work))));
            }
            catch (OperationCanceledException)
            {
                tell(i, new BatchStatus(BatchState.Waiting, "已取消"));
                throw;
            }
            catch (Exception e)
            {
                if (!ct.IsCancellationRequested && e is not PdfOpenException { Error: OpenError.Password }) ProblemLog.Report(ProblemStage.Batch, e);
                tell(i, new BatchStatus(BatchState.Failed, Problems.Explain(e)));
            }
            finally
            {
                if (draft is not null) Remove(draft);
            }
        }
    }

    /// <summary>Writes the new file, or nothing when there is nothing to do. Returns what the user should know.</summary>
    private static async Task<string> WorkAsync(PdfDocument document, BatchWork work, Func<PageSize, IReadOnlyList<WatermarkMark>>? marks, bool under, string draft, Action<string> working, CancellationToken ct)
    {
        var signed = document.IsSigned ? "。原檔有數位簽章，新檔的簽章已經失效" : "";
        int[] all = [.. Enumerable.Range(0, document.PageCount)];
        if (work == BatchWork.Watermark)
        {
            if (!document.CanEditContent) throw new InvalidOperationException("權限設定不允許修改內容。");
            working("加浮水印…");
            await document.AddWatermarkAsync(marks!, all, under, ct);
            await document.SaveAsAsync(draft, overwrite: false);
            return $"完成{signed}";
        }
        if (!document.CanCopyText) throw new InvalidOperationException("權限設定不允許複製文字。");
        if (work == BatchWork.Markups)
        {
            working("讀取標註…");
            var list = await MarkupList.ReadAsync(document, ct: ct);
            if (list.Count == 0) return "沒有螢光筆或筆記";
            await MarkupWindow.SaveAsync(list, Path.GetFileNameWithoutExtension(document.FilePath), draft, false, ct, document);
            return $"完成，{list.Count} 筆";
        }
        var note = "";
        if (work is BatchWork.ReadScans or BatchWork.ReadScansToWord)
        {
            if (!document.CanEditContent) throw new InvalidOperationException("權限設定不允許修改內容。");
            working("找沒有文字的頁面…");
            var pages = await document.FindPagesWithoutTextAsync(null, ct);
            var result = pages.Count == 0 ? null : await DocumentReader.ReadAsync(document, pages, new Progress<int>(n => working($"辨識 {n} / {pages.Count} 頁")), ct);
            if (work == BatchWork.ReadScans)
            {
                if (result is null) return "每一頁都已經有文字";
                if (result.PagesRead == 0) return ScanNotes.Nothing(result, WordWindow.Names);
                await document.SaveAsAsync(draft, overwrite: false);
            }
            if (result is { PagesRead: > 0 }) note = $"，辨識 {result.PagesRead} 頁";
            if (result is not null) note += ScanNotes.Gaps(result, WordWindow.Names);
            if (work == BatchWork.ReadScans) return $"完成{note}{signed}";
        }
        working("轉成 Word…");
        var converted = await WordWindow.SaveAsync(document, all, draft, new Progress<int>(n => working($"轉成 Word {n} / {all.Length} 頁")), ct);
        if (converted.PicturePages.Count > 0) note += $"，{converted.PicturePages.Count} 頁只有圖片";
        if (converted.DamagedPages.Count > 0) note += $"，第 {WordWindow.Names(converted.DamagedPages)} 頁無法轉換，將留白";
        return $"完成{note}";
    }

    /// <summary>Gives the finished file its name. Files from several folders can have the same name, so a number may follow.</summary>
    private static string Keep(string draft, string folder, string name, string ending)
    {
        const int most = 1000;
        for (var number = 1; ; number++)
        {
            var path = Path.Combine(folder, number == 1 ? $"{name}{ending}" : $"{name}{Path.GetFileNameWithoutExtension(ending)} ({number}){Path.GetExtension(ending)}");
            if (File.Exists(path) && number < most) continue;
            try
            {
                File.Move(draft, path, overwrite: false);
                return path;
            }
            catch (IOException) when (File.Exists(path) && number < most) { }
        }
    }

    internal static void Remove(string draft)
    {
        try { File.Delete(draft); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
