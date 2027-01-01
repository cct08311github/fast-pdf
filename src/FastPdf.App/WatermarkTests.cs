using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FastPdf.Engine;
using SkiaSharp;
using static FastPdf.App.SelfTest;

namespace FastPdf.App;

internal static class WatermarkTests
{
    public static async Task RunAsync(MainWindow owner, PdfDocument document, string folder, string logo)
    {
        var path = Path.Combine(folder, "remembered.png");
        File.Copy(logo, path);
        var file = Path.Combine(folder, "watermark-state.txt");
        var old = $"watermark\t1\t0.55\t0.2\t45\t808080\tCenter\t0\tExample\t{path}";
        foreach (var row in new[] { old, old + "\nwatermark-sha256\tinvalid" })
        {
            File.WriteAllText(file, row);
            var legacy = AppState.Load(file: file).Watermark;
            Expect(legacy.UseImage && legacy.ImagePath == path, "An older picture setting was lost.");
            try { Watermarks.Prepare(legacy); }
            catch (InvalidOperationException e) when (e.Message.Contains("重新預覽")) { continue; }
            throw new InvalidOperationException("A picture was used without confirmation.");
        }

        var state = AppState.Load(file: file);
        var choose = new WatermarkWindow(document, 0, state.Watermark, choosePages: false);
        var chosen = choose.ShowDialog<WatermarkChoice?>(owner);
        WatermarkChoice choice;
        try
        {
            await ClickAsync(choose);
            choice = await chosen.WaitAsync(TimeSpan.FromSeconds(5)) ?? throw new InvalidOperationException("No watermark was chosen.");
        }
        finally { if (choose.IsVisible) choose.Close(); }
        state.Watermark = choice.Settings;
        state.Save([], null);
        state = AppState.Load(file: file);
        var original = choice.Picture ?? throw new InvalidOperationException("The preview did not provide its picture.");
        var job = await PrintAsync(changed: false);

        using var other = new SKBitmap(10, 10);
        other.Erase(SKColors.Green);
        using var png = other.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, png.ToArray());
        Expect(job?.Picture is { } kept && kept.Pixels.SequenceEqual(original.Pixels), "The print job lost its confirmed picture.");
        await PrintAsync(changed: true);

        var target = Directory.CreateDirectory(Path.Combine(folder, "batch-changed")).FullName;
        var started = false;
        try
        {
            await Batch.RunAsync([document.FilePath], BatchWork.Watermark, state.Watermark, target, (_, _) => started = true,
                CancellationToken.None, _ => Task.CompletedTask);
            throw new InvalidOperationException("The batch accepted a different picture.");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("已變更")) { }
        Expect(!started && !Directory.EnumerateFileSystemEntries(target).Any(), "The batch started before checking its picture.");

        async Task<PrintJob?> PrintAsync(bool changed)
        {
            var print = new PrintWindow(document, 0, state);
            var result = print.ShowDialog<PrintJob?>(owner);
            try
            {
                await Until(() => print.GetVisualDescendants().OfType<CheckBox>().Any(), "No print options appeared.");
                print.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content is string text && text.StartsWith("加上浮水印", StringComparison.Ordinal)).IsChecked = true;
                await ClickAsync(print);
                if (!changed) return await result.WaitAsync(TimeSpan.FromSeconds(5));
                await Until(() => !print.IsRunning, "The changed picture was not checked.");
                Expect(!result.IsCompleted && print.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("已變更") == true),
                    "A changed picture did not stop the print job with a warning.");
                return null;
            }
            finally { if (print.IsVisible) print.Close(); }
        }

        static async Task ClickAsync(ToolWindow window)
        {
            Button? Go() => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.Classes.Contains("primary"));
            await Until(() => Go() is { IsEffectivelyEnabled: true }, "The primary action did not become available.");
            Go()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    }
}
