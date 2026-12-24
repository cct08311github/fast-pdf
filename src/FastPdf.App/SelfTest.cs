using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastPdf.Engine;

namespace FastPdf.App;

/// <summary>
/// Runs the real program without a person: FastPdf --selftest [output folder] [pdf] [more pdfs].
/// Writes pictures of its windows, and result.txt, which ends with "OK" or "FAILED". The program stays open for two seconds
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
                window.Open(file);
                await WaitFirstPage(window, file, lines);
            }

            var document = window.CurrentDocument!;
            var view = window.CurrentView!;
            await ((ChunkedFileSource)document.Source).Prefetch;
            var scroll = await MainWindow.MeasureScrollAsync(view, 6);
            lines.Add(scroll.ToString());

            view.GoToPage(0);
            var size = document.PageSizes[0];
            var range = await document.SelectTextAsync(0, (72, 78), (size.Width - 72, 78))
                ?? throw new InvalidOperationException("No text found on the first line.");
            await document.AddMarkupAsync(range, AnnotationKind.Highlight, AppState.Palette[0].Color, "selftest");
            view.PageChanged(0);
            var saved = Path.Combine(folder, "saved.pdf");
            File.Delete(saved);
            await document.SaveAsAsync(saved, overwrite: false);
            lines.Add($"saved {new FileInfo(saved).Length} bytes");

            if (files.FirstOrDefault(f => Path.GetFileName(f) == "features.pdf") is { } features)
            {
                await TryFeatures(window, folder, features);
                lines.Add("features work");
                await TryEditing(window, folder, Path.GetDirectoryName(features)!);
                await TryRedaction(window, folder, features);
                await TryCompare(window, folder, Path.GetDirectoryName(features)!);
                lines.Add("editing works");
            }

            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FASTPDF_TEST_REGISTER") == "1")
            {
                // Only on the build machine: this would undo the choice of a person who has registered the program.
                DefaultApp.Register(Environment.ProcessPath!);
                Expect(DefaultApp.IsRegistered(Environment.ProcessPath!), "The registration for PDF files is missing.");
                DefaultApp.Unregister();
                Expect(!DefaultApp.IsRegistered(Environment.ProcessPath!), "The registration for PDF files was not removed.");
                TryPreviewRegistration();
                lines.Add("registration works");
            }

            lines.Add(await MeasureTabsAsync(window, folder, files[0]));

            await Task.Delay(500);
            await File.WriteAllTextAsync(Path.Combine(folder, "ready.txt"), "ready");
            await Task.Delay(2000);

            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FASTPDF_TEST_PRINTER") is { Length: > 0 } printer)
            {
                var target = Printing.OpenByName(printer);
                await window.PrintAsync(document, new PrintJob([0, 1, 2], PrintScale.ShrinkIfNeeded, true, WatermarkSettings.Default), target, Path.Combine(folder, "printed.pdf"));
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

    /// <summary>Opens ten documents and measures how long going from one to another takes until its page is on the screen.</summary>
    private static async Task<string> MeasureTabsAsync(MainWindow window, string folder, string file)
    {
        var copies = Enumerable.Range(1, 10).Select(n => Path.Combine(folder, $"tab{n}.pdf")).ToArray();
        foreach (var copy in copies)
        {
            File.Copy(file, copy, overwrite: true);
            window.Open(copy);
            await WaitFirstPage(window, copy, []);
        }
        var times = new List<double>();
        foreach (var copy in copies)
        {
            var clock = Stopwatch.StartNew();
            window.Open(copy);
            await Until(() => window.CurrentDocument?.FilePath == copy && window.CurrentView!.IsDrawn, "The tab did not appear.", 2);
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        return string.Create(CultureInfo.InvariantCulture, $"switching between 10 tabs: slowest {times.Max():F0} ms");
    }

    /// <summary>Uses search, annotations, saving and page tools the way a person would, on a copy of features.pdf.</summary>
    private static async Task TryFeatures(MainWindow window, string folder, string file)
    {
        var path = Path.Combine(folder, "features-copy.pdf");
        File.Copy(file, path, overwrite: true);
        window.Open(path);
        await WaitFirstPage(window, path, []);
        var (tab, document, view) = (window.CurrentTab!, window.CurrentDocument!, window.CurrentView!);

        window.SetPanel(true, PanelSection.Search);
        var search = window.CurrentPanel!.Search;
        search.Start("外匯風險管理");
        await Until(() => !search.IsRunning, "The search did not end.");
        Expect(search.HitCount == 1, $"The search found {search.HitCount} places: {search.Status}");
        await Picture(window, folder, "search");
        search.Start("");

        var range = (await document.SelectTextAsync(0, (72, 136), (400, 136)))!;
        foreach (var kind in new[] { AnnotationKind.Highlight, AnnotationKind.Underline }) await window.MarkAsync(tab, range, kind);
        await document.AddNoteAsync(0, (300, 250), "自我測試的便利貼", AppState.Palette[1].Color, "selftest");
        view.PageChanged(0);
        await window.UndoAsync();
        await window.RedoAsync();
        Expect(await window.SaveAsync(tab), "Saving in place failed.");
        var items = await document.GetItemsAsync(0);
        Expect(items.Annotations.Count == 3 && !document.IsModified, "The annotations are not as expected.");
        window.SetPanel(true, PanelSection.Annotations);
        window.EditAnnotation(tab, items.Annotations[^1]);
        await Picture(window, folder, "annotations");
        window.SetPanel(true, PanelSection.Contents);
        await Picture(window, folder, "contents");
        window.SetPanel(true, PanelSection.Pages);
        view.Turn();
        await Picture(window, folder, "pages");
        window.SetPanel(false, null);

        foreach (var (name, make) in new (string, Func<Window>)[]
                 {
                     ("merge", () => new MergeWindow(MainWindow.Tools, [path, file])), ("split", () => new SplitWindow(MainWindow.Tools, document)),
                     ("organize", () => new OrganizeWindow(MainWindow.Tools, document)), ("word", () => new WordWindow(document, 1)), ("print", () => new PrintWindow(document, 1, new AppState())),
                 })
        {
            var tool = make();
            tool.Show(window);
            await Picture(tool, folder, name);
            tool.Close();
        }

        Expect(MainWindow.Tools.IsInstalled, "qpdf is missing.");
        var merged = Path.Combine(folder, "合併.pdf");
        await MainWindow.Tools.MergeAsync([path, file], merged, overwrite: true);
        var parts = await MainWindow.Tools.SplitAsync(document, [new PageRange(1, 1), new PageRange(2, 3)], Directory.CreateDirectory(Path.Combine(folder, "parts")).FullName);
        var word = Path.Combine(folder, "轉換.docx");
        await File.WriteAllTextAsync(word, "old");
        var converted = await WordWindow.SaveAsync(document, [0, 1, 2], word, null, CancellationToken.None);
        Expect(converted is { Pages: 3, PicturePages.Count: 0 } && new FileInfo(word).Length > 2000 && WordWindow.Describe(word, converted).Length > 0, "The Word document is not as expected.");
        window.Open(merged);
        await WaitFirstPage(window, merged, []);
        Expect(window.CurrentDocument!.PageCount == 6 && parts.Count == 2, "The page tools gave the wrong pages.");
    }

    /// <summary>Changes text and pictures, adds text, fills in a form and adds watermarks, the way a person would.</summary>
    private static async Task TryEditing(MainWindow window, string folder, string fixtures)
    {
        async Task<DocTab> Take(string name)
        {
            var path = Path.Combine(folder, $"edit-{name}");
            File.Copy(Path.Combine(fixtures, name), path, overwrite: true);
            window.Open(path);
            await WaitFirstPage(window, path, []);
            return window.CurrentTab!;
        }
        static TextBox Box(Control? card) => card as TextBox ?? card!.GetVisualDescendants().OfType<TextBox>().First();
        static Point Middle(PageRect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
        static async Task<TextLine> Line(PdfDocument d, string text) =>
            (await d.GetContentAsync(0)).Lines.FirstOrDefault(l => l.Text.Contains(text)) ?? throw new InvalidOperationException($"There is no line with {text}.");

        var tab = await Take("browser.pdf");
        var document = tab.Document!;
        await window.StartEditingAsync(EditTool.Content);
        await window.EditAtAsync(tab, 0, Middle((await Line(document, "合約日期")).Bounds));
        Box(window.OpenCard).Text = Box(window.OpenCard).Text!.Replace("百分之五", "百分之二十八，優於預期");
        await Picture(window, folder, "edit-line");
        await window.FinishEditorAsync();
        Expect((await Line(document, "合約日期")).Text.Trim() == "本公司第一季營收為 1,234,500 元，較去年同期成長百分之二十八，優於預期。合約日期為 2025 年 3 月 12 日。", "The line did not change as asked.");
        await window.EditAtAsync(tab, 0, Middle((await Line(document, "年度報告")).Bounds));
        await window.RemoveEditedAsync();
        Expect(!(await document.GetContentAsync(0)).Lines.Any(l => l.Text.Contains("年度報告")), "The line is still there.");
        await window.UndoAsync();

        var total = await Line(document, "total");
        await window.StartEditingAsync(EditTool.Cover);
        await window.EditAtAsync(tab, 0, Middle(total.Bounds));
        Expect(Box(window.OpenCard).Text == total.Text.Trim(), $"Covering \"{total.Text}\" started with \"{Box(window.OpenCard).Text}\".");
        Box(window.OpenCard).Text = "總金額為 98,700 元 Total";
        await Picture(window, folder, "edit-cover");
        await window.FinishEditorAsync();
        await window.StartEditingAsync(EditTool.Text);
        await window.EditAtAsync(tab, 0, new Point(120, 300));
        Box(window.OpenCard).Text = "這是在頁面上新增的一段比較長的文字，超過寬度時會自動換行。It also breaks English words.\n第二段";
        await window.FinishEditorAsync();
        var added = (await document.GetContentAsync(0)).Placed.Single(p => p.Cover is null);
        await window.DragAsync(tab, 0, added.Bounds, added.Bounds with { X = 200, Y = 340 });
        Expect((await document.GetContentAsync(0)).Placed.Any(p => p.Cover is null && Math.Abs(p.Bounds.X - 200) < 0.1), "The added text did not move.");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Expect(tab.View!.Draft is null, "The draft of the added text is still there.");
        window.SetEditTool(EditTool.None);
        Expect(await window.SaveAsync(tab), "Saving the edited file failed.");
        await Picture(window, folder, "edited");

        tab = await Take("shapes.pdf");
        document = tab.Document!;
        await window.StartEditingAsync(EditTool.Content);
        var image = (await document.GetContentAsync(0)).Images.MinBy(i => i.Bounds.Width * i.Bounds.Height)!;
        await window.EditAtAsync(tab, 0, Middle(image.Bounds));
        await Picture(window, folder, "edit-image");
        await window.FinishEditorAsync();
        await window.DragAsync(tab, 0, image.Bounds, new PageRect(300, 250, image.Bounds.Width * 1.5, image.Bounds.Height * 1.5));
        window.SetEditTool(EditTool.None);
        var logo = Path.Combine(folder, "logo.png");
        using (var picture = new RenderTargetBitmap(new PixelSize(300, 100)))
        {
            using (var context = picture.CreateDrawingContext())
            {
                context.DrawEllipse(Avalonia.Media.Brushes.Red, null, new Point(50, 50), 45, 45);
                context.FillRectangle(Avalonia.Media.Brushes.Blue, new Rect(120, 20, 170, 60));
            }
            picture.Save(logo, new PngBitmapEncoderOptions());
        }
        var settings = WatermarkSettings.Default;
        await window.WatermarkAsync(tab, new WatermarkChoice(settings with { UseImage = true, ImagePath = logo, Size = 0.2, Angle = 20, Opacity = 0.4, Place = MarkPlace.Tiled }, [0]));
        await window.WatermarkAsync(tab, new WatermarkChoice(settings with { Text = "機密 CONFIDENTIAL", Color = new PdfColor(200, 0, 0), Under = true }, [0]));
        Expect(await window.SaveAsync(tab), "Saving the file with watermarks failed.");
        await Picture(window, folder, "watermarks");
        foreach (var (name, look) in new[] { ("text", settings), ("image", settings with { UseImage = true, ImagePath = logo, Size = 0.2, Angle = 20, Opacity = 0.4, Place = MarkPlace.Tiled }) })
        {
            var choose = new WatermarkWindow(document, 0, look, choosePages: true);
            choose.Show(window);
            await Picture(choose, folder, $"watermark-{name}");
            choose.Close();
        }

        tab = await Take("form.pdf");
        document = tab.Document!;
        async Task<FormField> Field(string name) => (await document.GetFieldsAsync(0)).First(f => f.Name == name);
        await window.FillAsync(tab, await Field("name"));
        Box(window.OpenCard).Text = "王小明 Ming";
        await Picture(window, folder, "form-typing");
        await window.FinishEditorAsync();
        await window.FillAsync(tab, await Field("agree"));
        Expect((await Field("name")).Value == "王小明 Ming" && (await Field("agree")).Checked, "The form was not filled in.");
        Expect(await window.SaveAsync(tab), "Saving the form failed.");
        await Picture(window, folder, "form");
        var again = await PdfDocument.OpenAsync(tab.Path);
        Expect((await again.GetFieldsAsync(1)).First(f => f.Name == "name").Value == "王小明 Ming", "The saved form is not filled in.");
        await again.CloseAsync();
    }

    /// <summary>Marks parts, makes the new file without them, and looks for the rest of the text in the whole folder.</summary>
    private static async Task TryCompare(MainWindow window, string folder, string fixtures)
    {
        var compare = new CompareWindow(null, [Path.Combine(fixtures, "features.pdf"), Path.Combine(fixtures, "A.pdf")], _ => false);
        compare.Show(window);
        await Picture(compare, folder, "compare-empty");
        await compare.LoadAsync(Path.Combine(fixtures, "contract-old.pdf"), Path.Combine(fixtures, "contract-new.pdf"));
        var (old, @new) = compare.Views;
        await Until(() => old!.IsDrawn && @new!.IsDrawn, "The two documents did not appear.");
        @new!.Focus();
        @new.ScrollBy(0, 700);
        Expect(@new.Position > 0.3 && Math.Abs(old!.Position - @new.Position) < 0.01, $"The documents do not scroll together: {old!.Position} and {@new.Position}.");
        await compare.CompareAsync();
        Expect(compare.Result is { Differences.Count: 7 }, $"The comparison is not as expected: {compare.Summary}");
        compare.Step(1);
        await Picture(compare, folder, "compare-text");
        for (var i = 0; i < 4; i++) compare.Step(1);
        Expect(old.CurrentPage != @new.CurrentPage, "A difference on two different pages was not shown.");
        await Picture(compare, folder, "compare-other-page");
        await compare.LoadAsync(Path.Combine(fixtures, "scan-old.pdf"), Path.Combine(fixtures, "scan-new.pdf"));
        await compare.CompareAsync();
        Expect(compare.Result is { Differences.Count: 3 }, $"The comparison of pictures is not as expected: {compare.Summary}");
        compare.Step(-1);
        await Until(() => compare.Views is { Old.IsDrawn: true, New.IsDrawn: true }, "The scans did not appear.");
        await Picture(compare, folder, "compare-scan");
        compare.Close();

        var document = window.CurrentDocument!;
        var range = (await document.SelectPageAsync(1))!;
        await document.AddMarkupAsync(range, AnnotationKind.Highlight, AppState.Palette[1].Color, "selftest");
        var marks = await FastPdf.Engine.Markups.MarkupList.ReadAsync(document);
        Expect(marks.Count > 0, "No marks were read.");
        foreach (var kind in new[] { "docx", "xlsx" }) await MarkupWindow.SaveAsync(marks, "自我測試", Path.Combine(folder, $"marks.{kind}"), kind == "docx", default);
        await document.UndoAsync();
        var export = new MarkupWindow(document);
        export.Show(window);
        await Picture(export, folder, "export-marks");
        export.Close();
    }

    private static async Task TryRedaction(MainWindow window, string folder, string file)
    {
        const string secret = "外匯風險管理";
        var place = Directory.CreateDirectory(Path.Combine(folder, "redaction")).FullName;
        var path = Path.Combine(place, "secret.pdf");
        File.Copy(file, path, overwrite: true);
        window.Open(path);
        await WaitFirstPage(window, path, []);
        var (tab, document) = (window.CurrentTab!, window.CurrentDocument!);
        await window.StartRedactingAsync();
        var hit = (await document.SearchPageAsync(0, secret)).Hits.Single();
        var spot = hit.Rects[0];
        await window.MarkAtAsync(tab, 0, new Point(spot.X + spot.Width / 2, spot.Y + spot.Height / 2));
        Expect(tab.Marks.Count == 1, "The line was not marked.");
        await Picture(window, folder, "redaction-marks");

        var data = new PersonalDataWindow(document, tab.Marks);
        data.Show(window);
        await Picture(data, folder, "redaction-personal-data");
        Expect(data.Entries.All(e => !e.IsTicked), "Something was ticked without the user.");
        data.Close();
        var make = new CleanFileWindow(document, tab.Marks);
        make.Show(window);
        await Picture(make, folder, "redaction-new-file");
        make.Close();

        var clean = Path.Combine(place, "clean.pdf");
        var result = await document.SaveRedactedAsync(clean, [.. tab.Marks], false, MainWindow.Jpeg);
        Expect(result.Pages is [0] && CleanFileWindow.Describe(clean, result, false).Length > 0, "The wrong pages were redacted.");
        window.SetEditTool(EditTool.None);
        window.Open(clean);
        await WaitFirstPage(window, clean, []);
        Expect((await window.CurrentDocument!.SearchPageAsync(0, secret)).Hits.Count == 0, "The marked text is still in the new file.");
        await Picture(window, folder, "redaction-result");

        var search = new FolderSearchWindow(place, secret);
        search.Show(window);
        await search.SearchAsync();
        Expect(search.Rows.Count(r => r.Hit is not null) >= 1 && search.Rows.All(r => r.Hit is null || r.File?.Path != clean || r.Hit.Page != 0), $"The folder search is not as expected: {search.Status}");
        await Picture(search, folder, "folder-search");
        search.Close();
    }

    /// <summary>Leaves the preview switched on, for the test of the preview that follows on the build machine.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void TryPreviewRegistration()
    {
        const string other = "{3A84F9C2-6164-485C-A7D9-4B27F8AC009E}", key = @"Software\Classes\.pdf\shellex\{8895b1c6-b41f-4c1c-a562-0d564250836f}";
        var library = PreviewPane.Library ?? throw new InvalidOperationException("FastPdfPreview.dll is missing.");
        using (var pdf = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key)) pdf.SetValue(null, other);
        PreviewPane.Register(library);
        PreviewPane.Register(library);
        Expect(PreviewPane.IsRegistered(library) && PreviewPane.IsUsed(), "Windows does not use the preview.");
        PreviewPane.Unregister();
        using (var pdf = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key)) Expect(pdf?.GetValue(null) as string == other, "The earlier preview did not come back.");
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key);
        PreviewPane.Register(library);
        PreviewPane.Unregister();
        using (var pdf = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key)) Expect(pdf is null, "The preview was not removed.");
        const string ours = @"Software\Classes\FastPdf.Document\shellex";
        using (var type = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ours)) Expect(type is null, "The preview of the file type was not removed.");
        PreviewPane.Register(library);
    }

    private static void Expect(bool condition, string problem)
    {
        if (!condition) throw new InvalidOperationException(problem);
    }

    private static async Task Until(Func<bool> condition, string problem, int interval = 50)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 10;)
        {
            if (condition()) return;
            await Task.Delay(interval);
        }
        throw new TimeoutException(problem);
    }

    private static async Task Picture(Window window, string folder, string name)
    {
        await Task.Delay(700);
        using var picture = new RenderTargetBitmap(PixelSize.FromSize(window.ClientSize, 1));
        picture.Render(window);
        picture.Save(Path.Combine(folder, $"picture-{name}.png"), new PngBitmapEncoderOptions());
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
