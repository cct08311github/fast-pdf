using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Chooses many files and what to do with them, and shows how far each one is.</summary>
internal sealed class BatchWindow : ToolWindow
{
    private readonly int _mostFiles;

    private sealed class Row(string path)
    {
        private BatchStatus _status = new(BatchState.Waiting, "");
        public string Path { get; } = path;
        public event Action? Changed;
        public BatchStatus Status
        {
            get => _status;
            set { _status = value; Changed?.Invoke(); }
        }
    }

    private static readonly BatchWork[] Works = Enum.GetValues<BatchWork>();

    private readonly ObservableCollection<Row> _rows = [];
    private readonly ListBox _list;
    private readonly ComboBox _work = new() { ItemsSource = Works.Select(Batch.NameOf).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _look;
    private readonly CheckBox _deep = new() { Content = "加入資料夾時包含子資料夾" };
    private readonly StackPanel _side;
    private WatermarkSettings _watermark;
    /// <summary>The picture that was shown when the watermark was chosen here.</summary>
    private WatermarkImage? _picture;

    /// <summary>The watermark that was chosen here, to start with next time.</summary>
    public WatermarkSettings Watermark => _watermark;
    internal IEnumerable<string> Files => _rows.Select(row => row.Path);
    internal BatchWork Work => Works[_work.SelectedIndex];

    public BatchWindow(IReadOnlyList<string> files, WatermarkSettings watermark, bool requested = false, BatchWork? work = null) : base("批次處理", "選擇存放位置並開始…")
    {
        _watermark = watermark;
        _mostFiles = requested ? Math.Max(5000, files.Count) : 5000;
        if (requested)
        {
            // Fill the list before binding it. The sender supplied files, not folders to scan.
            foreach (var path in files) _rows.Add(new Row(path));
            Tell($"{_rows.Count} 個檔案");
        }
        else Add(files);
        Width = 780;
        Height = 580;
        _list = SidePanel.Rows<Row>(_rows, ToControl);
        _list.SelectionMode = SelectionMode.Multiple;
        AutomationProperties.SetName(_list, "要處理的檔案");
        AutomationProperties.SetName(_work, "要做的事");
        _look = Small("設定浮水印…", () => _ = ChooseLookAsync());
        _look.IsVisible = false;
        _work.SelectionChanged += (_, _) => _look.IsVisible = Works[_work.SelectedIndex] == BatchWork.Watermark;
        if (work is { } chosen) _work.SelectedIndex = Array.IndexOf(Works, chosen);
        _side = new StackPanel
        {
            Spacing = 6, Width = 130, Margin = new Thickness(12, 0, 0, 0),
            Children = { Small("加入檔案…", () => _ = PickFilesAsync()), Small("加入資料夾…", () => _ = PickFolderAsync()), Small("移除", Remove), Small("全部清空", _rows.Clear) },
        };
        DockPanel.SetDock(_side, Dock.Right);
        var help = new TextBlock
        {
            Text = "可以把檔案或資料夾拖進來。每個檔案都會產生新檔，原檔不會改變，也不會蓋掉已經存在的檔案。頁籤裡還沒儲存的修改不包含在內。",
            TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(0, 0, 0, 10),
        };
        DockPanel.SetDock(help, Dock.Top);
        var name = new TextBlock { Text = "要做的事", Width = 74, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(name, Dock.Left);
        DockPanel.SetDock(_look, Dock.Right);
        _look.Margin = new Thickness(8, 0, 0, 0);
        var options = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0), Children = { _deep, new DockPanel { Children = { name, _look, _work } } } };
        DockPanel.SetDock(options, Dock.Bottom);
        var body = new DockPanel();
        body.Children.AddRange([help, options, _side, new Border { BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Background = Brushes.White, Child = _list }]);
        Build(body);
        FileDrop.Accept(this, dropped =>
        {
            if (!_side.IsEnabled) return;
            _ = AddAsync(dropped.Paths);
            if (dropped.Problem is { } problem) Tell(problem);
        });
    }

    protected override string Cancelled => $"已停止。{Summary()}";

    private static Control ToControl(Row row)
    {
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Width = 250, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        DockPanel.SetDock(state, Dock.Right);
        void Show()
        {
            state.Text = row.Status.State == BatchState.Skipped ? $"略過：{row.Status.Text}" : row.Status.State == BatchState.Failed ? $"沒有完成：{row.Status.Text}" : row.Status.Text;
            state.Foreground = row.Status.State switch { BatchState.Failed => Look.Problem, BatchState.Done => Look.Ink, _ => Look.QuietInk };
        }
        // Rows outside the visible part have no control, so only one that is shown listens.
        state.AttachedToVisualTree += (_, _) => { row.Changed += Show; Show(); };
        state.DetachedFromVisualTree += (_, _) => row.Changed -= Show;
        return new DockPanel
        {
            Margin = new Thickness(-4, -3),
            Children = { state, new TextBlock { Text = SafeText.FileName(row.Path), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, [ToolTip.TipProperty] = row.Path } },
        };
    }

    // The list

