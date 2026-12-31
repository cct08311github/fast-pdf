using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FastPdf.Engine;
using FastPdf.Engine.Word;

namespace FastPdf.App;

/// <summary>A finished Word document, and what the user should know about it.</summary>
internal sealed record WordFile(string Path, string Summary);

/// <summary>Asks which pages become a Word document, and makes it.</summary>
internal sealed class WordWindow : ToolWindow
{
    private static readonly FilePickerFileType WordFiles = new("Word 文件") { Patterns = ["*.docx"] };

    private readonly PdfDocument _document;
    internal PdfDocument Document => _document;
    private readonly int _page;
    private readonly RadioButton _all = new() { Content = "全部頁面", IsChecked = true, GroupName = "pages" }, _this, _some = new() { Content = "指定頁面", GroupName = "pages" };
    private readonly TextBox _pages = new() { PlaceholderText = "例如 1-3, 5, 8-", MinHeight = 32, Margin = new Thickness(28, 0, 0, 6) };

    /// <param name="page">The page on the screen, counted from 0.</param>
    public WordWindow(PdfDocument document, int page) : base("轉成 Word", "選擇位置並轉換…")
    {
        _document = document;
        _page = page;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        _this = new RadioButton { Content = $"目前這一頁（第 {page + 1} 頁）", GroupName = "pages" };
        AutomationProperties.SetName(_pages, "頁碼");
        _pages.TextChanged += (_, _) => { if (_pages.Text?.Length > 0) _some.IsChecked = true; };
        Build(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = $"{SafeText.FileName(document.FilePath)}，共 {document.PageCount} 頁。原檔不會改變。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) },
                _all, _this, _some, _pages,
                new TextBlock
                {
                    Text = "段落、標題、表格、圖片和頁首頁尾會重建成可以編輯的內容，排版可能和原稿略有不同，請核對後再使用。掃描頁要先用「編輯」裡的「辨識掃描文字」，不然會以圖片放進 Word。",
                    TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(0, 6, 0, 0),
                },
            },
        });
    }

    private int[]? Chosen()
    {
        if (_this.IsChecked == true) return [_page];
        if (_some.IsChecked != true) return [.. Enumerable.Range(0, _document.PageCount)];
        return PageRanges.Parse(_pages.Text ?? "", _document.PageCount) is { } ranges ? [.. ranges.SelectMany(r => Enumerable.Range(r.First - 1, r.Count)).Distinct()] : null;
    }

    protected override async Task RunAsync(CancellationToken ct)
    {
        if (Chosen() is not { } pages)
        {
            Tell($"頁碼看不懂，或超出 1 到 {_document.PageCount} 頁。");
            return;
        }
        if (await MainWindow.AskNewFileAsync(this, "Word 文件要存在哪裡", Path.GetFileNameWithoutExtension(_document.FilePath), _document.FilePath, WordFiles) is not { } path) return;
        Tell($"轉換中 0 / {pages.Length} 頁");
        var result = await SaveAsync(_document, pages, path, new Progress<int>(n => Tell(n < pages.Length ? $"轉換中 {n} / {pages.Length} 頁" : "正在寫入 Word 文件…")), ct);
        Finish(new WordFile(path, Describe(path, result)));
    }

    /// <summary>Writes beside the target first, so that a stopped or failed conversion leaves nothing behind and replaces nothing.</summary>
    public static async Task<WordExportResult> SaveAsync(PdfDocument document, IReadOnlyList<int> pages, string path, IProgress<int>? progress, CancellationToken ct)
    {
        var draft = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            WordExportResult result;
            await using (var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.ReadWrite)) result = await WordExport.SaveAsync(document, pages, stream, progress, ct);
            ct.ThrowIfCancellationRequested();
            if (document.IsIncomplete) throw new IncompleteException(null);
            var note = await PageTools.PutInPlaceAsync(draft, path);
            return result with { BackupNote = note };
        }
        catch
        {
            // A draft that cannot be removed must not hide why the conversion failed.
            Batch.Remove(draft);
            throw;
        }
    }

    public static string Describe(string path, WordExportResult result)
    {
        var text = $"{SafeText.FileName(path)}，由 {result.Pages} 頁 PDF 轉換而成。\n\n重要的數字、表格和頁碼請對照原稿檢查一次。";
        if (result.PicturePages.Count > 0) text += $"\n\n有 {result.PicturePages.Count} 頁只有圖片，沒有可以編輯的文字（掃描頁、直排文字，或字型沒有文字資料）：第 {Names(result.PicturePages)} 頁。";
        if (result.DamagedPages.Count > 0) text += $"\n\n有 {result.DamagedPages.Count} 頁無法完整轉換，在 Word 裡是空白的：第 {Names(result.DamagedPages)} 頁。";
        if (result.BackupNote is { } note) text += $"\n\n{note}";
        return text;
    }

    /// <summary>Page numbers for a sentence. The pages count from 0.</summary>
    public static string Names(IEnumerable<int> pages)
    {
        const int most = 12;
        var list = PageRanges.Join(pages.Select(p => p + 1));
        return string.Join("、", list.Take(most)) + (list.Count > most ? "…" : "");
    }
}
