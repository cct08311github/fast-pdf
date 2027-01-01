using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Shared parts of the windows that work on pages or ask for print options.</summary>
internal abstract class ToolWindow : Window
{
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _go, _cancel;
    private CancellationTokenSource? _running;
    private Control? _body;
    internal bool IsRunning => _running is not null;

    protected ToolWindow(string title, string go)
    {
        Title = title;
        ShowInTaskbar = false;
        CanMinimize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _go = new Button { Classes = { "primary" }, Content = go, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        _cancel = new Button { Classes = { "quiet" }, Content = "取消", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        _go.Click += async (_, _) =>
        {
            if (IsRunning) return;
            using var stop = _running = new CancellationTokenSource();
            _go.IsEnabled = false;
            // The work goes by what was chosen when it started. Only stopping it is left.
            var body = LocksBody ? _body : null;
            if (body is not null) body.IsEnabled = false;
            try { await RunAsync(stop.Token); }
            catch (OperationCanceledException) { Tell(Cancelled); }
            // The new file is there; only the one it replaced could not be removed.
            catch (BackupKeptException e) when (e.IsSaved) { Tell(e.Message); }
            catch (Exception e)
            {
                // Nobody waits for a click, so anything that got past here would end the program.
                var stage = this switch
                {
                    PrintWindow => ProblemStage.Print,
                    BatchWindow => ProblemStage.Batch,
                    _ => ProblemStage.Tool,
                };
                if (!stop.IsCancellationRequested && e is not PdfOpenException { Error: OpenError.Password }) ProblemLog.Report(stage, e);
                Tell($"沒有完成。{Problems.Explain(e)}");
            }
            finally
            {
                _running = null;
                _go.IsEnabled = true;
                if (body is not null) body.IsEnabled = true;
            }
        };
        _cancel.Click += (_, _) => { if (_running is { } running) running.Cancel(); else Close(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape && _running is null) Close(); };
        Closing += (_, e) => { if (_running is { } running && !_finished) { running.Cancel(); e.Cancel = true; } };
    }

    private bool _finished;

    /// <summary>What the user hears after stopping the work.</summary>
    protected virtual string Cancelled => "已取消，沒有留下任何新檔案。";

    protected abstract Task RunAsync(CancellationToken ct);

    /// <summary>False for a window that keeps a part of itself in use while it works, and locks the rest itself.</summary>
    protected virtual bool LocksBody => true;

    /// <summary>Whether the button that starts the work can be pressed.</summary>
    protected bool MayGo { set => _go.IsEnabled = value; }

    protected void Finish(object? result)
    {
        _finished = true;
        Close(result);
    }

    protected void Tell(string text) => _message.Text = text;

    protected void Build(Control body)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _cancel, _go } };
        var bottom = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.AddRange([buttons, _message]);
        DockPanel.SetDock(bottom, Dock.Bottom);
        var root = new DockPanel { Margin = new Thickness(18) };
        root.Children.AddRange([bottom, body]);
        _body = body;
        Content = root;
    }

    /// <summary>Asks where the new file goes. A file that is open in a tab cannot be replaced: the tab would go on showing the old one.</summary>
    protected async Task<string?> AskOutputAsync(string title, string name, string? near)
    {
        if (await MainWindow.AskNewFileAsync(this, title, name, near) is not { } output) return null;
        if (Owner is not MainWindow main || !main.IsOpen(output)) return output;
        Tell("這個檔案正在頁籤裡開啟，請換一個檔名。");
        return null;
    }

    /// <summary>Recheck each drive when the job reaches it. Consent is for one server in this job only.</summary>
    protected Func<string[], Task> CheckInputs(CancellationToken ct)
    {
        var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return async paths =>
        {
            ct.ThrowIfCancellationRequested();
            if (await Task.Run(() => paths.All(RequestConnections.IsLocalFile))) return;
            var allowed = await Dispatcher.UIThread.InvokeAsync(() =>
                MainWindow.MayConnectAsync(this, paths, () => IsVisible && !ct.IsCancellationRequested, confirmed));
            if (!allowed) throw new OperationCanceledException(ct);
        };
    }

    protected static Button Small(string text, Action action)
    {
        var button = new Button { Classes = { "quiet" }, Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        button.Click += (_, _) => action();
        return button;
    }
}

