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
        await KeepInkAsync(tab, strokes);
        Notify("已留下畫的線條。確認後請儲存。");
    }

    public async Task KeepInkAsync(DocTab tab, IReadOnlyList<(int Page, IReadOnlyList<InkStroke> Strokes)> pages)
    {
        foreach (var (page, strokes) in pages) await ChangeAsync(tab, page, d => d.AddInkAsync(page, strokes, _state.Author));
    }
}
