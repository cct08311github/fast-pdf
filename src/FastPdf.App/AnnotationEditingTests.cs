using Avalonia.Controls;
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
    }
}

internal sealed partial class PdfView
{
    // Use the same pair of events as a press and release on an annotation without a drag.
    internal void ClickAnnotationForTest(PdfAnnotation annotation)
    {
        Pressed?.Invoke();
        AnnotationClicked?.Invoke(annotation);
    }
}