/// <summary>Joins several files into a new one.</summary>
internal sealed class MergeWindow : ToolWindow
{
    // Two occurrences of a file are separate entries, even when one of them is moved or removed.
    private sealed class Entry(string path, int? pages)
    {
        public string Path { get; } = path;
        public int? Pages { get; } = pages;
    }

    private readonly PageTools _tools;
    private readonly ObservableCollection<Entry> _entries = [];
    private readonly ListBox _list;

    internal IEnumerable<string> Files => _entries.Select(entry => entry.Path);

    public MergeWindow(PageTools tools, string[] start, bool pathsOnly = false) : base("合併 PDF", "合併並另存…")
    {
        _tools = tools;
        Width = 620;
        Height = 440;
        if (pathsOnly)
        {
            // Do not open a request's files just to fill in the list. PageTools checks them before joining.
            foreach (var path in start) _entries.Add(new Entry(path, null));
            Tell(Total());
        }
        else Opened += (_, _) => _ = AddAsync(start);
        _list = SidePanel.Rows<Entry>(_entries, e => new DockPanel
        {
            Margin = new Thickness(-4, -3),
            Children =
            {
                Docked(new TextBlock { Text = e.Pages is { } pages ? $"{pages} 頁" : "", Foreground = Look.QuietInk, Margin = new Thickness(10, 0, 0, 0) }),
                new TextBlock { Text = SafeText.FileName(e.Path), TextTrimming = TextTrimming.CharacterEllipsis, [ToolTip.TipProperty] = e.Path },
            },
        });
        _list.SelectionMode = SelectionMode.Multiple;
        var side = new StackPanel
        {
            Spacing = 6, Width = 100, Margin = new Thickness(12, 0, 0, 0),
            Children = { Small("加入…", () => _ = PickAsync()), Small("上移", () => Move(-1)), Small("下移", () => Move(1)), Small("移除", Remove) },
        };
        DockPanel.SetDock(side, Dock.Right);
        var help = new TextBlock
        {
            Text = "由上到下依序合併成一個新檔案，原檔不會改變。可以把檔案或郵件附件拖進來。新檔只保留第一個檔案的目錄。"
                + (pathsOnly ? "按下合併並選好存放位置後，才會讀取帶入的檔案。" : ""),
            TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(0, 0, 0, 10),
        };
        DockPanel.SetDock(help, Dock.Top);
        var body = new DockPanel();
        body.Children.AddRange([help, side, new Border { BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Background = Brushes.White, Child = _list }]);
        Build(body);
        FileDrop.Accept(this, async dropped =>
        {
            await AddAsync(dropped.Paths);
            if (dropped.Problem is { } problem) Tell(problem);
        });
    }

    private static Control Docked(Control control)
    {
        DockPanel.SetDock(control, Dock.Right);
        return control;
    }

