using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using FastPdf.Engine;
using FastPdf.Ocr;

namespace FastPdf.App;

/// <summary>Asks which scanned pages to read, reads them, and puts the text into the open document.</summary>
internal sealed class ReadScansWindow : ToolWindow
{
    private readonly PdfDocument _document;
    private readonly int _page;
    private readonly RadioButton _missing = new() { Content = "所有沒有文字的頁面（檢查中…）", IsChecked = true, GroupName = "pages" }, _this, _some = new() { Content = "指定頁面", GroupName = "pages" };
    private readonly TextBox _pages = new() { PlaceholderText = "例如 1-3, 5, 8-", MinHeight = 32, Margin = new Thickness(28, 0, 0, 6) };
    private readonly CancellationTokenSource _closed = new();
    private readonly Task<IReadOnlyList<int>> _withoutText;

    /// <param name="page">The page on the screen, counted from 0.</param>
    public ReadScansWindow(PdfDocument document, int page) : base("辨識掃描文字", "開始辨識")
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
                new TextBlock { Text = $"{SafeText.FileName(document.FilePath)}，共 {document.PageCount} 頁。頁面看起來不會改變，只是加上看不見的文字，之後就能搜尋、選取、複製，也能轉成可以編輯的 Word。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) },
                _missing, _this, _some, _pages,
                new TextBlock
                {
                    Text = "全部在這台電腦上處理，不會連上網路。支援印刷的繁體中文、簡體中文、英文和數字；直排和手寫字不保證讀得出來。辨識可能有錯，重要的數字請對照原稿。",
                    TextWrapping = TextWrapping.Wrap, Foreground = Look.QuietInk, Margin = new Thickness(0, 6, 0, 0),
                },
            },
        });
        _withoutText = document.FindPagesWithoutTextAsync(null, _closed.Token);
        _ = ShowCountAsync();
        Closed += (_, _) => _closed.Cancel();
    }

    protected override string Cancelled => "已取消，檔案沒有改變。";

    private async Task ShowCountAsync()
    {
        try
        {
            var pages = await _withoutText;
            _missing.Content = pages.Count == 0 ? "所有沒有文字的頁面（這份檔案每一頁都已經有文字）" : $"所有沒有文字的頁面（{pages.Count} 頁）";
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException) { }
    }

    protected override async Task RunAsync(CancellationToken ct)
    {
        IReadOnlyList<int> pages;
        if (_missing.IsChecked == true)
        {
            Tell("正在找沒有文字的頁面…");
            pages = await _withoutText.WaitAsync(ct);
            if (pages.Count == 0)
            {
                Tell("每一頁都已經有文字，不需要辨識。");
                return;
            }
        }
        else
        {
            int[]? chosen = _this.IsChecked == true ? [_page]
                : PageRanges.Parse(_pages.Text ?? "", _document.PageCount) is { } ranges ? [.. ranges.SelectMany(r => Enumerable.Range(r.First - 1, r.Count)).Distinct()] : null;
            if (chosen is null)
            {
                Tell($"頁碼看不懂，或超出 1 到 {_document.PageCount} 頁。");
                return;
            }
            var done = new List<int>();
            foreach (var page in chosen)
                if ((await _document.SearchPageAsync(page, "", ct)).HasText) done.Add(page);
            if (done.Count > 0 && !await Dialogs.ConfirmAsync(this, "這些頁面已經有文字", $"第 {WordWindow.Names(done)} 頁已經有文字。再辨識一次，搜尋時同一個地方可能會找到兩次。", "仍要辨識", "取消")) return;
            pages = chosen;
        }
        Tell($"準備中，共 {pages.Count} 頁…");
        var clock = new Stopwatch();
        // The first page takes longer, so the time left is counted from the second one.
        var progress = new Progress<int>(n =>
        {
            if (n == pages.Count) Tell("正在把文字放進檔案…");
            else Tell($"已辨識 {n} / {pages.Count} 頁{(n > 1 ? $"，大約還要 {Left(clock.Elapsed / (n - 1) * (pages.Count - n))}" : "")}");
            clock.Start();
        });
        Finish(await DocumentReader.ReadAsync(_document, pages, progress, ct));
    }

    private static string Left(TimeSpan time) => time.TotalSeconds < 60 ? $"{Math.Max(1, (int)time.TotalSeconds)} 秒" : $"{(int)Math.Ceiling(time.TotalMinutes)} 分鐘";

    public static string Describe(ReadResult result)
    {
        var text = result.PagesRead == 0 ? "這些頁面沒有找到可以辨識的文字，檔案沒有改變。"
            : $"辨識了 {result.PagesRead} 頁，共 {result.Characters:N0} 個字。現在可以搜尋、選取和複製，也可以轉成 Word。確認後請儲存，或另存新檔保留原檔。\n\n辨識可能有錯，尤其是相似的字，例如 0 和 O、1 和 l。重要的內容請對照原稿。";
        if (result.PagesRead > 0 && result.NothingFound.Count > 0) text += $"\n\n沒有找到文字的頁面：第 {WordWindow.Names(result.NothingFound)} 頁。";
        if (result.Unsure.Count > 0) text += $"\n\n字跡不清楚、錯誤可能較多的頁面：第 {WordWindow.Names(result.Unsure)} 頁。";
        return text;
    }
}
