using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>Opening, showing, closing and remembering tabs.</summary>
internal sealed partial class MainWindow
{
    private readonly List<DocTab> _tabs = [];
    private DocTab? _current;
    private bool _closeConfirmed;
    private bool _windowClosed;
    private readonly TaskCompletionSource _firstPage = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DocTab? CurrentTab => _current;
    public PdfView? CurrentView => _current?.View;
    public PdfDocument? CurrentDocument => _current?.Document;
    public SidePanel? CurrentPanel => _current?.Panel;

    /// <summary>Time of the most recent first page, for the self-test.</summary>
    public double? LastFirstPageMs { get; private set; }

    private static IEnumerable<string> PathsOf(IEnumerable<IStorageItem>? items) =>
        items?.Select(i => i.TryGetLocalPath()).OfType<string>() ?? [];

    private async Task PickFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, FileTypeFilter = [PdfFiles] });
        OpenFiles(PathsOf(files));
    }

    public static FilePickerFileType PdfFiles { get; } = new("PDF") { Patterns = ["*.pdf"] };

    /// <summary>Last time's tabs come back unopened. Files from the command line open at once.</summary>
    private void OpenStartTabs()
    {
        if (_options.SelfTestFolder is null)
            foreach (var path in _state.Tabs) AddTab(path).Restored = true;
        var first = _options.StartFile is { } file ? Find(file) ?? AddTab(file) : null;
        if (_options.SelfTestFolder is null)
            foreach (var path in _options.Files.Skip(1))
                if (Find(path) is null) AddTab(path);
        // Do not keep the document and the pinned first-page pixels alive through the application options.
        var preload = _options.Preload;
        _options.Preload = null;
        if (preload is null) _firstPage.TrySetResult();
        ShowFiles(first, preload);
    }

    /// <summary>Closes the tabs of last time whose files have been deleted, moved or renamed since.</summary>
    private async Task CloseMissingAsync()
    {
        var last = _state.Tabs.Except(_options.Files, StringComparer.OrdinalIgnoreCase).ToArray();
        var candidates = await Task.Run(() => last.Where(RequestConnections.IsLocalFile).ToArray());
        var closed = 0;
        await foreach (var answer in MissingFiles.FindAsync(candidates))
        {
            var tabs = await RemoveMissingAsync(await answer);
            if (_windowClosed) return;
            closed += tabs.Count;
            if (tabs.Count > 0) Notify(closed == 1 ? $"已關閉「{tabs[0].Name}」的頁籤，因為檔案已經不存在" : $"已關閉 {closed} 個頁籤，因為檔案已經不存在");
        }
    }

    private async Task<List<DocTab>> RemoveMissingAsync(IEnumerable<string> paths)
    {
        var removed = new List<DocTab>();
        // An open request or manual selection may have overtaken the check. Never finish an unrelated edit.
        foreach (var tab in paths.Select(Find).OfType<DocTab>().OrderBy(t => t == _current))
        {
            if (_windowClosed || _closing is not null || _editing is not null || _changing.CurrentCount == 0) break;
            if (!tab.Restored || tab.IsLoading || tab.Document is not null) continue;
            await CloseTabAsync(tab);
            if (!_tabs.Contains(tab)) removed.Add(tab);
        }
        return removed;
    }

    private DocTab? Find(string path) => _tabs.Find(t => PageTools.SamePath(t.Path, path));

    public bool IsOpen(string path) => Find(path) is not null;

    /// <summary>Opens files as tabs and shows the first one. The others are read when the user goes to them.</summary>
    private void OpenFiles(IEnumerable<string> paths)
    {
        DocTab? first = null;
        foreach (var path in paths.Select(Path.GetFullPath).ToArray())
        {
            var tab = Find(path) ?? AddTab(path);
            MakeOrdinary(tab);
            tab.Restored = false;
            first ??= tab;
        }
        if (first is null) return;
        ShowFiles(first);
        SaveState();
    }

    public void Open(string path) => OpenFiles([path]);

    /// <summary>Opens a file the way it is now. A tab that still shows an older one is opened again.</summary>
    public async Task OpenNewestAsync(string path)
    {
        var old = Find(path);
        Open(path);
        if (old?.Document is not { } document || !await document.HasChangedOnDiskAsync() || !_tabs.Contains(old)) return;
        if (old.IsModified || old.IsSaving)
        {
            await Dialogs.ShowAsync(this, "檔案已經更新", $"{old.Name}\n\n這份檔案在你開啟之後被更新過。頁籤裡還有沒儲存的修改，所以仍顯示舊的內容。\n\n要看新的內容，請先把修改另存成新檔案，再重新開啟這份檔案。");
            return;
        }
        var index = _tabs.IndexOf(old);
        await CloseTabAsync(old);
        if (_tabs.Contains(old)) return;
        Open(path);
        if (Find(path) is { } tab) MoveTab(tab, index);
        Notify("檔案已經更新，重新開啟了");
    }

    private void MoveTab(DocTab tab, int index)
    {
        _tabs.Remove(tab);
        _strip.Children.Remove(tab.Header);
        index = Math.Min(index, _tabs.Count);
        _tabs.Insert(index, tab);
        _strip.Children.Insert(index, tab.Header);
        SaveState();
    }

    /// <summary>Use the existing document, including its edits. The first occurrence of a file sets its page.</summary>
    internal DocTab OpenRequested(Fast.Protocol.OpenAction request)
    {
        // Scrolling and switching tabs do not write state immediately.
        _state.RememberSession(_tabs, _current);
        // Paths have already been checked. Index them once, since one request can name thousands of files.
        var tabs = new Dictionary<string, DocTab>(StringComparer.OrdinalIgnoreCase);
        foreach (var tab in _tabs) tabs.TryAdd(tab.Path, tab);
        foreach (var file in request.Files.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!tabs.TryGetValue(file.Path, out var tab)) tabs[file.Path] = tab = AddTab(file.Path, request.Temporary);
            else
            {
                if (request.Temporary) tab.Temporary = true;
                else MakeOrdinary(tab);
                // Only a new request retries an unavailable file or a cancelled password or connection.
                if (tab is { Document: null, IsLoading: false }) tab.Problem = null;
            }
            tab.Restored = false;
            if (file.Page is { } number) tab.RequestPage(number);
        }
        var first = tabs[request.Files[0].Path];
        ShowFiles(first);
        SaveState();
        return first;
    }

    // A background tab can point through a local link to a server. Check only its path before
    // remembering it. Opening the document still waits for the user to select the tab.
    private void ShowFiles(DocTab? first, EarlyLoad? loading = null)
    {
        var pending = new List<(DocTab Tab, string Path)>();
        if (OperatingSystem.IsWindows() && _tabs.Count > 1)
        {
            var previous = _state.Tabs.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var tab in _tabs)
            {
                if (tab == first || tab.Restored || tab.Temporary || tab.NeedsConnectionCheck || tab.Loading is not null
                    || tab.IsLoading || tab.Document is not null || tab.Problem is not null || previous.Contains(tab.Path)) continue;
                tab.NeedsConnectionCheck = true;
                pending.Add((tab, tab.Path));
            }
        }
        Show(first, loading);
        if (pending.Count == 0) return;
        _ = RunSafely(async () =>
        {
            var local = await Task.Run(() => pending.Where(item => RequestConnections.IsLocalFile(item.Path)).ToArray());
            if (_windowClosed || local.Length == 0) return;
            // A selection since then owns its connection decision, even after a refusal.
            foreach (var (tab, path) in local)
                if (tab.Loading is null && !tab.IsLoading && tab.Path == path && tab.Problem is null) tab.NeedsConnectionCheck = false;
            SaveState();
        });
    }

    /// <summary>A temporary visit ends when the user takes the file as his own: it is then remembered like others.</summary>
    private void MakeOrdinary(DocTab tab)
    {
        if (!tab.Temporary) return;
        tab.Temporary = false;
        if (tab.Document is not null) _ = Inbox?.SeenAsync(tab.Path);
    }

    private DocTab AddTab(string path, bool temporary = false)
    {
        var tab = new DocTab(path)
        {
            Start = temporary ? default : _state.Find(path),
            Temporary = temporary,
            // The drive only: no disk read before the first page. LoadAsync follows links before reading.
            NeedsConnectionCheck = !RequestConnections.IsLocal(path),
        };
        tab.Header.Text = tab.Name;
        tab.Header.Selected += () => SelectTab(tab);
        tab.Header.CloseRequested += () => _ = RunSafely(() => CloseTabAsync(tab));
        _tabs.Add(tab);
        _strip.Children.Add(tab.Header);
        return tab;
    }

    private void SelectTab(DocTab tab)
    {
        tab.Restored = false;
        Show(tab);
    }

    private void Show(DocTab? tab, EarlyLoad? loading = null)
    {
        if (_current != tab || tab is null)
        {
            _annotationPick++;
            _ = RunSafely(FinishEditorAsync);
        }
        // A stamp for chosen pages belongs to the document it was chosen for. With no document there is no edit tool.
        if (_editTool != EditTool.None && (tab is null || _current != tab && _stamp is { Reach: StampReach.SamePlace })) SetEditTool(EditTool.None);
        _current = tab;
        foreach (var t in _tabs) t.Header.IsSelected = t == tab;
        _host.Child = tab is null ? EmptyScreen() : (Control?)tab.View ?? Waiting(tab);
        Title = tab is null ? "FastPdf" : $"{tab.Name} - FastPdf";
        _side.Child = null;
        if (tab?.View is not null)
        {
            tab.View.PlacingNote = _tool == AnnotationKind.Note;
            SetEditTool(_editTool);
        }
        // The panel keeps its place from the start, but is only built once the page is on the screen.
        _side.MinWidth = tab is not null && _state.PanelOpen ? SidePanel.PanelWidth : 0;
        if (_state.PanelOpen && tab?.Panel is not null) SetPanel(true, null);
        else if (_state.PanelOpen && tab?.View is not null)
            Dispatcher.UIThread.Post(() => { if (_current == tab && _state.PanelOpen) SetPanel(true, null); }, DispatcherPriority.Background);
        _vertical.IsVisible = _horizontal.IsVisible = tab?.View is not null;
        _viewTools.IsVisible = tab?.View is not null;
        UpdateCommands();
        SyncBars();
        tab?.Header.BringIntoView();
        tab?.View?.Focus();
        if (tab is { Document: null, IsLoading: false, Problem: null }) tab.Loading = RunSafely(() => LoadAsync(tab, loading));
    }

    /// <summary>What stands in for a document that is not there yet, or could not be opened.</summary>
    private Control Waiting(DocTab tab)
    {
        var panel = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (tab.Problem is null)
        {
            var text = new TextBlock { Text = "開啟中…", Foreground = Look.QuietInk, IsVisible = false };
            DispatcherTimer.RunOnce(() => text.IsVisible = true, TimeSpan.FromMilliseconds(300));
            panel.Children.Add(text);
            return panel;
        }
        panel.Children.Add(new TextBlock { Text = $"無法開啟 {tab.Name}", FontSize = 16, TextWrapping = TextWrapping.Wrap, MaxWidth = 560 });
        panel.Children.Add(new TextBlock { Text = tab.Problem, TextWrapping = TextWrapping.Wrap, MaxWidth = 560, Foreground = Look.QuietInk });
        var again = new Button { Classes = { "primary" }, Content = "再試一次", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        again.Click += (_, _) => { tab.Problem = null; SelectTab(tab); };
        var close = new Button { Classes = { "quiet" }, Content = "關閉頁籤", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        close.Click += (_, _) => _ = RunSafely(() => CloseTabAsync(tab));
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { again, close } });
        return panel;
    }

    private async Task LoadAsync(DocTab tab, EarlyLoad? loading)
    {
        var fromStart = loading is not null;
        // A background check may still be pending. A fresh open checks the path itself, even if
        // the user switches away. A discarded preload below still requires a foreground decision.
        var checkLocalPath = loading is null;
        tab.IsLoading = true;
        tab.Clock.Restart();
        LastFirstPageMs = null;
        try
        {
            // The drive was local at launch but no longer is. Do not show the old file, even after consent.
            if (loading is not null && tab.NeedsConnectionCheck)
            {
                _firstPage.TrySetResult();
                await loading.DiscardAsync();
                loading = null;
                fromStart = false;
            }
            PdfDocument document;
            string? password = null;
            for (var attempt = 0; ; attempt++)
            {
                // A delayed load or password retry may now point at a different server.
                if (checkLocalPath)
                {
                    // Show returns to callers that save the session while the link check is still in progress.
                    tab.NeedsConnectionCheck = true;
                    tab.NeedsConnectionCheck = !await Task.Run(() => RequestConnections.IsLocalFile(tab.Path));
                }
                if (tab.NeedsConnectionCheck)
                {
                    if (!IsVisible) await WaitUntilShown();
                    if (!CanAskFor(tab) || !await MayConnectAsync(this, [tab.Path], () => CanAskFor(tab)))
                    {
                        tab.NeedsConnectionCheck = true;
                        tab.Problem = "尚未連線至檔案伺服器。要開啟這份文件，請按「再試一次」。";
                        return;
                    }
                    tab.NeedsConnectionCheck = false;
                }
                try
                {
                    document = await (loading?.Document ?? PdfDocument.OpenAsync(tab.Path, password));
                    break;
                }
                catch (PdfOpenException e) when (e.Error == OpenError.Password)
                {
                    loading = null;
                    checkLocalPath = true;
                    if (!IsVisible) await WaitUntilShown();
                    await WaitToReceiveAsync();
                    password = CanAskFor(tab) ? await Dialogs.AskPasswordAsync(this, tab.Name, attempt > 0) : null;
                    if (password is null || !CanAskFor(tab))
                    {
                        tab.Problem = "需要密碼才能開啟。";
                        return;
                    }
                    tab.Clock.Restart();
                }
            }
            if (fromStart) Timing.Stage("document open");
            // The first page is nearly ready by now. A page that takes long must not hold back the window.
            if (loading is not null) await Task.WhenAny(loading.Page, Task.Delay(300));
            if (_windowClosed || !_tabs.Contains(tab))
            {
                await document.CloseAsync();
                return;
            }
            var early = loading?.Page is { IsCompletedSuccessfully: true, Result: { } page } && page.Document == document ? page : null;
            try { Connect(tab, document, early, fromStart && password is null); }
            catch
            {
                if (tab.Document != document) await document.CloseAsync();
                throw;
            }
        }
        catch (PdfOpenException e)
        {
            ProblemLog.Report(ProblemStage.Open, e);
            tab.Problem = Explain(e);
        }
        catch (Exception e)
        {
            // Without a reason on the tab, showing it again would only try again, without end.
            ProblemLog.Report(ProblemStage.Open, e);
            tab.Problem = Problems.Explain(e);
        }
        finally
        {
            tab.IsLoading = false;
            if (!_windowClosed && _current == tab)
            {
                Show(tab);
                if (tab is { View: not null, WhenOpen: { } next }) next();
            }
            tab.WhenOpen = null;
            if (!fromStart && !tab.NeedsConnectionCheck && !tab.Temporary && !_windowClosed && _tabs.Contains(tab)) SaveState();
            if (tab.Document is not null && !tab.Temporary) _ = Inbox?.SeenAsync(tab.Path);
        }
    }

    private bool CanAskFor(DocTab tab) => !_windowClosed && IsVisible && _current == tab && _tabs.Contains(tab);

    private Task WaitUntilShown()
    {
        if (_windowClosed) return Task.CompletedTask;
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Ready(object? sender, EventArgs args)
        {
            Opened -= Ready;
            Closed -= Ready;
            shown.TrySetResult();
        }
        Opened += Ready;
        Closed += Ready;
        return shown.Task;
    }

    public static string Explain(PdfOpenException e) => e.Error switch
    {
        OpenError.File => e.InnerException is { } inner ? Problems.Explain(inner) : "檔案讀不到。",
        OpenError.Format => "檔案不是 PDF，或內容已損壞。",
        OpenError.Password => "需要密碼才能開啟。",
        OpenError.Security => "這份 PDF 使用不支援的加密方式。",
        OpenError.TooLarge => "檔案超過 4 GB，不支援。",
        _ => "原因不明。",
    };

    private void Connect(DocTab tab, PdfDocument document, EarlyPage? early, bool fromStart)
    {
        document.TintFields = document.CanFillForm;
        var view = new PdfView(document, early, tab.StartFor(document.PageCount));
        view.Marks = tab.Marks;
        tab.SetDocument(document, view);
        view.ViewChanged += () =>
        {
            if (_current != tab) return;
            if (_editing is not null) _ = RunSafely(() => FinishEditorAsync());
            SyncBars();
            tab.Panel?.ViewChanged();
        };
        var press = 0;
        // Only this view's matching click can be consumed by closing an open card.
        var endedCard = false;
        view.Pressed += () =>
        {
            press = ++_annotationPick;
            endedCard = _editing is not null;
            _ = RunSafely(FinishEditorAsync);
        };
        view.TextSelected += range => { if (_tool is { } tool and not AnnotationKind.Note) _ = RunSafely(() => MarkAsync(tab, range, tool)); };
        view.AnnotationClicked += (annotation, reload) =>
        {
            if (press == _annotationPick && tab.View == view)
                _ = RunSafely(() => PickAnnotationAsync(tab, annotation, reload: reload));
        };
        view.LinkClicked += link => _ = RunSafely(() => FollowAsync(tab, link));
        view.NotePlaced += (page, at) => NewNote(tab, page, at);
        view.EditClicked += (page, at) =>
        {
            var ended = endedCard;
            endedCard = false;
            _ = RunSafely(() => EditAtAsync(tab, page, at, ended));
        };
        view.AreaDrawn += (page, area) => _ = RunSafely(() => AreaDrawnAsync(tab, page, area));
        view.ItemDragged += (page, from, to) => _ = RunSafely(() => DragAsync(tab, page, from, to));
        view.FieldClicked += field => _ = RunSafely(() => FillAsync(tab, field));
        view.ContextRequested += (_, e) => { ShowViewMenu(tab); e.Handled = true; };
        view.FirstPageShown += () =>
        {
            var start = fromStart && !_firstPage.Task.IsCompleted;
            var ms = start ? Timing.SinceProcessStart : tab.Clock.Elapsed.TotalMilliseconds;
            if (fromStart) _firstPage.TrySetResult();
            LastFirstPageMs = ms;
            Timing.Log($"{(start ? "start" : "open")} to first page {ms:F0} ms ({document.PageCount} pages, {document.Source.Length / 1048576.0:F1} MB)");
            if (Timing.TakeStages() is { Length: > 0 } stages) Timing.Log($"start-up stages (ms): {stages}");
        };
        UpdateHeader(tab);
        _ = LoadSizes(document, view);
        if (document.IsXfaForm) Notify("這是 XFA 動態表單，內容可能顯示不出來，請改用能開 XFA 的軟體。");
    }

    private static async Task LoadSizes(PdfDocument document, PdfView view)
    {
        try
        {
            if (await document.LoadPageSizesAsync()) view.PageSizesChanged();
        }
        catch (OperationCanceledException)
        {
            // The tab was closed.
        }
        catch (Exception e) { ProblemLog.Report(ProblemStage.Open, e); }
    }

    private void UpdateHeader(DocTab tab)
    {
        tab.Header.Text = (tab.IsModified ? "● " : "") + tab.Name;
        ToolTip.SetTip(tab.Header, SafeText.Line(tab.Path));
        if (_current == tab) Title = $"{tab.Name} - FastPdf";
    }

    public void SetPanel(bool open, PanelSection? section)
    {
        _state.PanelOpen = open;
        _panelButton.IsChecked = open;
        _side.MinWidth = _current is not null && open ? SidePanel.PanelWidth : 0;
        if (_current is not { View: { } view, Document: { } document } tab) return;
        if (!open)
        {
            _side.Child = null;
            view.Focus();
            return;
        }
        if (tab.Panel is null)
        {
            tab.Panel = new SidePanel(document, view);
            tab.Panel.AnnotationPicked += a => _ = RunSafely(() => PickAnnotationAsync(tab, a, reveal: true));
            tab.Panel.Search.FolderWanted += () => _ = RunSafely(SearchFolderAsync);
            tab.Panel.Search.Closed += () => { tab.Panel.Search.Clear(); view.Focus(); };
            section ??= PanelSection.Pages;
        }
        _side.Child = tab.Panel;
        if (section is { } wanted) tab.Panel.Show(wanted);
    }

    private void OpenSearch() => SetPanel(true, PanelSection.Search);

    private void MoveTab(int step) => SelectTab(_tabs[(_tabs.IndexOf(_current!) + step + _tabs.Count) % _tabs.Count]);

    private void SaveState()
    {
        if (_options.SelfTestFolder is null) _state.Save(_tabs, _current);
    }

    public async Task CloseTabAsync(DocTab tab)
    {
        if (!await MayCloseAsync(() => _tabs.Where(t => t == tab))) return;
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;
        _state.Remember(tab);
        _tabs.RemoveAt(index);
        _strip.Children.RemoveAt(index);
        if (_current == tab) Show(_tabs.Count > 0 ? _tabs[Math.Min(index, _tabs.Count - 1)] : null);
        SaveState();
        if (tab.Document is { } document) await document.CloseAsync();
    }

    private TaskCompletionSource? _closing;

    /// <summary>
    /// True when the tabs may close. The user can go on working while a file is written, so after that everything is
    /// looked at again.
    /// </summary>
    private async Task<bool> MayCloseAsync(Func<IEnumerable<DocTab>> closing)
    {
        // Closing twice while a file is written would ask the same question twice.
        if (_closing is not null) return false;
        var finished = _closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try { return await FinishAllAsync(closing); }
        finally
        {
            _closing = null;
            finished.SetResult();
        }
    }

    private async Task<bool> FinishAllAsync(Func<IEnumerable<DocTab>> closing)
    {
        while (true)
        {
            await FinishEditorAsync();
            await IdleAsync();
            // A line that could not be changed is now in a new card, which the user has not seen yet.
            if (_editing is not null) return false;
            if (closing().Any(t => t.IsSaving))
            {
                Notify("儲存中，完成後就會關閉…");
                foreach (var tab in closing().ToArray()) await SavedAsync(tab);
                continue;
            }
            var unsaved = closing().Where(t => t.IsModified).ToArray();
            if (unsaved.Length > 0)
            {
                if (await AskAboutAsync(unsaved) is not { } answer) continue;
                if (!answer) return false;
            }
            var marked = closing().Where(t => t.HasUnusedMarks && t.Marks.Count > 0).Select(t => t.Name).ToArray();
            return marked.Length == 0 || await Dialogs.ConfirmAsync(this, "標示還沒使用",
                $"{string.Join("、", marked)} 有標示要清除的範圍，但還沒有產生新檔。關閉後標示會消失，原檔裡的機密資料也還在。", "仍要關閉", "返回");
        }
    }

    /// <summary>Asks what to do with unsaved changes. Null when they were saved.</summary>
    private async Task<bool?> AskAboutAsync(DocTab[] unsaved)
    {
        var names = string.Join("、", unsaved.Select(t => t.Name));
        var answer = await Dialogs.ChooseAsync(this, "修改還沒儲存", $"{names} 有還沒儲存的修改，要先儲存嗎？",
            ("返回", 0, false), ("不儲存", 1, false), ("儲存", 2, true));
        if (answer != 2) return answer == 1;
        foreach (var tab in unsaved)
            if (!await SaveAsync(tab)) return false;
        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowClosed = true;
        base.OnClosed(e);
        if (_options.SelfTestFolder is null) Attachments.RemoveMine();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        SaveSettings();
        SaveState();
        if (_closeConfirmed || _options.SelfTestFolder is not null) return;
        if (!_tabs.Any(t => t.IsModified || t.IsSaving || t.HasUnusedMarks) && _printing is null && _editing is null && _changing.CurrentCount > 0) return;
        e.Cancel = true;
        _ = RunSafely(async () =>
        {
            if (_printing is not null)
            {
                await Dialogs.ShowAsync(this, "正在列印", "列印還沒完成，請等列印結束或先按「取消」。");
                return;
            }
            if (!await MayCloseAsync(() => _tabs)) return;
            if (_printing is not null)
            {
                Notify("列印還沒完成，請等列印結束或先按「取消」。");
                return;
            }
            _closeConfirmed = true;
            Close();
        });
    }

    private void SaveSettings()
    {
        if (_options.SelfTestFolder is not null || !_state.CanSave) return;
        var maximized = WindowState == WindowState.Maximized;
        if (_current is not { View.Bounds.Width: > 100 } tab || WindowState == WindowState.Minimized) return;
        var size = maximized && _options.Settings is { } old ? new Size(old.WindowWidth, old.WindowHeight) : ClientSize;
        new ViewSettings(size.Width, size.Height, maximized, tab.View.Bounds.Width, RenderScaling).Save();
    }
}
