using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>The program's window. This part builds it; the other parts handle tabs and commands.</summary>
internal sealed partial class MainWindow : Window
{
    private const double LabelsFrom = 1230, AllLabelsFrom = 1330, ZoomButtonsFrom = 1040, FitButtonFrom = 960;

    private readonly StartOptions _options;
    private readonly AppState _state;
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ScrollViewer _stripScroll;
    private readonly Decorator _host = new(), _side = new();
    private readonly Grid _body;
    private readonly ScrollBar _vertical = new() { Orientation = Orientation.Vertical, AllowAutoHide = false };
    private readonly ScrollBar _horizontal = new() { Orientation = Orientation.Horizontal, AllowAutoHide = false };
    private readonly List<TextBlock> _labels = [];
    private readonly TextBlock _pageCount = Look.Label(), _zoomLabel = Look.Label(), _status = Look.Label();
    private readonly TextBox _page = new()
    {
        Width = 52, MinHeight = 28, Padding = new Thickness(6, 3), HorizontalContentAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Dictionary<AnnotationKind, ToggleButton> _tools = [];
    private readonly ToggleButton _panelButton;
    private readonly Button _print, _save, _undo, _redo, _colorButton, _pageTools, _edit, _word, _search, _cancelWork;
    private readonly Border _colorDot = new() { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), BorderBrush = Look.PageEdge, BorderThickness = new Thickness(1) };
    private readonly StackPanel _viewTools;
    private readonly Border _notice;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _syncing;

