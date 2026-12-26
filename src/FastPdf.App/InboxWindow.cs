using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Lists the PDFs of one folder, with what is new and what is still to do.</summary>
internal sealed class InboxWindow : Window
{
    private readonly InboxWatcher _watcher;
    private (Type? Kind, int Code) _lastProblem;
    private readonly TextBlock _folder = new() { TextTrimming = TextTrimming.PrefixCharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _status = new() { Foreground = Look.QuietInk, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _filter = new() { ItemsSource = new[] { "全部", "未讀", "待辦" }, SelectedIndex = 0, MinWidth = 90 };
    private readonly Button _all = new() { Classes = { "quiet" }, Content = "全部標為已讀" }, _again = new() { Classes = { "quiet" }, Content = "重新整理" };
    private readonly ListBox _list;

    /// <summary>The user wants to read this file.</summary>
    public event Action<string>? Chosen;

    public string Status => _status.Text ?? "";
    public int Shown => _list.ItemCount;

    public InboxWindow(InboxWatcher watcher)
    {
        _watcher = watcher;
        Title = "文件收件匣";
        Width = 620;
        Height = 600;
        MinWidth = 440;
        MinHeight = 320;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(_filter, "顯示哪些檔案");

        _list = SidePanel.Rows<InboxFile>(Array.Empty<InboxFile>(), RowOf);
        _list.DoubleTapped += (_, e) => { if (e.Source is Visual { DataContext: InboxFile file } at && at.FindAncestorOfType<Button>(includeSelf: true) is null) Read(file); };
        _list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || _list.SelectedItem is not InboxFile file) return;
            Read(file);
            e.Handled = true;
        };
        var pick = new Button { Classes = { "quiet" }, Content = "選擇資料夾…" };
        pick.Click += async (_, _) =>
        {
            var chosen = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "新文件會放進哪個資料夾" });
            if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } path) _watcher.Watch(path);
        };
        _filter.SelectionChanged += (_, _) => Sync();
        _all.Click += (_, _) => _watcher.Change(i => { i.ReadAll(); return true; });
        _again.Click += (_, _) => _ = _watcher.LookAsync();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        _watcher.Changed += Sync;
        Closed += (_, _) => _watcher.Changed -= Sync;

        var top = new DockPanel();
        DockPanel.SetDock(pick, Dock.Right);
        top.Children.AddRange([pick, _folder]);
        var tools = new DockPanel { Margin = new Thickness(0, 8, 0, 10) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _filter, _all, _again } };
        DockPanel.SetDock(buttons, Dock.Right);
        _status.Margin = new Thickness(0, 0, 10, 0);
        tools.Children.AddRange([buttons, _status]);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(tools, Dock.Top);
        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.AddRange([top, tools, new Border
        {
            BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Background = Brushes.White, Child = _list,
        }]);
        Content = root;
        Sync();
    }

    private void Read(InboxFile file) => Chosen?.Invoke(Path.Combine(_watcher.Inbox.Folder!, file.Name));

    private void Sync()
    {
        // Filtering the list and retrying a disconnected folder can show the same error many times.
        var state = (_watcher.Problem?.GetType(), _watcher.Problem?.HResult ?? 0);
        if (state != _lastProblem && _watcher.Problem is { } error) ProblemLog.Report(ProblemStage.Inbox, error);
        _lastProblem = state;
        var inbox = _watcher.Inbox;
        var files = inbox.Files;
        var todo = files.Count(f => f.IsToDo);
        _folder.Text = inbox.Folder is null ? "還沒有選擇資料夾" : SafeText.Clean(inbox.Folder);
        ToolTip.SetTip(_folder, inbox.Folder);
        _all.IsEnabled = inbox.Unread > 0;
        _again.IsEnabled = _filter.IsEnabled = inbox.Folder is not null;
        _status.Text = inbox.Folder is null ? "選擇資料夾後，新的 PDF 放進去就會列在這裡。"
            : _watcher.Problem is { } problem ? $"目前讀不到這個資料夾，會自動再試。{Problems.Explain(problem)}"
            : !_watcher.HasLooked ? "讀取中…" : files.Count == 0 ? "資料夾裡沒有 PDF。" : $"{files.Count} 份，未讀 {inbox.Unread}，待辦 {todo}{(files.Count >= Inbox.MaxFiles ? "。檔案太多，只列出最近修改的" : "")}";
        var chosen = (_list.SelectedItem as InboxFile)?.Name;
        InboxFile[] shown = [.. files.Where(f => _filter.SelectedIndex switch { 1 => !f.IsRead, 2 => f.IsToDo, _ => true })];
        if (_list.ItemsSource is InboxFile[] now && now.AsSpan().SequenceEqual(shown)) return;
        var place = (_list.Scroll as ScrollViewer)?.Offset;
        _list.ItemsSource = shown;
        _list.SelectedItem = Array.Find(shown, f => f.Name == chosen);
        if (place is { } offset && _list.Scroll is ScrollViewer scroll) scroll.Offset = offset;
    }

    private Control RowOf(InboxFile file)
    {
        var dot = new Border
        {
            Width = 9, Height = 9, CornerRadius = new CornerRadius(5), Margin = new Thickness(2, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = file.IsRead ? Brushes.Transparent : Look.Unread,
        };
        var todo = new CheckBox { Content = "待辦", IsChecked = file.IsToDo, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
        AutomationProperties.SetName(todo, $"待辦：{SafeText.FileName(file.Name)}");
        todo.IsCheckedChanged += (_, _) => _watcher.Change(i => i.SetToDo(file.Name, todo.IsChecked == true));
        var read = new Button { Classes = { "bar" }, Content = file.IsRead ? "標為未讀" : "標為已讀", FontSize = 12, Padding = new Thickness(6, 0) };
        read.Click += (_, _) => _watcher.Change(i => i.SetRead(file.Name, !file.IsRead));
        var open = new Button { Classes = { "bar" }, Content = "開啟", FontSize = 12, Padding = new Thickness(6, 0) };
        open.Click += (_, _) => Read(file);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { open, read, todo } };
        var when = file.Arrived.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = SafeText.FileName(file.Name), FontWeight = file.IsRead ? FontWeight.Normal : FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis, [ToolTip.TipProperty] = SafeText.FileName(file.Name),
                },
                new TextBlock { Text = $"{(file.IsRead ? "已讀" : "未讀")}　{when}　{SizeOf(file.Size)}", Foreground = Look.QuietInk, FontSize = 12 },
            },
        };
        var row = new DockPanel { Margin = new Thickness(-6, -4), Background = Brushes.Transparent };
        DockPanel.SetDock(dot, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        row.Children.AddRange([dot, right, text]);
        return row;
    }

    private static string SizeOf(long bytes) => bytes < 1 << 20 ? $"{Math.Max(1, bytes >> 10)} KB" : $"{bytes / 1048576.0:0.0} MB";
}
