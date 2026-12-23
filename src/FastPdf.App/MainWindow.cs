using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

internal sealed class MainWindow : Window
{
    private sealed record Tab(PdfDocument Document, PdfView View, TabStripItem Header, TextBlock Title);

    private readonly StartOptions _options;
    private readonly List<Tab> _tabs = [];
    private readonly HashSet<string> _opening = new(StringComparer.OrdinalIgnoreCase);
    private readonly TabStrip _strip = new() { MinHeight = 32 };
    private readonly Decorator _host = new();
    private readonly ScrollBar _vertical = new() { Orientation = Orientation.Vertical, AllowAutoHide = false };
    private readonly ScrollBar _horizontal = new() { Orientation = Orientation.Horizontal, AllowAutoHide = false };
    private readonly TextBlock _pageLabel = Label(), _zoomLabel = Label(), _status = Label();
    private readonly ToggleButton _highlight = new() { Content = "螢光筆" };
    private readonly Button _print, _save, _cancelPrint;
    private readonly TextBlock _hint = new()
    {
        Text = "把 PDF 拖到這裡，或按「開啟」", Foreground = Brushes.Gray, FontSize = 18,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    private Tab? _current;
    private bool _syncing;
    private bool _closeConfirmed;
    private bool _startupLogged;
    private CancellationTokenSource? _printing;

    public MainWindow(StartOptions options)
    {
        _options = options;
        Title = "FastPdf 試作版";
        Width = 1100;
        Height = 850;
        MinWidth = 480;
        MinHeight = 320;

        _print = Button("列印", PrintAsync);
        _save = Button("另存新檔", SaveCopyAsync);
        _cancelPrint = Button("取消列印", () => { _printing?.Cancel(); return Task.CompletedTask; });
        _cancelPrint.IsVisible = false;
        var bar = new WrapPanel { Margin = new Thickness(6, 4) };
        foreach (var control in new Control[]
                 {
                     Button("開啟", PickFilesAsync), _save, _print, _cancelPrint, _highlight,
                     Button("－", () => ZoomBy(1 / 1.25)), _zoomLabel, Button("＋", () => ZoomBy(1.25)),
                     Button("符合寬度", () => { _current?.View.SetFitWidth(); return Task.CompletedTask; }),
                     _pageLabel, Button("捲動測試", ScrollTestAsync), Button("時間紀錄", ShowLogAsync), _status,
                 })
        {
            control.Margin = new Thickness(2);
            control.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(control);
        }

        var body = new Grid { RowDefinitions = new("*,Auto"), ColumnDefinitions = new("*,Auto") };
        Grid.SetColumn(_vertical, 1);
        Grid.SetRow(_horizontal, 1);
        body.Children.AddRange([_hint, _host, _vertical, _horizontal]);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_strip, Dock.Top);
        root.Children.AddRange([_strip, bar, body]);
        Content = root;

        _strip.SelectionChanged += (_, _) => Show(_tabs.Find(t => ReferenceEquals(t.Header, _strip.SelectedItem)));
        _vertical.ValueChanged += (_, _) => ScrollFromBars();
        _horizontal.ValueChanged += (_, _) => ScrollFromBars();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, (_, e) => OpenFiles(PathsOf(e.DataTransfer.TryGetFiles())));
        AddHandler(KeyDownEvent, OnShortcut, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Show(null);

        Opened += (_, _) =>
        {
            Timing.Log($"window shown {Timing.SinceProcessStart:F0} ms after start");
            if (_options.SelfTestFolder is { } folder) _ = SelfTest.RunAsync(this, folder, _options.Files);
        };
        if (options.FirstDocument is { } first)
        {
            _ = OpenAsync(options.Files[0], first, fromStart: true);
            if (options.SelfTestFolder is null) OpenFiles(options.Files.Skip(1));
        }
    }

    public PdfView? CurrentView => _current?.View;
    public PdfDocument? CurrentDocument => _current?.Document;

    private static TextBlock Label() => new() { Padding = new Thickness(6, 0) };

    private Button Button(string text, Func<Task> action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => _ = RunSafely(action);
        return button;
    }

