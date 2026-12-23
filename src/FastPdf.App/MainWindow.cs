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
    private sealed record Tab(PdfDocument Document, PdfView View, TabHeader Header);

    private readonly StartOptions _options;
    private readonly List<Tab> _tabs = [];
    private readonly HashSet<string> _opening = new(StringComparer.OrdinalIgnoreCase);
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ScrollViewer _stripScroll;
    private readonly Decorator _host = new();
    private readonly ScrollBar _vertical = new() { Orientation = Orientation.Vertical, AllowAutoHide = false };
    private readonly ScrollBar _horizontal = new() { Orientation = Orientation.Horizontal, AllowAutoHide = false };
    private readonly List<TextBlock> _labels = [];
    private readonly TextBlock _pageCount = Look.Label(), _zoomLabel = Look.Label(), _status = Look.Label();
    private readonly TextBox _page = new()
    {
        Width = 52, MinHeight = 28, Padding = new Thickness(6, 3), HorizontalContentAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly ToggleButton _highlight = new() { Classes = { "bar" } };
    private readonly Button _print, _save, _cancelPrint;
    private readonly StackPanel _viewTools;
    private readonly Border _notice;
    private readonly Control _empty;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private Tab? _current;
    private bool _syncing;
    private bool _closeConfirmed;
    private bool _startupLogged;
    private CancellationTokenSource? _printing;

    public MainWindow(StartOptions options)
    {
        _options = options;
        Title = "FastPdf 試作版";
        var (width, height) = (options.Settings?.WindowWidth ?? 1100, options.Settings?.WindowHeight ?? 850);
        if (Screens.Primary is { } screen)
        {
            // Leave room for the title bar. The last size may come from a larger screen.
            width = Math.Min(width, screen.WorkingArea.Width / screen.Scaling - 16);
            height = Math.Min(height, screen.WorkingArea.Height / screen.Scaling - 40);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        Width = width;
        Height = height;
        if (options.Settings?.Maximized == true) WindowState = WindowState.Maximized;
        MinWidth = 480;
        MinHeight = 320;

        _print = BarButton("列印", Look.PrintIcon, "列印（Ctrl+P）", PrintAsync);
        _save = BarButton("另存新檔", Look.SaveIcon, "另存新檔（Ctrl+S）", SaveCopyAsync);
        _highlight.Content = Face("螢光筆", Look.MarkerIcon);
        Describe(_highlight, "螢光筆", "開啟後，用滑鼠拖過文字就會標記");
        _cancelPrint = BarButton("取消列印", null, "停止送出其餘頁面", () => { _printing?.Cancel(); return Task.CompletedTask; });
        _cancelPrint.IsVisible = false;

        Describe(_page, "頁碼", "輸入頁碼後按 Enter 跳頁");
        _page.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (int.TryParse(_page.Text, out var number)) _current?.View.GoToPage(number - 1);
            _current?.View.Focus();
            SyncBars();
            e.Handled = true;
        };
        _page.LostFocus += (_, _) => SyncBars();
        _zoomLabel.MinWidth = 40;
        _zoomLabel.TextAlignment = TextAlignment.Center;
        _viewTools = Row(_page, _pageCount, Space(),
            BarButton(null, Look.MinusIcon, "縮小（Ctrl+-）", () => ZoomBy(1 / 1.25)), _zoomLabel,
            BarButton(null, Look.PlusIcon, "放大（Ctrl++）", () => ZoomBy(1.25)),
            BarButton(null, Look.FitIcon, "符合寬度（Ctrl+0）", () => { _current?.View.SetFitWidth(); return Task.CompletedTask; }));

        var more = new Button { Classes = { "bar" }, Content = Look.Icon(Look.MoreIcon) };
        Describe(more, "更多", "測試與時間紀錄");
        more.Flyout = new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            Items = { MenuEntry("捲動測試（10 秒）", ScrollTestAsync), MenuEntry("時間紀錄", ShowLogAsync) },
        };

        // The left and right groups share the leftover width equally, which keeps the page tools in the middle.
        var bar = new Grid { ColumnDefinitions = new("*,Auto,*"), Background = Look.Bar, Height = 44 };
        var left = Row(BarButton("開啟", Look.OpenIcon, "開啟 PDF（Ctrl+O）", PickFilesAsync), _save, _print);
        var right = Row(_highlight, more);
        left.Margin = right.Margin = new Thickness(6, 0);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(_viewTools, 1);
        Grid.SetColumn(right, 2);
        bar.Children.AddRange([left, _viewTools, right]);

        _stripScroll = new ScrollViewer
        {
            Content = _strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(6, 5, 6, 0),
        };
        _stripScroll.PointerWheelChanged += (_, e) =>
        {
            _stripScroll.Offset += new Vector(-e.Delta.Y * 80, 0);
            e.Handled = true;
        };

        _notice = new Border
        {
            Background = Look.Bar, BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 4), MinHeight = 38, Margin = new Thickness(0, 0, 0, 18), IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Child = Row(_status, _cancelPrint),
        };
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); _notice.IsVisible = _printing is not null; };
        _empty = EmptyScreen();

        var body = new Grid { RowDefinitions = new("*,Auto"), ColumnDefinitions = new("*,Auto"), Background = Look.Desk };
        Grid.SetColumn(_vertical, 1);
        Grid.SetRow(_horizontal, 1);
        body.Children.AddRange([_empty, _host, _vertical, _horizontal, _notice]);

        var root = new DockPanel();
        var tabs = new Border { Background = Look.Chrome, Child = _stripScroll, MinHeight = 39 };
        DockPanel.SetDock(tabs, Dock.Top);
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.AddRange([tabs, bar, body]);
        Content = root;

        _vertical.ValueChanged += (_, _) => ScrollFromBars();
        _horizontal.ValueChanged += (_, _) => ScrollFromBars();
        SizeChanged += (_, e) => { foreach (var label in _labels) label.IsVisible = e.NewSize.Width >= 780; };
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, (_, e) => OpenFiles(PathsOf(e.DataTransfer.TryGetFiles())));
        AddHandler(KeyDownEvent, OnShortcut, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Show(null);

        Opened += (_, _) =>
        {
            Timing.Stage("window open");
            Dispatcher.UIThread.Post(() => Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://FastPdf/Assets/fastpdf.ico"))),
                DispatcherPriority.Background);
            if (_options.SelfTestFolder is { } folder) _ = SelfTest.RunAsync(this, folder, _options.Files);
        };
        if (options.FirstDocument is { } first)
        {
            _ = OpenAsync(options.Files[0], first, fromStart: true);
            if (options.SelfTestFolder is null) OpenFiles(options.Files.Skip(1));
        }
    }

    // Building blocks of the window

    private static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        row.Children.AddRange(children);
        return row;
    }

    private static Control Space() => new Border { Width = 14 };

    private static void Describe(Control control, string name, string tip)
    {
        Avalonia.Automation.AutomationProperties.SetName(control, name);
        ToolTip.SetTip(control, tip);
    }

    private Control Face(string? text, string icon)
    {
        if (text is null) return Look.Face(icon, null);
        var label = Look.Label(text);
        _labels.Add(label);
        return Look.Face(icon, label);
    }

    private Button BarButton(string? text, string? icon, string tip, Func<Task> action)
    {
        var button = new Button { Classes = { "bar" }, Content = icon is null ? text : Face(text, icon) };
        Describe(button, text ?? tip, tip);
        button.Click += (_, _) => _ = RunSafely(action);
        return button;
    }

    private MenuItem MenuEntry(string text, Func<Task> action)
    {
        var item = new MenuItem { Header = text };
        item.Click += (_, _) => _ = RunSafely(action);
        return item;
    }

    private Control EmptyScreen()
    {
        var open = new Button
        {
            Classes = { "primary" }, Content = "開啟 PDF", FontSize = 16, Padding = new Thickness(26, 10),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        open.Click += (_, _) => _ = RunSafely(PickFilesAsync);
        return new StackPanel
        {
            Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                open,
                new TextBlock { Text = "也可以把檔案直接拖進這個視窗", Foreground = Look.QuietInk, HorizontalAlignment = HorizontalAlignment.Center },
            },
        };
    }

    /// <summary>Shows a short message over the page. It goes away by itself unless something is printing.</summary>
    private void Notify(string text)
    {
        _status.Text = text;
        _notice.IsVisible = true;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    public PdfView? CurrentView => _current?.View;
    public PdfDocument? CurrentDocument => _current?.Document;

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
            Show(open);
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
            if (fromStart) Timing.Stage("document open");
            // The first page is nearly ready by now. A page that takes long must not hold back the window.
            if (fromStart && _options.FirstPage is { } drawing) await Task.WhenAny(drawing, Task.Delay(300));
            var early = _options.FirstPage is { IsCompletedSuccessfully: true, Result: { } page } && page.Document == document ? page : null;
            AddTab(document, early, clock, fromStart && password is null);
        }
        catch (PdfOpenException e)
        {
            if (!IsVisible) await WaitUntilShown();
            await Dialogs.ShowAsync(this, "無法開啟", $"{SafeText.FileName(path)}\n\n{Explain(e)}");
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

    private void AddTab(PdfDocument document, EarlyPage? early, Stopwatch clock, bool fromStart)
    {
        var view = new PdfView(document, early);
        var tab = new Tab(document, view, new TabHeader(document.FilePath));
        UpdateTitle(tab);
        tab.Header.Selected += () => Show(tab);
        tab.Header.CloseRequested += () => _ = RunSafely(() => CloseTabAsync(tab));
        view.ViewChanged += () => { if (_current == tab) SyncBars(); };
        view.TextSelected += range => { if (_highlight.IsChecked == true && document.CanAnnotate) _ = RunSafely(() => HighlightAsync(tab, range)); };
        view.FirstPageShown += () =>
        {
            var ms = fromStart && !_startupLogged ? Timing.SinceProcessStart : clock.Elapsed.TotalMilliseconds;
            var what = fromStart && !_startupLogged ? "start to first page" : "open to first page";
            if (fromStart) _startupLogged = true;
            LastFirstPageMs = ms;
            Timing.Log($"{what} {ms:F0} ms ({document.PageCount} pages, {document.Source.Length / 1048576.0:F1} MB)");
            if (Timing.TakeStages() is { Length: > 0 } stages) Timing.Log($"start-up stages (ms): {stages}");
        };
        LastFirstPageMs = null;
        _tabs.Add(tab);
        _strip.Children.Add(tab.Header);
        Show(tab);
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
        tab.Header.Text = (tab.Document.IsModified ? "● " : "") + SafeText.FileName(tab.Document.FilePath);

    private void Show(Tab? tab)
    {
        _current = tab;
        _host.Child = tab?.View;
        _empty.IsVisible = tab is null;
        _viewTools.IsVisible = tab is not null;
        foreach (var t in _tabs) t.Header.IsSelected = t == tab;
        _vertical.IsVisible = _horizontal.IsVisible = tab is not null;
        _save.IsEnabled = tab is not null;
        _print.IsEnabled = tab is not null && tab.Document.CanPrint && OperatingSystem.IsWindows() && _printing is null;
        _highlight.IsEnabled = tab is not null && tab.Document.CanAnnotate;
        SyncBars();
        tab?.Header.BringIntoView();
        tab?.View.Focus();
    }

    private async Task CloseTabAsync(Tab tab)
    {
        if (!_tabs.Contains(tab)) return;
        if (tab.Document.IsModified && !await ConfirmDiscardAsync(SafeText.FileName(tab.Document.FilePath))) return;
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;
        _tabs.RemoveAt(index);
        _strip.Children.RemoveAt(index);
        if (_current == tab) Show(_tabs.Count > 0 ? _tabs[Math.Min(index, _tabs.Count - 1)] : null);
        await tab.Document.CloseAsync();
    }

    private Task<bool> ConfirmDiscardAsync(string name) =>
        Dialogs.ConfirmAsync(this, "尚未儲存", $"{name} 有還沒存檔的螢光筆標記，關閉後會消失。", "不儲存並關閉", "返回");

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        SaveSettings();
        if (_closeConfirmed || _options.SelfTestFolder is not null) return;
        var unsaved = _tabs.Where(t => t.Document.IsModified).Select(t => SafeText.FileName(t.Document.FilePath)).ToArray();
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

    private void SaveSettings()
    {
        var maximized = WindowState == WindowState.Maximized;
        if (_current is not { View.Bounds.Width: > 100 } tab || WindowState == WindowState.Minimized) return;
        var size = maximized && _options.Settings is { } old ? new Size(old.WindowWidth, old.WindowHeight) : ClientSize;
        new ViewSettings(size.Width, size.Height, maximized, tab.View.Bounds.Width, RenderScaling).Save();
    }

    // Scroll bars, zoom and keyboard

    private void SyncBars()
    {
        if (_current is not { View: var view } tab)
        {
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
        if (!_page.IsFocused) _page.Text = $"{view.CurrentPage + 1}";
        _pageCount.Text = $" / {tab.Document.PageCount} 頁";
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
        var typing = _page.IsFocused && e.KeyModifiers == KeyModifiers.None;
        if (typing) return;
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
        Show(_tabs[(_tabs.IndexOf(_current!) + step + _tabs.Count) % _tabs.Count]);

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
        Notify("已另存新檔，內容檢查無誤");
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
        Notify($"列印中 0 / {total}");
        try
        {
            var progress = new Progress<int>(n => { if (_printing is not null) Notify($"列印中 {n} / {total}"); });
            await Task.Run(() => Printing.PrintAsync(document, target, outputFile, progress, stop.Token));
            Timing.Log($"print {total} pages {clock.ElapsedMilliseconds} ms");
            _printing = null;
            Notify($"已送出列印（{total} 頁）");
        }
        catch
        {
            _printing = null;
            Notify("列印未完成");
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
        Notify("捲動測試中，請先不要操作");
        var r = await MeasureScrollAsync(tab.View, 10);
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
