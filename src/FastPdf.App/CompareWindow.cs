using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using FastPdf.Engine;
using FastPdf.Engine.Compare;

namespace FastPdf.App;

/// <summary>
/// Shows two documents beside each other, scrolls them together, and lists what differs. It opens the files on its own
/// and never changes them, so the tabs of the main window do not matter to it.
/// </summary>
internal sealed class CompareWindow : Window
{
    private const int MostShownText = 160;

    private readonly ComparePane _old = new("舊版"), _new = new("新版");
    private readonly string[] _openFiles;
    private readonly Func<string, bool> _isUnsaved;
    private readonly ToggleButton _together = new() { Classes = { "bar" }, Content = "一起捲動", IsChecked = true };
    private readonly Button _go = new() { Classes = { "primary" }, Content = "找出差異", MinWidth = 92, Height = 30, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Button _previous, _next, _swap;
    private readonly TextBlock _status = new() { Foreground = Look.QuietInk, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(10, 0) };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _remarks = new() { TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, FontSize = 12 };
    private readonly ObservableCollection<Difference> _rows = [];
    private readonly ListBox _list;
    private readonly Border _side;
    private readonly HashSet<ComparePane> _loading = [];
    private Task _promptTurn = Task.CompletedTask;

    private ComparePane _leader;
    private bool _following;
    /// <summary>How many pages the new document is ahead of the old one while both scroll together.</summary>
    private double _ahead;
    private CancellationTokenSource? _running;
    private Task _comparing = Task.CompletedTask;
    private bool _closed;

    public ComparisonResult? Result { get; private set; }
    internal (string? Old, string? New) Files => (_old.Path, _new.Path);
    internal bool IsComparing => _running is not null;
    public (PdfView? Old, PdfView? New) Views => (_old.View, _new.View);
    public string Summary => _summary.Text ?? "";

    /// <param name="first">The document in the current tab. It is taken for the new version.</param>
    /// <param name="open">The files in all tabs, to choose from.</param>
    public CompareWindow(string? first, string[] open, Func<string, bool> isUnsaved)
    {
        _openFiles = open;
        _isUnsaved = isUnsaved;
        _leader = _new;
        Title = "對照與比對";
        (Width, Height) = (1280, 800);
        (MinWidth, MinHeight) = (720, 420);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _swap = Tool(Look.Icon(Look.SwapIcon), "左右對調", SwapAsync);
        _previous = Tool(Look.Icon(Look.UpIcon), "上一處差異（Shift+F3）", () => Step(-1));
        _next = Tool(Look.Icon(Look.DownIcon), "下一處差異（F3）", () => Step(1));
        ToolTip.SetTip(_together, "捲動一邊時，另一邊跟著捲動。先關掉、把兩邊各自捲到要對照的位置，再打開，就會從那裡一起捲動。");
        _together.IsCheckedChanged += (_, _) => Align();
        _go.Click += (_, _) => { if (_running is { } running) running.Cancel(); else _ = CompareAsync(); };

        var bar = new DockPanel { Background = Look.Bar, Height = 44 };
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                _together, _swap,
                Tool(Look.Icon(Look.MinusIcon), "兩邊一起縮小（Ctrl+-）", () => ZoomBy(1 / 1.25)), Tool(Look.Icon(Look.PlusIcon), "兩邊一起放大（Ctrl++）", () => ZoomBy(1.25)),
                Tool(Look.Icon(Look.FitIcon), "符合寬度（Ctrl+0）", Fit),
                new Border { Width = 10 }, _go, _previous, _next,
            },
        };
        DockPanel.SetDock(left, Dock.Left);
        bar.Children.AddRange([left, _status]);

