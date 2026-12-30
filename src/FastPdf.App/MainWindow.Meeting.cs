using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Showing a document to others.</summary>
internal sealed partial class MainWindow
{
    private bool _meeting;

    private async Task MeetAsync()
    {
        // The key can come twice before the window is there.
        if (_meeting) return;
        _meeting = true;
        try { await HoldMeetingAsync(); }
        finally { _meeting = false; }
    }

    private async Task HoldMeetingAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        if (_current is not { Document: { } document, View: { } view } tab)
        {
            Notify("請先開啟一份 PDF");
            return;
        }
        // What is drawn needs the true size of every page.
        await document.LoadPageSizesAsync();
        if (_current != tab) return;
        // The corner of a maximized window is outside of its screen, so it cannot say which screen to use.
        var meeting = new MeetingWindow(document, view.CurrentPage, view.State.Turns) { Position = Screens.ScreenFromWindow(this)?.Bounds.Position ?? Position };
        await meeting.ShowDialog(this);
        view.GoToPage(meeting.View.Page);
        view.Focus();
        if (meeting.View.Strokes is not { Count: > 0 } strokes) return;
        if (!document.CanAnnotate)
        {
            Notify("這份 PDF 不允許加註解，所以沒有留下畫的線條。");
            return;
        }
        if (!await Dialogs.ConfirmAsync(this, "要留下畫的線條嗎？", $"剛才在 {strokes.Count} 頁上畫了線條。留下之後會成為標註，可以個別刪除，按「儲存」才會寫進檔案。", "留在 PDF", "不留")) return;
        if (await KeepInkAsync(tab, strokes, offerRetry: true)) Notify("已留下畫的線條。確認後請儲存。");
    }

    public async Task<bool> KeepInkAsync(DocTab tab, IReadOnlyList<(int Page, IReadOnlyList<InkStroke> Strokes)> pages, bool offerRetry = false)
    {
        var document = tab.Document;
        var kept = 0;
        foreach (var (page, strokes) in pages)
        {
            // Each group is a single undo unit. Retrying must never duplicate a previous group.
            var next = 0;
            while (true)
            {
                try
                {
                    foreach (var group in PdfDocument.InkGroups(strokes).Skip(next))
                    {
                        var applied = false;
                        await ChangeAsync(tab, async d =>
                        {
                            if (d != document) throw new InvalidOperationException("原來的文件已經換掉。");
                            await d.AddInkAsync(page, [.. group], _state.Author);
                            next++;
                            kept++;
                            applied = true;
                            return new PageChange(page, false);
                        });
                        if (!applied) throw new InvalidOperationException("原來的文件已關閉。");
                    }
                    break;
                }
                catch (Exception e) when (offerRetry && e is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    ProblemLog.Report(ProblemStage.Tool, e);
                    if (await Dialogs.ConfirmAsync(this, $"第 {page + 1} 頁的線條沒有全部留下",
                        $"{Problems.Explain(e)}\n\n已留下 {kept} 組，仍須儲存。重試只會處理還沒留下的線條。", "放棄其餘線條", "重試"))
                    {
                        Notify(kept > 0 ? $"已留下 {kept} 組線條，請確認後儲存。" : "沒有留下線條。");
                        return false;
                    }
                }
            }
        }
        return true;
    }
}