    private async Task PickAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, FileTypeFilter = [MainWindow.PdfFiles] });
        await AddAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    private async Task AddAsync(IEnumerable<string> paths)
    {
        var problems = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var document = await PdfDocument.OpenAsync(path, prefetch: false);
                try
                {
                    if (document.IsEncrypted) problems.Add($"{SafeText.FileName(path)}：有加密保護，不能合併。");
                    else _entries.Add(new Entry(path, document.PageCount));
                }
                finally { await document.CloseAsync(); }
            }
            catch (PdfOpenException e)
            {
                if (e.Error != OpenError.Password) ProblemLog.Report(ProblemStage.Open, e);
                problems.Add($"{SafeText.FileName(path)}：{(e.Error == OpenError.Password ? "有密碼保護，不能合併。" : MainWindow.Explain(e))}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                ProblemLog.Report(ProblemStage.Open, e);
                problems.Add($"{SafeText.FileName(path)}：{Problems.Explain(e)}");
            }
        }
        Tell(problems.Count > 0 ? string.Join('\n', problems.Take(4)) : Total());
    }

    private string Total()
    {
        if (_entries.Count == 0) return "";
        var files = $"{_entries.Count} 個檔案";
        return _entries.Any(e => e.Pages is null) ? files : $"{files}，共 {_entries.Sum(e => e.Pages)} 頁";
    }

    private void Move(int step)
    {
        var places = _entries.Select((e, i) => (e, i)).Where(x => _list.SelectedItems!.Cast<object>().Any(s => ReferenceEquals(s, x.e))).Select(x => x.i).ToArray();
        if (places.Length == 0 || places[0] + step < 0 || places[^1] + step >= _entries.Count) return;
        foreach (var place in step < 0 ? places : places.Reverse()) _entries.Move(place, place + step);
        _list.SelectedItems!.Clear();
        foreach (var place in places) _list.SelectedItems.Add(_entries[place + step]);
    }

    private void Remove()
    {
        foreach (var entry in _list.SelectedItems!.OfType<Entry>().ToArray()) _entries.Remove(entry);
        Tell(Total());
    }

    protected override async Task RunAsync(CancellationToken ct)
    {
        // The list can still change while the files are joined.
        var entries = _entries.ToArray();
        if (entries.Length < 2)
        {
            Tell("請至少加入兩個檔案。");
            return;
        }
        if (Owner is MainWindow main && entries.Any(e => main.HasUnsavedChanges(e.Path)))
        {
            Tell("要合併的檔案有還沒儲存的修改，請先關閉此視窗並儲存，再合併。");
            return;
        }
        var near = entries[0].Path;
        if (await AskOutputAsync("合併後的檔案", Path.GetFileNameWithoutExtension(near) + "-合併", near) is not { } output) return;
        if (entries.Any(e => PageTools.SamePath(e.Path, output)))
        {
            Tell("新檔案不能蓋掉要合併的檔案，請換一個檔名。");
            return;
        }
        Tell("合併中…");
        await _tools.MergeAsync([.. entries.Select(e => e.Path)], output, overwrite: true, ct, CheckInputs(ct));
        Finish(output);
    }
}

/// <summary>Cuts a file into several new ones.</summary>
internal sealed class SplitWindow : ToolWindow
{
    private readonly PageTools _tools;
    private readonly PdfDocument _document;
    private readonly RadioButton _every = new() { Content = "每隔幾頁切一個檔案", IsChecked = true, GroupName = "how" };
    private readonly RadioButton _ranges = new() { Content = "自訂範圍，每段一個檔案", GroupName = "how" };
    private readonly NumericUpDown _count = new() { Value = 1, Minimum = 1, Increment = 1, FormatString = "0", Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _text = new() { PlaceholderText = "例如 1-3, 4-10, 11-", MinHeight = 32 };

    public SplitWindow(PageTools tools, PdfDocument document) : base("拆分 PDF", "選擇資料夾並拆分…")
    {
        _tools = tools;
        _document = document;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        _count.Maximum = Math.Max(1, document.PageCount);
        _count.ValueChanged += (_, _) => _every.IsChecked = true;
        _text.TextChanged += (_, _) => { if (_text.Text?.Length > 0) _ranges.IsChecked = true; };
        var indent = new Thickness(28, 0, 0, 6);
        _count.Margin = _text.Margin = indent;
        Build(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = $"{SafeText.FileName(document.FilePath)}，共 {document.PageCount} 頁。原檔不會改變。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) },
                _every, _count, _ranges, _text,
            },
        });
    }

    private IReadOnlyList<PageRange>? Parts()
    {
        if (_ranges.IsChecked == true) return PageRanges.Parse(_text.Text ?? "", _document.PageCount);
        var size = (int)(_count.Value ?? 1);
        return [.. Enumerable.Range(0, (_document.PageCount + size - 1) / size).Select(i => new PageRange(i * size + 1, Math.Min(_document.PageCount, (i + 1) * size)))];
    }

    protected override async Task RunAsync(CancellationToken ct)
    {
        if (Parts() is not { } parts)
        {
            Tell($"範圍看不懂，或超出 1 到 {_document.PageCount} 頁。");
            return;
        }
        var start = Attachments.IsCopy(_document.FilePath) ? null : await MainWindow.FolderOfAsync(this, _document.FilePath);
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"{parts.Count} 個新檔案要放在哪裡", SuggestedStartLocation = start });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } folder) return;
        Tell($"拆分中 0 / {parts.Count}");
        await _tools.SplitAsync(_document, parts, folder, new Progress<int>(n => Tell($"拆分中 {n} / {parts.Count}")), ct);
        Finish(parts.Count);
    }
}

