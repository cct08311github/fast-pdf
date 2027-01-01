using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>What the user can do with the open document.</summary>
internal sealed partial class MainWindow
{
    private AnnotationKind? _tool;
    private CancellationTokenSource? _printing;

    private void UpdateCommands()
    {
        var document = _current?.Document;
        _save.IsEnabled = document?.IsModified == true;
        _print.IsEnabled = document?.CanPrint == true && OperatingSystem.IsWindows() && _printing is null;
        var marking = CurrentView?.EditTool == EditTool.Redact;
        _undo.IsEnabled = marking ? _current?.MarkSteps.Count > 0 : document?.CanUndo == true;
        _redo.IsEnabled = !marking && document?.CanRedo == true;
        UpdateMarks();
        _search.IsEnabled = document is not null;
        foreach (var (kind, button) in _tools)
        {
            button.IsEnabled = document?.CanAnnotate == true;
            button.IsChecked = _tool == kind;
        }
        _colorButton.IsEnabled = document?.CanAnnotate == true;
        _colorDot.Background = Look.Brush(_state.Colors[_tool ?? AnnotationKind.Highlight]);
    }

    // Annotations

    /// <summary>With text selected, marks that text once. Without, keeps the tool on until it is pressed again.</summary>
    private async Task UseToolAsync(AnnotationKind kind, bool on)
    {
        if (_current is { View.Selection: { } selection } tab && kind != AnnotationKind.Note && _tool is null)
        {
            UpdateCommands();
            await MarkAsync(tab, selection, kind);
            return;
        }
        SetTool(on ? kind : null);
    }

    private void SetTool(AnnotationKind? tool)
    {
        _tool = tool;
        if (tool is not null && _editTool != EditTool.None) SetEditTool(EditTool.None);
        if (CurrentView is { } view)
        {
            view.PlacingNote = tool == AnnotationKind.Note;
            view.Focus();
        }
        UpdateCommands();
    }

    public async Task MarkAsync(DocTab tab, TextRange range, AnnotationKind kind)
    {
        if (tab is not { Document: { CanAnnotate: true }, View: { } view }) return;
        view.SetSelection(null);
        await ChangeAsync(tab, range.Page, d => d.AddMarkupAsync(range, kind, _state.Colors[kind], _state.Author));
    }

    public void EditAnnotation(DocTab tab, PdfAnnotation annotation)
    {
        if (tab is not { View: { } view, Document: { } document }) return;
        if (!document.CanAnnotate)
        {
            if (annotation.Contents.Length > 0) Notify(SafeText.Line(annotation.Contents));
            return;
        }
        var card = new AnnotationEditor(annotation, annotation.Color ?? _state.Colors[AnnotationKind.Highlight]);
        if (!Open(new Editing(tab, card, async () =>
        {
            var result = card.Result();
            var contents = result.Text == annotation.Contents ? null : result.Text;
            if (!annotation.Own || contents is null && result.Color is null) return;
            await ChangeAsync(tab, annotation.Page, d => d.UpdateAnnotationAsync(annotation, contents, result.Color));
        }, () => ChangeAsync(tab, annotation.Page, d => d.DeleteAsync(annotation))), view.ToScreen(annotation.Page, annotation.Bounds))) return;
        view.Choose(annotation);
    }

    private void NewNote(DocTab tab, int page, Point at)
    {
        if (tab.View is not { } view) return;
        SetTool(null);
        var card = new AnnotationEditor(null, _state.Colors[AnnotationKind.Note]);
        Open(new Editing(tab, card, async () =>
        {
            var result = card.Result();
            if (result.Text.Trim().Length == 0) return;
            await ChangeAsync(tab, page, d => d.AddNoteAsync(page, (at.X, at.Y), result.Text, result.Color ?? _state.Colors[AnnotationKind.Note], _state.Author));
        }), view.ToScreen(page, new PageRect(at.X, at.Y, 20, 20)));
    }

