using System.Globalization;
using Avalonia.Controls;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>
/// Runs the real program without a person: FastPdf --selftest [output folder] [pdf] [more pdfs].
/// Writes result.txt, which ends with "OK" or "FAILED". The program stays open for two seconds
/// after ready.txt appears so that a screenshot can be taken.
/// </summary>
internal static class SelfTest
{
    public static async Task RunAsync(MainWindow window, string folder, string[] files)
    {
        Directory.CreateDirectory(folder);
        Timing.LogPath = Path.Combine(folder, "timing.log");
        var lines = new List<string>();
        var ok = false;
        try
        {
            await WaitFirstPage(window, files[0], lines);
            foreach (var file in files.Skip(1))
            {
                await window.OpenAsync(file);
                await WaitFirstPage(window, file, lines);
            }

            var document = window.CurrentDocument!;
            var view = window.CurrentView!;
            await document.Source.Prefetch;
            var scroll = await MainWindow.MeasureScrollAsync(view, 6);
            lines.Add(scroll.ToString());

            view.GoToPage(0);
            var size = document.PageSizes[0];
            var range = await document.SelectTextAsync(0, (72, 78), (size.Width - 72, 78))
                ?? throw new InvalidOperationException("No text found on the first line.");
            await document.AddHighlightAsync(range, (255, 225, 60), "selftest");
            view.PageChanged(0);
            var saved = Path.Combine(folder, "saved.pdf");
            File.Delete(saved);
            await document.SaveCopyAsync(saved);
            lines.Add($"saved {new FileInfo(saved).Length} bytes");

            await Task.Delay(500);
            await File.WriteAllTextAsync(Path.Combine(folder, "ready.txt"), "ready");
            await Task.Delay(2000);

            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FASTPDF_TEST_PRINTER") is { Length: > 0 } printer)
            {
                var target = Printing.OpenByName(printer, Math.Min(3, document.PageCount));
                await window.PrintAsync(document, target, Path.Combine(folder, "printed.pdf"));
                lines.Add("printed");
            }
            ok = true;
        }
        catch (Exception e)
        {
            lines.Add(e.ToString());
        }
        lines.Add(ok ? "OK" : "FAILED");
        await File.WriteAllLinesAsync(Path.Combine(folder, "result.txt"), lines);
        window.Close();
    }

    private static async Task WaitFirstPage(MainWindow window, string file, List<string> lines)
    {
        for (var i = 0; i < 300; i++)
        {
            if (window.CurrentDocument?.FilePath == file && window.LastFirstPageMs is { } ms)
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"first page {ms:F0} ms"));
                return;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("The first page did not appear.");
    }
}