        _list = SidePanel.Rows<Difference>(_rows, RowOf);
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is Difference d) Go(d); };
        AutomationProperties.SetName(_list, "差異清單");
        var head = new StackPanel { Spacing = 4, Margin = new Thickness(12, 10), Children = { _summary, _remarks } };
        DockPanel.SetDock(head, Dock.Top);
        _side = new Border
        {
            Width = 320, IsVisible = false, Background = Look.Bar, BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1, 0, 0, 0),
            Child = new DockPanel { Children = { head, _list } },
        };

        var body = new Grid { ColumnDefinitions = new("*,4,*,Auto") };
        var splitter = new GridSplitter { Background = Look.PageEdge, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(_new, 2);
        Grid.SetColumn(_side, 3);
        body.Children.AddRange([_old, splitter, _new, _side]);
        DockPanel.SetDock(bar, Dock.Top);
        Content = new DockPanel { Children = { bar, body } };

        foreach (var pane in new[] { _old, _new })
        {
            pane.FileWanted += () => _ = PickAsync(pane);
            pane.Touched += () => _leader = pane;
            pane.Moved += () => Follow(pane);
            pane.Show(null, null, Choices(pane, null));
        }
        FileDrop.Accept(this, dropped =>
        {
            if (dropped.Problem is { } problem) _ = Dialogs.ShowAsync(this, "無法開啟", problem);
            else _ = DropAsync(dropped.Paths);
        });
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Closed += async (_, _) =>
        {
            _closed = true;
            _running?.Cancel();
            await _comparing;
            foreach (var pane in new[] { _old, _new })
                if (pane.Show(null, null, null) is { } document) await document.CloseAsync();
        };
        Update();
        if (first is not null) Opened += (_, _) => _ = LoadAsync(_new, first);
    }

    private static Button Tool(Control face, string tip, Action action)
    {
        var button = new Button { Classes = { "bar" }, Content = face };
        AutomationProperties.SetName(button, tip);
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    // Files

    /// <summary>What an empty side shows: a button, and the documents that are open anyway.</summary>
    private Control Choices(ComparePane pane, string? problem, string? retry = null)
    {
        var panel = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 380, Margin = new Thickness(16) };
        if (problem is not null) panel.Children.Add(new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap });
        if (retry is not null)
        {
            var again = new Button { Classes = { "quiet" }, Content = "再試一次", HorizontalAlignment = HorizontalAlignment.Center };
            again.Click += (_, _) => _ = LoadAsync(pane, retry);
            panel.Children.Add(again);
        }
        var pick = new Button { Classes = { "primary" }, Content = pane == _old ? "選擇舊版 PDF…" : "選擇新版 PDF…", HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(16, 7) };
        pick.Click += (_, _) => _ = PickAsync(pane);
        panel.Children.Add(pick);
        panel.Children.Add(new TextBlock { Text = "也可以把檔案拖進這個視窗", Foreground = Look.QuietInk, HorizontalAlignment = HorizontalAlignment.Center });
        var other = pane == _old ? _new : _old;
        var files = _openFiles.Where(p => other.Path is not { } taken || !PageTools.SamePath(p, taken)).Take(8).ToList();
        if (files.Count == 0) return panel;
        panel.Children.Add(new TextBlock { Text = "或使用已經開啟的檔案：", Foreground = Look.QuietInk, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
        foreach (var path in files)
        {
            var button = new Button { Classes = { "quiet" }, Content = new TextBlock { Text = SafeText.FileName(path), TextTrimming = TextTrimming.CharacterEllipsis }, HorizontalAlignment = HorizontalAlignment.Stretch, [ToolTip.TipProperty] = path };
            button.Click += (_, _) => _ = LoadAsync(pane, path);
            panel.Children.Add(button);
        }
        return panel;
    }

    private async Task PickAsync(ComparePane pane)
    {
        var chosen = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = pane == _old ? "選擇舊版 PDF" : "選擇新版 PDF", FileTypeFilter = [MainWindow.PdfFiles] });
        if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } path) await LoadAsync(pane, path);
    }

    private async Task DropAsync(IReadOnlyList<string> paths)
    {
        if (_loading.Count != 0)
        {
            _status.Text = "檔案仍在開啟中，請稍後再拖入。";
            return;
        }
        try
        {
            if (paths.Count > 2 && !await Dialogs.ConfirmAsync(this, "一次比對兩份文件",
                $"只開啟前兩份文件「{SafeText.FileName(paths[0])}」和「{SafeText.FileName(paths[1])}」。", "繼續", "取消")) return;
            await TakeAsync(paths);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (_closed) return;
            ProblemLog.Report(ProblemStage.Compare, e);
            _status.Text = $"未完成拖入。{Problems.Explain(e)}";
        }
    }

    private async Task TakeAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        if (paths.Count >= 2)
        {
            // The one that was changed first is the old version, as long as nobody says otherwise.
            var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var two = new List<(string Path, DateTime Time)>();
            foreach (var path in paths.Take(2))
            {
                if (!await MainWindow.MayConnectAsync(this, [path], () => !_closed, confirmed)) return;
                var time = await Task.Run(() => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MaxValue);
                two.Add((path, time));
            }
            var ordered = two.OrderBy(item => item.Time).ToArray();
            await LoadAsync(ordered[0].Path, ordered[1].Path, confirmed);
            return;
        }
        var pane = _old.Document is null ? _old : _new.Document is null ? _new
            : await Dialogs.ChooseAsync<ComparePane?>(this, "要換掉哪一邊", $"{SafeText.FileName(paths[0])} 要放在哪一邊？", ("取消", null, false), ("左邊（舊版）", _old, false), ("右邊（新版）", _new, true));
        if (pane is not null) await LoadAsync(pane, paths[0]);
    }

    /// <summary>Replace one side and clear the comparison only after its new file opens.</summary>
    public async Task LoadAsync(ComparePane pane, string path, HashSet<string>? confirmed = null)
    {
        if (_closed || !_loading.Add(pane)) return;
        // Reserve the order before either read finishes. Only prompts have to wait.
        var before = _promptTurn;
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _promptTurn = Task.WhenAll(before, opened.Task);
        PdfDocument? document = null;
        string? problem = null;
        try
        {
            if (pane.Document is null)
                pane.Show(path, null, new TextBlock { Text = "開啟中…", Foreground = Look.QuietInk, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            Update();
            if (pane.Document is not null && _running is null) _status.Text = $"開啟中… {SafeText.FileName(path)}";
            (document, problem) = await OpenAsync(pane, path, before, confirmed);
            if (document is not null && !_closed) await StopAsync();
        }
        catch (Exception e) when (e is PdfOpenException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!_closed) ProblemLog.Report(ProblemStage.Compare, e);
            problem = $"無法開啟 {SafeText.FileName(path)}。{Problems.Explain(e)}";
        }
        finally
        {
            _loading.Remove(pane);
            opened.SetResult();
        }
        if (_closed)
        {
            if (document is not null) await document.CloseAsync();
            return;
        }
        if (document is null && pane.Document is not null)
        {
            Update();
            _status.Text = problem;
            return;
        }
        var old = pane.Show(path, document, document is null ? Choices(pane, problem, path) : null);
        // Update an empty side, never an input that the user can retry.
        var other = pane == _old ? _new : _old;
        if (other.Path is null && !_loading.Contains(other)) other.Show(null, null, Choices(other, null));
        _ahead = 0;
        Update();
        if (document is null) return;
        pane.View!.Focus();
        if (old is not null) await old.CloseAsync();
        if (_closed || pane.Document != document) return;
        await ReadSizesAsync(pane);
    }

    private static async Task ReadSizesAsync(ComparePane pane)
    {
        if (pane.Document is not { } document) return;
        try { if (await document.LoadPageSizesAsync() && pane.Document == document) pane.View!.PageSizesChanged(); }
        catch (OperationCanceledException) { }
    }

    public async Task LoadAsync(string old, string @new, HashSet<string>? confirmed = null)
    {
        if (_closed || _loading.Count > 0) return;
        confirmed ??= new(StringComparer.OrdinalIgnoreCase);
        if (_old.Document is null && _new.Document is null)
        {
            // Both names are visible and each side can be retried independently in a new window.
            await Task.WhenAll(LoadAsync(_old, old, confirmed), LoadAsync(_new, @new, confirmed));
            return;
        }

        // Replacing an existing pair is all or nothing. Keep both views and their differences until
        // both files are ready. A cancellation on either side leaves the original pair untouched.
        _loading.UnionWith([_old, _new]);
        Update();
        if (_running is null) _status.Text = "正在開啟兩份文件…";
        PdfDocument? left = null, right = null;
        string? problem = null;
        var path = old;
        try
        {
            (left, problem) = await OpenAsync(_old, path, Task.CompletedTask, confirmed);
            if (_closed || left is null) return;
            path = @new;
            (right, problem) = await OpenAsync(_new, path, Task.CompletedTask, confirmed);
            if (_closed || right is null) return;
            await StopAsync();
            if (_closed) return;
            left = _old.Show(old, left, null);
            right = _new.Show(@new, right, null);
            _ahead = 0;
            _new.View!.Focus();
        }
        catch (Exception e) when (e is PdfOpenException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!_closed) ProblemLog.Report(ProblemStage.Compare, e);
            problem = Problems.Explain(e);
        }
        finally
        {
            // These are either the two replaced documents or the unused inputs.
            if (left is not null) await left.CloseAsync();
            if (right is not null) await right.CloseAsync();
            _loading.Clear();
            if (!_closed)
            {
                Update();
                if (problem is not null) _status.Text = $"未更換檔案。{SafeText.FileName(path)}：{problem}";
            }
        }
        if (!_closed && problem is null) await Task.WhenAll(ReadSizesAsync(_old), ReadSizesAsync(_new));
    }

    private async Task<(PdfDocument? Document, string? Problem)> OpenAsync(ComparePane pane, string path,
        Task before, HashSet<string>? confirmed)
    {
        string? password = null;
        for (var again = false; ; again = true)
        {
            var local = await Task.Run(() => RequestConnections.IsLocalFile(path));
            if (_closed) return (null, null);
            if (!local)
            {
                await before;
                if (_closed || !await MainWindow.MayConnectAsync(this, [path], () => !_closed, confirmed))
                    return (null, "尚未連線至檔案伺服器。");
            }
            try { return (await PdfDocument.OpenAsync(path, password), null); }
            catch (PdfOpenException e) when (e.Error == OpenError.Password && !_closed)
            {
                await before;
                if (_closed || !IsVisible) return (null, null);
                var role = pane == _old ? "舊版" : "新版";
                password = await Dialogs.AskPasswordAsync(this, $"「{role}」{SafeText.FileName(path)}", again);
                if (_closed || password is null) return (null, "需要密碼才能開啟。");
            }
        }
    }

    private async void SwapAsync()
    {
        if (_loading.Count > 0) return;
        _loading.UnionWith([_old, _new]);
        try
        {
            await StopAsync();
            if (_closed) return;
            var (oldPath, newPath) = (_old.Path, _new.Path);
            var old = _old.Show(null, null, null);
            var @new = _new.Show(oldPath, old, null);
            _old.Show(newPath, @new, null);
        }
        finally { _loading.Clear(); }
        if (_old.Document is null) _old.Show(_old.Path, null, Choices(_old, null, _old.Path));
        if (_new.Document is null) _new.Show(_new.Path, null, Choices(_new, null, _new.Path));
        _ahead = 0;
        Update();
    }

    private void Update()
    {
        var both = _old.Document is not null && _new.Document is not null;
        _go.IsEnabled = both && (_loading.Count == 0 || _running is not null);
        _go.Content = IsComparing ? "停止" : "找出差異";
        _swap.IsEnabled = _loading.Count == 0 && (_old.Document ?? _new.Document) is not null && _running is null;
        _previous.IsEnabled = _next.IsEnabled = _rows.Count > 0;
        if (_running is not null) return;
        _status.Text = !both ? "在左右兩邊各選一份 PDF。" : Unsaved();
        ToolTip.SetTip(_status, _status.Text);
    }

    private string Unsaved()
    {
        var unsaved = new[] { _old, _new }.Where(p => p.Path is { } path && _isUnsaved(path)).Select(p => SafeText.FileName(p.Path!)).ToList();
        return unsaved.Count > 0 ? $"{string.Join("、", unsaved)} 有還沒儲存的修改，這裡看到的是上次儲存的內容。" : "";
    }

    // Scrolling and zooming

    /// <summary>Remembers how the two stand now, so that they go on from here.</summary>
    private void Align()
    {
        if (_old.View is { } old && _new.View is { } @new) _ahead = @new.Position - old.Position;
    }

    private void Follow(ComparePane pane)
    {
        // A view also moves when the window changes its size, and only the one the user moves is followed.
        if (_following || pane != _leader || _old.View is not { } old || _new.View is not { } @new) return;
        if (_together.IsChecked != true)
        {
            Align();
            return;
        }
        _following = true;
        if (pane == _old) @new.ScrollToPosition(old.Position + _ahead);
        else old.ScrollToPosition(@new.Position - _ahead);
        _following = false;
    }

    private void Both(Action<PdfView> action)
    {
        if (_old.View is not { } old || _new.View is not { } @new)
        {
            if ((_old.View ?? _new.View) is { } only) action(only);
            return;
        }
        _following = true;
        action(old);
        action(@new);
        _following = false;
        Follow(_leader);
    }

    private void ZoomBy(double factor) => Both(v => v.SetZoom(v.Zoom * factor));
    private void Fit() => Both(v => v.SetFitWidth());

    // Differences

    /// <summary>Ends the comparison that runs, and takes its results away.</summary>
    private async Task StopAsync()
    {
        _running?.Cancel();
        await _comparing;
        Result = null;
        _rows.Clear();
        _side.IsVisible = false;
        _old.View?.SetDifferences(null, false);
        _new.View?.SetDifferences(null, true);
    }

    public async Task CompareAsync()
    {
        if (_loading.Count != 0 || _running is not null || _old.Document is null || _new.Document is null) return;
        await StopAsync();
        if (_old.Document is not { } old || _new.Document is not { } @new || _running is not null || _closed) return;
        using var stop = _running = new CancellationTokenSource();
        Update();
        _status.Text = "比對中…";
        var progress = new Progress<double>(p => { if (_running == stop) _status.Text = $"比對中 {p * 100:F0}%"; });
        ComparisonResult? result = null;
        string? problem = null;
        var work = Comparison.RunAsync(old, @new, progress, stop.Token);
        _comparing = work.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        try { result = await work; }
        catch (OperationCanceledException) { problem = "已停止比對。"; }
        catch (Exception e)
        {
            if (!_closed && !stop.IsCancellationRequested) ProblemLog.Report(ProblemStage.Compare, e);
            problem = $"沒有完成比對。{Problems.Explain(e)}";
        }
        finally { _running = null; }
        if (_closed) return;
        Update();
        // One of the files was changed for another one just as the comparison ended.
        if (stop.IsCancellationRequested) result = null;
        if (result is not null) Show(result);
        if (problem is not null) _status.Text = problem;
    }

    private void Show(ComparisonResult result)
    {
        Result = result;
        foreach (var d in result.Differences) _rows.Add(d);
        _old.View!.SetDifferences(result.Differences, false);
        _new.View!.SetDifferences(result.Differences, true);
        _summary.Text = Summarize(result);
        _remarks.Text = string.Join("\n", new[] { Unsaved(), Remark(result) }.Where(s => s.Length > 0));
        _remarks.IsVisible = _remarks.Text.Length > 0;
        _side.IsVisible = true;
        _previous.IsEnabled = _next.IsEnabled = _rows.Count > 0;
        if (_rows.Count > 0) _list.SelectedIndex = 0;
    }

    public static string Summarize(ComparisonResult result)
    {
        if (result.Differences.Count == 0) return "沒有找到差異";
        var counts = result.Differences.CountBy(d => d.Kind).OrderBy(c => c.Key).Select(c => $"{Look.NameOf(c.Key)} {c.Value}");
        return $"找到 {result.Differences.Count}{(result.More ? " 處以上" : " 處")}差異：{string.Join("、", counts)}";
    }

    /// <summary>What the comparison could not do, so that nobody takes silence for sameness.</summary>
    public static string Remark(ComparisonResult result)
    {
        var lines = new List<string>();
        if (result.More) lines.Add($"差異太多，只列出前 {result.Differences.Count} 處。");
        if (result.AsPictures) lines.Add("其中一份沒有文字（掃描檔），所以整份改用畫面比對。列印或掃描時縮放過的頁面，可能整頁都標成不同。");
        else
        {
            foreach (var (name, pages) in new[] { ("舊版", result.OldWithoutText), ("新版", result.NewWithoutText) })
                if (pages.Count > 0) lines.Add($"{name}有 {pages.Count} 頁沒有文字，這些頁改用畫面比對：第 {Pages(pages)} 頁。");
            if (result.HasText) lines.Add("有文字的頁面只比對文字，包括只有頁碼的掃描頁。圖片、字型、顏色、印章和標註不列入。全半形、空白和換行可能視為相同，重複的頁首頁尾只列一次。請另行核對被判為頁碼的數值及掃描區域。");
        }
        return string.Join("\n", lines);

        static string Pages(IReadOnlyList<int> pages)
        {
            const int most = 10;
            var list = PageRanges.Join(pages.Select(p => p + 1));
            return string.Join("、", list.Take(most)) + (list.Count > most ? "…" : "");
        }
    }

    internal static Control RowOf(Difference d)
    {
        var color = new ImmutableSolidColorBrush(Look.ColorOf(d.Kind));
        var where = (d.Old.Count > 0 && d.Kind != DifferenceKind.Added, d.New.Count > 0 && d.Kind != DifferenceKind.Removed) switch
        {
            (true, true) when d.Old[0].Page == d.New[0].Page => $"第 {d.Old[0].Page + 1} 頁",
            (true, true) => $"舊版第 {d.Old[0].Page + 1} 頁，新版第 {d.New[0].Page + 1} 頁",
            (true, false) => $"舊版第 {d.Old[0].Page + 1} 頁",
            (false, true) => $"新版第 {d.New[0].Page + 1} 頁",
            _ => d.Kind == DifferenceKind.Added ? "新版多 1 頁" : "新版少 1 頁",
        };
        if (d.IsEdge) where += "，頁首頁尾";
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children =
            {
                new Border { Background = color, CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 1), Child = new TextBlock { Text = Look.NameOf(d.Kind), Foreground = Brushes.White, FontSize = 11 } },
                new TextBlock { Text = where, Foreground = Look.QuietInk, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 5, TextTrimming = TextTrimming.CharacterEllipsis };
        if (d.IsTextPage && d.Old.Count == 0 && d.New.Count == 0)
            text.Text = d.Kind == DifferenceKind.Added
                ? "多頁的比對文字相同，無法確定新增的是哪一頁。"
                : "多頁的比對文字相同，無法確定刪除的是哪一頁。";
        else if (d.IsPicture || d.IsTextPage) text.Text = d.Kind switch { DifferenceKind.Added => "整頁是新增的", DifferenceKind.Removed => "整頁被刪除", _ => "畫面有不同" };
        else
        {
            text.Inlines = [];
            if (d.Kind is DifferenceKind.Removed or DifferenceKind.Changed) text.Inlines.Add(new Run(Shown(d.OldText)) { TextDecorations = TextDecorations.Strikethrough, Foreground = new ImmutableSolidColorBrush(Look.ColorOf(DifferenceKind.Removed)) });
            if (d.Kind == DifferenceKind.Changed) text.Inlines.Add(new Run("  →  ") { Foreground = Look.QuietInk });
            if (d.Kind != DifferenceKind.Removed) text.Inlines.Add(new Run(Shown(d.NewText)) { Foreground = d.Kind == DifferenceKind.Moved ? Look.Ink : new ImmutableSolidColorBrush(Look.ColorOf(DifferenceKind.Added)) });
        }
        return new StackPanel { Spacing = 3, Margin = new Thickness(-4, 0, -4, 0), Children = { head, text } };

        static string Shown(string text)
        {
            var line = SafeText.Line(text);
            return line.Length <= MostShownText ? line : string.Concat(line.AsSpan(0, char.IsHighSurrogate(line[MostShownText - 1]) ? MostShownText - 1 : MostShownText), "…");
        }
    }

    /// <summary>Shows a difference on both sides. From then on they scroll together from there.</summary>
    private void Go(Difference d)
    {
        _following = true;
        foreach (var (view, places) in new[] { (_old.View, d.Old), (_new.View, d.New) })
        {
            view?.ChooseDifference(d);
            if (places.Count > 0) view?.ShowPlace(places[0]);
        }
        _following = false;
        Align();
        _status.Text = $"第 {_rows.IndexOf(d) + 1} 處，共 {_rows.Count} 處";
    }

    public void Step(int by)
    {
        if (_rows.Count == 0) return;
        var next = ((_list.SelectedIndex + by) % _rows.Count + _rows.Count) % _rows.Count;
        if (next == _list.SelectedIndex) Go(_rows[next]);
        else _list.SelectedIndex = next;
        _list.ScrollIntoView(_list.SelectedIndex);
    }

    // Keys

    private async Task CopyAsync()
    {
        if (_leader is not { Document: { } document, View.Selection: { } selection } || Clipboard is not { } clipboard) return;
        if (!document.CanCopyText)
        {
            _status.Text = "這份 PDF 不允許複製文字。";
            return;
        }
        try
        {
            await clipboard.SetTextAsync(await document.GetTextAsync(selection));
            _status.Text = "已複製文字。";
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!_closed) _status.Text = $"未能複製文字。{Problems.Explain(e)}";
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        const KeyModifiers control = KeyModifiers.Control;
        var view = _leader.View;
        var page = Math.Max(100, (view?.Bounds.Height ?? 0) - 60);
        Action? action = (e.KeyModifiers, e.Key) switch
        {
            (KeyModifiers.None, Key.F3) => () => Step(1),
            (KeyModifiers.Shift, Key.F3) => () => Step(-1),
            (control, Key.OemPlus or Key.Add) => () => ZoomBy(1.25),
            (control, Key.OemMinus or Key.Subtract) => () => ZoomBy(1 / 1.25),
            (control, Key.D0 or Key.NumPad0) => Fit,
            (control, Key.W) => Close,
            (control, Key.C) => () => _ = CopyAsync(),
            // The list and the buttons keep their own keys.
            _ when view?.IsFocused != true => null,
            (KeyModifiers.None, Key.PageDown or Key.Space) => () => view.ScrollBy(0, page),
            (KeyModifiers.None, Key.PageUp) or (KeyModifiers.Shift, Key.Space) => () => view.ScrollBy(0, -page),
            (KeyModifiers.None, Key.Down) => () => view.ScrollBy(0, 60),
            (KeyModifiers.None, Key.Up) => () => view.ScrollBy(0, -60),
            (KeyModifiers.None, Key.Left) => () => view.ScrollBy(-60, 0),
            (KeyModifiers.None, Key.Right) => () => view.ScrollBy(60, 0),
            (KeyModifiers.None, Key.Home) => () => view.GoToPage(0),
            (KeyModifiers.None, Key.End) => () => view.ScrollBy(0, double.MaxValue / 4),
            _ => null,
        };
        if (action is null) return;
        action();
        e.Handled = true;
    }
}
