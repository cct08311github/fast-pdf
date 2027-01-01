using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastPdf.Engine;
using FastPdf.Ocr;

namespace FastPdf.App;

/// <summary>Changing what is on a page: its own text and pictures, added text, form fields and watermarks.</summary>
internal sealed partial class MainWindow
{
    /// <summary>
    /// Keep the control (including its text and handlers) until the change has succeeded.
    /// </summary>
    private sealed record Editing(DocTab Tab, Control Card, Func<Task> Keep, Func<Task>? Remove = null);

    private readonly SemaphoreSlim _changing = new(1, 1);
    private readonly TextBlock _editHint = Look.Label();
    private readonly Border _editBar;
    private Editing? _editing;
    private TaskCompletionSource<bool>? _committing;

    /// <summary>The card or box that is open.</summary>
    public Control? OpenCard => _committing is null ? _editing?.Card : null;

    /// <summary>The last press on a page closed a card. With tools that put something new on the page, that is all it does.</summary>
    private bool _clickEndedCard;

    // A later press, Escape, a tab switch or a new card supersedes a click that is still waiting.
    private int _annotationPick;

    private async Task PickAnnotationAsync(DocTab tab, PdfAnnotation annotation, bool reveal = false, bool reload = false)
    {
        if (_current != tab || _windowClosed || _closing is not null || tab is not { Document: { } document, View: { } view }) return;
        var pick = ++_annotationPick;
        bool StillWanted() => pick == _annotationPick && !_windowClosed && _closing is null && _editing is null
            && _current == tab && tab.Document == document && tab.View == view;

        if (reload || _editing is not null || _changing.CurrentCount == 0)
        {
            // A page press already started the submission. Its release must not retry a failed draft.
            if (_committing is { } pending)
            {
                if (!await pending.Task) return;
            }
            else if (reveal) await FinishEditorAsync();
            await IdleAsync();
            if (!StillWanted()) return;

            // The previous card may have changed or removed the annotation under the pointer.
            var items = await document.GetItemsAsync(annotation.Page, PdfPriority.Visible);
            if (!StillWanted() || items.Annotations.FirstOrDefault(a => a.Index == annotation.Index) is not { } current) return;
            annotation = current;
        }
        if (reveal) view.BringIntoView(annotation.Page, annotation.Bounds);
        EditAnnotation(tab, annotation);
    }

    // The card

    /// <summary>False when the user went to another tab in the meantime. A card that is still open is finished first.</summary>
    private bool Open(Editing editing, Rect anchor, bool exactly = false)
    {
        if (_current != editing.Tab || _editing is not null) return false;
        _annotationPick++;
        _editing = editing;
        var card = editing.Card;
        if (card is Card { } own)
        {
            own.Done += () => _ = RunSafely(FinishEditorAsync);
            own.Cancelled += () => { CloseCard(); editing.Tab.View?.Focus(); };
            own.Removed += () => _ = RunSafely(RemoveEditedAsync);
        }
        Grid.SetColumn(card, 1);
        // Styles only apply to controls that are in the window, so it goes in before it is measured.
        _body.Children.Add(card);
        Place(card, anchor, exactly);
        return true;
    }

    /// <summary>Puts a card under what it is about, or above it when there is no room.</summary>
    private void Place(Control card, Rect anchor, bool exactly)
    {
        card.Measure(Size.Infinity);
        var (room, size) = (_host.Bounds.Size, card.DesiredSize.Deflate(card.Margin));
        var below = anchor.Bottom + 10;
        var top = exactly ? anchor.Y : below + size.Height <= room.Height ? below : Math.Max(4, anchor.Y - size.Height - 10);
        card.Margin = new Thickness(Math.Clamp(anchor.X, 4, Math.Max(4, room.Width - size.Width - 4)), Math.Min(top, Math.Max(4, room.Height - size.Height - 4)), 0, 0);
    }

    private void CloseCard()
    {
        if (_committing is not null) return;
        DismissCard();
    }