    /// <summary>Escape: closes the card, then ends the tool, then clears the selection and the search.</summary>
    private Task StopAsync()
    {
        _annotationPick++; // Also cancel a click waiting for the previous card or for the page.
        if (_editing is not null) CloseCard();
        else if (_editTool != EditTool.None) SetEditTool(EditTool.None);
        else if (_tool is not null) SetTool(null);
        else
        {
            CurrentView?.SetSelection(null);
            CurrentPanel?.Search.Clear();
        }
        return Task.CompletedTask;
    }

    public Task UndoAsync() => StepAsync(true, d => d.UndoAsync());
    public Task RedoAsync() => StepAsync(false, d => d.RedoAsync());

    private async Task StepAsync(bool back, Func<PdfDocument, Task<PageChange?>> step)
    {
        await FinishEditorAsync();
        if (_current is not { Document: not null } tab) return;
        if (tab.View?.EditTool == EditTool.Redact)
        {
            // While marking, a step is a mark. Redo has nothing to do then.
            if (back) UndoMarks(tab);
            return;
        }
        await ChangeAsync(tab, async document =>
        {
            var change = await step(document);
            if (change is { AllPages: false, Page: var page } && tab.View is { } view && view.CurrentPage != page) view.GoToPage(page);
            return change;
        });
    }

    private async Task ChangeAuthorAsync()
    {
        var name = await Dialogs.AskTextAsync(this, "標註上的姓名", "之後新增的標註會寫上這個姓名，看得到文件的人都看得到。", _state.Author);
        if (SafeText.Line(name ?? "") is { Length: > 0 } author) _state.Author = author;
        SaveState();
    }

    // Text and links

    private async Task CopyAsync()
    {
        if (_current is not { Document: { } document, View.Selection: { } selection } || Clipboard is not { } clipboard) return;
        if (!document.CanCopyText)
        {
            Notify("這份 PDF 不允許複製文字");
            return;
        }
        await clipboard.SetTextAsync(await document.GetTextAsync(selection));
        Notify("已複製文字");
    }

    private async Task SelectPageAsync()
    {
        if (_current is not { Document: { } document, View: { } view }) return;
        var range = await document.SelectPageAsync(view.CurrentPage);
        view.SetSelection(range);
        if (range is null) Notify("這一頁沒有可選取的文字");
    }

