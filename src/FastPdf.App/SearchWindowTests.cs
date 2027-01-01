using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FastPdf.Engine;
using SkiaSharp;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

internal static class SearchWindowTests
{
    public static async Task RunAsync(MainWindow owner)
    {
        await CheckResultsAsync();
        await CheckMessageAsync(owner);
        await CheckInputAsync(owner);
    }

    private static async Task CheckResultsAsync()
    {
        // Both searches return 1,000 rows from the first page. Only one has more to show.
        var source = new MemorySource();
        using (var pdf = SKDocument.CreatePdf(source))
        using (var font = new SKFont(SKTypeface.Default, 10))
        using (var paint = new SKPaint())
        {
            var page = pdf.BeginPage(800, 600);
            for (var i = 1; i <= 25; i++)
                page.DrawText(new string('x', 40) + new string('z', 40), 10, 20 * i, font, paint);
            page.DrawText("z", 10, 540, font, paint);
            pdf.EndPage();
            pdf.BeginPage(800, 600).DrawText("z", 10, 20, font, paint);
            pdf.EndPage();
            pdf.Close();
        }
        var document = await PdfDocument.OpenAsync(source);
        try
        {
            var search = new SearchPanel(document, new PdfView(document));
            search.Start("z");
            await Until(() => !search.IsRunning, "The truncated search did not end.");
            Expect(search.HitCount == 1001 && search.Status.Contains("第 1 頁") && search.Status.Contains("未列出"),
                $"Missing page limit notice: {search.Status}");
            search.Next(-1);
            Expect(search.Status.Contains("第 1001 / 1001 筆") && search.Status.Contains("未列出"), "Moving to another page hid the limit.");
            await search.Reload(0);
            Expect(search.Status.Contains("未列出"), "Reloading the page hid the limit.");
            search.Start("x");
            await Until(() => !search.IsRunning, "The exact-limit search did not end.");
            Expect(search.HitCount == 1000 && search.Status == "第 1 / 1000 筆", $"Unexpected page limit notice: {search.Status}");

            // Add and undo a match beyond the last visible snippet, without changing the first 1,000.
            var extra = new PlacedText(0, "", new PageRect(10, 560, 40, 20), "x", 10, new PdfColor(0, 0, 0), null, false);
            await document.PlaceTextAsync(extra, Fonts.Layout("x", 10, false, 40).Runs);
            await search.Reload(0);
            Expect(search.HitCount == 1000 && search.Status.Contains("未列出"), "A new match beyond the list went unnoticed.");
            await document.UndoAsync();
            await search.Reload(0);
            Expect(search.Status == "第 1 / 1000 筆", "Undoing the extra match left a stale notice.");

            search.Start("z");
            search.Clear();
            Expect(search.Status == "" && search.HitCount == 0, "Clearing the search kept an earlier result.");
        }
        finally { await document.CloseAsync(); }
    }

    private static async Task CheckMessageAsync(Window owner)
    {
        var text = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"第 {i} 頁沒有檢查。")) + "\n請自己確認。";
        var showing = Dialogs.ShowAsync(owner, "還沒查完", text);
        var dialog = owner.OwnedWindows.Single();
        try
        {
            await Until(() => dialog.GetVisualDescendants().OfType<SelectableTextBlock>().Any(), "No message in the dialog.");
            var scroll = dialog.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Content is SelectableTextBlock);
            var ok = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "確定");
            await Until(() => scroll.Viewport.Height > 0 && scroll.Extent.Height > scroll.Viewport.Height, "The reasons do not scroll.");
            Expect(scroll.Content is SelectableTextBlock message && message.Text == text, "Part of the message was lost.");
            scroll.ScrollToEnd();
            await Until(() => scroll.Offset.Y > 0 && scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 1,
                "The last reason is out of reach.");
            Expect(ok.TranslatePoint(default, dialog) is { } position && position.Y >= 0 &&
                position.Y + ok.Bounds.Height <= dialog.ClientSize.Height && !ok.GetVisualAncestors().Contains(scroll),
                "The button scrolled away with the message.");
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await showing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { if (dialog.IsVisible) dialog.Close(); }
    }

    private static async Task CheckInputAsync(Window owner)
    {
        var asking = Dialogs.AskTextAsync(owner, "標示相同文字", "請輸入文字。", "x");
        var dialog = owner.OwnedWindows.Single();
        try
        {
            await Until(() => dialog.GetVisualDescendants().OfType<TextBox>().Any(), "No input in the dialog.");
            var input = dialog.GetVisualDescendants().OfType<TextBox>().Single();
            var cancel = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "取消");
            await Until(() => input.IsFocused, "The message took focus from the input.");
            var scroll = dialog.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Content is SelectableTextBlock);
            Expect(!scroll.IsTabStop && scroll.Extent.Height <= scroll.Viewport.Height, "A short message needs scrolling or an extra Tab.");
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            await Until(() => cancel.IsFocused, "Tab did not go from the input to Cancel.");
            cancel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Expect(await asking.WaitAsync(TimeSpan.FromSeconds(10)) is null, "Escape did not cancel the question.");
        }
        finally { if (dialog.IsVisible) dialog.Close(); }
    }
}