/// <summary>Reorders pages, leaves pages out, or takes some pages out into a new file.</summary>
internal sealed class OrganizeWindow : ToolWindow
{
    private readonly PageTools _tools;
    private readonly PdfDocument _document;
    private readonly PageGrid _grid;
    private readonly CheckBox _onlyChosen = new() { Content = "只存選取的頁面" };

    public OrganizeWindow(PageTools tools, PdfDocument document) : base("重排、刪除或擷取頁面", "另存新檔…")
    {
        _tools = tools;
        _document = document;
        Width = 900;
        Height = 640;
        _grid = new PageGrid(document, 130) { CanEdit = true };
        _grid.Changed += Describe;
        _grid.KeyDown += (_, e) => { if (e.Key == Key.Delete) _grid.RemoveChosen(); };
        var side = new StackPanel
        {
            Spacing = 6, Width = 130, Margin = new Thickness(12, 0, 0, 0),
            Children =
            {
                Small("往前移", () => { if (_grid.ChosenPlaces is [var first and > 0, ..]) _grid.MoveChosen(first - 1); }),
                Small("往後移", () => { if (_grid.ChosenPlaces is [.., var last] && last + 1 < _grid.Order.Count) _grid.MoveChosen(last + 2); }),
                Small("刪除選取頁", _grid.RemoveChosen), Small("全部還原", _grid.Reset), _onlyChosen,
            },
        };
        DockPanel.SetDock(side, Dock.Right);
        var help = new TextBlock
        {
            Text = "拖曳頁面改變順序，按住 Ctrl 或 Shift 可以選多頁。結果會存成新檔案，原檔不會改變。",
            TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(0, 0, 0, 10),
        };
        DockPanel.SetDock(help, Dock.Top);
        var body = new DockPanel();
        body.Children.AddRange([help, side, new Border { Background = Look.Desk, CornerRadius = new CornerRadius(4), ClipToBounds = true, Child = new ScrollViewer { Content = _grid } }]);
        Build(body);
        Describe();
    }

    private void Describe() => Tell($"共 {_grid.Order.Count} 頁，已選 {_grid.ChosenPlaces.Count} 頁");

    protected override async Task RunAsync(CancellationToken ct)
    {
        var only = _onlyChosen.IsChecked == true;
        int[] pages = [.. only ? _grid.ChosenPlaces.Select(p => _grid.Order[p] + 1) : _grid.Order.Select(p => p + 1)];
        if (pages.Length == 0)
        {
            Tell(only ? "請先選取頁面。" : "至少要留下一頁。");
            return;
        }
        var name = Path.GetFileNameWithoutExtension(_document.FilePath) + (only ? "-擷取" : "-重排");
        if (await AskOutputAsync("新檔案", name, _document.FilePath) is not { } output) return;
        if (PageTools.SamePath(_document.FilePath, output))
        {
            Tell("新檔案不能蓋掉原檔，請換一個檔名。");
            return;
        }
        Tell("儲存中…");
        await _tools.ExtractAsync(_document, pages, output, overwrite: true, ct);
        Finish(output);
    }
}

