using Avalonia.Controls;
using Fast.Protocol;
using FastPdf.Engine;

namespace FastPdf.App;

internal sealed partial class MainWindow
{
    /// <summary>Runs on the UI thread after the answer. Each tool checks connections before reading.</summary>
    internal async Task HandleRequestAsync(RequestAction action)
    {
        if (!IsVisible) return;
        BringForward(this);
        if (action is FilesAction or OpenAction)
        {
            await WaitForInputsAsync();
            if (!IsVisible) return;
        }
        switch (action)
        {
            case ShowAction:
                return;
            case OpenAction open:
                if (await ReadyToSwitchAsync()) OpenRequested(open);
                return;
            case WordAction { Files.Count: 1 } word:
                if (await ReadyToSwitchAsync()) await WordRequestedAsync(word.Files[0]);
                return;
            case FilesAction files when files is BatchAction or WordAction:
                var batch = new BatchWindow([.. files.Files.Select(f => f.Path)], _state.Watermark,
                    requested: true, work: files is WordAction ? BatchWork.Word : null);
                await ShowBatchAsync(batch);
                return;
            case MergeAction merge:
                await ShowMergeAsync(new MergeWindow(Tools, [.. merge.Files.Select(f => f.Path)], pathsOnly: true));
                return;
            // A different request must leave the user's inputs, results and running work alone.
            case CompareAction compare:
                var pair = (Old: compare.Files[0].Path, New: compare.Files[1].Path);
                if (OwnedWindows.OfType<CompareWindow>().LastOrDefault(w => w.Files == pair) is { } existing)
                    BringForward(existing);
                else
                {
                    var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var local = await Task.Run(() => RequestConnections.IsLocalFile(pair.Old) && RequestConnections.IsLocalFile(pair.New));
                    if (!IsVisible) return;
                    if (local || await MayConnectAsync(this, [pair.Old, pair.New], confirmedServers: confirmed))
                        await ShowComparison(null).LoadAsync(pair.Old, pair.New, confirmed);
                }
                return;
            case FindAction find:
                var input = (find.Folder ?? "", find.Text ?? "");
                if (OwnedWindows.OfType<FolderSearchWindow>().LastOrDefault(w => w.Input == input) is { } search)
                    BringForward(search);
                else ShowFolderSearch(find.Folder, find.Text ?? "");
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    // An edit may still be running after its card has closed. Save As only changes the tab's
    // path when it finishes, so a request for the new name must also wait. Recheck after each wait.
    private async Task WaitForInputsAsync()
    {
        while (IsVisible)
        {
            await WaitToReceiveAsync();
            if (!IsVisible) return;
            if (_changing.CurrentCount == 0)
            {
                await IdleAsync();
                continue;
            }
            var saving = _tabs.Find(t => t.IsSaving);
            if (saving is null) return;
            await SavedAsync(saving);
        }
    }

    private static void BringForward(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (PendingDialog(window) is { } dialog) window = dialog;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private async Task<bool> ReadyToSwitchAsync()
    {
        // Switching tabs normally applies the open editor. Do not do that on another program's say-so.
        if (_editing is { } editor)
        {
            if (!await Dialogs.ConfirmAsync(this, "正在編輯", "另一個程式要求開啟 PDF。要先套用正在編輯的內容，再繼續嗎？", "套用並繼續", "取消")) return false;
            if (_editing != editor) return false;
            await FinishEditorAsync();
            await WaitForInputsAsync();
        }
        return IsVisible && _editing is null;
    }

    private async Task WordRequestedAsync(FileRef file)
    {
        var tab = OpenRequested(new OpenAction([new Place(file.Path, file.Volume, file.FileId)]));
        if (tab.Loading is { } loading) await loading;
        await WaitForInputsAsync();
        // Loading may have needed a password. Never convert a tab selected or renamed in the meantime.
        if (!IsVisible || tab is not { Document: { } document, View: { } view }) return;
        if (_current != tab || _editing is not null || !PageTools.SamePath(tab.Path, file.Path) || !PageTools.SamePath(document.FilePath, file.Path))
        {
            Notify("頁籤或編輯狀態已變更，未開啟轉成 Word 視窗。");
            return;
        }
        await ShowWordAsync(document, view.CurrentPage);
    }
}
