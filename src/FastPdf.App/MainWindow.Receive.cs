using Avalonia.Controls;
using Fast.Protocol;

namespace FastPdf.App;

internal sealed partial class MainWindow
{
    /// <summary>Called once, on the UI thread. A request never replaces a dialog that still needs an answer.</summary>
    internal Task ReceiveAsync(ToolRequests requests) => Task.WhenAll(
        ReceiveShowsAsync(requests), ReceiveActionsAsync(requests));

    private async Task ReceiveShowsAsync(ToolRequests requests)
    {
        await foreach (var show in requests.ReadShowsAsync())
        {
            if (!IsVisible) return;
            await RunSafely(() => HandleRequestAsync(show));
        }
    }

    private async Task ReceiveActionsAsync(ToolRequests requests)
    {
        await foreach (var action in requests.ReadAllAsync())
        {
            if (!IsVisible) return;
            await RunSafely(async () =>
            {
                await WaitToReceiveAsync();
                if (!IsVisible) return;
                if (action is OpenAction { Files.Count: > 100 } open &&
                    !await Dialogs.ConfirmAsync(this, "開啟多份文件", $"收到 {open.Files.Count} 個檔案項目。一次開啟大量頁籤可能需要一些時間。",
                        "繼續開啟", "取消")) return;
                await HandleRequestAsync(action);
            });
        }
    }

    // Closing just one tab may wait for a save. Keep accepted requests in order until that decision is over.
    private async Task WaitToReceiveAsync()
    {
        while (IsVisible)
        {
            await WaitForDialogAsync();
            if (_closing is not { } closing) return;
            await closing.Task;
        }
    }

    private Task WaitForDialogAsync() => WaitForDialogAsync(this);

    // A modeless comparison can itself own a password dialog.
    internal static Window? PendingDialog(Window owner)
    {
        foreach (var child in owner.OwnedWindows.Reverse())
        {
            if (!child.IsVisible) continue;
            if (PendingDialog(child) is { } nested) return nested;
            if (child.IsDialog) return child;
        }
        return null;
    }

    private static async Task WaitForDialogAsync(Window owner)
    {
        while (owner.IsVisible && PendingDialog(owner) is { } dialog)
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Closed += (_, _) => closed.TrySetResult();
            await closed.Task;
        }
    }

    internal static async Task<bool> MayConnectAsync(Window owner, string[] paths, Func<bool>? stillNeeded = null,
        HashSet<string>? confirmedServers = null)
    {
        bool Needed() => owner.IsVisible && stillNeeded?.Invoke() != false;
        async Task<bool> AskAsync(string place)
        {
            await WaitForDialogAsync(owner);
            return Needed() && await Dialogs.ConfirmAsync(owner, "要連線到網路位置嗎？",
                $"無法確認目前已連線到「{SafeText.Line(place)}」。\n\n開啟這個位置時，Windows 可能會自動登入。只有信任這個位置時才繼續。",
                "允許連線", "取消") && Needed();
        }
        return Needed() && await RequestConnections.ConfirmAsync(() => Task.Run(() => RequestConnections.Check(paths)),
            AskAsync, confirmedServers) && Needed();
    }
}
