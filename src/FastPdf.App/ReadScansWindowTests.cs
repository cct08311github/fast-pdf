using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FastPdf.Engine;
using FastPdf.Ocr;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

internal static class ReadScansWindowTests
{
    public static async Task RunAsync(MainWindow owner)
    {
        // Three blank pages. Only the second can take a text layer without moving it.
        var source = new MemorySource();
        source.Write("""
            %PDF-1.7
            1 0 obj <</Type/Catalog/Pages 2 0 R>> endobj
            2 0 obj <</Type/Pages/Kids[3 0 R 4 0 R 5 0 R]/Count 3>> endobj
            3 0 obj <</Type/Page/Parent 2 0 R/MediaBox[0 0 200 250]/TrimBox[10 10 190 240]/Resources<<>>>> endobj
            4 0 obj <</Type/Page/Parent 2 0 R/MediaBox[0 0 200 250]/Resources<<>>>> endobj
            5 0 obj <</Type/Page/Parent 2 0 R/MediaBox[0 0 200 250]/CropBox[10 20 180 215]/Resources<<>>>> endobj
            trailer <</Root 1 0 R/Size 6>>
            %%EOF
            """u8);
        var document = await PdfDocument.OpenAsync(source);
        try
        {
            var before = await document.GetRevisionAsync();
            var window = new ReadScansWindow(document, 0);
            var showing = window.ShowDialog<ReadResult?>(owner);
            try
            {
                await Until(() => window.GetVisualDescendants().OfType<Button>().Any(b => b.Content is "開始辨識"),
                    "The scan window did not open.");
                var choices = window.GetVisualDescendants().OfType<RadioButton>().ToArray();
                var missing = choices.Single(b => b.IsChecked == true);
                await AnswerAsync("取消");
                Expect(!document.IsModified && await document.GetRevisionAsync() == before, "Cancelling altered the document.");
                choices.Single(b => b.Content is "目前這一頁（第 1 頁）").IsChecked = true;
                await AnswerAsync("確定");
                missing.IsChecked = true;
                await AnswerAsync("略過並繼續");
                var read = await showing.WaitAsync(TimeSpan.FromSeconds(30));
                Expect(read is { PagesRead: 0, NothingFound: [1] } && !document.IsModified &&
                    await document.GetRevisionAsync() == before, "Skipping pages did not leave just the second blank page.");
            }
            finally
            {
                foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
                if (window.IsVisible) window.Close();
            }

            async Task AnswerAsync(string answer)
            {
                Click(window, "開始辨識");
                await Until(() => window.OwnedWindows.Any(w => w.IsVisible &&
                    w.GetVisualDescendants().OfType<SelectableTextBlock>().Any()), "The crop question is missing.");
                var dialog = window.OwnedWindows.Single(w => w.IsVisible);
                var text = dialog.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text ?? "";
                var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.Content is string).ToArray();
                if (answer == "確定")
                    Expect(text.Contains("第 1 頁") && text.Contains("都無法辨識") && buttons is [{ Content: "確定" }],
                        $"An unusable selection offered to continue: {text}");
                else
                    Expect(text.Contains("第 1、3 頁") && text.Contains("其餘 1 頁") &&
                        buttons.Single(b => b.IsDefault).Content is "取消", $"The crop question is unclear: {text}");
                Click(dialog, answer);
                if (answer == "略過並繼續") return;
                await Until(() => !window.IsRunning, "The scan window stayed busy after cancelling.");
                Expect(window.IsVisible && window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "已取消，檔案沒有改變。"),
                    "The cancelled scan was not reported.");
            }
        }
        finally { await document.CloseAsync(); }

        static void Click(Window window, string label) =>
            window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
