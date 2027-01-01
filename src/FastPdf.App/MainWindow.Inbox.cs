using Avalonia.Controls;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>The folder where new documents arrive.</summary>
internal sealed partial class MainWindow
{
    private readonly TextBlock _inboxCount = Look.Label();
    private Button _inboxButton = null!;
    private InboxWindow? _inboxWindow;

    public InboxWatcher? Inbox { get; private set; }

    // The user can choose the inbox from the menu while the first page is still loading.
    private void EnsureInbox()
    {
        if (Inbox is null && _options.SelfTestFolder is null && _state.CanSave) StartInbox(Path.Combine(AppState.Folder, "inbox.txt"));
    }

    private Button InboxButton()
    {
        _inboxButton = new Button { Classes = { "bar" }, Content = Look.Face(Look.InboxIcon, _inboxCount), IsVisible = false };
        _inboxButton.Click += (_, _) => _ = RunSafely(ShowInboxAsync);
        return _inboxButton;
    }

    /// <summary>Starts to watch. The list of the user is somewhere else than the one of a test.</summary>
    public void StartInbox(string store)
    {
        Inbox = new InboxWatcher(new Inbox(store));
        Inbox.Changed += SyncInbox;
        Inbox.Arrived += names => Notify(names.Count == 1 ? $"收件匣有新文件：{SafeText.FileName(names[0])}" : $"收件匣有 {names.Count} 份新文件");
        SyncInbox();
        foreach (var tab in _tabs) if (tab.Document is not null && !tab.Temporary) _ = Inbox.SeenAsync(tab.Path);
        _ = Inbox.LookAsync();
    }

    private void SyncInbox()
    {
        if (Inbox is not { Inbox: var inbox }) return;
        _inboxButton.IsVisible = inbox.Folder is not null;
        _inboxCount.Text = inbox.Unread > 0 ? $"{inbox.Unread}" : "";
        _inboxCount.IsVisible = inbox.Unread > 0;
        Describe(_inboxButton, "文件收件匣", inbox.Unread > 0 ? $"文件收件匣，{inbox.Unread} 份未讀" : "文件收件匣");
    }

    private Task ShowInboxAsync()
    {
        if (_inboxWindow is { } open)
        {
            open.Activate();
            return Task.CompletedTask;
        }
        EnsureInbox();
        if (Inbox is null) return Dialogs.ShowAsync(this, "無法開啟收件匣", _state.LoadWarning ?? "這個視窗無法儲存共用設定，請在原來的視窗開啟收件匣。");
        var window = _inboxWindow = new InboxWindow(Inbox);
        window.Chosen += path => _ = RunSafely(() => OpenNewestAsync(path));
        window.Closed += (_, _) => _inboxWindow = null;
        window.Show(this);
        _ = Inbox.LookAsync();
        return Task.CompletedTask;
    }
}