    private void DismissCard()
    {
        if (_editing is not { } editing) return;
        _editing = null;
        _body.Children.Remove(editing.Card);
        if (editing.Tab.View is not { } view) return;
        view.Choose(null);
        view.Draft = null;
        view.ShowFrame(0, null);
    }

    /// <summary>Closes the card and keeps what was typed.</summary>
    public Task FinishEditorAsync() => CommitEditorAsync(remove: false);

    public Task RemoveEditedAsync() => CommitEditorAsync(remove: true);

    private async Task CommitEditorAsync(bool remove)
    {
        if (_committing is { } pending)
        {
            // Save, close and another click must all observe the same outcome.
            if (!await pending.Task || _editing is not null) throw new OperationCanceledException();
            return;
        }
        if (_editing is not { } editing || (remove ? editing.Remove : editing.Keep) is not { } work) return;
        var done = _committing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var kept = false;
        try
        {
            editing.Card.IsVisible = false;
            await work();
            if (_editing != editing) throw new OperationCanceledException();
            DismissCard();
            kept = true;
        }
        catch
        {
            // Even a synchronous failure can have started in Show, just before it switches tabs.
            await Task.Yield();
            if (_editing == editing && _tabs.Contains(editing.Tab))
            {
                if (_current != editing.Tab) Show(editing.Tab);
                editing.Card.IsVisible = true;
                editing.Card.Focus();
            }
            throw;
        }
        finally
        {
            _committing = null;
            done.SetResult(kept);
        }
    }

    // Changes

    /// <summary>Waits until no change is on its way.</summary>
    private async Task IdleAsync()
    {
        await _changing.WaitAsync();
        _changing.Release();
    }

    /// <summary>Makes changes one after another, and says so when one takes a while.</summary>
    private async Task ChangeAsync(DocTab tab, Func<PdfDocument, Task<PageChange?>> work)
    {
        await _changing.WaitAsync();
        var slow = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        slow.Tick += (_, _) => { slow.Stop(); Notify("修改中…"); };
        slow.Start();
        try
        {
            if (tab.Document is not { } document || !_tabs.Contains(tab)) return;
            if (await work(document) is { } change) Edited(tab, change);
        }
        finally
        {
            if (!slow.IsEnabled && _status.Text == "修改中…") _notice.IsVisible = _printing is not null;
            slow.Stop();
            _changing.Release();
        }
    }

    private Task ChangeAsync(DocTab tab, int page, Func<PdfDocument, Task> work) => ChangeAsync(tab, async document =>
    {
        await work(document);
        return new PageChange(page, false);
    });

    private void Edited(DocTab tab, PageChange change)
    {
        if (change.AllPages)
        {
            tab.View?.AllPagesChanged();
            tab.Panel?.AllPagesChanged();
        }
        else
        {
            tab.View?.PageChanged(change.Page);
            tab.Panel?.PageChanged(change.Page);
        }
        UpdateHeader(tab);
        UpdateCommands();
    }

    // Edit tools

    private const string ContentHint = "點一下文字可以修改，點一下圖片可以移動、縮放或刪除", TextHint = "在要加文字的地方點一下，或拖出一個範圍",
        CoverHint = "拖曳框住要蓋掉的內容，或點一下整行，再輸入新的文字";

    private StackPanel? _redactionTools;

