using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FastPdf.Engine;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

internal sealed partial class MainWindow
{
    /// <summary>Runs on the saved copy in TryFeatures. Return it to its saved state before moving on.</summary>
    internal async Task CheckAnnotationEditingAsync(IReadOnlyList<PdfAnnotation> annotations)
    {
        var (tab, document, view) = (CurrentTab!, CurrentDocument!, CurrentView!);
        var note = annotations.Single(a => a.Kind == AnnotationKind.Note);
        var highlight = annotations.Single(a => a.Kind == AnnotationKind.Highlight);
        async Task<PdfAnnotation> Read(PdfAnnotation original) =>
            (await document.GetItemsAsync(original.Page)).Annotations.Single(a => a.Index == original.Index);

        EditAnnotation(tab, note);
        var card = (AnnotationEditor)OpenCard!;
        card.GetVisualDescendants().OfType<TextBox>().Single().Text = "修改筆記";
        var colors = card.GetVisualDescendants().OfType<Swatches>().Single();
        colors.Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var choice = card.Result();
        Expect(choice.Color is not null && choice.Text != note.Contents, "The test did not change both fields.");
        await FinishEditorAsync();
        var changed = await Read(note);
        Expect(changed.Color == choice.Color && changed.Contents == choice.Text, "The card did not apply both fields.");
        await UndoAsync();
        var original = await Read(note);
        Expect(original.Color == note.Color && original.Contents == note.Contents && !document.IsModified,
            "Undoing a single card did not restore both fields.");
        await RedoAsync();
        var repeated = await Read(note);
        Expect(repeated.Color == choice.Color && repeated.Contents == choice.Text, "Redo did not restore both fields.");
        await UndoAsync();

        // Hold the change until after the second annotation has been clicked, regardless of the speed of PDFium.
        EditAnnotation(tab, highlight);
        OpenCard!.GetVisualDescendants().OfType<TextBox>().Single().Text = "標記說明";
        await _changing.WaitAsync();
        Task<bool> committed;
        try
        {
            view.ClickAnnotationForTest(note);
            committed = _committing?.Task ?? throw new InvalidOperationException("The click did not start a submission.");
            Expect(!committed.IsCompleted && OpenCard is null, "The first card was not committing.");
        }
        finally { _changing.Release(); }
        Expect(await committed.WaitAsync(TimeSpan.FromSeconds(10)), "The first card did not commit.");
        Expect((await Read(highlight)).Contents == "標記說明", "The first card lost its changes.");
        await Until(() => OpenCard is AnnotationEditor, "The annotation clicked during submission did not open.");
        Expect(((AnnotationEditor)OpenCard!).Result().Text == note.Contents, "The wrong annotation opened.");
        await FinishEditorAsync();
        await UndoAsync();
        Expect(!document.IsModified, "Undo did not return the annotations to their saved state.");

        // The first card can finish between pressing and releasing the mouse on the same page.
        await view.ClickBeforeReloadForTestAsync(this, note, async press =>
        {
            EditAnnotation(tab, highlight);
            OpenCard!.GetVisualDescendants().OfType<TextBox>().Single().Text = "重繪前";
            await _changing.WaitAsync();
            Task<bool> saved;
            try
            {
                press();
                saved = _committing?.Task ?? throw new InvalidOperationException("The press did not start a submission.");
            }
            finally { _changing.Release(); }
            Expect(await saved.WaitAsync(TimeSpan.FromSeconds(10)) && OpenCard is null, "The first card did not finish.");
        });
        await Until(() => OpenCard is AnnotationEditor, "The release before the page reloaded lost the click.");
        Expect(((AnnotationEditor)OpenCard!).Result().Text == note.Contents && (await Read(highlight)).Contents == "重繪前",
            "Releasing the mouse lost the first edit or opened the wrong card.");
        await FinishEditorAsync();
        await UndoAsync();
        Expect(!document.IsModified, "The press and release made an extra edit.");

        EditAnnotation(tab, note);
        await RemoveEditedAsync();
        await PickAnnotationAsync(tab, note, reload: true);
        Expect(OpenCard is null, "A delayed click reopened a removed note.");
        await UndoAsync();
        Expect(!document.IsModified && (await Read(note)).Contents == note.Contents, "Undo did not restore the removed note.");

        // Wait for both picks to settle before testing that a superseded one did not open.
        async Task CheckPicksAsync(Func<Task>? cancel)
        {
            EditAnnotation(tab, note);
            OpenCard!.GetVisualDescendants().OfType<TextBox>().Single().Text = "稍後開啟";
            await _changing.WaitAsync();
            Task saving, first, last;
            try
            {
                saving = FinishEditorAsync();
                first = PickAnnotationAsync(tab, highlight, reveal: true);
                last = PickAnnotationAsync(tab, note);
                if (cancel is not null) await cancel();
            }
            finally { _changing.Release(); }
            await Task.WhenAll(saving, first, last).WaitAsync(TimeSpan.FromSeconds(10));
            Expect((await Read(note)).Contents == "稍後開啟", "Changing the selection lost the previous edit.");
            if (cancel is null)
                Expect(OpenCard is AnnotationEditor editor && editor.Result().Text == "稍後開啟",
                    "The last click did not open the updated annotation.");
            else Expect(OpenCard is null, "A cancelled click opened an annotation.");
            await FinishEditorAsync();
            await UndoAsync();
            Expect(!document.IsModified && (await Read(note)).Contents == note.Contents, "Undo lost the saved note.");
        }
        await CheckPicksAsync(null);
        await CheckPicksAsync(StopAsync);
        await CheckPicksAsync(() =>
        {
            Show(_tabs.First(t => t != tab && t.Document is not null));
            Show(tab);
            return Task.CompletedTask;
        });

        // Fail the submission under test without opening an error dialog. The real card must keep its draft.
        var draft = new AnnotationEditor(note, note.Color!.Value);
        var failure = new InvalidOperationException("Rejected annotation.");
        var keep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Expect(Open(new Editing(tab, draft, () => keep.Task), view.ToScreen(note.Page, note.Bounds)), "The draft did not open.");
        draft.GetVisualDescendants().OfType<TextBox>().Single().Text = "待修正";
        var submission = FinishEditorAsync();
        var waiting = PickAnnotationAsync(tab, highlight);
        keep.SetException(failure);
        try { await submission.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (InvalidOperationException e) when (e == failure) { }
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Expect(submission.IsFaulted && OpenCard == draft && draft.IsVisible && draft.Result().Text == "待修正" && !document.IsModified,
            "A failed submission lost the draft or opened another card.");
        CloseCard();
    }
}

internal sealed partial class PdfView
{
    // Use the same pair of events as a press and release on an annotation without a drag.
    internal void ClickAnnotationForTest(PdfAnnotation annotation)
    {
        Pressed?.Invoke();
        AnnotationClicked?.Invoke(annotation, false);
    }

    internal async Task ClickBeforeReloadForTestAsync(Window window, PdfAnnotation target, Func<Action, Task> commit)
    {
        var page = target.Page;
        BringIntoView(page, target.Bounds);
        await Until(() => !_loadingItems.Contains(page) && AnnotationAt(page, ToPage(ToScreen(page, target.Bounds).Center, page))?.Index == target.Index,
            "The note was not available for a pointer press.");
        var at = this.TranslatePoint(ToScreen(page, target.Bounds).Center, window) ?? throw new InvalidOperationException("Missing pointer position.");
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        // Keep a fast redraw from filling the cache before the release.
        _loadingItems.Add(page);
        try
        {
            await commit(() => RaiseEvent(new PointerPressedEventArgs(this, pointer, window, at, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None)));
            Expect(!_items.ContainsKey(page) && pointer.Captured == this, "The press did not span the page invalidation.");
            RaiseEvent(new PointerReleasedEventArgs(this, pointer, window, at, 2,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        }
        finally
        {
            _loadingItems.Remove(page);
            await LoadItems(page);
        }
    }
}