    private async Task PickFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, FileTypeFilter = [MainWindow.PdfFiles] });
        Add(files.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    private async Task PickFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "要處理的資料夾" });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } folder) await AddAsync([folder]);
    }

    /// <summary>Adds files, and all PDFs of folders.</summary>
    public async Task AddAsync(IReadOnlyList<string> paths)
    {
        var deep = _deep.IsChecked == true;
        Tell("尋找檔案中…");
        var problems = new List<FileSearch>();
        // A folder on a server can take a while.
        string[] files;
        try
        {
            files = await Task.Run(() => paths.SelectMany(p => Directory.Exists(p) ? FastPdf.Engine.FolderSearch.ListFiles(p, deep, problems, CancellationToken.None) : [p]).ToArray());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ProblemLog.Report(ProblemStage.Batch, e);
            Tell($"無法加入檔案。{Problems.Explain(e)}");
            return;
        }
        if (problems.Find(f => f.Problem is not null)?.Problem is { } error) ProblemLog.Report(ProblemStage.Batch, error);
        var added = Add(files);
        if (problems.Count > 0) Tell($"有 {problems.Count} 個資料夾打不開。目前共 {_rows.Count} 個檔案。");
        else if (added == 0) Tell("沒有找到新的 PDF 檔案。");
    }

    private int Add(IEnumerable<string> files)
    {
        var known = _rows.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var file in files)
        {
            if (_rows.Count >= _mostFiles || !Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase) || !known.Add(file)) continue;
            _rows.Add(new Row(file));
            added++;
        }
        Tell(_rows.Count >= _mostFiles ? $"一次最多 {_mostFiles} 個檔案。" : _rows.Count == 0 ? "" : $"{_rows.Count} 個檔案");
        return added;
    }

    private void Remove()
    {
        foreach (var row in _list.SelectedItems!.OfType<Row>().ToArray()) _rows.Remove(row);
        Tell(_rows.Count == 0 ? "" : $"{_rows.Count} 個檔案");
    }

    private async Task ChooseLookAsync()
    {
        if (_rows.Count == 0)
        {
            Tell("請先加入檔案，才能預覽浮水印。");
            return;
        }
        PdfDocument? document = null;
        try
        {
            // The first file that opens shows how it will look.
            PdfOpenException? failed = null;
            foreach (var row in _rows.ToArray())
            {
                if (!await MainWindow.MayConnectAsync(this, [row.Path], () => IsVisible)) return;
                try { document = await PdfDocument.OpenAsync(row.Path, prefetch: false); }
                catch (PdfOpenException e)
                {
                    if (e.Error != OpenError.Password) failed = e;
                    continue;
                }
                break;
            }
            if (document is null)
            {
                if (failed is not null) ProblemLog.Report(ProblemStage.Batch, failed);
                Tell("這些檔案都打不開，不能預覽。");
                return;
            }
            await document.LoadPageSizesAsync();
            if (await new WatermarkWindow(document, 0, _watermark, choosePages: false).ShowDialog<WatermarkChoice?>(this) is { } choice) (_watermark, _picture) = (choice.Settings, choice.Picture);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            ProblemLog.Report(ProblemStage.Batch, e);
            Tell(Problems.Explain(e));
        }
        finally { if (document is not null) await document.CloseAsync(); }
    }

    // The work

    // The list of files stays in use.
    protected override bool LocksBody => false;

    protected override async Task RunAsync(CancellationToken ct)
    {
        if (_rows.Count == 0)
        {
            Tell("請先加入檔案。");
            return;
        }
        var work = Work;
        if (work == BatchWork.Watermark && _watermark.Problem is { } problem)
        {
            Tell(problem);
            return;
        }
        var files = Files.ToArray();
        var start = await MainWindow.FolderOfAsync(this, files[0]);
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "新檔案要放在哪裡", SuggestedStartLocation = start });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } folder || !Files.SequenceEqual(files)) return;
        await RunAsync(work, folder, ct);
        if (await Dialogs.ConfirmAsync(this, "批次處理完成", Summary(), "開啟資料夾", "關閉")) ShowFolder(folder);
    }

    /// <summary>Only ever shows a folder. Without the last separator, Windows could start a program of the same name.</summary>
    private void ShowFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            Tell("找不到這個資料夾，可能已經移走或改名。");
            return;
        }
        // Programs do not know this verb, only folders do.
        Process.Start(new ProcessStartInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar) { UseShellExecute = true, Verb = "explore" })?.Dispose();
    }

    public async Task RunAsync(BatchWork work, string folder, CancellationToken ct)
    {
        Row[] rows = [.. _rows];
        foreach (var row in rows) row.Status = new BatchStatus(BatchState.Waiting, "等候中");
        _side.IsEnabled = _work.IsEnabled = _look.IsEnabled = _deep.IsEnabled = false;
        try
        {
            await Batch.RunAsync([.. rows.Select(r => r.Path)], work, _watermark, folder, (i, status) =>
            {
                // A late report about pages must not hide the result.
                if (status.State == BatchState.Working && rows[i].Status.State is (BatchState.Done or BatchState.Skipped or BatchState.Failed)) return;
                rows[i].Status = status;
                Tell($"處理中，第 {i + 1} / {rows.Length} 個檔案");
                if (status.State == BatchState.Working) _list.ScrollIntoView(i);
            }, ct, CheckInputs(ct), _picture);
            Tell(Summary());
        }
        finally { _side.IsEnabled = _work.IsEnabled = _look.IsEnabled = _deep.IsEnabled = true; }
    }

    public string Summary()
    {
        int Count(BatchState state) => _rows.Count(r => r.Status.State == state);
        var text = $"完成 {Count(BatchState.Done)} 個檔案";
        if (Count(BatchState.Skipped) is > 0 and var skipped) text += $"，略過 {skipped} 個";
        if (Count(BatchState.Failed) is > 0 and var failed) text += $"，{failed} 個沒有完成";
        if (Count(BatchState.Waiting) is > 0 and var waiting) text += $"，{waiting} 個還沒處理";
        return $"{text}。";
    }
}