/// <summary>What to print. The printer itself is chosen in the Windows window that follows.</summary>
internal sealed class PrintWindow : ToolWindow
{
    private readonly PdfDocument _document;
    private readonly int _currentPage;
    private readonly RadioButton _all = new() { Content = "全部頁面", IsChecked = true, GroupName = "pages" };
    private readonly RadioButton _one, _some = new() { Content = "指定頁面", GroupName = "pages" };
    private readonly TextBox _text = new() { PlaceholderText = "例如 1-3, 5, 8-", MinHeight = 32, Margin = new Thickness(28, 0, 0, 0) };
    private readonly ComboBox _scale = new() { ItemsSource = new[] { "自動（過大的頁面才縮小）", "放大或縮小到符合紙張", "實際大小" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _annotations = new() { Content = "一起印出標註", IsChecked = true };

    private readonly CheckBox _watermark = new() { Content = "加上浮水印（只印在紙上，不會存進檔案）" };
    private readonly TextBlock _watermarkText = new() { Foreground = Look.QuietInk, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly AppState _state;
    private WatermarkImage? _picture;

    public PrintWindow(PdfDocument document, int currentPage, AppState state) : base("列印", "選擇印表機…")
    {
        _state = state;
        _document = document;
        _currentPage = currentPage;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        _one = new RadioButton { Content = $"目前頁面（第 {currentPage + 1} 頁）", GroupName = "pages" };
        _text.TextChanged += (_, _) => { if (_text.Text?.Length > 0) _some.IsChecked = true; };
        var body = new StackPanel
        {
            Spacing = 6,
            Children = { _all, _one, _some, _text, new TextBlock { Text = "縮放", Margin = new Thickness(0, 8, 0, 0) }, _scale, _annotations, _watermark },
        };
        var look = new Button { Classes = { "quiet" }, Content = "浮水印設定…", Margin = new Thickness(28, 0, 10, 0) };
        look.Click += async (_, _) => await ChooseWatermarkAsync();
        DockPanel.SetDock(look, Dock.Left);
        body.Children.Add(new DockPanel { Children = { look, _watermarkText } });
        ShowWatermark();
        if (!document.CanPrintHighQuality)
            body.Children.Add(new TextBlock { Text = "這份 PDF 只允許低解析度列印（150 DPI）。", Foreground = Look.QuietInk });
        Build(body);
    }

    private void ShowWatermark()
    {
        var w = _state.Watermark;
        _watermarkText.Text = w.Problem is not null ? "還沒設定" : w.UseImage ? SafeText.FileName(w.ImagePath) : $"「{w.Text}」";
    }

    private async Task ChooseWatermarkAsync()
    {
        if (await new WatermarkWindow(_document, _currentPage, _state.Watermark, choosePages: false).ShowDialog<WatermarkChoice?>(this) is not { } choice) return;
        (_state.Watermark, _picture) = (choice.Settings, choice.Picture);
        _watermark.IsChecked = true;
        ShowWatermark();
    }

    protected override async Task RunAsync(CancellationToken ct)
    {
        var ranges = _some.IsChecked == true ? PageRanges.Parse(_text.Text ?? "", _document.PageCount)
            : _one.IsChecked == true ? [new PageRange(_currentPage + 1, _currentPage + 1)] : [new PageRange(1, _document.PageCount)];
        var watermark = _watermark.IsChecked == true ? _state.Watermark : null;
        if (ranges is null) Tell($"頁碼看不懂，或超出 1 到 {_document.PageCount} 頁。");
        else if (watermark?.Problem is { } problem) Tell($"浮水印還沒設定好：{problem}");
        else
        {
            // Check before asking for a printer. The job keeps the verified picture even if the file changes later.
            var picture = _picture;
            if (watermark is { UseImage: true } && picture is null)
                picture = await Task.Run(() => Watermarks.ReadConfirmed(watermark), ct);
            ct.ThrowIfCancellationRequested();
            Finish(new PrintJob([.. ranges.SelectMany(r => Enumerable.Range(r.First - 1, r.Count))], (PrintScale)_scale.SelectedIndex,
                _annotations.IsChecked == true, watermark, picture));
        }
    }
}
