using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FastPdf.Engine;
using FastPdf.Engine.Markups;

namespace FastPdf.App;

/// <summary>Writes the highlights and notes of a document to a Word or Excel file.</summary>
internal sealed class MarkupWindow : ToolWindow
{
    private static readonly FilePickerFileType WordFiles = new("Word 文件") { Patterns = ["*.docx"] }, ExcelFiles = new("Excel 活頁簿") { Patterns = ["*.xlsx"] };

    private readonly PdfDocument _document;
    private readonly RadioButton _word = new() { Content = "Word 文件，適合閱讀與附在報告後面", IsChecked = true, GroupName = "kind" };
    private readonly RadioButton _excel = new() { Content = "Excel 活頁簿，適合篩選與追蹤", GroupName = "kind" };

    public MarkupWindow(PdfDocument document) : base("匯出螢光筆與筆記", "選擇位置並匯出…")
    {
        _document = document;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Build(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = $"把 {SafeText.FileName(document.FilePath)} 的螢光筆、底線、刪除線和便利貼整理成一張表，每一筆都有頁碼、原文、筆記和作者。還沒儲存的標註也會包含在內，原檔不會改變。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) },
                _word, _excel,
                new TextBlock { Text = "掃描頁沒有文字，畫在上面的標註只會有頁碼和筆記。", TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(0, 6, 0, 0) },
            },
        });
    }

    protected override async Task RunAsync(CancellationToken ct)
    {
        Tell("讀取標註中…");
        var marks = await MarkupList.ReadAsync(_document, new Progress<int>(n => Tell($"讀取標註中 {n} / {_document.PageCount} 頁")), ct);
        if (marks.Count == 0)
        {
            Tell("這份文件沒有可以匯出的標註。");
            return;
        }
        Tell($"找到 {marks.Count} 筆標註。");
        var word = _word.IsChecked == true;
        var name = Path.GetFileNameWithoutExtension(_document.FilePath);
        if (await MainWindow.AskNewFileAsync(this, "匯出的檔案要存在哪裡", $"{name} 重點整理", _document.FilePath, word ? WordFiles : ExcelFiles) is not { } path) return;
        var note = await SaveAsync(marks, name, path, word, ct, _document);
        Finish(new WordFile(path, Describe(path, marks.Count, note)));
    }

    internal static string Describe(string path, int count, string? note) =>
        $"{SafeText.FileName(path)}，共 {count} 筆標註。{(note is null ? "" : $"\n\n{note}")}";

    /// <summary>Writes beside the target first, so that a failure leaves nothing behind and replaces nothing.</summary>
    public static async Task<string?> SaveAsync(IReadOnlyList<Markup> marks, string name, string path, bool word, CancellationToken ct, PdfDocument? document = null)
    {
        var draft = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await Task.Run(() =>
            {
                using var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.ReadWrite);
                if (word) MarkupList.WriteWord(stream, name, marks);
                else MarkupList.WriteExcel(stream, marks);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (document is { IsIncomplete: true }) throw new IncompleteException(null);
            return await PageTools.PutInPlaceAsync(draft, path);
        }
        catch
        {
            Batch.Remove(draft);
            throw;
        }
    }
}