    private void ShowViewMenu(DocTab tab)
    {
        if (tab is not { View: { } view, Document: { } document }) return;
        var menu = new MenuFlyout();
        if (view.Selection is { } selection)
        {
            menu.Items.Add(MenuEntry("複製（Ctrl+C）", CopyAsync));
            if (document.CanAnnotate)
                foreach (var kind in new[] { AnnotationKind.Highlight, AnnotationKind.Underline, AnnotationKind.StrikeOut })
                    menu.Items.Add(MenuEntry(Look.NameOf(kind), () => MarkAsync(tab, selection, kind)));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(MenuEntry("選取本頁文字（Ctrl+A）", SelectPageAsync));
        menu.Items.Add(MenuEntry("搜尋（Ctrl+F）", () => { OpenSearch(); return Task.CompletedTask; }));
        menu.ShowAt(view, showAtPointer: true);
    }

    /// <summary>Goes to a place in the document. A web address only opens after the user has seen it in full.</summary>
    private async Task FollowAsync(DocTab tab, PageLink link)
    {
        if (link.Target is { } target && tab is { Document: { } document, View: { } view })
        {
            view.GoTo(target.Page, await document.LocateAsync(target));
            return;
        }
        if (!Uri.TryCreate(link.Address, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https" or "mailto"))
        {
            Notify("這個連結不是網址，為了安全不會開啟");
            return;
        }
        // The readable form can hide look-alike letters, so show what the browser really gets.
        var shown = address.Scheme == "mailto" ? address.AbsoluteUri : new UriBuilder(address) { Host = address.IdnHost }.Uri.AbsoluteUri;
        if (!await Dialogs.ConfirmAsync(this, "開啟連結", $"文件裡的連結要開啟：\n\n{shown}", "開啟", "取消")) return;
        Process.Start(new ProcessStartInfo(shown) { UseShellExecute = true })?.Dispose();
    }

    // Saving

    private async Task SaveCurrentAsync()
    {
        var tab = _current;
        await FinishEditorAsync();
        await IdleAsync();
        if (tab is { Document.IsModified: true } && _tabs.Contains(tab)) await SaveAsync(tab);
    }

    /// <summary>True when the changes are in a file.</summary>
    public async Task<bool> SaveAsync(DocTab tab)
    {
        await SavedAsync(tab);
        return !tab.IsModified || await (tab.Saving = StoreAsync(tab));
    }

    private async Task<bool> SaveAsAsync(DocTab tab)
    {
        await SavedAsync(tab);
        return await (tab.Saving = StoreAsAsync(tab));
    }

    /// <summary>Waits until no save of this tab is under way. Whoever started it reports what went wrong.</summary>
    private static async Task SavedAsync(DocTab tab)
    {
        while (tab.IsSaving) await tab.Saving!.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    private async Task<bool> StoreAsync(DocTab tab)
    {
        var document = tab.Document!;
        string? problem = null;
        await IdleAsync();
        if (document.IsSigned)
        {
            if (!await Dialogs.ConfirmAsync(this, "這份文件有數位簽章", "修改內容或加上標註會讓簽章失效，所以只能另存成新檔案，原檔不受影響。", "另存新檔", "取消")) return false;
            return await StoreAsAsync(tab);
        }
        if (Attachments.IsCopy(tab.Path) || document.IsIncomplete) return await StoreAsAsync(tab);
        try
        {
            Notify("儲存中…");
            await document.SaveAsync();
            Saved(tab, "已儲存");
            return true;
        }
        catch (BackupKeptException e) when (e.IsSaved)
        {
            ProblemLog.Report(ProblemStage.Save, e);
            Saved(tab, "已儲存");
            await ShowSavedBackupAsync(tab, e, saveAs: false);
            return true;
        }
        catch (BackupKeptException e)
        {
            ProblemLog.Report(ProblemStage.Save, e);
            problem = $"{e.Message}\n\n修改還在這裡，可以另存成新檔案。";
        }
        catch (FileChangedException e)
        {
            ProblemLog.Report(ProblemStage.Save, e);
            problem = "檔案在開啟之後被改過或移走了。為了不蓋掉別人的修改，請另存成新檔案。";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ProblemLog.Report(ProblemStage.Save, e);
            problem = $"無法寫回原檔，原檔沒有變動，修改也還在這裡。\n{Problems.Explain(e)}";
        }
        return await Dialogs.ConfirmAsync(this, "沒有儲存", $"{tab.Name}\n\n{problem}", "另存新檔", "返回") && await StoreAsAsync(tab);
    }

    private async Task<bool> StoreAsAsync(DocTab tab)
    {
        await FinishEditorAsync();
        await IdleAsync();
        var incomplete = tab.Document!.IsIncomplete;
        Task<bool> TakeIncompleteAsync() => Dialogs.ConfirmAsync(this, "內容可能不完整",
            $"{tab.Name}\n\n讀取這份檔案時連線中斷過，有些頁面或圖片可能沒讀到，所以不會存回原檔，原檔沒有變動。\n\n如果要保留剛才的修改，可以另存成新檔案，再和原檔核對。沒有要保留的修改時，請關閉頁籤後重新開啟。", "另存新檔", "返回");
        if (incomplete && !await TakeIncompleteAsync()) return false;
        string path;
        while (true)
        {
            if (await AskNewFileAsync(this, "另存新檔", Path.GetFileNameWithoutExtension(tab.Path) + "-修改", tab.Path) is not { } chosen) return false;
            path = chosen;
            if (_tabs.Any(t => t != tab && PageTools.SamePath(t.Path, path)))
            {
                await Dialogs.ShowAsync(this, "請換一個檔名", "這個檔案正在另一個頁籤開啟。");
                continue;
            }
            // This is also the way out when the original must stay: it is signed, or somebody else changed it.
            if (PageTools.SamePath(tab.Path, path) && await Task.Run(() => File.Exists(path)))
            {
                await Dialogs.ShowAsync(this, "請換一個檔名", "這是原來的檔案。另存新檔不會蓋掉原檔，請用另一個檔名。");
                continue;
            }
            try
            {
                Notify("儲存中…");
                await tab.Document!.SaveAsAsync(path, overwrite: true, evenIncomplete: incomplete);
                break;
            }
            catch (BackupKeptException e) when (e.IsSaved)
            {
                ProblemLog.Report(ProblemStage.Save, e);
                await ShowSavedBackupAsync(tab, e, saveAs: true);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ProblemLog.Report(ProblemStage.Save, e);
                // Only this attempt may have found out that the connection is gone. Another place would not help then.
                if (!incomplete && tab.Document!.IsIncomplete)
                {
                    if (!await TakeIncompleteAsync()) return false;
                    incomplete = true;
                    continue;
                }
                if (!await Dialogs.ConfirmAsync(this, "沒有儲存", $"{tab.Name}\n\n新檔沒有寫成，修改還在這裡。\n{Problems.Explain(e)}", "換個位置", "返回")) return false;
            }
        }
        tab.Path = path;
        Saved(tab, "已另存新檔");
        MakeOrdinary(tab);
        SaveState();
        return true;
    }

    // On Save As the tab still has its old name until the message is dismissed.
    private Task ShowSavedBackupAsync(DocTab tab, BackupKeptException error, bool saveAs) => saveAs
        ? Dialogs.ShowAsync(this, "已另存新檔，請再確認", error.Message)
        : Dialogs.ShowAsync(this, "已儲存，請再確認", $"{tab.Name}\n\n{error.Message}");

    private void Saved(DocTab tab, string message)
    {
        UpdateHeader(tab);
        UpdateCommands();
        Notify(message);
        if (!tab.Temporary) _ = Inbox?.SeenAsync(tab.Path);
    }

    /// <summary>Suggest only a local folder. Even probing a disconnected share can sign in.</summary>
    public static async Task<IStorageFolder?> FolderOfAsync(Window owner, string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        // Following links reads the disk too, so it is inside the same limit.
        var there = Task.Run(() => RequestConnections.IsLocalFile(path) && Directory.Exists(folder));
        return await Task.WhenAny(there, Task.Delay(2000)) == there && await there ? await owner.StorageProvider.TryGetFolderFromPathAsync(folder) : null;
    }

    /// <summary>Asks for a file name. Windows asks before an existing file is replaced.</summary>
    public static async Task<string?> AskNewFileAsync(Window owner, string title, string name, string? near, FilePickerFileType? kind = null)
    {
        var folder = near is null || Attachments.IsCopy(near) ? null : await FolderOfAsync(owner, near);
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title, SuggestedFileName = name, SuggestedStartLocation = folder, DefaultExtension = (kind ?? PdfFiles).Patterns![0][2..],
            ShowOverwritePrompt = true, FileTypeChoices = [kind ?? PdfFiles],
        });
        return file?.TryGetLocalPath();
    }

    // Folders

    private Task SearchFolderAsync()
    {
        if (OwnedWindows.OfType<FolderSearchWindow>().LastOrDefault() is { } open)
        {
            BringForward(open);
            return Task.CompletedTask;
        }
        var near = _current is { } tab && !Attachments.IsCopy(tab.Path) ? Path.GetDirectoryName(tab.Path) : null;
        ShowFolderSearch(near, _current?.Panel?.Search.Query ?? "");
        return Task.CompletedTask;
    }

    private void ShowFolderSearch(string? folder, string text)
    {
        var window = new FolderSearchWindow(folder, text);
        window.Chosen += ShowFound;
        window.Show(this);
    }

    /// <summary>Opens a file and goes to a place that was found in it.</summary>
    public void ShowFound(string path, SearchHit? hit, string text)
    {
        Open(path);
        if (hit is null || Find(path) is not { } tab) return;
        void Go()
        {
            SetPanel(true, PanelSection.Search);
            tab.Panel?.Search.Find(text, hit);
        }
        if (tab.View is not null) Go();
        else tab.WhenOpen = Go;
    }

    // Pages

    public static PageTools Tools { get; } = new(QpdfTool);
    private static Qpdf QpdfTool => Qpdf.Shared ??= new Qpdf(Path.Combine(AppContext.BaseDirectory, "qpdf", OperatingSystem.IsWindows() ? "qpdf.exe" : "qpdf"));

    private async Task MergeAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        var unsaved = _tabs.Where(t => t.IsModified).ToArray();
        if (unsaved.Length > 0 && !await MayUsePagesAsync(unsaved)) return;
        var start = _current?.Document is not null ? new[] { _current.Path } : [];
        await ShowMergeAsync(new MergeWindow(Tools, start));
    }

    private async Task ShowMergeAsync(MergeWindow window)
    {
        if (await window.ShowDialog<string?>(this) is { } output) await OpenNewestAsync(output);
    }

    private async Task SplitAsync()
    {
        if (await PagesReadyAsync() is not { } document) return;
        if (await new SplitWindow(Tools, document).ShowDialog<int?>(this) is { } count) Notify($"已拆分成 {count} 個檔案");
    }

    private async Task OrganizeAsync()
    {
        if (await PagesReadyAsync() is not { } document) return;
        if (await new OrganizeWindow(Tools, document).ShowDialog<string?>(this) is { } output) await OpenNewestAsync(output);
    }

    private async Task<PdfDocument?> PagesReadyAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        if (_current is not { Document: { } document } tab)
        {
            Notify("請先開啟一份 PDF");
            return null;
        }
        if (!document.CanChangePages)
        {
            await Dialogs.ShowAsync(this, "不允許變更頁面", "這份 PDF 的權限設定不允許拆分或重排頁面。");
            return null;
        }
        return !tab.IsModified || await MayUsePagesAsync([tab]) ? document : null;
    }