    public MainWindow(StartOptions options, AppState state)
    {
        _options = options;
        _state = state;
        Title = "FastPdf";
        Qpdf.Shared = QpdfTool;
        FastPdf.Ocr.PageReader.Folder = Environment.GetEnvironmentVariable("FASTPDF_TEST_OCR") is { Length: > 0 } && _options.SelfTestFolder is not null
            ? Environment.GetEnvironmentVariable("FASTPDF_TEST_OCR") : Path.Combine(AppContext.BaseDirectory, "ocr");
        var (width, height) = (options.Settings?.WindowWidth ?? 1260, options.Settings?.WindowHeight ?? 850);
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
        MinWidth = 920;
        MinHeight = 360;

        _panelButton = new ToggleButton { Classes = { "bar" }, Content = Look.Icon(Look.PanelIcon) };
        Describe(_panelButton, "側邊欄", "縮圖、目錄、標註與搜尋（F4）");
        _panelButton.Click += (_, _) => SetPanel(_panelButton.IsChecked == true, null);
        _save = BarButton("儲存", Look.SaveIcon, "儲存到原檔（Ctrl+S）", SaveCurrentAsync, ProblemStage.Save);
        _print = BarButton("列印", Look.PrintIcon, "列印（Ctrl+P）", PrintAsync, ProblemStage.Print);
        _undo = BarButton(null, Look.UndoIcon, "復原（Ctrl+Z）", UndoAsync);
        _redo = BarButton(null, Look.RedoIcon, "重做（Ctrl+Y）", RedoAsync);
        _search = BarButton(null, Look.SearchIcon, "搜尋（Ctrl+F）", () => { OpenSearch(); return Task.CompletedTask; });
        _cancelWork = BarButton("取消", null, "停止目前的工作", () => { _printing?.Cancel(); return Task.CompletedTask; });
        _cancelWork.IsVisible = false;

        AddTool(AnnotationKind.Highlight, "螢光筆", Look.MarkerIcon, "先選取文字再按，或按下後拖過文字");
        AddTool(AnnotationKind.Underline, null, Look.UnderlineIcon, "底線：先選取文字再按，或按下後拖過文字");
        AddTool(AnnotationKind.StrikeOut, null, Look.StrikeIcon, "刪除線：先選取文字再按，或按下後拖過文字");
        AddTool(AnnotationKind.Note, "便利貼", Look.NoteIcon, "按下後，在頁面上點一下放便利貼");
        _colorButton = new Button { Classes = { "bar" }, Content = _colorDot };
        Describe(_colorButton, "標註顏色", "標註顏色");
        _colorButton.Flyout = new Flyout { Placement = PlacementMode.Bottom, Content = ColorChoices() };

        // Always with its text: the picture alone does not say what is in this menu.
        _pageTools = MenuButton(Look.Face(Look.PagesIcon, Look.Label("合併／拆分")), "合併／拆分", "合併、拆分、重排、刪除與擷取頁面",
            [("合併多個 PDF…", MergeAsync), ("拆分成多個檔案…", SplitAsync), ("重排、刪除或擷取頁面…", OrganizeAsync)]);
        _edit = MenuButton(Look.Face(Look.EditIcon, Look.Label("編輯")), "編輯", "修改內文、加文字、遮蓋再重打、浮水印、印章與簽名、辨識掃描文字、清除機密資料",
            [
                ("修改內文與圖片", () => StartEditingAsync(EditTool.Content)), ("加文字", () => StartEditingAsync(EditTool.Text)),
                ("遮蓋再重打", () => StartEditingAsync(EditTool.Cover)), ("加浮水印…", AddWatermarkAsync),
                ("蓋印章或簽名…", StampAsync), ("辨識掃描文字…", ReadScansAsync),
                ("清除機密資料…", StartRedactingAsync),
            ]);
        _word = BarButton("轉成 Word", Look.WordIcon, "把這份 PDF 轉成可以編輯的 Word 文件", ToWordAsync);
        var more = MenuButton(Look.Icon(Look.MoreIcon), "更多", "更多功能",
            [
                ("另存新檔…（Ctrl+Shift+S）", async () => { if (_current is { Document: not null } tab) await SaveAsAsync(tab); }),
                ("會議模式（F5）", MeetAsync), ("文件收件匣…", ShowInboxAsync),
                ("對照閱讀與比對兩份 PDF…（Ctrl+Shift+D）", CompareAsync), ("匯出螢光筆與筆記…", ExportMarkupsAsync),
                ("批次處理多個檔案…", BatchAsync),
                ("搜尋資料夾…（Ctrl+Shift+F）", SearchFolderAsync), ("標註上的姓名…", ChangeAuthorAsync), ("設為預設 PDF 程式…", RegisterAsync), ("取消 PDF 關聯", UnregisterAsync), ("檔案總管與 Outlook 的預覽…", PreviewPaneAsync),
                ("捲動測試（10 秒）", ScrollTestAsync), ("時間與錯誤紀錄", ShowLogAsync), ("關於 FastPdf", AboutAsync),
            ]);

        Describe(_page, "頁碼", "輸入頁碼後按 Enter 跳頁");
        _page.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (int.TryParse(_page.Text, out var number)) CurrentView?.GoToPage(number - 1);
            CurrentView?.Focus();
            SyncBars();
            e.Handled = true;
        };
        _page.LostFocus += (_, _) => SyncBars();
        _zoomLabel.MinWidth = 40;
        _zoomLabel.TextAlignment = TextAlignment.Center;
        var smaller = BarButton(null, Look.MinusIcon, "縮小（Ctrl+-）", () => ZoomBy(1 / 1.25));
        var larger = BarButton(null, Look.PlusIcon, "放大（Ctrl++）", () => ZoomBy(1.25));
        var turn = BarButton(null, Look.TurnIcon, "順時針旋轉檢視（Ctrl+R），不會改變檔案", () => { CurrentView?.Turn(); return Task.CompletedTask; });
        var fit = BarButton(null, Look.FitIcon, "符合寬度（Ctrl+0），再按一次顯示整頁", FitAsync);
        _viewTools = Row(_page, _pageCount, Space(), smaller, _zoomLabel, larger,
            fit, turn);