    private Border EditBar()
    {
        var end = new Button { Classes = { "quiet" }, Content = "結束編輯（Esc）", Padding = new Thickness(12, 4) };
        end.Click += (_, _) => _ = RunSafely(async () => { await FinishEditorAsync(); SetEditTool(EditTool.None); });
        _again.Click += (_, _) => _ = RunSafely(async () => { await FinishEditorAsync(); SetEditTool(EditTool.Stamp); });
        _redactionTools = RedactionTools();
        return new Border
        {
            Background = Look.Marker, Padding = new Thickness(14, 4), IsVisible = false,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, Children = { _editHint, _redactionTools, _again, end } },
        };
    }

    public async Task StartEditingAsync(EditTool tool)
    {
        await FinishEditorAsync();
        if (await EditableAsync() is null) return;
        _stamp = null;
        SetTool(null);
        SetEditTool(tool);
    }

    /// <summary>The current tab when its content may be changed. Otherwise the user hears why not.</summary>
    private async Task<DocTab?> EditableAsync()
    {
        if (_current is not { Document: { } document } tab)
        {
            Notify("請先開啟一份 PDF");
            return null;
        }
        if (document.CanEditContent) return tab;
        await Dialogs.ShowAsync(this, "不允許修改內容", "這份 PDF 的權限設定不允許修改內容。");
        return null;
    }

    private EditTool _editTool;

    public void SetEditTool(EditTool tool)
    {
        _editTool = tool;
        foreach (var tab in _tabs)
        {
            if (tab.View is not { } view) continue;
            view.StampSize = _stamp is { } stamp ? new Size(stamp.Width, stamp.Height) : default;
            view.EditTool = tab == _current && tab.Document!.CanEditContent ? tool : EditTool.None;
        }
        if (tool is not (EditTool.Stamp or EditTool.Content)) _stamp = null;
        _again.IsVisible = _stamp is not null && tool == EditTool.Content;
        _editBar.IsVisible = tool != EditTool.None;
        _editHint.Text = tool switch { EditTool.Content => ContentHint, EditTool.Text => TextHint, EditTool.Cover => CoverHint, EditTool.Redact => RedactHint, EditTool.Stamp => StampHint, _ => "" };
        _redactionTools!.IsVisible = tool == EditTool.Redact;
        CurrentView?.Focus();
        UpdateCommands();
    }

    /// <summary>A click with an edit tool. The page is read again, because the change before this one may just have ended.</summary>
    public async Task EditAtAsync(DocTab tab, int page, Point at)
    {
        var ended = _clickEndedCard;
        if (_editing is not null) await FinishEditorAsync();
        await IdleAsync();
        if (tab is not { Document: { } document, View: { } view } || _current != tab) return;
        var tool = view.EditTool;
        if (ended && tool != EditTool.Content) return;
        if (tool == EditTool.Redact)
        {
            await MarkAtAsync(tab, page, at);
            return;
        }
        if (tool == EditTool.Stamp)
        {
            await StampAtAsync(tab, page, at);
            return;
        }
        if (tool == EditTool.Text)
        {
            var room = document.PageSizes[page].Width - at.X - 24;
            var (size, color, bold) = _state.Text;
            // The first line is around the pointer.
            var box = new PageRect(at.X, Math.Max(0, at.Y - size * 0.7), Math.Clamp(room, 60, 260), size * Fonts.LineHeight);
            OpenPlaced(tab, new PlacedText(page, "", box, "", size, color, null, bold), null);
            return;
        }
        var content = await document.GetContentAsync(page);
        if (_current != tab) return;
        if (tool == EditTool.Cover)
        {
            if (PdfView.LineAt(content, at) is { } covered) await CoverAsync(tab, page, Around(covered.Bounds));
            else Notify("請拖曳框住要蓋掉的內容");
            return;
        }
        if (PdfView.PlacedAt(content, at) is { } placed) OpenPlaced(tab, placed, placed);
        else if (PdfView.LineAt(content, at) is { } line) OpenLine(tab, line);
        else if (PdfView.ImageAt(content, at) is { } image)
        {
            if (PdfView.FillsPage(image, document.PageSizes[page])) Notify("這一頁是整張圖片（例如掃描檔），不能直接改字。可以用「遮蓋再重打」。");
            else OpenImage(tab, image);
        }
        else if (content.Lines.Count == 0) Notify("這一頁沒有可以直接修改的文字。可以用「遮蓋再重打」或「加文字」。");
    }

    private static PageRect Around(PageRect r) => new(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2);

    private void OpenLine(DocTab tab, TextLine line)
    {
        var view = tab.View!;
        var original = line.Text.Trim();
        var card = new LineCard(original, line.Bounds.Width * view.PointsToScreen);
        // The spaces at both ends are not shown, but they stay.
        Task Change(string text) => ChangeAsync(tab, line.Page, d => d.ChangeLineAsync(line, text.Length == 0 ? "" : line.Text.Replace(original, text, StringComparison.Ordinal), Fonts.Choose));
        if (!Open(new Editing(tab, card, async () =>
        {
            var text = card.Text.Trim();
            if (text == original) return;
            try { await Change(text); }
            catch (ContentChangeException e)
            {
                ProblemLog.Report(ProblemStage.Tool, e);
                if (!await Dialogs.ConfirmAsync(this, "這一行不能直接修改", $"{e.Message}\n\n要改用「遮蓋再重打」嗎？會蓋住這一行，再放上你輸入的文字。", "遮蓋再重打", "取消") ||
                    tab.Document is not { } document || !_tabs.Contains(tab)) throw new OperationCanceledException();
                var cover = await PrepareCoverAsync(document, line.Page, Around(line.Bounds), text);
                if (!_tabs.Contains(tab)) throw new OperationCanceledException();
                if (_current != tab) Show(tab);
                DismissCard();
                OpenPlaced(tab, cover, null);
            }
        }, () => Change("")), view.ToScreen(line.Page, line.Bounds))) return;
        view.ShowSpot(line.Page, line.Bounds);
    }

    private void OpenImage(DocTab tab, PageImage image)
    {
        var view = tab.View!;
        if (!Open(new Editing(tab, new ImageCard(), () => Task.CompletedTask, () => ChangeAsync(tab, image.Page, d => d.RemoveImageAsync(image))),
            view.ToScreen(image.Page, image.Bounds))) return;
        view.ShowFrame(image.Page, image.Bounds, keepsShape: true);
        view.Focus();
    }

    /// <summary>Moves or stretches a picture or added text.</summary>
    public async Task DragAsync(DocTab tab, int page, PageRect from, PageRect to)
    {
        await IdleAsync();
        if (tab is not { Document: { } document, View: { } view }) return;
        try
        {
            var content = await document.GetContentAsync(page);
            if (content.Placed.FirstOrDefault(p => Near(p.Bounds, from)) is { } placed)
            {
                var stretched = Math.Abs(to.Width - from.Width) > 0.5 || Math.Abs(to.Height - from.Height) > 0.5;
                var (item, runs) = Arrange(placed with { Bounds = to }, stretched ? to.Height : placed.Bounds.Height);
                await ChangeAsync(tab, page, d => d.ChangePlacedAsync(placed, item, runs));
            }
            else if (content.Images.FirstOrDefault(i => Near(i.Bounds, from)) is { } image) await ChangeAsync(tab, page, d => d.MoveImageAsync(image, to));
        }
        finally
        {
            if (_editing is null) view.ShowFrame(0, null);
        }
    }

    private static bool Near(PageRect a, PageRect b) =>
        Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) + Math.Abs(a.Width - b.Width) + Math.Abs(a.Height - b.Height) < 0.5;

    // Added text

    /// <summary>
    /// Breaks the text into lines. Added text is as high as its lines. An area that covers something never gets smaller
    /// than what it has to cover.
    /// </summary>
    private static (PlacedText Item, IReadOnlyList<PlacedRun> Runs) Arrange(PlacedText item, double cover)
    {
        if (item.Text.Trim().Length == 0) return (item with { Bounds = item.Bounds with { Height = item.Cover is null ? item.Size * Fonts.LineHeight : cover } }, []);
        var (runs, height) = Fonts.Layout(item.Text, item.Size, item.Bold, item.Bounds.Width);
        if (item.Cover is null) return (item with { Bounds = item.Bounds with { Height = height } }, runs);
        return (item with { Bounds = item.Bounds with { Height = Math.Max(cover, item.Top + height) } }, [.. runs.Select(r => r with { Y = r.Y + item.Top })]);
    }

    private void OpenPlaced(DocTab tab, PlacedText item, PlacedText? old)
    {
        var view = tab.View!;
        var cover = item.Bounds.Height;
        var card = new PlacedCard(item, old is null);
        void Preview()
        {
            // The text box tells about its last change a moment later, when the card may be closed.
            if (_editing?.Card != card) return;
            try
            {
                var (now, runs) = Arrange(card.Apply(item), cover);
                var grown = now.Bounds != view.Draft?.Item.Bounds;
                view.Draft = new Draft(now, runs, old?.Bounds);
                if (grown) Place(card, view.ToScreen(now.Page, now.Bounds), false);
            }
            catch (InvalidOperationException e) { Notify(e.Message); }
        }
        card.Edited += Preview;
        if (!Open(new Editing(tab, card, async () =>
        {
            var (now, runs) = Arrange(card.Apply(item), cover);
            _state.Text = now.Cover is null ? (now.Size, now.Color, now.Bold) : _state.Text;
            if (old is null)
            {
                if (now.Cover is not null || runs.Count > 0) await ChangeAsync(tab, now.Page, d => d.PlaceTextAsync(now, runs));
            }
            else if (runs.Count == 0 && now.Cover is null) await ChangeAsync(tab, now.Page, d => d.ChangePlacedAsync(old, null, []));
            else if (now != old) await ChangeAsync(tab, now.Page, d => d.ChangePlacedAsync(old, now, runs));
        }, old is null ? null : () => ChangeAsync(tab, old.Page, d => d.ChangePlacedAsync(old, null, []))), view.ToScreen(item.Page, item.Bounds))) return;
        if (old is not null) view.ShowFrame(old.Page, old.Bounds);
        Preview();
    }

    private async Task AreaDrawnAsync(DocTab tab, int page, PageRect area)
    {
        await IdleAsync();
        if (tab.View is not { } view || _current != tab) return;
        if (view.EditTool == EditTool.Redact)
        {
            Mark(tab, [new RedactionArea(page, area)]);
            return;
        }
        if (view.EditTool == EditTool.Cover)
        {
            await CoverAsync(tab, page, area);
            return;
        }
        var (size, color, bold) = _state.Text;
        OpenPlaced(tab, new PlacedText(page, "", area with { Width = Math.Max(area.Width, size * 1.5) }, "", size, color, null, bold), null);
    }

    /// <summary>Covers an area in the color of its background, and starts with the words that are under it.</summary>
    public async Task CoverAsync(DocTab tab, int page, PageRect area, string? text = null)
    {
        if (tab is not { Document: { } document }) return;
        var cover = await PrepareCoverAsync(document, page, area, text);
        if (_current == tab && tab.Document == document) OpenPlaced(tab, cover, null);
    }

    private async Task<PlacedText> PrepareCoverAsync(PdfDocument document, int page, PageRect area, string? text)
    {
        var lines = (await document.GetContentAsync(page)).Lines
            .Where(l => l.Bounds.Y + l.Bounds.Height / 2 is var middle && middle > area.Y && middle < area.Y + area.Height &&
                        l.Bounds.X < area.X + area.Width && l.Bounds.X + l.Bounds.Width > area.X).OrderBy(l => l.Bounds.Y).ThenBy(l => l.Bounds.X).ToArray();
        if (text is null && document.CanCopyText)
        {
            var words = new List<string>();
            foreach (var line in lines)
            {
                if (line.Bounds.X >= area.X - 1 && line.Bounds.X + line.Bounds.Width <= area.X + area.Width + 1)
                {
                    words.Add(line.Text.Trim());
                    continue;
                }
                var middle = line.Bounds.Y + line.Bounds.Height / 2;
                var range = await document.SelectTextAsync(page, (Math.Max(area.X, line.Bounds.X), middle), (Math.Min(area.X + area.Width, line.Bounds.X + line.Bounds.Width), middle));
                if (range is not null) words.Add((await document.GetTextAsync(range)).ReplaceLineEndings(" ").Trim());
            }
            text = string.Join('\n', words);
        }
        var like = lines.FirstOrDefault();
        var bold = like?.FontName.Contains("Bold", StringComparison.OrdinalIgnoreCase) == true;
        // Without any text there, the last size is as good as any.
        var size = like?.FontSize ?? Math.Min(_state.Text.Size, area.Height / Fonts.LineHeight);
        // The font is not always the same one. A little smaller is better than an extra line.
        var widest = (text ?? "").Split('\n').Max(l => Fonts.WidthOf(l, bold));
        if (widest * size > area.Width) size = Math.Max(size * 0.7, area.Width / widest - 0.05);
        size = Math.Clamp(Math.Round(size - 0.05, 1), 4, 200);
        // New words stand where the old ones stood.
        var top = like is not null && like.Baseline > like.Bounds.Y && like.Baseline < like.Bounds.Y + like.Bounds.Height * 1.3
            ? like.Baseline - area.Y - Fonts.FirstBaseline * size : Math.Max(0, (area.Height - Fonts.LineHeight * size) / 2);
        return new PlacedText(page, "", area, text ?? "", size, like?.Color ?? new PdfColor(0, 0, 0), await BackgroundAsync(document, page, area), bold, top);
    }

    /// <summary>The most common color of an area, which is the paper and not the letters.</summary>
    private static async Task<PdfColor> BackgroundAsync(PdfDocument document, int page, PageRect area)
    {
        const int most = 400;
        var size = document.PageSizes[page];
        var (width, height) = ((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height));
        var (left, top) = (Math.Clamp((int)area.X, 0, width - 1), Math.Clamp((int)area.Y, 0, height - 1));
        var (w, h) = (Math.Clamp((int)area.Width, 1, Math.Min(most, width - left)), Math.Clamp((int)area.Height, 1, Math.Min(most, height - top)));
        var pixels = GC.AllocateArray<uint>(w * h, pinned: true);
        await document.RenderAsync(page, new RenderArea(width, height, left, top, w, h), Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), w * 4, PdfPriority.Visible, annotations: false);
        var color = pixels.GroupBy(p => p & 0xFFFFFF).MaxBy(g => g.Count())!.Key;
        return new PdfColor((byte)(color >> 16), (byte)(color >> 8), (byte)color);
    }

    // Forms

    public async Task FillAsync(DocTab tab, FormField field)
    {
        await IdleAsync();
        if (tab is not { Document: { } document, View: { } view } || _current != tab) return;
        if ((await document.GetFieldsAsync(field.Page)).FirstOrDefault(f => f.Index == field.Index) is not { } now || _current != tab) return;
        switch (now.Kind)
        {
            case FieldKind.CheckBox or FieldKind.Radio:
                await ChangeAsync(tab, d => FillOne(d, now, () => d.ToggleFieldAsync(now)));
                break;
            case FieldKind.Text:
                OpenField(tab, now);
                break;
            default:
                ShowOptions(tab, now, view);
                break;
        }
    }

    /// <summary>Fields with the same name can be on other pages too, so after a change all pages are drawn again.</summary>
    private static async Task<PageChange?> FillOne(PdfDocument document, FormField field, Func<Task> work)
    {
        await work();
        return new PageChange(field.Page, true);
    }

    private void OpenField(DocTab tab, FormField field)
    {
        var view = tab.View!;
        view.BringIntoView(field.Page, field.Bounds);
        var place = view.ToScreen(field.Page, field.Bounds);
        var box = new FieldBox(field, place, view.Zoom);
        box.Done += () => _ = RunSafely(FinishEditorAsync);
        box.Cancelled += () => { CloseCard(); view.Focus(); };
        box.Moved += step => _ = RunSafely(async () =>
        {
            await FinishEditorAsync();
            await IdleAsync();
            var fields = await tab.Document!.GetFieldsAsync(field.Page);
            FormField[] order = [.. fields.Where(f => f is { Kind: FieldKind.Text, ReadOnly: false })];
            var at = Array.FindIndex(order, f => f.Index == field.Index) + step;
            if (at >= 0 && at < order.Length && _current == tab) OpenField(tab, order[at]);
        });
        Open(new Editing(tab, box, async () =>
        {
            var text = (box.Text ?? "").ReplaceLineEndings("\n");
            if (text != field.Value.ReplaceLineEndings("\n")) await ChangeAsync(tab, d => FillOne(d, field, () => d.SetFieldTextAsync(field, text)));
            if (_current == tab) view.Focus();
        }), place, exactly: true);
    }

    private void ShowOptions(DocTab tab, FormField field, PdfView view)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
        for (var i = 0; i < field.Options.Count; i++)
        {
            var option = i;
            var chosen = field.Selected.Contains(i);
            // Several can be on in some lists; there a click switches one of them.
            int[] next = !field.ManySelected ? [option] : chosen ? [.. field.Selected.Where(s => s != option)] : [.. field.Selected, option];
            var entry = MenuEntry((chosen ? "✓ " : "　 ") + SafeText.Line(field.Options[i]), () => ChangeAsync(tab, d => FillOne(d, field, () => d.SetFieldOptionsAsync(field, next))));
            menu.Items.Add(entry);
        }
        if (field.CanType)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuEntry("輸入其他內容…", () => { OpenField(tab, field); return Task.CompletedTask; }));
        }
        menu.ShowAt(view, showAtPointer: true);
    }

    // Text in scans

    private async Task ReadScansAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        if (await EditableAsync() is not { Document: { } document, View: { } view } tab) return;
        if (await new ReadScansWindow(document, view.CurrentPage).ShowDialog<ReadResult?>(this) is not { } result) return;
        if (result.PagesRead > 0) Edited(tab, new PageChange(view.CurrentPage, true));
        await Dialogs.ShowAsync(this, result.PagesRead > 0 ? "辨識完成" : ScanNotes.IsUnread(result) ? "沒有加入文字" : "沒有找到文字", ReadScansWindow.Describe(result));
    }

    /// <summary>Reads pages without asking.</summary>
    public async Task<ReadResult> ReadScansAsync(DocTab tab, IReadOnlyList<int> pages)
    {
        ReadResult? result = null;
        await ChangeAsync(tab, async document =>
        {
            result = await DocumentReader.ReadAsync(document, pages);
            return new PageChange(pages[0], true);
        });
        return result!;
    }

    // Watermarks

    private async Task AddWatermarkAsync()
    {
        await FinishEditorAsync();
        await IdleAsync();
        if (await EditableAsync() is not { Document: { } document, View: { } view } tab) return;
        if (await new WatermarkWindow(document, view.CurrentPage, _state.Watermark, choosePages: true).ShowDialog<WatermarkChoice?>(this) is not { } choice) return;
        _state.Watermark = choice.Settings;
        SaveState();
        await WatermarkAsync(tab, choice);
        Notify("已加上浮水印。確認後請儲存，或另存新檔保留原檔。");
    }

    public Task WatermarkAsync(DocTab tab, WatermarkChoice choice) => ChangeAsync(tab, async document =>
    {
        await AddWatermarkAsync(document, choice.Settings, choice.Picture, choice.Pages, CancellationToken.None);
        return new PageChange(choice.Pages[0], true);
    });

    private static async Task AddWatermarkAsync(PdfDocument document, WatermarkSettings settings, WatermarkImage? picture, IEnumerable<int> pages, CancellationToken ct)
    {
        var layout = await Task.Run(() => Watermarks.Prepare(settings, picture), ct);
        await document.AddWatermarkAsync(layout, [.. pages.Distinct()], settings.Under, ct);
    }
}
