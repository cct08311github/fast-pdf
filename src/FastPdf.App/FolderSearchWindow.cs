using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Searches all PDFs of a folder. It stays open, so that the user can go from one result to the next.</summary>
internal sealed class FolderSearchWindow : Window
{
    private const int MostRows = 20_000;

    /// <summary>A file, a place in it, or a heading.</summary>
    public sealed record Row(FileSearch? File, SearchHit? Hit, string? Heading = null);

    private readonly FolderSearch _search = new();
    private readonly TextBox _folder = new() { PlaceholderText = "資料夾，例如 \\\\伺服器\\共用\\合約", MinHeight = 32 };
    private readonly TextBox _text = new() { PlaceholderText = "要找的文字", MinHeight = 32 };
    private readonly CheckBox _deep = new() { Content = "包含子資料夾", IsChecked = true };
    private readonly Button _go = new() { Classes = { "primary" }, Content = "搜尋", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock _status = new() { Foreground = Look.QuietInk, TextWrapping = TextWrapping.Wrap };
    private readonly ObservableCollection<Row> _rows = [];
    private readonly ListBox _list;
    private CancellationTokenSource? _running;
    private Task _last = Task.CompletedTask;
    private string _root = "", _query = "";

    /// <summary>The user chose a file, or a place in it. The text is what was searched.</summary>
    public event Action<string, SearchHit?, string>? Chosen;

    public IReadOnlyList<Row> Rows => _rows;
    public string Status => _status.Text ?? "";
    internal (string Folder, string Text) Input => (_folder.Text ?? "", _text.Text ?? "");

    public FolderSearchWindow(string? folder, string text)
    {
        Title = "搜尋資料夾";
        Width = 640;
        Height = 600;
        MinWidth = 420;
        MinHeight = 320;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _folder.Text = folder;
        _text.Text = text;
        AutomationProperties.SetName(_folder, "資料夾");
        AutomationProperties.SetName(_text, "要找的文字");

        _list = SidePanel.Rows<Row>(_rows, RowOf);
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is Row { File: { } file } row) Chosen?.Invoke(file.Path, row.Hit, _query); };
        var pick = new Button { Classes = { "quiet" }, Content = "瀏覽…", VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };
        pick.Click += async (_, _) =>
        {
            var chosen = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "要搜尋的資料夾" });
            if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } path) _folder.Text = path;
        };
        _go.Click += (_, _) => { if (_running is null) Start(); else _running.Cancel(); };
        foreach (var box in new[] { _folder, _text })
            box.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                Start();
                e.Handled = true;
            };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => _running?.Cancel();
        Opened += (_, _) => Dispatcher.UIThread.Post(() => (string.IsNullOrEmpty(_folder.Text) ? _folder : _text).Focus());

        var top = new Grid { ColumnDefinitions = new("*,8,Auto"), RowDefinitions = new("Auto,8,Auto,8,Auto") };
        void Put(Control control, int row, int column, int span = 1)
        {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            Grid.SetColumnSpan(control, span);
            top.Children.Add(control);
        }
        Put(_folder, 0, 0);
        Put(pick, 0, 2);
        Put(_text, 2, 0);
        Put(_go, 2, 2);
        var line = new DockPanel();
        DockPanel.SetDock(_deep, Dock.Right);
        _status.VerticalAlignment = VerticalAlignment.Center;
        line.Children.AddRange([_deep, _status]);
        Put(line, 4, 0, 3);
        DockPanel.SetDock(top, Dock.Top);
        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.AddRange([top, new Border
        {
            Margin = new Thickness(0, 10, 0, 0), BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Background = Brushes.White, Child = _list,
        }]);
        Content = root;
    }

    private void Start() => _ = SearchAsync();

    /// <summary>Stops the search that runs and starts another one.</summary>
    public async Task SearchAsync()
    {
        _running?.Cancel();
        var folder = _folder.Text?.Trim().Trim('"') ?? "";
        var text = _text.Text ?? "";
        if (folder.Length == 0 || string.IsNullOrWhiteSpace(text))
        {
            _status.Text = folder.Length == 0 ? "請選擇資料夾。" : "請輸入要找的文字。";
            return;
        }
        if (!Path.IsPathFullyQualified(folder))
        {
            _status.Text = "請輸入完整的資料夾路徑，例如 C:\\文件 或 \\\\伺服器\\共用。";
            return;
        }
        string root;
        try { root = Path.GetFullPath(folder); }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
        {
            ProblemLog.Report(ProblemStage.Search, e);
            _status.Text = "無法使用這個資料夾路徑，請確認後再試一次。";
            return;
        }
        using var stop = _running = new CancellationTokenSource();
        _go.Content = "停止";
        var before = _last;
        var run = _last = RunAsync(before, root, text, _deep.IsChecked == true, stop.Token);
        try { await run; }
        finally
        {
            if (_running == stop)
            {
                _running = null;
                _go.Content = "搜尋";
            }
        }
    }

    private async Task RunAsync(Task before, string root, string text, bool deep, CancellationToken ct)
    {
        // The search before still lists what it could not read.
        await before;
        if (!await MainWindow.MayConnectAsync(this, [root], () => !ct.IsCancellationRequested)) return;
        _rows.Clear();
        (_root, _query) = (root, text);
        var problems = new List<FileSearch>();
        var (done, total, hits, found, partly) = (0, 0, 0, 0, 0);
        string Summary() => $"{hits} 處，在 {found} 個檔案裡";
        try
        {
            _status.Text = "讀取檔案清單…";
            var files = await Task.Run(() => FolderSearch.ListFiles(_root, deep, problems, ct, RequestConnections.IsLocalFile), ct);
            total = files.Count;
            await foreach (var file in _search.SearchAsync(text, files, ct))
            {
                done++;
                if (file.Problem is not null || file.Pages > 0 && file.PagesWithoutText == file.Pages) problems.Add(file);
                else if (file.PagesWithoutText > 0) partly++;
                if (file.Hits.Count > 0)
                {
                    found++;
                    hits += file.Hits.Count;
                    _rows.Add(new Row(file, null));
                    foreach (var hit in file.Hits) _rows.Add(new Row(file, hit));
                }
                if (_rows.Count >= MostRows) break;
                _status.Text = $"搜尋中 {done} / {total} 個檔案，找到 {Summary()}";
            }
            _status.Text = (_rows.Count >= MostRows ? $"結果太多，只找了前 {done} / {total} 個檔案。" : total == 0 ? "這個資料夾沒有 PDF。" : $"搜尋完成，共 {total} 個檔案。") + (total > 0 ? $"找到 {Summary()}。" : "") +
                           (problems.Count > 0 ? $"有 {problems.Count} 個項目沒有搜尋到，列在最後。" : "") + (partly > 0 ? $"另有 {partly} 個檔案的部分頁面沒有文字。" : "");
        }
        catch (OperationCanceledException)
        {
            _status.Text = $"已停止，搜尋了 {done} / {total} 個檔案，找到 {Summary()}。";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested) ProblemLog.Report(ProblemStage.Search, e);
            _status.Text = $"搜尋中斷。{Problems.Explain(e)}";
        }
        if (problems.Count == 0) return;
        _rows.Add(new Row(null, null, "沒有搜尋到的項目"));
        // A single inaccessible folder can produce many failures. Report one cause before building the rows.
        if (!ct.IsCancellationRequested &&
            problems.Find(f => f.Problem is not null and not OperationCanceledException and not PdfOpenException { Error: OpenError.Password })?.Problem is { } error)
            ProblemLog.Report(ProblemStage.Search, error);
        foreach (var problem in problems) _rows.Add(new Row(problem, null));
    }

    private Control RowOf(Row row)
    {
        if (row.Heading is not null) return new TextBlock { Text = row.Heading, FontWeight = FontWeight.SemiBold, Margin = new Thickness(-4, 8, 0, 0) };
        var file = row.File!;
        if (row.Hit is { } hit)
        {
            var text = SearchPanel.Shown(hit);
            text.MaxLines = 1;
            var line = new DockPanel { Margin = new Thickness(12, -4, -6, -4) };
            var page = new TextBlock { Text = $"第 {hit.Page + 1} 頁", Foreground = Look.QuietInk, MinWidth = 64, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(page, Dock.Left);
            line.Children.AddRange([page, text]);
            return line;
        }
        var relative = Path.GetDirectoryName(Path.GetRelativePath(_root, file.Path));
        var why = file.Problem is { } problem ? Problems.Explain(problem) : file.Hits.Count == 0 ? "沒有可以搜尋的文字，可能是掃描檔。" : null;
        var count = why ?? $"{file.Hits.Count}{(file.More ? "+" : "")} 處" + (file.PagesWithoutText > 0 ? $"，有 {file.PagesWithoutText} 頁沒有文字" : "");
        return new StackPanel
        {
            Margin = new Thickness(-6, -2),
            Children =
            {
                new TextBlock { Text = SafeText.FileName(file.Path), FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, [ToolTip.TipProperty] = file.Path },
                new TextBlock { Text = string.IsNullOrEmpty(relative) || relative.StartsWith("..") ? count : $"{SafeText.Clean(relative)}　{count}", Foreground = Look.QuietInk, FontSize = 12, TextWrapping = TextWrapping.Wrap },
            },
        };
    }
}
