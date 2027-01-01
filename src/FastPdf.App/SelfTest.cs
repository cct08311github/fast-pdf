using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastPdf.Engine;
using SkiaSharp;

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
            await document.SaveAsAsync(saved, overwrite: false);
            lines.Add($"saved {new FileInfo(saved).Length} bytes");

            if (files.FirstOrDefault(f => Path.GetFileName(f) == "features.pdf") is { } features)
            {
                await MainWindow.RequestTabTests.RunAsync(window, folder, features);
                lines.Add("requests open the right pages and keep temporary files out of history");
                await TryFeatures(window, folder, features);
                lines.Add("features work");
                await TryEditing(window, folder, Path.GetDirectoryName(features)!);
                await TryStamps(window, folder, Path.GetDirectoryName(features)!);
                if (FastPdf.Ocr.PageReader.IsInstalled || OperatingSystem.IsWindows()) lines.Add(await TryReading(window, folder, Path.GetDirectoryName(features)!));
                TryTurnedPhotos();
                await TryBatch(window, folder, Path.GetDirectoryName(features)!);
                await TryRedaction(window, folder, features);
                await TryCompare(window, folder, Path.GetDirectoryName(features)!);
                await TryMeeting(window, folder, Path.GetDirectoryName(features)!);
                await TryInbox(window, folder, Path.GetDirectoryName(features)!);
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
                var printed = Path.Combine(folder, "printed.pdf");
                await window.PrintAsync(document, new PrintJob([0, 1, 2], PrintScale.ShrinkIfNeeded, true, WatermarkSettings.Default), target, printed);
                await Until(() =>
                {
                    try
                    {
                        using var file = new FileStream(printed, FileMode.Open, FileAccess.Read, FileShare.None);
                        return file.Length > 0;
                    }
                    catch (IOException) { return false; }
                }, "The printer did not finish writing the file.");
                var output = await PdfDocument.OpenAsync(printed);
                try { Expect(output.PageCount == 3 && !output.IsIncomplete, "The print file did not have three complete pages."); }
                finally { await output.CloseAsync(); }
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

        await RequestWindowTests.RunAsync(window, file);
        window.SetPanel(true, PanelSection.Search);
        var search = window.CurrentPanel!.Search;
        search.Start("外匯風險管理");
        await Until(() => !search.IsRunning, "The search did not end.");
        Expect(search.HitCount == 1, $"The search found {search.HitCount} places: {search.Status}");
        await Picture(window, folder, "search");
        search.Start("");
        await SearchWindowTests.RunAsync(window);

        var range = (await document.SelectTextAsync(0, (72, 136), (400, 136)))!;
        foreach (var kind in new[] { AnnotationKind.Highlight, AnnotationKind.Underline }) await window.MarkAsync(tab, range, kind);
        await document.AddNoteAsync(0, (300, 250), "自我測試的便利貼", AppState.Palette[1].Color, "selftest");
        view.PageChanged(0);
        await window.UndoAsync();
        await window.RedoAsync();
        Expect(await window.SaveAsync(tab), "Saving in place failed.");
        var items = await document.GetItemsAsync(0);
        Expect(items.Annotations.Count == 3 && !document.IsModified, "The annotations are not as expected.");
        await window.CheckAnnotationEditingAsync(items.Annotations);
        window.SetPanel(true, PanelSection.Annotations);
        window.EditAnnotation(tab, items.Annotations[^1]);
        await RequestWindowTests.CancelWhileEditingAsync(window, file);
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

        // Nothing but stopping is possible while a tool works, and all is back afterwards.
        var waiting = new WaitingWindow();
        waiting.Show(window);
        await Picture(waiting, folder, "waiting");
        waiting.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("primary")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var stop = waiting.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, "取消"));
        Expect(!waiting.Body.IsEffectivelyEnabled && stop.IsEffectivelyEnabled, "A tool window can be changed while it works.");
        stop.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Until(() => !waiting.IsRunning, "The tool did not stop.");
        Expect(waiting.Body.IsEffectivelyEnabled, "A tool window stays locked after its work.");
        waiting.Close();

        // A file that disappears after it was chosen, for example, must not end the program.
        var broken = new BrokenWindow();
        broken.Show(window);
        await Picture(broken, folder, "broken");
        broken.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("primary")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(50);
        Expect(broken.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("沒有完成") == true), "A problem in a tool window is not shown.");
        broken.Close();
        await MainWindow.BackupNoticeWindowTests.RunAsync(window);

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

    /// <summary>A photo is upright, whichever way the camera noted that it was held.</summary>
    private static void TryTurnedPhotos()
    {
        using var stored = new SKBitmap(new SKImageInfo(80, 40, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(stored))
        {
            canvas.Clear(SKColors.White);
            using var red = new SKPaint { Color = SKColors.Red };
            using var blue = new SKPaint { Color = SKColors.Blue };
            canvas.DrawRect(0, 0, 40, 20, red);
            canvas.DrawRect(40, 0, 40, 20, blue);
        }
        using var data = stored.Encode(SKEncodedImageFormat.Jpeg, 95);
        var jpeg = data.ToArray();
        // Where the two upper corners as they are stored belong, for each note.
        string[] expected = ["RB..", "BR..", "..BR", "..RB", "R.B.", ".R.B", ".B.R", "B.R."];
        for (var note = 1; note <= expected.Length; note++)
        {
            byte[] exif = [0xFF, 0xE1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)note, 0, 0, 0, 0, 0, 0];
            var image = Watermarks.ReadImage([.. jpeg[..2], .. exif, .. jpeg[2..]]);
            char At(int x, int y)
            {
                var p = image.Pixels.AsSpan((y * image.Width + x) * 4, 3);
                return p[2] > 180 && p[0] < 80 ? 'R' : p[0] > 180 && p[2] < 80 ? 'B' : '.';
            }
            var (left, right, top, bottom) = (image.Width / 4, image.Width * 3 / 4, image.Height / 4, image.Height * 3 / 4);
            var found = string.Concat(At(left, top), At(right, top), At(left, bottom), At(right, bottom));
            Expect(found == expected[note - 1] && image.Width > image.Height == note < 5, $"A photo with note {note} is turned wrongly: {found}.");
        }
    }

    /// <summary>Works until it is stopped.</summary>
    private sealed class WaitingWindow : ToolWindow
    {
        public Panel Body { get; } = new();
        public WaitingWindow() : base("", "go") => Build(Body);
        protected override Task RunAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
    }

    /// <summary>Fails in a way that no tool window expects.</summary>
    private sealed class BrokenWindow : ToolWindow
    {
        public BrokenWindow() : base("", "go") => Build(new Panel());
        protected override Task RunAsync(CancellationToken ct) => throw new PdfOpenException(OpenError.File);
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
        await window.EditAtAsync(tab, 0, Middle(total.Bounds), endedCard: true);
        Expect(window.OpenCard is null, "A press that finished a card also started a cover.");
        await window.EditAtAsync(tab, 0, Middle(total.Bounds));
        Expect(window.OpenCard is not null, "A previous press prevented a new cover from opening.");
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
        // A new card keeps what is in the one before it.
        await window.EditAtAsync(tab, 0, new Point(120, 420));
        Box(window.OpenCard).Text = "還沒按完成的文字";
        await window.EditAtAsync(tab, 0, new Point(120, 480));
        await window.FinishEditorAsync();
        await Until(() => document.GetContentAsync(0).GetAwaiter().GetResult().Placed.Any(p => p.Text == "還沒按完成的文字"), "Words in an open card were lost.");
        await window.UndoAsync();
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
        var shown = Watermarks.ReadImage(logo);
        await window.WatermarkAsync(tab, new WatermarkChoice(settings with { UseImage = true, ImagePath = logo, Size = 0.2, Angle = 20, Opacity = 0.4, Place = MarkPlace.Tiled }, [0], shown));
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
        // What was shown is used, also when the file is gone by now.
        var gone = settings with { UseImage = true, ImagePath = Path.Combine(folder, "gone.png") };
        await window.WatermarkAsync(tab, new WatermarkChoice(gone, [0], shown));
        Expect(await window.SaveAsync(tab), "Saving the file with a remembered picture failed.");
        var statuses = new List<BatchStatus>();
        var kept = Path.Combine(folder, "batch-kept");
        Directory.CreateDirectory(kept);
        await Batch.RunAsync([document.FilePath], BatchWork.Watermark, gone, kept, (_, status) => statuses.Add(status), CancellationToken.None, _ => Task.CompletedTask, shown);
        Expect(statuses[^1].State == BatchState.Done, $"The batch did not use the picture it was given: {statuses[^1].Text}");
        await WatermarkTests.RunAsync(window, document, folder, logo);

        tab = await Take("form.pdf");
        document = tab.Document!;
        async Task<FormField> Field(string name) => (await document.GetFieldsAsync(0)).First(f => f.Name == name);
        await window.FillAsync(tab, await Field("name"));
        var originalField = await Field("name");
        var draft = window.OpenCard;
        var tooMuch = new string('甲', PdfDocument.MaxContents);
        Box(draft).Text = tooMuch;
        var refused = false;
        try { await window.FinishEditorAsync(); }
        catch (InvalidOperationException) { refused = true; }
        Expect(refused && draft == window.OpenCard && Box(window.OpenCard).Text == tooMuch &&
            (await Field("name")).Value == originalField.Value, "The rejected field was saved or its draft was lost.");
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

    /// <summary>Keeps a photo of a signature and a stamp made of words, and puts both on pages.</summary>
    private static async Task TryStamps(MainWindow window, string folder, string fixtures)
    {
        var photo = Path.Combine(folder, "簽名.png");
        using (var picture = new RenderTargetBitmap(new PixelSize(600, 300)))
        {
            using (var context = picture.CreateDrawingContext())
            {
                // Grey paper with a shadow on one side.
                var paper = new Avalonia.Media.LinearGradientBrush { EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative) };
                paper.GradientStops.Add(new Avalonia.Media.GradientStop(Avalonia.Media.Color.FromRgb(236, 232, 224), 0));
                paper.GradientStops.Add(new Avalonia.Media.GradientStop(Avalonia.Media.Color.FromRgb(170, 166, 160), 1));
                context.FillRectangle(paper, new Rect(0, 0, 600, 300));
                var pen = new Avalonia.Media.Pen(new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(25, 40, 120)), 9, lineCap: Avalonia.Media.PenLineCap.Round);
                context.DrawGeometry(null, pen, Avalonia.Media.Geometry.Parse("M100,190 C140,40 190,40 180,190 C200,120 240,120 250,190 C290,60 330,80 320,200 C360,120 400,130 420,180 C450,210 480,170 510,150"));
            }
            picture.Save(photo, new PngBitmapEncoderOptions());
        }
        var kept = Path.Combine(folder, "stamps");
        var store = StampStore.Load(kept);
        var stale = StampStore.Load(kept);
        var malformed = Path.Combine(folder, "invalid-stamps");
        Directory.CreateDirectory(malformed);
        var invalid = Path.Combine(malformed, "stamps.txt");
        await File.WriteAllTextAsync(invalid, "bad row");
        var preserved = false;
        try { StampStore.Load(malformed); }
        catch (InvalidOperationException) { preserved = true; }
        Expect(preserved && await File.ReadAllTextAsync(invalid) == "bad row", "An unreadable stamp list was replaced.");
        var path = Path.Combine(folder, "stamped.pdf");
        File.Copy(Path.Combine(fixtures, "features.pdf"), path, overwrite: true);
        window.Open(path);
        await WaitFirstPage(window, path, []);
        var (tab, document) = (window.CurrentTab!, window.CurrentDocument!);

        var choose = new StampWindow(document, store);
        choose.Show(window);
        await choose.AddAsync(photo);
        var red = new PdfColor(200, 30, 30);
        store.Add("已核對", 3, new StampText(StampShape.Box, red, "已核對", "{date}", ""));
        var conflict = false;
        try { stale.Add("old", 3, new StampText(StampShape.Box, red, "old", "", "")); }
        catch (InvalidOperationException) { conflict = true; }
        Expect(conflict && stale.Stamps.Count == 0, "An older window replaced the saved stamps.");
        store.Add("日期章", 3, new StampText(StampShape.Round, red, "資訊科技部", "{roc}", "王小明"));
        choose.Close();
        store = StampStore.Load(kept);
        Expect(store.Stamps is [{ Text: null }, { Text: not null }, { Text.Shape: StampShape.Round }], "The stamps were not kept.");
        await TryPartialStampList(window, document, kept, malformed, store);
        var signature = store.Picture(store.Stamps[0]);
        var keptStamp = store.Stamps[0];
        using (var held = new FileStream(Path.Combine(kept, keptStamp.Id + ".stamp"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var blocked = false;
            try { store.Remove(keptStamp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { blocked = true; }
            Expect(blocked && store.Stamps.Contains(keptStamp) && StampStore.Load(kept).Stamps.Contains(keptStamp),
                "A failed removal lost the signature.");
        }
        Expect(signature.Width is > 380 and < 450 && signature.Pixels[3] == 0 && signature.Pixels[^1] == 0, $"The paper is still in the picture of {signature.Width} by {signature.Height} pixels.");
        choose = new StampWindow(document, store);
        choose.Show(window);
        await Picture(choose, folder, "stamps");
        choose.Close();
        var words = new StampTextWindow();
        words.Show(window);
        await Picture(words, folder, "stamp-text");
        words.Close();

        await window.UseStampAsync(tab, new StampJob(signature, 120, StampReach.One, []));
        await window.EditAtAsync(tab, 0, new Point(300, 420));
        Expect(window.OpenCard is not null && (await document.GetContentAsync(0)).Images.Any(i => Math.Abs(i.Bounds.X - 240) < 1 && Math.Abs(i.Bounds.Width - 120) < 1), "The signature is not where it should be.");
        await Picture(window, folder, "stamp-placed");
        await window.FinishEditorAsync();
        var placed = (await document.GetContentAsync(0)).Images.First(i => Math.Abs(i.Bounds.X - 240) < 1);
        await window.DragAsync(tab, 0, placed.Bounds, placed.Bounds with { X = 380, Y = 500 });
        var onSecond = (await document.GetContentAsync(1)).Images.Count;
        await window.UseStampAsync(tab, new StampJob(signature, 120, StampReach.SamePlace, [1]));
        await window.EditAtAsync(tab, 0, new Point(120, 230));
        Expect((await document.GetContentAsync(1)).Images.Count == onSecond + 1 && window.OpenCard is null, "The selected page did not receive the stamp.");
        await window.UndoAsync();
        Expect((await document.GetContentAsync(1)).Images.Count == onSecond, "The selected-page stamp was not undone.");
        Expect((await document.GetContentAsync(0)).Images.Any(i => Math.Abs(i.Bounds.X - 380) < 1), "The signature did not move.");
        await window.UseStampAsync(tab, new StampJob(store.Picture(store.Stamps[1]), 90, StampReach.SamePlace, [0, 1, 2]));
        await window.EditAtAsync(tab, 0, new Point(120, 700));
        await window.UseStampAsync(tab, new StampJob(store.Picture(store.Stamps[2]), 90, StampReach.Seam, [0, 1, 2]));
        window.SetEditTool(EditTool.None);
        for (var page = 0; page < 3; page++) Expect((await document.GetContentAsync(page)).Images.Count(i => i.Bounds.Width < 100 && i.Bounds.Y >= 0 && i.Bounds.Y + i.Bounds.Height <= document.PageSizes[page].Height) >= 2, $"Page {page + 1} has not all stamps.");
        Expect(await window.SaveAsync(tab), "Saving the stamped file failed.");
        await Picture(window, folder, "stamped");
    }

    private static async Task TryPartialStampList(MainWindow window, PdfDocument document, string kept, string folder, StampStore original)
    {
        var rows = File.ReadAllLines(Path.Combine(kept, "stamps.txt"));
        var name = original.Stamps[0].Id + ".stamp";
        var picture = File.ReadAllBytes(Path.Combine(kept, name));
        var copy = Path.Combine(folder, name);
        File.WriteAllBytes(copy, picture);
        var list = Path.Combine(folder, "stamps.txt");
        var utf8 = System.Text.Encoding.UTF8;
        byte[][] damaged = [utf8.GetBytes(rows[0]), [.. utf8.GetBytes($"{Guid.NewGuid():N}\t3\t"), 0xff], "bad row"u8.ToArray()];
        foreach (var bad in damaged)
        {
            byte[] contents = [.. utf8.Preamble, .. utf8.GetBytes(rows[0] + "\r\n"), .. bad, .. utf8.GetBytes($"\r\n{rows[1]}\r\n{rows[2]}")];
            File.WriteAllBytes(list, contents);
            var partial = StampStore.Load(folder);
            Expect(partial.Stamps.SequenceEqual(original.Stamps), "A damaged row hid a good stamp or appeared in the list.");
            Refuses(() => partial.Remove(partial.Stamps[0]));
            Refuses(() => partial.Resize(partial.Stamps[1], 5));
            Refuses(() => partial.Add("copy", 3, partial.Stamps[1].Text!));
            Expect(partial.Stamps.SequenceEqual(original.Stamps) && File.ReadAllBytes(list).SequenceEqual(contents)
                && File.ReadAllBytes(copy).SequenceEqual(picture), "Changing a partial stamp list lost data.");
        }

        var before = File.ReadAllBytes(list);
        var store = StampStore.Load(folder);
        var image = store.Picture(store.Stamps[0]);
        Refuses(() => store.Add("copy", 3, image));
        var choose = new StampWindow(document, store);
        var result = choose.ShowDialog<StampJob?>(window);
        try
        {
            await Until(() => choose.GetVisualDescendants().OfType<Slider>().Any(), "The stamp selector did not open.");
            var controls = choose.GetVisualDescendants().ToList();
            Expect(controls.OfType<TextBlock>().Any(t => t.IsVisible && t.Text?.Contains("唯讀") == true)
                && !controls.OfType<Button>().Single(b => Equals(b.Content, "移除")).IsEffectivelyEnabled,
                "The partial stamp list did not indicate that it was read-only.");
            controls.OfType<Slider>().Single().Value = 4;
            controls.OfType<Button>().Single(b => b.Classes.Contains("primary")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var job = await result.WaitAsync(TimeSpan.FromSeconds(5));
            Expect(job is not null && Math.Abs(job.Width - 4 * 72 / 2.54) < 0.01, "A readable stamp could not be used at the chosen width.");
        }
        finally { if (choose.IsVisible) choose.Close(); }
        Expect(File.ReadAllBytes(list).SequenceEqual(before) && File.ReadAllBytes(copy).SequenceEqual(picture)
            && Directory.GetFiles(folder, "*.stamp").Length == 1, "Using a stamp changed the damaged list or its pictures.");

        static void Refuses(Action change)
        {
            try { change(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("A damaged stamp list allowed changes.");
        }
    }

    /// <summary>Reads a scan, finds its text, and makes a Word document out of it.</summary>
    private static async Task<string> TryReading(MainWindow window, string folder, string fixtures)
    {
        Expect(FastPdf.Ocr.PageReader.IsInstalled, "The files for reading scans are missing.");
        await ReadScansWindowTests.RunAsync(window);
        var path = Path.Combine(folder, "scan.pdf");
        File.Copy(Path.Combine(fixtures, "scan-new.pdf"), path, overwrite: true);
        window.Open(path);
        await WaitFirstPage(window, path, []);
        var (tab, document) = (window.CurrentTab!, window.CurrentDocument!);
        var ask = new ReadScansWindow(document, 0);
        ask.Show(window);
        await Picture(ask, folder, "read-scans");
        ask.Close();
        var clock = Stopwatch.StartNew();
        var result = await window.ReadScansAsync(tab, [0, 1, 2]);
        clock.Stop();
        Expect(result is { PagesRead: 3, Characters: > 850 and < 950, NothingFound.Count: 0 } && ReadScansWindow.Describe(result).Length > 0, $"The scan was not read well: {result}");
        var library = FastPdf.Ocr.PageReader.LibraryPath;
        Expect(!OperatingSystem.IsWindows() || PageTools.SamePath(Path.GetDirectoryName(library)!, FastPdf.Ocr.PageReader.Folder!), $"The wrong library runs the networks: {library}");
        var hits = 0;
        for (var page = 0; page < 3; page++) hits += (await document.SearchPageAsync(page, "鍵盤")).Hits.Count;
        Expect(hits > 5, $"The word is only in {hits} places.");
        Expect(await window.SaveAsync(tab), "Saving the file with text failed.");
        window.SetPanel(true, PanelSection.Search);
        window.CurrentPanel!.Search.Start("鍵盤");
        await Until(() => !window.CurrentPanel!.Search.IsRunning, "The search did not end.");
        await Picture(window, folder, "read-search");
        window.CurrentPanel!.Search.Start("");
        window.SetPanel(false, null);
        var word = await WordWindow.SaveAsync(document, [0, 1, 2], Path.Combine(folder, "scan.docx"), null, CancellationToken.None);
        Expect(word.PicturePages.Count == 0, "The scan is still a picture in Word.");
        return string.Create(CultureInfo.InvariantCulture, $"reading scans: {clock.Elapsed.TotalSeconds / 3:F1} s a page, {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB at most, with {library}");
    }

    /// <summary>Does several kinds of work with a folder that also has a damaged file in it.</summary>
    private static async Task TryBatch(MainWindow window, string folder, string fixtures)
    {
        var from = Path.Combine(folder, "batch-in");
        var to = Path.Combine(folder, "batch-out");
        Directory.CreateDirectory(to);
        Directory.CreateDirectory(Path.Combine(from, "sub"));
        File.Copy(Path.Combine(fixtures, "A.pdf"), Path.Combine(from, "A.pdf"));
        File.Copy(Path.Combine(fixtures, "features.pdf"), Path.Combine(from, "sub", "A.pdf"));
        await File.WriteAllTextAsync(Path.Combine(from, "damaged.pdf"), "not a PDF");
        var before = await File.ReadAllBytesAsync(Path.Combine(from, "A.pdf"));

        var batch = new BatchWindow([], WatermarkSettings.Default);
        batch.Show(window);
        await batch.AddAsync([from, Path.Combine(from, "sub", "A.pdf")]);
        await batch.RunAsync(BatchWork.Watermark, to, CancellationToken.None);
        Expect(batch.Summary() == "完成 2 個檔案，1 個沒有完成。", $"The batch says: {batch.Summary()}");
        await batch.RunAsync(BatchWork.Word, to, CancellationToken.None);
        await Picture(batch, folder, "batch");
        await batch.RunAsync(BatchWork.Markups, to, CancellationToken.None);
        batch.Close();
        var made = Directory.GetFiles(to).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
        Expect(made.Length == 5 && made.Contains("A-浮水印.pdf") && made.Contains("A-浮水印 (2).pdf") && made.Contains("A.docx") && made.Contains("A (2).docx"), $"The batch made: {string.Join(", ", made)}");
        Expect(Convert.ToHexString(before) == Convert.ToHexString(await File.ReadAllBytesAsync(Path.Combine(from, "A.pdf"))), "The batch changed an original.");
        var marked = await PdfDocument.OpenAsync(Path.Combine(to, "A-浮水印.pdf"));
        Expect((await marked.SearchPageAsync(0, "機密")).Hits.Count == 1, "The watermark is missing.");
        await marked.CloseAsync();
    }

    /// <summary>Marks parts, makes the new file without them, and looks for the rest of the text in the whole folder.</summary>
    private static async Task TryCompare(MainWindow window, string folder, string fixtures)
    {
        CompareWindowTests.CheckPageLocations();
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
        await RequestWindowTests.CheckCancelledReplacementAsync(compare, fixtures);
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

    private static async Task TryMeeting(MainWindow window, string folder, string fixtures)
    {
        var path = Path.Combine(folder, "meeting.pdf");
        File.Copy(Path.Combine(fixtures, "features.pdf"), path, overwrite: true);
        window.Open(path);
        await WaitFirstPage(window, path, []);
        var (tab, document) = (window.CurrentTab!, window.CurrentDocument!);
        var meeting = new MeetingWindow(document, 0, 0);
        meeting.Show(window);
        var view = meeting.View;
        await Until(() => view.IsDrawn && view.Bounds.Width > 0, "The page of the meeting was not drawn.");
        view.PointAt(new Point(view.Bounds.Width * 0.5, view.Bounds.Height * 0.4));
        await Picture(meeting, folder, "meeting-laser");
        view.Use(MeetingTool.Lens);
        view.PointAt(new Point(view.Bounds.Width * 0.38, view.Bounds.Height * 0.16));
        await Until(() => view.HasSharpLens, "The magnifying glass did not get its picture.");
        await Picture(meeting, folder, "meeting-lens");
        view.Use(MeetingTool.Pen);
        view.Draw([.. Enumerable.Range(0, 60).Select(i => new Point(view.Bounds.Width * (0.5 + 0.08 * Math.Cos(i / 9.0)), view.Bounds.Height * (0.4 + 0.06 * Math.Sin(i / 9.0))))]);
        await Picture(meeting, folder, "meeting-pen");
        view.Step(1);
        Expect(view.Page == 1 && !view.HasStrokesHere, "The meeting did not go to the next page.");
        view.Step(-1);
        Expect(view.Strokes is [{ Page: 0, Strokes: [{ Points.Count: > 20 }] }], "The drawing got lost.");
        meeting.Close();
        var turned = new MeetingWindow(document, 0, 1);
        turned.Show(window);
        await Until(() => turned.View.IsDrawn && turned.View.Bounds.Width > 0, "The turned page of the meeting was not drawn.");
        var middle = turned.View.Bounds.Center;
        turned.View.Draw([middle, middle + new Point(80, 0)]);
        // Turned clockwise, the right side of the screen is the top of the page.
        Expect(turned.View.Strokes is [{ Strokes: [{ Points: [var from, .., var to] }] }] && Math.Abs(from.X - to.X) < 0.1 && to.Y < from.Y - 20, "Lines on a turned page are in the wrong place.");
        turned.Close();
        await window.KeepInkAsync(tab, view.Strokes);
        Expect((await document.GetItemsAsync(0)).Annotations.Any(a => a is { Kind: AnnotationKind.Ink, Own: true }), "The drawing is not in the document.");
        await Picture(window, folder, "meeting-kept");
        await document.SaveAsync();
        await window.CloseTabAsync(tab);
    }

    private static async Task TryInbox(MainWindow window, string folder, string fixtures)
    {
        var watched = Path.Combine(folder, "收件匣");
        Directory.CreateDirectory(watched);
        File.Copy(Path.Combine(fixtures, "A.pdf"), Path.Combine(watched, "舊文件.pdf"));
        var store = Path.Combine(folder, "inbox.txt");
        window.StartInbox(store);
        var watcher = window.Inbox!;
        watcher.Watch(watched);
        await Until(() => watcher.HasLooked, "The inbox did not look into its folder.");
        Expect(watcher.Inbox is { Unread: 0, Files.Count: 1 }, "Old files count as new.");
        foreach (var name in new[] { "features", "form", "report" }) File.Copy(Path.Combine(fixtures, name + ".pdf"), Path.Combine(watched, $"新文件-{name}.pdf"));
        await watcher.LookAsync();
        Expect(watcher.Inbox.Unread == 3, "The new files are not in the inbox.");
        watcher.Change(i => i.SetToDo("新文件-form.pdf", true));
        var list = new InboxWindow(watcher);
        list.Show(window);
        Expect(list.Shown == 4, "The inbox does not show its files.");
        var path = Path.Combine(watched, "新文件-features.pdf");
        window.Open(path);
        await WaitFirstPage(window, path, []);
        await Until(() => watcher.Inbox.Unread == 2, "A file that was opened is still unread.");
        await Picture(list, folder, "inbox");
        await Picture(window, folder, "inbox-main");

        // Someone puts a newer version there while the old one is open.
        var old = window.CurrentDocument!;
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        await window.OpenNewestAsync(path);
        await Until(() => window.CurrentDocument is { } now && now != old, "The new version was not opened.");
        Expect(window.CurrentTab!.Path == path && await window.CurrentDocument!.HasChangedOnDiskAsync() == false, "The tab shows another file.");

        // Closing waits for a save that is under way.
        var tab = window.CurrentTab!;
        await tab.Document!.AddNoteAsync(0, (300, 250), "儲存途中關閉", AppState.Palette[1].Color, "selftest");
        var save = window.SaveAsync(tab);
        Expect(tab is { IsSaving: true, IsModified: true }, "Nothing tells that the file is being saved.");
        await window.CloseTabAsync(tab);
        Expect(save.IsCompletedSuccessfully && await save && !window.IsOpen(path), "The tab was closed before its file was saved.");

        // What was changed during a save is not in the file yet, so closing has to ask.
        var large = Path.Combine(folder, "large.pdf");
        File.Copy(Path.Combine(fixtures, "big.pdf"), large, overwrite: true);
        window.Open(large);
        await WaitFirstPage(window, large, []);
        tab = window.CurrentTab!;
        await tab.Document!.AddNoteAsync(0, (300, 300), "第一個修改", AppState.Palette[1].Color, "selftest");
        save = window.SaveAsync(tab);
        while (!save.IsCompleted && !Directory.EnumerateFiles(folder, ".*.tmp").Any()) await Task.Delay(1);
        await tab.Document!.AddNoteAsync(0, (300, 350), "儲存途中的修改", AppState.Palette[1].Color, "selftest");
        var windows = window.OwnedWindows.Count;
        var closing = window.CloseTabAsync(tab);
        await Until(() => closing.IsCompleted || window.OwnedWindows.Count > windows, "Closing did not go on after the save.");
        Expect(!closing.IsCompleted, "The tab was closed with a change that is in no file.");
        window.OwnedWindows[^1].Close();
        await closing;
        Expect(window.IsOpen(large), "The tab was closed although nobody agreed.");
        Expect(await window.SaveAsync(tab), "Saving after that failed.");
        await window.CloseTabAsync(tab);

        // The answer about a page can come when another tab is already on the screen.
        window.Open(path);
        await WaitFirstPage(window, path, []);
        tab = window.CurrentTab!;
        await window.StartEditingAsync(EditTool.Content);
        var line = (await tab.Document!.GetContentAsync(0)).Lines[0].Bounds;
        var opening = window.EditAtAsync(tab, 0, new Point(line.X + line.Width / 2, line.Y + line.Height / 2));
        var another = Path.Combine(watched, "新文件-report.pdf");
        window.Open(another);
        await opening;
        Expect(window.OpenCard is null, "A card of another tab is on the screen.");
        await WaitFirstPage(window, another, []);
        window.SetEditTool(EditTool.None);
        await window.CloseTabAsync(window.CurrentTab!);
        await window.CloseTabAsync(tab);
        list.Close();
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
        await MainWindow.CleanNoticeWindowTests.RunAsync(window);
        await Picture(window, folder, "redaction-marks");

        var data = new PersonalDataWindow(document, tab.Marks);
        data.Show(window);
        var go = data.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("primary"));
        await Until(() => go.IsEnabled, "The search for personal data did not end.");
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

    internal static void Expect(bool condition, string problem)
    {
        if (!condition) throw new InvalidOperationException(problem);
    }

    internal static async Task Until(Func<bool> condition, string problem, int interval = 50)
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