        var bar = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Background = Look.Bar, Height = 44 };
        var left = Row(_panelButton, BarButton("開啟", Look.OpenIcon, "開啟 PDF（Ctrl+O）", PickFilesAsync), _save, _print, _pageTools, _edit, _word);
        var right = Row(_undo, _redo, _tools[AnnotationKind.Highlight], _tools[AnnotationKind.Underline], _tools[AnnotationKind.StrikeOut],
            _tools[AnnotationKind.Note], _colorButton, _search, more);
        left.Margin = right.Margin = new Thickness(6, 0);
        _viewTools.HorizontalAlignment = HorizontalAlignment.Center;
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
            Child = Row(_status, _cancelWork),
        };
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); _notice.IsVisible = _printing is not null; };
        _body = new Grid { RowDefinitions = new("*,Auto"), ColumnDefinitions = new("Auto,*,Auto"), Background = Look.Desk, ClipToBounds = true };
        Grid.SetRowSpan(_side, 2);
        foreach (var control in new Control[] { _host, _horizontal, _notice }) Grid.SetColumn(control, 1);
        Grid.SetColumn(_vertical, 2);
        Grid.SetRow(_horizontal, 1);
        _body.Children.AddRange([_side, _host, _vertical, _horizontal, _notice]);

        var root = new DockPanel();
        var inbox = InboxButton();
        DockPanel.SetDock(inbox, Dock.Right);
        var tabs = new Border { Background = Look.Chrome, Child = new DockPanel { Children = { inbox, _stripScroll } }, MinHeight = 39 };
        DockPanel.SetDock(tabs, Dock.Top);
        DockPanel.SetDock(bar, Dock.Top);
        _editBar = EditBar();
        DockPanel.SetDock(_editBar, Dock.Top);
        root.Children.AddRange([tabs, bar, _editBar]);
        if (state.LoadWarning is { } warning)
        {
            var message = new TextBlock
            {
                Text = warning, TextWrapping = TextWrapping.Wrap, Foreground = Look.Problem, Background = Look.Bar, Padding = new Thickness(12, 5),
            };
            DockPanel.SetDock(message, Dock.Top);
            root.Children.Add(message);
        }
        root.Children.Add(_body);
        Content = root;

        _vertical.ValueChanged += (_, _) => ScrollFromBars();
        _horizontal.ValueChanged += (_, _) => ScrollFromBars();
        SizeChanged += (_, e) =>
        {
            foreach (var label in _labels) label.IsVisible = e.NewSize.Width >= (label.Text is "便利貼" or "列印" ? AllLabelsFrom : LabelsFrom);
            fit.IsVisible = e.NewSize.Width >= FitButtonFrom;
            // These also have keys, and the wheel with Ctrl.
            foreach (var button in new[] { smaller, larger, turn }) button.IsVisible = e.NewSize.Width >= ZoomButtonsFrom;
        };
        FileDrop.Accept(this, dropped =>
        {
            OpenFiles(dropped.Paths);
            if (dropped.Problem is { } problem) _ = Dialogs.ShowAsync(this, "無法開啟", problem);
            else if (dropped.Paths.Any(Attachments.IsCopy)) Notify("這是附件的複本。修改或加上標註後，按「儲存」可以另存成檔案。");
        });
        AddHandler(KeyDownEvent, OnShortcut, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        Opened += (_, _) =>
        {
            Timing.Stage("window open");
            Dispatcher.UIThread.Post(() => Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://FastPdf/Assets/fastpdf.ico"))),
                DispatcherPriority.Background);
            if (_options.SelfTestFolder is { } folder) _ = SelfTest.RunAsync(this, folder, _options.Files);
            else
            {
                _ = RunSafely(CloseMissingAsync);
                Dispatcher.UIThread.Post(() => _ = RunSafely(StartBackgroundWorkAsync), DispatcherPriority.Background);
            }
        };
        OpenStartTabs();
    }

    private async Task StartBackgroundWorkAsync()
    {
        // Leave the disk and UI thread to the first page. A password prompt, failed load or change of
        // tab must not prevent session saving or the inbox from starting.
        if (!_firstPage.Task.IsCompleted)
            await Task.WhenAny(_firstPage.Task, Task.Delay(500));
        if (_windowClosed) return;
        SaveState();
        EnsureInbox();
        _ = Task.Run(Attachments.RemoveOld);
        _ = Task.Run(PdfDocument.RemoveOldTemporaryFiles);
    }

    // Building blocks of the window

    private static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        row.Children.AddRange(children);
        return row;
    }

    private static Control Space() => new Border { Width = 10 };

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

    private Button BarButton(string? text, string? icon, string tip, Func<Task> action, ProblemStage stage = ProblemStage.Command)
    {
        var button = new Button { Classes = { "bar" }, Content = icon is null ? text : Face(text, icon) };
        Describe(button, text ?? tip, tip);
        button.Click += (_, _) => _ = RunSafely(action, stage);
        return button;
    }

    private Button MenuButton(Control face, string name, string tip, (string Text, Func<Task> Action)[] entries)
    {
        var button = new Button { Classes = { "bar" }, Content = face };
        Describe(button, name, tip);
        button.Click += (_, _) =>
        {
            // Built on the first click, because most runs never need it.
            var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
            foreach (var (text, action) in entries) menu.Items.Add(MenuEntry(text, action));
            menu.ShowAt(button);
        };
        return button;
    }

    private MenuItem MenuEntry(string text, Func<Task> action)
    {
        // One underscore alone would mark a key and not be shown.
        var item = new MenuItem { Header = text.Replace("_", "__") };
        item.Click += (_, _) => _ = RunSafely(action);
        return item;
    }

    private void AddTool(AnnotationKind kind, string? text, string icon, string tip)
    {
        var button = new ToggleButton { Classes = { "bar" }, Content = Face(text, icon) };
        Describe(button, Look.NameOf(kind), tip);
        button.Click += (_, _) => _ = RunSafely(() => UseToolAsync(kind, button.IsChecked == true));
        _tools[kind] = button;
    }

    private StackPanel ColorChoices()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var (name, color) in AppState.Palette)
        {
            var (button, _) = Swatches.One(name, color);
            button.Click += (_, _) =>
            {
                _state.Colors[_tool ?? AnnotationKind.Highlight] = color;
                UpdateCommands();
                _colorButton.Flyout!.Hide();
            };
            row.Children.Add(button);
        }
        return row;
    }

    private Control EmptyScreen()
    {
        var open = new Button
        {
            Classes = { "primary" }, Content = "開啟 PDF", FontSize = 16, Padding = new Thickness(26, 10),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        open.Click += (_, _) => _ = RunSafely(PickFilesAsync);
        var merge = new Button { Content = "合併多個 PDF…", Padding = new Thickness(18, 8), HorizontalAlignment = HorizontalAlignment.Center };
        merge.Click += (_, _) => _ = RunSafely(MergeAsync);
        var folder = new Button { Content = "搜尋資料夾…", Padding = new Thickness(18, 8), HorizontalAlignment = HorizontalAlignment.Center };
        folder.Click += (_, _) => _ = RunSafely(SearchFolderAsync);
        var batch = new Button { Content = "批次處理多個檔案…", Padding = new Thickness(18, 8), HorizontalAlignment = HorizontalAlignment.Center };
        batch.Click += (_, _) => _ = RunSafely(BatchAsync);
        var inbox = new Button { Content = "文件收件匣…", Padding = new Thickness(18, 8), HorizontalAlignment = HorizontalAlignment.Center };
        inbox.Click += (_, _) => _ = RunSafely(ShowInboxAsync);
        return new StackPanel
        {
            Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                open, merge, folder, inbox, batch,
                new TextBlock { Text = "也可以把檔案或郵件附件直接拖進這個視窗", Foreground = Look.QuietInk, HorizontalAlignment = HorizontalAlignment.Center },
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

    /// <summary>Shows any error to the user, so that a failed action never ends the program or stays silent.</summary>
    private async Task RunSafely(Func<Task> action, ProblemStage stage = ProblemStage.Command)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            ProblemLog.Report(stage, e);
            await Dialogs.ShowAsync(this, "無法完成", Problems.Explain(e));
        }
    }

    // Scroll bars, zoom and keyboard

    private void SyncBars()
    {
        if (_current is not { View: { } view, Document: { } document }) return;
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
        _pageCount.Text = $" / {document.PageCount} 頁";
        _zoomLabel.Text = $"{view.Zoom * 100:F0}%";
    }

    private void ScrollFromBars()
    {
        if (!_syncing) CurrentView?.ScrollTo(new Vector(_horizontal.Value, _vertical.Value));
    }

    private Task ZoomBy(double factor)
    {
        if (CurrentView is { } view) view.SetZoom(view.Zoom * factor);
        return Task.CompletedTask;
    }

    private Task FitAsync()
    {
        if (CurrentView is not { } view) return Task.CompletedTask;
        if (view.State.Zoom == 0) view.SetFitPage();
        else view.SetFitWidth();
        return Task.CompletedTask;
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        var view = CurrentView;
        var document = CurrentDocument;
        // While the user types, only the keys that mean nothing in a text box do something here.
        var typing = FocusManager?.GetFocusedElement() is TextBox;
        var page = Math.Max(100, (view?.Bounds.Height ?? 0) - 60);
        const KeyModifiers control = KeyModifiers.Control, shift = KeyModifiers.Shift;
        Action? action = (e.KeyModifiers, e.Key) switch
        {
            (control, Key.O) => () => _ = RunSafely(PickFilesAsync),
            (control, Key.S) when document is not null => () => _ = RunSafely(SaveCurrentAsync, ProblemStage.Save),
            (control | shift, Key.S) when document is not null => () => _ = RunSafely(() => SaveAsAsync(_current!), ProblemStage.Save),
            (control, Key.P) when _print.IsEnabled => () => _ = RunSafely(PrintAsync, ProblemStage.Print),
            (control | shift, Key.F) => () => _ = RunSafely(SearchFolderAsync),
            (control | shift, Key.D) => () => _ = RunSafely(CompareAsync),
            (control, Key.F) when document is not null => OpenSearch,
            (KeyModifiers.None, Key.F3) => () => _current?.Panel?.Search.Next(1),
            (shift, Key.F3) => () => _current?.Panel?.Search.Next(-1),
            (KeyModifiers.None, Key.F4) => () => SetPanel(!_state.PanelOpen, null),
            (KeyModifiers.None, Key.F5) when document is not null => () => _ = RunSafely(MeetAsync),
            (control, Key.W) when _current is { } tab => () => _ = RunSafely(() => CloseTabAsync(tab)),
            (control, Key.Tab) when _tabs.Count > 1 => () => MoveTab(1),
            (control | shift, Key.Tab) when _tabs.Count > 1 => () => MoveTab(-1),
            (control, Key.OemPlus or Key.Add) => () => ZoomBy(1.25),
            (control, Key.OemMinus or Key.Subtract) => () => ZoomBy(1 / 1.25),
            (control, Key.D0 or Key.NumPad0) => () => view?.SetFitWidth(),
            (control, Key.R) => () => view?.Turn(),
            _ when typing || view is null => null,
            (control, Key.Z) => () => _ = RunSafely(UndoAsync),
            (control, Key.Y) or (control | shift, Key.Z) => () => _ = RunSafely(RedoAsync),
            (control, Key.C) => () => _ = RunSafely(CopyAsync),
            (control, Key.A) => () => _ = RunSafely(SelectPageAsync),
            (KeyModifiers.None, Key.Delete) when _editing is { Remove: not null } => () => _ = RunSafely(RemoveEditedAsync),
            (KeyModifiers.None, Key.Escape) => () => _ = RunSafely(StopAsync),
            (KeyModifiers.None, Key.PageDown or Key.Space) => () => view.ScrollBy(0, page),
            (KeyModifiers.None, Key.PageUp) or (shift, Key.Space) => () => view.ScrollBy(0, -page),
            (KeyModifiers.None, Key.Down) => () => view.ScrollBy(0, 60),
            (KeyModifiers.None, Key.Up) => () => view.ScrollBy(0, -60),
            (KeyModifiers.None, Key.Left) => () => view.ScrollBy(-60, 0),
            (KeyModifiers.None, Key.Right) => () => view.ScrollBy(60, 0),
            (KeyModifiers.None, Key.Home) => () => view.GoToPage(0),
            (KeyModifiers.None, Key.End) => () => view.ScrollBy(0, double.MaxValue / 4),
            _ => null,
        };
        if (action is null) return;
        // Lists and buttons in the side panel and the toolbar keep their own keys.
        if (e.KeyModifiers is KeyModifiers.None or shift && e.Key is not (Key.F3 or Key.F4 or Key.F5 or Key.Escape or Key.Delete) && view?.IsFocused != true) return;
        action();
        e.Handled = true;
    }
}
