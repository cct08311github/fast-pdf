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
        var total = pages.Count;
        Tell($"準備中，共 {total} 頁…");
        var clock = new Stopwatch();
        // The first page takes longer, so the time left is counted from the second one.
        var progress = new Progress<int>(n =>
        {
            if (n == total) Tell("正在把文字放進檔案…");
            else Tell($"已辨識 {n} / {total} 頁{(n > 1 ? $"，大約還要 {Left(clock.Elapsed / (n - 1) * (total - n))}" : "")}");
            clock.Start();
        });
        Finish(await DocumentReader.ReadAsync(_document, pages, progress, ConfirmSkip, ct));

        async Task<bool> ConfirmSkip(IReadOnlyList<int> refused, int remaining)
        {
            var numbers = string.Join("、", PageRanges.Join(refused.Select(p => p + 1)));
            var why = $"第 {numbers} 頁的裁切範圍可能造成文字移位。";
            if (remaining == 0)
            {
                await Dialogs.ShowAsync(this, "沒有可辨識的頁面", why + "所選頁面都無法辨識，檔案沒有改變。");
                return false;
            }
            if (!await Dialogs.ConfirmAsync(this, "部分頁面無法辨識", why + $"要略過這些頁面，繼續辨識其餘 {remaining} 頁嗎？", "略過並繼續", "取消")) return false;
            total = remaining;
            Tell($"準備中，共 {total} 頁…");
            return true;
        }
    }

    private static string Left(TimeSpan time) => time.TotalSeconds < 60 ? $"{Math.Max(1, (int)time.TotalSeconds)} 秒" : $"{(int)Math.Ceiling(time.TotalMinutes)} 分鐘";

    public static string Describe(ReadResult result) => ScanNotes.Describe(result, WordWindow.Names);
}