    /// <summary>Shows any error to the user, so that a failed action never ends the program or stays silent.</summary>
    private async Task RunSafely(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Timing.Log($"error: {e.GetType().Name}");
            await Dialogs.ShowAsync(this, "無法完成", e.InnerException is null ? e.Message : $"{e.Message}\n{e.InnerException.Message}");
        }
    }

    // Opening and tabs

    private static IEnumerable<string> PathsOf(IEnumerable<IStorageItem>? items) =>
        items?.Select(i => i.TryGetLocalPath()).OfType<string>() ?? [];

    private async Task PickFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true, FileTypeFilter = [new FilePickerFileType("PDF") { Patterns = ["*.pdf"] }],
        });
        OpenFiles(PathsOf(files));
    }

    private void OpenFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths) _ = OpenAsync(Path.GetFullPath(path), null, fromStart: false);
    }

    public void OpenFromOtherInstance(string[] paths) => Dispatcher.UIThread.Post(() =>
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        OpenFiles(paths);
    });

    public Task OpenAsync(string path) => OpenAsync(path, null, fromStart: false);

    private async Task OpenAsync(string path, Task<PdfDocument>? loading, bool fromStart)
    {
        if (_tabs.Find(t => string.Equals(t.Document.FilePath, path, StringComparison.OrdinalIgnoreCase)) is { } open)
        {
            _strip.SelectedItem = open.Header;
            return;
        }
        if (!_opening.Add(path)) return;
        var clock = Stopwatch.StartNew();
        try
        {
            PdfDocument document;
            string? password = null;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    document = await (loading ?? PdfDocument.OpenAsync(path, password));
                    break;
                }
                catch (PdfOpenException e) when (e.Error == OpenError.Password)
                {
                    loading = null;
                    if (!IsVisible) await WaitUntilShown();
                    password = await Dialogs.AskPasswordAsync(this, attempt > 0);
                    if (password is null) return;
                    clock.Restart();
                }
            }
            AddTab(document, clock, fromStart && password is null);
        }
        catch (PdfOpenException e)
        {
            if (!IsVisible) await WaitUntilShown();
            await Dialogs.ShowAsync(this, "無法開啟", $"{Path.GetFileName(path)}\n\n{Explain(e)}");
        }
        finally
        {
            _opening.Remove(path);
        }
    }

    private Task WaitUntilShown()
    {
        var shown = new TaskCompletionSource();
        Opened += (_, _) => shown.TrySetResult();
        return shown.Task;
    }

    private static string Explain(PdfOpenException e) => e.Error switch
    {
        OpenError.File => $"檔案讀不到。{e.InnerException?.Message}",
        OpenError.Format => "檔案不是 PDF，或內容已損壞。",
        OpenError.Security => "這份 PDF 使用不支援的加密方式。",
        OpenError.TooLarge => "檔案超過 4 GB，不支援。",
        _ => "原因不明。",
    };

    private void AddTab(PdfDocument document, Stopwatch clock, bool fromStart)
    {
        var view = new PdfView(document);
        var title = new TextBlock { MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var close = new Button { Content = "✕", Padding = new Thickness(5, 1), Background = Brushes.Transparent, FontSize = 11 };
        var header = new TabStripItem
        {
            FontSize = 13, MinHeight = 32, Padding = new Thickness(10, 2),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { title, close } },
        };
        ToolTip.SetTip(header, document.FilePath);
        var tab = new Tab(document, view, header, title);
        UpdateTitle(tab);
        close.Click += (_, _) => _ = RunSafely(() => CloseTabAsync(tab));
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(header).Properties.IsMiddleButtonPressed) _ = RunSafely(() => CloseTabAsync(tab));
        };
        view.ViewChanged += () => { if (_current == tab) SyncBars(); };
        view.TextSelected += range => { if (_highlight.IsChecked == true) _ = RunSafely(() => HighlightAsync(tab, range)); };
        view.FirstPageShown += () =>
        {
            var ms = fromStart && !_startupLogged ? Timing.SinceProcessStart : clock.Elapsed.TotalMilliseconds;
            var what = fromStart && !_startupLogged ? "start to first page" : "open to first page";
            if (fromStart) _startupLogged = true;
            LastFirstPageMs = ms;
            Timing.Log($"{what} {ms:F0} ms ({document.PageCount} pages, {document.Source.Length / 1048576.0:F1} MB)");
            _status.Text = $"首頁 {ms / 1000:F2} 秒";
        };
        LastFirstPageMs = null;
        _tabs.Add(tab);
        _strip.Items.Add(header);
        _strip.SelectedItem = header;
        _ = LoadSizes(tab);
    }

    /// <summary>Time of the most recent first page, for the self-test.</summary>
    public double? LastFirstPageMs { get; private set; }

    private static async Task LoadSizes(Tab tab)
    {
        try
        {
            if (await tab.Document.LoadPageSizesAsync()) tab.View.PageSizesChanged();
        }
        catch (OperationCanceledException)
        {
            // The tab was closed.
        }
    }

    private static void UpdateTitle(Tab tab) =>
        tab.Title.Text = (tab.Document.IsModified ? "● " : "") + Path.GetFileName(tab.Document.FilePath);

    private void Show(Tab? tab)
    {
        _current = tab;
        _host.Child = tab?.View;
        _hint.IsVisible = tab is null;
        _vertical.IsVisible = _horizontal.IsVisible = tab is not null;
        _save.IsEnabled = tab is not null;
        _print.IsEnabled = tab is not null && tab.Document.CanPrint && OperatingSystem.IsWindows() && _printing is null;
        _highlight.IsEnabled = tab is not null && tab.Document.CanAnnotate;
        SyncBars();
        tab?.View.Focus();
    }

    private async Task CloseTabAsync(Tab tab)
    {
        if (!_tabs.Contains(tab)) return;
        if (tab.Document.IsModified && !await ConfirmDiscardAsync(Path.GetFileName(tab.Document.FilePath))) return;
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;
        _tabs.RemoveAt(index);
        _strip.Items.RemoveAt(index);
        if (_current == tab) _strip.SelectedItem = _tabs.Count > 0 ? _tabs[Math.Min(index, _tabs.Count - 1)].Header : null;
        if (_tabs.Count == 0) Show(null);
        await tab.Document.CloseAsync();
    }

    private Task<bool> ConfirmDiscardAsync(string name) =>
        Dialogs.ConfirmAsync(this, "尚未儲存", $"{name} 有還沒存檔的螢光筆標記，關閉後會消失。", "不儲存並關閉", "返回");

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || _options.SelfTestFolder is not null) return;
        var unsaved = _tabs.Where(t => t.Document.IsModified).Select(t => Path.GetFileName(t.Document.FilePath)).ToArray();
        if (unsaved.Length == 0 && _printing is null) return;
        e.Cancel = true;
        _ = RunSafely(async () =>
        {
            if (_printing is not null)
            {
                await Dialogs.ShowAsync(this, "正在列印", "列印還沒完成，請等列印結束或先按「取消列印」。");
                return;
            }
            if (!await ConfirmDiscardAsync(string.Join("、", unsaved))) return;
            _closeConfirmed = true;
            Close();
        });
    }

    // Scroll bars, zoom and keyboard

    private void SyncBars()
    {
        if (_current is not { View: var view } tab)
        {
            _pageLabel.Text = _zoomLabel.Text = "";
            return;
        }
        _syncing = true;
        _vertical.Maximum = Math.Max(0, view.Content.Height - view.Bounds.Height);
        _vertical.ViewportSize = _vertical.LargeChange = Math.Max(1, view.Bounds.Height);
        _vertical.SmallChange = 60;
        _vertical.Value = view.Offset.Y;
        _horizontal.Maximum = Math.Max(0, view.Content.Width - view.Bounds.Width);
        _horizontal.ViewportSize = _horizontal.LargeChange = Math.Max(1, view.Bounds.Width);
        _horizontal.Value = view.Offset.X;
        // The bar keeps its place when it is not needed, so that "fit width" cannot switch back and forth.
        _horizontal.IsEnabled = _horizontal.Maximum > 0.5;
        _syncing = false;
        _pageLabel.Text = $"第 {view.CurrentPage + 1} / {tab.Document.PageCount} 頁";
        _zoomLabel.Text = $"{view.Zoom * 100:F0}%";
    }

    private void ScrollFromBars()
    {
        if (!_syncing) _current?.View.ScrollTo(new Vector(_horizontal.Value, _vertical.Value));
    }

    private Task ZoomBy(double factor)
    {
        if (_current is { View: var view }) view.SetZoom(view.Zoom * factor);
        return Task.CompletedTask;
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        var view = _current?.View;
        var page = Math.Max(100, (view?.Bounds.Height ?? 0) - 60);
        Action? action = (e.KeyModifiers, e.Key) switch
        {
            (KeyModifiers.Control, Key.O) => () => _ = RunSafely(PickFilesAsync),
            (KeyModifiers.Control, Key.S) when _save.IsEnabled => () => _ = RunSafely(SaveCopyAsync),
            (KeyModifiers.Control, Key.P) when _print.IsEnabled => () => _ = RunSafely(PrintAsync),
            (KeyModifiers.Control, Key.W) when _current is { } tab => () => _ = RunSafely(() => CloseTabAsync(tab)),
            (KeyModifiers.Control, Key.Tab) when _tabs.Count > 1 => () => MoveTab(1),
            (KeyModifiers.Control | KeyModifiers.Shift, Key.Tab) when _tabs.Count > 1 => () => MoveTab(-1),
            (KeyModifiers.Control, Key.OemPlus or Key.Add) => () => ZoomBy(1.25),
            (KeyModifiers.Control, Key.OemMinus or Key.Subtract) => () => ZoomBy(1 / 1.25),
            (KeyModifiers.Control, Key.D0 or Key.NumPad0) => () => view?.SetFitWidth(),
            (KeyModifiers.None, Key.PageDown) => () => view?.ScrollBy(0, page),
            (KeyModifiers.None, Key.PageUp) => () => view?.ScrollBy(0, -page),
            (KeyModifiers.None, Key.Down) => () => view?.ScrollBy(0, 60),
            (KeyModifiers.None, Key.Up) => () => view?.ScrollBy(0, -60),
            (KeyModifiers.None, Key.Left) => () => view?.ScrollBy(-60, 0),
            (KeyModifiers.None, Key.Right) => () => view?.ScrollBy(60, 0),
            (KeyModifiers.None, Key.Home) => () => view?.GoToPage(0),
            (KeyModifiers.None, Key.End) => () => view?.ScrollBy(0, double.MaxValue / 4),
            _ => null,
        };
        if (action is null) return;
        action();
        e.Handled = true;
    }

    private void MoveTab(int step) =>
        _strip.SelectedIndex = (_strip.SelectedIndex + step + _tabs.Count) % _tabs.Count;

    // Highlight, save, print and measure

    private async Task HighlightAsync(Tab tab, TextRange range)
    {
        await tab.Document.AddHighlightAsync(range, (255, 225, 60), Environment.UserName);
        tab.View.ClearSelection();
        tab.View.PageChanged(range.Page);
        UpdateTitle(tab);
    }

    private async Task SaveCopyAsync()
    {
        if (_current is not { } tab) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(tab.Document.FilePath) + "-標記",
            DefaultExtension = "pdf", ShowOverwritePrompt = false,
            FileTypeChoices = [new FilePickerFileType("PDF") { Patterns = ["*.pdf"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        if (File.Exists(path))
        {
            await Dialogs.ShowAsync(this, "請換一個檔名", "試作版不會覆蓋任何既有檔案。");
            return;
        }
        if (tab.Document.IsSigned && !await Dialogs.ConfirmAsync(this, "這份文件有數位簽章",
                "另存的新檔案，簽章會失效。原檔不受影響。", "仍要另存", "返回")) return;
        await tab.Document.SaveCopyAsync(path);
        UpdateTitle(tab);
        _status.Text = "已另存並檢查完成";
    }

    private async Task PrintAsync()
    {
        if (_current is not { Document: var document } || _printing is not null || !OperatingSystem.IsWindows()) return;
        var target = Printing.AskUser(TryGetPlatformHandle()?.Handle ?? 0, document.PageCount);
        if (target is null) return;
        await PrintAsync(document, target, null);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task PrintAsync(PdfDocument document, PrintTarget target, string? outputFile)
    {
        using var stop = _printing = new CancellationTokenSource();
        var total = target.LastPage - target.FirstPage + 1;
        var clock = Stopwatch.StartNew();
        _cancelPrint.IsVisible = true;
        _print.IsEnabled = false;
        _status.Text = $"列印中 0 / {total}";
        try
        {
            var progress = new Progress<int>(n => { if (_printing is not null) _status.Text = $"列印中 {n} / {total}"; });
            await Task.Run(() => Printing.PrintAsync(document, target, outputFile, progress, stop.Token));
            Timing.Log($"print {total} pages {clock.ElapsedMilliseconds} ms");
            _printing = null;
            _status.Text = $"已送出列印（{total} 頁）";
        }
        catch
        {
            _printing = null;
            _status.Text = "列印未完成";
            throw;
        }
        finally
        {
            _cancelPrint.IsVisible = false;
            _print.IsEnabled = _current?.Document.CanPrint == true;
        }
    }

    private async Task ScrollTestAsync()
    {
        if (_current is not { } tab) return;
        _status.Text = "捲動測試中，請勿操作";
        var r = await MeasureScrollAsync(tab.View, 10);
        _status.Text = "";
        await Dialogs.ShowAsync(this, "捲動測試結果",
            $"最長停頓：{r.LongestGapMs:F0} 毫秒（目標 100 以下）\n超過 100 毫秒的次數：{r.GapsOver100Ms}\n" +
            $"每秒畫面數：{r.Frames / r.Seconds:F0}\n頁面還沒畫好的比例：{r.BlankPercent:F1}%");
    }

    public static async Task<ScrollResult> MeasureScrollAsync(PdfView view, int seconds)
    {
        var r = await view.MeasureScrollAsync(TimeSpan.FromSeconds(seconds), 2500);
        Timing.Log($"scroll longest gap {r.LongestGapMs:F0} ms, over 100 ms {r.GapsOver100Ms}, {r.Frames / r.Seconds:F0} frames/s, blank {r.BlankPercent:F1}%");
        return r;
    }

    private async Task ShowLogAsync()
    {
        var lines = File.Exists(Timing.LogPath) ? await File.ReadAllLinesAsync(Timing.LogPath) : [];
        await Dialogs.ShowAsync(this, "時間紀錄", $"{string.Join('\n', lines.TakeLast(15))}\n\n檔案位置：{Timing.LogPath}");
    }
}