    /// <summary>Page tools read the files on disk, so unsaved changes would be missing.</summary>
    private async Task<bool> MayUsePagesAsync(IReadOnlyList<DocTab> unsaved)
    {
        if (!await Dialogs.ConfirmAsync(this, "請先儲存", $"{string.Join("、", unsaved.Select(t => t.Name))} 有還沒儲存的修改，要先儲存才能處理頁面。", "儲存並繼續", "取消")) return false;
        foreach (var tab in unsaved)
            if (!await SaveAsync(tab)) return false;
        return true;
    }

    // Word

    private async Task ToWordAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        if (_current is not { Document: { } document, View: { } view })
        {
            Notify("請先開啟一份 PDF");
            return;
        }
        await ShowWordAsync(document, view.CurrentPage);
    }

    private async Task ShowWordAsync(PdfDocument document, int page)
    {
        if (!document.CanCopyText)
        {
            await Dialogs.ShowAsync(this, "不允許複製內容", "這份 PDF 的權限設定不允許複製文字，所以不能轉成 Word。");
            return;
        }
        if (await new WordWindow(document, page).ShowDialog<WordFile?>(this) is not { } file) return;
        if (!await Dialogs.ConfirmAsync(this, "已轉成 Word", file.Summary, "用 Word 開啟", "關閉")) return;
        Process.Start(new ProcessStartInfo(file.Path) { UseShellExecute = true })?.Dispose();
    }

    // Two documents beside each other, and lists of what was marked

    internal bool HasUnsavedChanges(string path) =>
        _tabs.Any(t => (t.IsModified || t.IsSaving || _editing?.Tab == t) && PageTools.SamePath(t.Path, path));

    private Task CompareAsync()
    {
        if (OwnedWindows.OfType<CompareWindow>().LastOrDefault() is { } open) BringForward(open);
        else ShowComparison(_current?.Path);
        return Task.CompletedTask;
    }

    private CompareWindow ShowComparison(string? first)
    {
        var window = new CompareWindow(first, [.. _tabs.Select(t => t.Path)], HasUnsavedChanges);
        window.Show(this);
        return window;
    }

    private async Task ExportMarkupsAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        if (_current is not { Document: { } document })
        {
            Notify("請先開啟一份 PDF");
            return;
        }
        if (!document.CanCopyText)
        {
            await Dialogs.ShowAsync(this, "不允許複製內容", "這份 PDF 的權限設定不允許複製文字，所以不能匯出標註的原文。");
            return;
        }
        if (await new MarkupWindow(document).ShowDialog<WordFile?>(this) is not { } file) return;
        if (!await ConfirmMarkupExportAsync(file)) return;
        Process.Start(new ProcessStartInfo(file.Path) { UseShellExecute = true })?.Dispose();
    }

    private Task<bool> ConfirmMarkupExportAsync(WordFile file) =>
        Dialogs.ConfirmAsync(this, "已匯出", file.Summary, "開啟檔案", "關閉");

    // Many files

    private async Task BatchAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        string[] start = _current is { Document: not null } tab && !Attachments.IsCopy(tab.Path) ? [tab.Path] : [];
        await ShowBatchAsync(new BatchWindow(start, _state.Watermark));
    }

    private async Task ShowBatchAsync(BatchWindow window)
    {
        await window.ShowDialog(this);
        if (_state.Watermark == window.Watermark) return;
        _state.Watermark = window.Watermark;
        SaveState();
    }

    // Printing

    private async Task PrintAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        if (_current is not { Document: { } document, View: { } view } || _printing is not null || !OperatingSystem.IsWindows()) return;
        if (await new PrintWindow(document, view.CurrentPage, _state).ShowDialog<PrintJob?>(this) is not { } job) return;
        if (Printing.AskUser(TryGetPlatformHandle()?.Handle ?? 0) is not { } target) return;
        await PrintAsync(document, job, target, null);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task PrintAsync(PdfDocument document, PrintJob job, PrintTarget target, string? outputFile)
    {
        using var stop = _printing = new CancellationTokenSource();
        var total = job.Pages.Count;
        var clock = Stopwatch.StartNew();
        _cancelWork.IsVisible = true;
        UpdateCommands();
        Notify($"列印中 0 / {total}");
        try
        {
            var progress = new Progress<int>(n => { if (_printing is not null) Notify($"列印中 {n} / {total}"); });
            // Printing works on a copy, so that the tab can be closed or changed meanwhile.
            PdfDocument copy;
            try
            {
                copy = await document.CopyAsync();
            }
            catch
            {
                Printing.Close(target);
                throw;
            }
            try
            {
                if (job.Watermark is { } watermark)
                {
                    try { await AddWatermarkAsync(copy, watermark, job.Picture, job.Pages, stop.Token); }
                    catch
                    {
                        Printing.Close(target);
                        throw;
                    }
                }
                await Task.Run(() => Printing.PrintAsync(copy, job, target, outputFile, progress, stop.Token));
            }
            finally { await copy.CloseAsync(); }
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
            _cancelWork.IsVisible = false;
            UpdateCommands();
        }
    }

    // Program

    private async Task RegisterAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!await Dialogs.ConfirmAsync(this, "設為預設 PDF 程式",
                "FastPdf 會登記在你的 Windows 帳號（不影響其他人，也不需要系統管理員），接著開啟 Windows 設定。\n\n" +
                $"請在「.pdf」那一項選 FastPdf。\n\n程式位置：{Environment.ProcessPath}\n之後搬移資料夾，要再做一次。", "登記並開啟設定", "取消")) return;
        DefaultApp.Register(Environment.ProcessPath!);
        DefaultApp.OpenSettings();
    }

    private async Task UnregisterAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        DefaultApp.Unregister();
        await Dialogs.ShowAsync(this, "已取消", "FastPdf 的登記已移除。Windows 下次開 PDF 時會請你選擇程式。");
    }

    private async Task PreviewPaneAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (PreviewPane.Library is not { } library)
        {
            await Dialogs.ShowAsync(this, "缺少檔案", "找不到 FastPdfPreview.dll。請把下載的資料夾完整解壓縮後再試。");
            return;
        }
        const string title = "檔案總管與 Outlook 的預覽";
        if (PreviewPane.IsRegistered(library))
        {
            var note = PreviewPane.IsUsed() ? "目前由 FastPdf 顯示 PDF 預覽。" : NotUsed;
            if (PreviewPane.IsOnMachine() && PreviewPane.IsOldOnMachine())
            {
                switch (await Dialogs.ChooseAsync(this, title, $"{note}\n\n這台電腦共用的預覽元件還是舊版，沒有新版的修正。要更新嗎？Windows 會要求系統管理員同意。",
                    ("以後再說", 0, false), ("取消預覽功能", 1, false), ("更新", 2, true)))
                {
                    case 1: await RemovePreviewAsync(); break;
                    case 2: await AddPreviewAsync(library); break;
                }
                return;
            }
            if (PreviewPane.IsOnMachine())
            {
                if (await Dialogs.ConfirmAsync(this, title, $"{note}\n\n要取消嗎？取消後會改回原本的預覽程式。", "取消預覽功能", "保留")) await RemovePreviewAsync();
                return;
            }
            switch (await Dialogs.ChooseAsync(this, title, $"{note}\n\nOutlook 可能還看不到預覽。{OutlookNeeds}",
                ("關閉", 0, false), ("取消預覽功能", 1, false), ("讓 Outlook 也能預覽", 2, true)))
            {
                case 1: await RemovePreviewAsync(); break;
                case 2: await AddPreviewAsync(library); break;
            }
            return;
        }
        if (await Dialogs.ConfirmAsync(this, title,
                "啟用後，在檔案總管或傳統版 Outlook 點一下 PDF，預覽窗格就會顯示內容，不必開啟檔案。隨時可以在這裡取消。\n\n" +
                (PreviewPane.IsOnMachine() ? "" : OutlookNeeds + "\n\n") +
                $"程式位置：{Path.GetDirectoryName(library)}\n之後搬移資料夾，要再啟用一次。", "啟用", "不要")) await AddPreviewAsync(library);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task AddPreviewAsync(string library)
    {
        if (PreviewPane.IsOnServer(library))
        {
            await Dialogs.ShowAsync(this, "請先複製到這台電腦", "FastPdf 現在放在網路位置，其他人可能換掉裡面的檔案，所以不能從這裡啟用預覽。\n\n請把整個資料夾複製到這台電腦，再從那裡開啟 FastPdf 啟用。");
            return;
        }
        PreviewPane.Register(library);
        var outlook = PreviewPane.IsOnMachine() && !PreviewPane.IsOldOnMachine() || await PreviewPane.RunAsAdministratorAsync(PreviewPane.InstallCommand) && PreviewPane.IsOnMachine();
        if (!outlook && PreviewPane.IsOnMachine())
        {
            await Dialogs.ShowAsync(this, "預覽元件還沒更新", $"系統管理員的步驟沒有完成，所以 Outlook 仍然使用舊版的元件。可以在這裡再試一次，或請公司的資訊人員以系統管理員身分執行：\n\n\"{Environment.ProcessPath}\" {PreviewPane.InstallCommand}");
            return;
        }
        await Dialogs.ShowAsync(this, outlook ? "預覽功能已啟用" : "檔案總管可以預覽，Outlook 還不行",
            (PreviewPane.IsUsed() ? "" : NotUsed + "\n\n") + "檔案總管：按 Alt+P 開啟預覽窗格，再點 PDF。\n" +
            (outlook ? "Outlook：請先完全關閉再重新開啟，然後點一下附件。"
                : $"Outlook：系統管理員的步驟沒有完成。可以在這裡再試一次，或請公司的資訊人員以系統管理員身分執行：\n\n\"{Environment.ProcessPath}\" {PreviewPane.InstallCommand}"));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task RemovePreviewAsync()
    {
        PreviewPane.Unregister();
        if (PreviewPane.IsOnMachine() && !await PreviewPane.RunAsAdministratorAsync(PreviewPane.RemoveCommand))
            await Dialogs.ShowAsync(this, "已取消預覽功能", "已改回原本的預覽程式。整台電腦的登記需要系統管理員才能移除，留著不會影響使用。");
        else Notify("已取消預覽功能");
    }

    private const string OutlookNeeds = "Outlook 只使用登記在整台電腦的預覽器，所以 Windows 會要求系統管理員同意，只需要一次。";
    private const string NotUsed = "預覽功能已登記，但 Windows 目前仍使用預設 PDF 程式自己的預覽。請先把 FastPdf 設為預設 PDF 程式。";

    private Task AboutAsync()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        return Dialogs.ShowAsync(this, "關於 FastPdf",
            $"FastPdf {version?.ToString(4)}\n\nPDF 顯示：PDFium（BSD 授權）\n頁面處理：qpdf（Apache 2.0 授權）\n介面：Avalonia（MIT 授權）\n文字辨識：ONNX Runtime（MIT 授權）、PaddleOCR 模型（Apache 2.0 授權）\n\n程式不會連上網路，也不會把文件傳到任何地方。");
    }

    private async Task ScrollTestAsync()
    {
        if (CurrentView is not { } view) return;
        Notify("捲動測試中，請先不要操作");
        var r = await MeasureScrollAsync(view, 10);
        await Dialogs.ShowAsync(this, "捲動測試結果",
            $"最長停頓：{r.LongestGapMs:F0} 毫秒（目標 100 以下）\n超過 100 毫秒的次數：{r.GapsOver100Ms}\n" +
            $"每秒畫面數：{r.Frames / r.Seconds:F0}\n頁面還沒畫好的比例：{r.BlankPercent:F1}%");
    }

    public static async Task<ScrollResult> MeasureScrollAsync(PdfView view, int seconds)
    {
        var r = await view.MeasureScrollAsync(TimeSpan.FromSeconds(seconds), 2500);
        Timing.Log(string.Create(CultureInfo.InvariantCulture, $"scroll longest gap {r.LongestGapMs:F0} ms, over 100 ms {r.GapsOver100Ms}, {r.Frames / r.Seconds:F0} frames/s, blank {r.BlankPercent:F1}%"));
        return r;
    }

    private async Task ShowLogAsync()
    {
        // Keep the recovery instructions available even if the older timing log is very large or locked.
        var recent = "尚無時間紀錄。";
        try
        {
            if (ProblemLog.CanStore(Timing.LogPath) && File.Exists(Timing.LogPath))
            {
                await using var file = new FileStream(Timing.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                file.Position = Math.Max(file.Length - 8192, 0);
                using var reader = new StreamReader(file);
                if (file.Position > 0) await reader.ReadLineAsync();
                var tail = await reader.ReadToEndAsync();
                if (!string.IsNullOrWhiteSpace(tail))
                    recent = string.Join('\n', tail.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).TakeLast(12));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            recent = "目前無法讀取時間紀錄。";
        }
        await Dialogs.ShowAsync(this, "時間與錯誤紀錄",
            "分析錯誤時，請在檔案總管開啟 %LOCALAPPDATA%\\FastPdf，取出 errors.log。\n" +
            "較早的紀錄可能在 errors.previous.log。沒有發生錯誤時可能沒有這些檔案。\n請勿傳送整個資料夾。\n\n" +
            $"最近的時間紀錄\n{recent}\n\n時間紀錄檔案位置　{Timing.LogPath}");
    }
}
